using System;
using System.Collections.Generic;
using System.Numerics;
using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Walgelijk;
using Walgelijk.Android;

namespace MIR.Android;

/// <summary>
/// Thread-safe snapshot of live MIR scene state pushed from the game thread to the touch overlay.
/// </summary>
public struct MobileHudSnapshot : IEquatable<MobileHudSnapshot>
{
    public bool InGameplay;
    public bool IsPlayerDead;
    public bool IsExperimentMode;
    public bool IsExperimentEditMode;
    public bool IsCutscenePlaying;
    public bool IsPaused;

    public bool HasAbility1;
    public bool HasAbility2;
    public bool HasAbility3;
    public bool HasAbility4;
    public bool Ability1Active;
    public bool Ability2Active;
    public bool Ability3Active;
    public bool Ability4Active;
    public string? Ability1Label;
    public string? Ability2Label;
    public string? Ability3Label;
    public string? Ability4Label;

    public readonly bool Equals(MobileHudSnapshot other) =>
        InGameplay == other.InGameplay &&
        IsPlayerDead == other.IsPlayerDead &&
        IsExperimentMode == other.IsExperimentMode &&
        IsExperimentEditMode == other.IsExperimentEditMode &&
        IsCutscenePlaying == other.IsCutscenePlaying &&
        IsPaused == other.IsPaused &&
        HasAbility1 == other.HasAbility1 &&
        HasAbility2 == other.HasAbility2 &&
        HasAbility3 == other.HasAbility3 &&
        HasAbility4 == other.HasAbility4 &&
        Ability1Active == other.Ability1Active &&
        Ability2Active == other.Ability2Active &&
        Ability3Active == other.Ability3Active &&
        Ability4Active == other.Ability4Active &&
        Ability1Label == other.Ability1Label &&
        Ability2Label == other.Ability2Label &&
        Ability3Label == other.Ability3Label &&
        Ability4Label == other.Ability4Label;

    public override readonly bool Equals(object? obj) => obj is MobileHudSnapshot other && Equals(other);
    public override readonly int GetHashCode() => HashCode.Combine(InGameplay, IsPlayerDead, IsExperimentMode, IsExperimentEditMode, IsCutscenePlaying, IsPaused);
}

/// <summary>
/// Native Android twin-stick + tactical button HUD overlay for Madness Interactive Reloaded.
/// <list type="bullet">
/// <item>Left virtual joystick: smooth A/D movement with dynamic thumb anchor.</item>
/// <item>Right virtual joystick: 360° analog aiming relative to player's live AimOrigin, with toggleable outer-ring Auto-Fire.</item>
/// <item>Dedicated MIR combat buttons mapped to exact ControlScheme bindings (FIRE, JUMP/DODGE, MELEE, AIM/BLK, USE, THROW, R, and dynamic Abilities).</item>
/// <item>Top-center utility bar with dedicated TAB button for Experiment Mode, Auto-Fire toggle, Pad visibility mode (Auto/On/Off), and Pause/Skip.</item>
/// <item>Unified multi-touch dispatch: unclaimed pointers forward directly to the game canvas for menus and Experiment drag-and-drop.</item>
/// </list>
/// </summary>
public sealed class TouchOverlayView : View
{
    private enum PadVisibilityMode { Auto, AlwaysOn, Hidden }

    private enum ButtonKind
    {
        Key,
        MouseButton,
        ToggleAutoFire,
        CyclePadMode
    }

    private enum ButtonGroup
    {
        TopBar,
        Combat,
        CutsceneSkip,
        DeathRetry,
        ExperimentEdit,
        Ability1,
        Ability2,
        Ability3,
        Ability4
    }

    private readonly AndroidWindow window;
    private readonly AndroidInputHandler input;

    private readonly List<VirtualButton> buttons = new();
    private readonly Dictionary<int, VirtualButton> activeButtonPointers = new();
    private readonly HashSet<int> canvasPointers = new();
    private readonly List<int> scratchPointerIds = new(16);
    private readonly List<VirtualButton> scratchButtons = new(16);
    private readonly Action releaseCombatAndInvalidateAction;

    private readonly object snapshotLock = new();
    private MobileHudSnapshot snapshot;

    // Cached font vertical-centering offsets (computed in RebuildLayout; zero JNI allocs in OnDraw)
    private float labelMidOffset;
    private float pillMidOffset;
    private float stickGuideMidOffset;

    private PadVisibilityMode padMode = PadVisibilityMode.Auto;
    private bool autoFireEnabled = true;

    // Safe area insets (camera punch-hole / rounded corners)
    private float insetLeft, insetRight, insetTop, insetBottom;

    // Left movement joystick state
    private float leftBaseX, leftBaseY, leftRadius, leftKnobRadius;
    private float leftAnchorX, leftAnchorY, leftKnobX, leftKnobY;
    private RectF leftTouchZone = new();
    private int leftStickPointerId = -1;
    private bool leftMovingLeft, leftMovingRight;

    // Right aim/shoot joystick state
    private float rightBaseX, rightBaseY, rightRadius, rightKnobRadius;
    private float rightAnchorX, rightAnchorY, rightKnobX, rightKnobY;
    private RectF rightTouchZone = new();
    private int rightStickPointerId = -1;
    private bool rightStickFiring;
    private const float AutoFireThreshold = 0.72f;
    private const float MoveDeadzone = 0.22f;

    // Paints
    private readonly Paint stickOuterFill = new(PaintFlags.AntiAlias);
    private readonly Paint stickOuterStroke = new(PaintFlags.AntiAlias);
    private readonly Paint stickFireRingPaint = new(PaintFlags.AntiAlias);
    private readonly Paint stickFireRingActivePaint = new(PaintFlags.AntiAlias);
    private readonly Paint stickKnobFill = new(PaintFlags.AntiAlias);
    private readonly Paint stickKnobActiveFill = new(PaintFlags.AntiAlias);
    private readonly Paint stickKnobStroke = new(PaintFlags.AntiAlias);
    private readonly Paint stickGuidePaint = new(PaintFlags.AntiAlias);
    private readonly Paint stickGuideActivePaint = new(PaintFlags.AntiAlias);

