#if !GLES
using Silk.NET.OpenGL;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Ambermoon.Renderer.OpenGL.Experimental;

using Render;
using Texture = Ambermoon.Renderer.OpenGL.Texture;

[StructLayout(LayoutKind.Sequential)]
internal struct BillboardInstance
{
    public float CenterX, CenterY, CenterZ;
    public float Width, Height;
    public float UvScaleX, UvScaleY;
    public float TexLayer;
    public float Extrude;
    public uint Orientation;
}

/// <summary>
/// GPU-instanced 3D billboard and floor-billboard batch.
/// Uses a static unit quad VBO/EBO created once at construction, incremental per-slot updates
/// (so animation ticks never trigger full scene rebuilds), conservative world-space AABB frustum
/// culling, deterministic bucket grouping and front-to-back sorting, and buffer-orphaned dynamic
/// instance uploads with zero steady-state heap allocations.
/// </summary>
internal sealed class InstancedBillboardBatch : IDisposable
{
    struct SlotEntry
    {
        public ISurface3D Surface;
        public bool Occupied;
        public bool Dirty;
        public bool HasResolved;
        public TextureLayerKey Key;
        public TextureArrayBucket Bucket;
        public int LayerIndex;
        public BillboardInstance Instance;
        public float MinX, MinY, MinZ, MaxX, MaxY, MaxZ;
        public int ActiveIndex;
    }

    readonly struct SortEntry
    {
        public readonly int SlotIndex;
        public readonly float DistSq;
        public readonly float Extrude;

        public SortEntry(int slotIndex, float distSq, float extrude)
        {
            SlotIndex = slotIndex;
            DistSq = distSq;
            Extrude = extrude;
        }
    }

    readonly record struct InstancedBucketDrawRange(TextureArrayBucket Bucket, int BaseInstance, int InstanceCount);

    sealed class BucketComparer : IComparer<TextureArrayBucket>
    {
        public static readonly BucketComparer Instance = new();

        public int Compare(TextureArrayBucket x, TextureArrayBucket y)
        {
            if (ReferenceEquals(x, y))
                return 0;
            if (x is null)
                return -1;
            if (y is null)
                return 1;

            int cmp = x.Key.LayerWidth.CompareTo(y.Key.LayerWidth);
            if (cmp != 0)
                return cmp;
            cmp = x.Key.LayerHeight.CompareTo(y.Key.LayerHeight);
            if (cmp != 0)
                return cmp;
            cmp = x.Key.WrapRepeat.CompareTo(y.Key.WrapRepeat);
            if (cmp != 0)
                return cmp;
            return x.TextureId.CompareTo(y.TextureId);
        }
    }

    sealed class SortEntryComparer : IComparer<SortEntry>
    {
        public static readonly SortEntryComparer Instance = new();

        public int Compare(SortEntry a, SortEntry b)
        {
            int cmp = a.DistSq.CompareTo(b.DistSq);
            if (cmp != 0)
                return cmp;
            cmp = b.Extrude.CompareTo(a.Extrude);
            if (cmp != 0)
                return cmp;
            return a.SlotIndex.CompareTo(b.SlotIndex);
        }
    }

    static readonly float[] UnitQuadVertices =
    [
        -0.5f, 0.0f,
         0.5f, 0.0f,
         0.5f, 1.0f,
        -0.5f, 1.0f,
    ];

    static readonly ushort[] UnitQuadIndices = [0, 1, 2, 3, 0, 2];

    static readonly uint InstanceStride = (uint)Marshal.SizeOf<BillboardInstance>();
    static readonly nint OffsetCenter = Marshal.OffsetOf<BillboardInstance>(nameof(BillboardInstance.CenterX));
    static readonly nint OffsetSize = Marshal.OffsetOf<BillboardInstance>(nameof(BillboardInstance.Width));
    static readonly nint OffsetUvScale = Marshal.OffsetOf<BillboardInstance>(nameof(BillboardInstance.UvScaleX));
    static readonly nint OffsetTexLayer = Marshal.OffsetOf<BillboardInstance>(nameof(BillboardInstance.TexLayer));
    static readonly nint OffsetExtrude = Marshal.OffsetOf<BillboardInstance>(nameof(BillboardInstance.Extrude));
    static readonly nint OffsetOrientation = Marshal.OffsetOf<BillboardInstance>(nameof(BillboardInstance.Orientation));

