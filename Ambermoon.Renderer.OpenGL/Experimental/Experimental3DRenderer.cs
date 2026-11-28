#if !GLES
using Silk.NET.OpenGL;
using System;
using System.Diagnostics;
using System.Numerics;

namespace Ambermoon.Renderer.OpenGL.Experimental;

using Render;
using Texture = Ambermoon.Renderer.OpenGL.Texture;

internal readonly record struct Experimental3DFrameStats(
    ulong FrameIndex,
    bool FrustumCullingEnabled,
    int FloorCeilingTotalChunks,
    int FloorCeilingVisibleChunks,
    int FloorCeilingCulledChunks,
    int FloorCeilingVisibleQuads,
    int FloorCeilingDrawCalls,
    int FloorCeilingRebuilds,
    int WallTotalChunks,
    int WallVisibleChunks,
    int WallCulledChunks,
    int WallVisibleQuads,
    int WallDrawCalls,
    int WallRebuilds,
    int TotalBillboards,
    int VisibleBillboards,
    int CulledBillboards,
    int BillboardDrawCalls,
    int BillboardInstanceUploads,
    int BillboardRebuilds,
    int TotalDrawCalls)
{
    public int TotalChunks => FloorCeilingTotalChunks + WallTotalChunks;
    public int VisibleChunks => FloorCeilingVisibleChunks + WallVisibleChunks;
    public int CulledChunks => FloorCeilingCulledChunks + WallCulledChunks;
    public int VisibleQuads => FloorCeilingVisibleQuads + WallVisibleQuads + VisibleBillboards;
}

/// <summary>
/// Owns the HDR offscreen 3D render target (<c>RGBA16F</c> with <c>RGBA8</c> fallback),
/// <see cref="Scene3DBuilder"/> meshes, <see cref="ExperimentalTextureCache"/> RGBA texture arrays,
/// <see cref="SceneLightingEngine"/> AO/blob-shadow/point-light pipeline, and Experimental 3D shaders.
/// </summary>
internal sealed class Experimental3DRenderer : IDisposable
{
    readonly State state;
    readonly FrameBuffer sceneTarget;
    readonly ExperimentalSurfaceShader surfaceShader;
    readonly ExperimentalBillboardShader billboardShader;
    readonly ExperimentalCompositeShader compositeShader;
    readonly ExperimentalBloomPass bloomPass;
    readonly long startTimestamp;
    readonly int statsLogInterval;
    uint compositeVao;
    bool disposed;

    public Scene3DBuilder Scene { get; }
    public ExperimentalTextureCache TextureCache { get; }
    public SceneLightingEngine Lighting { get; }
    public Experimental3DState Uniforms { get; } = new();
    public ulong FramesRendered { get; private set; }
    public Size LastTargetSize { get; private set; } = new(0, 0);
    public bool FrustumCullingEnabled { get; set; } = true;
    public bool WallShadowsEnabled { get; set; } = true;
    public bool ReliefEnabled { get; set; } = true;
    public bool BloomEnabled { get; set; } = true;
    public Experimental3DFrameStats LastFrameStats { get; private set; }

    static bool ParseEnvBoolDefaultTrue(string name)
    {
        string value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(value)
            || (!value.Equals("0", StringComparison.OrdinalIgnoreCase)
                && !value.Equals("false", StringComparison.OrdinalIgnoreCase));
    }

    public Experimental3DRenderer(State state)
    {
        this.state = state;
        startTimestamp = Stopwatch.GetTimestamp();

        FrustumCullingEnabled = ParseEnvBoolDefaultTrue("AMBERMOON_EXP3D_FRUSTUM_CULLING");
        WallShadowsEnabled = ParseEnvBoolDefaultTrue("AMBERMOON_EXP3D_WALL_SHADOWS");
        ReliefEnabled = ParseEnvBoolDefaultTrue("AMBERMOON_EXP3D_RELIEF");
        BloomEnabled = ParseEnvBoolDefaultTrue("AMBERMOON_EXP3D_BLOOM");

        string statsEnv = Environment.GetEnvironmentVariable("AMBERMOON_EXP3D_STATS_INTERVAL");
        if (int.TryParse(statsEnv, out int parsedInterval) && parsedInterval > 0)
            statsLogInterval = parsedInterval;

        Scene = new Scene3DBuilder(state);
        TextureCache = new ExperimentalTextureCache(state);
        Lighting = new SceneLightingEngine(state);
        sceneTarget = new FrameBuffer(state, InternalFormat.Rgba16f);
        surfaceShader = new ExperimentalSurfaceShader(state);
        billboardShader = new ExperimentalBillboardShader(state);
        compositeShader = new ExperimentalCompositeShader(state);
        bloomPass = new ExperimentalBloomPass(state);
        compositeVao = state.Gl.GenVertexArray();
    }