    private readonly Paint btnFill = new(PaintFlags.AntiAlias);
    private readonly Paint btnPrimaryFill = new(PaintFlags.AntiAlias);
    private readonly Paint btnActiveFill = new(PaintFlags.AntiAlias);
    private readonly Paint btnHighlightFill = new(PaintFlags.AntiAlias);
    private readonly Paint btnStroke = new(PaintFlags.AntiAlias);
    private readonly Paint btnPrimaryStroke = new(PaintFlags.AntiAlias);
    private readonly Paint btnActiveStroke = new(PaintFlags.AntiAlias);

    private readonly Paint labelPaint = new(PaintFlags.AntiAlias);
    private readonly Paint subLabelPaint = new(PaintFlags.AntiAlias);
    private readonly Paint pillLabelPaint = new(PaintFlags.AntiAlias);

    public TouchOverlayView(Context context, AndroidWindow window) : base(context)
    {
        this.window = window;
        this.input = window.InputHandler;

        Focusable = false;
        FocusableInTouchMode = false;

        releaseCombatAndInvalidateAction = () =>
        {
            ReleaseCombatControls();
            Invalidate();
        };

        InitPaints();
    }

    private void InitPaints()
    {
        // Joysticks
        stickOuterFill.SetStyle(Paint.Style.Fill);
        stickOuterFill.Color = global::Android.Graphics.Color.Argb(78, 12, 12, 14);

        stickOuterStroke.SetStyle(Paint.Style.Stroke);
        stickOuterStroke.StrokeWidth = 3.5f;
        stickOuterStroke.Color = global::Android.Graphics.Color.Argb(150, 210, 38, 38);

        stickFireRingPaint.SetStyle(Paint.Style.Stroke);
        stickFireRingPaint.StrokeWidth = 2.5f;
        stickFireRingPaint.Color = global::Android.Graphics.Color.Argb(85, 255, 70, 70);
        stickFireRingPaint.SetPathEffect(new DashPathEffect([10f, 10f], 0f));

        stickFireRingActivePaint.SetStyle(Paint.Style.Stroke);
        stickFireRingActivePaint.StrokeWidth = 5f;
        stickFireRingActivePaint.Color = global::Android.Graphics.Color.Argb(225, 255, 45, 45);

        stickKnobFill.SetStyle(Paint.Style.Fill);
        stickKnobFill.Color = global::Android.Graphics.Color.Argb(155, 36, 36, 40);

        stickKnobActiveFill.SetStyle(Paint.Style.Fill);
        stickKnobActiveFill.Color = global::Android.Graphics.Color.Argb(215, 210, 28, 28);

        stickKnobStroke.SetStyle(Paint.Style.Stroke);
        stickKnobStroke.StrokeWidth = 3.5f;
        stickKnobStroke.Color = global::Android.Graphics.Color.Argb(215, 255, 255, 255);

        stickGuidePaint.SetStyle(Paint.Style.Fill);
        stickGuidePaint.Color = global::Android.Graphics.Color.Argb(115, 235, 235, 235);
        stickGuidePaint.TextAlign = Paint.Align.Center;
        stickGuidePaint.FakeBoldText = true;

        stickGuideActivePaint.SetStyle(Paint.Style.Fill);
        stickGuideActivePaint.Color = global::Android.Graphics.Color.Argb(245, 255, 65, 65);
        stickGuideActivePaint.TextAlign = Paint.Align.Center;
        stickGuideActivePaint.FakeBoldText = true;

        // Buttons
        btnFill.SetStyle(Paint.Style.Fill);
        btnFill.Color = global::Android.Graphics.Color.Argb(96, 14, 14, 18);

        btnPrimaryFill.SetStyle(Paint.Style.Fill);
        btnPrimaryFill.Color = global::Android.Graphics.Color.Argb(128, 125, 16, 16);

        btnHighlightFill.SetStyle(Paint.Style.Fill);
        btnHighlightFill.Color = global::Android.Graphics.Color.Argb(155, 175, 22, 22);

        btnActiveFill.SetStyle(Paint.Style.Fill);
        btnActiveFill.Color = global::Android.Graphics.Color.Argb(215, 225, 32, 32);

        btnStroke.SetStyle(Paint.Style.Stroke);
        btnStroke.StrokeWidth = 3f;
        btnStroke.Color = global::Android.Graphics.Color.Argb(155, 215, 42, 42);

        btnPrimaryStroke.SetStyle(Paint.Style.Stroke);
        btnPrimaryStroke.StrokeWidth = 4f;
        btnPrimaryStroke.Color = global::Android.Graphics.Color.Argb(225, 255, 72, 72);

        btnActiveStroke.SetStyle(Paint.Style.Stroke);
        btnActiveStroke.StrokeWidth = 4f;
        btnActiveStroke.Color = global::Android.Graphics.Color.Argb(245, 255, 255, 255);

        // Text
        labelPaint.Color = global::Android.Graphics.Color.Argb(235, 255, 255, 255);
        labelPaint.TextAlign = Paint.Align.Center;
        labelPaint.FakeBoldText = true;

        subLabelPaint.Color = global::Android.Graphics.Color.Argb(175, 235, 170, 170);
        subLabelPaint.TextAlign = Paint.Align.Center;
        subLabelPaint.FakeBoldText = false;

        pillLabelPaint.Color = global::Android.Graphics.Color.Argb(235, 255, 255, 255);
        pillLabelPaint.TextAlign = Paint.Align.Center;
        pillLabelPaint.FakeBoldText = true;
    }