    readonly State state;
    readonly bool supportsBaseInstance;

    SlotEntry[] slots = new SlotEntry[128];
    int slotCount;
    readonly Dictionary<ISurface3D, int> surfaceToSlot = new(128);
    readonly Stack<int> freeSlots = new(32);
    readonly List<int> dirtySlots = new(64);
    readonly List<int> scratchSlotIndices = new(128);
    readonly List<TextureLayerKey> scratchKeys = new(128);

    readonly List<ISurface3D> activeSurfaces = new(128);
    readonly List<TextureLayerKey> activeKeys = new(128);
    readonly List<int> activeSlotIndices = new(128);

    readonly Dictionary<TextureArrayBucket, List<SortEntry>> bucketGroups = new();
    readonly List<TextureArrayBucket> activeBucketOrder = new(16);
    readonly List<InstancedBucketDrawRange> drawRanges = new(16);
    BillboardInstance[] uploadInstances = new BillboardInstance[128];

    uint vao;
    uint quadVbo;
    uint quadEbo;
    uint instanceVbo;
    int instanceVboCapacity;

    uint textureFactor = 1;
    bool fullDirty = true;
    bool boundsDirty = true;
    bool hasBuiltContext;
    TextureCacheContext builtContext;
    ulong builtCacheEpoch;

    bool hasUploadedState;
    Frustum3D lastUploadFrustum;
    Vector3 lastUploadCameraPos;
    int lastUploadContentVersion;
    int lastUploadEmissiveVersion;
    bool lastUploadHadEmissives;

    bool disposed;

    public uint TextureFactor
    {
        get => textureFactor;
        set
        {
            if (textureFactor != value)
            {
                textureFactor = value;
                MarkAllDirty();
            }
        }
    }

    public int TotalBillboards => activeSlotIndices.Count;
    public int QuadCount => TotalBillboards;
    public int VisibleBillboards { get; private set; }
    public int CulledBillboards { get; private set; }
    public int DrawCalls { get; private set; }
    public int DrawCallCount => DrawCalls;
    public int InstanceUploads { get; private set; }
    public int RebuildCount { get; private set; }
    public int ContentVersion { get; private set; }
    public SceneBounds3D Bounds { get; private set; } = SceneBounds3D.Empty;
    public IReadOnlyList<ISurface3D> ActiveSurfaces => activeSurfaces;
    public IReadOnlyList<TextureLayerKey> ActiveKeys => activeKeys;

    public InstancedBillboardBatch(State state)
    {
        this.state = state;
        supportsBaseInstance = state.OpenGLVersionMajor > 4
            || (state.OpenGLVersionMajor == 4 && state.OpenGLVersionMinor >= 2);

        var gl = state.Gl;
        vao = gl.GenVertexArray();
        quadVbo = gl.GenBuffer();
        quadEbo = gl.GenBuffer();
        instanceVbo = gl.GenBuffer();

        gl.BindVertexArray(vao);

        gl.BindBuffer(BufferTargetARB.ArrayBuffer, quadVbo);
        unsafe
        {
            fixed (float* vPtr = UnitQuadVertices)
                gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(UnitQuadVertices.Length * sizeof(float)), vPtr, BufferUsageARB.StaticDraw);

            gl.EnableVertexAttribArray(0);
            gl.VertexAttribPointer(0, 2, VertexAttribPointerType.Float, false, 2 * sizeof(float), (void*)0);
            gl.VertexAttribDivisor(0, 0);
        }

