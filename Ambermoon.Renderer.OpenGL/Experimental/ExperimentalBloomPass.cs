#if !GLES
using Silk.NET.OpenGL;
using System;

namespace Ambermoon.Renderer.OpenGL.Experimental;

using Texture = Ambermoon.Renderer.OpenGL.Texture;

/// <summary>
/// Restrained 3-mip separable HDR emissive bloom pass for the Experimental 3D Atmospheric renderer.
/// Strictly thresholds <c>peak &gt; 1.02</c> inside <c>mapViewArea</c> so only verified HDR emitters
/// (flames, candles, lava, magic, luminous wall sconces) receive a soft multi-scale warm halo while
/// non-emissive barrels, cloaks, walls, sky, and UI stay completely crisp with zero bloom contamination.
/// </summary>
internal sealed class ExperimentalBloomPass : IDisposable
{
    const int MipLevels = 3;

    readonly State state;
    readonly ShaderProgram prefilterProgram;
    readonly ShaderProgram downsampleProgram;
    readonly ShaderProgram blurProgram;
    readonly ShaderProgram blurUpsampleProgram;

    readonly uint[] fboA = new uint[MipLevels];
    readonly uint[] fboB = new uint[MipLevels];
    readonly uint[] texA = new uint[MipLevels];
    readonly uint[] texB = new uint[MipLevels];
    readonly int[] mipWidths = new int[MipLevels];
    readonly int[] mipHeights = new int[MipLevels];

    uint fullscreenVao;
    uint fallbackBlackTex;
    int allocatedWidth;
    int allocatedHeight;
    InternalFormat activeFormat = InternalFormat.Rgba16f;
    bool buffersInitialized;
    bool disposed;

    public uint BloomTextureId => (IsAvailable && buffersInitialized && texA[0] != 0) ? texA[0] : fallbackBlackTex;
    public bool IsAvailable { get; private set; }

