using System;
using System.Collections.Generic;
using System.Numerics;
using Android.Views;

namespace Walgelijk.Android;

/// <summary>
/// Thread-safe input bridge mapping Android touch, twin-stick virtual controls,
/// hardware keyboard, and pointer events into Walgelijk's <see cref="InputState"/>.
/// </summary>
public sealed class AndroidInputHandler
{
    private readonly object sync = new();
    private readonly AndroidWindow window;

    // Queued deltas collected on the Android UI thread and drained on the game thread each LoopCycle
    private readonly HashSet<Key> pendingKeysDown = new();
    private readonly HashSet<Key> pendingKeysUp = new();
    private readonly HashSet<Key> deferredKeysUp = new();
    private readonly HashSet<Key> heldKeys = new();

    private readonly HashSet<MouseButton> pendingButtonsDown = new();
    private readonly HashSet<MouseButton> pendingButtonsUp = new();
    private readonly HashSet<MouseButton> deferredButtonsUp = new();
    private readonly HashSet<MouseButton> heldButtons = new();

    private readonly HashSet<Key> virtualHeldKeys = new();
    private readonly HashSet<MouseButton> virtualHeldButtons = new();

    // Virtual right-stick aiming & auto-fire state
    private bool virtualAimActive;
    private Vector2 virtualAimDir = Vector2.UnitX;
    private float virtualAimMagnitude;
    private bool virtualAimFiring;
    private bool autoFireHeld;
    private bool semiAutoPulseDown;
    private long nextSemiAutoPulseMs;

    // Live game-thread state (set from AndroidWindow.BeforeInputFlush)
    private bool hasAimOrigin;
    private Vector2 aimOriginWindow;
    private bool equippedIsAutomatic;

    private Vector2 pointerPosition;
    private Vector2 lastPointerPosition;
    private float pendingScrollDelta;
    private string pendingText = string.Empty;

    private int activeCanvasPointerId = -1;

    public InputState InputState = new();

    public AndroidInputHandler(AndroidWindow window)
    {
        this.window = window;
        pointerPosition = window.Size * 0.5f;
        lastPointerPosition = pointerPosition;
        InputState.TextEntered = string.Empty;
    }

    /// <summary>
    /// Updates live gameplay context on the game thread (player aim origin in window coordinates
    /// and whether the equipped weapon supports automatic fire).
    /// </summary>
    public void UpdateGameplayContext(bool hasOrigin, Vector2 originWindowPos, bool isAutomaticFirearm)
    {
        lock (sync)
        {
            hasAimOrigin = hasOrigin;
            aimOriginWindow = originWindowPos;
            equippedIsAutomatic = isAutomaticFirearm;
        }
    }

    /// <summary>
    /// Updates the virtual right aim stick state from the touch overlay.
    /// </summary>
    public void SetVirtualAim(Vector2 direction, float magnitude, bool active, bool autoFireActive)
    {
        lock (sync)
        {
            virtualAimActive = active;
            if (active && direction.LengthSquared() > 0.0001f)
            {
                virtualAimDir = Vector2.Normalize(direction);
                virtualAimMagnitude = Math.Clamp(magnitude, 0f, 1f);
            }
            else if (!active)
            {
                virtualAimMagnitude = 0f;
            }

            bool wantFire = active && autoFireActive;
            if (wantFire && !virtualAimFiring)
            {
                // Fire immediately on entering the outer fire zone
                nextSemiAutoPulseMs = 0;
                semiAutoPulseDown = false;
            }
            else if (!wantFire && virtualAimFiring)
            {
                ReleaseAutoFireLocked();
            }
            virtualAimFiring = wantFire;
        }
    }

    /// <summary>
    /// Handles a canvas touch down for a specific pointer (used when TouchOverlayView forwards
    /// touches that did not hit any virtual control).
    /// </summary>
    public void OnCanvasPointerDown(int pointerId, float virtualX, float virtualY)
    {
        lock (sync)
        {
            if (activeCanvasPointerId == -1)
            {
                activeCanvasPointerId = pointerId;
                pointerPosition = new Vector2(virtualX, virtualY);
                PressCanvasButtonLocked(MouseButton.Left);
            }
        }
    }

    public void OnCanvasPointerMove(int pointerId, float virtualX, float virtualY)
    {
        lock (sync)
        {
            if (pointerId == activeCanvasPointerId)
                pointerPosition = new Vector2(virtualX, virtualY);
        }
    }

    public void OnCanvasPointerUp(int pointerId, float virtualX, float virtualY)
    {
        lock (sync)
        {
            if (pointerId == activeCanvasPointerId)
            {
                pointerPosition = new Vector2(virtualX, virtualY);
                activeCanvasPointerId = -1;
                ReleaseCanvasButtonLocked(MouseButton.Left);
            }
        }
    }

