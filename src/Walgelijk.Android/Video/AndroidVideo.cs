using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Android.Graphics;
using Android.Media;
using Android.Util;
using Android.Views;
using IOPath = System.IO.Path;

namespace Walgelijk.Android;

/// <summary>
/// Hardware-accelerated Android MP4 video player backed by <see cref="MediaPlayer"/> and
/// <see cref="SurfaceTexture"/>, blitting decoded YUV frames into a <see cref="RenderTexture"/>
/// via <c>GL_TEXTURE_EXTERNAL_OES</c>.
/// </summary>
public class AndroidVideo : IDisposable
{
    private const string Tag = "MIR.Video";

    private static readonly object activeLock = new();
    private static readonly HashSet<AndroidVideo> activeVideos = new();
    private static Texture? blackFallback;

    public readonly string SourcePath;

    private readonly object sync = new();
    private readonly float[] stMatrix = new float[16];

    private MediaPlayer? mediaPlayer;
    private SurfaceTexture? surfaceTexture;
    private Surface? surface;
    private RenderTexture? target;

    private int oesTextureId;
    private int boundContextGeneration;
    private int videoWidth;
    private int videoHeight;

    private int frameAvailableFlag;
    private bool glInitialized;
    private bool prepared;
    private bool failed;
    private bool playRequested;
    private bool pausedByActivity;
    private bool hasRenderedFrame;
    private bool disposed;
    private float lastAppliedVolume = -1f;

    public event Action? OnReady;

    public IReadableTexture Texture
    {
        get
        {
            if (hasRenderedFrame && target != null)
                return target;
            return GetBlackFallback();
        }
    }

    public int Width => videoWidth;
    public int Height => videoHeight;

    public bool IsReady { get; private set; }

    public bool IsPlaying
    {
        get
        {
            lock (sync)
            {
                if (mediaPlayer == null || !prepared || failed) return false;
                try { return mediaPlayer.IsPlaying; } catch { return false; }
            }
        }
    }

    public bool IsPaused => !IsPlaying && playRequested && prepared && !failed;
    public bool IsStopped => !playRequested;

    public TimeSpan Time
    {
        get
        {
            lock (sync)
            {
                if (mediaPlayer == null || !prepared || failed) return TimeSpan.Zero;
                try { return TimeSpan.FromMilliseconds(Math.Max(0, mediaPlayer.CurrentPosition)); }
                catch { return TimeSpan.Zero; }
            }
        }
    }

    public TimeSpan Duration
    {
        get
        {
            lock (sync)
            {
                if (mediaPlayer == null || !prepared || failed) return TimeSpan.Zero;
                try { return TimeSpan.FromMilliseconds(Math.Max(0, mediaPlayer.Duration)); }
                catch { return TimeSpan.Zero; }
            }
        }
    }

    public AndroidVideo(string path)
    {
        SourcePath = path;
        if (!File.Exists(path))
        {
            Log.Error(Tag, $"Video file does not exist: {path}");
            failed = true;
            IsReady = true;
        }
    }

    public void Restart()
    {
        lock (sync)
        {
            if (disposed) return;
            playRequested = true;
            pausedByActivity = false;
            hasRenderedFrame = false;

            if (failed)
            {
                IsReady = true;
                return;
            }

            RegisterActive(this);

            if (mediaPlayer != null && prepared)
            {
                try
                {
                    ApplyVolumeLocked();
                    mediaPlayer.SeekTo(0);
                    mediaPlayer.Start();
                    MarkReady();
                }
                catch (Exception ex)
                {
                    Log.Error(Tag, $"Restart failed for {SourcePath}: {ex.Message}");
                    failed = true;
                    MarkReady();
                }
            }
        }
    }