    public ExperimentalBloomPass(State state)
    {
        this.state = state;
        var gl = state.Gl;

        fullscreenVao = gl.GenVertexArray();
        fallbackBlackTex = CreateFallbackBlackTexture(gl);

        string vert = ExperimentalShaderBuilder.VertexHeader(state) + """
        out vec2 varTexCoord;

        void main()
        {
            vec2 pos = vec2((gl_VertexID == 1) ? 3.0 : -1.0, (gl_VertexID == 2) ? 3.0 : -1.0);
            gl_Position = vec4(pos, 0.0, 1.0);
            varTexCoord = 0.5 * pos + 0.5;
        }
        """;

        string prefilterFrag = ExperimentalShaderBuilder.FragmentHeader(state) + """
        uniform sampler2D srcTex;
        uniform vec2 texelSize;
        uniform vec4 rawViewRect;
        uniform vec4 clampedViewRect;
        in vec2 varTexCoord;

        vec3 extractBright(vec3 c)
        {
            c = max(vec3(0.0), c);
            float peak = max(c.r, max(c.g, c.b));
            if (peak <= 1.02)
                return vec3(0.0);
            float excess = min(peak - 1.02, 2.0);
            return c * (excess / peak);
        }

        void main()
        {
            if (varTexCoord.x < rawViewRect.x || varTexCoord.x > rawViewRect.z ||
                varTexCoord.y < rawViewRect.y || varTexCoord.y > rawViewRect.w)
            {
                outColor = vec4(0.0, 0.0, 0.0, 1.0);
                return;
            }

            vec2 uv0 = clamp(varTexCoord + vec2(-texelSize.x, -texelSize.y), clampedViewRect.xy, clampedViewRect.zw);
            vec2 uv1 = clamp(varTexCoord + vec2( texelSize.x, -texelSize.y), clampedViewRect.xy, clampedViewRect.zw);
            vec2 uv2 = clamp(varTexCoord + vec2(-texelSize.x,  texelSize.y), clampedViewRect.xy, clampedViewRect.zw);
            vec2 uv3 = clamp(varTexCoord + vec2( texelSize.x,  texelSize.y), clampedViewRect.xy, clampedViewRect.zw);

            vec3 sum = extractBright(textureLod(srcTex, uv0, 0.0).rgb)
                     + extractBright(textureLod(srcTex, uv1, 0.0).rgb)
                     + extractBright(textureLod(srcTex, uv2, 0.0).rgb)
                     + extractBright(textureLod(srcTex, uv3, 0.0).rgb);
            outColor = vec4(sum * 0.25, 1.0);
        }
        """;

        string downsampleFrag = ExperimentalShaderBuilder.FragmentHeader(state) + """
        uniform sampler2D srcTex;
        uniform vec2 texelSize;
        in vec2 varTexCoord;

        void main()
        {
            vec3 sum = textureLod(srcTex, varTexCoord + vec2(-texelSize.x, -texelSize.y), 0.0).rgb
                     + textureLod(srcTex, varTexCoord + vec2( texelSize.x, -texelSize.y), 0.0).rgb
                     + textureLod(srcTex, varTexCoord + vec2(-texelSize.x,  texelSize.y), 0.0).rgb
                     + textureLod(srcTex, varTexCoord + vec2( texelSize.x,  texelSize.y), 0.0).rgb;
            outColor = vec4(sum * 0.25, 1.0);
        }
        """;

        string blurFrag = ExperimentalShaderBuilder.FragmentHeader(state) + """
        uniform sampler2D srcTex;
        uniform vec2 blurStep;
        in vec2 varTexCoord;

        void main()
        {
            vec3 sum = textureLod(srcTex, varTexCoord, 0.0).rgb * 0.2270270270;
            vec2 off1 = blurStep * 1.3846153846;
            vec2 off2 = blurStep * 3.2307692308;
            sum += (textureLod(srcTex, varTexCoord + off1, 0.0).rgb + textureLod(srcTex, varTexCoord - off1, 0.0).rgb) * 0.3162162162;
            sum += (textureLod(srcTex, varTexCoord + off2, 0.0).rgb + textureLod(srcTex, varTexCoord - off2, 0.0).rgb) * 0.0702702703;
            outColor = vec4(sum, 1.0);
        }
        """;

        string blurUpsampleFrag = ExperimentalShaderBuilder.FragmentHeader(state) + """
        uniform sampler2D srcTex;
        uniform sampler2D lowMipTex;
        uniform vec2 blurStep;
        uniform vec2 lowTexelSize;
        uniform vec2 blendWeights;
        in vec2 varTexCoord;

        void main()
        {
            vec3 curr = textureLod(srcTex, varTexCoord, 0.0).rgb * 0.2270270270;
            vec2 off1 = blurStep * 1.3846153846;
            vec2 off2 = blurStep * 3.2307692308;
            curr += (textureLod(srcTex, varTexCoord + off1, 0.0).rgb + textureLod(srcTex, varTexCoord - off1, 0.0).rgb) * 0.3162162162;
            curr += (textureLod(srcTex, varTexCoord + off2, 0.0).rgb + textureLod(srcTex, varTexCoord - off2, 0.0).rgb) * 0.0702702703;

            vec2 d = lowTexelSize * 0.5;
            vec3 low = (textureLod(lowMipTex, varTexCoord + vec2(-d.x, -d.y), 0.0).rgb
                      + textureLod(lowMipTex, varTexCoord + vec2( d.x, -d.y), 0.0).rgb
                      + textureLod(lowMipTex, varTexCoord + vec2(-d.x,  d.y), 0.0).rgb
                      + textureLod(lowMipTex, varTexCoord + vec2( d.x,  d.y), 0.0).rgb) * 0.25;

            outColor = vec4(curr * blendWeights.x + low * blendWeights.y, 1.0);
        }
        """;

        try
        {
            prefilterProgram = ExperimentalShaderBuilder.Build(state, prefilterFrag, vert, []);
            downsampleProgram = ExperimentalShaderBuilder.Build(state, downsampleFrag, vert, []);
            blurProgram = ExperimentalShaderBuilder.Build(state, blurFrag, vert, []);
            blurUpsampleProgram = ExperimentalShaderBuilder.Build(state, blurUpsampleFrag, vert, []);
            IsAvailable = true;
        }
        catch
        {
            prefilterProgram?.Dispose();
            downsampleProgram?.Dispose();
            blurProgram?.Dispose();
            blurUpsampleProgram?.Dispose();
            IsAvailable = false;
        }
    }

