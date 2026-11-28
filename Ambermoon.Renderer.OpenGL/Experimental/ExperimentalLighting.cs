#if !GLES
using Silk.NET.OpenGL;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace Ambermoon.Renderer.OpenGL.Experimental;

using Render;
using Texture = Ambermoon.Renderer.OpenGL.Texture;

internal readonly record struct StaticSceneLight(
    float X,
    float Y,
    float Z,
    float Radius,
    float R,
    float G,
    float B,
    float BaseIntensity,
    float FlickerAmount,
    float PhaseSeed,
    bool IsCoolMagic);

internal struct FrameLightingUniforms
{
    public Vector3 SunDir;
    public Vector3 SunColor;
    public Vector3 SkyAmbient;
    public Vector3 GroundAmbient;
    public Vector4 PlayerLightPosRadius;
    public Vector4 PlayerLightColorIntensity;
    public Vector3 ShadowTint;
    public Vector3 HighlightTint;
    public Vector4 EnvParams; // x = aoStrength, y = splitStrength, z = fogHeightFalloff, w = emissiveFogResist
    public float FogExpDensityScale;
    public int ActivePointLightCount;
    public float[] PointLightPosRadius;     // 16 * 4 floats
    public float[] PointLightColorIntensity; // 16 * 4 floats
}

/// <summary>
/// Manages baked wall/floor/ceiling contact AO, soft billboard floor shadows (<c>GL_RG8</c>),
/// automatic emissive point light extraction (torches, candles, lava, arcane runes, lit windows),
/// and per-environment atmospheric lighting + split-toning uniforms for the Experimental 3D pass.
/// </summary>
internal sealed class SceneLightingEngine : IDisposable
{
    public const int MaxShaderPointLights = 16;

    readonly State state;
    readonly List<StaticSceneLight> billboardLights = new(32);
    readonly List<StaticSceneLight> wallLights = new(32);
    readonly Dictionary<ISurface3D, StaticSceneLight> latchedBillboardLights = new();
    readonly Dictionary<ISurface3D, StaticSceneLight> latchedWallLights = new();
    readonly HashSet<ISurface3D> liveSurfaceScratch = new();
    readonly List<ISurface3D> staleSurfaceScratch = new();
    readonly HashSet<ISurface3D> emissiveBillboards = new();
    readonly HashSet<ISurface3D> nextEmissiveBillboards = new();
    readonly HashSet<ISurface3D> emissiveWalls = new();
    readonly HashSet<ISurface3D> nextEmissiveWalls = new();
    readonly List<(StaticSceneLight Light, float DistSq)> candidateLights = new(64);
    readonly float[] pointPosRadius = new float[MaxShaderPointLights * 4];
    readonly float[] pointColorIntensity = new float[MaxShaderPointLights * 4];

    uint aoShadowTex;
    int aoWidth;
    int aoHeight;
    int aoAllocatedWidth;
    int aoAllocatedHeight;
    float aoMinX;
    float aoMinZ;
    float aoInvSpanX = 1.0f;
    float aoInvSpanZ = 1.0f;
    bool aoValid;

    uint wallOcclusionTex;
    int occWidth;
    int occHeight;
    int occAllocatedWidth;
    int occAllocatedHeight;
    float occOriginX;
    float occOriginZ;
    float occBlockSize = 1.0f;
    float occInvBlockSize = 1.0f;
    bool occValid;
    byte[] wallOcclusionData = [];

    byte[] northAo = [];
    byte[] southAo = [];
    byte[] eastAo = [];
    byte[] westAo = [];
    byte[] staticWallAo = [];
    byte[] dynamicShadow = [];
    byte[] uploadRg = [];

    int lastWallVersion = -1;
    int lastBillboardVersion = -1;
    ulong lastDynamicShadowHash = 0;
    Environment3DKind lastLightEnvKind = (Environment3DKind)(-1);
    float lastLightDaylight = -1.0f;
    ulong lastTextureEpoch = 0;

    bool disposed;

    public uint AoShadowTextureId => aoShadowTex;
    public Vector4 AoMapBounds => new(aoMinX, aoMinZ, aoInvSpanX, aoInvSpanZ);
    public Size AoMapSize => new(aoWidth, aoHeight);
    public int AoRebuilds { get; private set; }
    public uint WallOcclusionTextureId => wallOcclusionTex;
    public Vector4 WallOcclusionParams => new(occOriginX, occOriginZ, occInvBlockSize, occBlockSize);
    public Size WallOcclusionSize => new(occWidth, occHeight);
    public int WallOcclusionRebuilds { get; private set; }
    public IReadOnlySet<ISurface3D> EmissiveBillboards => emissiveBillboards;
    public int EmissiveSetVersion { get; private set; }
    public IReadOnlySet<ISurface3D> EmissiveWalls => emissiveWalls;
    public int EmissiveWallsVersion { get; private set; }
    public int ExtractedBillboardLights => billboardLights.Count;
    public int ExtractedWallLights => wallLights.Count;
    public int ActivePointLightCount { get; private set; }

    public SceneLightingEngine(State state)
    {
        this.state = state;
        var gl = state.Gl;
        aoShadowTex = gl.GenTexture();
        gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        gl.ActiveTexture(GLEnum.Texture0);
        gl.BindTexture(TextureTarget.Texture2D, aoShadowTex);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
        byte[] white = [255, 255, 0, 0];
        unsafe
        {
            fixed (byte* ptr = white)
                gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.RG8, 1, 1, 0, PixelFormat.RG, PixelType.UnsignedByte, ptr);
        }
        aoAllocatedWidth = 1;
        aoAllocatedHeight = 1;