    public void OnCanvasCancel()
    {
        lock (sync)
        {
            if (activeCanvasPointerId != -1)
            {
                activeCanvasPointerId = -1;
                ReleaseCanvasButtonLocked(MouseButton.Left);
            }
        }
    }

    /// <summary>
    /// Fallback direct touch handler on <see cref="AndroidGameSurfaceView"/>.
    /// </summary>
    public bool OnTouchEvent(MotionEvent e, float scaleX = 1f, float scaleY = 1f)
    {
        var action = e.ActionMasked;
        int idx = e.ActionIndex;
        int pointerId = e.GetPointerId(idx);

        switch (action)
        {
            case MotionEventActions.Down:
            case MotionEventActions.PointerDown:
                OnCanvasPointerDown(pointerId, e.GetX(idx) * scaleX, e.GetY(idx) * scaleY);
                break;

            case MotionEventActions.Move:
                for (int i = 0; i < e.PointerCount; i++)
                    OnCanvasPointerMove(e.GetPointerId(i), e.GetX(i) * scaleX, e.GetY(i) * scaleY);
                break;

            case MotionEventActions.Up:
            case MotionEventActions.PointerUp:
                OnCanvasPointerUp(pointerId, e.GetX(idx) * scaleX, e.GetY(idx) * scaleY);
                break;

            case MotionEventActions.Cancel:
                OnCanvasCancel();
                break;
        }
        return true;
    }