    /// <summary>
    /// Called from the game thread when live game state updates. Only invalidates UI if state changed.
    /// </summary>
    public void UpdateSnapshot(in MobileHudSnapshot next)
    {
        bool changed;
        lock (snapshotLock)
        {
            changed = !snapshot.Equals(next);
            if (changed)
                snapshot = next;
        }

        if (changed)
        {
            if (!ShouldShowCombatControls(next))
                Post(releaseCombatAndInvalidateAction);
            else
                PostInvalidate();
        }
    }

    private MobileHudSnapshot GetSnapshot()
    {
        lock (snapshotLock) return snapshot;
    }

    private bool ShouldShowCombatControls(in MobileHudSnapshot s) => padMode switch
    {
        PadVisibilityMode.AlwaysOn => true,
        PadVisibilityMode.Hidden => false,
        _ => s.InGameplay && !s.IsPlayerDead && !s.IsCutscenePlaying && !s.IsPaused && !s.IsExperimentEditMode
    };

    public override WindowInsets? OnApplyWindowInsets(WindowInsets? insets)
    {
        if (insets != null && Build.VERSION.SdkInt >= BuildVersionCodes.P)
        {
            var cutout = insets.DisplayCutout;
            if (cutout != null)
            {
                insetLeft = cutout.SafeInsetLeft;
                insetRight = cutout.SafeInsetRight;
                insetTop = cutout.SafeInsetTop;
                insetBottom = cutout.SafeInsetBottom;
                if (Width > 0 && Height > 0)
                    RebuildLayout(Width, Height);
            }
        }
        return base.OnApplyWindowInsets(insets);
    }

    protected override void OnSizeChanged(int w, int h, int oldw, int oldh)
    {
        base.OnSizeChanged(w, h, oldw, oldh);
        RebuildLayout(w, h);
    }

