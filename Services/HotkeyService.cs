using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;

namespace Ant.MobileCamera.Receiver.Services;

/// <summary>
/// Registers global hotkeys so the capture can be saved without focusing the
/// receiver window. Hotkeys are registered with the native Win32 API because
/// WPF only offers local input routing.
/// </summary>
public sealed class HotkeyService : IDisposable
{
    private const int WM_HOTKEY = 0x0312;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_SHIFT = 0x0004;
    private const uint MOD_WIN = 0x0008;
    private const uint MOD_NOREPEAT = 0x4000;

    private readonly HwndSource _source;
    private readonly Dictionary<int, Action> _actions = new();
    private readonly Dictionary<string, int> _registered = new(StringComparer.OrdinalIgnoreCase);
    private int _nextId = 0x1000;
    private bool _disposed;

    public HotkeyService()
    {
        var parameters = new HwndSourceParameters("AntCameraHotkey")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0,
        };
        _source = new HwndSource(parameters);
        _source.AddHook(WndProc);
    }

    public void Register(string gesture, Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (string.IsNullOrWhiteSpace(gesture)) return;
        if (_registered.ContainsKey(gesture)) return;
        if (!TryParse(gesture, out var modifiers, out var key))
        {
            throw new FormatException($"无法识别的快捷键：{gesture}");
        }

        var id = _nextId++;
        if (!RegisterHotKey(_source.Handle, id, modifiers | MOD_NOREPEAT, (uint)KeyInterop.VirtualKeyFromKey(key)))
        {
            throw new InvalidOperationException($"快捷键注册失败（可能已被占用）：{gesture}");
        }

        _registered[gesture] = id;
        _actions[id] = action;
    }

    public void UnregisterAll()
    {
        foreach (var id in _registered.Values) UnregisterHotKey(_source.Handle, id);
        _registered.Clear();
        _actions.Clear();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && _actions.TryGetValue((int)wParam, out var action))
        {
            handled = true;
            action();
        }
        return IntPtr.Zero;
    }

    public static bool TryParse(string gesture, out uint modifiers, out Key key)
    {
        modifiers = 0;
        key = Key.None;
        var parts = gesture.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var part in parts)
        {
            switch (part.ToLowerInvariant())
            {
                case "ctrl":
                case "control":
                    modifiers |= MOD_CONTROL;
                    break;
                case "alt":
                    modifiers |= MOD_ALT;
                    break;
                case "shift":
                    modifiers |= MOD_SHIFT;
                    break;
                case "win":
                case "windows":
                    modifiers |= MOD_WIN;
                    break;
                default:
                    if (!Enum.TryParse(part, ignoreCase: true, out key)) return false;
                    break;
            }
        }

        if (key == Key.None) return false;
        if (key == Key.System || key == Key.None) return false;
        if (key == Key.LeftCtrl || key == Key.RightCtrl || key == Key.LeftAlt || key == Key.RightAlt ||
            key == Key.LeftShift || key == Key.RightShift || key == Key.LWin || key == Key.RWin)
            return false;
        return modifiers != 0;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(nint hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(nint hWnd, int id);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        UnregisterAll();
        _source.RemoveHook(WndProc);
        _source.Dispose();
    }
}
