#if !GLES
using Silk.NET.OpenGL;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Ambermoon.Renderer.OpenGL.Experimental;

using Render;
using Texture = Ambermoon.Renderer.OpenGL.Texture;

/// <summary>
/// Spatially chunked GPU mesh batch for static/semi-static 3D geometry (floor, ceiling, walls)
/// with dirty-only per-chunk mesh rebuilds, tight per-chunk AABB frustum culling,
/// cross-chunk wall corner AO continuity, and texture-array bucket grouping per frame.
/// </summary>
internal sealed class ChunkedSurfaceBatch : IDisposable
{
    public const float DefaultChunkSize = 8.0f;

    readonly record struct ChunkKey(int Cx, int Cz) : IComparable<ChunkKey>
    {
        public int CompareTo(ChunkKey other)
        {
            int cmp = Cz.CompareTo(other.Cz);
            return cmp != 0 ? cmp : Cx.CompareTo(other.Cx);
        }
    }

    readonly struct WallEndpointEntry
    {
        public readonly ISurface3D Surface;
        public readonly float OtherX;
        public readonly float OtherZ;
        public readonly float Nx;
        public readonly float Nz;

        public WallEndpointEntry(ISurface3D surface, float otherX, float otherZ, float nx, float nz)
        {
            Surface = surface;
            OtherX = otherX;
            OtherZ = otherZ;
            Nx = nx;
            Nz = nz;
        }
    }

    struct SurfaceRecord
    {
        public ChunkKey ChunkKey;
        public bool IsWallRegistered;
        public long Key0;
        public long Key1;
        public float E0X;
        public float E0Z;
        public float E1X;
        public float E1Z;
        public float Nx;
        public float Nz;
    }

    readonly struct ChunkDrawItem
    {
        public readonly uint Vao;
        public readonly int FirstIndex;
        public readonly int IndexCount;

        public ChunkDrawItem(uint vao, int firstIndex, int indexCount)
        {
            Vao = vao;
            FirstIndex = firstIndex;
            IndexCount = indexCount;
        }
    }

    sealed class SurfaceChunk
    {
        public readonly ChunkKey Key;
        public readonly List<ISurface3D> Surfaces = new(32);
        public readonly Dictionary<ISurface3D, int> SurfaceToIndex = new(32);
        public readonly List<TextureLayerKey> PendingKeys = new(32);
        public readonly List<ISurface3D> ActiveSurfaces = new(32);
        public readonly List<TextureLayerKey> ActiveKeys = new(32);
        public readonly List<ResolvedTextureLayer> ActiveLayers = new(8);
        public readonly List<BatchDrawRange> DrawRanges = new(4);

        public uint Vao;
        public uint Vbo;
        public uint Ebo;
        public int QuadCount;
        public SceneBounds3D Bounds = SceneBounds3D.Empty;
        public bool Dirty;

        public int SurfaceCount => Surfaces.Count;

        public SurfaceChunk(ChunkKey key)
        {
            Key = key;
        }

        public void AddSurface(ISurface3D surface)
        {
            if (SurfaceToIndex.ContainsKey(surface))
                return;

            SurfaceToIndex.Add(surface, Surfaces.Count);
            Surfaces.Add(surface);
        }

        public bool RemoveSurface(ISurface3D surface)
        {
            if (!SurfaceToIndex.Remove(surface, out int idx))
                return false;

            int lastIdx = Surfaces.Count - 1;
            if (idx != lastIdx)
            {
                var moved = Surfaces[lastIdx];
                Surfaces[idx] = moved;
                SurfaceToIndex[moved] = idx;
            }
            Surfaces.RemoveAt(lastIdx);
            return true;
        }

        public void EnsureGlBuffersAndBind(GL gl)
        {
            if (Vao != 0)
            {
                gl.BindVertexArray(Vao);
                return;
            }

            Vao = gl.GenVertexArray();
            Vbo = gl.GenBuffer();
            Ebo = gl.GenBuffer();

            gl.BindVertexArray(Vao);
            gl.BindBuffer(BufferTargetARB.ArrayBuffer, Vbo);
            gl.BindBuffer(BufferTargetARB.ElementArrayBuffer, Ebo);

            uint stride = (uint)Marshal.SizeOf<SurfaceVertex>();
            unsafe
            {
                gl.EnableVertexAttribArray(0);
                gl.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, stride, (void*)Marshal.OffsetOf<SurfaceVertex>(nameof(SurfaceVertex.PosX)));

                gl.EnableVertexAttribArray(1);
                gl.VertexAttribPointer(1, 3, VertexAttribPointerType.Float, false, stride, (void*)Marshal.OffsetOf<SurfaceVertex>(nameof(SurfaceVertex.NormalX)));

                gl.EnableVertexAttribArray(2);
                gl.VertexAttribPointer(2, 2, VertexAttribPointerType.Float, false, stride, (void*)Marshal.OffsetOf<SurfaceVertex>(nameof(SurfaceVertex.UvX)));

                gl.EnableVertexAttribArray(3);
                gl.VertexAttribPointer(3, 1, VertexAttribPointerType.Float, false, stride, (void*)Marshal.OffsetOf<SurfaceVertex>(nameof(SurfaceVertex.TexLayer)));

                gl.EnableVertexAttribArray(4);
                gl.VertexAttribIPointer(4, 1, VertexAttribIType.UnsignedInt, stride, (void*)Marshal.OffsetOf<SurfaceVertex>(nameof(SurfaceVertex.Flags)));

                gl.EnableVertexAttribArray(5);
                gl.VertexAttribPointer(5, 1, VertexAttribPointerType.Float, false, stride, (void*)Marshal.OffsetOf<SurfaceVertex>(nameof(SurfaceVertex.Ao)));
            }
        }