    public void Play()
    {
        lock (sync)
        {
            if (disposed || failed) return;
            playRequested = true;
            pausedByActivity = false;
            RegisterActive(this);

            if (mediaPlayer != null && prepared && !mediaPlayer.IsPlaying)
            {
                try
                {
                    ApplyVolumeLocked();
                    mediaPlayer.Start();
                }
                catch (Exception ex)
                {
                    Log.Warn(Tag, $"Play failed: {ex.Message}");
                }
            }
        }
    }

    public void Pause()
    {
        lock (sync)
        {
            if (mediaPlayer != null && prepared)
            {
                try
                {
                    if (mediaPlayer.IsPlaying)
                        mediaPlayer.Pause();
                }
                catch { }
            }
        }
    }

    public void Stop()
    {
        lock (sync)
        {
            playRequested = false;
            pausedByActivity = false;
            UnregisterActive(this);

            if (mediaPlayer != null && prepared)
            {
                try
                {
                    if (mediaPlayer.IsPlaying)
                        mediaPlayer.Pause();
                    mediaPlayer.SeekTo(0);
                }
                catch { }
            }
        }
    }

    public void UpdateAndRender(IGraphics graphics)
    {
        if (disposed || failed) return;
        if (graphics is not AndroidGraphics ag) return;

        // If EGL context was recreated (e.g. app backgrounded/resumed), rebind surface texture
        if (glInitialized && boundContextGeneration != ag.ContextGeneration)
            RebuildSurfaceOnGlThread(ag);

        if (!glInitialized)
            InitializeOnGlThread(ag);

        lock (sync)
        {
            if (mediaPlayer != null && prepared)
                ApplyVolumeLocked();
        }

        if (surfaceTexture == null || oesTextureId <= 0)
            return;

        bool gotNewFrame = Interlocked.Exchange(ref frameAvailableFlag, 0) != 0;
        if (!gotNewFrame)
            return;

        try
        {
            surfaceTexture.UpdateTexImage();
            surfaceTexture.GetTransformMatrix(stMatrix);
        }
        catch (Exception ex)
        {
            Log.Warn(Tag, $"SurfaceTexture.UpdateTexImage failed: {ex.Message}");
            return;
        }

        int w = videoWidth > 0 ? videoWidth : 1280;
        int h = videoHeight > 0 ? videoHeight : 720;

        if (target == null || target.Width != w || target.Height != h)
        {
            if (target != null)
            {
                graphics.Delete(target);
                target.Dispose();
            }
            target = new RenderTexture(w, h, WrapMode.Clamp, FilterMode.Linear, RenderTargetFlags.None);
        }

        if (ag.BlitExternalOesToRenderTexture(oesTextureId, stMatrix, target))
        {
            hasRenderedFrame = true;
            MarkReady();
        }
    }

    private void InitializeOnGlThread(AndroidGraphics ag)
    {
        glInitialized = true;
        boundContextGeneration = ag.ContextGeneration;

        try
        {
            oesTextureId = CreateOesTexture();
            surfaceTexture = new SurfaceTexture(oesTextureId);
            surfaceTexture.FrameAvailable += OnFrameAvailable;
            surface = new Surface(surfaceTexture);

            var mp = new MediaPlayer();
            mp.SetSurface(surface);
            mp.Prepared += OnMediaPrepared;
            mp.VideoSizeChanged += OnVideoSizeChanged;
            mp.Error += OnMediaError;
            mp.Completion += OnMediaCompletion;

            // Use FileInputStream FD for maximum compatibility across Android storage paths
            using (var fis = new Java.IO.FileInputStream(SourcePath))
                mp.SetDataSource(fis.FD);

            lock (sync)
            {
                mediaPlayer = mp;
            }

            mp.PrepareAsync();
            Log.Info(Tag, $"Preparing cutscene video: {IOPath.GetFileName(SourcePath)}");
        }
        catch (Exception ex)
        {
            Log.Error(Tag, $"Failed to initialize MediaPlayer for {SourcePath}: {ex}");
            lock (sync)
            {
                failed = true;
                MarkReady();
            }
        }
    }

