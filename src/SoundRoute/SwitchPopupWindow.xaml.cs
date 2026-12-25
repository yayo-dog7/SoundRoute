using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace SoundRoute;

/// <summary>v1.0.3: SoundSwitch-style on-screen popup shown for about
/// two seconds when the default output/mic changes. Never takes
/// focus (WS_EX_NOACTIVATE) and clicks pass through
/// (WS_EX_TRANSPARENT), so it cannot disturb the foreground app.
/// Reused as a single instance; a rapid re-switch just updates the
/// text and restarts the timer.</summary>
public partial class SwitchPopupWindow : Window
{
    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x20;
    private const int WsExNoActivate = 0x08000000;
    private const int WsExToolWindow = 0x80;

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int newStyle);

    private readonly DispatcherTimer _hideTimer;
    private double _targetOpacity = 0.92;

    public SwitchPopupWindow()
    {
        InitializeComponent();
        _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            var fade = new DoubleAnimation(Opacity, 0,
                new Duration(TimeSpan.FromMilliseconds(300)));
            fade.Completed += (_, _) => Hide();
            BeginAnimation(OpacityProperty, fade);
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        SetWindowLong(hwnd, GwlExStyle,
            GetWindowLong(hwnd, GwlExStyle) |
            WsExTransparent | WsExNoActivate | WsExToolWindow);
    }

    public void ShowPopup(string deviceName, bool isMic, string position,
        double opacity)
    {
        _targetOpacity = Math.Clamp(opacity, 0.3, 1.0);
        DeviceName.Text = deviceName;
        KindLabel.Text = isMic ? "マイク" : "出力";
        Glyph.Text = isMic ? "\uE720" : "\uE767";
        Glyph.Foreground = (Brush)FindResource(
            isMic ? "BrushSectionMic" : "BrushAccent");
        Card.BorderBrush = Glyph.Foreground;

        if (!IsVisible)
        {
            Opacity = 0;
            Show();
        }
        UpdateLayout();
        Place(position);

        BeginAnimation(OpacityProperty,
            new DoubleAnimation(Opacity, _targetOpacity,
                new Duration(TimeSpan.FromMilliseconds(150))));
        _hideTimer.Stop();
        _hideTimer.Start();
    }

    private void Place(string position)
    {
        var area = SystemParameters.WorkArea;
        const double margin = 24;
        Left = position switch
        {
            "右上" or "右下" => area.Right - ActualWidth - margin,
            "中央上" or "中央下" => area.Left + (area.Width - ActualWidth) / 2,
            _ => area.Left + margin
        };
        Top = position switch
        {
            "右上" or "左上" or "中央上" => area.Top + margin,
            _ => area.Bottom - ActualHeight - margin
        };
    }
}
