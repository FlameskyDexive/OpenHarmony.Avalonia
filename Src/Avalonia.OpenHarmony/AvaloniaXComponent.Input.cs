// Mouse, wheel, hover and the hardware keyboard: what ArkUI hands the XComponent, as Avalonia input events.
// Touch came first (a click used to arrive as a touch); with the mouse callback registered, the system stops
// turning mouse clicks into touches and reports them here.

using Avalonia;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Platform.Storage;

using OpenHarmony.NDK.Bindings.Native;

namespace Avalonia.OpenHarmony;

public partial class AvaloniaXComponent<TApp>
{
    /// <summary>
    /// One notch of the mouse wheel, in ArkUI's axis value: the wheel reports degrees, 15 per scroll step.
    /// </summary>
    private const double WheelNotch = 15.0;

    /// <summary>
    /// One notch as scrolled on a touchpad, which reports pixels: an estimate (a three-line step is about 60 px);
    /// unverified, the emulator has no touchpad.
    /// </summary>
    private const double TouchpadNotch = 60.0;

    /// <summary>The mouse buttons that are down, as modifier flags: a move or a key event carries them.</summary>
    private RawInputModifiers _mouseButtons;

    /// <summary>The modifier keys that are down, as modifier flags: a key, mouse or wheel event carries them.</summary>
    private RawInputModifiers _keyModifiers;

    /// <summary>Caps Lock is on: it flips the case of the letters typed, as it does everywhere.</summary>
    private bool _capsLock;

    /// <summary>Where the pointer last was, in component pixels: a wheel event carries no position of its own.</summary>
    private Point _lastPointer;

    private bool HasTarget => TopLevelImpl is { Input: not null, InputRoot: not null };

    private Point PointerPosition => _lastPointer / TopLevelImpl!.RenderScaling;

    private static ulong Milliseconds(long nanoseconds) => (ulong)(nanoseconds / 1_000_000);

    private static RawInputModifiers ButtonFlag(OH_NativeXComponent_MouseEventButton button) => button switch
    {
        OH_NativeXComponent_MouseEventButton.OH_NATIVEXCOMPONENT_LEFT_BUTTON => RawInputModifiers.LeftMouseButton,
        OH_NativeXComponent_MouseEventButton.OH_NATIVEXCOMPONENT_RIGHT_BUTTON => RawInputModifiers.RightMouseButton,
        OH_NativeXComponent_MouseEventButton.OH_NATIVEXCOMPONENT_MIDDLE_BUTTON => RawInputModifiers.MiddleMouseButton,
        _ => RawInputModifiers.None
    };

    /// <summary>A mouse button pressed or released over the view, or the mouse moving over it.</summary>
    public unsafe void DispatchMouseEvent()
    {
        if (!HasTarget)
            return;

        OH_NativeXComponent_MouseEvent mouseEvent = default;
        if (Ace.OH_NativeXComponent_GetMouseEvent((OH_NativeXComponent*)XComponentHandle, (void*)WindowHandle,
                &mouseEvent) != 0)
            return;

        _lastPointer = new Point(mouseEvent.x, mouseEvent.y);
        var button = ButtonFlag(mouseEvent.button);
        var position = PointerPosition;
        var timestamp = Milliseconds(mouseEvent.timestamp);
        var root = TopLevelImpl!.InputRoot!;
        var input = TopLevelImpl.Input!;

        switch (mouseEvent.action)
        {
            case OH_NativeXComponent_MouseEventAction.OH_NATIVEXCOMPONENT_MOUSE_PRESS:
                _mouseButtons |= button;
                input(new RawPointerEventArgs(_mouseDevice, timestamp, root, DownType(mouseEvent.button), position, _mouseButtons | _keyModifiers));
                break;

            case OH_NativeXComponent_MouseEventAction.OH_NATIVEXCOMPONENT_MOUSE_RELEASE:
                // The event still counts as held while it is released, as on the other platforms.
                input(new RawPointerEventArgs(_mouseDevice, timestamp, root, UpType(mouseEvent.button), position, _mouseButtons | _keyModifiers));
                _mouseButtons &= ~button;
                break;

            default:
                input(new RawPointerEventArgs(_mouseDevice, timestamp, root, RawPointerEventType.Move, position, _mouseButtons | _keyModifiers));
                break;
        }
    }

