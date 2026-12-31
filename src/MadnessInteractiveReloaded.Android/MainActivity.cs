using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Media;
using Android.OS;
using Android.Util;
using Android.Views;
using Android.Widget;
using Walgelijk;
using Walgelijk.Android;

namespace MIR.Android;

[Activity(
    Label = "Madness Interactive Reloaded",
    MainLauncher = true,
    ScreenOrientation = ScreenOrientation.SensorLandscape,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.ScreenLayout | ConfigChanges.KeyboardHidden | ConfigChanges.Keyboard | ConfigChanges.Navigation | ConfigChanges.UiMode,
    LaunchMode = LaunchMode.SingleTask)]
public sealed class MainActivity : Activity, AudioManager.IOnAudioFocusChangeListener
{
    private const string Tag = "MIR.Android";

    private AndroidWindow? gameWindow;
    private AndroidAudioRenderer? audioRenderer;
    private TouchOverlayView? touchOverlay;
    private Thread? gameThread;

    private AudioManager? audioManager;
    private AudioFocusRequestClass? audioFocusRequest;

    private bool prevPaused;
    private bool prevCutscenePlaying;
    private bool isActivityPaused;
    private int abilityPollCounter;

    // Cached ability state & label formatting (eliminates per-frame string/component-enum GC allocations)
    private readonly Dictionary<string, string> abilityLabelCache = new(16);
    private bool cachedHasAb1, cachedHasAb2, cachedHasAb3, cachedHasAb4;
    private bool cachedAb1Active, cachedAb2Active, cachedAb3Active, cachedAb4Active;
    private string? cachedAb1Label, cachedAb2Label, cachedAb3Label, cachedAb4Label;
    private Walgelijk.Entity cachedPlayerEntity;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        // 0. Install global crash logger immediately so even early startup crashes write last_crash.txt
        CrashLogger.Install(this);

        RequestWindowFeature(WindowFeatures.NoTitle);

        // 1. Ensure Assembly.GetEntryAssembly() returns non-null for Walgelijk.Game
        EntryAssemblyPatch.EnsureEntryAssembly(typeof(MainActivity).Assembly);

        // 2. Register BigGustave PNG decoder before starting MIR (same as desktop Program.cs)
        TextureLoader.Decoders.Insert(0, new PngDecoder());

        // 3. Create Android EGL window + SurfaceView + twin-stick touch overlay
        gameWindow = new AndroidWindow(this, "Madness Interactive Reloaded");
        gameWindow.GpuReady += CrashLogger.SetGpuInfo;
        gameWindow.BeforeInputFlush += OnBeforeInputFlush;

        touchOverlay = new TouchOverlayView(this, gameWindow);