        public void Dispose(GL gl)
        {
            if (Ebo != 0) gl.DeleteBuffer(Ebo);
            if (Vbo != 0) gl.DeleteBuffer(Vbo);
            if (Vao != 0) gl.DeleteVertexArray(Vao);
            Ebo = Vbo = Vao = 0;
            QuadCount = 0;
            Bounds = SceneBounds3D.Empty;
            Dirty = false;
            Surfaces.Clear();
            SurfaceToIndex.Clear();
            PendingKeys.Clear();
            ActiveSurfaces.Clear();
            ActiveKeys.Clear();
            ActiveLayers.Clear();
            DrawRanges.Clear();
        }
    }

    readonly State state;
    readonly float chunkSize;
    readonly float invChunkSize;

    readonly Dictionary<ChunkKey, SurfaceChunk> chunks = new(32);
    readonly List<SurfaceChunk> chunkList = new(32);
    readonly List<SurfaceChunk> dirtyChunks = new(16);
    readonly Dictionary<ISurface3D, SurfaceRecord> surfaceRecords = new(256);
    readonly Dictionary<long, List<WallEndpointEntry>> wallEndpointMap = new(256);

    // Aggregate batch-wide views consumed by SceneLightingEngine and TouchActiveLayers.
    readonly List<ISurface3D> activeSurfaces = new(256);
    readonly List<TextureLayerKey> activeKeys = new(256);
    readonly List<ResolvedTextureLayer> activeLayers = new(64);
    readonly HashSet<ResolvedTextureLayer> activeLayerSet = new();

    // Pre-allocated scratch buffers (zero steady-state per-frame allocations).
    readonly List<TextureLayerKey> scratchEnsureKeys = new(256);
    readonly HashSet<ResolvedTextureLayer> scratchChunkLayerSet = new();
    readonly Dictionary<TextureArrayBucket, List<uint>> bucketIndices = new();
    readonly List<TextureArrayBucket> bucketOrder = new();
    readonly Dictionary<TextureArrayBucket, List<ChunkDrawItem>> drawGroupsByBucket = new();
    readonly List<TextureArrayBucket> activeDrawBuckets = new();
    SurfaceVertex[] vertices = [];
    uint[] indices = [];

    bool allChunksDirty = true;
    bool removedChunkPending;
    bool chunkListOrderDirty;
    bool hasBuiltContext;
    TextureCacheContext builtContext;
    ulong builtCacheEpoch;
    uint builtTextureFactor = 1;
    int builtEmissiveVersion;
    bool builtHadEmissives;
    bool disposed;

    public uint TextureFactor { get; set; } = 1;
    public int TotalChunks => chunkList.Count;
    public int VisibleChunks { get; private set; }
    public int CulledChunks { get; private set; }
    public int DrawCalls { get; private set; }
    public int DrawCallCount => DrawCalls;
    public int RebuildCount { get; private set; }
    public int ContentVersion { get; private set; }
    public int QuadCount { get; private set; }
    public int VisibleQuads { get; private set; }
    public SceneBounds3D Bounds { get; private set; } = SceneBounds3D.Empty;
    public IReadOnlyList<ISurface3D> ActiveSurfaces => activeSurfaces;
    public IReadOnlyList<TextureLayerKey> ActiveKeys => activeKeys;

    public ChunkedSurfaceBatch(State state, float chunkSize = DefaultChunkSize)
    {
        this.state = state;
        this.chunkSize = chunkSize > 0.0f ? chunkSize : DefaultChunkSize;
        invChunkSize = 1.0f / this.chunkSize;
    }

    public void Add(ISurface3D surface)
    {
        if (disposed || surface == null)
            return;

        if (surfaceRecords.ContainsKey(surface))
        {
            Update(surface);
            return;
        }

        var chunkKey = ComputeChunkKey(surface);
        var chunk = GetOrCreateChunk(chunkKey);
        chunk.AddSurface(surface);
        MarkChunkDirty(chunk);

        var record = new SurfaceRecord { ChunkKey = chunkKey };
        if (surface.Type == SurfaceType.Wall)
        {
            RegisterWallEndpoints(surface, ref record);
            surfaceRecords[surface] = record;
            DirtyChunksAtWallEndpoint(record.Key0);
            if (record.Key1 != record.Key0)
                DirtyChunksAtWallEndpoint(record.Key1);
        }
        else
        {
            surfaceRecords[surface] = record;
        }
    }

    public void Remove(ISurface3D surface)
    {
        if (disposed || surface == null)
            return;

        if (!surfaceRecords.Remove(surface, out var record))
            return;

        if (record.IsWallRegistered)
        {
            UnregisterWallEndpoints(surface, record.Key0, record.Key1);
            DirtyChunksAtWallEndpoint(record.Key0);
            if (record.Key1 != record.Key0)
                DirtyChunksAtWallEndpoint(record.Key1);
        }

        if (chunks.TryGetValue(record.ChunkKey, out var chunk))
        {
            chunk.RemoveSurface(surface);
            if (chunk.SurfaceCount == 0)
                RemoveAndDisposeChunk(chunk);
            else
                MarkChunkDirty(chunk);
        }
    }

    public void Update(ISurface3D surface)
    {
        if (disposed || surface == null)
            return;

        if (!surfaceRecords.TryGetValue(surface, out var record))
            return;

        var newChunkKey = ComputeChunkKey(surface);
        if (newChunkKey != record.ChunkKey)
        {
            if (chunks.TryGetValue(record.ChunkKey, out var oldChunk))
            {
                oldChunk.RemoveSurface(surface);
                if (oldChunk.SurfaceCount == 0)
                    RemoveAndDisposeChunk(oldChunk);
                else
                    MarkChunkDirty(oldChunk);
            }

            var newChunk = GetOrCreateChunk(newChunkKey);
            newChunk.AddSurface(surface);
            MarkChunkDirty(newChunk);
            record.ChunkKey = newChunkKey;
        }
        else if (chunks.TryGetValue(record.ChunkKey, out var currentChunk))
        {
            MarkChunkDirty(currentChunk);
        }

        if (surface.Type == SurfaceType.Wall)
        {
            GetWallSegment(surface, out float e0x, out float e0z, out float e1x, out float e1z, out float nx, out float nz);
            long newKey0 = QuantizePointKey(e0x, e0z);
            long newKey1 = QuantizePointKey(e1x, e1z);

            bool segmentChanged = !record.IsWallRegistered
                || newKey0 != record.Key0
                || newKey1 != record.Key1
                || e0x != record.E0X
                || e0z != record.E0Z
                || e1x != record.E1X
                || e1z != record.E1Z
                || nx != record.Nx
                || nz != record.Nz;

            if (segmentChanged)
            {
                bool hadOld = record.IsWallRegistered;
                long oldKey0 = record.Key0;
                long oldKey1 = record.Key1;

                if (hadOld)
                    UnregisterWallEndpoints(surface, oldKey0, oldKey1);

                AddWallEndpoint(newKey0, surface, e1x, e1z, nx, nz);
                AddWallEndpoint(newKey1, surface, e0x, e0z, nx, nz);

                record.IsWallRegistered = true;
                record.Key0 = newKey0;
                record.Key1 = newKey1;
                record.E0X = e0x;
                record.E0Z = e0z;
                record.E1X = e1x;
                record.E1Z = e1z;
                record.Nx = nx;
                record.Nz = nz;

                surfaceRecords[surface] = record;

                if (hadOld)
                {
                    DirtyChunksAtWallEndpoint(oldKey0);
                    if (oldKey1 != oldKey0)
                        DirtyChunksAtWallEndpoint(oldKey1);
                }

                DirtyChunksAtWallEndpoint(newKey0);
                if (newKey1 != newKey0)
                    DirtyChunksAtWallEndpoint(newKey1);
                return;
            }
        }

        surfaceRecords[surface] = record;
    }

    public void MarkAllDirty() => allChunksDirty = true;

    public void MarkDirty() => MarkAllDirty();

    public static void GetWallSegment(ISurface3D surface, out float e0x, out float e0z, out float e1x, out float e1z, out float nx, out float nz)
    {
        float x = surface.X;
        float z = surface.Z;
        float w = surface.Width;
        e0x = x;
        e0z = z;
        switch (surface.WallOrientation)
        {
            case WallOrientation.Normal:
                e1x = x + w; e1z = z;
                nx = 0; nz = -1;
                break;
            case WallOrientation.Rotated90:
                e1x = x; e1z = z + w;
                nx = 1; nz = 0;
                break;
            case WallOrientation.Rotated180:
                e1x = x - w; e1z = z;
                nx = 0; nz = 1;
                break;
            case WallOrientation.Rotated270:
            default:
                e1x = x; e1z = z - w;
                nx = -1; nz = 0;
                break;
        }
    }

    public void EnsureUploaded(
        ExperimentalTextureCache textureCache,
        Texture atlas,
        Texture palette,
        Experimental3DState uniforms,
        in TextureCacheContext context,
        IReadOnlySet<ISurface3D> emissiveSurfaces = null,
        int emissiveVersion = 0)
    {
        if (disposed)
            return;

        bool hasEmissives = emissiveSurfaces != null && emissiveSurfaces.Count > 0;
        int effEmissiveVer = hasEmissives ? emissiveVersion : 0;

        bool fullRebuild = !hasBuiltContext
            || builtContext != context
            || builtCacheEpoch != textureCache.CacheEpoch
            || builtTextureFactor != TextureFactor
            || builtEmissiveVersion != effEmissiveVer
            || builtHadEmissives != hasEmissives
            || allChunksDirty;

        if (!fullRebuild && dirtyChunks.Count == 0 && !removedChunkPending)
            return;

        if (chunkListOrderDirty && chunkList.Count > 1)
        {
            chunkList.Sort(static (a, b) => a.Key.CompareTo(b.Key));
            chunkListOrderDirty = false;
        }

        if (fullRebuild)
        {
            allChunksDirty = false;
            dirtyChunks.Clear();
            for (int i = 0; i < chunkList.Count; i++)
            {
                var c = chunkList[i];
                c.Dirty = true;
                dirtyChunks.Add(c);
            }
        }

        if (chunkList.Count == 0)
        {
            dirtyChunks.Clear();
            activeSurfaces.Clear();
            activeKeys.Clear();
            activeLayers.Clear();
            activeLayerSet.Clear();
            QuadCount = 0;
            Bounds = SceneBounds3D.Empty;
            if (removedChunkPending)
            {
                ContentVersion++;
                removedChunkPending = false;
            }
            hasBuiltContext = true;
            builtContext = context;
            builtCacheEpoch = textureCache.CacheEpoch;
            builtTextureFactor = TextureFactor;
            builtEmissiveVersion = effEmissiveVer;
            builtHadEmissives = hasEmissives;
            return;
        }

        int factor = (int)Math.Max(1u, TextureFactor);

        // Gather texture keys ONLY for dirty chunks and ensure their layers are baked.
        // If EnsureLayers triggers an LRU eviction (CacheEpoch advances), promote remaining clean
        // chunks to dirty so no chunk retains a stale layer index.
        for (int attempt = 0; attempt < 2; attempt++)
        {
            scratchEnsureKeys.Clear();
            for (int d = 0; d < dirtyChunks.Count; d++)
            {
                var chunk = dirtyChunks[d];
                chunk.PendingKeys.Clear();
                var surfs = chunk.Surfaces;
                for (int s = 0; s < surfs.Count; s++)
                {
                    var key = BuildSurfaceKey(surfs[s], factor, textureCache, atlas, uniforms, context);
                    chunk.PendingKeys.Add(key);
                    scratchEnsureKeys.Add(key);
                }
            }

            ulong epochBefore = textureCache.CacheEpoch;
            if (scratchEnsureKeys.Count > 0)
                textureCache.EnsureLayers(scratchEnsureKeys, atlas, palette, uniforms.PaletteReplacement);

            if (!fullRebuild && textureCache.CacheEpoch != epochBefore)
            {
                fullRebuild = true;
                for (int i = 0; i < chunkList.Count; i++)
                {
                    var c = chunkList[i];
                    if (!c.Dirty)
                    {
                        c.Dirty = true;
                        dirtyChunks.Add(c);
                    }
                }
                continue;
            }

            break;
        }

        var gl = state.Gl;
        bool vaoBound = false;
        bool anyChunkRebuilt = false;
        var activeEmissiveSet = hasEmissives ? emissiveSurfaces : null;

        for (int d = 0; d < dirtyChunks.Count; d++)
        {
            var chunk = dirtyChunks[d];
            RebuildChunk(chunk, textureCache, context.HasCeiling, activeEmissiveSet, gl, ref vaoBound);
            chunk.PendingKeys.Clear();
            chunk.Dirty = false;
            RebuildCount++;
            anyChunkRebuilt = true;
        }

        if (vaoBound)
            gl.BindVertexArray(0);

        dirtyChunks.Clear();

        if (anyChunkRebuilt || removedChunkPending)
        {
            RebuildAggregateState();
            ContentVersion++;
            removedChunkPending = false;
        }

        hasBuiltContext = true;
        builtContext = context;
        builtCacheEpoch = textureCache.CacheEpoch;
        builtTextureFactor = TextureFactor;
        builtEmissiveVersion = effEmissiveVer;
        builtHadEmissives = hasEmissives;
    }

    public void TouchActiveLayers(ulong frameIndex)
    {
        if (disposed)
            return;

        for (int i = 0; i < activeLayers.Count; i++)
            activeLayers[i].Bucket.Touch(activeLayers[i].LayerIndex, frameIndex);
    }

    public void Draw(
        ExperimentalTextureCache textureCache,
        Texture atlas,
        Texture palette,
        Experimental3DState uniforms,
        in TextureCacheContext context,
        ulong frameIndex,
        in Frustum3D frustum,
        Action<TextureArrayBucket> applyBucketUniforms,
        IReadOnlySet<ISurface3D> emissiveSurfaces = null,
        int emissiveVersion = 0)
    {
        if (disposed)
        {
            VisibleChunks = 0;
            CulledChunks = 0;
            VisibleQuads = 0;
            DrawCalls = 0;
            return;
        }

        EnsureUploaded(textureCache, atlas, palette, uniforms, context, emissiveSurfaces, emissiveVersion);
        TouchActiveLayers(frameIndex);

        if (chunkList.Count == 0 || QuadCount == 0)
        {
            VisibleChunks = 0;
            CulledChunks = 0;
            VisibleQuads = 0;
            DrawCalls = 0;
            return;
        }

        int visibleChunks = 0;
        int culledChunks = 0;
        int visibleQuads = 0;
        int drawCalls = 0;
        bool bypassCulling = frustum.IsUnbounded;

        activeDrawBuckets.Clear();

        for (int c = 0; c < chunkList.Count; c++)
        {
            var chunk = chunkList[c];
            if (chunk.QuadCount == 0 || chunk.DrawRanges.Count == 0 || chunk.Vao == 0)
            {
                culledChunks++;
                continue;
            }

            if (!bypassCulling && !frustum.IntersectsAabb(chunk.Bounds))
            {
                culledChunks++;
                continue;
            }

            visibleChunks++;
            visibleQuads += chunk.QuadCount;

            var ranges = chunk.DrawRanges;
            for (int r = 0; r < ranges.Count; r++)
            {
                var range = ranges[r];
                if (!drawGroupsByBucket.TryGetValue(range.Bucket, out var drawList))
                {
                    drawList = new List<ChunkDrawItem>(16);
                    drawGroupsByBucket.Add(range.Bucket, drawList);
                }
                if (drawList.Count == 0)
                    activeDrawBuckets.Add(range.Bucket);

                drawList.Add(new ChunkDrawItem(chunk.Vao, range.FirstIndex, range.IndexCount));
            }
        }

        if (activeDrawBuckets.Count > 0)
        {
            var gl = state.Gl;
            uint boundVao = 0;

            for (int b = 0; b < activeDrawBuckets.Count; b++)
            {
                var bucket = activeDrawBuckets[b];
                var items = drawGroupsByBucket[bucket];
                if (items.Count == 0)
                    continue;

                bucket.Bind(context.FilterMode);
                applyBucketUniforms(bucket);

                for (int i = 0; i < items.Count; i++)
                {
                    var item = items[i];
                    if (boundVao != item.Vao)
                    {
                        gl.BindVertexArray(item.Vao);
                        boundVao = item.Vao;
                    }

                    unsafe
                    {
                        gl.DrawElements(PrimitiveType.Triangles, (uint)item.IndexCount,
                            DrawElementsType.UnsignedInt, (void*)(item.FirstIndex * sizeof(uint)));
                    }
                    drawCalls++;
                }

                items.Clear();
            }

            if (boundVao != 0)
                gl.BindVertexArray(0);

            activeDrawBuckets.Clear();
        }

        VisibleChunks = visibleChunks;
        CulledChunks = culledChunks;
        VisibleQuads = visibleQuads;
        DrawCalls = drawCalls;
    }

    ChunkKey ComputeChunkKey(ISurface3D surface)
    {
        float ax;
        float az;

        switch (surface.Type)
        {
            case SurfaceType.Wall:
                GetWallSegment(surface, out float e0x, out float e0z, out float e1x, out float e1z, out float nx, out float nz);
                ax = 0.5f * (e0x + e1x) - 0.01f * nx;
                az = 0.5f * (e0z + e1z) - 0.01f * nz;
                break;

            case SurfaceType.Floor:
                ax = surface.X + 0.5f * surface.Width;
                az = surface.Z + 0.5f * surface.Height;
                break;

            case SurfaceType.Ceiling:
                ax = surface.X + 0.5f * surface.Width;
                az = surface.Z - 0.5f * surface.Height;
                break;

            default:
                ax = surface.X;
                az = surface.Z;
                break;
        }

        int cx = (int)MathF.Floor(ax * invChunkSize);
        int cz = (int)MathF.Floor(az * invChunkSize);
        return new ChunkKey(cx, cz);
    }

    SurfaceChunk GetOrCreateChunk(ChunkKey key)
    {
        if (!chunks.TryGetValue(key, out var chunk))
        {
            chunk = new SurfaceChunk(key);
            chunks.Add(key, chunk);
            chunkList.Add(chunk);
            chunkListOrderDirty = true;
        }
        return chunk;
    }

    void MarkChunkDirty(SurfaceChunk chunk)
    {
        if (!chunk.Dirty)
        {
            chunk.Dirty = true;
            dirtyChunks.Add(chunk);
        }
    }

    void RemoveAndDisposeChunk(SurfaceChunk chunk)
    {
        chunks.Remove(chunk.Key);
        chunkList.Remove(chunk);
        if (chunk.Dirty)
            dirtyChunks.Remove(chunk);
        chunk.Dispose(state.Gl);
        removedChunkPending = true;
    }

    static long QuantizePointKey(float x, float z)
    {
        int qx = (int)MathF.Round(x * 8.0f);
        int qz = (int)MathF.Round(z * 8.0f);
        return ((long)qx << 32) ^ (uint)qz;
    }

    void RegisterWallEndpoints(ISurface3D surface, ref SurfaceRecord record)
    {
        GetWallSegment(surface, out float e0x, out float e0z, out float e1x, out float e1z, out float nx, out float nz);
        long key0 = QuantizePointKey(e0x, e0z);
        long key1 = QuantizePointKey(e1x, e1z);

        AddWallEndpoint(key0, surface, e1x, e1z, nx, nz);
        AddWallEndpoint(key1, surface, e0x, e0z, nx, nz);

        record.IsWallRegistered = true;
        record.Key0 = key0;
        record.Key1 = key1;
        record.E0X = e0x;
        record.E0Z = e0z;
        record.E1X = e1x;
        record.E1Z = e1z;
        record.Nx = nx;
        record.Nz = nz;
    }

    void AddWallEndpoint(long endpointKey, ISurface3D surface, float otherX, float otherZ, float nx, float nz)
    {
        if (!wallEndpointMap.TryGetValue(endpointKey, out var list))
        {
            list = new List<WallEndpointEntry>(2);
            wallEndpointMap.Add(endpointKey, list);
        }
        list.Add(new WallEndpointEntry(surface, otherX, otherZ, nx, nz));
    }

    void UnregisterWallEndpoints(ISurface3D surface, long key0, long key1)
    {
        RemoveWallEndpoint(key0, surface);
        if (key1 != key0)
            RemoveWallEndpoint(key1, surface);
    }

    void RemoveWallEndpoint(long endpointKey, ISurface3D surface)
    {
        if (!wallEndpointMap.TryGetValue(endpointKey, out var list))
            return;

        for (int i = list.Count - 1; i >= 0; i--)
        {
            if (ReferenceEquals(list[i].Surface, surface))
                list.RemoveAt(i);
        }

        if (list.Count == 0)
            wallEndpointMap.Remove(endpointKey);
    }

    void DirtyChunksAtWallEndpoint(long endpointKey)
    {
        if (!wallEndpointMap.TryGetValue(endpointKey, out var list))
            return;

        for (int i = 0; i < list.Count; i++)
        {
            var other = list[i].Surface;
            if (surfaceRecords.TryGetValue(other, out var otherRec)
                && chunks.TryGetValue(otherRec.ChunkKey, out var otherChunk))
            {
                MarkChunkDirty(otherChunk);
            }
        }
    }

    bool HasConcaveCornerAt(float px, float pz, float alongX, float alongZ, float nx, float nz)
    {
        if (!wallEndpointMap.TryGetValue(QuantizePointKey(px, pz), out var neighbors))
            return false;

        for (int i = 0; i < neighbors.Count; i++)
        {
            var nb = neighbors[i];
            float dx = nb.OtherX - px;
            float dz = nb.OtherZ - pz;
            // Neighbor wall protrudes into the open air in front of this wall (+N)
            // and its own front face points back along this wall (+along): true inner 90-degree corner.
            if (dx * nx + dz * nz > 0.25f && nb.Nx * alongX + nb.Nz * alongZ > 0.25f)
                return true;
        }
        return false;
    }

    void ComputeWallVertexAo(ISurface3D surface, bool hasCeiling, out float ao0, out float ao1, out float ao2, out float ao3)
    {
        GetWallSegment(surface, out float e0x, out float e0z, out float e1x, out float e1z, out float nx, out float nz);
        bool alpha = surface.Alpha;
        float topBase = hasCeiling ? (alpha ? 0.90f : 0.78f) : 1.0f;
        float botBase = alpha ? 0.88f : 0.76f;
        float cornerMul = alpha ? 0.86f : 0.72f;

        bool corner0 = HasConcaveCornerAt(e0x, e0z, e1x - e0x, e1z - e0z, nx, nz);
        bool corner1 = HasConcaveCornerAt(e1x, e1z, e0x - e1x, e0z - e1z, nx, nz);

        ao0 = topBase * (corner0 ? cornerMul : 1.0f);
        ao3 = botBase * (corner0 ? cornerMul : 1.0f);
        ao1 = topBase * (corner1 ? cornerMul : 1.0f);
        ao2 = botBase * (corner1 ? cornerMul : 1.0f);
    }

    static TextureLayerKey BuildSurfaceKey(
        ISurface3D surface,
        int factor,
        ExperimentalTextureCache textureCache,
        Texture atlas,
        Experimental3DState uniforms,
        in TextureCacheContext context)
    {
        int texW = Math.Max(1, (int)(surface.TextureWidth * factor));
        int texH = Math.Max(1, (int)(surface.TextureHeight * factor));
        byte alphaMode = (byte)(surface.Alpha ? 1 : surface.Type == SurfaceType.Wall ? 2 : 0);
        bool wrapRepeat = surface.Type == SurfaceType.Floor || surface.Type == SurfaceType.Ceiling;

        return textureCache.BuildKey(
            atlas,
            surface.TextureAtlasOffset.X,
            surface.TextureAtlasOffset.Y,
            texW,
            texH,
            surface.PaletteIndex,
            alphaMode,
            wrapRepeat,
            uniforms,
            context.PalReplaceHash,
            context.FilterMode);
    }

    void RebuildChunk(
        SurfaceChunk chunk,
        ExperimentalTextureCache textureCache,
        bool hasCeiling,
        IReadOnlySet<ISurface3D> emissiveSurfaces,
        GL gl,
        ref bool vaoBound)
    {
        chunk.DrawRanges.Clear();
        chunk.ActiveSurfaces.Clear();
        chunk.ActiveKeys.Clear();
        chunk.ActiveLayers.Clear();
        scratchChunkLayerSet.Clear();

        var surfs = chunk.Surfaces;
        var keys = chunk.PendingKeys;
        int quadCapacity = surfs.Count;
        if (quadCapacity == 0)
        {
            chunk.QuadCount = 0;
            chunk.Bounds = SceneBounds3D.Empty;
            return;
        }

        int neededVertices = quadCapacity * 4;
        int neededIndices = quadCapacity * 6;
        if (vertices.Length < neededVertices)
            vertices = new SurfaceVertex[Math.Max(neededVertices, Math.Max(64, vertices.Length * 2))];
        if (indices.Length < neededIndices)
            indices = new uint[Math.Max(neededIndices, Math.Max(96, indices.Length * 2))];

        foreach (var list in bucketIndices.Values)
            list.Clear();
        bucketOrder.Clear();

        int vOut = 0;
        var chunkBounds = SceneBounds3D.Empty;
        bool hasWallEndpoints = wallEndpointMap.Count > 0;

        for (int i = 0; i < quadCapacity; i++)
        {
            var surface = surfs[i];
            var key = keys[i];
            if (!textureCache.TryGetResolved(key, out var resolved))
                continue;

            chunk.ActiveSurfaces.Add(surface);
            chunk.ActiveKeys.Add(key);
            if (scratchChunkLayerSet.Add(resolved))
                chunk.ActiveLayers.Add(resolved);

            float ao0 = 1.0f, ao1 = 1.0f, ao2 = 1.0f, ao3 = 1.0f;
            if (hasWallEndpoints && surface.Type == SurfaceType.Wall)
            {
                ComputeWallVertexAo(surface, hasCeiling, out ao0, out ao1, out ao2, out ao3);
            }

            int baseVertex = vOut;
            bool isEmissiveWall = emissiveSurfaces != null
                && surface.Type == SurfaceType.Wall
                && emissiveSurfaces.Contains(surface);
            WriteSurfaceQuad(surface, resolved.LayerIndex, isEmissiveWall, ao0, ao1, ao2, ao3, vertices, baseVertex, out var bounds);
            chunkBounds = chunkBounds.Union(bounds);

            if (!bucketIndices.TryGetValue(resolved.Bucket, out var idxList))
            {
                idxList = new List<uint>(64);
                bucketIndices.Add(resolved.Bucket, idxList);
            }
            if (idxList.Count == 0)
                bucketOrder.Add(resolved.Bucket);

            // Match Classic IndexBuffer winding: (0, 1, 2) and (3, 0, 2).
            uint bv = (uint)baseVertex;
            idxList.Add(bv + 0);
            idxList.Add(bv + 1);
            idxList.Add(bv + 2);
            idxList.Add(bv + 3);
            idxList.Add(bv + 0);
            idxList.Add(bv + 2);

            vOut += 4;
        }

        int iOut = 0;
        for (int b = 0; b < bucketOrder.Count; b++)
        {
            var bucket = bucketOrder[b];
            var idxList = bucketIndices[bucket];
            if (idxList.Count == 0)
                continue;

            int first = iOut;
            idxList.CopyTo(indices, iOut);
            iOut += idxList.Count;
            chunk.DrawRanges.Add(new BatchDrawRange(bucket, first, idxList.Count));
        }

        chunk.QuadCount = vOut / 4;
        chunk.Bounds = chunkBounds;

        if (vOut == 0 || iOut == 0)
            return;

        chunk.EnsureGlBuffersAndBind(gl);
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, chunk.Vbo);
        gl.BindBuffer(BufferTargetARB.ElementArrayBuffer, chunk.Ebo);
        unsafe
        {
            fixed (SurfaceVertex* vPtr = vertices)
                gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(vOut * Marshal.SizeOf<SurfaceVertex>()), vPtr, BufferUsageARB.StaticDraw);
            fixed (uint* iPtr = indices)
                gl.BufferData(BufferTargetARB.ElementArrayBuffer, (nuint)(iOut * sizeof(uint)), iPtr, BufferUsageARB.StaticDraw);
        }
        vaoBound = true;
    }

    void RebuildAggregateState()
    {
        activeSurfaces.Clear();
        activeKeys.Clear();
        activeLayers.Clear();
        activeLayerSet.Clear();

        int totalQuads = 0;
        var totalBounds = SceneBounds3D.Empty;

        for (int c = 0; c < chunkList.Count; c++)
        {
            var chunk = chunkList[c];
            totalQuads += chunk.QuadCount;
            totalBounds = totalBounds.Union(chunk.Bounds);

            var chunkSurfs = chunk.ActiveSurfaces;
            var chunkKeys = chunk.ActiveKeys;
            for (int i = 0; i < chunkSurfs.Count; i++)
            {
                activeSurfaces.Add(chunkSurfs[i]);
                activeKeys.Add(chunkKeys[i]);
            }

            var chunkLayers = chunk.ActiveLayers;
            for (int i = 0; i < chunkLayers.Count; i++)
            {
                var layer = chunkLayers[i];
                if (activeLayerSet.Add(layer))
                    activeLayers.Add(layer);
            }
        }

        QuadCount = totalQuads;
        Bounds = totalBounds;
    }

    static void WriteSurfaceQuad(
        ISurface3D surface,
        int layerIndex,
        bool isEmissiveWall,
        float ao0, float ao1, float ao2, float ao3,
        SurfaceVertex[] dst,
        int offset,
        out SceneBounds3D bounds)
    {
        float x = surface.X;
        float y = surface.Y;
        float z = surface.Z;
        float w = surface.Width;
        float h = surface.Height;

        float x0 = x, y0 = y, z0 = z;
        float x1 = x, y1 = y, z1 = z;
        float x2 = x, y2 = y, z2 = z;
        float x3 = x, y3 = y, z3 = z;
        float nx = 0, ny = 1, nz = 0;

        float repU = surface.TextureWidth > 0 ? (float)surface.MappedTextureWidth / surface.TextureWidth : 1.0f;
        float repV = surface.TextureHeight > 0 ? (float)surface.MappedTextureHeight / surface.TextureHeight : 1.0f;

        float u0 = 0, v0 = 0;
        float u1 = 0, v1 = 0;
        float u2 = 0, v2 = 0;
        float u3 = 0, v3 = 0;

        switch (surface.Type)
        {
            case SurfaceType.Floor:
                x1 = x;     y1 = y; z1 = z + h;
                x2 = x + w; y2 = y; z2 = z + h;
                x3 = x + w; y3 = y; z3 = z;
                nx = 0; ny = 1; nz = 0;
                u0 = 0.0f; v0 = repV;
                u1 = 0.0f; v1 = 0.0f;
                u2 = repU; v2 = 0.0f;
                u3 = repU; v3 = repV;
                break;

            case SurfaceType.Ceiling:
                x1 = x;     y1 = y; z1 = z - h;
                x2 = x + w; y2 = y; z2 = z - h;
                x3 = x + w; y3 = y; z3 = z;
                nx = 0; ny = -1; nz = 0;
                u0 = 0.0f; v0 = 0.0f;
                u1 = 0.0f; v1 = repV;
                u2 = repU; v2 = repV;
                u3 = repU; v3 = 0.0f;
                break;

            case SurfaceType.Wall:
                switch (surface.WallOrientation)
                {
                    case WallOrientation.Normal:
                        x1 = x + w; y1 = y;     z1 = z;
                        x2 = x + w; y2 = y - h; z2 = z;
                        x3 = x;     y3 = y - h; z3 = z;
                        nx = 0; ny = 0; nz = -1;
                        break;
                    case WallOrientation.Rotated90:
                        x1 = x; y1 = y;     z1 = z + w;
                        x2 = x; y2 = y - h; z2 = z + w;
                        x3 = x; y3 = y - h; z3 = z;
                        nx = 1; ny = 0; nz = 0;
                        break;
                    case WallOrientation.Rotated180:
                        x1 = x - w; y1 = y;     z1 = z;
                        x2 = x - w; y2 = y - h; z2 = z;
                        x3 = x;     y3 = y - h; z3 = z;
                        nx = 0; ny = 0; nz = 1;
                        break;
                    case WallOrientation.Rotated270:
                        x1 = x; y1 = y;     z1 = z - w;
                        x2 = x; y2 = y - h; z2 = z - w;
                        x3 = x; y3 = y - h; z3 = z;
                        nx = -1; ny = 0; nz = 0;
                        break;
                }
                u0 = repU; v0 = 0.0f;
                u1 = 0.0f; v1 = 0.0f;
                u2 = 0.0f; v2 = repV;
                u3 = repU; v3 = repV;
                break;
        }

        // bit 0: alpha-cutout enabled (all walls can carry keyed/transparent holes; floor/ceiling are opaque)
        // bit 1: floor surface marker
        // bit 2: ceiling surface marker
        // bit 3: verified emissive wall surface marker (animated sconce or compact night window)
        uint flags = (surface.Alpha || surface.Type == SurfaceType.Wall) ? 1u : 0u;
        if (surface.Type == SurfaceType.Floor)
            flags |= 2u;
        else if (surface.Type == SurfaceType.Ceiling)
            flags |= 4u;
        if (isEmissiveWall)
            flags |= 8u;
        float texLayer = layerIndex;

        dst[offset + 0] = new SurfaceVertex
        {
            PosX = x0, PosY = y0, PosZ = z0,
            NormalX = nx, NormalY = ny, NormalZ = nz,
            UvX = u0, UvY = v0, TexLayer = texLayer, Flags = flags, Ao = ao0
        };
        dst[offset + 1] = new SurfaceVertex
        {
            PosX = x1, PosY = y1, PosZ = z1,
            NormalX = nx, NormalY = ny, NormalZ = nz,
            UvX = u1, UvY = v1, TexLayer = texLayer, Flags = flags, Ao = ao1
        };
        dst[offset + 2] = new SurfaceVertex
        {
            PosX = x2, PosY = y2, PosZ = z2,
            NormalX = nx, NormalY = ny, NormalZ = nz,
            UvX = u2, UvY = v2, TexLayer = texLayer, Flags = flags, Ao = ao2
        };
        dst[offset + 3] = new SurfaceVertex
        {
            PosX = x3, PosY = y3, PosZ = z3,
            NormalX = nx, NormalY = ny, NormalZ = nz,
            UvX = u3, UvY = v3, TexLayer = texLayer, Flags = flags, Ao = ao3
        };

        float minX = Math.Min(Math.Min(x0, x1), Math.Min(x2, x3));
        float minY = Math.Min(Math.Min(y0, y1), Math.Min(y2, y3));
        float minZ = Math.Min(Math.Min(z0, z1), Math.Min(z2, z3));
        float maxX = Math.Max(Math.Max(x0, x1), Math.Max(x2, x3));
        float maxY = Math.Max(Math.Max(y0, y1), Math.Max(y2, y3));
        float maxZ = Math.Max(Math.Max(z0, z1), Math.Max(z2, z3));
        bounds = new SceneBounds3D(minX, minY, minZ, maxX, maxY, maxZ);
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;

        var gl = state.Gl;
        for (int i = 0; i < chunkList.Count; i++)
            chunkList[i].Dispose(gl);

        chunkList.Clear();
        chunks.Clear();
        dirtyChunks.Clear();
        surfaceRecords.Clear();
        wallEndpointMap.Clear();
        activeSurfaces.Clear();
        activeKeys.Clear();
        activeLayers.Clear();
        activeLayerSet.Clear();
        drawGroupsByBucket.Clear();
        activeDrawBuckets.Clear();
        bucketIndices.Clear();
        bucketOrder.Clear();
        scratchEnsureKeys.Clear();
        scratchChunkLayerSet.Clear();
        vertices = [];
        indices = [];

        QuadCount = 0;
        VisibleChunks = 0;
        CulledChunks = 0;
        VisibleQuads = 0;
        DrawCalls = 0;
        Bounds = SceneBounds3D.Empty;
    }
}
#endif
