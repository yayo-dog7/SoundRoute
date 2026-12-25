using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SoundRoute.ViewModels;

namespace SoundRoute;

/// <summary>
/// Phase 5.22: EarTrumpet-style quick popup from the tray icon.
/// Shares the main window's view model, so output switching and
/// app-volume edits go through exactly the same optimistic /
/// generation-guarded paths as the main window. Shown above the
/// taskbar (bottom-right of the work area), hides on deactivation
/// or Esc; the instance is reused across opens.
/// </summary>
public partial class TrayPopupWindow : Window
{
    private readonly MainViewModel _viewModel;

    public event EventHandler? OpenMainRequested;

    public TrayPopupWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        Deactivated += (_, _) => Hide();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                Hide();
                e.Handled = true;
            }
        };
    }

    /// <summary>Show at the taskbar corner with fresh data. Polling
    /// is paused while the main window sits in the tray, so ask for
    /// a snapshot refresh on every open.</summary>
    public void ShowNearTaskbar()
    {
        _viewModel.SetPollingPaused(false);
        _viewModel.RequestSnapshotRefresh();
        Show();
        UpdateLayout();
        PositionNearTaskbar();
        Activate();
    }

    private void PositionNearTaskbar()
    {
        // WorkArea excludes the taskbar wherever it is docked, so
        // bottom-right of the work area is always just above /
        // beside it.
        var workArea = SystemParameters.WorkArea;
        const double margin = 12;
        Left = Math.Max(workArea.Left, workArea.Right - ActualWidth - margin);
        Top = Math.Max(workArea.Top, workArea.Bottom - ActualHeight - margin);
    }

    private void OnDeviceClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: DeviceCardViewModel card })
            _viewModel.SwitchDefaultByCard(card);
    }

    private void OnOpenMainClick(object sender, RoutedEventArgs e)
    {
        Hide();
        OpenMainRequested?.Invoke(this, EventArgs.Empty);
    }
}