    private void RebuildLayout(int w, int h)
    {
        buttons.Clear();
        if (w <= 0 || h <= 0) return;

        float marginX = MathF.Max(w * 0.025f, MathF.Max(insetLeft, insetRight) + h * 0.02f);
        float marginBottom = MathF.Max(h * 0.045f, insetBottom + h * 0.02f);
        float marginTop = MathF.Max(h * 0.022f, insetTop + h * 0.01f);

        // ---- 1. Joysticks ----
        leftRadius = Math.Clamp(h * 0.145f, 92f, 200f);
        leftKnobRadius = leftRadius * 0.42f;
        leftBaseX = marginX + leftRadius * 1.15f;
        leftBaseY = h - marginBottom - leftRadius * 1.05f;
        leftAnchorX = leftKnobX = leftBaseX;
        leftAnchorY = leftKnobY = leftBaseY;
        leftTouchZone = new RectF(
            MathF.Max(0, leftBaseX - leftRadius * 1.35f),
            leftBaseY - leftRadius * 1.25f,
            leftBaseX + leftRadius * 1.35f,
            h);

        rightRadius = Math.Clamp(h * 0.155f, 98f, 215f);
        rightKnobRadius = rightRadius * 0.40f;
        rightBaseX = w - marginX - rightRadius * 1.18f;
        rightBaseY = h - marginBottom - rightRadius * 1.05f;
        rightAnchorX = rightKnobX = rightBaseX;
        rightAnchorY = rightKnobY = rightBaseY;
        rightTouchZone = new RectF(
            rightBaseX - rightRadius * 1.15f,
            rightBaseY - rightRadius * 1.15f,
            w,
            h);

        // ---- 2. Typography sizing ----
        float btnR = Math.Clamp(h * 0.068f, 44f, 92f);
        float bigBtnR = btnR * 1.18f;
        float smallBtnR = btnR * 0.84f;

        labelPaint.TextSize = btnR * 0.42f;
        subLabelPaint.TextSize = btnR * 0.25f;
        stickGuidePaint.TextSize = leftRadius * 0.26f;
        stickGuideActivePaint.TextSize = leftRadius * 0.26f;

        // ---- 3. Top-Center Utility Pill Bar (never overlaps MIR top-left HUD or top-right kills) ----
        float pillH = Math.Clamp(h * 0.062f, 42f, 76f);
        float pillW = pillH * 2.15f;
        float pillGap = pillH * 0.24f;
        pillLabelPaint.TextSize = pillH * 0.36f;

        // Cache font metrics once per layout pass (avoids allocating 3 Java FontMetrics objects per OnDraw)
        using (var fm = labelPaint.GetFontMetrics()!)
            labelMidOffset = -(fm.Ascent + fm.Descent) * 0.5f;
        using (var fm = pillLabelPaint.GetFontMetrics()!)
            pillMidOffset = -(fm.Ascent + fm.Descent) * 0.5f;
        using (var fm = stickGuidePaint.GetFontMetrics()!)
            stickGuideMidOffset = -(fm.Ascent + fm.Descent) * 0.5f;

        float totalBarW = pillW * 4 + pillGap * 3;
        float barStartX = (w - totalBarW) * 0.5f;
        float barY = marginTop;

        buttons.Add(VirtualButton.CreatePill("TAB", ButtonKind.Key, ButtonGroup.TopBar,
            new RectF(barStartX, barY, barStartX + pillW, barY + pillH), key: Key.Tab));
        buttons.Add(VirtualButton.CreatePill("AUTO", ButtonKind.ToggleAutoFire, ButtonGroup.TopBar,
            new RectF(barStartX + (pillW + pillGap), barY, barStartX + pillW * 2 + pillGap, barY + pillH)));
        buttons.Add(VirtualButton.CreatePill("PAD:A", ButtonKind.CyclePadMode, ButtonGroup.TopBar,
            new RectF(barStartX + (pillW + pillGap) * 2, barY, barStartX + pillW * 3 + pillGap * 2, barY + pillH)));
        buttons.Add(VirtualButton.CreatePill("❚❚", ButtonKind.Key, ButtonGroup.TopBar,
            new RectF(barStartX + (pillW + pillGap) * 3, barY, barStartX + pillW * 4 + pillGap * 3, barY + pillH), key: Key.Escape));

        // ---- 4. Left-Side Combat Buttons (above Left Stick) ----
        // AIM/BLK on left allows holding iron-sights/block while aiming 360° & shooting with right thumb!
        float leftBtnY = leftBaseY - leftRadius - btnR * 1.15f;
        float leftBtnX1 = leftBaseX - btnR * 0.72f;
        float leftBtnX2 = leftBaseX + btnR * 1.38f;
        buttons.Add(VirtualButton.CreateCircle("BLK", "AIM", ButtonKind.MouseButton, ButtonGroup.Combat,
            leftBtnX1, leftBtnY, btnR * 0.96f, mouseButton: MouseButton.Right));
        buttons.Add(VirtualButton.CreateCircle("USE", "E", ButtonKind.Key, ButtonGroup.Combat,
            leftBtnX2, leftBtnY, btnR * 0.96f, key: Key.E));

        // Dynamic Ability Pills along mid-left (only shown when player actually has that ability slot)
        float abW = pillW * 1.15f;
        float abH = pillH * 0.92f;
        float abX = marginX;
        float abBaseY = leftBtnY - btnR - abH * 1.15f;
        float abStep = abH + pillGap * 0.8f;

        buttons.Add(VirtualButton.CreatePill("AB1", ButtonKind.Key, ButtonGroup.Ability1,
            new RectF(abX, abBaseY, abX + abW, abBaseY + abH), key: Key.LeftShift));
        buttons.Add(VirtualButton.CreatePill("AB2", ButtonKind.Key, ButtonGroup.Ability2,
            new RectF(abX, abBaseY - abStep, abX + abW, abBaseY - abStep + abH), key: Key.Q));
        buttons.Add(VirtualButton.CreatePill("AB3", ButtonKind.Key, ButtonGroup.Ability3,
            new RectF(abX, abBaseY - abStep * 2, abX + abW, abBaseY - abStep * 2 + abH), key: Key.LeftControl));
        buttons.Add(VirtualButton.CreatePill("AB4", ButtonKind.Key, ButtonGroup.Ability4,
            new RectF(abX, abBaseY - abStep * 3, abX + abW, abBaseY - abStep * 3 + abH), key: Key.R));

        // ---- 5. Right-Side Ergonomic Combat Arc around Right Aim Stick ----
        // FIRE (Left Mouse): big trigger button just to the left of the Right Stick
        float fireX = rightBaseX - rightRadius - bigBtnR * 1.05f;
        float fireY = rightBaseY + rightRadius * 0.22f;
        buttons.Add(VirtualButton.CreateCircle("FIRE", "LMB", ButtonKind.MouseButton, ButtonGroup.Combat,
            fireX, fireY, bigBtnR, mouseButton: MouseButton.Left, isPrimary: true));

        // JUMP / DODGE (Space): large button directly above-right of the Right Stick
        float jumpX = rightBaseX + rightRadius * 0.26f;
        float jumpY = rightBaseY - rightRadius - btnR * 1.05f;
        buttons.Add(VirtualButton.CreateCircle("JUMP", "DODGE", ButtonKind.Key, ButtonGroup.Combat,
            jumpX, jumpY, btnR * 1.06f, key: Key.Space, isPrimary: true));

        // MELEE (Middle Mouse): upper-left of the Right Stick (between FIRE and JUMP)
        float meleeX = rightBaseX - rightRadius * 0.98f;
        float meleeY = rightBaseY - rightRadius * 0.88f;
        buttons.Add(VirtualButton.CreateCircle("MEL", "MMB", ButtonKind.MouseButton, ButtonGroup.Combat,
            meleeX, meleeY, btnR * 0.96f, mouseButton: MouseButton.Middle));

        // THROW (F): compact circle above MELEE
        float throwX = meleeX - smallBtnR * 0.35f;
        float throwY = jumpY - btnR * 1.32f;
        buttons.Add(VirtualButton.CreateCircle("THRW", "F", ButtonKind.Key, ButtonGroup.Combat,
            throwX, throwY, smallBtnR, key: Key.F));

        // R (Ability4 / Revive): compact circle above JUMP
        float rX = jumpX + smallBtnR * 0.15f;
        float rY = jumpY - btnR * 1.72f;
        buttons.Add(VirtualButton.CreateCircle("R", "REV", ButtonKind.Key, ButtonGroup.Combat,
            rX, rY, smallBtnR, key: Key.R));

        // ---- 6. Contextual Overlay Buttons ----
        // Cutscene "HOLD TO SKIP" button (top-right during cutscenes)
        float skipW = pillW * 1.95f;
        float skipH = pillH * 1.15f;
        buttons.Add(VirtualButton.CreatePill("HOLD TO SKIP", ButtonKind.Key, ButtonGroup.CutsceneSkip,
            new RectF(w - marginX - skipW, marginTop, w - marginX, marginTop + skipH), key: Key.Escape, isPrimary: true));

        // Death Screen "[R] RETRY / REVIVE" button (bottom-center when dead)
        float retryW = pillW * 2.9f;
        float retryH = pillH * 1.35f;
        float retryX = (w - retryW) * 0.5f;
        float retryY = h - marginBottom - retryH * 1.2f;
        buttons.Add(VirtualButton.CreatePill("[ R ]  RETRY / REVIVE", ButtonKind.Key, ButtonGroup.DeathRetry,
            new RectF(retryX, retryY, retryX + retryW, retryY + retryH), key: Key.R, isPrimary: true));

        // Experiment Edit Mode rotate helpers (bottom-right while editing/dragging objects)
        float rotW = pillW * 1.1f;
        float rotH = pillH * 1.15f;
        float rotY = h - marginBottom - rotH;
        float rotX2 = w - marginX - rotW;
        float rotX1 = rotX2 - rotW - pillGap;
        buttons.Add(VirtualButton.CreatePill("⟲ A", ButtonKind.Key, ButtonGroup.ExperimentEdit,
            new RectF(rotX1, rotY, rotX1 + rotW, rotY + rotH), key: Key.A));
        buttons.Add(VirtualButton.CreatePill("D ⟳", ButtonKind.Key, ButtonGroup.ExperimentEdit,
            new RectF(rotX2, rotY, rotX2 + rotW, rotY + rotH), key: Key.D));
    }

