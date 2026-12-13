using Nabu.Recorder.Core.Geometry;
using Nabu.Recorder.Core.Model;
using Nabu.Recorder.Core.Recording;
using Nabu.Recorder.Core.Settings;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Accessibility;
using Windows.Win32.UI.Input.KeyboardAndMouse;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Nabu.Recorder.Windows.Input;

/// <summary>What a global hotkey does (DSK-01).</summary>
public enum HotkeyAction
{
    StartStop = 1,
    Pause = 2,
    Screenshot = 3,
}

/// <summary>
/// DSK-01, DSK-02, DSK-05 (ADR 0068, ADR 0085): the low-level mouse and keyboard hooks, the foreground-window and
/// keyboard-focus events and the global hotkeys, on a thread of their own with a message loop. Windows waits for a
/// low-level hook before the input reaches any program, so the callbacks only put a signal on the recorder's queue
/// (<see cref="RecorderSession.Post"/>, which never waits) and return. The keyboard hook reports only chords with Ctrl,
/// Alt or Windows, and Enter, Escape and Tab (with or without Shift): it never sees text, because a key without a
/// modifier is not reported and no character is ever translated. The focus event says only that the focus moved, so
/// the recorder can read a text control the keyboard left. The hooks are installed only while a recording runs; the
/// hotkeys are registered all the time.
/// </summary>
public sealed unsafe class InputHooks : IDisposable
{
    private const uint ApplyHooks = PInvoke.WM_APP + 1;
    private const uint ApplyHotkeys = PInvoke.WM_APP + 2;

    private readonly Lock _lock = new();
    private readonly Thread _thread;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly HOOKPROC _mouseProc;
    private readonly HOOKPROC _keyboardProc;
    private readonly WINEVENTPROC _foregroundProc;
    private readonly WINEVENTPROC _focusProc;
    private Func<InputSignal, bool>? _sink;
    private Func<InputSignal, bool>? _wantedSink;
    private IReadOnlyDictionary<HotkeyAction, Hotkey> _wantedHotkeys = new Dictionary<HotkeyAction, Hotkey>();
    private uint _threadId;
    private HHOOK _mouseHook;
    private HHOOK _keyboardHook;
    private HWINEVENTHOOK _foregroundHook;
    private HWINEVENTHOOK _focusHook;
    private bool _ctrl;
    private bool _alt;
    private bool _shift;
    private bool _win;
    private bool _disposed;

    public InputHooks()
    {
        _mouseProc = MouseHook;
        _keyboardProc = KeyboardHook;
        _foregroundProc = ForegroundChanged;
        _focusProc = FocusChanged;
        _thread = new Thread(Run) { IsBackground = true, Name = "Nabu input hooks" };
        _thread.Start();
        _ready.Task.Wait();
    }

    /// <summary>Raised on the thread pool when a hotkey is pressed.</summary>
    public event EventHandler<HotkeyAction>? HotkeyPressed;

    /// <summary>Raised on the thread pool when Windows refuses a hotkey, usually because another program registered it.</summary>
    public event EventHandler<HotkeyAction>? HotkeyUnavailable;

    /// <summary>Registers the global hotkeys, replacing the ones registered before.</summary>
    public void SetHotkeys(IReadOnlyDictionary<HotkeyAction, Hotkey> hotkeys)
    {
        lock (_lock)
        {
            _wantedHotkeys = hotkeys;
        }

        PInvoke.PostThreadMessage(_threadId, ApplyHotkeys, default, default);
    }

    /// <summary>Installs the hooks and sends what they see to <paramref name="sink"/>; null removes them.</summary>
    public void Record(Func<InputSignal, bool>? sink)
    {
        lock (_lock)
        {
            _wantedSink = sink;
        }

        PInvoke.PostThreadMessage(_threadId, ApplyHooks, default, default);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        PInvoke.PostThreadMessage(_threadId, PInvoke.WM_QUIT, default, default);
        _thread.Join(TimeSpan.FromSeconds(2));
    }