        gl.BindBuffer(BufferTargetARB.ElementArrayBuffer, quadEbo);
        unsafe
        {
            fixed (ushort* iPtr = UnitQuadIndices)
                gl.BufferData(BufferTargetARB.ElementArrayBuffer, (nuint)(UnitQuadIndices.Length * sizeof(ushort)), iPtr, BufferUsageARB.StaticDraw);
        }

        gl.BindBuffer(BufferTargetARB.ArrayBuffer, instanceVbo);
        unsafe
        {
            gl.EnableVertexAttribArray(1);
            gl.EnableVertexAttribArray(2);
            gl.EnableVertexAttribArray(3);
            gl.EnableVertexAttribArray(4);
            gl.EnableVertexAttribArray(5);
            gl.EnableVertexAttribArray(6);

            ConfigureInstanceAttribPointers(gl, 0);

            gl.VertexAttribDivisor(1, 1);
            gl.VertexAttribDivisor(2, 1);
            gl.VertexAttribDivisor(3, 1);
            gl.VertexAttribDivisor(4, 1);
            gl.VertexAttribDivisor(5, 1);
            gl.VertexAttribDivisor(6, 1);
        }

        gl.BindBuffer(BufferTargetARB.ArrayBuffer, 0);
        gl.BindVertexArray(0);
    }

    static unsafe void ConfigureInstanceAttribPointers(GL gl, int baseInstance)
    {
        nint baseOffset = (nint)baseInstance * (nint)InstanceStride;

        gl.VertexAttribPointer(1, 3, VertexAttribPointerType.Float, false, InstanceStride, (void*)(baseOffset + OffsetCenter));
        gl.VertexAttribPointer(2, 2, VertexAttribPointerType.Float, false, InstanceStride, (void*)(baseOffset + OffsetSize));
        gl.VertexAttribPointer(3, 2, VertexAttribPointerType.Float, false, InstanceStride, (void*)(baseOffset + OffsetUvScale));
        gl.VertexAttribPointer(4, 1, VertexAttribPointerType.Float, false, InstanceStride, (void*)(baseOffset + OffsetTexLayer));
        gl.VertexAttribPointer(5, 1, VertexAttribPointerType.Float, false, InstanceStride, (void*)(baseOffset + OffsetExtrude));
        gl.VertexAttribIPointer(6, 1, VertexAttribIType.UnsignedInt, InstanceStride, (void*)(baseOffset + OffsetOrientation));
    }

    public void Add(ISurface3D surface)
    {
        if (disposed || surface == null)
            return;

        if (surfaceToSlot.TryGetValue(surface, out int existingSlot))
        {
            EnqueueDirty(existingSlot);
            ContentVersion++;
            return;
        }

        int slotIndex;
        if (freeSlots.Count > 0)
        {
            slotIndex = freeSlots.Pop();
        }
        else
        {
            slotIndex = slotCount++;
            if (slotIndex >= slots.Length)
                Array.Resize(ref slots, Math.Max(slotIndex + 1, slots.Length * 2));
        }

        ref var slot = ref slots[slotIndex];
        bool wasQueuedDirty = slot.Dirty;
        slot = default;
        slot.Surface = surface;
        slot.Occupied = true;
        slot.Dirty = wasQueuedDirty;
        slot.ActiveIndex = -1;

        surfaceToSlot[surface] = slotIndex;
        EnqueueDirty(slotIndex);
        boundsDirty = true;
        ContentVersion++;
    }

    public void Remove(ISurface3D surface)
    {
        if (disposed || surface == null)
            return;

        if (!surfaceToSlot.Remove(surface, out int slotIndex))
            return;

        RemoveFromActiveList(slotIndex);

        ref var slot = ref slots[slotIndex];
        bool wasQueuedDirty = slot.Dirty;
        slot = default;
        slot.Dirty = wasQueuedDirty;
        slot.ActiveIndex = -1;

        freeSlots.Push(slotIndex);
        boundsDirty = true;
        ContentVersion++;
    }

    public void Update(ISurface3D surface)
    {
        if (disposed || surface == null)
            return;

        if (!surfaceToSlot.TryGetValue(surface, out int slotIndex))
            return;

        EnqueueDirty(slotIndex);
        ContentVersion++;
    }

    public void MarkAllDirty()
    {
        if (disposed)
            return;

        fullDirty = true;
        boundsDirty = true;
        ContentVersion++;
    }

    public void MarkDirty() => MarkAllDirty();

    void EnqueueDirty(int slotIndex)
    {
        if (!slots[slotIndex].Dirty)
        {
            slots[slotIndex].Dirty = true;
            dirtySlots.Add(slotIndex);
        }
    }

    void RemoveFromActiveList(int slotIndex)
    {
        int activeIdx = slots[slotIndex].ActiveIndex;
        if (activeIdx < 0)
            return;

        int lastIdx = activeSlotIndices.Count - 1;
        if (activeIdx != lastIdx)
        {
            int movedSlotIndex = activeSlotIndices[lastIdx];
            activeSurfaces[activeIdx] = activeSurfaces[lastIdx];
            activeKeys[activeIdx] = activeKeys[lastIdx];
            activeSlotIndices[activeIdx] = movedSlotIndex;
            slots[movedSlotIndex].ActiveIndex = activeIdx;
        }

        activeSurfaces.RemoveAt(lastIdx);
        activeKeys.RemoveAt(lastIdx);
        activeSlotIndices.RemoveAt(lastIdx);
        slots[slotIndex].ActiveIndex = -1;
    }

    public void EnsureUploaded(
        ExperimentalTextureCache textureCache,
        Texture atlas,
        Texture palette,
        Experimental3DState uniforms,
        in TextureCacheContext context)
    {
        if (disposed)
            return;

        bool contextOrEpochChanged = !hasBuiltContext
            || builtContext != context
            || builtCacheEpoch != textureCache.CacheEpoch;

        if (fullDirty || contextOrEpochChanged)
        {
            RebuildAll(textureCache, atlas, palette, uniforms, in context);
            return;
        }

        if (dirtySlots.Count == 0)
        {
            if (boundsDirty)
                RecomputeBounds();
            return;
        }

        scratchSlotIndices.Clear();
        scratchKeys.Clear();
        int factor = (int)Math.Max(1u, textureFactor);

        for (int i = 0; i < dirtySlots.Count; i++)
        {
            int slotIndex = dirtySlots[i];
            ref var slot = ref slots[slotIndex];
            slot.Dirty = false;
            if (!slot.Occupied || slot.Surface == null)
                continue;

            var key = BuildSurfaceKey(textureCache, atlas, slot.Surface, factor, uniforms, in context);
            scratchSlotIndices.Add(slotIndex);
            scratchKeys.Add(key);
        }
        dirtySlots.Clear();

        if (scratchSlotIndices.Count > 0)
        {
            textureCache.EnsureLayers(scratchKeys, atlas, palette, uniforms.PaletteReplacement);

            // If baking new animation frames evicted an older cached layer, escalate to a full rebuild
            // so every live billboard's layer index stays valid.
            if (textureCache.CacheEpoch != builtCacheEpoch)
            {
                RebuildAll(textureCache, atlas, palette, uniforms, in context);
                return;
            }

            for (int i = 0; i < scratchSlotIndices.Count; i++)
            {
                int slotIndex = scratchSlotIndices[i];
                var key = scratchKeys[i];
                ref var slot = ref slots[slotIndex];

                if (!textureCache.TryGetResolved(in key, out var resolved))
                {
                    if (slot.ActiveIndex >= 0)
                    {
                        RemoveFromActiveList(slotIndex);
                        boundsDirty = true;
                    }
                    slot.HasResolved = false;
                    continue;
                }

                PopulateSlotData(slot.Surface, in resolved, out var instance,
                    out float minX, out float minY, out float minZ, out float maxX, out float maxY, out float maxZ);

                bool aabbChanged = !slot.HasResolved
                    || slot.MinX != minX || slot.MinY != minY || slot.MinZ != minZ
                    || slot.MaxX != maxX || slot.MaxY != maxY || slot.MaxZ != maxZ;

                slot.Key = key;
                slot.Bucket = resolved.Bucket;
                slot.LayerIndex = resolved.LayerIndex;
                slot.HasResolved = true;
                slot.Instance = instance;
                slot.MinX = minX;
                slot.MinY = minY;
                slot.MinZ = minZ;
                slot.MaxX = maxX;
                slot.MaxY = maxY;
                slot.MaxZ = maxZ;

                if (slot.ActiveIndex < 0)
                {
                    slot.ActiveIndex = activeSurfaces.Count;
                    activeSurfaces.Add(slot.Surface);
                    activeKeys.Add(key);
                    activeSlotIndices.Add(slotIndex);
                    boundsDirty = true;
                }
                else
                {
                    activeKeys[slot.ActiveIndex] = key;
                    if (aabbChanged)
                        boundsDirty = true;
                }
            }
        }

        if (boundsDirty)
            RecomputeBounds();
    }

    void RebuildAll(
        ExperimentalTextureCache textureCache,
        Texture atlas,
        Texture palette,
        Experimental3DState uniforms,
        in TextureCacheContext context)
    {
        fullDirty = false;
        hasBuiltContext = true;
        builtContext = context;
        RebuildCount++;
        ContentVersion++;

        dirtySlots.Clear();
        activeSurfaces.Clear();
        activeKeys.Clear();
        activeSlotIndices.Clear();

        if (surfaceToSlot.Count == 0)
        {
            for (int s = 0; s < slotCount; s++)
            {
                slots[s].Dirty = false;
                slots[s].HasResolved = false;
                slots[s].ActiveIndex = -1;
            }
            builtCacheEpoch = textureCache.CacheEpoch;
            Bounds = SceneBounds3D.Empty;
            boundsDirty = false;
            return;
        }

        scratchSlotIndices.Clear();
        scratchKeys.Clear();
        int factor = (int)Math.Max(1u, textureFactor);

        for (int s = 0; s < slotCount; s++)
        {
            ref var slot = ref slots[s];
            slot.Dirty = false;
            slot.HasResolved = false;
            slot.ActiveIndex = -1;
            if (!slot.Occupied || slot.Surface == null)
                continue;

            var key = BuildSurfaceKey(textureCache, atlas, slot.Surface, factor, uniforms, in context);
            scratchSlotIndices.Add(s);
            scratchKeys.Add(key);
        }

        textureCache.EnsureLayers(scratchKeys, atlas, palette, uniforms.PaletteReplacement);
        builtCacheEpoch = textureCache.CacheEpoch;

        var totalBounds = SceneBounds3D.Empty;

        for (int i = 0; i < scratchSlotIndices.Count; i++)
        {
            int slotIndex = scratchSlotIndices[i];
            var key = scratchKeys[i];
            if (!textureCache.TryGetResolved(in key, out var resolved))
                continue;

            ref var slot = ref slots[slotIndex];
            PopulateSlotData(slot.Surface, in resolved, out var instance,
                out float minX, out float minY, out float minZ, out float maxX, out float maxY, out float maxZ);

            slot.Key = key;
            slot.Bucket = resolved.Bucket;
            slot.LayerIndex = resolved.LayerIndex;
            slot.HasResolved = true;
            slot.Instance = instance;
            slot.MinX = minX;
            slot.MinY = minY;
            slot.MinZ = minZ;
            slot.MaxX = maxX;
            slot.MaxY = maxY;
            slot.MaxZ = maxZ;
            slot.ActiveIndex = activeSurfaces.Count;

            activeSurfaces.Add(slot.Surface);
            activeKeys.Add(key);
            activeSlotIndices.Add(slotIndex);

            totalBounds = totalBounds.Union(new SceneBounds3D(minX, minY, minZ, maxX, maxY, maxZ));
        }

        Bounds = totalBounds;
        boundsDirty = false;
    }

    void RecomputeBounds()
    {
        boundsDirty = false;
        int count = activeSlotIndices.Count;
        if (count == 0)
        {
            Bounds = SceneBounds3D.Empty;
            return;
        }

        float minX = float.PositiveInfinity;
        float minY = float.PositiveInfinity;
        float minZ = float.PositiveInfinity;
        float maxX = float.NegativeInfinity;
        float maxY = float.NegativeInfinity;
        float maxZ = float.NegativeInfinity;

        for (int i = 0; i < count; i++)
        {
            ref readonly var slot = ref slots[activeSlotIndices[i]];
            if (slot.MinX < minX) minX = slot.MinX;
            if (slot.MinY < minY) minY = slot.MinY;
            if (slot.MinZ < minZ) minZ = slot.MinZ;
            if (slot.MaxX > maxX) maxX = slot.MaxX;
            if (slot.MaxY > maxY) maxY = slot.MaxY;
            if (slot.MaxZ > maxZ) maxZ = slot.MaxZ;
        }

        Bounds = new SceneBounds3D(minX, minY, minZ, maxX, maxY, maxZ);
    }

    static TextureLayerKey BuildSurfaceKey(
        ExperimentalTextureCache textureCache,
        Texture atlas,
        ISurface3D surface,
        int factor,
        Experimental3DState uniforms,
        in TextureCacheContext context)
    {
        int texW = Math.Max(1, (int)(surface.TextureWidth * factor));
        int texH = Math.Max(1, (int)(surface.TextureHeight * factor));

        return textureCache.BuildKey(
            atlas,
            surface.TextureAtlasOffset.X,
            surface.TextureAtlasOffset.Y,
            texW,
            texH,
            surface.PaletteIndex,
            alphaMode: 3,
            wrapRepeat: false,
            uniforms,
            context.PalReplaceHash,
            context.FilterMode);
    }

    static void PopulateSlotData(
        ISurface3D surface,
        in ResolvedTextureLayer resolved,
        out BillboardInstance instance,
        out float minX, out float minY, out float minZ,
        out float maxX, out float maxY, out float maxZ)
    {
        float cx = surface.X;
        float cy = surface.Y;
        float cz = surface.Z;
        float w = surface.Width;
        float h = surface.Height;
        bool isFloor = surface.Type == SurfaceType.BillboardFloor;
        uint orientation = isFloor ? 1u : 0u;
        float extrude = surface.Extrude;

        float repU = surface.TextureWidth > 0 ? (float)surface.MappedTextureWidth / surface.TextureWidth : 1.0f;
        float repV = surface.TextureHeight > 0 ? (float)surface.MappedTextureHeight / surface.TextureHeight : 1.0f;

        instance = new BillboardInstance
        {
            CenterX = cx,
            CenterY = cy,
            CenterZ = cz,
            Width = w,
            Height = h,
            UvScaleX = repU,
            UvScaleY = repV,
            TexLayer = resolved.LayerIndex,
            Extrude = extrude,
            Orientation = orientation,
        };

        if (isFloor)
        {
            float halfW = 0.5f * MathF.Abs(w);
            float halfH = 0.5f * MathF.Abs(h);
            minX = cx - halfW;
            maxX = cx + halfW;
            minY = cy - 0.01f;
            maxY = cy + 0.01f;
            minZ = cz - halfH;
            maxZ = cz + halfH;
        }
        else
        {
            float absExt = MathF.Abs(extrude);
            float rXZ = 0.5f * MathF.Abs(w) + absExt;
            minX = cx - rXZ;
            maxX = cx + rXZ;
            minY = MathF.Min(cy, cy - h) - absExt;
            maxY = MathF.Max(cy, cy - h) + absExt;
            minZ = cz - rXZ;
            maxZ = cz + rXZ;
        }
    }

    public void TouchActiveLayers(ulong frameIndex)
    {
        if (disposed)
            return;

        int count = activeSlotIndices.Count;
        for (int i = 0; i < count; i++)
        {
            ref readonly var slot = ref slots[activeSlotIndices[i]];
            slot.Bucket?.Touch(slot.LayerIndex, frameIndex);
        }
    }

    public void Draw(
        ExperimentalTextureCache textureCache,
        Texture atlas,
        Texture palette,
        Experimental3DState uniforms,
        in TextureCacheContext context,
        ulong frameIndex,
        in Frustum3D frustum,
        Vector3 cameraWorldPos,
        Action<TextureArrayBucket> applyBucketUniforms,
        IReadOnlySet<ISurface3D> emissiveBillboards = null,
        int emissiveSetVersion = 0)
    {
        if (disposed)
            return;

        EnsureUploaded(textureCache, atlas, palette, uniforms, in context);

        int total = activeSlotIndices.Count;
        if (total == 0)
        {
            VisibleBillboards = 0;
            CulledBillboards = 0;
            DrawCalls = 0;
            drawRanges.Clear();
            hasUploadedState = false;
            return;
        }

        TouchActiveLayers(frameIndex);

        var gl = state.Gl;
        bool hasEmissives = emissiveBillboards != null;
        bool needReupload = !hasUploadedState
            || lastUploadContentVersion != ContentVersion
            || lastUploadCameraPos != cameraWorldPos
            || lastUploadEmissiveVersion != emissiveSetVersion
            || lastUploadHadEmissives != hasEmissives
            || !lastUploadFrustum.Equals(in frustum);

        if (needReupload)
        {
            CullSortAndUpload(gl, in frustum, cameraWorldPos, emissiveBillboards);
            hasUploadedState = true;
            lastUploadFrustum = frustum;
            lastUploadCameraPos = cameraWorldPos;
            lastUploadContentVersion = ContentVersion;
            lastUploadEmissiveVersion = emissiveSetVersion;
            lastUploadHadEmissives = hasEmissives;
        }

        DrawCalls = drawRanges.Count;
        if (drawRanges.Count == 0)
            return;

        gl.BindVertexArray(vao);
        if (!supportsBaseInstance)
            gl.BindBuffer(BufferTargetARB.ArrayBuffer, instanceVbo);

        for (int r = 0; r < drawRanges.Count; r++)
        {
            var range = drawRanges[r];
            range.Bucket.Bind(context.FilterMode);
            applyBucketUniforms(range.Bucket);
            unsafe
            {
                if (supportsBaseInstance)
                {
                    gl.DrawElementsInstancedBaseInstance(
                        PrimitiveType.Triangles,
                        6u,
                        DrawElementsType.UnsignedShort,
                        (void*)0,
                        (uint)range.InstanceCount,
                        (uint)range.BaseInstance);
                }
                else
                {
                    ConfigureInstanceAttribPointers(gl, range.BaseInstance);
                    gl.DrawElementsInstanced(
                        PrimitiveType.Triangles,
                        6u,
                        DrawElementsType.UnsignedShort,
                        (void*)0,
                        (uint)range.InstanceCount);
                }
            }
        }

        if (!supportsBaseInstance)
            gl.BindBuffer(BufferTargetARB.ArrayBuffer, 0);
        gl.BindVertexArray(0);
    }

    void CullSortAndUpload(GL gl, in Frustum3D frustum, Vector3 cameraWorldPos, IReadOnlySet<ISurface3D> emissiveBillboards)
    {
        for (int b = 0; b < activeBucketOrder.Count; b++)
            bucketGroups[activeBucketOrder[b]].Clear();
        activeBucketOrder.Clear();
        drawRanges.Clear();

        int total = activeSlotIndices.Count;
        int visible = 0;
        bool unbounded = frustum.IsUnbounded;
        float camX = cameraWorldPos.X;
        float camY = cameraWorldPos.Y;
        float camZ = cameraWorldPos.Z;

        for (int i = 0; i < total; i++)
        {
            int slotIndex = activeSlotIndices[i];
            ref readonly var slot = ref slots[slotIndex];

            if (!unbounded && !frustum.IntersectsAabb(slot.MinX, slot.MinY, slot.MinZ, slot.MaxX, slot.MaxY, slot.MaxZ))
                continue;

            var bucket = slot.Bucket;
            if (!bucketGroups.TryGetValue(bucket, out var group))
            {
                group = new List<SortEntry>(32);
                bucketGroups.Add(bucket, group);
            }
            if (group.Count == 0)
                activeBucketOrder.Add(bucket);

            float dx = slot.Instance.CenterX - camX;
            float dy = slot.Instance.CenterY - camY;
            float dz = slot.Instance.CenterZ - camZ;
            float distSq = dx * dx + dy * dy + dz * dz;

            group.Add(new SortEntry(slotIndex, distSq, slot.Instance.Extrude));
            visible++;
        }

        VisibleBillboards = visible;
        CulledBillboards = total - visible;

        if (visible == 0)
            return;

        if (activeBucketOrder.Count > 1)
            activeBucketOrder.Sort(BucketComparer.Instance);

        if (uploadInstances.Length < visible)
            uploadInstances = new BillboardInstance[Math.Max(visible, Math.Max(64, uploadInstances.Length * 2))];

        int outIndex = 0;
        for (int b = 0; b < activeBucketOrder.Count; b++)
        {
            var bucket = activeBucketOrder[b];
            var group = bucketGroups[bucket];
            int count = group.Count;
            if (count == 0)
                continue;

            if (count > 1)
                group.Sort(SortEntryComparer.Instance);

            int baseInstance = outIndex;
            for (int j = 0; j < count; j++)
            {
                int slotIndex = group[j].SlotIndex;
                var inst = slots[slotIndex].Instance;
                if (emissiveBillboards != null && emissiveBillboards.Contains(slots[slotIndex].Surface))
                    inst.Orientation |= 2u;
                uploadInstances[outIndex++] = inst;
            }

            drawRanges.Add(new InstancedBucketDrawRange(bucket, baseInstance, count));
        }

        if (visible > instanceVboCapacity)
            instanceVboCapacity = Math.Max(visible, Math.Max(64, instanceVboCapacity * 2));

        nuint capacityBytes = (nuint)(instanceVboCapacity * (int)InstanceStride);
        nuint uploadBytes = (nuint)(visible * (int)InstanceStride);

        gl.BindBuffer(BufferTargetARB.ArrayBuffer, instanceVbo);
        unsafe
        {
            // Orphan previous storage before uploading visible instances to avoid GPU sync stalls.
            gl.BufferData(BufferTargetARB.ArrayBuffer, capacityBytes, (void*)0, BufferUsageARB.StreamDraw);
            fixed (BillboardInstance* ptr = uploadInstances)
                gl.BufferSubData(BufferTargetARB.ArrayBuffer, (nint)0, uploadBytes, ptr);
        }
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, 0);
        InstanceUploads++;
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;

        var gl = state.Gl;
        if (instanceVbo != 0) gl.DeleteBuffer(instanceVbo);
        if (quadEbo != 0) gl.DeleteBuffer(quadEbo);
        if (quadVbo != 0) gl.DeleteBuffer(quadVbo);
        if (vao != 0) gl.DeleteVertexArray(vao);
        instanceVbo = quadEbo = quadVbo = vao = 0;
        instanceVboCapacity = 0;

        Array.Clear(slots, 0, slotCount);
        slotCount = 0;
        surfaceToSlot.Clear();
        freeSlots.Clear();
        dirtySlots.Clear();
        scratchSlotIndices.Clear();
        scratchKeys.Clear();
        activeSurfaces.Clear();
        activeKeys.Clear();
        activeSlotIndices.Clear();
        foreach (var list in bucketGroups.Values)
            list.Clear();
        bucketGroups.Clear();
        activeBucketOrder.Clear();
        drawRanges.Clear();
        uploadInstances = [];
        hasUploadedState = false;
        lastUploadEmissiveVersion = 0;
        lastUploadHadEmissives = false;
        VisibleBillboards = 0;
        CulledBillboards = 0;
        DrawCalls = 0;
        Bounds = SceneBounds3D.Empty;
    }
}
#endif
