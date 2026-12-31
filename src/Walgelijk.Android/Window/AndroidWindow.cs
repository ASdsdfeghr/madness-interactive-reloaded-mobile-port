using System;
using System.Numerics;
using System.Threading;
using Android.Content;
using Android.Opengl;
using Android.Util;
using Android.Views;

namespace Walgelijk.Android;

/// <summary>
/// Android <see cref="Window"/> implementation backed by a <see cref="SurfaceView"/> and an EGL14 OpenGL ES 3.0 context.
/// Designed to run <see cref="Game.Start"/> on a dedicated render/game thread without blocking Android's UI thread.
/// </summary>
public sealed class AndroidWindow : Window
{
    private readonly AndroidWindowRenderTarget renderTarget;
    private readonly AndroidGraphics graphics;
    private readonly AndroidInputHandler inputHandler;
    private readonly float dpi;

    /// <summary>
    /// Target logical render height (e.g. 720p -> 1568x720 on a 3136x1440 screen).
    /// SurfaceFlinger upscales the EGL buffer in hardware, making MIR's desktop-sized UI ~2x larger
    /// on high-DPI phones and cutting fragment shading load by ~4x.
    /// </summary>
    public int TargetVirtualHeight { get; set; } = 720;

    private readonly object surfaceLock = new();
    private ISurfaceHolder? currentHolder;
    private bool surfaceAvailable;
    private bool surfaceRecreated;
    private bool eglSurfaceActive;
    private bool pendingResize;
    private Vector2 pendingSize;
    private Vector2 currentSize;

    private volatile bool isOpen = true;
    private volatile bool hasFocus = true;
    private volatile bool isPaused;
    private bool vsync = true;

    private EGLDisplay? eglDisplay = EGL14.EglNoDisplay;
    private EGLContext? eglContext = EGL14.EglNoContext;
    private EGLSurface? eglSurface = EGL14.EglNoSurface;
    private EGLConfig? eglConfig;
    private readonly int[] eglQueryBuf = new int[1];

    private string title = "Walgelijk Android";
    private WindowType windowType = WindowType.Fullscreen;
    private DefaultCursor cursorAppearance = DefaultCursor.Default;
    private IReadableTexture? customCursor;

    public AndroidGameSurfaceView SurfaceView { get; }
    public AndroidInputHandler InputHandler => inputHandler;
    public string GpuRendererString { get; private set; } = "Android GLES 3.0";

    /// <summary>
    /// Invoked once per frame on the game thread right before input is flushed to <see cref="Game.State"/>.
    /// Safe place to read live scene state (e.g. player aim origin, gameplay/menu mode).
    /// </summary>
    public event Action? BeforeInputFlush;

    /// <summary>
    /// Invoked when the EGL3 surface becomes active on the render thread with the GPU renderer string.
    /// </summary>
    public event Action<string>? GpuReady;

    public AndroidWindow(Context context, string title = "Madness Interactive Reloaded")
    {
        this.title = title;
        var metrics = context.Resources?.DisplayMetrics;
        dpi = metrics != null ? metrics.Xdpi : 160f;
        int physW = metrics != null ? Math.Max(1, metrics.WidthPixels) : 1280;
        int physH = metrics != null ? Math.Max(1, metrics.HeightPixels) : 720;
        currentSize = ComputeVirtualSize(physW, physH);

        renderTarget = new AndroidWindowRenderTarget { Size = currentSize };
        graphics = new AndroidGraphics();
        graphics.RegisterWindowRenderTarget(renderTarget);
        inputHandler = new AndroidInputHandler(this);

        SurfaceView = new AndroidGameSurfaceView(context, this);
    }

    public override string Title
    {
        get => title;
        set => title = value;
    }

    public override Vector2 Position
    {
        get => Vector2.Zero;
        set { }
    }

    public override Vector2 Size
    {
        get => currentSize;
        set
        {
            currentSize = value;
            renderTarget.Size = value;
        }
    }

    public override bool VSync
    {
        get => vsync;
        set
        {
            vsync = value;
            if (eglDisplay != null && eglDisplay != EGL14.EglNoDisplay && eglSurface != null && eglSurface != EGL14.EglNoSurface)
                EGL14.EglSwapInterval(eglDisplay, value ? 1 : 0);
        }
    }