    private bool IsButtonVisible(VirtualButton b, in MobileHudSnapshot s)
    {
        bool inLevel = s.InGameplay || s.IsPlayerDead || s.IsExperimentMode || s.IsPaused || padMode == PadVisibilityMode.AlwaysOn;
        return b.Group switch
        {
            ButtonGroup.TopBar => !s.IsCutscenePlaying && (b.Kind == ButtonKind.CyclePadMode || inLevel),
            ButtonGroup.Combat => ShouldShowCombatControls(s),
            ButtonGroup.CutsceneSkip => s.IsCutscenePlaying,
            ButtonGroup.DeathRetry => s.IsPlayerDead && !s.IsPaused && !s.IsCutscenePlaying,
            ButtonGroup.ExperimentEdit => s.IsExperimentEditMode && !s.IsPaused && padMode != PadVisibilityMode.AlwaysOn,
            ButtonGroup.Ability1 => ShouldShowCombatControls(s) && s.HasAbility1,
            ButtonGroup.Ability2 => ShouldShowCombatControls(s) && s.HasAbility2,
            ButtonGroup.Ability3 => ShouldShowCombatControls(s) && s.HasAbility3,
            ButtonGroup.Ability4 => ShouldShowCombatControls(s) && s.HasAbility4,
            _ => false
        };
    }

    private string GetDynamicLabel(VirtualButton b, in MobileHudSnapshot s)
    {
        if (b.Kind == ButtonKind.ToggleAutoFire)
            return autoFireEnabled ? "AUTO:ON" : "AUTO:OFF";
        if (b.Kind == ButtonKind.CyclePadMode)
            return padMode switch
            {
                PadVisibilityMode.Auto => "PAD:AUTO",
                PadVisibilityMode.AlwaysOn => "PAD:ON",
                _ => "PAD:OFF"
            };
        if (b.Group == ButtonGroup.TopBar && b.Key == Key.Tab)
            return s.IsExperimentEditMode ? "TAB ✓" : "TAB";
        if (b.Group == ButtonGroup.Ability1 && !string.IsNullOrEmpty(s.Ability1Label))
            return s.Ability1Label!;
        if (b.Group == ButtonGroup.Ability2 && !string.IsNullOrEmpty(s.Ability2Label))
            return s.Ability2Label!;
        if (b.Group == ButtonGroup.Ability3 && !string.IsNullOrEmpty(s.Ability3Label))
            return s.Ability3Label!;
        if (b.Group == ButtonGroup.Ability4 && !string.IsNullOrEmpty(s.Ability4Label))
            return s.Ability4Label!;
        return b.Label;
    }

    private bool IsButtonHighlighted(VirtualButton b, in MobileHudSnapshot s)
    {
        if (b.Kind == ButtonKind.ToggleAutoFire)
            return autoFireEnabled;
        if (b.Group == ButtonGroup.TopBar && b.Key == Key.Tab)
            return s.IsExperimentMode || s.IsExperimentEditMode;
        if (b.Group == ButtonGroup.Ability1) return s.Ability1Active;
        if (b.Group == ButtonGroup.Ability2) return s.Ability2Active;
        if (b.Group == ButtonGroup.Ability3) return s.Ability3Active;
        if (b.Group == ButtonGroup.Ability4) return s.Ability4Active;
        return false;
    }

    protected override void OnDraw(Canvas canvas)
    {
        base.OnDraw(canvas);
        if (Width <= 0 || Height <= 0) return;

        var s = GetSnapshot();
        bool showCombat = ShouldShowCombatControls(s);

        // 1. Draw twin joysticks when combat controls are visible
        if (showCombat)
        {
            DrawLeftMoveStick(canvas);
            DrawRightAimStick(canvas);
        }

        // 2. Draw all visible buttons (zero heap allocations)
        for (int i = 0; i < buttons.Count; i++)
        {
            var b = buttons[i];
            if (!IsButtonVisible(b, s)) continue;
            bool highlighted = IsButtonHighlighted(b, s);
            string label = GetDynamicLabel(b, s);

            var fill = b.Pressed
                ? btnActiveFill
                : (highlighted ? btnHighlightFill : (b.IsPrimary ? btnPrimaryFill : btnFill));
            var stroke = b.Pressed
                ? btnActiveStroke
                : (b.IsPrimary || highlighted ? btnPrimaryStroke : btnStroke);

            if (b.IsCircle)
            {
                canvas.DrawCircle(b.CenterX, b.CenterY, b.Radius, fill);
                canvas.DrawCircle(b.CenterX, b.CenterY, b.Radius, stroke);

                if (!string.IsNullOrEmpty(b.SubLabel))
                {
                    canvas.DrawText(label, b.CenterX, b.CenterY + labelMidOffset - b.Radius * 0.16f, labelPaint);
                    canvas.DrawText(b.SubLabel, b.CenterX, b.CenterY + labelMidOffset + b.Radius * 0.34f, subLabelPaint);
                }
                else
                {
                    canvas.DrawText(label, b.CenterX, b.CenterY + labelMidOffset, labelPaint);
                }
            }
            else
            {
                float corner = b.Bounds.Height() * 0.32f;
                canvas.DrawRoundRect(b.Bounds, corner, corner, fill);
                canvas.DrawRoundRect(b.Bounds, corner, corner, stroke);
                canvas.DrawText(label, b.Bounds.CenterX(), b.Bounds.CenterY() + pillMidOffset, pillLabelPaint);
            }
        }
    }

