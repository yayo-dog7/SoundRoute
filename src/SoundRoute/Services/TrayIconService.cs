using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace SoundRoute.Services;

/// <summary>
/// Manages Windows notification-area (system tray) icon and context menu.
/// Uses WinForms NotifyIcon to avoid extra third-party dependencies.
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly Icon _generatedIcon;
    private bool _disposed;
    private long _lastLeftClickTick;

    public event EventHandler? RestoreRequested;
    /// <summary>Phase 5.22: left-click toggles the EarTrumpet-style
    /// quick popup (output switch + app volume).</summary>
    public event EventHandler? PopupRequested;
    public event EventHandler? SwitchPlaybackRequested;
    public event EventHandler? SwitchRecordingRequested;
    public event EventHandler? ToggleMicMuteRequested;
    public event EventHandler? ExitRequested;

    public TrayIconService()
    {
        _generatedIcon = CreateTrayIcon();
        _notifyIcon = new NotifyIcon
        {
            Icon = _generatedIcon,
            Text = "SoundRoute — Audio Routing Manager",
            Visible = true,
            ContextMenuStrip = BuildContextMenu()
        };

        // Single left-click = quick popup, like EarTrumpet.
        // Double-click = restore/open the main window. The first
        // click may briefly toggle the popup; RestoreFromTray hides
        // it again, so the final state is just the main window.
        //
        // Double-click is detected manually from MouseClick timing:
        // NotifyIcon.MouseDoubleClick does not fire reliably for
        // tray icons (v1.0.5 relied on it and double-clicking did
        // nothing but toggle the popup twice). The MouseDoubleClick
        // handler stays as a backup; RestoreRequested is idempotent.
        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button != MouseButtons.Left)
                return;
            var now = Environment.TickCount64;
            if (_lastLeftClickTick != 0 &&
                now - _lastLeftClickTick <= SystemInformation.DoubleClickTime)
            {
                _lastLeftClickTick = 0;
                RestoreRequested?.Invoke(this, EventArgs.Empty);
            }
            else
            {
                _lastLeftClickTick = now;
                PopupRequested?.Invoke(this, EventArgs.Empty);
            }
        };
        _notifyIcon.MouseDoubleClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
                RestoreRequested?.Invoke(this, EventArgs.Empty);
        };
    }

    public void UpdateTooltip(string text)
    {
        if (_disposed) return;
        // WinForms NotifyIcon.Text limit is 63 characters on older APIs.
        _notifyIcon.Text = text.Length > 63 ? text[..63] : text;
    }

    public void ShowBalloonTip(string title, string message, ToolTipIcon icon = ToolTipIcon.Info)
    {
        if (_disposed) return;
        try
        {
            _notifyIcon.ShowBalloonTip(2500, title, message, icon);
        }
        catch
        {
            // Notifications are best-effort.
        }
    }

    private ContextMenuStrip BuildContextMenu()
    {
        var menu = new ContextMenuStrip();

        var openItem = new ToolStripMenuItem("開く")
        {
            Font = new Font(menu.Font, FontStyle.Bold)
        };
        openItem.Click += (_, _) => RestoreRequested?.Invoke(this, EventArgs.Empty);
        menu.Items.Add(openItem);

        var popupItem = new ToolStripMenuItem("クイック音量");
        popupItem.Click += (_, _) => PopupRequested?.Invoke(this, EventArgs.Empty);
        menu.Items.Add(popupItem);

        menu.Items.Add(new ToolStripSeparator());

        var playbackItem = new ToolStripMenuItem("再生デバイス切替");
        playbackItem.Click += (_, _) => SwitchPlaybackRequested?.Invoke(this, EventArgs.Empty);
        menu.Items.Add(playbackItem);

        var recordingItem = new ToolStripMenuItem("録音デバイス切替");
        recordingItem.Click += (_, _) => SwitchRecordingRequested?.Invoke(this, EventArgs.Empty);
        menu.Items.Add(recordingItem);

        var muteItem = new ToolStripMenuItem("マイクミュート切替");
        muteItem.Click += (_, _) => ToggleMicMuteRequested?.Invoke(this, EventArgs.Empty);
        menu.Items.Add(muteItem);

        menu.Items.Add(new ToolStripSeparator());

        var exitItem = new ToolStripMenuItem("終了");
        exitItem.Click += (_, _) => ExitRequested?.Invoke(this, EventArgs.Empty);
        menu.Items.Add(exitItem);

        return menu;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private static Icon CreateTrayIcon()
    {
        try
        {
            var uri = new Uri("pack://application:,,,/Assets/app.ico", UriKind.Absolute);
            var info = System.Windows.Application.GetResourceStream(uri);
            if (info?.Stream is { } stream)
            {
                using (stream)
                    return new Icon(stream, new Size(32, 32));
            }
        }
        catch
        {
            // Fall through to the generated icon.
        }

        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var bgBrush = new SolidBrush(Color.FromArgb(255, 16, 16, 18));
            using var borderPen = new Pen(Color.FromArgb(255, 74, 222, 128), 2.5f);
            g.FillEllipse(bgBrush, 2, 2, 28, 28);
            g.DrawEllipse(borderPen, 2, 2, 28, 28);
            using var dotBrush = new SolidBrush(Color.FromArgb(255, 74, 222, 128));
            using var linePen = new Pen(Color.FromArgb(255, 74, 222, 128), 2f);
            g.DrawLine(linePen, 9, 12, 23, 16);
            g.DrawLine(linePen, 9, 20, 23, 16);
            g.FillEllipse(dotBrush, 7, 10, 4, 4);
            g.FillEllipse(dotBrush, 7, 18, 4, 4);
            g.FillEllipse(dotBrush, 21, 14, 5, 5);
        }
        var hIcon = bmp.GetHicon();
        try
        {
            using var tempIcon = Icon.FromHandle(hIcon);
            return (Icon)tempIcon.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _notifyIcon.Visible = false;
        _notifyIcon.ContextMenuStrip?.Dispose();
        _notifyIcon.Dispose();
        _generatedIcon.Dispose();
    }
}