        var root = new FrameLayout(this);
        root.AddView(gameWindow.SurfaceView, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.MatchParent));
        root.AddView(touchOverlay, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent,
            ViewGroup.LayoutParams.MatchParent));
        SetContentView(root);

        // 4. Enable immersive mode AFTER SetContentView so DecorView is initialized
        EnableImmersiveMode();

        // 5. Request Android audio focus cleanly
        audioManager = GetSystemService(AudioService) as AudioManager;
        RequestAudioFocus();

        // 6. Extract assets & launch MIR game loop on a dedicated background thread (avoids UI thread ANR)
        gameThread = new Thread(RunGameThread)
        {
            Name = "MIR.GameThread",
            IsBackground = false
        };
        gameThread.Start();
    }

    private void RunGameThread()
    {
        try
        {
            string filesDir = AssetBootstrapper.PrepareFilesDirectory(this);
            System.Environment.CurrentDirectory = filesDir;

            audioRenderer = new AndroidAudioRenderer();
            if (isActivityPaused)
                audioRenderer.SuspendOutput();

            _ = new MadnessInteractiveReloaded(gameWindow, audioRenderer);
        }
        catch (Exception ex)
        {
            CrashLogger.LogException("MIR.GameThread", ex, isTerminating: true);
        }
    }

    /// <summary>
    /// Runs once per frame on the MIR game thread before input is drained into <see cref="InputState"/>.
    /// Safely queries live scene state for twin-stick aim origin, contextual mobile HUD, and video pause sync.
    /// </summary>
    private void OnBeforeInputFlush()
    {
        var win = gameWindow;
        if (win == null) return;

        var game = MadnessInteractiveReloaded.Game;
        var scene = game?.Scene;

        var snap = new MobileHudSnapshot();
        bool hasAimOrigin = false;
        Vector2 aimOriginWin = win.Size * 0.5f;
        bool isAutomatic = false;

        if (scene != null)
        {
            try
            {
                snap.IsPaused = MadnessUtils.IsPaused(scene);
                snap.IsCutscenePlaying = MadnessUtils.IsCutscenePlaying(scene);

                if (scene.FindAnyComponent<ExperimentModeComponent>(out var exp))
                {
                    snap.IsExperimentMode = true;
                    snap.IsExperimentEditMode = exp.IsEditMode;
                }

                if (MadnessUtils.FindPlayer(scene, out _, out var character))
                {
                    snap.IsPlayerDead = !character.IsAlive;
                    snap.InGameplay = character.IsAlive && !snap.IsPaused && !snap.IsCutscenePlaying && !snap.IsExperimentEditMode;

                    if (snap.InGameplay)
                    {
                        hasAimOrigin = true;
                        aimOriginWin = win.WorldToWindowPoint(character.AimOrigin);

                        if (character.EquippedWeapon.TryGet(scene, out var eq) &&
                            eq.Data.WeaponType == WeaponType.Firearm &&
                            eq.Data.Automatic)
                        {
                            isAutomatic = true;
                        }

                        // Poll character abilities at ~6 Hz (or immediately on new player entity) to avoid per-frame enumerator allocs
                        if (cachedPlayerEntity != character.Entity || (++abilityPollCounter >= 10))
                        {
                            abilityPollCounter = 0;
                            cachedPlayerEntity = character.Entity;
                            RefreshAbilityCache(scene, character.Entity);
                        }

                        snap.HasAbility1 = cachedHasAb1;
                        snap.HasAbility2 = cachedHasAb2;
                        snap.HasAbility3 = cachedHasAb3;
                        snap.HasAbility4 = cachedHasAb4;
                        snap.Ability1Active = cachedAb1Active;
                        snap.Ability2Active = cachedAb2Active;
                        snap.Ability3Active = cachedAb3Active;
                        snap.Ability4Active = cachedAb4Active;
                        snap.Ability1Label = cachedAb1Label;
                        snap.Ability2Label = cachedAb2Label;
                        snap.Ability3Label = cachedAb3Label;
                        snap.Ability4Label = cachedAb4Label;
                    }
                }
            }
            catch
            {
                // Ignore transient scene transitions
            }
        }

        // Sync active cutscene MediaPlayers with in-game Pause & Cutscene lifecycle
        if (snap.IsPaused != prevPaused)
        {
            prevPaused = snap.IsPaused;
            if (snap.IsPaused)
                AndroidVideo.PauseAllActive();
            else if (!isActivityPaused)
                AndroidVideo.ResumeAllActive();
        }
        if (prevCutscenePlaying && !snap.IsCutscenePlaying)
        {
            AndroidVideo.StopAllActive();
        }
        prevCutscenePlaying = snap.IsCutscenePlaying;

        win.InputHandler.UpdateGameplayContext(hasAimOrigin, aimOriginWin, isAutomatic);
        touchOverlay?.UpdateSnapshot(snap);
    }

    private void RefreshAbilityCache(Scene scene, Walgelijk.Entity playerEntity)
    {
        cachedHasAb1 = cachedHasAb2 = cachedHasAb3 = cachedHasAb4 = false;
        cachedAb1Active = cachedAb2Active = cachedAb3Active = cachedAb4Active = false;
        cachedAb1Label = cachedAb2Label = cachedAb3Label = cachedAb4Label = null;

        foreach (var comp in scene.GetAllComponentsFrom(playerEntity))
        {
            if (comp is CharacterAbilityComponent ab &&
                ab.Slot != AbilitySlot.None &&
                ab.Behaviour is not AbilityBehaviour.Always)
            {
                string shortName = GetCachedAbilityLabel(ab.DisplayName, ab.Slot);
                switch (ab.Slot)
                {
                    case AbilitySlot.Ability1:
                        cachedHasAb1 = true;
                        cachedAb1Active = ab.IsUsing;
                        cachedAb1Label = shortName;
                        break;
                    case AbilitySlot.Ability2:
                        cachedHasAb2 = true;
                        cachedAb2Active = ab.IsUsing;
                        cachedAb2Label = shortName;
                        break;
                    case AbilitySlot.Ability3:
                        cachedHasAb3 = true;
                        cachedAb3Active = ab.IsUsing;
                        cachedAb3Label = shortName;
                        break;
                    case AbilitySlot.Ability4:
                        cachedHasAb4 = true;
                        cachedAb4Active = ab.IsUsing;
                        cachedAb4Label = shortName;
                        break;
                }
            }
        }
    }

    private string GetCachedAbilityLabel(string? displayName, AbilitySlot slot)
    {
        if (string.IsNullOrWhiteSpace(displayName))
        {
            return slot switch
            {
                AbilitySlot.Ability1 => "AB1",
                AbilitySlot.Ability2 => "AB2",
                AbilitySlot.Ability3 => "AB3",
                AbilitySlot.Ability4 => "AB4",
                _ => "AB"
            };
        }
        if (abilityLabelCache.TryGetValue(displayName, out var cached))
            return cached;

        string trimmed = displayName.Trim().ToUpperInvariant();
        string formatted = trimmed.Length <= 8 ? trimmed : trimmed[..8];
        abilityLabelCache[displayName] = formatted;
        return formatted;
    }

    public void OnAudioFocusChange(AudioFocus focusChange)
    {
        try
        {
            switch (focusChange)
            {
                case AudioFocus.Loss:
                case AudioFocus.LossTransient:
                    audioRenderer?.SuspendOutput();
                    AndroidVideo.PauseAllActive();
                    break;
                case AudioFocus.LossTransientCanDuck:
                    audioRenderer?.SetFocusGain(0.25f);
                    break;
                case AudioFocus.Gain:
                    audioRenderer?.SetFocusGain(1.0f);
                    if (!isActivityPaused)
                    {
                        audioRenderer?.ResumeOutput();
                        if (!prevPaused)
                            AndroidVideo.ResumeAllActive();
                    }
                    break;
            }
        }
        catch (Exception ex)
        {
            Log.Warn(Tag, $"OnAudioFocusChange warning: {ex.Message}");
        }
    }

    private void RequestAudioFocus()
    {
        if (audioManager == null) return;
        try
        {
            if (Build.VERSION.SdkInt >= BuildVersionCodes.O)
            {
                var attrs = new AudioAttributes.Builder()!
                    .SetUsage(AudioUsageKind.Game)!
                    .SetContentType(AudioContentType.Sonification)!
                    .Build()!;
                audioFocusRequest ??= new AudioFocusRequestClass.Builder(AudioFocus.Gain)
                    .SetAudioAttributes(attrs)
                    .SetAcceptsDelayedFocusGain(true)
                    .SetOnAudioFocusChangeListener(this)
                    .Build();
                if (audioFocusRequest != null)
                    audioManager.RequestAudioFocus(audioFocusRequest);
            }
            else
            {
#pragma warning disable CS0618
                audioManager.RequestAudioFocus(this, global::Android.Media.Stream.Music, AudioFocus.Gain);
#pragma warning restore CS0618
            }
        }
        catch (Exception ex)
        {
            Log.Warn(Tag, $"RequestAudioFocus warning: {ex.Message}");
        }
    }

    private void AbandonAudioFocus()
    {
        if (audioManager == null) return;
        try
        {
            if (Build.VERSION.SdkInt >= BuildVersionCodes.O)
            {
                if (audioFocusRequest != null)
                    audioManager.AbandonAudioFocusRequest(audioFocusRequest);
            }
            else
            {
#pragma warning disable CS0618
                audioManager.AbandonAudioFocus(this);
#pragma warning restore CS0618
            }
        }
        catch { }
    }

    protected override void OnPause()
    {
        isActivityPaused = true;
        base.OnPause();
        try
        {
            gameWindow?.OnActivityPause();
            audioRenderer?.SuspendOutput();
            AndroidVideo.PauseAllActive();
            AbandonAudioFocus();
        }
        catch (Exception ex)
        {
            Log.Warn(Tag, $"OnPause warning: {ex.Message}");
        }
    }

    protected override void OnResume()
    {
        isActivityPaused = false;
        base.OnResume();
        try
        {
            EnableImmersiveMode();
            RequestAudioFocus();
            gameWindow?.OnActivityResume();
            audioRenderer?.SetFocusGain(1.0f);
            audioRenderer?.ResumeOutput();
            if (!prevPaused)
                AndroidVideo.ResumeAllActive();
        }
        catch (Exception ex)
        {
            Log.Warn(Tag, $"OnResume warning: {ex.Message}");
        }
    }

    protected override void OnDestroy()
    {
        try
        {
            if (gameWindow != null)
            {
                gameWindow.BeforeInputFlush -= OnBeforeInputFlush;
                gameWindow.GpuReady -= CrashLogger.SetGpuInfo;
            }
            AbandonAudioFocus();
            AndroidVideo.StopAllActive();
            gameWindow?.Close();
            gameThread?.Join(500);
            audioRenderer?.Release();
        }
        catch (Exception ex)
        {
            Log.Warn(Tag, $"OnDestroy warning: {ex.Message}");
        }
        base.OnDestroy();
    }

    public override void OnWindowFocusChanged(bool hasFocus)
    {
        base.OnWindowFocusChanged(hasFocus);
        if (hasFocus)
            EnableImmersiveMode();
    }

    private void EnableImmersiveMode()
    {
        var win = Window;
        if (win == null || win.PeekDecorView() == null) return;

        try
        {
            if (Build.VERSION.SdkInt >= BuildVersionCodes.R)
            {
                win.SetDecorFitsSystemWindows(false);
                var controller = win.InsetsController;
                if (controller != null)
                {
                    controller.Hide(WindowInsets.Type.StatusBars() | WindowInsets.Type.NavigationBars());
                    controller.SystemBarsBehavior = (int)WindowInsetsControllerBehavior.ShowTransientBarsBySwipe;
                }
            }
            else
            {
#pragma warning disable CS0618
                win.DecorView.SystemUiVisibility = (StatusBarVisibility)(
                    SystemUiFlags.ImmersiveSticky |
                    SystemUiFlags.LayoutStable |
                    SystemUiFlags.LayoutHideNavigation |
                    SystemUiFlags.LayoutFullscreen |
                    SystemUiFlags.HideNavigation |
                    SystemUiFlags.Fullscreen);
#pragma warning restore CS0618
            }
        }
        catch (Exception ex)
        {
            Log.Warn(Tag, $"EnableImmersiveMode skipped: {ex.Message}");
        }
    }
}