    private void DrawLeftMoveStick(Canvas canvas)
    {
        bool active = leftStickPointerId != -1;
        float cx = active ? leftAnchorX : leftBaseX;
        float cy = active ? leftAnchorY : leftBaseY;

        canvas.DrawCircle(cx, cy, leftRadius, stickOuterFill);
        canvas.DrawCircle(cx, cy, leftRadius, active ? btnPrimaryStroke : stickOuterStroke);

        // Directional chevrons inside left ring
        float midY = cy + stickGuideMidOffset;
        canvas.DrawText("◀", cx - leftRadius * 0.64f, midY, leftMovingLeft ? stickGuideActivePaint : stickGuidePaint);
        canvas.DrawText("▶", cx + leftRadius * 0.64f, midY, leftMovingRight ? stickGuideActivePaint : stickGuidePaint);

        // Thumb knob
        float kx = active ? leftKnobX : cx;
        float ky = active ? leftKnobY : cy;
        canvas.DrawCircle(kx, ky, leftKnobRadius, active ? stickKnobActiveFill : stickKnobFill);
        canvas.DrawCircle(kx, ky, leftKnobRadius, stickKnobStroke);
    }

    private void DrawRightAimStick(Canvas canvas)
    {
        bool active = rightStickPointerId != -1;
        float cx = active ? rightAnchorX : rightBaseX;
        float cy = active ? rightAnchorY : rightBaseY;

        canvas.DrawCircle(cx, cy, rightRadius, stickOuterFill);
        canvas.DrawCircle(cx, cy, rightRadius, rightStickFiring ? stickFireRingActivePaint : (active ? btnPrimaryStroke : stickOuterStroke));

        // Subtle crosshair reticle inside aim ring
        float crossInner = rightRadius * 0.28f;
        float crossOuter = rightRadius * 0.58f;
        canvas.DrawLine(cx - crossOuter, cy, cx - crossInner, cy, stickOuterStroke);
        canvas.DrawLine(cx + crossInner, cy, cx + crossOuter, cy, stickOuterStroke);
        canvas.DrawLine(cx, cy - crossOuter, cx, cy - crossInner, stickOuterStroke);
        canvas.DrawLine(cx, cy + crossInner, cx, cy + crossOuter, stickOuterStroke);

        // Outer auto-fire threshold dashed ring
        if (autoFireEnabled)
        {
            canvas.DrawCircle(cx, cy, rightRadius * AutoFireThreshold,
                rightStickFiring ? stickFireRingActivePaint : stickFireRingPaint);
        }

        // Aim knob
        float kx = active ? rightKnobX : cx;
        float ky = active ? rightKnobY : cy;
        canvas.DrawCircle(kx, ky, rightKnobRadius,
            rightStickFiring ? btnActiveFill : (active ? stickKnobActiveFill : stickKnobFill));
        canvas.DrawCircle(kx, ky, rightKnobRadius, stickKnobStroke);

        // Center dot on aim knob
        canvas.DrawCircle(kx, ky, rightKnobRadius * 0.22f, stickKnobStroke);
    }

