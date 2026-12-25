using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using SoundRoute.Models;

namespace SoundRoute.Services;

public enum HotkeyAction
{
    SwitchPlayback = 9001,
    SwitchRecording = 9002,
    ToggleMicMute = 9003
}

/// <summary>
/// Registers global Windows hotkeys via Win32 RegisterHotKey on a WPF Window handle.
/// Reports parsing or collision errors cleanly without crashing the application.
/// </summary>
public sealed class GlobalHotkeyService : IDisposable
{
    private const int WmHotKey = 0x0312;

    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;
    private const uint ModWin = 0x0008;
    private const uint ModNoRepeat = 0x4000;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private readonly LocalLogger _logger;
    private readonly List<int> _registeredIds = new();
    private HwndSource? _hwndSource;
    private IntPtr _hwnd;
    private bool _disposed;

    public event EventHandler<HotkeyAction>? HotkeyPressed;

    public GlobalHotkeyService(LocalLogger logger)
    {
        _logger = logger;
    }

    public IReadOnlyList<string> Register(Window window, HotkeyConfig config)
    {
        var errors = new List<string>();
        UnregisterAll();

        if (!config.Enabled)
        {
            _logger.Info("Global hotkeys disabled by config.");
            return errors;
        }

        var helper = new WindowInteropHelper(window);
        _hwnd = helper.EnsureHandle();
        if (_hwnd == IntPtr.Zero)
        {
            var msg = "ホットキー登録用のウィンドウハンドルを取得できませんでした。";
            _logger.Warn(msg);
            errors.Add(msg);
            return errors;
        }

        if (_hwndSource == null)
        {
            _hwndSource = HwndSource.FromHwnd(_hwnd);
            _hwndSource?.AddHook(WndProc);
        }

        TryRegisterOne(HotkeyAction.SwitchPlayback, config.SwitchPlayback, "出力切替", errors);
        TryRegisterOne(HotkeyAction.SwitchRecording, config.SwitchRecording, "マイク切替", errors);
        TryRegisterOne(HotkeyAction.ToggleMicMute, config.ToggleMicMute, "マイクミュート", errors);

        return errors;
    }

    private void TryRegisterOne(HotkeyAction action, string? gestureText, string label, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(gestureText))
            return;

        if (!TryParseGesture(gestureText, out var modifiers, out var vk, out var parseError))
        {
            var msg = $"ホットキー「{label}」({gestureText}) の解析に失敗: {parseError}";
            _logger.Warn(msg);
            errors.Add(msg);
            return;
        }

        var id = (int)action;
        if (!RegisterHotKey(_hwnd, id, modifiers | ModNoRepeat, vk))
        {
            var errCode = Marshal.GetLastWin32Error();
            var msg = $"ホットキー「{label}」({gestureText}) の登録に失敗 (Win32 error {errCode})。他アプリと競合している可能性があります。";
            _logger.Warn(msg);
            errors.Add(msg);
            return;
        }

        _registeredIds.Add(id);
        _logger.Info($"Registered global hotkey '{label}': {gestureText}");
    }

    public void UnregisterAll()
    {
        if (_hwnd == IntPtr.Zero)
        {
            _registeredIds.Clear();
            return;
        }

        foreach (var id in _registeredIds)
        {
            try
            {
                UnregisterHotKey(_hwnd, id);
            }
            catch
            {
                // Ignore during shutdown.
            }
        }
        _registeredIds.Clear();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotKey)
        {
            var id = wParam.ToInt32();
            if (Enum.IsDefined(typeof(HotkeyAction), id))
            {
                HotkeyPressed?.Invoke(this, (HotkeyAction)id);
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    public static bool TryParseGesture(string gestureText, out uint modifiers, out uint virtualKey, out string? error)
    {
        modifiers = 0;
        virtualKey = 0;
        error = null;

        var parts = gestureText.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            error = "空のキー指定です";
            return false;
        }

        string? keyToken = null;
        foreach (var part in parts)
        {
            switch (part.ToUpperInvariant())
            {
                case "CTRL":
                case "CONTROL":
                    modifiers |= ModControl;
                    break;
                case "ALT":
                    modifiers |= ModAlt;
                    break;
                case "SHIFT":
                    modifiers |= ModShift;
                    break;
                case "WIN":
                case "WINDOWS":
                    modifiers |= ModWin;
                    break;
                default:
                    keyToken = part;
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(keyToken))
        {
            error = "メインキーが指定されていません";
            return false;
        }

        if (Enum.TryParse<Key>(keyToken, true, out var wpfKey) && wpfKey != Key.None)
        {
            virtualKey = (uint)KeyInterop.VirtualKeyFromKey(wpfKey);
            if (virtualKey != 0) return true;
        }

        if (keyToken.Length == 1 && char.IsAsciiDigit(keyToken[0]))
        {
            virtualKey = keyToken[0];
            return true;
        }

        if (keyToken.Length == 1 && char.IsAsciiLetter(keyToken[0]))
        {
            virtualKey = char.ToUpperInvariant(keyToken[0]);
            return true;
        }

        error = $"未対応のキー名: {keyToken}";
        return false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        UnregisterAll();
        if (_hwndSource != null)
        {
            _hwndSource.RemoveHook(WndProc);
            _hwndSource = null;
        }
    }
}