    public override bool IsOpen => isOpen;
    public override bool HasFocus => hasFocus && !isPaused;
    public override bool IsVisible { get; set; } = true;
    public override bool Resizable { get; set; } = false;

    public override WindowType WindowType
    {
        get => windowType;
        set => windowType = value;
    }

    public override IGraphics Graphics => graphics;
    public override float DPI => dpi;
    public override bool IsCursorLocked { get; set; }

    public override DefaultCursor CursorAppearance
    {
        get => cursorAppearance;
        set => cursorAppearance = value;
    }

    public override IReadableTexture CustomCursor
    {
        get => customCursor!;
        set => customCursor = value;
    }

    public override RenderTarget RenderTarget => renderTarget;

    internal Vector2 ComputeVirtualSize(int physicalWidth, int physicalHeight)
    {
        if (physicalWidth <= 0 || physicalHeight <= 0)
            return new Vector2(1280, 720);
        if (TargetVirtualHeight <= 0 || physicalHeight <= TargetVirtualHeight)
            return new Vector2(physicalWidth, physicalHeight);

        float scale = TargetVirtualHeight / (float)physicalHeight;
        int vw = Math.Max(1, (int)MathF.Round(physicalWidth * scale));
        int vh = TargetVirtualHeight;
        // Keep even dimensions for clean EGL/driver alignment
        vw = (vw + 1) & ~1;
        vh = (vh + 1) & ~1;
        return new Vector2(vw, vh);
    }

    internal void NotifySurfaceCreated(ISurfaceHolder holder)
    {
        lock (surfaceLock)
        {
            currentHolder = holder;
            surfaceAvailable = true;
            surfaceRecreated = true;
            Monitor.PulseAll(surfaceLock);
        }
    }

    internal void NotifySurfaceChanged(ISurfaceHolder holder, int width, int height)
    {
        lock (surfaceLock)
        {
            currentHolder = holder;
            pendingSize = new Vector2(Math.Max(1, width), Math.Max(1, height));
            pendingResize = true;
            surfaceAvailable = true;
            Monitor.PulseAll(surfaceLock);
        }
    }

    internal void NotifySurfaceDestroyed()
    {
        lock (surfaceLock)
        {
            surfaceAvailable = false;
            currentHolder = null;
            Monitor.PulseAll(surfaceLock);

            // Wait briefly for the render thread to detach the EGL surface before Android destroys the native window
            long deadline = Environment.TickCount64 + 350;
            while (eglSurfaceActive && isOpen)
            {
                int remaining = (int)(deadline - Environment.TickCount64);
                if (remaining <= 0) break;
                Monitor.Wait(surfaceLock, remaining);
            }
        }
    }

    public void OnActivityPause()
    {
        isPaused = true;
        hasFocus = false;
        lock (surfaceLock)
            Monitor.PulseAll(surfaceLock);
    }

    public void OnActivityResume()
    {
        isPaused = false;
        hasFocus = true;
        lock (surfaceLock)
            Monitor.PulseAll(surfaceLock);
    }

    public override void Initialise()
    {
        WaitForSurfaceAndEnsureEgl();
        renderTarget.Size = currentSize;
        graphics.CurrentTarget = renderTarget;
        InvokeResizeEvent(currentSize);
    }

    public override void Deinitialise()
    {
        DestroyEglSurface();
        DestroyEglContext();
        InvokeCloseEvent();
    }

    public override void Close()
    {
        isOpen = false;
        lock (surfaceLock)
            Monitor.PulseAll(surfaceLock);
    }

    public override void ResetInputState()
    {
        inputHandler.Reset();
    }

    public override void SetIcon(IReadableTexture texture, bool flipY = true)
    {
        // Android app icons are provided via AndroidManifest/Resources.
    }