    /// <summary>
    /// Handles hover/mouse move events (e.g. Bluetooth mouse or DeX/Chromebook).
    /// </summary>
    public bool OnGenericMotionEvent(MotionEvent e, float scaleX = 1f, float scaleY = 1f)
    {
        lock (sync)
        {
            if (e.ActionMasked == MotionEventActions.HoverMove)
            {
                pointerPosition = new Vector2(e.GetX() * scaleX, e.GetY() * scaleY);
                return true;
            }
            if (e.ActionMasked == MotionEventActions.Scroll)
            {
                pendingScrollDelta += e.GetAxisValue(Axis.Vscroll);
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Programmatically press or release a Walgelijk key (for on-screen virtual touch buttons/joysticks).
    /// Defers same-frame releases to the next frame so fast taps always register cleanly.
    /// </summary>
    public void SetVirtualKey(Key key, bool pressed)
    {
        lock (sync)
        {
            if (pressed)
            {
                deferredKeysUp.Remove(key);
                if (virtualHeldKeys.Add(key))
                    pendingKeysDown.Add(key);
            }
            else
            {
                if (virtualHeldKeys.Remove(key))
                {
                    if (pendingKeysDown.Contains(key))
                        deferredKeysUp.Add(key);
                    else
                        pendingKeysUp.Add(key);
                }
            }
        }
    }

    /// <summary>
    /// Programmatically press or release a mouse button (for virtual fire/aim/melee buttons).
    /// </summary>
    public void SetVirtualMouseButton(MouseButton button, bool pressed)
    {
        lock (sync)
        {
            if (pressed)
            {
                deferredButtonsUp.Remove(button);
                if (virtualHeldButtons.Add(button))
                    pendingButtonsDown.Add(button);
            }
            else
            {
                if (virtualHeldButtons.Remove(button))
                {
                    if (!IsButtonHeldByOtherSourceLocked(button))
                    {
                        if (pendingButtonsDown.Contains(button))
                            deferredButtonsUp.Add(button);
                        else
                            pendingButtonsUp.Add(button);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Programmatically set pointer position in virtual window coordinates.
    /// </summary>
    public void SetPointerPosition(Vector2 windowPosition)
    {
        lock (sync)
        {
            pointerPosition = windowPosition;
        }
    }

    public bool OnKeyDown(Keycode keyCode, KeyEvent? e)
    {
        Key key = MapKey(keyCode);
        lock (sync)
        {
            if (e != null)
            {
                int ch = e.UnicodeChar;
                if (ch > 0)
                    pendingText += (char)ch;
                else if (keyCode == Keycode.Del)
                    pendingText += "\b";
                else if (keyCode == Keycode.Enter || keyCode == Keycode.NumpadEnter)
                    pendingText += "\n";
                else if (keyCode == Keycode.Tab)
                    pendingText += "\t";
            }

            if (key != Key.Unknown && (e == null || e.RepeatCount == 0))
            {
                deferredKeysUp.Remove(key);
                pendingKeysDown.Add(key);
                heldKeys.Add(key);
                return true;
            }
        }
        return key != Key.Unknown;
    }

    public bool OnKeyUp(Keycode keyCode, KeyEvent? e)
    {
        Key key = MapKey(keyCode);
        if (key == Key.Unknown) return false;
        lock (sync)
        {
            heldKeys.Remove(key);
            if (pendingKeysDown.Contains(key))
                deferredKeysUp.Add(key);
            else
                pendingKeysUp.Add(key);
        }
        return true;
    }

    private void PressCanvasButtonLocked(MouseButton button)
    {
        deferredButtonsUp.Remove(button);
        if (heldButtons.Add(button))
            pendingButtonsDown.Add(button);
    }

    private void ReleaseCanvasButtonLocked(MouseButton button)
    {
        if (heldButtons.Remove(button) && !IsButtonHeldByOtherSourceLocked(button))
        {
            if (pendingButtonsDown.Contains(button))
                deferredButtonsUp.Add(button);
            else
                pendingButtonsUp.Add(button);
        }
    }

    private void ReleaseAutoFireLocked()
    {
        bool wasHeld = autoFireHeld;
        autoFireHeld = false;
        semiAutoPulseDown = false;
        if (wasHeld && !heldButtons.Contains(MouseButton.Left) && !virtualHeldButtons.Contains(MouseButton.Left))
        {
            if (pendingButtonsDown.Contains(MouseButton.Left))
                deferredButtonsUp.Add(MouseButton.Left);
            else
                pendingButtonsUp.Add(MouseButton.Left);
        }
    }

    private bool IsButtonHeldByOtherSourceLocked(MouseButton button)
    {
        if (heldButtons.Contains(button) || virtualHeldButtons.Contains(button))
            return true;
        if (button == MouseButton.Left && autoFireHeld)
            return true;
        return false;
    }

    /// <summary>
    /// Called once per frame on the game thread at the end of <see cref="AndroidWindow.LoopCycle"/>.
    /// </summary>
    public void FlushToInputState()
    {
        lock (sync)
        {
            // 1. Update virtual aim pointer every frame relative to player's live screen position
            if (virtualAimActive)
            {
                Vector2 origin = hasAimOrigin ? aimOriginWindow : window.Size * 0.5f;
                float minDist = window.Size.Y * 0.14f;
                float maxDist = window.Size.Y * 0.44f;
                float dist = minDist + (maxDist - minDist) * virtualAimMagnitude;
                Vector2 target = origin + virtualAimDir * dist;
                pointerPosition = new Vector2(
                    Math.Clamp(target.X, 0f, MathF.Max(1f, window.Size.X)),
                    Math.Clamp(target.Y, 0f, MathF.Max(1f, window.Size.Y)));
            }

            // 2. Drive aim-stick auto-fire (continuous for automatic firearms, crisp pulse for semi-auto/melee)
            if (virtualAimFiring)
            {
                if (equippedIsAutomatic)
                {
                    if (!autoFireHeld)
                    {
                        autoFireHeld = true;
                        pendingButtonsDown.Add(MouseButton.Left);
                    }
                }
                else
                {
                    long nowMs = Environment.TickCount64;
                    if (semiAutoPulseDown)
                    {
                        // Release after 1 frame so the next pulse triggers a fresh ActionPressed
                        semiAutoPulseDown = false;
                        autoFireHeld = false;
                        if (!heldButtons.Contains(MouseButton.Left) && !virtualHeldButtons.Contains(MouseButton.Left))
                            pendingButtonsUp.Add(MouseButton.Left);
                    }
                    else if (nowMs >= nextSemiAutoPulseMs)
                    {
                        semiAutoPulseDown = true;
                        autoFireHeld = true;
                        nextSemiAutoPulseMs = nowMs + 125;
                        pendingButtonsDown.Add(MouseButton.Left);
                    }
                }
            }
            else if (autoFireHeld)
            {
                ReleaseAutoFireLocked();
            }

            // 3. Populate Walgelijk InputState
            InputState.KeysDown?.Clear();
            InputState.KeysUp?.Clear();
            InputState.KeysHeld?.Clear();
            InputState.MouseButtonsDown?.Clear();
            InputState.MouseButtonsUp?.Clear();
            InputState.MouseButtonsHeld?.Clear();

            foreach (var k in pendingKeysDown)
            {
                InputState.KeysDown?.Add(k);
                InputState.KeysHeld?.Add(k);
            }
            foreach (var k in pendingKeysUp) InputState.KeysUp?.Add(k);
            foreach (var k in heldKeys) InputState.KeysHeld?.Add(k);
            foreach (var k in virtualHeldKeys) InputState.KeysHeld?.Add(k);

            foreach (var b in pendingButtonsDown)
            {
                InputState.MouseButtonsDown?.Add(b);
                InputState.MouseButtonsHeld?.Add(b);
            }
            foreach (var b in pendingButtonsUp) InputState.MouseButtonsUp?.Add(b);
            foreach (var b in heldButtons) InputState.MouseButtonsHeld?.Add(b);
            foreach (var b in virtualHeldButtons) InputState.MouseButtonsHeld?.Add(b);
            if (autoFireHeld) InputState.MouseButtonsHeld?.Add(MouseButton.Left);

            InputState.AnyKey = (InputState.KeysDown?.Count ?? 0) > 0 || (InputState.KeysHeld?.Count ?? 0) > 0;
            InputState.AnyMouseButton = (InputState.MouseButtonsDown?.Count ?? 0) > 0 || (InputState.MouseButtonsHeld?.Count ?? 0) > 0;

            InputState.WindowMouseDelta = pointerPosition - lastPointerPosition;
            InputState.WindowMousePosition = pointerPosition;
            lastPointerPosition = pointerPosition;

            Vector2 worldPos = window.WindowToWorldPoint(pointerPosition);
            InputState.WorldMouseDelta = worldPos - InputState.WorldMousePosition;
            InputState.WorldMousePosition = worldPos;

            InputState.MouseScrollDelta = pendingScrollDelta;
            InputState.TextEntered = pendingText;

            pendingKeysDown.Clear();
            pendingKeysUp.Clear();
            pendingButtonsDown.Clear();
            pendingButtonsUp.Clear();

            // Promote any deferred same-frame releases to fire cleanly on the next frame
            if (deferredKeysUp.Count > 0)
            {
                foreach (var k in deferredKeysUp)
                    if (!heldKeys.Contains(k) && !virtualHeldKeys.Contains(k))
                        pendingKeysUp.Add(k);
                deferredKeysUp.Clear();
            }
            if (deferredButtonsUp.Count > 0)
            {
                foreach (var b in deferredButtonsUp)
                    if (!IsButtonHeldByOtherSourceLocked(b))
                        pendingButtonsUp.Add(b);
                deferredButtonsUp.Clear();
            }

            pendingScrollDelta = 0f;
            pendingText = string.Empty;
        }
    }

    public void Reset()
    {
        lock (sync)
        {
            pendingKeysDown.Clear();
            pendingKeysUp.Clear();
            deferredKeysUp.Clear();
            heldKeys.Clear();
            virtualHeldKeys.Clear();
            pendingButtonsDown.Clear();
            pendingButtonsUp.Clear();
            deferredButtonsUp.Clear();
            heldButtons.Clear();
            virtualHeldButtons.Clear();
            virtualAimActive = false;
            virtualAimFiring = false;
            autoFireHeld = false;
            semiAutoPulseDown = false;
            activeCanvasPointerId = -1;
            pendingScrollDelta = 0f;
            pendingText = string.Empty;
        }
        InputState.KeysDown?.Clear();
        InputState.KeysUp?.Clear();
        InputState.KeysHeld?.Clear();
        InputState.MouseButtonsDown?.Clear();
        InputState.MouseButtonsUp?.Clear();
        InputState.MouseButtonsHeld?.Clear();
        InputState.AnyKey = false;
        InputState.AnyMouseButton = false;
        InputState.MouseScrollDelta = 0f;
        InputState.TextEntered = string.Empty;
    }

    private static Key MapKey(Keycode code) => code switch
    {
        >= Keycode.A and <= Keycode.Z => (Key)((int)Key.A + ((int)code - (int)Keycode.A)),
        >= Keycode.Num0 and <= Keycode.Num9 => (Key)((int)Key.D0 + ((int)code - (int)Keycode.Num0)),
        Keycode.Space => Key.Space,
        Keycode.Enter or Keycode.NumpadEnter => Key.Enter,
        Keycode.Escape or Keycode.Back => Key.Escape,
        Keycode.Tab => Key.Tab,
        Keycode.Del => Key.Backspace,
        Keycode.ForwardDel => Key.Delete,
        Keycode.DpadLeft => Key.Left,
        Keycode.DpadRight => Key.Right,
        Keycode.DpadUp => Key.Up,
        Keycode.DpadDown => Key.Down,
        Keycode.ShiftLeft => Key.LeftShift,
        Keycode.ShiftRight => Key.RightShift,
        Keycode.CtrlLeft => Key.LeftControl,
        Keycode.CtrlRight => Key.RightControl,
        Keycode.AltLeft => Key.LeftAlt,
        Keycode.AltRight => Key.RightAlt,
        Keycode.Grave => Key.GraveAccent,
        Keycode.Minus => Key.Minus,
        Keycode.Equals => Key.Equal,
        Keycode.Comma => Key.Comma,
        Keycode.Period => Key.Period,
        Keycode.Slash => Key.Slash,
        Keycode.Semicolon => Key.Semicolon,
        Keycode.Apostrophe => Key.Apostrophe,
        Keycode.LeftBracket => Key.LeftBracket,
        Keycode.RightBracket => Key.RightBracket,
        Keycode.Backslash => Key.Backslash,
        >= Keycode.F1 and <= Keycode.F12 => (Key)((int)Key.F1 + ((int)code - (int)Keycode.F1)),
        _ => Key.Unknown
    };
}