    public void Begin3DPass(Rect viewport, Position backgroundOffset)
    {
        if (disposed)
            return;

        LastTargetSize = new Size(viewport.Width, viewport.Height);
        sceneTarget.Bind(viewport.Width, viewport.Height);
        state.Gl.ClearColor(0.0f, 0.0f, 0.0f, 1.0f);
        state.Gl.Clear((uint)ClearBufferMask.ColorBufferBit | (uint)ClearBufferMask.DepthBufferBit);
        state.Gl.Viewport(backgroundOffset.X, backgroundOffset.Y, (uint)viewport.Width, (uint)viewport.Height);
    }

    public void RenderGeometryAndComposite(
        RenderLayer ceilingLayer,
        RenderLayer wallLayer,
        RenderLayer billboardLayer,
        Texture palette,
        Camera3D camera,
        Rect viewport,
        Rect mapViewArea,
        FrameBuffer destinationFrameBuffer,
        bool useEffectFrameBuffer)
    {
        if (disposed)
            return;

        var gl = state.Gl;
        TextureCache.BeginFrame();
        ulong frameIndex = FramesRendered + 1;

        ulong palReplaceHash = ExperimentalTextureCache.ComputePaletteReplacementHash(Uniforms.PaletteReplacement);
        byte skyKey = Uniforms.SkyColorIndex.HasValue && Uniforms.SkyColorIndex.Value <= 31u
            ? (byte)Uniforms.SkyColorIndex.Value
            : (byte)255;
        uint skyReplaceRgba = skyKey != 255 ? ExperimentalTextureCache.PackRgba(Uniforms.SkyReplaceColor) : 0u;
        bool hasCeiling = Uniforms.Environment.HasCeiling;

        var ceilingTexture = ceilingLayer?.Texture as Texture;
        var wallTexture = wallLayer?.Texture as Texture;
        var billboardTexture = billboardLayer?.Texture as Texture;

        TextureCacheContext MakeContext(Texture tex) =>
            new(tex.Index, palette.Index, palReplaceHash, skyKey, skyReplaceRgba, Uniforms.FilterMode, hasCeiling);

        bool isAtmospheric = Uniforms.LightingMode == Lighting3DMode.Atmospheric;

        // Upload & analyze Wall + Billboard batches first so AO, blob shadows, and emissive point lights
        // reflect the exact current scene with zero 1-frame lag before drawing Floor/Ceiling.
        if (palette != null)
        {
            if (wallTexture != null)
            {
                Scene.WallBatch.EnsureUploaded(
                    TextureCache, wallTexture, palette, Uniforms, MakeContext(wallTexture),
                    isAtmospheric ? Lighting.EmissiveWalls : null,
                    isAtmospheric ? Lighting.EmissiveWallsVersion : 0);
            }
            if (billboardTexture != null)
                Scene.BillboardBatch.EnsureUploaded(TextureCache, billboardTexture, palette, Uniforms, MakeContext(billboardTexture));
            if (ceilingTexture != null)
                Scene.FloorCeilingBatch.EnsureUploaded(TextureCache, ceilingTexture, palette, Uniforms, MakeContext(ceilingTexture));
        }

        Vector3 camPos = camera != null
            ? new Vector3(-camera.RenderX, -camera.RenderY, -camera.RenderZ)
            : new Vector3(0.0f, 0.35f, 0.0f);
        float elapsedSeconds = (float)(Stopwatch.GetTimestamp() - startTimestamp) / Stopwatch.Frequency;

        FrameLightingUniforms lightingUniforms = isAtmospheric
            ? Lighting.PrepareFrame(Scene.FloorCeilingBatch, Scene.WallBatch, Scene.BillboardBatch,
                TextureCache, Uniforms, camPos, elapsedSeconds)
            : default;

        // Draw 3D geometry into the exact Map3DViewArea sub-viewport inside sceneTarget.
        gl.Viewport(mapViewArea.X, viewport.Height - (mapViewArea.Y + mapViewArea.Height),
            (uint)mapViewArea.Width, (uint)mapViewArea.Height);
        gl.Disable(EnableCap.Blend);
        gl.Enable(EnableCap.CullFace);
        gl.Disable(EnableCap.DepthTest);

        bool cullingEnabled = FrustumCullingEnabled;
        bool wallShadowsEnabled = WallShadowsEnabled;
        bool reliefEnabled = ReliefEnabled;
        Frustum3D frustum = cullingEnabled
            ? Frustum3D.Extract(state.CurrentProjectionMatrix, state.CurrentModelViewMatrix)
            : Frustum3D.AllVisible;

        if (isAtmospheric)
        {
            Lighting.BindAoShadowMap(1);
            Lighting.BindWallOcclusionMap(2);
        }

        void ApplySurfaceBucket(TextureArrayBucket bucket)
        {
            surfaceShader.SetLayerTextureSize(bucket.Width, bucket.Height);
            bool useRelief = isAtmospheric && reliefEnabled && bucket.HasRelief;
            if (useRelief)
                bucket.BindRelief(3);
            surfaceShader.SetReliefActive(useRelief);
        }

        bool drewFloorCeiling = false;
        if (ceilingLayer != null && ceilingLayer.Visible && ceilingTexture != null && palette != null)
        {
            var ctx = MakeContext(ceilingTexture);
            surfaceShader.BindAndApply(Uniforms, lightingUniforms, Lighting, wallShadowsEnabled);
            Scene.FloorCeilingBatch.Draw(TextureCache, ceilingTexture, palette, Uniforms, ctx, frameIndex, in frustum,
                ApplySurfaceBucket);
            drewFloorCeiling = true;
        }

        gl.Enable(EnableCap.DepthTest);

        bool drewWalls = false;
        if (wallLayer != null && wallLayer.Visible && wallTexture != null && palette != null)
        {
            var ctx = MakeContext(wallTexture);
            surfaceShader.BindAndApply(Uniforms, lightingUniforms, Lighting, wallShadowsEnabled);
            Scene.WallBatch.Draw(TextureCache, wallTexture, palette, Uniforms, ctx, frameIndex, in frustum,
                ApplySurfaceBucket,
                isAtmospheric ? Lighting.EmissiveWalls : null,
                isAtmospheric ? Lighting.EmissiveWallsVersion : 0);
            drewWalls = true;
        }

        gl.Disable(EnableCap.CullFace);

        bool drewBillboards = false;
        if (billboardLayer != null && billboardLayer.Visible && billboardTexture != null && palette != null)
        {
            var ctx = MakeContext(billboardTexture);
            billboardShader.BindAndApply(Uniforms, lightingUniforms, Lighting, wallShadowsEnabled, camPos.X, camPos.Y, camPos.Z);
            Scene.BillboardBatch.Draw(TextureCache, billboardTexture, palette, Uniforms, ctx, frameIndex, in frustum, camPos,
                bucket => billboardShader.SetLayerTextureSize(bucket.Width, bucket.Height),
                isAtmospheric ? Lighting.EmissiveBillboards : null,
                isAtmospheric ? Lighting.EmissiveSetVersion : 0);
            drewBillboards = true;
        }

        gl.ActiveTexture(GLEnum.Texture3);
        gl.BindTexture(TextureTarget.Texture2DArray, 0);
        gl.ActiveTexture(GLEnum.Texture2);
        gl.BindTexture(TextureTarget.Texture2D, 0);
        gl.ActiveTexture(GLEnum.Texture1);
        gl.BindTexture(TextureTarget.Texture2D, 0);
        gl.ActiveTexture(GLEnum.Texture0);
        gl.BindTexture(TextureTarget.Texture2DArray, 0);

        bool runBloom = isAtmospheric && BloomEnabled && bloomPass.IsAvailable && Uniforms.Light >= 0.01f;
        if (runBloom)
            bloomPass.Execute(sceneTarget, viewport.Width, viewport.Height, mapViewArea);

        // Composite the completed offscreen 3D scene back to the destination framebuffer
        // (either effectFrameBuffer or default FBO 0) so 2D/UI/GraphicFilter/Effects proceed identically.
        if (useEffectFrameBuffer && destinationFrameBuffer != null)
        {
            destinationFrameBuffer.Bind(viewport.Width, viewport.Height);
            gl.Viewport(0, 0, (uint)viewport.Width, (uint)viewport.Height);
        }
        else
        {
            gl.BindFramebuffer(FramebufferTarget.Framebuffer, 0u);
            gl.Viewport(viewport.X, viewport.Y, (uint)viewport.Width, (uint)viewport.Height);
        }

        gl.Disable(EnableCap.DepthTest);
        gl.Disable(EnableCap.CullFace);
        gl.Disable(EnableCap.Blend);
        gl.DepthMask(false);

        compositeShader.Bind(Uniforms.LightingMode, runBloom, 0.38f);
        if (runBloom)
            bloomPass.BindBloomTexture(1);
        sceneTarget.BindAsTexture();
        gl.BindVertexArray(compositeVao);
        gl.DrawArrays(PrimitiveType.Triangles, 0, 3);
        gl.BindVertexArray(0);
        gl.ActiveTexture(GLEnum.Texture1);
        gl.BindTexture(TextureTarget.Texture2D, 0);
        gl.ActiveTexture(GLEnum.Texture0);
        gl.BindTexture(TextureTarget.Texture2D, 0);

        gl.DepthMask(true);
        gl.Enable(EnableCap.DepthTest);
        Texture.InvalidateActiveTexture();

        FramesRendered++;

        int fcDraws = drewFloorCeiling ? Scene.FloorCeilingBatch.DrawCalls : 0;
        int wallDraws = drewWalls ? Scene.WallBatch.DrawCalls : 0;
        int bbDraws = drewBillboards ? Scene.BillboardBatch.DrawCalls : 0;
        LastFrameStats = new Experimental3DFrameStats(
            FrameIndex: FramesRendered,
            FrustumCullingEnabled: cullingEnabled,
            FloorCeilingTotalChunks: Scene.FloorCeilingBatch.TotalChunks,
            FloorCeilingVisibleChunks: drewFloorCeiling ? Scene.FloorCeilingBatch.VisibleChunks : 0,
            FloorCeilingCulledChunks: drewFloorCeiling ? Scene.FloorCeilingBatch.CulledChunks : Scene.FloorCeilingBatch.TotalChunks,
            FloorCeilingVisibleQuads: drewFloorCeiling ? Scene.FloorCeilingBatch.VisibleQuads : 0,
            FloorCeilingDrawCalls: fcDraws,
            FloorCeilingRebuilds: Scene.FloorCeilingBatch.RebuildCount,
            WallTotalChunks: Scene.WallBatch.TotalChunks,
            WallVisibleChunks: drewWalls ? Scene.WallBatch.VisibleChunks : 0,
            WallCulledChunks: drewWalls ? Scene.WallBatch.CulledChunks : Scene.WallBatch.TotalChunks,
            WallVisibleQuads: drewWalls ? Scene.WallBatch.VisibleQuads : 0,
            WallDrawCalls: wallDraws,
            WallRebuilds: Scene.WallBatch.RebuildCount,
            TotalBillboards: Scene.BillboardBatch.TotalBillboards,
            VisibleBillboards: drewBillboards ? Scene.BillboardBatch.VisibleBillboards : 0,
            CulledBillboards: drewBillboards ? Scene.BillboardBatch.CulledBillboards : Scene.BillboardBatch.TotalBillboards,
            BillboardDrawCalls: bbDraws,
            BillboardInstanceUploads: Scene.BillboardBatch.InstanceUploads,
            BillboardRebuilds: Scene.BillboardBatch.RebuildCount,
            TotalDrawCalls: fcDraws + wallDraws + bbDraws);

        if (statsLogInterval > 0 && (FramesRendered % (ulong)statsLogInterval) == 0)
        {
            var s = LastFrameStats;
            Console.WriteLine(
                $"[EXP3D_P4] frame={s.FrameIndex} cull={(s.FrustumCullingEnabled ? 1 : 0)} " +
                $"chunks={s.VisibleChunks}/{s.TotalChunks} (culled={s.CulledChunks}, walls={s.WallVisibleChunks}/{s.WallTotalChunks}) " +
                $"quads={s.WallVisibleQuads}+{s.FloorCeilingVisibleQuads} " +
                $"bb={s.VisibleBillboards}/{s.TotalBillboards} (culled={s.CulledBillboards}, uploads={s.BillboardInstanceUploads}) " +
                $"draws={s.TotalDrawCalls} (fc={s.FloorCeilingDrawCalls},w={s.WallDrawCalls},bb={s.BillboardDrawCalls}) " +
                $"rebuilds=(fc={s.FloorCeilingRebuilds},w={s.WallRebuilds},bb={s.BillboardRebuilds})");
        }
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        Scene.Dispose();
        TextureCache.Dispose();
        Lighting.Dispose();
        sceneTarget.Dispose();
        surfaceShader.Dispose();
        billboardShader.Dispose();
        compositeShader.Dispose();
        bloomPass.Dispose();
        if (compositeVao != 0)
        {
            state.Gl.DeleteVertexArray(compositeVao);
            compositeVao = 0;
        }
    }
}
#endif