    public override bool OnTouchEvent(MotionEvent? e)
    {
        if (e == null) return false;

        float sx = Width > 0 ? window.Size.X / Width : 1f;
        float sy = Height > 0 ? window.Size.Y / Height : 1f;
        var s = GetSnapshot();
        bool showCombat = ShouldShowCombatControls(s);

        var action = e.ActionMasked;
        int idx = e.ActionIndex;
        int pointerId = e.GetPointerId(idx);

        switch (action)
        {
            case MotionEventActions.Down:
            case MotionEventActions.PointerDown:
            {
                float x = e.GetX(idx);
                float y = e.GetY(idx);

                // 1. Check visible buttons first (top bar + combat + contextual)
                var hitBtn = FindVisibleButton(x, y, s);
                if (hitBtn != null)
                {
                    if (hitBtn.Kind == ButtonKind.ToggleAutoFire)
                    {
                        autoFireEnabled = !autoFireEnabled;
                        if (!autoFireEnabled && rightStickPointerId != -1)
                            UpdateRightStick(rightKnobX, rightKnobY);
                        Invalidate();
                        return true;
                    }
                    if (hitBtn.Kind == ButtonKind.CyclePadMode)
                    {
                        padMode = padMode switch
                        {
                            PadVisibilityMode.Auto => PadVisibilityMode.AlwaysOn,
                            PadVisibilityMode.AlwaysOn => PadVisibilityMode.Hidden,
                            _ => PadVisibilityMode.Auto
                        };
                        if (!ShouldShowCombatControls(s))
                            ReleaseCombatControls();
                        Invalidate();
                        return true;
                    }

                    activeButtonPointers[pointerId] = hitBtn;
                    UpdateButtonHoldState(hitBtn);
                    Invalidate();
                    return true;
                }

                // 2. Check left movement joystick
                if (showCombat && leftStickPointerId == -1 && leftTouchZone.Contains(x, y))
                {
                    leftStickPointerId = pointerId;
                    // Gentle dynamic anchor clamped near base so the stick stays comfortable
                    float maxShift = leftRadius * 0.45f;
                    float dx = Math.Clamp(x - leftBaseX, -maxShift, maxShift);
                    float dy = Math.Clamp(y - leftBaseY, -maxShift, maxShift);
                    leftAnchorX = leftBaseX + dx;
                    leftAnchorY = leftBaseY + dy;
                    UpdateLeftStick(x, y);
                    Invalidate();
                    return true;
                }

                // 3. Check right aim joystick
                if (showCombat && rightStickPointerId == -1 && rightTouchZone.Contains(x, y))
                {
                    rightStickPointerId = pointerId;
                    float maxShift = rightRadius * 0.35f;
                    float dx = Math.Clamp(x - rightBaseX, -maxShift, maxShift);
                    float dy = Math.Clamp(y - rightBaseY, -maxShift, maxShift);
                    rightAnchorX = rightBaseX + dx;
                    rightAnchorY = rightBaseY + dy;
                    UpdateRightStick(x, y);
                    Invalidate();
                    return true;
                }

                // 4. Unclaimed touch -> forward straight to the game canvas (menus, Experiment drag, direct tap)
                canvasPointers.Add(pointerId);
                input.OnCanvasPointerDown(pointerId, x * sx, y * sy);
                return true;
            }

            case MotionEventActions.Move:
            {
                bool needsRedraw = false;
                for (int i = 0; i < e.PointerCount; i++)
                {
                    int pid = e.GetPointerId(i);
                    float px = e.GetX(i);
                    float py = e.GetY(i);

                    if (pid == leftStickPointerId)
                    {
                        UpdateLeftStick(px, py);
                        needsRedraw = true;
                    }
                    else if (pid == rightStickPointerId)
                    {
                        UpdateRightStick(px, py);
                        needsRedraw = true;
                    }
                    else if (activeButtonPointers.TryGetValue(pid, out var curBtn))
                    {
                        // Keep button held with generous forgiveness radius (1.7x) so slight thumb wobble never drops hold
                        if (!curBtn.HitTest(px, py, 1.7f))
                        {
                            activeButtonPointers.Remove(pid);
                            UpdateButtonHoldState(curBtn);
                            needsRedraw = true;
                        }
                    }
                    else if (canvasPointers.Contains(pid))
                    {
                        input.OnCanvasPointerMove(pid, px * sx, py * sy);
                    }
                }
                if (needsRedraw)
                    Invalidate();
                return true;
            }

            case MotionEventActions.Up:
            case MotionEventActions.PointerUp:
            {
                float x = e.GetX(idx);
                float y = e.GetY(idx);

                if (pointerId == leftStickPointerId)
                {
                    ReleaseLeftStick();
                    Invalidate();
                    return true;
                }
                if (pointerId == rightStickPointerId)
                {
                    ReleaseRightStick();
                    Invalidate();
                    return true;
                }
                if (activeButtonPointers.Remove(pointerId, out var btn))
                {
                    UpdateButtonHoldState(btn);
                    Invalidate();
                    return true;
                }
                if (canvasPointers.Remove(pointerId))
                {
                    input.OnCanvasPointerUp(pointerId, x * sx, y * sy);
                    return true;
                }
                return true;
            }

            case MotionEventActions.Cancel:
            {
                ReleaseAllControls();
                canvasPointers.Clear();
                input.OnCanvasCancel();
                Invalidate();
                return true;
            }
        }

        return true;
    }

    private void UpdateLeftStick(float x, float y)
    {
        float dx = x - leftAnchorX;
        float dy = y - leftAnchorY;
        float dist = MathF.Sqrt(dx * dx + dy * dy);
        float maxDist = leftRadius;

        if (dist > maxDist && dist > 0.001f)
        {
            float scale = maxDist / dist;
            dx *= scale;
            dy *= scale;
        }

        leftKnobX = leftAnchorX + dx;
        leftKnobY = leftAnchorY + dy;

        float normX = maxDist > 0f ? dx / maxDist : 0f;
        bool wantLeft = normX < -MoveDeadzone;
        bool wantRight = normX > MoveDeadzone;

        if (wantLeft != leftMovingLeft)
        {
            leftMovingLeft = wantLeft;
            input.SetVirtualKey(Key.A, wantLeft);
        }
        if (wantRight != leftMovingRight)
        {
            leftMovingRight = wantRight;
            input.SetVirtualKey(Key.D, wantRight);
        }
    }

    private void ReleaseLeftStick()
    {
        leftStickPointerId = -1;
        leftAnchorX = leftKnobX = leftBaseX;
        leftAnchorY = leftKnobY = leftBaseY;
        if (leftMovingLeft)
        {
            leftMovingLeft = false;
            input.SetVirtualKey(Key.A, false);
        }
        if (leftMovingRight)
        {
            leftMovingRight = false;
            input.SetVirtualKey(Key.D, false);
        }
    }

    private void UpdateRightStick(float x, float y)
    {
        float dx = x - rightAnchorX;
        float dy = y - rightAnchorY;
        float dist = MathF.Sqrt(dx * dx + dy * dy);
        float maxDist = rightRadius;

        float mag = maxDist > 0f ? Math.Clamp(dist / maxDist, 0f, 1f) : 0f;
        if (dist > maxDist && dist > 0.001f)
        {
            float scale = maxDist / dist;
            dx *= scale;
            dy *= scale;
        }

        rightKnobX = rightAnchorX + dx;
        rightKnobY = rightAnchorY + dy;

        bool hasDir = dist > rightRadius * 0.10f;
        rightStickFiring = autoFireEnabled && mag >= AutoFireThreshold;

        if (hasDir)
            input.SetVirtualAim(new Vector2(dx, dy), mag, active: true, autoFireActive: rightStickFiring);
        else
            input.SetVirtualAim(Vector2.Zero, 0f, active: false, autoFireActive: false);
    }

