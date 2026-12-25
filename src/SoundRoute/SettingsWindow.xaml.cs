using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using SoundRoute.ViewModels;

namespace SoundRoute;

/// <summary>
/// Phase 5.24: tabbed settings window (表示項目 / ショートカットキー /
/// 送信先 / その他). Shares the main view model; edits apply and save
/// immediately, exactly as the former in-window drawers did. Shortcut
/// capture lives here now: while a row is capturing, the next key press
/// in this window becomes the assignment (global hotkeys are
/// unregistered by the main window via HotkeyCaptureStarted).
/// </summary>
public partial class SettingsWindow : Window
{
    private readonly MainViewModel _viewModel;

    public SettingsWindow(MainViewModel viewModel, int initialTab = 0)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        SelectTab(initialTab);
        PreviewKeyDown += OnPreviewKeyDownForHotkeyCapture;
        PreviewKeyDown += OnPreviewKeyDownForShowAllConfirm;
        // Phase 5.25: focus キャンセル when the modal opens so Enter
        // or Space cannot confirm by accident.
        _viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.IsShowAllConfirmOpen) &&
                _viewModel.IsShowAllConfirmOpen)
                Dispatcher.BeginInvoke(() => ShowAllCancelButton.Focus());
        };
        StateChanged += (_, _) => UpdateCaptionState();
        Closed += (_, _) =>
        {
            // Leaving mid-capture must not leave global hotkeys
            // unregistered.
            if (_viewModel.IsCapturingHotkey)
                _viewModel.CancelHotkeyCapture();
            // Do not reopen with the confirmation modal still up.
            if (_viewModel.IsShowAllConfirmOpen)
                _viewModel.CancelShowAllChannelsCommand.Execute(null);
        };
    }

    public void SelectTab(int tabIndex)
    {
        if (tabIndex >= 0 && tabIndex < SettingsTabs.Items.Count)
            SettingsTabs.SelectedIndex = tabIndex;
        if (!IsVisible)
            Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
    }

    // Same capture rules as the old drawer, widened in Phase 5.24:
    // any combination with Ctrl / Alt / Win, plus F-keys and media
    // keys on their own (they do not steal typing from other apps).
    private void OnPreviewKeyDownForHotkeyCapture(object sender, KeyEventArgs e)
    {
        if (!_viewModel.IsCapturingHotkey)
            return;

        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (key == Key.Escape)
        {
            _viewModel.CancelHotkeyCapture();
            return;
        }

        // Modifier-only presses just wait for the main key.
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
                or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
            return;

        var modifiers = Keyboard.Modifiers;
        var standaloneOk = key is >= Key.F1 and <= Key.F24
            or Key.MediaPlayPause or Key.MediaNextTrack
            or Key.MediaPreviousTrack or Key.MediaStop
            or Key.VolumeMute or Key.VolumeDown or Key.VolumeUp;
        if (!standaloneOk &&
            (modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows)) == 0)
        {
            _viewModel.SetHotkeySettingsError(
                "Ctrl / Alt / Win のいずれかを含む組み合わせにしてください（Fキーとメディアキーは単独でも可）。");
            return;
        }

        var parts = new List<string>();
        if (modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (modifiers.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        parts.Add(key is >= Key.D0 and <= Key.D9
            ? ((char)('0' + (key - Key.D0))).ToString()
            : key.ToString());

        _viewModel.CompleteHotkeyCapture(string.Join("+", parts));
    }

    // Phase 5.25: Esc cancels the show-all confirmation modal
    // (hotkey capture keeps priority for Esc while capturing).
    private void OnPreviewKeyDownForShowAllConfirm(object sender, KeyEventArgs e)
    {
        if (!_viewModel.IsShowAllConfirmOpen || _viewModel.IsCapturingHotkey)
            return;
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            _viewModel.CancelShowAllChannelsCommand.Execute(null);
        }
    }

    // Backdrop click cancels; clicks on the panel itself bubble up
    // with a different OriginalSource and are ignored.
    private void OnShowAllConfirmBackdropClick(object sender, MouseButtonEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, ShowAllConfirmBackdrop))
            _viewModel.CancelShowAllChannelsCommand.Execute(null);
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void OnMaximizeRestoreClick(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void UpdateCaptionState()
    {
        var maximized = WindowState == WindowState.Maximized;
        MaximizeGlyph.Text = maximized ? "\uE923" : "\uE922";
        RootBorder.Margin = new Thickness(maximized ? 8 : 4);
        RootBorder.CornerRadius = new CornerRadius(maximized ? 0 : 16);
    }
}

/// <summary>v1.0.3: RadioButton group bound to a string setting
/// (switch-popup position). ConvertBack only fires for the checked
/// button, so unchecking the previous one never overwrites.</summary>
public sealed class StringEqualsConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter,
        CultureInfo culture) =>
        string.Equals(value as string, parameter as string, StringComparison.Ordinal);

    public object ConvertBack(object value, Type targetType, object parameter,
        CultureInfo culture) =>
        value is true ? parameter : Binding.DoNothing;
}
