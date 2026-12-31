using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Android.Util;
using SkiaSharp;

namespace Walgelijk.Android;

/// <summary>
/// High-performance OpenGL ES 3.0 implementation of <see cref="IGraphics"/> for Android.
/// <list type="bullet">
/// <item>Shares compiled/linked GL programs across materials with identical GLSL sources (eliminating mid-frame <c>glLinkProgram</c> stutters and redundant <c>glUseProgram</c> calls).</item>
/// <item>Maintains a full GL state shadow cache (program, FBO, viewport, VAO, active texture unit, 2D texture bindings, blend, cull, depth, stencil, scissor, color mask, and per-program uniforms).</item>
/// <item>Zero boxing in <see cref="SetUniform{T}"/> and zero <c>glGet*</c>/<c>glGetError</c> calls on hot per-frame paths.</item>
/// </list>
/// </summary>
public sealed unsafe class AndroidGraphics : IGraphics
{
    private const int MaxTrackedTexUnits = 32;
    private static readonly int[] MissingTextureIds = [-1];
    private static AndroidGraphics? activeInstance;

    private RenderTarget? currentTarget;
    private DrawBounds drawBounds;
    private StencilState stencil;
    private bool stencilUpdated = true;

    // ---- GL State Shadow Cache ----
    private int currentProgramHandle = -1;
    private int currentFramebufferHandle = 0;
    private int currentVao = -1;
    private int currentActiveTexUnit = -1;
    private readonly int[] boundTextures2D = new int[MaxTrackedTexUnits];

    private int viewportX = -1, viewportY = -1, viewportW = -1, viewportH = -1;
    private bool drawBoundEnabledCache;
    private int scissorX = int.MinValue, scissorY = int.MinValue, scissorW = -1, scissorH = -1;

    private BlendMode currentBlendMode = (BlendMode)(-1);
    private bool blendEnabled;
    private bool cullFaceEnabled;
    private bool depthTestEnabled;
    private bool stencilTestEnabled;
    private bool colorMaskEnabled = true;

    private bool? supportsHdrRenderTarget;
    private int maxTextureUnits = -1;
    private int contextGeneration = 1;

    // Reusable scratch buffers (zero per-frame heap alloc)
    private readonly float[] matrixBuffer = new float[16];
    private readonly byte[] singlePixelBuffer = new byte[4];

    // External OES video blit pipeline (for Android SurfaceTexture -> RenderTexture)
    private int oesBlitProgram;
    private int oesBlitVao;
    private int oesBlitVbo;
    private int oesTexMatrixLoc = -1;
    private int oesVideoTexLoc = -1;
    private bool oesBlitFailed;

    private volatile int glThreadId = -1;
    private readonly ConcurrentQueue<Action> pendingGlActions = new();
    private readonly ConcurrentDictionary<Material, byte> dirtyMaterials = new();

    private readonly Dictionary<RenderTarget, int> renderTargets = new();
    private readonly Dictionary<(string Vert, string Frag), CompiledProgram> programCache = new();
    private readonly Dictionary<Shader, CompiledProgram> shaderToProgram = new();
    private readonly Dictionary<Material, LoadedMaterial> materialCache = new();
    private readonly Dictionary<IReadableTexture, LoadedTexture> textureCache = new();
    private readonly Dictionary<RenderTexture, RenderTextureHandles> renderTextureCache = new();
    private readonly Dictionary<Type, IVertexBufferCache> vertexBufferCaches = new();

    internal int ContextGeneration => contextGeneration;

    public AndroidGraphics()
    {
        activeInstance = this;
        Array.Fill(boundTextures2D, -1);
    }

    public DrawBounds DrawBounds
    {
        get => drawBounds;
        set
        {
            drawBounds = value;
            if (currentTarget != null && IsOnGlThread)
                SetDrawBounds(value);
        }
    }

    public RenderTarget CurrentTarget
    {
        get => currentTarget!;
        set
        {
            if (currentTarget != value && IsOnGlThread && drawBounds.Enabled)
                SetDrawBounds(drawBounds);

            currentTarget = value;
            if (value == null || !IsOnGlThread) return;

            if (value is RenderTexture rt)
            {
                var handles = GetOrCreateRenderTexture(rt);
                renderTargets[rt] = handles.FramebufferId;
            }

            if (!renderTargets.TryGetValue(value, out int fbo))
            {
                Logger.Error("Attempt to set non-existent render target", nameof(CurrentTarget));
                return;
            }

            BindFramebufferCached(fbo);
            SetViewportCached(0, 0, Math.Max(1, (int)value.Size.X), Math.Max(1, (int)value.Size.Y));
            if (drawBounds.Enabled)
                SetDrawBounds(drawBounds);
        }
    }

    public StencilState Stencil
    {
        get => stencil;
        set
        {
            if (stencil.Enabled == value.Enabled &&
                stencil.AccessMode == value.AccessMode &&
                stencil.TestMode == value.TestMode &&
                !value.ShouldClear && !stencil.ShouldClear)
                return;
            stencilUpdated = true;
            stencil = value;
        }
    }

    internal void SetGlThreadCurrent(bool isCurrent)
    {
        glThreadId = isCurrent ? Environment.CurrentManagedThreadId : -1;
        if (isCurrent)
            InvalidateVolatileGlState();
    }

    private bool IsOnGlThread => glThreadId != -1 && Environment.CurrentManagedThreadId == glThreadId;

    internal void FlushPendingGlActions()
    {
        if (!IsOnGlThread || pendingGlActions.IsEmpty) return;
        while (pendingGlActions.TryDequeue(out var action))
        {
            try { action(); }
            catch (Exception ex) { Log.Error("Walgelijk.GL", $"Pending GL action failed: {ex}"); }
        }
    }

    internal void RegisterWindowRenderTarget(RenderTarget target)
    {
        renderTargets[target] = 0;
        currentTarget = target;
        currentFramebufferHandle = 0;
    }

    private void InvalidateVolatileGlState()
    {
        currentProgramHandle = -1;
        currentVao = -1;
        currentActiveTexUnit = -1;
        Array.Fill(boundTextures2D, -1);
        viewportX = viewportY = viewportW = viewportH = -1;
        currentBlendMode = (BlendMode)(-1);
        blendEnabled = false;
        cullFaceEnabled = false;
        depthTestEnabled = false;
        stencilTestEnabled = false;
        colorMaskEnabled = true;
        drawBoundEnabledCache = false;
        scissorX = scissorY = int.MinValue;
        scissorW = scissorH = -1;
        stencilUpdated = true;
    }

    internal void ResetGpuStateOnContextRecreate()
    {
        programCache.Clear();
        shaderToProgram.Clear();
        materialCache.Clear();
        textureCache.Clear();
        renderTextureCache.Clear();
        foreach (var cache in vertexBufferCaches.Values)
            cache.ClearWithoutDelete();
        vertexBufferCaches.Clear();

        currentFramebufferHandle = 0;
        InvalidateVolatileGlState();
        supportsHdrRenderTarget = null;
        maxTextureUnits = -1;
        oesBlitProgram = 0;
        oesBlitVao = 0;
        oesBlitVbo = 0;
        oesTexMatrixLoc = -1;
        oesVideoTexLoc = -1;
        oesBlitFailed = false;
        contextGeneration++;
    }

    public static string GetRendererString()
    {
        try
        {
            string renderer = GL30.GetString(GL30.GL_RENDERER);
            string version = GL30.GetString(GL30.GL_VERSION);
            return string.IsNullOrEmpty(renderer) ? "Android GLES 3.0" : $"{renderer} ({version})";
        }
        catch
        {
            return "Android GLES 3.0 (unavailable)";
        }
    }

    /// <summary>
    /// Reads a single RGBA8 pixel from the given framebuffer without calling <c>glGetIntegerv</c>
    /// and without corrupting the active framebuffer binding. Used by MIR's foreground decal check.
    /// </summary>
    public static void ReadPixelRgba(int framebuffer, int x, int y, byte[] rgba)
    {
        if (rgba.Length < 4) return;
        var inst = activeInstance;
        int prevFbo = inst != null ? inst.currentFramebufferHandle : 0;

        if (prevFbo != framebuffer)
            GL30.glBindFramebuffer(GL30.GL_FRAMEBUFFER, framebuffer);

        fixed (byte* ptr = rgba)
            GL30.glReadPixels(x, y, 1, 1, GL30.GL_RGBA, GL30.GL_UNSIGNED_BYTE, ptr);

        if (prevFbo != framebuffer)
            GL30.glBindFramebuffer(GL30.GL_FRAMEBUFFER, prevFbo);
    }