    public override void LoopCycle()
    {
        if (!isOpen) return;

        // Swap current frame if we have an active EGL surface
        if (eglDisplay != null && eglDisplay != EGL14.EglNoDisplay &&
            eglSurface != null && eglSurface != EGL14.EglNoSurface &&
            surfaceAvailable && !isPaused)
        {
            if (!EGL14.EglSwapBuffers(eglDisplay, eglSurface))
            {
                int err = EGL14.EglGetError();
                if (err == EGL14.EglContextLost)
                {
                    Log.Warn("Walgelijk.GL", "EGL_CONTEXT_LOST detected; rebuilding context and GPU caches.");
                    DestroyEglSurface();
                    DestroyEglContext();
                    graphics.ResetGpuStateOnContextRecreate();
                }
                else if (err == EGL14.EglBadSurface || err == EGL14.EglBadNativeWindow)
                {
                    Log.Warn("Walgelijk.GL", $"EGL swap error 0x{err:X}; marking surface for recreation.");
                    DestroyEglSurface();
                    lock (surfaceLock)
                        surfaceRecreated = true;
                }
            }
        }

        // Wait while paused or while the Android surface is torn down
        if (!surfaceAvailable || isPaused)
        {
            DestroyEglSurface();
            WaitForSurfaceAndEnsureEgl();
            if (!isOpen) return;
        }
        else if (surfaceRecreated)
        {
            WaitForSurfaceAndEnsureEgl();
            if (!isOpen) return;
        }

        // Apply any surface dimension changes on the GL thread
        bool resized = false;
        Vector2 newSize = currentSize;
        lock (surfaceLock)
        {
            if (pendingResize)
            {
                newSize = pendingSize;
                pendingResize = false;
                resized = true;
            }
        }

        if (resized)
        {
            // Query exact EGL surface pixels on resize to guarantee viewport/FBO never mismatch by 1px
            if (TryQueryEglSurfaceSize(out int eglW, out int eglH))
                newSize = new Vector2(eglW, eglH);

            currentSize = newSize;
            renderTarget.Size = newSize;
            graphics.SetViewportCached(0, 0, (int)newSize.X, (int)newSize.Y);
            InvokeResizeEvent(newSize);
        }

        // Let host query live scene state safely on the game thread before draining input
        BeforeInputFlush?.Invoke();

        // Drain touch/keyboard input into Walgelijk's InputState
        inputHandler.FlushToInputState();
        if (Game != null)
            Game.State.Input = inputHandler.InputState;
    }

    private bool TryQueryEglSurfaceSize(out int width, out int height)
    {
        width = 0;
        height = 0;
        if (eglDisplay == null || eglDisplay == EGL14.EglNoDisplay ||
            eglSurface == null || eglSurface == EGL14.EglNoSurface)
            return false;

        if (!EGL14.EglQuerySurface(eglDisplay, eglSurface, EGL14.EglWidth, eglQueryBuf, 0))
            return false;
        int w = eglQueryBuf[0];
        if (!EGL14.EglQuerySurface(eglDisplay, eglSurface, EGL14.EglHeight, eglQueryBuf, 0))
            return false;
        int h = eglQueryBuf[0];
        if (w <= 0 || h <= 0)
            return false;

        width = w;
        height = h;
        return true;
    }

    private void WaitForSurfaceAndEnsureEgl()
    {
        while (isOpen)
        {
            ISurfaceHolder? holder;
            lock (surfaceLock)
            {
                while (isOpen && (!surfaceAvailable || isPaused || currentHolder == null))
                    Monitor.Wait(surfaceLock, 100);

                if (!isOpen) return;
                holder = currentHolder;
                surfaceRecreated = false;
                if (pendingResize)
                {
                    currentSize = pendingSize;
                    pendingResize = false;
                }
            }

            if (holder == null) continue;

            var nativeSurface = holder.Surface;
            if (nativeSurface == null || !nativeSurface.IsValid)
            {
                Thread.Sleep(16);
                continue;
            }

            try
            {
                EnsureEglContext();
                CreateEglSurface(nativeSurface);

                if (TryQueryEglSurfaceSize(out int eglW, out int eglH))
                    currentSize = new Vector2(eglW, eglH);

                renderTarget.Size = currentSize;
                graphics.SetViewportCached(0, 0, (int)currentSize.X, (int)currentSize.Y);
                return;
            }
            catch (Exception ex)
            {
                Log.Warn("Walgelijk.GL", $"Transient EGL surface init failure (retrying): {ex.Message}");
                DestroyEglSurface();
                Thread.Sleep(32);
            }
        }
    }