        wallOcclusionTex = gl.GenTexture();
        gl.BindTexture(TextureTarget.Texture2D, wallOcclusionTex);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
        byte[] emptyOcc = [0];
        unsafe
        {
            fixed (byte* ptr = emptyOcc)
                gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.R8, 1, 1, 0, PixelFormat.Red, PixelType.UnsignedByte, ptr);
        }
        occAllocatedWidth = 1;
        occAllocatedHeight = 1;

        gl.BindTexture(TextureTarget.Texture2D, 0);
        Texture.InvalidateActiveTexture();
    }

    static ulong ComputeDynamicShadowHash(IReadOnlyList<ISurface3D> bbSurfaces, in Scene3DEnvironment env)
    {
        float block = Math.Max(0.25f, env.BlockSize);
        float wallH = Math.Max(0.25f, env.WallHeight);
        ulong hash = 14695981039346656037UL;
        for (int i = 0; i < bbSurfaces.Count; i++)
        {
            var surf = bbSurfaces[i];
            if (!surf.Visible || surf.Type != SurfaceType.Billboard)
                continue;
            float bottomY = surf.Y - surf.Height;
            if (bottomY > 0.22f * wallH || surf.Width < 0.12f * block)
                continue;

            hash = (hash ^ (uint)BitConverter.SingleToInt32Bits(surf.X)) * 1099511628211UL;
            hash = (hash ^ (uint)BitConverter.SingleToInt32Bits(surf.Y)) * 1099511628211UL;
            hash = (hash ^ (uint)BitConverter.SingleToInt32Bits(surf.Z)) * 1099511628211UL;
            hash = (hash ^ (uint)BitConverter.SingleToInt32Bits(surf.Width)) * 1099511628211UL;
            hash = (hash ^ (uint)BitConverter.SingleToInt32Bits(surf.Height)) * 1099511628211UL;
        }
        return hash;
    }

    public FrameLightingUniforms PrepareFrame(
        ChunkedSurfaceBatch floorCeilingBatch,
        ChunkedSurfaceBatch wallBatch,
        InstancedBillboardBatch billboardBatch,
        ExperimentalTextureCache textureCache,
        Experimental3DState uniforms,
        Vector3 cameraWorldPos,
        float elapsedSeconds)
    {
        var env = uniforms.Environment;
        bool wallsChanged = wallBatch.ContentVersion != lastWallVersion;
        bool bbChanged = billboardBatch.ContentVersion != lastBillboardVersion;
        bool epochChanged = textureCache.CacheEpoch != lastTextureEpoch;

        bool needAoRebuild = wallsChanged || !aoValid;
        ulong shadowHash = lastDynamicShadowHash;
        if (bbChanged || needAoRebuild)
        {
            shadowHash = ComputeDynamicShadowHash(billboardBatch.ActiveSurfaces, env);
            if (shadowHash != lastDynamicShadowHash)
                needAoRebuild = true;
        }

        if (needAoRebuild)
        {
            RebuildAoShadowMap(floorCeilingBatch, wallBatch, billboardBatch, env, forceStaticRebuild: wallsChanged || !aoValid);
            lastDynamicShadowHash = shadowHash;
        }

        float desiredOccBlock = Math.Max(0.25f, env.BlockSize);
        int desiredOccW = Math.Clamp(env.MapWidth, 1, 128);
        int desiredOccH = Math.Clamp(env.MapHeight, 1, 128);
        float desiredOccOriginZ = -env.MapHeight * desiredOccBlock;
        if (wallsChanged || !occValid
            || desiredOccW != occWidth || desiredOccH != occHeight
            || MathF.Abs(desiredOccBlock - occBlockSize) > 1e-4f
            || MathF.Abs(desiredOccOriginZ - occOriginZ) > 1e-4f)
        {
            RebuildWallOcclusionMap(wallBatch.ActiveSurfaces, env);
        }

        if (wallsChanged || bbChanged || epochChanged ||
            env.Kind != lastLightEnvKind || MathF.Abs(env.DaylightFactor - lastLightDaylight) > 0.20f)
        {
            ExtractStaticLights(wallBatch, billboardBatch, textureCache, env);
            lastLightEnvKind = env.Kind;
            lastLightDaylight = env.DaylightFactor;
            lastTextureEpoch = textureCache.CacheEpoch;
        }

        lastWallVersion = wallBatch.ContentVersion;
        lastBillboardVersion = billboardBatch.ContentVersion;

        SelectFrameLights(cameraWorldPos, env, elapsedSeconds);
        return BuildFrameUniforms(uniforms, cameraWorldPos, elapsedSeconds);
    }

    public void BindAoShadowMap(int textureUnit = 1)
    {
        var gl = state.Gl;
        gl.ActiveTexture(GLEnum.Texture0 + textureUnit);
        gl.BindTexture(TextureTarget.Texture2D, aoShadowTex);
        Texture.InvalidateActiveTexture();
    }

    public void BindWallOcclusionMap(int textureUnit = 2)
    {
        var gl = state.Gl;
        gl.ActiveTexture(GLEnum.Texture0 + textureUnit);
        gl.BindTexture(TextureTarget.Texture2D, wallOcclusionTex);
        Texture.InvalidateActiveTexture();
    }

    void RebuildWallOcclusionMap(IReadOnlyList<ISurface3D> wallSurfaces, in Scene3DEnvironment env)
    {
        occBlockSize = Math.Max(0.25f, env.BlockSize);
        occInvBlockSize = 1.0f / occBlockSize;
        occWidth = Math.Clamp(env.MapWidth, 1, 128);
        occHeight = Math.Clamp(env.MapHeight, 1, 128);
        occOriginX = 0.0f;
        occOriginZ = -env.MapHeight * occBlockSize;

        int count = occWidth * occHeight;
        if (wallOcclusionData.Length < count)
            wallOcclusionData = new byte[count];
        Array.Clear(wallOcclusionData, 0, count);

        void SetBit(int x, int z, byte bit)
        {
            if ((uint)x < (uint)occWidth && (uint)z < (uint)occHeight)
                wallOcclusionData[z * occWidth + x] |= bit;
        }

        for (int i = 0; i < wallSurfaces.Count; i++)
        {
            var wall = wallSurfaces[i];
            if (!wall.Visible || wall.Type != SurfaceType.Wall || wall.Alpha)
                continue;

            ChunkedSurfaceBatch.GetWallSegment(wall, out float e0x, out float e0z, out float e1x, out float e1z, out float nx, out float nz);
            float cellX = 0.5f * (e0x + e1x) - 0.1f * nx * occBlockSize;
            float cellZ = 0.5f * (e0z + e1z) - 0.1f * nz * occBlockSize;
            int gx = (int)MathF.Floor((cellX - occOriginX) * occInvBlockSize);
            int gz = (int)MathF.Floor((cellZ - occOriginZ) * occInvBlockSize);

            switch (wall.WallOrientation)
            {
                case WallOrientation.Normal:
                    // -Z face: bit 1 (-Z) on (gx, gz) AND bit 2 (+Z) on (gx, gz - 1)
                    SetBit(gx, gz, 1);
                    SetBit(gx, gz - 1, 2);
                    break;
                case WallOrientation.Rotated180:
                    // +Z face: bit 2 (+Z) on (gx, gz) AND bit 1 (-Z) on (gx, gz + 1)
                    SetBit(gx, gz, 2);
                    SetBit(gx, gz + 1, 1);
                    break;
                case WallOrientation.Rotated90:
                    // +X face: bit 4 (+X) on (gx, gz) AND bit 8 (-X) on (gx + 1, gz)
                    SetBit(gx, gz, 4);
                    SetBit(gx + 1, gz, 8);
                    break;
                case WallOrientation.Rotated270:
                    // -X face: bit 8 (-X) on (gx, gz) AND bit 4 (+X) on (gx - 1, gz)
                    SetBit(gx, gz, 8);
                    SetBit(gx - 1, gz, 4);
                    break;
            }
        }

        var gl = state.Gl;
        gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        gl.ActiveTexture(GLEnum.Texture0);
        gl.BindTexture(TextureTarget.Texture2D, wallOcclusionTex);
        unsafe
        {
            fixed (byte* ptr = wallOcclusionData)
            {
                if (occAllocatedWidth == occWidth && occAllocatedHeight == occHeight)
                {
                    gl.TexSubImage2D(TextureTarget.Texture2D, 0, 0, 0,
                        (uint)occWidth, (uint)occHeight, PixelFormat.Red, PixelType.UnsignedByte, ptr);
                }
                else
                {
                    gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.R8,
                        (uint)occWidth, (uint)occHeight, 0, PixelFormat.Red, PixelType.UnsignedByte, ptr);
                    occAllocatedWidth = occWidth;
                    occAllocatedHeight = occHeight;
                }
            }
        }
        gl.BindTexture(TextureTarget.Texture2D, 0);
        Texture.InvalidateActiveTexture();

        occValid = true;
        WallOcclusionRebuilds++;
    }

    void RebuildAoShadowMap(
        ChunkedSurfaceBatch floorCeilingBatch,
        ChunkedSurfaceBatch wallBatch,
        InstancedBillboardBatch billboardBatch,
        in Scene3DEnvironment env,
        bool forceStaticRebuild)
    {
        var bounds = !wallBatch.Bounds.IsEmpty
            ? wallBatch.Bounds
            : !floorCeilingBatch.Bounds.IsEmpty
                ? floorCeilingBatch.Bounds
                : new SceneBounds3D(0.0f, 0.0f, -env.MapHeight * env.BlockSize, env.MapWidth * env.BlockSize, env.WallHeight, 0.0f);

        float block = Math.Max(0.25f, env.BlockSize);
        float pad = block;
        float minX = bounds.MinX - pad;
        float minZ = bounds.MinZ - pad;
        float maxX = bounds.MaxX + pad;
        float maxZ = bounds.MaxZ + pad;
        float spanX = Math.Max(block, maxX - minX);
        float spanZ = Math.Max(block, maxZ - minZ);

        // 8 texels per block gives smooth sub-block contact AO gradients on normal maps (capped at 512).
        int desiredW = Math.Clamp((int)MathF.Ceiling(spanX / block * 8.0f), 16, 512);
        int desiredH = Math.Clamp((int)MathF.Ceiling(spanZ / block * 8.0f), 16, 512);

        bool sizeChanged = desiredW != aoWidth || desiredH != aoHeight;
        bool boundsChanged = MathF.Abs(minX - aoMinX) > 0.01f || MathF.Abs(minZ - aoMinZ) > 0.01f ||
            MathF.Abs((1.0f / spanX) - aoInvSpanX) > 1e-5f || MathF.Abs((1.0f / spanZ) - aoInvSpanZ) > 1e-5f;

        if (sizeChanged || boundsChanged || forceStaticRebuild)
        {
            aoWidth = desiredW;
            aoHeight = desiredH;
            aoMinX = minX;
            aoMinZ = minZ;
            aoInvSpanX = 1.0f / spanX;
            aoInvSpanZ = 1.0f / spanZ;

            int count = aoWidth * aoHeight;
            if (staticWallAo.Length < count)
            {
                northAo = new byte[count];
                southAo = new byte[count];
                eastAo = new byte[count];
                westAo = new byte[count];
                staticWallAo = new byte[count];
                dynamicShadow = new byte[count];
                uploadRg = new byte[count * 2];
            }

            BakeStaticWallAo(wallBatch.ActiveSurfaces, block);
        }

        BakeDynamicBillboardShadows(billboardBatch.ActiveSurfaces, env);

        int total = aoWidth * aoHeight;
        for (int i = 0; i < total; i++)
        {
            uploadRg[i * 2 + 0] = staticWallAo[i];
            uploadRg[i * 2 + 1] = dynamicShadow[i];
        }

        var gl = state.Gl;
        gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        gl.ActiveTexture(GLEnum.Texture0);
        gl.BindTexture(TextureTarget.Texture2D, aoShadowTex);
        unsafe
        {
            fixed (byte* ptr = uploadRg)
            {
                if (aoAllocatedWidth == aoWidth && aoAllocatedHeight == aoHeight)
                {
                    gl.TexSubImage2D(TextureTarget.Texture2D, 0, 0, 0,
                        (uint)aoWidth, (uint)aoHeight, PixelFormat.RG, PixelType.UnsignedByte, ptr);
                }
                else
                {
                    gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.RG8,
                        (uint)aoWidth, (uint)aoHeight, 0, PixelFormat.RG, PixelType.UnsignedByte, ptr);
                    aoAllocatedWidth = aoWidth;
                    aoAllocatedHeight = aoHeight;
                }
            }
        }
        gl.BindTexture(TextureTarget.Texture2D, 0);
        Texture.InvalidateActiveTexture();

        aoValid = true;
        AoRebuilds++;
    }

    void BakeStaticWallAo(IReadOnlyList<ISurface3D> wallSurfaces, float block)
    {
        int total = aoWidth * aoHeight;
        Array.Fill(northAo, (byte)255, 0, total);
        Array.Fill(southAo, (byte)255, 0, total);
        Array.Fill(eastAo, (byte)255, 0, total);
        Array.Fill(westAo, (byte)255, 0, total);

        float aoReach = 0.42f * block;
        float spanX = 1.0f / aoInvSpanX;
        float spanZ = 1.0f / aoInvSpanZ;
        float texelSizeX = spanX / aoWidth;
        float texelSizeZ = spanZ / aoHeight;
        float pad = aoReach + Math.Max(texelSizeX, texelSizeZ);

        for (int i = 0; i < wallSurfaces.Count; i++)
        {
            var wall = wallSurfaces[i];
            if (!wall.Visible || wall.Type != SurfaceType.Wall)
                continue;

            ChunkedSurfaceBatch.GetWallSegment(wall, out float e0x, out float e0z, out float e1x, out float e1z, out float nx, out float nz);
            float dx = e1x - e0x;
            float dz = e1z - e0z;
            float len = MathF.Sqrt(dx * dx + dz * dz);
            if (len < 1e-4f)
                continue;

            float txDir = dx / len;
            float tzDir = dz / len;

            float reachMinX = Math.Min(Math.Min(e0x, e1x), Math.Min(e0x + nx * aoReach, e1x + nx * aoReach)) - texelSizeX;
            float reachMaxX = Math.Max(Math.Max(e0x, e1x), Math.Max(e0x + nx * aoReach, e1x + nx * aoReach)) + texelSizeX;
            float reachMinZ = Math.Min(Math.Min(e0z, e1z), Math.Min(e0z + nz * aoReach, e1z + nz * aoReach)) - texelSizeZ;
            float reachMaxZ = Math.Max(Math.Max(e0z, e1z), Math.Max(e0z + nz * aoReach, e1z + nz * aoReach)) + texelSizeZ;

            int tx0 = Math.Clamp((int)MathF.Floor((reachMinX - aoMinX) * aoInvSpanX * aoWidth), 0, aoWidth - 1);
            int tx1 = Math.Clamp((int)MathF.Ceiling((reachMaxX - aoMinX) * aoInvSpanX * aoWidth), 0, aoWidth - 1);
            int tz0 = Math.Clamp((int)MathF.Floor((reachMinZ - aoMinZ) * aoInvSpanZ * aoHeight), 0, aoHeight - 1);
            int tz1 = Math.Clamp((int)MathF.Ceiling((reachMaxZ - aoMinZ) * aoInvSpanZ * aoHeight), 0, aoHeight - 1);

            byte[] targetAxis = wall.WallOrientation switch
            {
                WallOrientation.Normal => northAo,
                WallOrientation.Rotated90 => eastAo,
                WallOrientation.Rotated180 => southAo,
                _ => westAo,
            };

            float baseAo = wall.Alpha ? 0.85f : 0.62f;

            for (int tz = tz0; tz <= tz1; tz++)
            {
                float wz = aoMinZ + (tz + 0.5f) / aoHeight * spanZ;
                int row = tz * aoWidth;
                float relZ = wz - e0z;

                for (int tx = tx0; tx <= tx1; tx++)
                {
                    float wx = aoMinX + (tx + 0.5f) / aoWidth * spanX;
                    float relX = wx - e0x;

                    float dN = relX * nx + relZ * nz;
                    if (dN < -0.05f * block || dN >= aoReach)
                        continue;

                    float dT = relX * txDir + relZ * tzDir;
                    float endDist = dT < 0.0f ? -dT : (dT > len ? dT - len : 0.0f);
                    if (endDist >= aoReach)
                        continue;

                    float perpDist = Math.Max(0.0f, dN);
                    float dist = MathF.Sqrt(perpDist * perpDist + endDist * endDist);
                    if (dist >= aoReach)
                        continue;

                    float t = dist / aoReach;
                    float smooth = t * t * (3.0f - 2.0f * t);
                    float aoVal = baseAo + (1.0f - baseAo) * smooth;
                    byte valByte = (byte)Math.Clamp((int)(aoVal * 255.0f + 0.5f), 0, 255);
                    int idx = row + tx;
                    if (valByte < targetAxis[idx])
                        targetAxis[idx] = valByte;
                }
            }
        }

        // Combine perpendicular wall directions multiplicatively without double-darkening colinear seams.
        const float inv255 = 1.0f / 255.0f;
        for (int i = 0; i < total; i++)
        {
            float f = (northAo[i] * inv255) * (southAo[i] * inv255) * (eastAo[i] * inv255) * (westAo[i] * inv255);
            staticWallAo[i] = (byte)Math.Clamp((int)(f * 255.0f + 0.5f), 0, 255);
        }
    }

    void BakeDynamicBillboardShadows(IReadOnlyList<ISurface3D> bbSurfaces, in Scene3DEnvironment env)
    {
        int total = aoWidth * aoHeight;
        Array.Fill(dynamicShadow, (byte)255, 0, total);

        float block = Math.Max(0.25f, env.BlockSize);
        float wallH = Math.Max(0.25f, env.WallHeight);
        float spanX = 1.0f / aoInvSpanX;
        float spanZ = 1.0f / aoInvSpanZ;

        for (int i = 0; i < bbSurfaces.Count; i++)
        {
            var surf = bbSurfaces[i];
            if (!surf.Visible || surf.Type != SurfaceType.Billboard)
                continue;

            float bottomY = surf.Y - surf.Height;
            // Skip overhead ceiling props (chandeliers/banners/stalactites) that don't touch the floor.
            if (bottomY > 0.22f * wallH)
                continue;
            if (surf.Width < 0.12f * block)
                continue;

            float radius = Math.Clamp(0.40f * surf.Width, 0.15f * block, 0.48f * block);
            float radiusSq = radius * radius;
            float depth = Math.Clamp(0.22f + 0.24f * (surf.Width / block), 0.22f, 0.44f);

            int tx0 = Math.Clamp((int)MathF.Floor((surf.X - radius - aoMinX) * aoInvSpanX * aoWidth), 0, aoWidth - 1);
            int tx1 = Math.Clamp((int)MathF.Ceiling((surf.X + radius - aoMinX) * aoInvSpanX * aoWidth), 0, aoWidth - 1);
            int tz0 = Math.Clamp((int)MathF.Floor((surf.Z - radius - aoMinZ) * aoInvSpanZ * aoHeight), 0, aoHeight - 1);
            int tz1 = Math.Clamp((int)MathF.Ceiling((surf.Z + radius - aoMinZ) * aoInvSpanZ * aoHeight), 0, aoHeight - 1);

            for (int tz = tz0; tz <= tz1; tz++)
            {
                float wz = aoMinZ + (tz + 0.5f) / aoHeight * spanZ;
                float dz = wz - surf.Z;
                int row = tz * aoWidth;

                for (int tx = tx0; tx <= tx1; tx++)
                {
                    float wx = aoMinX + (tx + 0.5f) / aoWidth * spanX;
                    float dx = wx - surf.X;
                    float distSq = dx * dx + dz * dz;
                    if (distSq >= radiusSq)
                        continue;

                    float q = 1.0f - distSq / radiusSq;
                    float val = 1.0f - depth * (q * q);
                    byte valByte = (byte)Math.Clamp((int)(val * 255.0f + 0.5f), 0, 255);
                    int idx = row + tx;
                    if (valByte < dynamicShadow[idx])
                        dynamicShadow[idx] = valByte;
                }
            }
        }
    }

    void ExtractStaticLights(
        ChunkedSurfaceBatch wallBatch,
        InstancedBillboardBatch billboardBatch,
        ExperimentalTextureCache textureCache,
        in Scene3DEnvironment env)
    {
        billboardLights.Clear();
        wallLights.Clear();

        float block = Math.Max(0.25f, env.BlockSize);
        float wallH = Math.Max(0.25f, env.WallHeight);

        void PruneLatched(Dictionary<ISurface3D, StaticSceneLight> map)
        {
            if (map.Count == 0)
                return;
            staleSurfaceScratch.Clear();
            foreach (var key in map.Keys)
            {
                if (!liveSurfaceScratch.Contains(key))
                    staleSurfaceScratch.Add(key);
            }
            for (int k = 0; k < staleSurfaceScratch.Count; k++)
                map.Remove(staleSurfaceScratch[k]);
        }

        var bbSurfaces = billboardBatch.ActiveSurfaces;
        var bbKeys = billboardBatch.ActiveKeys;
        liveSurfaceScratch.Clear();
        nextEmissiveBillboards.Clear();
        for (int i = 0; i < bbSurfaces.Count; i++)
        {
            var surf = bbSurfaces[i];
            if (!surf.Visible)
                continue;
            if (surf.FrameCount > 1)
                liveSurfaceScratch.Add(surf);

            StaticSceneLight? detected = null;

            if (textureCache.TryGetEmissive(bbKeys[i], out var em) && em.OpaqueCount > 0)
            {
                float seed = MathF.Abs(MathF.Sin(surf.X * 12.9898f + surf.Z * 78.233f)) * 6.28318f;

                if (surf.Type == SurfaceType.BillboardFloor)
                {
                    if (em.WarmFireCount >= 12)
                    {
                        float cr = 0.68f + 0.32f * em.WarmR;
                        float cg = 0.36f * (0.5f + 0.5f * em.WarmG);
                        float cb = 0.12f * (0.5f + 0.5f * em.WarmB);
                        detected = new StaticSceneLight(
                            surf.X, Math.Max(0.18f * wallH, surf.Y + 0.15f * wallH), surf.Z,
                            3.6f * block, cr, cg, cb, 0.72f, 0.045f, seed, false);
                    }
                    else if (em.CoolBrightCount >= 14)
                    {
                        detected = new StaticSceneLight(
                            surf.X, Math.Max(0.18f * wallH, surf.Y + 0.15f * wallH), surf.Z,
                            3.0f * block, 0.35f + 0.55f * em.CoolR, 0.55f + 0.45f * em.CoolG, 0.75f + 0.25f * em.CoolB,
                            0.64f, 0.035f, seed, true);
                    }
                }
                else
                {
                    float warmFrac = (float)(em.WarmFireCount + em.WarmHotCount) / em.OpaqueCount;
                    bool isCompactAnimatedFlame = surf.FrameCount >= 4 && surf.Width <= 0.24f * block
                        && (em.WarmFireCount >= 2 || (em.WarmHotCount >= 16 && (float)em.WarmHotCount / em.OpaqueCount >= 0.10f));
                    bool isAnimatedFireWithCore = surf.FrameCount > 1 && em.WarmFireCount >= 3 && em.WarmHotCount >= 2
                        && (float)em.WarmFireCount / em.OpaqueCount <= 0.65f;
                    bool isOverheadFlame = surf.FrameCount >= 2 && surf.Y >= 0.68f * wallH && surf.Height < 0.75f * wallH
                        && (em.WarmFireCount >= 2 || (em.WarmHotCount >= 2 && warmFrac <= 0.35f));
                    bool isStaticFlame = surf.Width <= 0.24f * block && em.WarmFireCount >= 3 && em.WarmHotCount >= 3
                        && warmFrac <= 0.22f;

                    if (isCompactAnimatedFlame || isAnimatedFireWithCore || isOverheadFlame || isStaticFlame)
                    {
                        bool overhead = surf.Y >= 0.68f * wallH && surf.Height < 0.75f * wallH;
                        float lightY = Math.Clamp(surf.Y - surf.Height * em.WarmCentroidY, 0.15f * wallH, 0.90f * wallH);
                        float cr = 0.84f + 0.16f * em.WarmR;
                        float cg = 0.60f + 0.22f * em.WarmG;
                        float cb = 0.26f + 0.14f * em.WarmB;
                        float radius = overhead ? 4.2f * block : 3.5f * block;
                        float intensity = overhead ? 0.56f : 0.62f;
                        float flicker = overhead ? 0.032f : 0.050f;
                        detected = new StaticSceneLight(
                            surf.X, lightY, surf.Z, radius, cr, cg, cb, intensity, flicker, seed, false);
                    }
                    else
                    {
                        float coolFrac = (float)em.CoolBrightCount / em.OpaqueCount;
                        bool isMagicGlow = ((surf.FrameCount > 1 && em.CoolBrightCount >= 6 && coolFrac <= 0.70f)
                            || (em.CoolBrightCount >= 18 && coolFrac <= 0.28f))
                            && em.CoolBrightCount > em.WarmFireCount + em.WarmHotCount;
                        if (isMagicGlow)
                        {
                            float lightY = Math.Clamp(surf.Y - surf.Height * em.CoolCentroidY, 0.15f * wallH, 0.90f * wallH);
                            detected = new StaticSceneLight(
                                surf.X, lightY, surf.Z, 3.2f * block,
                                0.30f + 0.55f * em.CoolR, 0.45f + 0.45f * em.CoolG, 0.78f + 0.22f * em.CoolB,
                                0.64f, 0.035f, seed, true);
                        }
                    }
                }
            }

            if (detected.HasValue)
            {
                var light = detected.Value;
                if (surf.FrameCount > 1)
                {
                    if (latchedBillboardLights.TryGetValue(surf, out var prev))
                    {
                        // Stabilize animated emitter across flame frames so chandeliers never blink or jump.
                        light = light with
                        {
                            Y = prev.Y * 0.75f + light.Y * 0.25f,
                            PhaseSeed = prev.PhaseSeed,
                        };
                    }
                    latchedBillboardLights[surf] = light;
                }
                billboardLights.Add(light);
                nextEmissiveBillboards.Add(surf);
            }
            else if (surf.FrameCount > 1 && latchedBillboardLights.TryGetValue(surf, out var latched))
            {
                var kept = latched with { X = surf.X, Z = surf.Z };
                latchedBillboardLights[surf] = kept;
                billboardLights.Add(kept);
                nextEmissiveBillboards.Add(surf);
            }
        }
        PruneLatched(latchedBillboardLights);

        bool emissiveChanged = nextEmissiveBillboards.Count != emissiveBillboards.Count;
        if (!emissiveChanged)
        {
            foreach (var surf in nextEmissiveBillboards)
            {
                if (!emissiveBillboards.Contains(surf))
                {
                    emissiveChanged = true;
                    break;
                }
            }
        }
        if (emissiveChanged)
        {
            emissiveBillboards.Clear();
            foreach (var surf in nextEmissiveBillboards)
                emissiveBillboards.Add(surf);
            EmissiveSetVersion++;
        }

        // Animated wall sconces and compact glowing night windows/lanterns (never earthy stone/cave/wood walls).
        var wallSurfaces = wallBatch.ActiveSurfaces;
        var wallKeys = wallBatch.ActiveKeys;
        bool allowStaticWallLights = env.Kind == Environment3DKind.OutdoorNight
            || env.Kind == Environment3DKind.OutdoorDawnDusk
            || env.Kind == Environment3DKind.IndoorLit;
        liveSurfaceScratch.Clear();
        nextEmissiveWalls.Clear();
        for (int i = 0; i < wallSurfaces.Count; i++)
        {
            var wall = wallSurfaces[i];
            if (!wall.Visible || wall.Type != SurfaceType.Wall)
                continue;
            if (wall.FrameCount > 1)
                liveSurfaceScratch.Add(wall);

            StaticSceneLight? detected = null;

            if (textureCache.TryGetEmissive(wallKeys[i], out var em) && em.OpaqueCount > 0)
            {
                int totalWarm = em.WarmFireCount + em.WarmHotCount;
                float warmFrac = (float)totalWarm / em.OpaqueCount;
                bool animatedSconce = wall.FrameCount > 1 && em.WarmFireCount >= 6 && warmFrac <= 0.35f;
                bool staticWindowOrSconce = allowStaticWallLights && em.WarmHotCount >= 8 && em.WarmFireCount >= 3 && warmFrac <= 0.12f;

                if (animatedSconce || staticWindowOrSconce)
                {
                    ChunkedSurfaceBatch.GetWallSegment(wall, out float e0x, out float e0z, out float e1x, out float e1z, out float nx, out float nz);
                    float cx = 0.5f * (e0x + e1x) + nx * 0.35f * block;
                    float cz = 0.5f * (e0z + e1z) + nz * 0.35f * block;
                    float cy = Math.Clamp(wall.Y - wall.Height * em.WarmCentroidY, 0.20f * wallH, 0.85f * wallH);
                    float seed = MathF.Abs(MathF.Sin(cx * 12.9898f + cz * 78.233f)) * 6.28318f;
                    detected = new StaticSceneLight(
                        cx, cy, cz, 3.0f * block,
                        0.76f + 0.24f * em.WarmR, 0.50f + 0.22f * em.WarmG, 0.18f + 0.12f * em.WarmB,
                        0.52f, 0.045f, seed, false);
                }
            }

            if (detected.HasValue)
            {
                var light = detected.Value;
                if (wall.FrameCount > 1)
                {
                    if (latchedWallLights.TryGetValue(wall, out var prev))
                        light = light with { Y = prev.Y * 0.75f + light.Y * 0.25f, PhaseSeed = prev.PhaseSeed };
                    latchedWallLights[wall] = light;
                }
                wallLights.Add(light);
                nextEmissiveWalls.Add(wall);
            }
            else if (wall.FrameCount > 1 && latchedWallLights.TryGetValue(wall, out var latched))
            {
                wallLights.Add(latched);
                nextEmissiveWalls.Add(wall);
            }
        }
        PruneLatched(latchedWallLights);

        bool emissiveWallsChanged = nextEmissiveWalls.Count != emissiveWalls.Count;
        if (!emissiveWallsChanged)
        {
            foreach (var wall in nextEmissiveWalls)
            {
                if (!emissiveWalls.Contains(wall))
                {
                    emissiveWallsChanged = true;
                    break;
                }
            }
        }
        if (emissiveWallsChanged)
        {
            emissiveWalls.Clear();
            foreach (var wall in nextEmissiveWalls)
                emissiveWalls.Add(wall);
            EmissiveWallsVersion++;
        }
    }

    void SelectFrameLights(Vector3 cameraWorldPos, in Scene3DEnvironment env, float elapsedSeconds)
    {
        candidateLights.Clear();
        float maxRange = 12.0f * Math.Max(0.25f, env.BlockSize);
        float maxRangeSq = maxRange * maxRange;

        float envScale = env.Kind switch
        {
            Environment3DKind.Dungeon => 0.95f,
            Environment3DKind.OutdoorNight => 0.82f,
            Environment3DKind.OutdoorDawnDusk => 0.55f,
            Environment3DKind.IndoorLit => 0.55f,
            _ => 0.16f,
        };

        void Collect(List<StaticSceneLight> source)
        {
            for (int i = 0; i < source.Count; i++)
            {
                var l = source[i];
                float dx = l.X - cameraWorldPos.X;
                float dz = l.Z - cameraWorldPos.Z;
                float d2 = dx * dx + dz * dz;
                if (d2 <= maxRangeSq)
                    candidateLights.Add((l, d2));
            }
        }

        Collect(billboardLights);
        Collect(wallLights);

        if (candidateLights.Count > 1)
            candidateLights.Sort((a, b) => a.DistSq.CompareTo(b.DistSq));

        int count = Math.Min(MaxShaderPointLights, candidateLights.Count);
        ActivePointLightCount = count;

        for (int i = 0; i < count; i++)
        {
            var l = candidateLights[i].Light;
            float wave = 0.65f * MathF.Sin(elapsedSeconds * 3.8f + l.PhaseSeed)
                       + 0.35f * MathF.Sin(elapsedSeconds * 8.3f + l.PhaseSeed * 1.9f);
            float flicker = 1.0f + l.FlickerAmount * wave;
            float intensity = l.BaseIntensity * envScale * flicker;

            int o = i * 4;
            pointPosRadius[o + 0] = l.X;
            pointPosRadius[o + 1] = l.Y;
            pointPosRadius[o + 2] = l.Z;
            pointPosRadius[o + 3] = l.Radius;

            pointColorIntensity[o + 0] = l.R;
            pointColorIntensity[o + 1] = l.G;
            pointColorIntensity[o + 2] = l.B;
            pointColorIntensity[o + 3] = intensity;
        }
    }

    FrameLightingUniforms BuildFrameUniforms(Experimental3DState uniforms, Vector3 cameraWorldPos, float elapsedSeconds)
    {
        var env = uniforms.Environment;
        float block = Math.Max(0.25f, env.BlockSize);
        float wallH = Math.Max(0.25f, env.WallHeight);
        float lightScalar = uniforms.Light;

        Vector3 skyRgb = new(
            env.SkyHorizonColor.R / 255.0f,
            env.SkyHorizonColor.G / 255.0f,
            env.SkyHorizonColor.B / 255.0f);

        Vector3 sunDir;
        Vector3 sunColor;
        Vector3 skyAmbient;
        Vector3 groundAmbient;
        Vector4 playerPosRadius;
        Vector4 playerColorIntensity;
        Vector3 shadowTint;
        Vector3 highlightTint;
        float aoStrength;
        float splitStrength;
        float fogHeightFalloff;
        float emissiveFogResist;
        float fogExpScale;

        switch (env.Kind)
        {
            case Environment3DKind.OutdoorDay:
            {
                float dayAngle = Math.Clamp((env.TimeOfDayHours - 6.0f) / 12.0f, 0.0f, 1.0f) * MathF.PI;
                float sunX = -MathF.Cos(dayAngle) * 0.55f;
                float sunY = Math.Max(0.55f, MathF.Sin(dayAngle) * 0.85f);
                float sunZ = 0.42f;
                sunDir = Vector3.Normalize(new Vector3(sunX, sunY, sunZ));

                sunColor = new Vector3(0.24f, 0.22f, 0.19f);
                Vector3 skyTint = Vector3.Lerp(new Vector3(0.84f, 0.90f, 0.98f), new Vector3(0.82f, 0.92f, 1.04f) * Math.Max(0.6f, (skyRgb.X + skyRgb.Y + skyRgb.Z) * 0.45f + 0.55f), 0.35f);
                skyAmbient = new Vector3(0.84f, 0.88f, 0.94f) * 0.96f;
                skyAmbient = Vector3.Lerp(skyAmbient, skyTint * 0.88f, 0.25f);
                groundAmbient = new Vector3(0.80f, 0.78f, 0.73f);

                playerPosRadius = new Vector4(cameraWorldPos.X, cameraWorldPos.Y + 0.05f * wallH, cameraWorldPos.Z, 2.5f * block);
                playerColorIntensity = new Vector4(1.0f, 0.96f, 0.90f, 0.04f);

                shadowTint = new Vector3(0.95f, 0.97f, 1.04f);
                highlightTint = new Vector3(1.03f, 1.01f, 0.97f);
                aoStrength = 0.62f;
                splitStrength = 0.38f;
                fogHeightFalloff = 0.35f;
                emissiveFogResist = 0.15f;
                fogExpScale = 0.0f;
                break;
            }

            case Environment3DKind.OutdoorDawnDusk:
            {
                bool morning = env.TimeOfDayHours < 12.0f;
                sunDir = Vector3.Normalize(new Vector3(morning ? 0.72f : -0.72f, 0.42f, 0.45f));
                sunColor = Vector3.Lerp(new Vector3(0.20f, 0.22f, 0.34f), new Vector3(0.36f, 0.22f, 0.14f), 0.5f + 0.5f * env.DaylightFactor);
                skyAmbient = new Vector3(0.68f, 0.72f, 0.88f);
                groundAmbient = new Vector3(0.66f, 0.62f, 0.65f);

                float playerR = (2.4f + 1.4f * env.LightSpellLevel) * block;
                float playerI = (1.0f - env.DaylightFactor) * (0.34f + 0.08f * Math.Min(env.LightSpellLevel, 3u));
                playerPosRadius = new Vector4(cameraWorldPos.X, cameraWorldPos.Y + 0.05f * wallH, cameraWorldPos.Z, playerR);
                playerColorIntensity = new Vector4(1.12f, 0.86f, 0.56f, playerI);

                shadowTint = new Vector3(0.90f, 0.93f, 1.07f);
                highlightTint = new Vector3(1.07f, 0.98f, 0.90f);
                aoStrength = 0.65f;
                splitStrength = 0.52f;
                fogHeightFalloff = 0.45f;
                emissiveFogResist = 0.30f;
                fogExpScale = 0.0f;
                break;
            }

            case Environment3DKind.OutdoorNight:
            {
                // Night palette replacement already shifts textures deep nocturnal blue, so gently cool
                // distant surfaces to silver-indigo while letting the party lantern & torches carve warm pools.
                sunDir = Vector3.Normalize(new Vector3(-0.35f, 0.78f, 0.52f));
                sunColor = new Vector3(0.11f, 0.15f, 0.25f);
                skyAmbient = new Vector3(0.62f, 0.70f, 0.90f);
                groundAmbient = new Vector3(0.54f, 0.60f, 0.78f);

                float playerR = (2.4f + 1.35f * env.LightSpellLevel) * block;
                float playerI = 0.54f + 0.10f * Math.Min(env.LightSpellLevel, 3u);
                playerPosRadius = new Vector4(cameraWorldPos.X, cameraWorldPos.Y + 0.05f * wallH, cameraWorldPos.Z, playerR);
                playerColorIntensity = new Vector4(1.14f, 0.94f, 0.72f, playerI);

                shadowTint = new Vector3(0.88f, 0.93f, 1.09f);
                highlightTint = new Vector3(1.09f, 0.98f, 0.88f);
                aoStrength = 0.68f;
                splitStrength = 0.58f;
                fogHeightFalloff = 0.45f;
                emissiveFogResist = 0.42f;
                fogExpScale = 0.0f;
                break;
            }

            case Environment3DKind.IndoorLit:
            {
                sunDir = Vector3.Normalize(new Vector3(0.45f, 0.76f, 0.46f));
                sunColor = env.IsPalace ? new Vector3(0.22f, 0.20f, 0.16f) : new Vector3(0.19f, 0.18f, 0.19f);
                skyAmbient = env.IsPalace ? new Vector3(0.84f, 0.84f, 0.88f) : new Vector3(0.80f, 0.82f, 0.88f);
                groundAmbient = env.IsPalace ? new Vector3(0.78f, 0.75f, 0.73f) : new Vector3(0.74f, 0.74f, 0.77f);

                playerPosRadius = new Vector4(cameraWorldPos.X, cameraWorldPos.Y + 0.04f * wallH, cameraWorldPos.Z, 4.0f * block);
                playerColorIntensity = new Vector4(1.04f, 0.96f, 0.88f, env.IsPalace ? 0.16f : 0.20f);

                shadowTint = new Vector3(0.94f, 0.96f, 1.04f);
                highlightTint = env.IsPalace ? new Vector3(1.04f, 1.01f, 0.95f) : new Vector3(1.03f, 1.00f, 0.97f);
                aoStrength = 0.65f;
                splitStrength = 0.44f;
                fogHeightFalloff = 0.30f;
                emissiveFogResist = 0.35f;
                fogExpScale = 0.0f;
                break;
            }

            case Environment3DKind.Dungeon:
            default:
            {
                // React clearly to the active light source (0 = none/pitch black via lightScalar,
                // 1 = Torch, 2 = Lantern, 3 = Light III) with a readable baseline and distinct step up.
                float lumScale = Math.Clamp(lightScalar, 0.0f, 1.0f);
                int lightLevel = Math.Clamp((int)env.LightSpellLevel, 0, 3);
                float ambFactor = 0.35f + 0.65f * lumScale;

                sunDir = Vector3.Normalize(new Vector3(0.32f, 0.82f, 0.47f));
                (sunColor, skyAmbient, groundAmbient) = lightLevel switch
                {
                    >= 3 => (
                        new Vector3(0.20f, 0.20f, 0.22f) * lumScale,
                        new Vector3(0.80f, 0.82f, 0.88f) * ambFactor,
                        new Vector3(0.70f, 0.71f, 0.76f) * ambFactor),
                    2 => (
                        new Vector3(0.17f, 0.17f, 0.20f) * lumScale,
                        new Vector3(0.68f, 0.70f, 0.78f) * ambFactor,
                        new Vector3(0.58f, 0.59f, 0.65f) * ambFactor),
                    1 => (
                        new Vector3(0.14f, 0.14f, 0.17f) * lumScale,
                        new Vector3(0.56f, 0.57f, 0.66f) * ambFactor,
                        new Vector3(0.48f, 0.48f, 0.55f) * ambFactor),
                    _ => (
                        new Vector3(0.11f, 0.12f, 0.15f) * lumScale,
                        new Vector3(0.48f, 0.50f, 0.60f) * ambFactor,
                        new Vector3(0.40f, 0.42f, 0.50f) * ambFactor),
                };

                float breathAmp = lightLevel switch { 1 => 0.015f, 2 => 0.008f, _ => 0.0f };
                float breath = 1.0f + breathAmp * MathF.Sin(elapsedSeconds * 3.1f);
                float playerR = (lightLevel switch
                {
                    >= 3 => 8.8f,
                    2 => 6.6f,
                    1 => 4.5f,
                    _ => 3.4f,
                }) * block;
                float playerI = (lightLevel switch
                {
                    >= 3 => 0.96f,
                    2 => 0.82f,
                    1 => 0.66f,
                    _ => 0.48f,
                }) * lumScale * breath;
                Vector3 playerRgb = lightLevel switch
                {
                    >= 3 => new Vector3(1.04f, 1.01f, 0.95f),
                    2 => new Vector3(1.06f, 0.98f, 0.86f),
                    1 => new Vector3(1.08f, 0.94f, 0.76f),
                    _ => new Vector3(1.06f, 0.94f, 0.78f),
                };
                playerPosRadius = new Vector4(cameraWorldPos.X, cameraWorldPos.Y + 0.05f * wallH, cameraWorldPos.Z, playerR);
                playerColorIntensity = new Vector4(playerRgb, playerI);

                shadowTint = new Vector3(0.93f, 0.95f, 1.04f);
                highlightTint = new Vector3(1.03f, 1.00f, 0.96f);
                aoStrength = 0.62f;
                splitStrength = 0.34f;
                fogHeightFalloff = 0.25f;
                emissiveFogResist = 0.45f;
                fogExpScale = 1.0f;
                break;
            }
        }

        return new FrameLightingUniforms
        {
            SunDir = sunDir,
            SunColor = sunColor,
            SkyAmbient = skyAmbient,
            GroundAmbient = groundAmbient,
            PlayerLightPosRadius = playerPosRadius,
            PlayerLightColorIntensity = playerColorIntensity,
            ShadowTint = shadowTint,
            HighlightTint = highlightTint,
            EnvParams = new Vector4(aoStrength, splitStrength, fogHeightFalloff, emissiveFogResist),
            FogExpDensityScale = fogExpScale,
            ActivePointLightCount = ActivePointLightCount,
            PointLightPosRadius = pointPosRadius,
            PointLightColorIntensity = pointColorIntensity,
        };
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        latchedBillboardLights.Clear();
        latchedWallLights.Clear();
        emissiveBillboards.Clear();
        nextEmissiveBillboards.Clear();
        emissiveWalls.Clear();
        nextEmissiveWalls.Clear();
        if (aoShadowTex != 0)
        {
            state.Gl.DeleteTexture(aoShadowTex);
            aoShadowTex = 0;
        }
        if (wallOcclusionTex != 0)
        {
            state.Gl.DeleteTexture(wallOcclusionTex);
            wallOcclusionTex = 0;
        }
    }
}
#endif