    private void RebuildSurfaceOnGlThread(AndroidGraphics ag)
    {
        boundContextGeneration = ag.ContextGeneration;

        try
        {
            if (surfaceTexture != null)
                surfaceTexture.FrameAvailable -= OnFrameAvailable;
            surface?.Release();
            surface?.Dispose();
            surfaceTexture?.Release();
            surfaceTexture?.Dispose();

            oesTextureId = CreateOesTexture();
            surfaceTexture = new SurfaceTexture(oesTextureId);
            surfaceTexture.FrameAvailable += OnFrameAvailable;
            surface = new Surface(surfaceTexture);

            lock (sync)
            {
                mediaPlayer?.SetSurface(surface);
            }

            if (target != null)
            {
                target.Dispose();
                target = null;
            }
            hasRenderedFrame = false;
        }
        catch (Exception ex)
        {
            Log.Error(Tag, $"Failed to rebuild SurfaceTexture after context recreate: {ex.Message}");
        }
    }

    private static int CreateOesTexture()
    {
        GL30.glGenTextures(1, out int texId);
        GL30.glBindTexture(GL30.GL_TEXTURE_EXTERNAL_OES, texId);
        GL30.glTexParameteri(GL30.GL_TEXTURE_EXTERNAL_OES, GL30.GL_TEXTURE_MIN_FILTER, GL30.GL_LINEAR);
        GL30.glTexParameteri(GL30.GL_TEXTURE_EXTERNAL_OES, GL30.GL_TEXTURE_MAG_FILTER, GL30.GL_LINEAR);
        GL30.glTexParameteri(GL30.GL_TEXTURE_EXTERNAL_OES, GL30.GL_TEXTURE_WRAP_S, GL30.GL_CLAMP_TO_EDGE);
        GL30.glTexParameteri(GL30.GL_TEXTURE_EXTERNAL_OES, GL30.GL_TEXTURE_WRAP_T, GL30.GL_CLAMP_TO_EDGE);
        GL30.glBindTexture(GL30.GL_TEXTURE_EXTERNAL_OES, 0);
        return texId;
    }

    private void OnFrameAvailable(object? sender, SurfaceTexture.FrameAvailableEventArgs e)
    {
        Interlocked.Exchange(ref frameAvailableFlag, 1);
    }

    private void OnMediaPrepared(object? sender, EventArgs e)
    {
        lock (sync)
        {
            if (disposed || mediaPlayer == null) return;
            prepared = true;
            if (mediaPlayer.VideoWidth > 0 && mediaPlayer.VideoHeight > 0)
            {
                videoWidth = mediaPlayer.VideoWidth;
                videoHeight = mediaPlayer.VideoHeight;
            }

            Log.Info(Tag, $"Video ready ({videoWidth}x{videoHeight}, {mediaPlayer.Duration}ms): {IOPath.GetFileName(SourcePath)}");

            if (playRequested && !pausedByActivity)
            {
                try
                {
                    ApplyVolumeLocked();
                    mediaPlayer.SeekTo(0);
                    mediaPlayer.Start();
                }
                catch (Exception ex)
                {
                    Log.Error(Tag, $"Start after prepare failed: {ex.Message}");
                    failed = true;
                }
            }
            MarkReady();
        }
    }

    private void OnVideoSizeChanged(object? sender, MediaPlayer.VideoSizeChangedEventArgs e)
    {
        if (e.Width > 0 && e.Height > 0)
        {
            videoWidth = e.Width;
            videoHeight = e.Height;
        }
    }

    private void OnMediaError(object? sender, MediaPlayer.ErrorEventArgs e)
    {
        Log.Error(Tag, $"MediaPlayer error ({e.What}, extra={e.Extra}) for {SourcePath}");
        lock (sync)
        {
            failed = true;
            MarkReady();
        }
        e.Handled = true;
    }

    private void OnMediaCompletion(object? sender, EventArgs e)
    {
        // Keep last frame visible on RenderTexture until CutsceneSystem advances the slide.
    }