    private void ReleaseRightStick()
    {
        rightStickPointerId = -1;
        rightAnchorX = rightKnobX = rightBaseX;
        rightAnchorY = rightKnobY = rightBaseY;
        rightStickFiring = false;
        input.SetVirtualAim(Vector2.Zero, 0f, active: false, autoFireActive: false);
    }

    private void ReleaseCombatControls()
    {
        ReleaseLeftStick();
        ReleaseRightStick();

        scratchPointerIds.Clear();
        foreach (var kv in activeButtonPointers)
        {
            if (kv.Value.Group is ButtonGroup.Combat or ButtonGroup.Ability1 or ButtonGroup.Ability2 or ButtonGroup.Ability3 or ButtonGroup.Ability4)
                scratchPointerIds.Add(kv.Key);
        }
        for (int i = 0; i < scratchPointerIds.Count; i++)
        {
            if (activeButtonPointers.Remove(scratchPointerIds[i], out var b))
                UpdateButtonHoldState(b);
        }
        scratchPointerIds.Clear();
    }

    private void ReleaseAllControls()
    {
        ReleaseLeftStick();
        ReleaseRightStick();

        if (activeButtonPointers.Count > 0)
        {
            scratchButtons.Clear();
            foreach (var b in activeButtonPointers.Values)
            {
                if (!scratchButtons.Contains(b))
                    scratchButtons.Add(b);
            }
            activeButtonPointers.Clear();
            for (int i = 0; i < scratchButtons.Count; i++)
                UpdateButtonHoldState(scratchButtons[i]);
            scratchButtons.Clear();
        }
    }

    private VirtualButton? FindVisibleButton(float x, float y, in MobileHudSnapshot s)
    {
        // Search in reverse so top-most / contextual buttons take priority if any touch padding overlaps
        for (int i = buttons.Count - 1; i >= 0; i--)
        {
            var b = buttons[i];
            if (IsButtonVisible(b, s) && b.HitTest(x, y, 1.12f))
                return b;
        }
        return null;
    }

    private void UpdateButtonHoldState(VirtualButton btn)
    {
        bool nowPressed = false;
        foreach (var active in activeButtonPointers.Values)
        {
            if (active == btn)
            {
                nowPressed = true;
                break;
            }
        }

        if (btn.Pressed == nowPressed)
            return;
        btn.Pressed = nowPressed;

        if (btn.Key.HasValue)
        {
            // Only release key if no other pressed button shares the same Key (e.g. R button & AB4)
            bool anyOtherHoldingKey = false;
            if (!nowPressed)
            {
                foreach (var active in activeButtonPointers.Values)
                    if (active.Key == btn.Key) { anyOtherHoldingKey = true; break; }
            }
            if (nowPressed || !anyOtherHoldingKey)
                input.SetVirtualKey(btn.Key.Value, nowPressed);
        }

        if (btn.MouseButton.HasValue)
        {
            bool anyOtherHoldingBtn = false;
            if (!nowPressed)
            {
                foreach (var active in activeButtonPointers.Values)
                    if (active.MouseButton == btn.MouseButton) { anyOtherHoldingBtn = true; break; }
            }
            if (nowPressed || !anyOtherHoldingBtn)
                input.SetVirtualMouseButton(btn.MouseButton.Value, nowPressed);
        }
    }

    private sealed class VirtualButton
    {
        public readonly string Label;
        public readonly string? SubLabel;
        public readonly ButtonKind Kind;
        public readonly ButtonGroup Group;
        public readonly Key? Key;
        public readonly MouseButton? MouseButton;
        public readonly bool IsCircle;
        public readonly bool IsPrimary;
        public readonly RectF Bounds;
        public readonly float CenterX, CenterY, Radius;
        public bool Pressed;

        private VirtualButton(
            string label, string? subLabel, ButtonKind kind, ButtonGroup group,
            Key? key, MouseButton? mouseButton, bool isCircle, bool isPrimary,
            RectF bounds, float cx, float cy, float r)
        {
            Label = label;
            SubLabel = subLabel;
            Kind = kind;
            Group = group;
            Key = key;
            MouseButton = mouseButton;
            IsCircle = isCircle;
            IsPrimary = isPrimary;
            Bounds = bounds;
            CenterX = cx;
            CenterY = cy;
            Radius = r;
        }

        public static VirtualButton CreateCircle(
            string label, string? subLabel, ButtonKind kind, ButtonGroup group,
            float cx, float cy, float r, Key? key = null, MouseButton? mouseButton = null, bool isPrimary = false)
            => new(label, subLabel, kind, group, key, mouseButton, true, isPrimary,
                new RectF(cx - r, cy - r, cx + r, cy + r), cx, cy, r);

        public static VirtualButton CreatePill(
            string label, ButtonKind kind, ButtonGroup group, RectF bounds,
            Key? key = null, MouseButton? mouseButton = null, bool isPrimary = false)
            => new(label, null, kind, group, key, mouseButton, false, isPrimary,
                bounds, bounds.CenterX(), bounds.CenterY(), MathF.Min(bounds.Width(), bounds.Height()) * 0.5f);

        public bool HitTest(float x, float y, float slopScale)
        {
            if (IsCircle)
            {
                float dx = x - CenterX;
                float dy = y - CenterY;
                float r = Radius * slopScale;
                return dx * dx + dy * dy <= r * r;
            }
            float padX = Bounds.Width() * (slopScale - 1f) * 0.5f;
            float padY = Bounds.Height() * (slopScale - 1f) * 0.5f;
            return x >= Bounds.Left - padX && x <= Bounds.Right + padX &&
                   y >= Bounds.Top - padY && y <= Bounds.Bottom + padY;
        }
    }
}