    private void Run()
    {
        _threadId = PInvoke.GetCurrentThreadId();

        // The message queue exists once the thread has asked for a message; only then can other threads post to it.
        PInvoke.PeekMessage(out _, default, 0, 0, PEEK_MESSAGE_REMOVE_TYPE.PM_NOREMOVE);
        _ready.SetResult();
        try
        {
            while (PInvoke.GetMessage(out var message, default, 0, 0).Value > 0)
            {
                switch (message.message)
                {
                    case PInvoke.WM_HOTKEY:
                        var action = (HotkeyAction)(int)message.wParam.Value;
                        ThreadPool.QueueUserWorkItem(_ => HotkeyPressed?.Invoke(this, action));
                        break;
                    case ApplyHooks:
                        UpdateHooks();
                        break;
                    case ApplyHotkeys:
                        UpdateHotkeys();
                        break;
                    default:
                        PInvoke.TranslateMessage(message);
                        PInvoke.DispatchMessage(message);
                        break;
                }
            }
        }
        finally
        {
            Volatile.Write(ref _sink, null);
            RemoveHooks();
            foreach (var action in Enum.GetValues<HotkeyAction>())
            {
                PInvoke.UnregisterHotKey(default, (int)action);
            }
        }
    }

    private void UpdateHooks()
    {
        Func<InputSignal, bool>? sink;
        lock (_lock)
        {
            sink = _wantedSink;
        }

        if (sink is null)
        {
            Volatile.Write(ref _sink, null);
            RemoveHooks();
            return;
        }

        _ctrl = _alt = _shift = _win = false;
        Volatile.Write(ref _sink, sink);
        if (_mouseHook.IsNull)
        {
            var module = PInvoke.GetModuleHandle((string?)null);
            _mouseHook = PInvoke.SetWindowsHookEx(WINDOWS_HOOK_ID.WH_MOUSE_LL, _mouseProc, (HINSTANCE)module.Value, 0);
            _keyboardHook = PInvoke.SetWindowsHookEx(WINDOWS_HOOK_ID.WH_KEYBOARD_LL, _keyboardProc, (HINSTANCE)module.Value, 0);
            _foregroundHook = PInvoke.SetWinEventHook(
                PInvoke.EVENT_SYSTEM_FOREGROUND, PInvoke.EVENT_SYSTEM_FOREGROUND, default, _foregroundProc, 0, 0,
                PInvoke.WINEVENT_OUTOFCONTEXT | PInvoke.WINEVENT_SKIPOWNPROCESS);
            _focusHook = PInvoke.SetWinEventHook(
                PInvoke.EVENT_OBJECT_FOCUS, PInvoke.EVENT_OBJECT_FOCUS, default, _focusProc, 0, 0,
                PInvoke.WINEVENT_OUTOFCONTEXT | PInvoke.WINEVENT_SKIPOWNPROCESS);
        }
    }

    private void RemoveHooks()
    {
        if (!_mouseHook.IsNull)
        {
            PInvoke.UnhookWindowsHookEx(_mouseHook);
            _mouseHook = default;
        }

        if (!_keyboardHook.IsNull)
        {
            PInvoke.UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = default;
        }

        if (!_foregroundHook.IsNull)
        {
            PInvoke.UnhookWinEvent(_foregroundHook);
            _foregroundHook = default;
        }

        if (!_focusHook.IsNull)
        {
            PInvoke.UnhookWinEvent(_focusHook);
            _focusHook = default;
        }
    }

    private void UpdateHotkeys()
    {
        IReadOnlyDictionary<HotkeyAction, Hotkey> hotkeys;
        lock (_lock)
        {
            hotkeys = _wantedHotkeys;
        }

        foreach (var action in Enum.GetValues<HotkeyAction>())
        {
            PInvoke.UnregisterHotKey(default, (int)action);
        }

        foreach (var (action, hotkey) in hotkeys)
        {
            if (VirtualKeys.Code(hotkey.Key) is not { } code
                || !PInvoke.RegisterHotKey(default, (int)action, Modifiers(hotkey), (uint)code))
            {
                ThreadPool.QueueUserWorkItem(_ => HotkeyUnavailable?.Invoke(this, action));
            }
        }
    }