    private static RawPointerEventType DownType(OH_NativeXComponent_MouseEventButton button) => button switch
    {
        OH_NativeXComponent_MouseEventButton.OH_NATIVEXCOMPONENT_LEFT_BUTTON => RawPointerEventType.LeftButtonDown,
        OH_NativeXComponent_MouseEventButton.OH_NATIVEXCOMPONENT_RIGHT_BUTTON => RawPointerEventType.RightButtonDown,
        _ => RawPointerEventType.MiddleButtonDown
    };

    private static RawPointerEventType UpType(OH_NativeXComponent_MouseEventButton button) => button switch
    {
        OH_NativeXComponent_MouseEventButton.OH_NATIVEXCOMPONENT_LEFT_BUTTON => RawPointerEventType.LeftButtonUp,
        OH_NativeXComponent_MouseEventButton.OH_NATIVEXCOMPONENT_RIGHT_BUTTON => RawPointerEventType.RightButtonUp,
        _ => RawPointerEventType.MiddleButtonUp
    };

    /// <summary>The mouse entering or leaving the view (no buttons involved): what makes controls show that the pointer is over them.</summary>
    public void DispatchHoverEvent(bool hovering)
    {
        if (!HasTarget)
            return;

        var root = TopLevelImpl!.InputRoot!;
        var input = TopLevelImpl.Input!;
        if (hovering)
            input(new RawPointerEventArgs(_mouseDevice, 0, root, RawPointerEventType.Move, PointerPosition, _mouseButtons | _keyModifiers));
        else
            input(new RawPointerEventArgs(_mouseDevice, 0, root, RawPointerEventType.LeaveWindow, PointerPosition, _mouseButtons | _keyModifiers));
    }

    /// <summary>The mouse wheel and the touchpad's scroll, which ArkUI reports as axis events.</summary>
    public unsafe void DispatchAxisEvent(ArkUI_UIInputEvent* @event)
    {
        if (@event is null || !HasTarget)
            return;

        var vertical = ArkUI.OH_ArkUI_AxisEvent_GetVerticalAxisValue(@event);
        var horizontal = ArkUI.OH_ArkUI_AxisEvent_GetHorizontalAxisValue(@event);

        // One notch is 1 to Avalonia, and scrolling up and to the left is positive; ArkUI's values are positive the
        // other way round (the wheel scrolling back, a finger swiping up).
        var unit = ArkUI.OH_ArkUI_UIInputEvent_GetSourceType(@event) == (int)OH_NativeXComponent_EventSourceType.OH_NATIVEXCOMPONENT_SOURCE_TYPE_TOUCHPAD
            ? TouchpadNotch
            : WheelNotch;
        var delta = new Vector(-horizontal, -vertical) / unit;
        TopLevelImpl!.Input!(new RawMouseWheelEventArgs(_mouseDevice, 0, TopLevelImpl.InputRoot!, PointerPosition, delta,
            _mouseButtons | _keyModifiers));
    }

    /// <summary>A hardware key pressed or released while the view has the focus.</summary>
    public unsafe void DispatchKeyEvent()
    {
        if (!HasTarget)
            return;

        OH_NativeXComponent_KeyEvent* keyEvent = null;
        if (Ace.OH_NativeXComponent_GetKeyEvent((OH_NativeXComponent*)XComponentHandle, &keyEvent) != 0 || keyEvent is null)
            return;

        OH_NativeXComponent_KeyAction action = default;
        OH_NativeXComponent_KeyCode code = default;
        if (Ace.OH_NativeXComponent_GetKeyEventAction(keyEvent, &action) != 0
            || Ace.OH_NativeXComponent_GetKeyEventCode(keyEvent, &code) != 0)
            return;
        long timestamp = 0;
        Ace.OH_NativeXComponent_GetKeyEventTimestamp(keyEvent, &timestamp);

        var key = ToKey(code);
        if (key is Key.None)
            return;

        var down = action == OH_NativeXComponent_KeyAction.OH_NATIVEXCOMPONENT_KEY_ACTION_DOWN;
        var modifier = ModifierFlag(key);
        TopLevelImpl!.Input!(new RawKeyEventArgs(OpenHarmonyKeyboardDevice.Instance, Milliseconds(timestamp), TopLevelImpl.InputRoot!,
            down ? RawKeyEventType.KeyDown : RawKeyEventType.KeyUp, key, _keyModifiers | _mouseButtons, PhysicalKey.None, null));

        // After the event, so that the Ctrl key's own press isn't already "with Ctrl".
        if (modifier != RawInputModifiers.None)
            _keyModifiers = down ? _keyModifiers | modifier : _keyModifiers & ~modifier;
        if (down && key == Key.CapsLock)
            _capsLock = !_capsLock;

        // The character of the key. The key event carries none and the input method only commits what it composes,
        // so a key that simply is a character is typed here: from the US layout, with Shift and Caps Lock, when no
        // command key is held and the input method isn't composing. Enter and Tab are left to the key event.
        var command = RawInputModifiers.Control | RawInputModifiers.Meta | RawInputModifiers.Alt;
        if (down && (_keyModifiers & command) == 0 && !OpenHarmonyInputMethod.IsComposing
            && ToCharacter(code, (_keyModifiers & RawInputModifiers.Shift) != 0, _capsLock) is { } character)
            TopLevelImpl.Input!(new RawTextInputEventArgs(OpenHarmonyKeyboardDevice.Instance, Milliseconds(timestamp), TopLevelImpl.InputRoot!, character));
    }