    private void EnsureEglContext()
    {
        if (eglDisplay != null && eglDisplay != EGL14.EglNoDisplay &&
            eglContext != null && eglContext != EGL14.EglNoContext)
            return;

        eglDisplay = EGL14.EglGetDisplay(EGL14.EglDefaultDisplay);
        if (eglDisplay == null || eglDisplay == EGL14.EglNoDisplay)
            throw new Exception("EGL14.EglGetDisplay failed");

        int[] version = new int[2];
        if (!EGL14.EglInitialize(eglDisplay, version, 0, version, 1))
            throw new Exception($"EGL14.EglInitialize failed: 0x{EGL14.EglGetError():X}");

        int[] attribs =
        [
            EGL14.EglRedSize, 8,
            EGL14.EglGreenSize, 8,
            EGL14.EglBlueSize, 8,
            EGL14.EglAlphaSize, 8,
            EGL14.EglDepthSize, 24,
            EGL14.EglStencilSize, 8,
            EGL14.EglRenderableType, EGL14.EglOpenglEs2Bit,
            EGL14.EglNone
        ];

        var configs = new EGLConfig[1];
        int[] numConfigs = new int[1];
        if (!EGL14.EglChooseConfig(eglDisplay, attribs, 0, configs, 0, 1, numConfigs, 0) || numConfigs[0] <= 0)
        {
            // Fallback to 16-bit depth if 24-bit depth + 8-bit stencil isn't available
            attribs[9] = 16;
            if (!EGL14.EglChooseConfig(eglDisplay, attribs, 0, configs, 0, 1, numConfigs, 0) || numConfigs[0] <= 0)
                throw new Exception($"EGL14.EglChooseConfig failed: 0x{EGL14.EglGetError():X}");
        }

        eglConfig = configs[0];

        int[] ctxAttribs =
        [
            EGL14.EglContextClientVersion, 3,
            EGL14.EglNone
        ];

        eglContext = EGL14.EglCreateContext(eglDisplay, eglConfig, EGL14.EglNoContext, ctxAttribs, 0);
        if (eglContext == null || eglContext == EGL14.EglNoContext)
            throw new Exception($"EGL14.EglCreateContext (GLES 3.0) failed: 0x{EGL14.EglGetError():X}");
    }

    private void CreateEglSurface(Surface nativeSurface)
    {
        DestroyEglSurface();
        if (eglDisplay == null || eglConfig == null || eglContext == null) return;

        int[] surfAttribs = [EGL14.EglNone];
        eglSurface = EGL14.EglCreateWindowSurface(eglDisplay, eglConfig, nativeSurface, surfAttribs, 0);
        if (eglSurface == null || eglSurface == EGL14.EglNoSurface)
            throw new Exception($"EGL14.EglCreateWindowSurface failed: 0x{EGL14.EglGetError():X}");

        if (!EGL14.EglMakeCurrent(eglDisplay, eglSurface, eglSurface, eglContext))
            throw new Exception($"EGL14.EglMakeCurrent failed: 0x{EGL14.EglGetError():X}");

        lock (surfaceLock)
            eglSurfaceActive = true;

        graphics.SetGlThreadCurrent(true);
        EGL14.EglSwapInterval(eglDisplay, vsync ? 1 : 0);

        GpuRendererString = AndroidGraphics.GetRendererString();
        GpuReady?.Invoke(GpuRendererString);
        Log.Info("Walgelijk.GL", $"EGL3 surface active ({(int)currentSize.X}x{(int)currentSize.Y}) GPU: {GpuRendererString}");
    }

    private void DestroyEglSurface()
    {
        graphics.SetGlThreadCurrent(false);
        if (eglDisplay != null && eglDisplay != EGL14.EglNoDisplay)
        {
            try
            {
                EGL14.EglMakeCurrent(eglDisplay, EGL14.EglNoSurface, EGL14.EglNoSurface, EGL14.EglNoContext);
                if (eglSurface != null && eglSurface != EGL14.EglNoSurface)
                {
                    EGL14.EglDestroySurface(eglDisplay, eglSurface);
                    eglSurface = EGL14.EglNoSurface;
                }
            }
            catch (Exception ex)
            {
                Log.Warn("Walgelijk.GL", $"DestroyEglSurface warning: {ex.Message}");
                eglSurface = EGL14.EglNoSurface;
            }
        }

        lock (surfaceLock)
        {
            eglSurfaceActive = false;
            Monitor.PulseAll(surfaceLock);
        }
    }

    private void DestroyEglContext()
    {
        if (eglDisplay != null && eglDisplay != EGL14.EglNoDisplay)
        {
            try
            {
                if (eglContext != null && eglContext != EGL14.EglNoContext)
                {
                    EGL14.EglDestroyContext(eglDisplay, eglContext);
                    eglContext = EGL14.EglNoContext;
                }
                EGL14.EglTerminate(eglDisplay);
            }
            catch (Exception ex)
            {
                Log.Warn("Walgelijk.GL", $"DestroyEglContext warning: {ex.Message}");
            }
            eglDisplay = EGL14.EglNoDisplay;
        }
    }