    private void ApplyVolumeLocked()
    {
        if (mediaPlayer == null) return;
        float vol = 1f;
        try
        {
            var ar = Game.Main?.AudioRenderer;
            if (ar != null)
                vol = ar.Muted ? 0f : Math.Clamp(ar.Volume, 0f, 1f);
        }
        catch { }

        if (MathF.Abs(vol - lastAppliedVolume) > 0.005f)
        {
            lastAppliedVolume = vol;
            try { mediaPlayer.SetVolume(vol, vol); } catch { }
        }
    }

    private void MarkReady()
    {
        if (!IsReady)
        {
            IsReady = true;
            OnReady?.Invoke();
        }
    }

    private static Texture GetBlackFallback()
    {
        return blackFallback ??= new Texture(1, 1, [Colors.Black], generateMipmaps: false);
    }

    private static void RegisterActive(AndroidVideo v)
    {
        lock (activeLock) activeVideos.Add(v);
    }

    private static void UnregisterActive(AndroidVideo v)
    {
        lock (activeLock) activeVideos.Remove(v);
    }

    public static void PauseAllActive()
    {
        AndroidVideo[] list;
        lock (activeLock)
        {
            if (activeVideos.Count == 0) return;
            list = [.. activeVideos];
        }
        foreach (var v in list)
        {
            lock (v.sync)
            {
                if (v.playRequested && v.mediaPlayer != null && v.prepared)
                {
                    try
                    {
                        if (v.mediaPlayer.IsPlaying)
                        {
                            v.mediaPlayer.Pause();
                            v.pausedByActivity = true;
                        }
                    }
                    catch { }
                }
            }
        }
    }

    public static void ResumeAllActive()
    {
        AndroidVideo[] list;
        lock (activeLock)
        {
            if (activeVideos.Count == 0) return;
            list = [.. activeVideos];
        }
        foreach (var v in list)
        {
            lock (v.sync)
            {
                if (v.pausedByActivity && v.playRequested && v.mediaPlayer != null && v.prepared)
                {
                    v.pausedByActivity = false;
                    try { v.mediaPlayer.Start(); } catch { }
                }
            }
        }
    }

    public static void StopAllActive()
    {
        AndroidVideo[] list;
        lock (activeLock)
        {
            if (activeVideos.Count == 0) return;
            list = [.. activeVideos];
        }
        foreach (var v in list)
            v.Stop();
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        lock (sync)
        {
            if (disposed) return;
            disposed = true;
            playRequested = false;
            UnregisterActive(this);

            if (mediaPlayer != null)
            {
                try
                {
                    mediaPlayer.Prepared -= OnMediaPrepared;
                    mediaPlayer.VideoSizeChanged -= OnVideoSizeChanged;
                    mediaPlayer.Error -= OnMediaError;
                    mediaPlayer.Completion -= OnMediaCompletion;
                    if (prepared && mediaPlayer.IsPlaying)
                        mediaPlayer.Stop();
                    mediaPlayer.Release();
                }
                catch { }
                mediaPlayer.Dispose();
                mediaPlayer = null;
            }

            if (surface != null)
            {
                try { surface.Release(); } catch { }
                surface.Dispose();
                surface = null;
            }

            if (surfaceTexture != null)
            {
                try
                {
                    surfaceTexture.FrameAvailable -= OnFrameAvailable;
                    surfaceTexture.Release();
                }
                catch { }
                surfaceTexture.Dispose();
                surfaceTexture = null;
            }
        }

        int oldOes = oesTextureId;
        oesTextureId = 0;
        if (oldOes > 0 && Game.Main?.Window?.Graphics is AndroidGraphics ag)
            ag.DeleteRawTexture(oldOes);

        if (target != null)
        {
            try { Game.Main?.Window?.Graphics?.Delete(target); } catch { }
            target.Dispose();
            target = null;
        }
    }
}