    /// <summary>The character a key types on the US layout, or null for a key that types none.</summary>
    private static string? ToCharacter(OH_NativeXComponent_KeyCode code, bool shift, bool capsLock)
    {
        if (code is >= OH_NativeXComponent_KeyCode.KEY_A and <= OH_NativeXComponent_KeyCode.KEY_Z)
        {
            var letter = (char)('A' + (int)code - (int)OH_NativeXComponent_KeyCode.KEY_A);
            return ((shift ^ capsLock) ? letter : char.ToLowerInvariant(letter)).ToString();
        }
        if (code is >= OH_NativeXComponent_KeyCode.KEY_0 and <= OH_NativeXComponent_KeyCode.KEY_9)
            return (shift ? ")!@#$%^&*(" : "0123456789")[(int)code - (int)OH_NativeXComponent_KeyCode.KEY_0].ToString();
        if (code is >= OH_NativeXComponent_KeyCode.KEY_NUMPAD_0 and <= OH_NativeXComponent_KeyCode.KEY_NUMPAD_9)
            return ((char)('0' + (int)code - (int)OH_NativeXComponent_KeyCode.KEY_NUMPAD_0)).ToString();

        return code switch
        {
            OH_NativeXComponent_KeyCode.KEY_GRAVE => shift ? "~" : "`",
            OH_NativeXComponent_KeyCode.KEY_MINUS => shift ? "_" : "-",
            OH_NativeXComponent_KeyCode.KEY_EQUALS => shift ? "+" : "=",
            OH_NativeXComponent_KeyCode.KEY_LEFT_BRACKET => shift ? "{" : "[",
            OH_NativeXComponent_KeyCode.KEY_RIGHT_BRACKET => shift ? "}" : "]",
            OH_NativeXComponent_KeyCode.KEY_BACKSLASH => shift ? "|" : "\\",
            OH_NativeXComponent_KeyCode.KEY_SEMICOLON => shift ? ":" : ";",
            OH_NativeXComponent_KeyCode.KEY_APOSTROPHE => shift ? "\"" : "'",
            OH_NativeXComponent_KeyCode.KEY_SLASH => shift ? "?" : "/",
            OH_NativeXComponent_KeyCode.KEY_COMMA => shift ? "<" : ",",
            OH_NativeXComponent_KeyCode.KEY_PERIOD => shift ? ">" : ".",
            OH_NativeXComponent_KeyCode.KEY_SPACE => " ",
            OH_NativeXComponent_KeyCode.KEY_NUMPAD_DIVIDE => "/",
            OH_NativeXComponent_KeyCode.KEY_NUMPAD_MULTIPLY => "*",
            OH_NativeXComponent_KeyCode.KEY_NUMPAD_SUBTRACT => "-",
            OH_NativeXComponent_KeyCode.KEY_NUMPAD_ADD => "+",
            OH_NativeXComponent_KeyCode.KEY_NUMPAD_DOT => ".",
            OH_NativeXComponent_KeyCode.KEY_AT => "@",
            OH_NativeXComponent_KeyCode.KEY_PLUS => "+",
            OH_NativeXComponent_KeyCode.KEY_STAR => "*",
            OH_NativeXComponent_KeyCode.KEY_POUND => "#",
            OH_NativeXComponent_KeyCode.KEY_QUESTION => "?",
            _ => null
        };
    }