    public override Vector2 ScreenToWindowPoint(Vector2 screen) => screen;
    public override Vector2 WindowToScreenPoint(Vector2 window) => window;

    public override Vector2 WorldToWindowPoint(Vector2 world)
    {
        Vector2 v = Vector2.Transform(world, renderTarget.ViewMatrix * renderTarget.ProjectionMatrix);
        v /= 2f;
        v.Y = 1f - v.Y;
        v.Y -= 0.5f;
        v.X += 0.5f;
        return v * renderTarget.Size;
    }

    public override Vector2 WindowToWorldPoint(Vector2 point)
    {
        if (renderTarget.Size.X <= 0 || renderTarget.Size.Y <= 0)
            return Vector2.Zero;

        point /= renderTarget.Size;
        point.X -= 0.5f;
        point.Y += 0.5f;
        point.Y = 1f - point.Y;
        point *= 2f;
        if (!Matrix4x4.Invert(renderTarget.ViewMatrix * renderTarget.ProjectionMatrix, out var inv))
            return point;
        return Vector2.Transform(point, inv);
    }
}

/// <summary>
/// Android <see cref="SurfaceView"/> bound to an <see cref="AndroidWindow"/>.
/// </summary>
public sealed class AndroidGameSurfaceView : SurfaceView, ISurfaceHolderCallback
{
    private readonly AndroidWindow window;
    private int lastFixedW, lastFixedH;

    public AndroidGameSurfaceView(Context context, AndroidWindow window) : base(context)
    {
        this.window = window;
        Focusable = true;
        FocusableInTouchMode = true;
        KeepScreenOn = true;
        Holder?.AddCallback(this);
    }

    private void ApplyVirtualSizeIfNeeded(ISurfaceHolder? holder, int w, int h)
    {
        if (holder == null || w <= 0 || h <= 0) return;
        var virt = window.ComputeVirtualSize(w, h);
        int vw = (int)virt.X;
        int vh = (int)virt.Y;
        if (vw != lastFixedW || vh != lastFixedH)
        {
            lastFixedW = vw;
            lastFixedH = vh;
            if (vw != w || vh != h)
                holder.SetFixedSize(vw, vh);
        }
    }

    protected override void OnSizeChanged(int w, int h, int oldw, int oldh)
    {
        base.OnSizeChanged(w, h, oldw, oldh);
        ApplyVirtualSizeIfNeeded(Holder, w, h);
    }

    public void SurfaceCreated(ISurfaceHolder holder)
    {
        ApplyVirtualSizeIfNeeded(holder, Width, Height);
        window.NotifySurfaceCreated(holder);
    }

    public void SurfaceChanged(ISurfaceHolder holder, global::Android.Graphics.Format format, int width, int height)
    {
        if (width > 0 && height > 0)
            window.NotifySurfaceChanged(holder, width, height);
    }

    public void SurfaceDestroyed(ISurfaceHolder holder)
    {
        window.NotifySurfaceDestroyed();
    }

    public override bool OnTouchEvent(MotionEvent? e)
    {
        if (e == null) return false;
        float sx = Width > 0 ? window.Size.X / Width : 1f;
        float sy = Height > 0 ? window.Size.Y / Height : 1f;
        return window.InputHandler.OnTouchEvent(e, sx, sy);
    }

    public override bool OnGenericMotionEvent(MotionEvent? e)
    {
        if (e != null)
        {
            float sx = Width > 0 ? window.Size.X / Width : 1f;
            float sy = Height > 0 ? window.Size.Y / Height : 1f;
            if (window.InputHandler.OnGenericMotionEvent(e, sx, sy))
                return true;
        }
        return base.OnGenericMotionEvent(e);
    }

    public override bool OnKeyDown(Keycode keyCode, KeyEvent? e)
    {
        return window.InputHandler.OnKeyDown(keyCode, e) || base.OnKeyDown(keyCode, e);
    }

    public override bool OnKeyUp(Keycode keyCode, KeyEvent? e)
    {
        return window.InputHandler.OnKeyUp(keyCode, e) || base.OnKeyUp(keyCode, e);
    }
}