    static uint CreateFallbackBlackTexture(GL gl)
    {
        uint id = gl.GenTexture();
        gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        gl.ActiveTexture(GLEnum.Texture0);
        gl.BindTexture(TextureTarget.Texture2D, id);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureBaseLevel, 0);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMaxLevel, 0);
        byte[] black = [0, 0, 0, 255];
        unsafe
        {
            fixed (byte* ptr = black)
                gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.Rgba8, 1, 1, 0, PixelFormat.Rgba, PixelType.UnsignedByte, ptr);
        }
        gl.BindTexture(TextureTarget.Texture2D, 0);
        Texture.InvalidateActiveTexture();
        return id;
    }

    bool EnsureBuffers(int targetWidth, int targetHeight)
    {
        if (!IsAvailable)
            return false;

        if (buffersInitialized && allocatedWidth == targetWidth && allocatedHeight == targetHeight)
            return true;

        var gl = state.Gl;
        if (!buffersInitialized)
        {
            for (int i = 0; i < MipLevels; i++)
            {
                fboA[i] = gl.GenFramebuffer();
                fboB[i] = gl.GenFramebuffer();
                texA[i] = gl.GenTexture();
                texB[i] = gl.GenTexture();
            }
        }

        int w = targetWidth;
        int h = targetHeight;
        for (int i = 0; i < MipLevels; i++)
        {
            w = Math.Max(1, w / 2);
            h = Math.Max(1, h / 2);
            mipWidths[i] = w;
            mipHeights[i] = h;
        }

        bool AllocateChain(InternalFormat format)
        {
            PixelType pixelType = format == InternalFormat.Rgba16f ? PixelType.HalfFloat : PixelType.UnsignedByte;
            gl.ActiveTexture(GLEnum.Texture0);

            for (int i = 0; i < MipLevels; i++)
            {
                uint mw = (uint)mipWidths[i];
                uint mh = (uint)mipHeights[i];

                if (!ConfigureAttachment(gl, fboA[i], texA[i], mw, mh, format, pixelType))
                    return false;
                if (!ConfigureAttachment(gl, fboB[i], texB[i], mw, mh, format, pixelType))
                    return false;
            }

            return true;
        }

        bool ok = AllocateChain(activeFormat);
        if (!ok && activeFormat != InternalFormat.Rgba8)
        {
            while (gl.GetError() != GLEnum.NoError) { }
            activeFormat = InternalFormat.Rgba8;
            ok = AllocateChain(activeFormat);
        }

        gl.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
        gl.BindTexture(TextureTarget.Texture2D, 0);
        Texture.InvalidateActiveTexture();

        if (!ok)
        {
            while (gl.GetError() != GLEnum.NoError) { }
            DeleteMipResources(gl);
            buffersInitialized = false;
            allocatedWidth = 0;
            allocatedHeight = 0;
            IsAvailable = false;
            return false;
        }

        allocatedWidth = targetWidth;
        allocatedHeight = targetHeight;
        buffersInitialized = true;
        return true;
    }

    static bool ConfigureAttachment(GL gl, uint fbo, uint tex, uint width, uint height, InternalFormat format, PixelType pixelType)
    {
        gl.BindTexture(TextureTarget.Texture2D, tex);
        unsafe
        {
            gl.TexImage2D(TextureTarget.Texture2D, 0, format, width, height, 0, PixelFormat.Rgba, pixelType, (void*)0);
        }
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureBaseLevel, 0);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMaxLevel, 0);

        gl.BindFramebuffer(FramebufferTarget.Framebuffer, fbo);
        gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, tex, 0);

        return gl.CheckFramebufferStatus(FramebufferTarget.Framebuffer) == GLEnum.FramebufferComplete;
    }

    public void Execute(FrameBuffer sceneTarget, int targetWidth, int targetHeight, Rect mapViewArea)
    {
        if (disposed || !IsAvailable || sceneTarget == null || mapViewArea == null)
            return;

        if (targetWidth <= 0 || targetHeight <= 0 || mapViewArea.Width <= 0 || mapViewArea.Height <= 0)
            return;

        if (!EnsureBuffers(targetWidth, targetHeight))
            return;

        var gl = state.Gl;
        gl.Disable(EnableCap.DepthTest);
        gl.Disable(EnableCap.CullFace);
        gl.Disable(EnableCap.Blend);
        gl.DepthMask(false);
        gl.BindVertexArray(fullscreenVao);

        // 1. Prefilter: 4-tap box inside mapViewArea with strict > 1.02 threshold -> mip0 (fboA[0]).
        float invW = 1.0f / targetWidth;
        float invH = 1.0f / targetHeight;
        float halfTexelU = 0.5f * invW;
        float halfTexelV = 0.5f * invH;

        float rawUMin = mapViewArea.X * invW;
        float rawUMax = (mapViewArea.X + mapViewArea.Width) * invW;
        float rawVMin = (targetHeight - (mapViewArea.Y + mapViewArea.Height)) * invH;
        float rawVMax = (targetHeight - mapViewArea.Y) * invH;

        float uMin = Math.Clamp(rawUMin + halfTexelU, 0.0f, 1.0f);
        float uMax = Math.Clamp(rawUMax - halfTexelU, uMin, 1.0f);
        float vMin = Math.Clamp(rawVMin + halfTexelV, 0.0f, 1.0f);
        float vMax = Math.Clamp(rawVMax - halfTexelV, vMin, 1.0f);

        gl.BindFramebuffer(FramebufferTarget.Framebuffer, fboA[0]);
        gl.Viewport(0, 0, (uint)mipWidths[0], (uint)mipHeights[0]);
        prefilterProgram.Use();
        prefilterProgram.SetInput("srcTex", 0);
        prefilterProgram.SetInputVector2("texelSize", halfTexelU, halfTexelV);
        prefilterProgram.SetInputVector4("rawViewRect", rawUMin, rawVMin, rawUMax, rawVMax);
        prefilterProgram.SetInputVector4("clampedViewRect", uMin, vMin, uMax, vMax);

        sceneTarget.BindAsTexture();
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
        try
        {
            gl.DrawArrays(PrimitiveType.Triangles, 0, 3);
        }
        finally
        {
            // Immediately restore Nearest on sceneTarget so final composite remains 1:1 sharp.
            gl.ActiveTexture(GLEnum.Texture0);
            sceneTarget.BindAsTexture();
            gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
            gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
        }

        // 2. Downsample chain: mip0 -> mip1 -> mip2.
        downsampleProgram.Use();
        downsampleProgram.SetInput("srcTex", 0);
        for (int i = 1; i < MipLevels; i++)
        {
            gl.BindFramebuffer(FramebufferTarget.Framebuffer, fboA[i]);
            gl.Viewport(0, 0, (uint)mipWidths[i], (uint)mipHeights[i]);
            downsampleProgram.SetInputVector2("texelSize", 1.0f / mipWidths[i - 1], 1.0f / mipHeights[i - 1]);
            gl.ActiveTexture(GLEnum.Texture0);
            gl.BindTexture(TextureTarget.Texture2D, texA[i - 1]);
            gl.DrawArrays(PrimitiveType.Triangles, 0, 3);
        }

        // 3. Separable 9-tap Gaussian blur on mip2 (H -> fboB[2], V -> fboA[2]).
        blurProgram.Use();
        blurProgram.SetInput("srcTex", 0);

        gl.BindFramebuffer(FramebufferTarget.Framebuffer, fboB[2]);
        gl.Viewport(0, 0, (uint)mipWidths[2], (uint)mipHeights[2]);
        blurProgram.SetInputVector2("blurStep", 1.0f / mipWidths[2], 0.0f);
        gl.ActiveTexture(GLEnum.Texture0);
        gl.BindTexture(TextureTarget.Texture2D, texA[2]);
        gl.DrawArrays(PrimitiveType.Triangles, 0, 3);

        gl.BindFramebuffer(FramebufferTarget.Framebuffer, fboA[2]);
        blurProgram.SetInputVector2("blurStep", 0.0f, 1.0f / mipHeights[2]);
        gl.BindTexture(TextureTarget.Texture2D, texB[2]);
        gl.DrawArrays(PrimitiveType.Triangles, 0, 3);

        // 4. Progressive H-blur + (V-blur + 4-tap tent upsample): mip2 -> mip1 -> mip0.
        for (int i = MipLevels - 2; i >= 0; i--)
        {
            float currInvW = 1.0f / mipWidths[i];
            float currInvH = 1.0f / mipHeights[i];

            // Horizontal blur: texA[i] -> fboB[i].
            blurProgram.Use();
            blurProgram.SetInput("srcTex", 0);
            blurProgram.SetInputVector2("blurStep", currInvW, 0.0f);
            gl.BindFramebuffer(FramebufferTarget.Framebuffer, fboB[i]);
            gl.Viewport(0, 0, (uint)mipWidths[i], (uint)mipHeights[i]);
            gl.ActiveTexture(GLEnum.Texture0);
            gl.BindTexture(TextureTarget.Texture2D, texA[i]);
            gl.DrawArrays(PrimitiveType.Triangles, 0, 3);

            // Vertical blur + upsample combine: texB[i] + tent(texA[i + 1]) -> fboA[i].
            float currWeight = i == 0 ? 0.45f : 0.55f;
            float lowWeight = 1.0f - currWeight;

            blurUpsampleProgram.Use();
            blurUpsampleProgram.SetInput("srcTex", 0);
            blurUpsampleProgram.SetInput("lowMipTex", 1);
            blurUpsampleProgram.SetInputVector2("blurStep", 0.0f, currInvH);
            blurUpsampleProgram.SetInputVector2("lowTexelSize", 1.0f / mipWidths[i + 1], 1.0f / mipHeights[i + 1]);
            blurUpsampleProgram.SetInputVector2("blendWeights", currWeight, lowWeight);

            gl.BindFramebuffer(FramebufferTarget.Framebuffer, fboA[i]);
            gl.ActiveTexture(GLEnum.Texture0);
            gl.BindTexture(TextureTarget.Texture2D, texB[i]);
            gl.ActiveTexture(GLEnum.Texture1);
            gl.BindTexture(TextureTarget.Texture2D, texA[i + 1]);
            gl.DrawArrays(PrimitiveType.Triangles, 0, 3);
        }

        // Cleanly restore GL state.
        gl.BindVertexArray(0);
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
        gl.ActiveTexture(GLEnum.Texture1);
        gl.BindTexture(TextureTarget.Texture2D, 0);
        gl.ActiveTexture(GLEnum.Texture0);
        gl.BindTexture(TextureTarget.Texture2D, 0);
        gl.Disable(EnableCap.Blend);
        gl.Disable(EnableCap.DepthTest);
        gl.Disable(EnableCap.CullFace);
        gl.DepthMask(true);
        Texture.InvalidateActiveTexture();
    }

    public void BindBloomTexture(int textureUnit = 1)
    {
        if (disposed)
            return;

        var gl = state.Gl;
        gl.ActiveTexture(GLEnum.Texture0 + textureUnit);
        gl.BindTexture(TextureTarget.Texture2D, BloomTextureId);
        Texture.InvalidateActiveTexture();
    }

    void DeleteMipResources(GL gl)
    {
        for (int i = 0; i < MipLevels; i++)
        {
            if (fboA[i] != 0) { gl.DeleteFramebuffer(fboA[i]); fboA[i] = 0; }
            if (fboB[i] != 0) { gl.DeleteFramebuffer(fboB[i]); fboB[i] = 0; }
            if (texA[i] != 0) { gl.DeleteTexture(texA[i]); texA[i] = 0; }
            if (texB[i] != 0) { gl.DeleteTexture(texB[i]); texB[i] = 0; }
        }
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        IsAvailable = false;

        prefilterProgram?.Dispose();
        downsampleProgram?.Dispose();
        blurProgram?.Dispose();
        blurUpsampleProgram?.Dispose();

        var gl = state.Gl;
        DeleteMipResources(gl);
        if (fallbackBlackTex != 0)
        {
            gl.DeleteTexture(fallbackBlackTex);
            fallbackBlackTex = 0;
        }
        if (fullscreenVao != 0)
        {
            gl.DeleteVertexArray(fullscreenVao);
            fullscreenVao = 0;
        }
        buffersInitialized = false;
        allocatedWidth = 0;
        allocatedHeight = 0;
    }
}
#endif