    private static RawInputModifiers ModifierFlag(Key key) => key switch
    {
        Key.LeftCtrl or Key.RightCtrl => RawInputModifiers.Control,
        Key.LeftShift or Key.RightShift => RawInputModifiers.Shift,
        Key.LeftAlt or Key.RightAlt => RawInputModifiers.Alt,
        Key.LWin or Key.RWin => RawInputModifiers.Meta,
        _ => RawInputModifiers.None
    };

    /// <summary>
    /// A drag over the view: entered, moved, left or dropped. The app's ArkTS side reports it from the XComponent's
    /// drag events; <paramref name="paths"/> are files (or folders) as paths in the app's sandbox, which the ArkTS
    /// side copies there from what the other app offers, and <paramref name="text"/> what a drop of text brought.
    /// <paramref name="position"/> is where it happened, in vp relative to the view, which are Avalonia's units.
    /// </summary>
    public void DispatchDragEvent(RawDragEventType type, Point position, IReadOnlyList<string> paths, string? text)
    {
        if (!HasTarget)
            return;

        var data = new DataTransfer();
        foreach (var path in paths)
            data.Add(DataTransferItem.CreateFile(new LocalItem(path)));
        if (text is not null)
            data.Add(DataTransferItem.CreateText(text));

        TopLevelImpl!.Input!(new RawDragEvent(DragDropDevice.Instance, type, TopLevelImpl.InputRoot!, position, data,
            DragDropEffects.Copy, _keyModifiers | _mouseButtons));
    }

    /// <summary>A file or folder of the app's sandbox by its path: what a drop offers as a file.</summary>
    private sealed class LocalItem(string path) : IStorageItem
    {
        public string Name => System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(path));

        public Uri Path => new Uri(System.IO.Path.GetFullPath(path));

        public bool CanBookmark => false;

        public Task<StorageItemProperties> GetBasicPropertiesAsync()
        {
            var info = new FileInfo(path);
            var size = info.Exists ? info.Length : 0;
            return Task.FromResult(new StorageItemProperties((ulong)size, info.LastWriteTimeUtc));
        }

        public Task<string?> SaveBookmarkAsync() => Task.FromResult<string?>(null);

        public Task<IStorageFolder?> GetParentAsync() => Task.FromResult<IStorageFolder?>(null);

        public Task DeleteAsync() => Task.CompletedTask;

        public Task<IStorageItem?> MoveAsync(IStorageFolder destination) => throw new NotSupportedException();