    private static HOT_KEY_MODIFIERS Modifiers(Hotkey hotkey)
    {
        var modifiers = HOT_KEY_MODIFIERS.MOD_NOREPEAT;
        if (hotkey.Ctrl)
        {
            modifiers |= HOT_KEY_MODIFIERS.MOD_CONTROL;
        }

        if (hotkey.Alt)
        {
            modifiers |= HOT_KEY_MODIFIERS.MOD_ALT;
        }

        if (hotkey.Shift)
        {
            modifiers |= HOT_KEY_MODIFIERS.MOD_SHIFT;
        }

        if (hotkey.Win)
        {
            modifiers |= HOT_KEY_MODIFIERS.MOD_WIN;
        }

        return modifiers;
    }

    private LRESULT MouseHook(int code, WPARAM wParam, LPARAM lParam)
    {
        if (code >= 0 && Volatile.Read(ref _sink) is { } sink)
        {
            MouseButton? button = (uint)wParam.Value switch
            {
                PInvoke.WM_LBUTTONDOWN => MouseButton.Left,
                PInvoke.WM_RBUTTONDOWN => MouseButton.Right,
                PInvoke.WM_MBUTTONDOWN => MouseButton.Middle,
                _ => null,
            };

            if (button is { } pressed)
            {
                // Per-monitor aware screen coordinates: physical pixels on the virtual screen (DSK-04).
                var point = ((MSLLHOOKSTRUCT*)lParam.Value)->pt;
                sink(new MouseSignal(DateTimeOffset.UtcNow, new PixelPoint(point.X, point.Y), pressed));
            }
        }

        return PInvoke.CallNextHookEx(default, code, wParam, lParam);
    }

    private LRESULT KeyboardHook(int code, WPARAM wParam, LPARAM lParam)
    {
        if (code >= 0 && Volatile.Read(ref _sink) is { } sink)
        {
            var message = (uint)wParam.Value;
            var down = message is PInvoke.WM_KEYDOWN or PInvoke.WM_SYSKEYDOWN;
            var key = (int)((KBDLLHOOKSTRUCT*)lParam.Value)->vkCode;
            if (VirtualKeys.IsModifier(key))
            {
                Track(key, down);
            }
            else if (down && Chord(key) is { } chord)
            {
                sink(new ShortcutSignal(DateTimeOffset.UtcNow, chord));
            }
        }

        return PInvoke.CallNextHookEx(default, code, wParam, lParam);
    }

    private void Track(int key, bool down)
    {
        switch (key)
        {
            case VirtualKeys.Control or VirtualKeys.LeftControl or VirtualKeys.RightControl:
                _ctrl = down;
                break;
            case VirtualKeys.Menu or VirtualKeys.LeftMenu or VirtualKeys.RightMenu:
                _alt = down;
                break;
            case VirtualKeys.Shift or VirtualKeys.LeftShift or VirtualKeys.RightShift:
                _shift = down;
                break;
            case VirtualKeys.LeftWindows or VirtualKeys.RightWindows:
                _win = down;
                break;
        }
    }

    /// <summary>A shortcut, or null for a key that may be text: nothing without Ctrl, Alt or Windows but Enter, Escape and Tab.</summary>
    private KeyChord? Chord(int key)
    {
        if (VirtualKeys.Name(key) is not { } name)
        {
            return null;
        }

        if (!(_ctrl || _alt || _win) && name is not ("Enter" or "Escape" or "Tab"))
        {
            return null;
        }

        return new KeyChord { Key = name, Ctrl = _ctrl, Alt = _alt, Shift = _shift, Meta = _win };
    }

    private void ForegroundChanged(HWINEVENTHOOK hook, uint @event, HWND window, int idObject, int idChild, uint eventThread, uint eventTime)
    {
        if (Volatile.Read(ref _sink) is { } sink && !window.IsNull)
        {
            sink(new ForegroundSignal(DateTimeOffset.UtcNow));
        }
    }

    /// <summary>
    /// DSK-02: the keyboard focus moved, in any program but the recorder. Out of context, so Windows calls this on this
    /// thread's message loop; the session asks UI Automation where the focus is, and folds signals that come faster
    /// than it reads them.
    /// </summary>
    private void FocusChanged(HWINEVENTHOOK hook, uint @event, HWND window, int idObject, int idChild, uint eventThread, uint eventTime)
    {
        if (Volatile.Read(ref _sink) is { } sink && !window.IsNull)
        {
            sink(new FocusSignal(DateTimeOffset.UtcNow));
        }
    }
}