    // ==================== CACHED GL STATE HELPERS ====================

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void UseProgramCached(int program)
    {
        if (currentProgramHandle != program)
        {
            GL30.glUseProgram(program);
            currentProgramHandle = program;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void BindFramebufferCached(int fbo)
    {
        if (currentFramebufferHandle != fbo)
        {
            GL30.glBindFramebuffer(GL30.GL_FRAMEBUFFER, fbo);
            currentFramebufferHandle = fbo;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void SetViewportCached(int x, int y, int width, int height)
    {
        if (viewportX != x || viewportY != y || viewportW != width || viewportH != height)
        {
            GL30.glViewport(x, y, width, height);
            viewportX = x;
            viewportY = y;
            viewportW = width;
            viewportH = height;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void BindVaoCached(int vao)
    {
        if (currentVao != vao)
        {
            GL30.glBindVertexArray(vao);
            currentVao = vao;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ActiveTextureCached(int unit)
    {
        if (currentActiveTexUnit != unit)
        {
            GL30.glActiveTexture(GL30.GL_TEXTURE0 + unit);
            currentActiveTexUnit = unit;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void BindTexture2DCached(int unit, int handle)
    {
        if ((uint)unit < MaxTrackedTexUnits && boundTextures2D[unit] == handle)
            return;
        ActiveTextureCached(unit);
        GL30.glBindTexture(GL30.GL_TEXTURE_2D, handle);
        if ((uint)unit < MaxTrackedTexUnits)
            boundTextures2D[unit] = handle;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SetCullFaceCached(bool enabled)
    {
        if (cullFaceEnabled == enabled) return;
        cullFaceEnabled = enabled;
        if (enabled)
        {
            GL30.glEnable(GL30.GL_CULL_FACE);
            GL30.glCullFace(GL30.GL_BACK);
        }
        else
        {
            GL30.glDisable(GL30.GL_CULL_FACE);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SetDepthTestCached(bool enabled)
    {
        if (depthTestEnabled == enabled) return;
        depthTestEnabled = enabled;
        if (enabled) GL30.glEnable(GL30.GL_DEPTH_TEST);
        else GL30.glDisable(GL30.GL_DEPTH_TEST);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SetStencilTestCached(bool enabled)
    {
        if (stencilTestEnabled == enabled) return;
        stencilTestEnabled = enabled;
        if (enabled) GL30.glEnable(GL30.GL_STENCIL_TEST);
        else GL30.glDisable(GL30.GL_STENCIL_TEST);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SetColorMaskCached(bool enabled)
    {
        if (colorMaskEnabled == enabled) return;
        colorMaskEnabled = enabled;
        byte v = enabled ? (byte)1 : (byte)0;
        GL30.glColorMask(v, v, v, v);
    }

    private bool SupportsHdrFbo()
    {
        if (supportsHdrRenderTarget.HasValue) return supportsHdrRenderTarget.Value;
        string exts = GL30.GetString(GL30.GL_EXTENSIONS);
        supportsHdrRenderTarget = exts.Contains("GL_EXT_color_buffer_float", StringComparison.Ordinal) ||
                                  exts.Contains("GL_EXT_color_buffer_half_float", StringComparison.Ordinal);
        return supportsHdrRenderTarget.Value;
    }

    private int GetMaxTextureUnits()
    {
        if (maxTextureUnits < 0)
        {
            GL30.glGetIntegerv(GL30.GL_MAX_COMBINED_TEXTURE_IMAGE_UNITS, out maxTextureUnits);
            if (maxTextureUnits <= 0) maxTextureUnits = 16;
            if (maxTextureUnits > MaxTrackedTexUnits) maxTextureUnits = MaxTrackedTexUnits;
        }
        return maxTextureUnits;
    }

    // ==================== CORE DRAWING ====================

    public void Clear(Color color)
    {
        if (!IsOnGlThread) return;
        FlushPendingGlActions();

        // Ensure full-target clear even if a previous draw left scissor test or colorMask disabled
        // (prevents red/stale 1-2px edge lines around screen borders).
        bool restoreScissor = drawBoundEnabledCache;
        if (restoreScissor)
            GL30.glDisable(GL30.GL_SCISSOR_TEST);
        SetColorMaskCached(true);

        GL30.glClearColor(color.R, color.G, color.B, color.A);
        GL30.glClearDepthf(1f);
        GL30.glClearStencil(0);
        GL30.glStencilMask(0xFF);
        GL30.glClear(GL30.GL_COLOR_BUFFER_BIT | GL30.GL_DEPTH_BUFFER_BIT | GL30.GL_STENCIL_BUFFER_BIT);

        if (restoreScissor)
            GL30.glEnable(GL30.GL_SCISSOR_TEST);
    }

    public void Draw<TVertex>(VertexBuffer<TVertex> vertexBuffer, Material? material = null) where TVertex : struct
    {
        if (currentTarget == null || vertexBuffer == null || !IsOnGlThread) return;
        FlushPendingGlActions();
        material ??= Material.DefaultTextured;
        UpdateStencilState();
        PrepareVertexBuffer(vertexBuffer, material);
        int count = vertexBuffer.AmountOfIndicesToRender ?? vertexBuffer.IndexCount;
        if (count > 0)
            GL30.glDrawElements(ConvertPrimitive(vertexBuffer.PrimitiveType), count, GL30.GL_UNSIGNED_INT, IntPtr.Zero);
    }

    public void DrawInstanced<TVertex>(VertexBuffer<TVertex> vertexBuffer, int instanceCount, Material? material = null) where TVertex : struct
    {
        if (currentTarget == null || vertexBuffer == null || instanceCount <= 0 || !IsOnGlThread) return;
        FlushPendingGlActions();
        material ??= Material.DefaultTextured;
        UpdateStencilState();
        PrepareVertexBuffer(vertexBuffer, material);
        int count = vertexBuffer.AmountOfIndicesToRender ?? vertexBuffer.IndexCount;
        if (count > 0)
            GL30.glDrawElementsInstanced(ConvertPrimitive(vertexBuffer.PrimitiveType), count, GL30.GL_UNSIGNED_INT, IntPtr.Zero, instanceCount);
    }

    private void PrepareVertexBuffer<TVertex>(VertexBuffer<TVertex> vertexBuffer, Material material) where TVertex : struct
    {
        var loaded = SetMaterial(material);
        SetTransformationMatrixUniforms(loaded.Program);

        var cache = GetVertexBufferCache<TVertex>();
        var handles = cache.GetOrCreate(vertexBuffer);
        BindVaoCached(handles.VAO);

        if (vertexBuffer.HasChanged)
            cache.UpdateBuffer(vertexBuffer, handles);
        if (vertexBuffer.ExtraDataHasChanged)
            cache.UpdateExtraData(vertexBuffer, handles);
    }

    private void SetTransformationMatrixUniforms(CompiledProgram prog)
    {
        var target = currentTarget!;
        if (prog.ViewMatrixLoc >= 0)
        {
            var view = target.ViewMatrix;
            if (!prog.HasViewMatrix || prog.LastViewMatrix != view)
            {
                UploadMatrix4(prog.ViewMatrixLoc, view);
                prog.LastViewMatrix = view;
                prog.HasViewMatrix = true;
            }
        }
        if (prog.ProjectionMatrixLoc >= 0)
        {
            var proj = target.ProjectionMatrix;
            if (!prog.HasProjectionMatrix || prog.LastProjectionMatrix != proj)
            {
                UploadMatrix4(prog.ProjectionMatrixLoc, proj);
                prog.LastProjectionMatrix = proj;
                prog.HasProjectionMatrix = true;
            }
        }
        if (prog.ModelMatrixLoc >= 0)
        {
            UploadMatrix4(prog.ModelMatrixLoc, target.ModelMatrix);
        }
    }

    private LoadedMaterial SetMaterial(Material material)
    {
        if (currentBlendMode != material.BlendMode)
        {
            currentBlendMode = material.BlendMode;
            SetBlendMode(material.BlendMode);
        }

        if (material.StencilState.HasValue)
            Stencil = material.StencilState.Value;

        var loaded = GetOrCreateMaterial(material);
        if (dirtyMaterials.TryRemove(material, out _))
            loaded.Dirty = true;

        var prog = loaded.Program;
        UseProgramCached(prog.ProgramHandle);

        if (prog.LastAppliedMaterial != material || loaded.Dirty)
        {
            ApplyMaterialUniforms(loaded);
            prog.LastAppliedMaterial = material;
            loaded.Dirty = false;
        }

        ActivateTexturesFor(loaded);

        SetCullFaceCached(material.BackfaceCulling);
        SetDepthTestCached(currentTarget!.HasFlag(RenderTargetFlags.DepthStencil) && material.DepthTested);

        return loaded;
    }

    private void UpdateStencilState()
    {
        if (!stencilUpdated) return;
        stencilUpdated = false;

        SetColorMaskCached(true);
        if (stencil.Enabled)
        {
            if (stencil.ShouldClear)
            {
                GL30.glClearStencil(0);
                GL30.glStencilMask(0xFF);
                GL30.glClear(GL30.GL_STENCIL_BUFFER_BIT);
            }

            SetStencilTestCached(true);
            if (stencil.AccessMode == StencilAccessMode.Write)
            {
                SetDepthTestCached(false);
                GL30.glStencilMask(0xFF);
                SetColorMaskCached(false);
                GL30.glStencilOp(GL30.GL_REPLACE, GL30.GL_REPLACE, GL30.GL_REPLACE);
                GL30.glStencilFunc(GL30.GL_ALWAYS, 1, 0xFF);
                return;
            }

            GL30.glStencilMask(0);
            GL30.glStencilOp(GL30.GL_KEEP, GL30.GL_KEEP, GL30.GL_KEEP);
            if (stencil.TestMode == StencilTestMode.Inside)
                GL30.glStencilFunc(GL30.GL_EQUAL, 1, 0xFF);
            else if (stencil.TestMode == StencilTestMode.Outside)
                GL30.glStencilFunc(GL30.GL_NOTEQUAL, 1, 0xFF);
        }
        else
        {
            SetStencilTestCached(false);
        }
    }

    private void SetDrawBounds(DrawBounds bounds)
    {
        if (!bounds.Enabled)
        {
            if (drawBoundEnabledCache)
                GL30.glDisable(GL30.GL_SCISSOR_TEST);
            drawBoundEnabledCache = false;
            return;
        }

        float w = MathF.Max(0f, bounds.Size.X);
        float h = MathF.Max(0f, bounds.Size.Y);
        int x = (int)MathF.Round(bounds.Position.X);
        int y = (int)MathF.Round((currentTarget?.Size.Y ?? 0f) - bounds.Position.Y - h);
        int iw = (int)MathF.Round(w);
        int ih = (int)MathF.Round(h);

        if (scissorX != x || scissorY != y || scissorW != iw || scissorH != ih)
        {
            GL30.glScissor(x, y, iw, ih);
            scissorX = x;
            scissorY = y;
            scissorW = iw;
            scissorH = ih;
        }
        if (!drawBoundEnabledCache)
        {
            GL30.glEnable(GL30.GL_SCISSOR_TEST);
            drawBoundEnabledCache = true;
        }
    }

    private void SetBlendMode(BlendMode mode)
    {
        if (mode == BlendMode.Overwrite)
        {
            if (blendEnabled)
            {
                GL30.glDisable(GL30.GL_BLEND);
                blendEnabled = false;
            }
            return;
        }

        if (!blendEnabled)
        {
            GL30.glEnable(GL30.GL_BLEND);
            blendEnabled = true;
        }

        switch (mode)
        {
            case BlendMode.Negate:
                GL30.glBlendFuncSeparate(GL30.GL_ONE, GL30.GL_ONE, GL30.GL_ONE, GL30.GL_ONE);
                GL30.glBlendEquationSeparate(GL30.GL_FUNC_SUBTRACT, GL30.GL_FUNC_ADD);
                break;
            case BlendMode.Lighten:
                GL30.glBlendFuncSeparate(GL30.GL_SRC_ALPHA, GL30.GL_ONE_MINUS_SRC_ALPHA, GL30.GL_SRC_ALPHA, GL30.GL_ONE);
                GL30.glBlendEquationSeparate(GL30.GL_MAX, GL30.GL_FUNC_ADD);
                break;
            case BlendMode.Multiply:
                GL30.glBlendFuncSeparate(GL30.GL_DST_COLOR, GL30.GL_ONE_MINUS_SRC_ALPHA, GL30.GL_SRC_ALPHA, GL30.GL_ONE);
                GL30.glBlendEquationSeparate(GL30.GL_FUNC_ADD, GL30.GL_FUNC_ADD);
                break;
            case BlendMode.Screen:
                GL30.glBlendFuncSeparate(GL30.GL_ONE_MINUS_DST_COLOR, GL30.GL_ONE_MINUS_SRC_COLOR, GL30.GL_SRC_ALPHA, GL30.GL_ONE);
                GL30.glBlendEquationSeparate(GL30.GL_FUNC_ADD, GL30.GL_FUNC_ADD);
                break;
            case BlendMode.Addition:
                GL30.glBlendFuncSeparate(GL30.GL_SRC_ALPHA, GL30.GL_ONE, GL30.GL_SRC_ALPHA, GL30.GL_ONE);
                GL30.glBlendEquationSeparate(GL30.GL_FUNC_ADD, GL30.GL_FUNC_ADD);
                break;
            case BlendMode.Overlay:
                GL30.glBlendFuncSeparate(GL30.GL_ONE, GL30.GL_ONE_MINUS_SRC_COLOR, GL30.GL_ONE, GL30.GL_ONE_MINUS_SRC_ALPHA);
                GL30.glBlendEquationSeparate(GL30.GL_FUNC_ADD, GL30.GL_FUNC_ADD);
                break;
            case BlendMode.Darken:
                GL30.glBlendFuncSeparate(GL30.GL_DST_COLOR, GL30.GL_ONE, GL30.GL_ONE_MINUS_DST_COLOR, GL30.GL_ONE);
                GL30.glBlendEquationSeparate(GL30.GL_MIN, GL30.GL_FUNC_ADD);
                break;
            default: // AlphaBlend
                GL30.glBlendFuncSeparate(GL30.GL_SRC_ALPHA, GL30.GL_ONE_MINUS_SRC_ALPHA, GL30.GL_ONE, GL30.GL_ONE_MINUS_SRC_ALPHA);
                GL30.glBlendEquationSeparate(GL30.GL_FUNC_ADD, GL30.GL_FUNC_ADD);
                break;
        }
    }

    /// <summary>
    /// All engine callers go through <see cref="Material.SetUniform"/>, which stores the value in
    /// <see cref="Material.InternalUniforms"/> first. Marking the material dirty here avoids all
    /// generic struct boxing, avoids mid-Update GL program switches, and is 100% thread-safe.
    /// </summary>
    public void SetUniform<T>(Material material, string uniformName, T data)
    {
        if (material == null) return;
        if (IsOnGlThread && materialCache.TryGetValue(material, out var loaded))
            loaded.Dirty = true;
        else
            dirtyMaterials[material] = 1;
    }

    private void ApplyMaterialUniforms(LoadedMaterial loaded)
    {
        var prog = loaded.Program;
        var u = loaded.Material.InternalUniforms;

        // 1. Reset any shader default uniform that this material does not explicitly override
        var defaults = prog.ResolvedDefaults;
        for (int i = 0; i < defaults.Length; i++)
        {
            ref readonly var def = ref defaults[i];
            if (def.Location < 0 || HasMaterialOverride(u, def.Default))
                continue;

            switch (def.Default.Kind)
            {
                case UniformDefaultKind.Int:
                    prog.SetIntCached(def.Location, def.Default.IntValue);
                    break;
                case UniformDefaultKind.Float:
                    prog.SetFloatCached(def.Location, def.Default.X);
                    break;
                case UniformDefaultKind.Vec2:
                    prog.SetVec2Cached(def.Location, new Vector2(def.Default.X, def.Default.Y));
                    break;
                case UniformDefaultKind.Vec3:
                    prog.SetVec3Cached(def.Location, new Vector3(def.Default.X, def.Default.Y, def.Default.Z));
                    break;
                case UniformDefaultKind.Vec4:
                    prog.SetVec4Cached(def.Location, new Vector4(def.Default.X, def.Default.Y, def.Default.Z, def.Default.W));
                    break;
            }
        }

        // 2. Upload all material overrides (skipping unchanged values via per-program shadow cache)
        if (u.Integers.Count > 0)
        {
            foreach (var kv in u.Integers)
            {
                int loc = prog.GetUniformLocation(kv.Key);
                if (loc >= 0) prog.SetIntCached(loc, kv.Value);
            }
        }
        if (u.Floats.Count > 0)
        {
            foreach (var kv in u.Floats)
            {
                int loc = prog.GetUniformLocation(kv.Key);
                if (loc >= 0) prog.SetFloatCached(loc, kv.Value);
            }
        }
        if (u.Doubles.Count > 0)
        {
            foreach (var kv in u.Doubles)
            {
                int loc = prog.GetUniformLocation(kv.Key);
                if (loc >= 0) prog.SetFloatCached(loc, (float)kv.Value);
            }
        }
        if (u.Vec2s.Count > 0)
        {
            foreach (var kv in u.Vec2s)
            {
                int loc = prog.GetUniformLocation(kv.Key);
                if (loc >= 0) prog.SetVec2Cached(loc, kv.Value);
            }
        }
        if (u.Vec3s.Count > 0)
        {
            foreach (var kv in u.Vec3s)
            {
                int loc = prog.GetUniformLocation(kv.Key);
                if (loc >= 0) prog.SetVec3Cached(loc, kv.Value);
            }
        }
        if (u.Vec4s.Count > 0)
        {
            foreach (var kv in u.Vec4s)
            {
                int loc = prog.GetUniformLocation(kv.Key);
                if (loc >= 0) prog.SetVec4Cached(loc, kv.Value);
            }
        }
        if (u.Mat4s.Count > 0)
        {
            foreach (var kv in u.Mat4s)
            {
                int loc = prog.GetUniformLocation(kv.Key);
                if (loc >= 0) UploadMatrix4(loc, kv.Value);
            }
        }
        if (u.IntegerArrays.Count > 0)
        {
            foreach (var kv in u.IntegerArrays)
            {
                var arr = kv.Value;
                if (arr == null || arr.Length == 0) continue;
                int loc = prog.GetUniformLocation(kv.Key);
                if (loc >= 0) fixed (int* p = arr) GL30.glUniform1iv(loc, arr.Length, p);
            }
        }
        if (u.FloatArrays.Count > 0)
        {
            foreach (var kv in u.FloatArrays)
            {
                var arr = kv.Value;
                if (arr == null || arr.Length == 0) continue;
                int loc = prog.GetUniformLocation(kv.Key);
                if (loc >= 0) fixed (float* p = arr) GL30.glUniform1fv(loc, arr.Length, p);
            }
        }
        if (u.DoubleArrays.Count > 0)
        {
            foreach (var kv in u.DoubleArrays)
            {
                var da = kv.Value;
                if (da == null || da.Length == 0) continue;
                int loc = prog.GetUniformLocation(kv.Key);
                if (loc < 0) continue;
                float[] tmp = ArrayPool<float>.Shared.Rent(da.Length);
                for (int idx = 0; idx < da.Length; idx++) tmp[idx] = (float)da[idx];
                fixed (float* p = tmp) GL30.glUniform1fv(loc, da.Length, p);
                ArrayPool<float>.Shared.Return(tmp);
            }
        }
        if (u.Vec3Arrays.Count > 0)
        {
            foreach (var kv in u.Vec3Arrays)
            {
                var v3a = kv.Value;
                if (v3a == null || v3a.Length == 0) continue;
                int loc = prog.GetUniformLocation(kv.Key);
                if (loc < 0) continue;
                float[] tmp = ArrayPool<float>.Shared.Rent(v3a.Length * 3);
                int k = 0;
                for (int idx = 0; idx < v3a.Length; idx++)
                {
                    tmp[k++] = v3a[idx].X;
                    tmp[k++] = v3a[idx].Y;
                    tmp[k++] = v3a[idx].Z;
                }
                fixed (float* p = tmp) GL30.glUniform3fv(loc, v3a.Length, p);
                ArrayPool<float>.Shared.Return(tmp);
            }
        }
        if (u.Matrix4x4Arrays.Count > 0)
        {
            foreach (var kv in u.Matrix4x4Arrays)
            {
                var ma = kv.Value;
                if (ma == null || ma.Length == 0) continue;
                int loc = prog.GetUniformLocation(kv.Key);
                if (loc < 0) continue;
                float[] tmp = ArrayPool<float>.Shared.Rent(ma.Length * 16);
                int k = 0;
                for (int idx = 0; idx < ma.Length; idx++)
                {
                    var m = ma[idx];
                    tmp[k++] = m.M11; tmp[k++] = m.M12; tmp[k++] = m.M13; tmp[k++] = m.M14;
                    tmp[k++] = m.M21; tmp[k++] = m.M22; tmp[k++] = m.M23; tmp[k++] = m.M24;
                    tmp[k++] = m.M31; tmp[k++] = m.M32; tmp[k++] = m.M33; tmp[k++] = m.M34;
                    tmp[k++] = m.M41; tmp[k++] = m.M42; tmp[k++] = m.M43; tmp[k++] = m.M44;
                }
                fixed (float* p = tmp) GL30.glUniformMatrix4fv(loc, ma.Length, 0, p);
                ArrayPool<float>.Shared.Return(tmp);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasMaterialOverride(UniformDictionary u, in UniformDefault def) => def.Kind switch
    {
        UniformDefaultKind.Int => u.Integers.Count > 0 && u.Integers.ContainsKey(def.Name),
        UniformDefaultKind.Float => (u.Floats.Count > 0 && u.Floats.ContainsKey(def.Name)) ||
                                    (u.Doubles.Count > 0 && u.Doubles.ContainsKey(def.Name)),
        UniformDefaultKind.Vec2 => u.Vec2s.Count > 0 && u.Vec2s.ContainsKey(def.Name),
        UniformDefaultKind.Vec3 => u.Vec3s.Count > 0 && u.Vec3s.ContainsKey(def.Name),
        UniformDefaultKind.Vec4 => u.Vec4s.Count > 0 && u.Vec4s.ContainsKey(def.Name),
        _ => false
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void UploadMatrix4(int loc, in Matrix4x4 v)
    {
        matrixBuffer[0] = v.M11; matrixBuffer[1] = v.M12; matrixBuffer[2] = v.M13; matrixBuffer[3] = v.M14;
        matrixBuffer[4] = v.M21; matrixBuffer[5] = v.M22; matrixBuffer[6] = v.M23; matrixBuffer[7] = v.M24;
        matrixBuffer[8] = v.M31; matrixBuffer[9] = v.M32; matrixBuffer[10] = v.M33; matrixBuffer[11] = v.M34;
        matrixBuffer[12] = v.M41; matrixBuffer[13] = v.M42; matrixBuffer[14] = v.M43; matrixBuffer[15] = v.M44;
        fixed (float* p = matrixBuffer)
            GL30.glUniformMatrix4fv(loc, 1, 0, p);
    }

    private void ActivateTexturesFor(LoadedMaterial loaded)
    {
        var textures = loaded.Material.InternalUniforms.Textures;
        if (textures.Count == 0) return;

        var prog = loaded.Program;
        int maxUnits = GetMaxTextureUnits();

        // Fast path for single-texture materials (95%+ of all draws in MIR)
        if (textures.Count == 1)
        {
            foreach (var pair in textures)
            {
                if (pair.Value == null) return;
                int loc = prog.GetUniformLocation(pair.Key);
                if (loc < 0) return;
                var tex = GetOrCreateTexture(pair.Value);
                int unit = prog.GetOrAssignTextureUnit(loc, maxUnits);
                prog.SetIntCached(loc, unit);
                BindTexture2DCached(unit, tex.Handle);
            }
            return;
        }

        // Pass 1: Ensure every texture is uploaded/synced first (UploadTexture binds/unbinds unit 0)
        foreach (var pair in textures)
        {
            if (pair.Value != null)
                GetOrCreateTexture(pair.Value);
        }

        // Pass 2: Bind each texture to its assigned unit (skipping already-bound units)
        foreach (var pair in textures)
        {
            if (pair.Value == null) continue;
            int loc = prog.GetUniformLocation(pair.Key);
            if (loc < 0) continue;
            var tex = GetOrCreateTexture(pair.Value);
            int unit = prog.GetOrAssignTextureUnit(loc, maxUnits);
            prog.SetIntCached(loc, unit);
            BindTexture2DCached(unit, tex.Handle);
        }
    }

    // ==================== UPLOAD / DELETE / BLIT ====================

    public void Upload(object obj)
    {
        if (obj == null) return;
        if (!IsOnGlThread)
        {
            pendingGlActions.Enqueue(() => Upload(obj));
            return;
        }

        switch (obj)
        {
            case RenderTexture rt:
                GetOrCreateRenderTexture(rt);
                break;
            case IReadableTexture tex:
                GetOrCreateTexture(tex);
                break;
            case Material mat:
                GetOrCreateMaterial(mat);
                break;
            case Shader shader:
                GetOrCreateProgram(shader);
                break;
        }
    }

    public void Delete(object obj)
    {
        if (obj == null) return;
        if (!IsOnGlThread)
        {
            pendingGlActions.Enqueue(() => Delete(obj));
            return;
        }
        try
        {
            switch (obj)
            {
                case RenderTexture rt:
                    DeleteRenderTexture(rt);
                    break;
                case IReadableTexture tex:
                    DeleteTexture(tex);
                    break;
                case Material mat:
                    DeleteMaterial(mat);
                    break;
                case Shader shader:
                    DeleteShader(shader);
                    break;
            }
        }
        catch (Exception ex)
        {
            Logger.Error($"Failed to delete GPU object: {ex}", nameof(Delete));
        }
    }

    public void Upload<TVertex>(VertexBuffer<TVertex> graphicsObject) where TVertex : struct
    {
        if (graphicsObject == null) return;
        if (!IsOnGlThread)
        {
            pendingGlActions.Enqueue(() => Upload(graphicsObject));
            return;
        }
        var cache = GetVertexBufferCache<TVertex>();
        var handles = cache.GetOrCreate(graphicsObject);
        if (graphicsObject.HasChanged) cache.UpdateBuffer(graphicsObject, handles);
        if (graphicsObject.ExtraDataHasChanged) cache.UpdateExtraData(graphicsObject, handles);
    }

    public void Delete<TVertex>(VertexBuffer<TVertex> graphicsObject) where TVertex : struct
    {
        if (graphicsObject == null) return;
        if (!IsOnGlThread)
        {
            pendingGlActions.Enqueue(() => Delete(graphicsObject));
            return;
        }
        GetVertexBufferCache<TVertex>().Unload(graphicsObject);
    }

    public void Blit(RenderTexture source, RenderTexture destination)
    {
        if (!IsOnGlThread || source == null || destination == null) return;
        var src = GetOrCreateRenderTexture(source);
        var dst = GetOrCreateRenderTexture(destination);

        GL30.glBindFramebuffer(GL30.GL_READ_FRAMEBUFFER, src.FramebufferId);
        GL30.glBindFramebuffer(GL30.GL_DRAW_FRAMEBUFFER, dst.FramebufferId);
        GL30.glBlitFramebuffer(
            0, 0, source.Width, source.Height,
            0, 0, (int)destination.Size.X, (int)destination.Size.Y,
            GL30.GL_COLOR_BUFFER_BIT, GL30.GL_LINEAR);
        GL30.glBindFramebuffer(GL30.GL_FRAMEBUFFER, currentFramebufferHandle);
    }

    /// <summary>
    /// Blits an Android <c>GL_TEXTURE_EXTERNAL_OES</c> video frame into a standard <see cref="RenderTexture"/>
    /// using <c>SurfaceTexture.GetTransformMatrix</c>, while preserving all cached GL state.
    /// </summary>
    internal bool BlitExternalOesToRenderTexture(int oesTextureId, float[] stMatrix, RenderTexture destination)
    {
        if (!IsOnGlThread || oesTextureId <= 0 || stMatrix.Length < 16)
            return false;

        if (!EnsureOesBlitPipeline())
            return false;

        var dst = GetOrCreateRenderTexture(destination);
        int dstW = Math.Max(1, destination.Width);
        int dstH = Math.Max(1, destination.Height);

        GL30.glBindFramebuffer(GL30.GL_FRAMEBUFFER, dst.FramebufferId);
        GL30.glViewport(0, 0, dstW, dstH);

        GL30.glDisable(GL30.GL_SCISSOR_TEST);
        GL30.glDisable(GL30.GL_STENCIL_TEST);
        GL30.glDisable(GL30.GL_DEPTH_TEST);
        GL30.glDisable(GL30.GL_CULL_FACE);
        GL30.glDisable(GL30.GL_BLEND);
        GL30.glColorMask(1, 1, 1, 1);

        GL30.glUseProgram(oesBlitProgram);
        if (oesTexMatrixLoc >= 0)
        {
            fixed (float* pMat = stMatrix)
                GL30.glUniformMatrix4fv(oesTexMatrixLoc, 1, 0, pMat);
        }

        GL30.glActiveTexture(GL30.GL_TEXTURE0);
        GL30.glBindTexture(GL30.GL_TEXTURE_EXTERNAL_OES, oesTextureId);
        if (oesVideoTexLoc >= 0)
            GL30.glUniform1i(oesVideoTexLoc, 0);

        GL30.glBindVertexArray(oesBlitVao);
        GL30.glDrawArrays(GL30.GL_TRIANGLE_STRIP, 0, 4);

        GL30.glBindVertexArray(0);
        GL30.glBindTexture(GL30.GL_TEXTURE_EXTERNAL_OES, 0);

        // Restore previous framebuffer & invalidate shadow caches cleanly
        GL30.glBindFramebuffer(GL30.GL_FRAMEBUFFER, currentFramebufferHandle);
        InvalidateVolatileGlState();
        if (currentTarget != null)
            SetViewportCached(0, 0, Math.Max(1, (int)currentTarget.Size.X), Math.Max(1, (int)currentTarget.Size.Y));
        if (drawBounds.Enabled && currentTarget != null)
            SetDrawBounds(drawBounds);

        return true;
    }

    private bool EnsureOesBlitPipeline()
    {
        if (oesBlitProgram > 0 && oesBlitVao > 0)
            return true;
        if (oesBlitFailed)
            return false;

        const string vertSrc = """
            #version 300 es
            layout(location = 0) in vec2 aPos;
            layout(location = 1) in vec2 aUv;
            uniform mat4 uTexMatrix;
            out vec2 vUv;
            void main()
            {
                gl_Position = vec4(aPos, 0.0, 1.0);
                vUv = (uTexMatrix * vec4(aUv, 0.0, 1.0)).xy;
            }
            """;

        const string fragSrc = """
            #version 300 es
            #extension GL_OES_EGL_image_external_essl3 : require
            precision highp float;
            uniform samplerExternalOES uVideoTex;
            in vec2 vUv;
            out vec4 fragColor;
            void main()
            {
                fragColor = texture(uVideoTex, vUv);
            }
            """;

        int vs = GL30.glCreateShader(GL30.GL_VERTEX_SHADER);
        int fs = GL30.glCreateShader(GL30.GL_FRAGMENT_SHADER);
        if (!TryCompile(vs, vertSrc, "OES_VERT") || !TryCompile(fs, fragSrc, "OES_FRAG"))
        {
            GL30.glDeleteShader(vs);
            GL30.glDeleteShader(fs);
            oesBlitFailed = true;
            return false;
        }

        int prog = GL30.glCreateProgram();
        GL30.glAttachShader(prog, vs);
        GL30.glAttachShader(prog, fs);
        GL30.glLinkProgram(prog);
        GL30.glDeleteShader(vs);
        GL30.glDeleteShader(fs);

        GL30.glGetProgramiv(prog, GL30.GL_LINK_STATUS, out int linked);
        if (linked == 0)
        {
            Log.Error("Walgelijk.GL", $"OES blit program link error: {GL30.GetProgramInfoLog(prog)}");
            GL30.glDeleteProgram(prog);
            oesBlitFailed = true;
            return false;
        }

        oesBlitProgram = prog;
        oesTexMatrixLoc = GL30.GetUniformLocation(prog, "uTexMatrix");
        oesVideoTexLoc = GL30.GetUniformLocation(prog, "uVideoTex");

        float[] quadVerts =
        [
            -1f, -1f, 0f, 0f,
             1f, -1f, 1f, 0f,
            -1f,  1f, 0f, 1f,
             1f,  1f, 1f, 1f
        ];

        GL30.glGenVertexArrays(1, out oesBlitVao);
        GL30.glGenBuffers(1, out oesBlitVbo);
        GL30.glBindVertexArray(oesBlitVao);
        GL30.glBindBuffer(GL30.GL_ARRAY_BUFFER, oesBlitVbo);
        fixed (float* pVerts = quadVerts)
            GL30.glBufferData(GL30.GL_ARRAY_BUFFER, (nint)(quadVerts.Length * sizeof(float)), pVerts, GL30.GL_STATIC_DRAW);

        const int stride = 4 * sizeof(float);
        GL30.glEnableVertexAttribArray(0);
        GL30.glVertexAttribPointer(0, 2, GL30.GL_FLOAT, 0, stride, IntPtr.Zero);
        GL30.glEnableVertexAttribArray(1);
        GL30.glVertexAttribPointer(1, 2, GL30.GL_FLOAT, 0, stride, (nint)(2 * sizeof(float)));

        GL30.glBindVertexArray(0);
        GL30.glBindBuffer(GL30.GL_ARRAY_BUFFER, 0);
        currentVao = -1;

        Log.Info("Walgelijk.GL", "GLES3 OES video blit pipeline initialized.");
        return true;
    }

    public bool TryGetId(RenderTexture graphicsObject, out int frameBufferId, out int[] textureId)
    {
        if (renderTextureCache.TryGetValue(graphicsObject, out var handles))
        {
            frameBufferId = handles.FramebufferId;
            textureId = handles.TextureIds;
            return true;
        }
        frameBufferId = -1;
        textureId = MissingTextureIds;
        return false;
    }

    public bool TryGetId(IReadableTexture graphicsObject, out int textureId)
    {
        if (textureCache.TryGetValue(graphicsObject, out var tex))
        {
            textureId = tex.Handle;
            return true;
        }
        textureId = -1;
        return false;
    }

    public int TryGetId<TVertex>(VertexBuffer<TVertex> graphicsObject, out int vertexBufferId, out int indexBufferId, out int vertexArrayId, ref int[] vertexAttributeIds) where TVertex : struct
    {
        var cache = GetVertexBufferCache<TVertex>();
        if (cache.TryGet(graphicsObject, out var handles))
        {
            int count = Math.Min(handles.ExtraVBOs.Length, vertexAttributeIds.Length);
            for (int i = 0; i < count; i++)
                vertexAttributeIds[i] = handles.ExtraVBOs[i];
            vertexBufferId = handles.VBO;
            indexBufferId = handles.IBO;
            vertexArrayId = handles.VAO;
            return count;
        }
        vertexBufferId = indexBufferId = vertexArrayId = -1;
        return -1;
    }

    public bool TryGetId(Material graphicsObject, out int id)
    {
        if (materialCache.TryGetValue(graphicsObject, out var mat))
        {
            id = mat.Program.ProgramHandle;
            return true;
        }
        id = -1;
        return false;
    }

    public Color SampleTexture(IReadableTexture tex, int x, int y)
    {
        if (x < 0 || y < 0 || x >= tex.Width || y >= tex.Height)
            return Colors.Transparent;

        if (tex is RenderTexture rt && TryGetId(rt, out int fbo, out _))
        {
            ReadPixelRgba(fbo, x, y, singlePixelBuffer);
            return new Color(singlePixelBuffer[0], singlePixelBuffer[1], singlePixelBuffer[2], singlePixelBuffer[3]);
        }

        if (TryGetId(tex, out int texId))
        {
            GL30.glGenFramebuffers(1, out int tmpFbo);
            GL30.glBindFramebuffer(GL30.GL_FRAMEBUFFER, tmpFbo);
            GL30.glFramebufferTexture2D(GL30.GL_FRAMEBUFFER, GL30.GL_COLOR_ATTACHMENT0, GL30.GL_TEXTURE_2D, texId, 0);
            if (GL30.glCheckFramebufferStatus(GL30.GL_FRAMEBUFFER) == GL30.GL_FRAMEBUFFER_COMPLETE)
            {
                fixed (byte* p = singlePixelBuffer)
                    GL30.glReadPixels(x, y, 1, 1, GL30.GL_RGBA, GL30.GL_UNSIGNED_BYTE, p);
            }
            else
            {
                Array.Clear(singlePixelBuffer, 0, 4);
            }
            GL30.glBindFramebuffer(GL30.GL_FRAMEBUFFER, currentFramebufferHandle);
            GL30.glDeleteFramebuffers(1, ref tmpFbo);
            return new Color(singlePixelBuffer[0], singlePixelBuffer[1], singlePixelBuffer[2], singlePixelBuffer[3]);
        }

        return tex.GetPixel(x, y);
    }

    public void SaveTexture(FileStream output, IReadableTexture texture)
    {
        int w = texture.Width;
        int h = texture.Height;
        if (w <= 0 || h <= 0) return;

        byte[] bytes = new byte[w * h * 4];
        bool readOk = false;

        if (texture is RenderTexture rt && TryGetId(rt, out int fbo, out _))
        {
            GL30.glBindFramebuffer(GL30.GL_FRAMEBUFFER, fbo);
            fixed (byte* p = bytes)
                GL30.glReadPixels(0, 0, w, h, GL30.GL_RGBA, GL30.GL_UNSIGNED_BYTE, p);
            GL30.glBindFramebuffer(GL30.GL_FRAMEBUFFER, currentFramebufferHandle);
            readOk = true;
        }
        else if (TryGetId(texture, out int texId))
        {
            GL30.glGenFramebuffers(1, out int tmpFbo);
            GL30.glBindFramebuffer(GL30.GL_FRAMEBUFFER, tmpFbo);
            GL30.glFramebufferTexture2D(GL30.GL_FRAMEBUFFER, GL30.GL_COLOR_ATTACHMENT0, GL30.GL_TEXTURE_2D, texId, 0);
            if (GL30.glCheckFramebufferStatus(GL30.GL_FRAMEBUFFER) == GL30.GL_FRAMEBUFFER_COMPLETE)
            {
                fixed (byte* p = bytes)
                    GL30.glReadPixels(0, 0, w, h, GL30.GL_RGBA, GL30.GL_UNSIGNED_BYTE, p);
                readOk = true;
            }
            GL30.glBindFramebuffer(GL30.GL_FRAMEBUFFER, currentFramebufferHandle);
            GL30.glDeleteFramebuffers(1, ref tmpFbo);
        }

        if (!readOk) return;

        using var bitmap = new SKBitmap(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        Marshal.Copy(bytes, 0, bitmap.GetPixels(), bytes.Length);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        data.SaveTo(output);
    }

    // ==================== SHARED SHADER PROGRAM & MATERIAL CACHES ====================

    private CompiledProgram GetOrCreateProgram(Shader shader)
    {
        if (!shader.NeedsUpdate && shaderToProgram.TryGetValue(shader, out var cached))
            return cached;

        var key = (shader.VertexShader ?? string.Empty, shader.FragmentShader ?? string.Empty);
        if (!shader.NeedsUpdate && programCache.TryGetValue(key, out var shared))
        {
            shaderToProgram[shader] = shared;
            return shared;
        }

        var compiled = CompileAndLinkProgram(key.Item1, key.Item2);
        programCache[key] = compiled;
        shaderToProgram[shader] = compiled;
        shader.NeedsUpdate = false;
        return compiled;
    }

    private static CompiledProgram CompileAndLinkProgram(string rawVert, string rawFrag)
    {
        string vertSrc = GlslEs3Transpiler.Transpile(rawVert, isFragment: false, out var vertDefaults);
        string fragSrc = GlslEs3Transpiler.Transpile(rawFrag, isFragment: true, out var fragDefaults);

        int vs = GL30.glCreateShader(GL30.GL_VERTEX_SHADER);
        int fs = GL30.glCreateShader(GL30.GL_FRAGMENT_SHADER);
        try
        {
            if (!TryCompile(vs, vertSrc, "VERT"))
                throw new Exception("Vertex shader failed to compile on GLES 3.0");
            if (!TryCompile(fs, fragSrc, "FRAG"))
                throw new Exception("Fragment shader failed to compile on GLES 3.0");

            int prog = GL30.glCreateProgram();
            GL30.glAttachShader(prog, vs);
            GL30.glAttachShader(prog, fs);
            GL30.glLinkProgram(prog);
            GL30.glGetProgramiv(prog, GL30.GL_LINK_STATUS, out int linked);
            if (linked == 0)
            {
                string log = GL30.GetProgramInfoLog(prog);
                GL30.glDeleteProgram(prog);
                throw new Exception($"Shader program failed to link: {log}");
            }

            var allDefaults = new List<UniformDefault>(vertDefaults.Count + fragDefaults.Count);
            allDefaults.AddRange(vertDefaults);
            allDefaults.AddRange(fragDefaults);
            return new CompiledProgram(prog, allDefaults);
        }
        finally
        {
            // Shaders can be deleted immediately once attached & linked in GLES 3.0
            GL30.glDeleteShader(vs);
            GL30.glDeleteShader(fs);
        }
    }

    private static bool TryCompile(int handle, string code, string stage)
    {
        GL30.ShaderSource(handle, code);
        GL30.glCompileShader(handle);
        GL30.glGetShaderiv(handle, GL30.GL_COMPILE_STATUS, out int status);
        if (status == 0)
        {
            string log = GL30.GetShaderInfoLog(handle);
            Log.Error("Walgelijk.GL", $"GLES3 {stage} shader {handle} compile error:\n{log}\n--- SOURCE ---\n{code}");
            Logger.Error($"GLES3 {stage} shader {handle} compile error:\n{log}", nameof(AndroidGraphics));
            return false;
        }
        return true;
    }

    private void DeleteShader(Shader shader)
    {
        shaderToProgram.Remove(shader);
    }

    private LoadedMaterial GetOrCreateMaterial(Material material)
    {
        if (materialCache.TryGetValue(material, out var loaded))
        {
            if (material.Shader.NeedsUpdate)
            {
                loaded.Program = GetOrCreateProgram(material.Shader);
                loaded.Dirty = true;
            }
            return loaded;
        }

        try
        {
            var prog = GetOrCreateProgram(material.Shader);
            loaded = new LoadedMaterial(material, prog);
            materialCache[material] = loaded;
            return loaded;
        }
        catch (Exception ex)
        {
            Log.Error("Walgelijk.GL", $"Material creation failed: {ex}");
            Logger.Error($"Material creation failed: {ex.Message}", nameof(AndroidGraphics));
            if (material != Material.DefaultTextured)
                return GetOrCreateMaterial(Material.DefaultTextured);
            throw;
        }
    }

    private void DeleteMaterial(Material material)
    {
        dirtyMaterials.TryRemove(material, out _);
        if (materialCache.Remove(material, out var loaded))
        {
            if (loaded.Program.LastAppliedMaterial == material)
                loaded.Program.LastAppliedMaterial = null;
        }
    }

    // ==================== TEXTURE & RENDERTEXTURE CACHES ====================

    private LoadedTexture GetOrCreateTexture(IReadableTexture tex)
    {
        if (tex is PseudoTexture pseudo)
            return new LoadedTexture(pseudo.Width, pseudo.Height, pseudo.TextureHandle, pseudo.WrapMode, pseudo.FilterMode);

        if (textureCache.TryGetValue(tex, out var loaded))
        {
            if (tex.NeedsUpdate)
            {
                UploadTexture(tex, loaded.Handle);
                loaded.Width = tex.Width;
                loaded.Height = tex.Height;
                loaded.WrapMode = tex.WrapMode;
                loaded.FilterMode = tex.FilterMode;
            }
            else if (loaded.WrapMode != tex.WrapMode || loaded.FilterMode != tex.FilterMode)
            {
                // Work around Walgelijk.Texture.WrapMode/FilterMode setter bug that skips NeedsUpdate
                SyncTextureParameters(loaded.Handle, tex);
                loaded.WrapMode = tex.WrapMode;
                loaded.FilterMode = tex.FilterMode;
            }
            return loaded;
        }

        GL30.glGenTextures(1, out int handle);
        UploadTexture(tex, handle);
        loaded = new LoadedTexture(tex.Width, tex.Height, handle, tex.WrapMode, tex.FilterMode);
        textureCache[tex] = loaded;
        return loaded;
    }

    private void SyncTextureParameters(int handle, IReadableTexture raw)
    {
        BindTexture2DCached(0, handle);
        int wrap = ConvertWrapMode(raw.WrapMode);
        int filter = ConvertFilterMode(raw.FilterMode);
        GL30.glTexParameteri(GL30.GL_TEXTURE_2D, GL30.GL_TEXTURE_WRAP_S, wrap);
        GL30.glTexParameteri(GL30.GL_TEXTURE_2D, GL30.GL_TEXTURE_WRAP_T, wrap);
        GL30.glTexParameteri(GL30.GL_TEXTURE_2D, GL30.GL_TEXTURE_MIN_FILTER, raw.GenerateMipmaps ? GL30.GL_LINEAR_MIPMAP_LINEAR : filter);
        GL30.glTexParameteri(GL30.GL_TEXTURE_2D, GL30.GL_TEXTURE_MAG_FILTER, filter);
    }

    private void UploadTexture(IReadableTexture raw, int handle)
    {
        BindTexture2DCached(0, handle);

        int wrap = ConvertWrapMode(raw.WrapMode);
        int filter = ConvertFilterMode(raw.FilterMode);
        GL30.glTexParameteri(GL30.GL_TEXTURE_2D, GL30.GL_TEXTURE_WRAP_S, wrap);
        GL30.glTexParameteri(GL30.GL_TEXTURE_2D, GL30.GL_TEXTURE_WRAP_T, wrap);
        GL30.glTexParameteri(GL30.GL_TEXTURE_2D, GL30.GL_TEXTURE_MIN_FILTER, raw.GenerateMipmaps ? GL30.GL_LINEAR_MIPMAP_LINEAR : filter);
        GL30.glTexParameteri(GL30.GL_TEXTURE_2D, GL30.GL_TEXTURE_MAG_FILTER, filter);

        bool useHdr = raw.HDR && (!(raw is RenderTexture) || SupportsHdrFbo());
        ReadOnlySpan<Color> pixels = raw.ReadPixels();
        int pixelCount = raw.Width * raw.Height;

        if (pixels.Length == pixelCount && pixelCount > 0)
        {
            if (useHdr)
            {
                int len = pixelCount * 4;
                float[] buf = ArrayPool<float>.Shared.Rent(len);
                fixed (Color* srcPtr = pixels)
                fixed (float* dstPtr = buf)
                {
                    float* d = dstPtr;
                    for (int i = 0; i < pixelCount; i++)
                    {
                        Color c = srcPtr[i];
                        d[0] = c.R; d[1] = c.G; d[2] = c.B; d[3] = c.A;
                        d += 4;
                    }
                    GL30.glTexImage2D(GL30.GL_TEXTURE_2D, 0, GL30.GL_RGBA16F, raw.Width, raw.Height, 0, GL30.GL_RGBA, GL30.GL_FLOAT, dstPtr);
                }
                ArrayPool<float>.Shared.Return(buf);
            }
            else
            {
                int len = pixelCount * 4;
                byte[] buf = ArrayPool<byte>.Shared.Rent(len);
                fixed (Color* srcPtr = pixels)
                fixed (byte* dstPtr = buf)
                {
                    byte* d = dstPtr;
                    for (int i = 0; i < pixelCount; i++)
                    {
                        Color c = srcPtr[i];
                        d[0] = (byte)Math.Clamp((int)(c.R * 255f + 0.5f), 0, 255);
                        d[1] = (byte)Math.Clamp((int)(c.G * 255f + 0.5f), 0, 255);
                        d[2] = (byte)Math.Clamp((int)(c.B * 255f + 0.5f), 0, 255);
                        d[3] = (byte)Math.Clamp((int)(c.A * 255f + 0.5f), 0, 255);
                        d += 4;
                    }
                    GL30.glTexImage2D(GL30.GL_TEXTURE_2D, 0, GL30.GL_RGBA8, raw.Width, raw.Height, 0, GL30.GL_RGBA, GL30.GL_UNSIGNED_BYTE, dstPtr);
                }
                ArrayPool<byte>.Shared.Return(buf);
            }
        }
        else
        {
            if (useHdr)
                GL30.glTexImage2D(GL30.GL_TEXTURE_2D, 0, GL30.GL_RGBA16F, Math.Max(1, raw.Width), Math.Max(1, raw.Height), 0, GL30.GL_RGBA, GL30.GL_FLOAT, null);
            else
                GL30.glTexImage2D(GL30.GL_TEXTURE_2D, 0, GL30.GL_RGBA8, Math.Max(1, raw.Width), Math.Max(1, raw.Height), 0, GL30.GL_RGBA, GL30.GL_UNSIGNED_BYTE, null);
        }

        if (raw.GenerateMipmaps)
            GL30.glGenerateMipmap(GL30.GL_TEXTURE_2D);

        raw.NeedsUpdate = false;
        if (raw is Texture texObj)
        {
            // Release CPU pixel buffer directly WITHOUT calling texObj.DisposeLocalCopy(),
            // because Walgelijk.Texture.DisposeLocalCopy() invokes blocking GC.Collect() on every upload
            // (triggering 50+ full Mono+ART bridge GCs per second on Android).
            if (texObj.DisposeLocalCopyAfterUpload)
                texObj.RawData = null;
        }
        else if (raw is IExternal<Color> ext && ext.DisposeLocalCopyAfterUpload)
        {
            ext.DisposeLocalCopy();
        }
    }

    private void DeleteTexture(IReadableTexture tex)
    {
        if (textureCache.Remove(tex, out var loaded))
        {
            int h = loaded.Handle;
            ClearTextureFromBindingCache(h);
            GL30.glDeleteTextures(1, ref h);
        }
    }

    internal void DeleteRawTexture(int textureId)
    {
        if (textureId <= 0) return;
        if (!IsOnGlThread)
        {
            pendingGlActions.Enqueue(() =>
            {
                int h = textureId;
                ClearTextureFromBindingCache(h);
                GL30.glDeleteTextures(1, ref h);
            });
            return;
        }
        int id = textureId;
        ClearTextureFromBindingCache(id);
        GL30.glDeleteTextures(1, ref id);
    }

    private void ClearTextureFromBindingCache(int handle)
    {
        for (int i = 0; i < MaxTrackedTexUnits; i++)
        {
            if (boundTextures2D[i] == handle)
                boundTextures2D[i] = -1;
        }
    }

    private RenderTextureHandles GetOrCreateRenderTexture(RenderTexture rt)
    {
        int rtW = Math.Max(1, rt.Width);
        int rtH = Math.Max(1, rt.Height);

        if (renderTextureCache.TryGetValue(rt, out var existing))
        {
            if (existing.Width == rtW && existing.Height == rtH)
                return existing;

            // Size changed: cleanly recreate FBO and attachments so color & depth dimensions always match
            DeleteRenderTexture(rt);
        }

        GL30.glGenFramebuffers(1, out int fbo);
        GL30.glBindFramebuffer(GL30.GL_FRAMEBUFFER, fbo);

        int colorTex = GetOrCreateTexture(rt).Handle;
        GL30.glFramebufferTexture2D(GL30.GL_FRAMEBUFFER, GL30.GL_COLOR_ATTACHMENT0, GL30.GL_TEXTURE_2D, colorTex, 0);

        int[] texIds;
        if (rt.HasFlag(RenderTargetFlags.DepthStencil))
        {
            GL30.glGenTextures(1, out int depthTex);
            texIds = [colorTex, depthTex];
            BindTexture2DCached(0, depthTex);
            GL30.glTexImage2D(GL30.GL_TEXTURE_2D, 0, GL30.GL_DEPTH24_STENCIL8, rtW, rtH, 0, GL30.GL_DEPTH_STENCIL, GL30.GL_UNSIGNED_INT_24_8, null);
            int filter = ConvertFilterMode(rt.FilterMode);
            GL30.glTexParameteri(GL30.GL_TEXTURE_2D, GL30.GL_TEXTURE_WRAP_S, GL30.GL_CLAMP_TO_EDGE);
            GL30.glTexParameteri(GL30.GL_TEXTURE_2D, GL30.GL_TEXTURE_WRAP_T, GL30.GL_CLAMP_TO_EDGE);
            GL30.glTexParameteri(GL30.GL_TEXTURE_2D, GL30.GL_TEXTURE_MIN_FILTER, filter);
            GL30.glTexParameteri(GL30.GL_TEXTURE_2D, GL30.GL_TEXTURE_MAG_FILTER, filter);
            GL30.glFramebufferTexture2D(GL30.GL_FRAMEBUFFER, GL30.GL_DEPTH_STENCIL_ATTACHMENT, GL30.GL_TEXTURE_2D, depthTex, 0);
            rt.DepthBuffer = new PseudoTexture(depthTex, rtW, rtH);
        }
        else
        {
            texIds = [colorTex];
        }

        int status = GL30.glCheckFramebufferStatus(GL30.GL_FRAMEBUFFER);
        if (status != GL30.GL_FRAMEBUFFER_COMPLETE)
        {
            Logger.Error($"Could not create RenderTexture (FBO status 0x{status:X})", nameof(AndroidGraphics));
        }
        else
        {
            bool restoreScissor = drawBoundEnabledCache;
            if (restoreScissor) GL30.glDisable(GL30.GL_SCISSOR_TEST);
            SetColorMaskCached(true);
            GL30.glClearColor(0, 0, 0, 0);
            GL30.glClear(GL30.GL_COLOR_BUFFER_BIT | GL30.GL_DEPTH_BUFFER_BIT | GL30.GL_STENCIL_BUFFER_BIT);
            if (restoreScissor) GL30.glEnable(GL30.GL_SCISSOR_TEST);
        }

        GL30.glBindFramebuffer(GL30.GL_FRAMEBUFFER, currentFramebufferHandle);

        var handles = new RenderTextureHandles(fbo, texIds, rt, rtW, rtH);
        renderTextureCache[rt] = handles;
        renderTargets[rt] = fbo;
        return handles;
    }

    private void DeleteRenderTexture(RenderTexture rt)
    {
        if (!renderTextureCache.Remove(rt, out var handles))
            return;

        rt.DepthBuffer?.Dispose();
        rt.DepthBuffer = null!;
        renderTargets.Remove(rt);
        DeleteTexture(rt);

        if (handles.FramebufferId > 0)
        {
            int fbo = handles.FramebufferId;
            if (currentFramebufferHandle == fbo)
            {
                currentFramebufferHandle = 0;
                GL30.glBindFramebuffer(GL30.GL_FRAMEBUFFER, 0);
            }
            GL30.glDeleteFramebuffers(1, ref fbo);
        }

        // TextureIds[0] was already deleted by DeleteTexture(rt); delete depth attachment if present
        for (int i = 1; i < handles.TextureIds.Length; i++)
        {
            int tid = handles.TextureIds[i];
            if (tid > 0)
            {
                ClearTextureFromBindingCache(tid);
                GL30.glDeleteTextures(1, ref tid);
            }
        }
    }

    // ==================== VERTEX BUFFER CACHES ====================

    private VertexBufferCache<TVertex> GetVertexBufferCache<TVertex>() where TVertex : struct
    {
        var type = typeof(TVertex);
        if (!vertexBufferCaches.TryGetValue(type, out var cache))
        {
            cache = new VertexBufferCache<TVertex>(this);
            vertexBufferCaches[type] = cache;
        }
        return (VertexBufferCache<TVertex>)cache;
    }

    private static int ConvertPrimitive(Primitive p) => p switch
    {
        Primitive.Points => GL30.GL_POINTS,
        Primitive.Lines => GL30.GL_LINES,
        Primitive.LineLoop => GL30.GL_LINE_LOOP,
        Primitive.LineStrip => GL30.GL_LINE_STRIP,
        Primitive.Triangles => GL30.GL_TRIANGLES,
        Primitive.TriangleStrip => GL30.GL_TRIANGLE_STRIP,
        Primitive.TriangleFan => GL30.GL_TRIANGLE_FAN,
        _ => GL30.GL_TRIANGLES
    };

    private static int ConvertWrapMode(WrapMode m) => m switch
    {
        WrapMode.Clamp => GL30.GL_CLAMP_TO_EDGE,
        WrapMode.Repeat => GL30.GL_REPEAT,
        WrapMode.Mirror => GL30.GL_MIRRORED_REPEAT,
        _ => GL30.GL_CLAMP_TO_EDGE
    };

    private static int ConvertFilterMode(FilterMode f) => f switch
    {
        FilterMode.Nearest => GL30.GL_NEAREST,
        FilterMode.Linear => GL30.GL_LINEAR,
        _ => GL30.GL_LINEAR
    };

    // ==================== INTERNAL HELPER TYPES ====================

    private readonly struct ResolvedUniformDefault(UniformDefault def, int location)
    {
        public readonly UniformDefault Default = def;
        public readonly int Location = location;
    }

    private sealed class CompiledProgram
    {
        public readonly int ProgramHandle;
        public readonly int ModelMatrixLoc;
        public readonly int ViewMatrixLoc;
        public readonly int ProjectionMatrixLoc;
        public readonly ResolvedUniformDefault[] ResolvedDefaults;

        public Material? LastAppliedMaterial;
        public bool HasViewMatrix;
        public Matrix4x4 LastViewMatrix;
        public bool HasProjectionMatrix;
        public Matrix4x4 LastProjectionMatrix;

        private readonly Dictionary<string, int> uniformLocations = new();
        private readonly Dictionary<int, int> textureUnits = new();
        private readonly Dictionary<int, int> cachedInts = new();
        private readonly Dictionary<int, float> cachedFloats = new();
        private readonly Dictionary<int, Vector2> cachedVec2s = new();
        private readonly Dictionary<int, Vector3> cachedVec3s = new();
        private readonly Dictionary<int, Vector4> cachedVec4s = new();

        public CompiledProgram(int programHandle, List<UniformDefault> defaults)
        {
            ProgramHandle = programHandle;
            ModelMatrixLoc = GetUniformLocation(ShaderDefaults.ModelMatrixUniform);
            ViewMatrixLoc = GetUniformLocation(ShaderDefaults.ViewMatrixUniform);
            ProjectionMatrixLoc = GetUniformLocation(ShaderDefaults.ProjectionMatrixUniform);

            if (defaults.Count == 0)
            {
                ResolvedDefaults = Array.Empty<ResolvedUniformDefault>();
            }
            else
            {
                ResolvedDefaults = new ResolvedUniformDefault[defaults.Count];
                for (int i = 0; i < defaults.Count; i++)
                    ResolvedDefaults[i] = new ResolvedUniformDefault(defaults[i], GetUniformLocation(defaults[i].Name));
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int GetUniformLocation(string name)
        {
            if (uniformLocations.TryGetValue(name, out int loc))
                return loc;
            loc = GL30.GetUniformLocation(ProgramHandle, name);
            uniformLocations[name] = loc;
            return loc;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int GetOrAssignTextureUnit(int uniformLocation, int maxUnits)
        {
            if (textureUnits.TryGetValue(uniformLocation, out int unit))
                return unit;
            unit = Math.Min(textureUnits.Count, maxUnits - 1);
            textureUnits[uniformLocation] = unit;
            return unit;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetIntCached(int loc, int value)
        {
            if (cachedInts.TryGetValue(loc, out int cur) && cur == value)
                return;
            cachedInts[loc] = value;
            GL30.glUniform1i(loc, value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetFloatCached(int loc, float value)
        {
            if (cachedFloats.TryGetValue(loc, out float cur) && cur == value)
                return;
            cachedFloats[loc] = value;
            GL30.glUniform1f(loc, value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetVec2Cached(int loc, in Vector2 value)
        {
            if (cachedVec2s.TryGetValue(loc, out var cur) && cur == value)
                return;
            cachedVec2s[loc] = value;
            GL30.glUniform2f(loc, value.X, value.Y);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetVec3Cached(int loc, in Vector3 value)
        {
            if (cachedVec3s.TryGetValue(loc, out var cur) && cur == value)
                return;
            cachedVec3s[loc] = value;
            GL30.glUniform3f(loc, value.X, value.Y, value.Z);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SetVec4Cached(int loc, in Vector4 value)
        {
            if (cachedVec4s.TryGetValue(loc, out var cur) && cur == value)
                return;
            cachedVec4s[loc] = value;
            GL30.glUniform4f(loc, value.X, value.Y, value.Z, value.W);
        }
    }

    private sealed class LoadedMaterial(Material material, CompiledProgram program)
    {
        public readonly Material Material = material;
        public CompiledProgram Program = program;
        public bool Dirty = true;
    }

    private sealed class LoadedTexture(int width, int height, int handle, WrapMode wrapMode, FilterMode filterMode)
    {
        public int Width = width;
        public int Height = height;
        public readonly int Handle = handle;
        public WrapMode WrapMode = wrapMode;
        public FilterMode FilterMode = filterMode;
    }

    private readonly struct RenderTextureHandles(int fbo, int[] texIds, RenderTexture rt, int width, int height)
    {
        public readonly int FramebufferId = fbo;
        public readonly int[] TextureIds = texIds;
        public readonly RenderTexture RenderTexture = rt;
        public readonly int Width = width;
        public readonly int Height = height;
    }

    private sealed class PseudoTexture(int handle, int width, int height) : IReadableTexture, IDisposable, IExternal<Color>
    {
        public readonly int TextureHandle = handle;
        public int Width => width;
        public int Height => height;
        public WrapMode WrapMode => WrapMode.Clamp;
        public FilterMode FilterMode => FilterMode.Linear;
        public bool HDR => false;
        public bool GenerateMipmaps => false;
        public bool NeedsUpdate { get; set; }
        public bool DisposeLocalCopyAfterUpload => false;
        public void Dispose() { }
        public void DisposeLocalCopy() { }
        public ReadOnlyMemory<Color>? GetData() => null;
        public Color GetPixel(int x, int y) => Colors.Transparent;
    }

    private interface IVertexBufferCache
    {
        void ClearWithoutDelete();
    }

    private readonly struct VertexBufferHandles(int vao, int vbo, int ibo, int[] extraVbos)
    {
        public readonly int VAO = vao;
        public readonly int VBO = vbo;
        public readonly int IBO = ibo;
        public readonly int[] ExtraVBOs = extraVbos;
    }

    private sealed class VertexBufferCache<TVertex>(AndroidGraphics owner) : IVertexBufferCache where TVertex : struct
    {
        private readonly AndroidGraphics owner = owner;
        private readonly Dictionary<VertexBuffer<TVertex>, VertexBufferHandles> cache = new();

        public void ClearWithoutDelete() => cache.Clear();

        public bool TryGet(VertexBuffer<TVertex> buffer, out VertexBufferHandles handles)
            => cache.TryGetValue(buffer, out handles);

        public VertexBufferHandles GetOrCreate(VertexBuffer<TVertex> buffer)
        {
            if (cache.TryGetValue(buffer, out var handles))
                return handles;

            GL30.glGenVertexArrays(1, out int vao);
            owner.BindVaoCached(vao);

            GL30.glGenBuffers(1, out int vbo);
            GL30.glBindBuffer(GL30.GL_ARRAY_BUFFER, vbo);

            GL30.glGenBuffers(1, out int ibo);
            GL30.glBindBuffer(GL30.GL_ELEMENT_ARRAY_BUFFER, ibo);

            int[] extraVbos = buffer.ExtraAttributeCount > 0 ? new int[buffer.ExtraAttributeCount] : Array.Empty<int>();
            for (int i = 0; i < buffer.ExtraAttributeCount; i++)
            {
                if (buffer.GetAttribute(i) != null)
                {
                    GL30.glGenBuffers(1, out int evbo);
                    extraVbos[i] = evbo;
                }
            }

            ConfigureAttributes(buffer, vbo, extraVbos);

            handles = new VertexBufferHandles(vao, vbo, ibo, extraVbos);
            UpdateBuffer(buffer, handles);
            UpdateExtraData(buffer, handles);
            buffer.HasChanged = false;
            buffer.ExtraDataHasChanged = false;
            cache[buffer] = handles;
            return handles;
        }

        private static void ConfigureAttributes(VertexBuffer<TVertex> buffer, int vbo, int[] extraVbos)
        {
            GL30.glBindBuffer(GL30.GL_ARRAY_BUFFER, vbo);
            var desc = buffer.Descriptor ?? throw new Exception("VertexBuffer Descriptor is null!");
            int totalStride = desc.GetTotalStride();
            int location = 0;
            int offset = 0;

            foreach (var attr in desc.GetAttributes())
            {
                if (attr.Type == AttributeType.Integer)
                    GL30.glVertexAttribIPointer(location, attr.ComponentCount, GL30.GL_INT, totalStride, (nint)offset);
                else
                    GL30.glVertexAttribPointer(location, attr.ComponentCount, GL30.GL_FLOAT, 0, totalStride, (nint)offset);
                GL30.glEnableVertexAttribArray(location);
                offset += attr.TotalSize;
                location++;
            }

            for (int i = 0; i < buffer.ExtraAttributeCount; i++)
            {
                var attr = buffer.GetAttribute(i);
                if (attr == null) continue;

                int stride = GetAttributeStride(attr.AttributeType);
                int components = GetAttributeComponents(attr.AttributeType);
                GL30.glBindBuffer(GL30.GL_ARRAY_BUFFER, extraVbos[i]);

                if (attr.AttributeType == AttributeType.Matrix4x4)
                {
                    for (int row = 0; row < 4; row++)
                    {
                        GL30.glVertexAttribPointer(location + row, 4, GL30.GL_FLOAT, 0, stride, (nint)(row * 16));
                        GL30.glEnableVertexAttribArray(location + row);
                        GL30.glVertexAttribDivisor(location + row, 1);
                    }
                    location += 4;
                }
                else
                {
                    if (attr.AttributeType == AttributeType.Integer)
                        GL30.glVertexAttribIPointer(location, components, GL30.GL_INT, stride, IntPtr.Zero);
                    else
                        GL30.glVertexAttribPointer(location, components, GL30.GL_FLOAT, 0, stride, IntPtr.Zero);
                    GL30.glEnableVertexAttribArray(location);
                    GL30.glVertexAttribDivisor(location, 1);
                    location++;
                }
            }
        }

        public void UpdateBuffer(VertexBuffer<TVertex> buffer, VertexBufferHandles handles)
        {
            int usage = buffer.Dynamic ? GL30.GL_DYNAMIC_DRAW : GL30.GL_STATIC_DRAW;
            var desc = buffer.Descriptor ?? throw new Exception("VertexBuffer Descriptor is null!");

            GL30.glBindBuffer(GL30.GL_ARRAY_BUFFER, handles.VBO);
            if (buffer.Vertices != null && buffer.Vertices.Length > 0)
            {
                nint byteSize = (nint)buffer.Vertices.Length * desc.GetTotalStride();
                // IMPORTANT: Do NOT wrap GetVerticesMemoryHandle() in `using`!
                // Walgelijk.VertexBuffer<T> owns `verticesHandle` and returns a struct copy of it;
                // disposing the returned copy double-frees the GCHandle and causes Mono SGen SIGABRT
                // ("Why are we setting the target on an unoccupied slot?") on the Finalizer thread.
                var memHandle = buffer.GetVerticesMemoryHandle();
                if (memHandle.Pointer != null)
                {
                    GL30.glBufferData(GL30.GL_ARRAY_BUFFER, byteSize, memHandle.Pointer, usage);
                }
                else
                {
                    using var tempPin = buffer.Vertices.AsMemory().Pin();
                    GL30.glBufferData(GL30.GL_ARRAY_BUFFER, byteSize, tempPin.Pointer, usage);
                }
            }

            GL30.glBindBuffer(GL30.GL_ELEMENT_ARRAY_BUFFER, handles.IBO);
            if (buffer.Indices != null && buffer.IndexCount > 0)
            {
                fixed (uint* p = buffer.Indices)
                    GL30.glBufferData(GL30.GL_ELEMENT_ARRAY_BUFFER, (nint)(buffer.IndexCount * sizeof(uint)), p, usage);
            }

            if (buffer.DisposeLocalCopy)
            {
                buffer.Vertices = null!;
                buffer.Indices = null!;
            }
            buffer.HasChanged = false;
        }

        public void UpdateExtraData(VertexBuffer<TVertex> buffer, VertexBufferHandles handles)
        {
            int usage = buffer.Dynamic ? GL30.GL_DYNAMIC_DRAW : GL30.GL_STATIC_DRAW;
            for (int i = 0; i < buffer.ExtraAttributeCount; i++)
            {
                var attr = buffer.GetAttribute(i);
                if (attr == null || i >= handles.ExtraVBOs.Length) continue;

                GL30.glBindBuffer(GL30.GL_ARRAY_BUFFER, handles.ExtraVBOs[i]);
                nint size = (nint)(attr.Count * GetAttributeStride(attr.AttributeType));
                if (size <= 0) continue;

                switch (attr.AttributeType)
                {
                    case AttributeType.Integer:
                        fixed (int* p = attr.GetData<int>()) GL30.glBufferData(GL30.GL_ARRAY_BUFFER, size, p, usage);
                        break;
                    case AttributeType.Float:
                        fixed (float* p = attr.GetData<float>()) GL30.glBufferData(GL30.GL_ARRAY_BUFFER, size, p, usage);
                        break;
                    case AttributeType.Double:
                    {
                        var src = attr.GetData<double>();
                        float[] tmp = ArrayPool<float>.Shared.Rent(src.Length);
                        for (int k = 0; k < src.Length; k++) tmp[k] = (float)src[k];
                        fixed (float* p = tmp) GL30.glBufferData(GL30.GL_ARRAY_BUFFER, (nint)(src.Length * sizeof(float)), p, usage);
                        ArrayPool<float>.Shared.Return(tmp);
                        break;
                    }
                    case AttributeType.Vector2:
                        fixed (Vector2* p = attr.GetData<Vector2>()) GL30.glBufferData(GL30.GL_ARRAY_BUFFER, size, p, usage);
                        break;
                    case AttributeType.Vector3:
                        fixed (Vector3* p = attr.GetData<Vector3>()) GL30.glBufferData(GL30.GL_ARRAY_BUFFER, size, p, usage);
                        break;
                    case AttributeType.Vector4:
                        fixed (Vector4* p = attr.GetData<Vector4>()) GL30.glBufferData(GL30.GL_ARRAY_BUFFER, size, p, usage);
                        break;
                    case AttributeType.Matrix4x4:
                        fixed (Matrix4x4* p = attr.GetData<Matrix4x4>()) GL30.glBufferData(GL30.GL_ARRAY_BUFFER, size, p, usage);
                        break;
                }
            }
            buffer.ExtraDataHasChanged = false;
        }

        public void Unload(VertexBuffer<TVertex> buffer)
        {
            if (!cache.Remove(buffer, out var handles)) return;
            if (owner.currentVao == handles.VAO)
                owner.currentVao = -1;
            int vbo = handles.VBO;
            int ibo = handles.IBO;
            int vao = handles.VAO;
            GL30.glDeleteBuffers(1, ref vbo);
            GL30.glDeleteBuffers(1, ref ibo);
            if (handles.ExtraVBOs.Length > 0)
            {
                fixed (int* p = handles.ExtraVBOs)
                    GL30.glDeleteBuffers(handles.ExtraVBOs.Length, p);
            }
            GL30.glDeleteVertexArrays(1, ref vao);
        }

        private static int GetAttributeStride(AttributeType type) => type switch
        {
            AttributeType.Integer => 4,
            AttributeType.Float => 4,
            AttributeType.Double => 4,
            AttributeType.Vector2 => 8,
            AttributeType.Vector3 => 12,
            AttributeType.Vector4 => 16,
            AttributeType.Matrix4x4 => 64,
            _ => 4
        };

        private static int GetAttributeComponents(AttributeType type) => type switch
        {
            AttributeType.Integer or AttributeType.Float or AttributeType.Double => 1,
            AttributeType.Vector2 => 2,
            AttributeType.Vector3 => 3,
            AttributeType.Vector4 or AttributeType.Matrix4x4 => 4,
            _ => 1
        };
    }
}
