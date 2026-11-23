#if !GLES
using System;
using System.Runtime.InteropServices;

namespace Ambermoon.Renderer.OpenGL.Experimental;

using Render;

internal readonly record struct SceneBounds3D(float MinX, float MinY, float MinZ, float MaxX, float MaxY, float MaxZ)
{
    public static SceneBounds3D Empty => new(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity,
        float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);

    public bool IsEmpty => MinX > MaxX;

    public SceneBounds3D Union(in SceneBounds3D other)
    {
        if (IsEmpty) return other;
        if (other.IsEmpty) return this;
        return new(
            Math.Min(MinX, other.MinX), Math.Min(MinY, other.MinY), Math.Min(MinZ, other.MinZ),
            Math.Max(MaxX, other.MaxX), Math.Max(MaxY, other.MaxY), Math.Max(MaxZ, other.MaxZ));
    }
}

internal readonly record struct TextureCacheContext(
    uint AtlasGlId,
    uint PaletteGlId,
    ulong PalReplaceHash,
    byte SkyColorKey,
    uint SkyReplaceRgba,
    Texture3DFilterMode FilterMode,
    bool HasCeiling);

internal readonly record struct BatchDrawRange(TextureArrayBucket Bucket, int FirstIndex, int IndexCount);

[StructLayout(LayoutKind.Sequential)]
internal struct SurfaceVertex
{
    public float PosX, PosY, PosZ;
    public float NormalX, NormalY, NormalZ;
    public float UvX, UvY;
    public float TexLayer;
    public uint Flags;
    public float Ao;
}

/// <summary>
/// Builds and maintains spatially chunked static/semi-static 3D GPU meshes
/// (floor/ceiling and walls) and a GPU-instanced billboard batch from live
/// <see cref="ISurface3D"/> instances.
/// </summary>
internal sealed class Scene3DBuilder : IScene3DObserver, IDisposable
{
    public ChunkedSurfaceBatch FloorCeilingBatch { get; }
    public ChunkedSurfaceBatch WallBatch { get; }
    public InstancedBillboardBatch BillboardBatch { get; }

    public int FloorCeilingQuadCount => FloorCeilingBatch.QuadCount;
    public int WallQuadCount => WallBatch.QuadCount;
    public int BillboardQuadCount => BillboardBatch.QuadCount;
    public int FloorCeilingRebuilds => FloorCeilingBatch.RebuildCount;
    public int WallRebuilds => WallBatch.RebuildCount;
    public int BillboardRebuilds => BillboardBatch.RebuildCount;

    public Scene3DBuilder(State state)
    {
        FloorCeilingBatch = new ChunkedSurfaceBatch(state);
        WallBatch = new ChunkedSurfaceBatch(state);
        BillboardBatch = new InstancedBillboardBatch(state);
    }

    public void OnSurfaceAdded(Layer layer, ISurface3D surface)
    {
        switch (layer)
        {
            case Layer.Map3DCeiling:
                FloorCeilingBatch.Add(surface);
                break;
            case Layer.Map3D:
                WallBatch.Add(surface);
                break;
            case Layer.Billboards3D:
                BillboardBatch.Add(surface);
                break;
        }
    }

    public void OnSurfaceRemoved(Layer layer, ISurface3D surface)
    {
        switch (layer)
        {
            case Layer.Map3DCeiling:
                FloorCeilingBatch.Remove(surface);
                break;
            case Layer.Map3D:
                WallBatch.Remove(surface);
                break;
            case Layer.Billboards3D:
                BillboardBatch.Remove(surface);
                break;
        }
    }

    public void OnSurfaceUpdated(Layer layer, ISurface3D surface)
    {
        switch (layer)
        {
            case Layer.Map3DCeiling:
                FloorCeilingBatch.Update(surface);
                break;
            case Layer.Map3D:
                WallBatch.Update(surface);
                break;
            case Layer.Billboards3D:
                BillboardBatch.Update(surface);
                break;
        }
    }

    public void OnTextureFactorChanged(Layer layer, uint textureFactor)
    {
        switch (layer)
        {
            case Layer.Map3DCeiling:
                FloorCeilingBatch.TextureFactor = textureFactor;
                FloorCeilingBatch.MarkAllDirty();
                break;
            case Layer.Map3D:
                WallBatch.TextureFactor = textureFactor;
                WallBatch.MarkAllDirty();
                break;
            case Layer.Billboards3D:
                BillboardBatch.TextureFactor = textureFactor;
                BillboardBatch.MarkAllDirty();
                break;
        }
    }

    public void Dispose()
    {
        FloorCeilingBatch.Dispose();
        WallBatch.Dispose();
        BillboardBatch.Dispose();
    }
}
#endif