        public void Dispose()
        {
        }
    }

    /// <summary>The view got or lost the keyboard focus: what is held is forgotten, since a release may never arrive.</summary>
    public void FocusChanged(bool focused)
    {
        if (focused)
            return;

        _mouseButtons = RawInputModifiers.None;
        _keyModifiers = RawInputModifiers.None;
        OpenHarmonyInputMethod.IsComposing = false;
        TopLevelImpl?.LostFocus?.Invoke();
    }

    /// <summary>
    /// ArkUI's key codes (the Linux codes Android also uses: letters from 2017, digits from 2000) as Avalonia's
    /// keys. What has no counterpart is <see cref="Key.None"/> and is not reported.
    /// </summary>
    private static Key ToKey(OH_NativeXComponent_KeyCode code)
    {
        if (code is >= OH_NativeXComponent_KeyCode.KEY_A and <= OH_NativeXComponent_KeyCode.KEY_Z)
            return Key.A + (int)code - (int)OH_NativeXComponent_KeyCode.KEY_A;
        if (code is >= OH_NativeXComponent_KeyCode.KEY_0 and <= OH_NativeXComponent_KeyCode.KEY_9)
            return Key.D0 + (int)code - (int)OH_NativeXComponent_KeyCode.KEY_0;
        if (code is >= OH_NativeXComponent_KeyCode.KEY_F1 and <= OH_NativeXComponent_KeyCode.KEY_F12)
            return Key.F1 + (int)code - (int)OH_NativeXComponent_KeyCode.KEY_F1;
        if (code is >= OH_NativeXComponent_KeyCode.KEY_NUMPAD_0 and <= OH_NativeXComponent_KeyCode.KEY_NUMPAD_9)
            return Key.NumPad0 + (int)code - (int)OH_NativeXComponent_KeyCode.KEY_NUMPAD_0;

        return code switch
        {
            OH_NativeXComponent_KeyCode.KEY_DPAD_UP => Key.Up,
            OH_NativeXComponent_KeyCode.KEY_DPAD_DOWN => Key.Down,
            OH_NativeXComponent_KeyCode.KEY_DPAD_LEFT => Key.Left,
            OH_NativeXComponent_KeyCode.KEY_DPAD_RIGHT => Key.Right,
            OH_NativeXComponent_KeyCode.KEY_DPAD_CENTER => Key.Enter,
            OH_NativeXComponent_KeyCode.KEY_COMMA => Key.OemComma,
            OH_NativeXComponent_KeyCode.KEY_PERIOD => Key.OemPeriod,
            OH_NativeXComponent_KeyCode.KEY_ALT_LEFT => Key.LeftAlt,
            OH_NativeXComponent_KeyCode.KEY_ALT_RIGHT => Key.RightAlt,
            OH_NativeXComponent_KeyCode.KEY_SHIFT_LEFT => Key.LeftShift,
            OH_NativeXComponent_KeyCode.KEY_SHIFT_RIGHT => Key.RightShift,
            OH_NativeXComponent_KeyCode.KEY_TAB => Key.Tab,
            OH_NativeXComponent_KeyCode.KEY_SPACE => Key.Space,
            OH_NativeXComponent_KeyCode.KEY_ENTER => Key.Enter,
            OH_NativeXComponent_KeyCode.KEY_DEL => Key.Back,
            OH_NativeXComponent_KeyCode.KEY_GRAVE => Key.OemTilde,
            OH_NativeXComponent_KeyCode.KEY_MINUS => Key.OemMinus,
            OH_NativeXComponent_KeyCode.KEY_EQUALS => Key.OemPlus,
            OH_NativeXComponent_KeyCode.KEY_LEFT_BRACKET => Key.OemOpenBrackets,
            OH_NativeXComponent_KeyCode.KEY_RIGHT_BRACKET => Key.OemCloseBrackets,
            OH_NativeXComponent_KeyCode.KEY_BACKSLASH => Key.OemBackslash,
            OH_NativeXComponent_KeyCode.KEY_SEMICOLON => Key.OemSemicolon,
            OH_NativeXComponent_KeyCode.KEY_APOSTROPHE => Key.OemQuotes,
            OH_NativeXComponent_KeyCode.KEY_SLASH => Key.OemQuestion,
            OH_NativeXComponent_KeyCode.KEY_MENU => Key.Apps,
            OH_NativeXComponent_KeyCode.KEY_PAGE_UP => Key.PageUp,
            OH_NativeXComponent_KeyCode.KEY_PAGE_DOWN => Key.PageDown,
            OH_NativeXComponent_KeyCode.KEY_ESCAPE => Key.Escape,
            OH_NativeXComponent_KeyCode.KEY_FORWARD_DEL => Key.Delete,
            OH_NativeXComponent_KeyCode.KEY_CTRL_LEFT => Key.LeftCtrl,
            OH_NativeXComponent_KeyCode.KEY_CTRL_RIGHT => Key.RightCtrl,
            OH_NativeXComponent_KeyCode.KEY_CAPS_LOCK => Key.CapsLock,
            OH_NativeXComponent_KeyCode.KEY_SCROLL_LOCK => Key.Scroll,
            OH_NativeXComponent_KeyCode.KEY_META_LEFT => Key.LWin,
            OH_NativeXComponent_KeyCode.KEY_META_RIGHT => Key.RWin,
            OH_NativeXComponent_KeyCode.KEY_BREAK => Key.Pause,
            OH_NativeXComponent_KeyCode.KEY_MOVE_HOME => Key.Home,
            OH_NativeXComponent_KeyCode.KEY_MOVE_END => Key.End,
            OH_NativeXComponent_KeyCode.KEY_INSERT => Key.Insert,
            OH_NativeXComponent_KeyCode.KEY_NUM_LOCK => Key.NumLock,
            OH_NativeXComponent_KeyCode.KEY_NUMPAD_DIVIDE => Key.Divide,
            OH_NativeXComponent_KeyCode.KEY_NUMPAD_MULTIPLY => Key.Multiply,
            OH_NativeXComponent_KeyCode.KEY_NUMPAD_SUBTRACT => Key.Subtract,
            OH_NativeXComponent_KeyCode.KEY_NUMPAD_ADD => Key.Add,
            OH_NativeXComponent_KeyCode.KEY_NUMPAD_DOT => Key.Decimal,
            OH_NativeXComponent_KeyCode.KEY_NUMPAD_ENTER => Key.Enter,
            _ => Key.None
        };
    }
}

