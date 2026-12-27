using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using SoundRoute.Services;
using SoundRoute.ViewModels;

namespace SoundRoute;

/// <summary>Phase 2.7: picks the device/app template for mixer lists
/// (Phase 5.28: app-volume rows).</summary>
public sealed class MixerChannelTemplateSelector : DataTemplateSelector
{
    public DataTemplate? DeviceTemplate { get; set; }
    public DataTemplate? AppTemplate { get; set; }

    public override DataTemplate? SelectTemplate(object item, DependencyObject container) =>
        item switch
        {
            DeviceCardViewModel => DeviceTemplate,
            AppSessionItemViewModel => AppTemplate,
            _ => base.SelectTemplate(item, container)
        };
}

/// <summary>Phase 2.7: insertion line shown while drag-reordering.
/// Phase 5.29: every list is vertical rows, so the line is always
/// horizontal.</summary>
internal sealed class InsertionLineAdorner : Adorner
{
    private Point _from;
    private Point _to;

    public InsertionLineAdorner(UIElement adornedElement) : base(adornedElement)
    {
        IsHitTestVisible = false;
    }

    /// <summary>Horizontal line across the list (vertical row lists).</summary>
    public void SetY(double y)
    {
        _from = new Point(2, y);
        _to = new Point(Math.Max(2, AdornedElement.RenderSize.Width - 2), y);
        InvalidateVisual();
    }

    /// <summary>Phase 5.31: vertical line beside a chip (wrap lists).</summary>
    public void SetVertical(double x, double y, double height)
    {
        _from = new Point(x, y + 2);
        _to = new Point(x, y + Math.Max(2, height - 2));
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var pen = new Pen(new SolidColorBrush(Color.FromRgb(0x4A, 0xDE, 0x80)), 3)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };
        pen.Freeze();
        drawingContext.DrawLine(pen, _from, _to);
    }
}


public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private SwitchPopupWindow? _switchPopup;
    private readonly GlobalHotkeyService _hotkeyService;
    private readonly TrayIconService _trayIconService;
    // Phase 2.26: single wiring-window instance (modeless).
    private WiringWindow? _wiringWindow;
    // Phase 5.24: single settings-window instance (modeless).
    private SettingsWindow? _settingsWindow;
    // Phase 5.22: single tray-popup instance (reused, hidden on
    // deactivation). _trayPopupHiddenUtc debounces the toggle: the
    // click that deactivates (hides) the popup is the same click
    // that then reaches the tray icon, and must not reopen it.
    private TrayPopupWindow? _trayPopup;
    private DateTime _trayPopupHiddenUtc = DateTime.MinValue;

    public MainWindow()
    {
        InitializeComponent();
        FitInitialBoundsToWorkArea();

        var configService = new ConfigService(App.Logger);
        var audioService = new CoreAudioService(App.Logger);
        var policyConfigService = new PolicyConfigService(App.Logger);
        _hotkeyService = new GlobalHotkeyService(App.Logger);
        _trayIconService = new TrayIconService();

        _viewModel = new MainViewModel(audioService, policyConfigService, configService, App.Logger);
        DataContext = _viewModel;

        _viewModel.HotkeysReloadRequested += (_, _) => RegisterGlobalHotkeys();
        _viewModel.HotkeyCaptureStarted += (_, _) => _hotkeyService.UnregisterAll();
        _viewModel.SettingsWindowRequested += (_, tab) => OpenSettingsWindow(tab);
        PreviewKeyDown += OnPreviewKeyDownForHotkeyCapture;
        // Phase 2.33: clicking anywhere outside a rename editor closes
        // it (saving); losing window activation does the same.
        PreviewMouseDown += OnPreviewMouseDownForRename;
        Deactivated += (_, _) => _viewModel.CommitRenameEditors();
        PreviewKeyDown += OnRoutingPreviewKeyDown;
        _viewModel.StatusSummaryChanged += (_, tooltip) => _trayIconService.UpdateTooltip(tooltip);
        _viewModel.SwitchPopupRequested += (name, isMic) =>
            Dispatcher.BeginInvoke(() => ShowSwitchPopup(name, isMic));
        _hotkeyService.HotkeyPressed += OnHotkeyPressed;

        _trayIconService.RestoreRequested += (_, _) => RestoreFromTray();
        _trayIconService.PopupRequested += (_, _) => Dispatcher.BeginInvoke(ToggleTrayPopup);
        _trayIconService.SwitchPlaybackRequested += (_, _) =>
            Dispatcher.BeginInvoke(() => _viewModel.CyclePlaybackDevice());
        _trayIconService.SwitchRecordingRequested += (_, _) =>
            Dispatcher.BeginInvoke(() => _viewModel.CycleRecordingDevice());
        _trayIconService.ToggleMicMuteRequested += (_, _) =>
            Dispatcher.BeginInvoke(() => _viewModel.ToggleDefaultMicMute());
        _trayIconService.ExitRequested += (_, _) => Dispatcher.BeginInvoke(Close);

        _viewModel.RoutingVisualChanged += (_, _) => RedrawRouting();
        // Phase 5.3: 送信先 panel fold/unfold changes the right pane's
        // row heights, which bindings alone cannot express.
        _viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.IsSendPanelVisible))
                ApplySendPanelLayout();
            // Phase 5.23: hiding the 録音・送信 pane also needs the
            // grid columns collapsed, not just Visibility.
            if (e.PropertyName == nameof(MainViewModel.IsRecordPaneVisible))
                ApplyResponsiveLayout();
        };
        ApplySendPanelLayout();
        ApplyResponsiveLayout();
        // Phase 5.29: narrow = one portrait column, wide = two columns.
        SizeChanged += (_, _) => ApplyResponsiveLayout();
        Loaded += (_, _) =>
        {
            RegisterGlobalHotkeys();
            // Phase 2.21.1: must be a lambda, not a method group.
            // RedrawRouting has an optional parameter, and Dispatcher
            // invokes the delegate via DynamicInvoke with zero args,
            // which does not apply optional-parameter defaults and
            // throws TargetParameterCountException on Loaded.
            Dispatcher.BeginInvoke(() => RedrawRouting());
            _trayIconService.UpdateTooltip($"SoundRoute — 出力: {_viewModel.DefaultRenderName}");
        };
        IsVisibleChanged += (_, _) =>
            _viewModel.SetPollingPaused(!IsVisible || WindowState == WindowState.Minimized);
        StateChanged += OnWindowStateChanged;
        Closed += OnWindowClosed;
    }

    private void ShowSwitchPopup(string deviceName, bool isMic)
    {
        _switchPopup ??= new SwitchPopupWindow();
        _switchPopup.ShowPopup(deviceName, isMic,
            _viewModel.SwitchPopupPosition,
            _viewModel.SwitchPopupOpacityPercent / 100.0);
    }

    // Phase 5.11: CenterScreen centers on the whole screen, so on a
    // scaled display the 820px-tall window slid under the taskbar and
    // the footer was clipped at startup. Clamp the initial size to the
    // work area (screen minus taskbar) and center inside it instead.
    private void FitInitialBoundsToWorkArea()
    {
        var workArea = SystemParameters.WorkArea;
        const double margin = 8;
        Width = Math.Min(Width, Math.Max(MinWidth, workArea.Width - margin * 2));
        Height = Math.Min(Height, Math.Max(MinHeight, workArea.Height - margin * 2));
        Left = workArea.Left + Math.Max(0, (workArea.Width - Width) / 2);
        Top = workArea.Top + Math.Max(0, (workArea.Height - Height) / 2);
    }

    private void RegisterGlobalHotkeys()
    {
        var errors = _hotkeyService.Register(this, _viewModel.Hotkeys);
        // Phase 2.10: a conflicting new assignment is rolled back by the
        // view model; register once more with the restored assignment.
        if (_viewModel.OnHotkeysRegistered(errors))
        {
            var retryErrors = _hotkeyService.Register(this, _viewModel.Hotkeys);
            _viewModel.OnHotkeysRegistered(retryErrors, isRollbackRetry: true);
        }
        if (errors.Count > 0)
            _viewModel.ReportError(string.Join(" / ", errors));
    }

    // Phase 2.10: while a shortcut row is capturing, the next key press
    // becomes the new assignment. Global hotkeys are unregistered during
    // capture so the combination reaches this window.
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
        if ((modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows)) == 0)
        {
            _viewModel.SetHotkeySettingsError(
                "Ctrl / Alt / Win のいずれかを含む組み合わせにしてください（単独キーは他アプリの操作を奪うため割り当てられません）。");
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

    // Phase 2.33: outside-click closes rename editors. Clicks inside
    // the editor panel (text box / 保存 / 取消, tagged RenameEditor in
    // XAML) are left alone so 取消 still discards.
    private void OnPreviewMouseDownForRename(object sender, MouseButtonEventArgs e)
    {
        for (var current = e.OriginalSource as DependencyObject;
             current != null;
             current = VisualTreeHelper.GetParent(current))
            if (current is FrameworkElement { Tag: "RenameEditor" })
                return;
        _viewModel.CommitRenameEditors();
    }

    // Phase 2.33: when a rename editor opens, focus it with the name
    // selected so typing replaces it and Enter/Esc work immediately.
    private void OnRenameTextBoxVisibleChanged(object sender,
        DependencyPropertyChangedEventArgs e)
    {
        if (sender is TextBox { IsVisible: true } textBox)
            Dispatcher.BeginInvoke(() =>
            {
                if (!textBox.IsVisible)
                    return;
                textBox.Focus();
                textBox.SelectAll();
            }, DispatcherPriority.Input);
    }

    private void OnHotkeyPressed(object? sender, HotkeyAction action)
    {
        // Phase 5.17: Input priority so a hotkey switch is not queued
        // behind snapshot applies/rendering -- SoundSwitch-like
        // immediacy starts with not waiting on the dispatcher.
        Dispatcher.BeginInvoke(() =>
        {
            switch (action)
            {
                case HotkeyAction.SwitchPlayback:
                    _viewModel.CyclePlaybackDevice();
                    break;
                case HotkeyAction.SwitchRecording:
                    _viewModel.CycleRecordingDevice();
                    break;
                case HotkeyAction.ToggleMicMute:
                    _viewModel.ToggleDefaultMicMute();
                    break;
            }
        }, System.Windows.Threading.DispatcherPriority.Input);
    }

    // ---- Phase 2.26 custom title bar ----------------------------------
    // WindowChrome provides drag-move, double-click maximize and snap;
    // these handlers only cover the caption buttons. The header row is
    // the caption area, interactive elements opt into hit-testing in
    // XAML (WindowChrome.IsHitTestVisibleInChrome).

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
        // Maximized windows overhang the screen edge by the resize
        // border; pad the root so nothing is clipped, square corners.
        RootBorder.Margin = new Thickness(maximized ? 8 : 4);
        RootBorder.CornerRadius = new CornerRadius(maximized ? 0 : 16);
    }

    // ---- Phase 2.26 wiring window --------------------------------------
    // Clicking a destination node (Discord / OBS) on the overview
    // diagram opens the dedicated wiring window, where mics, capture
    // and each app can be wired to the destinations. The overview
    // diagram stays as the at-a-glance display (drag still works).

    private void OnOpenWiringClick(object sender, RoutedEventArgs e) =>
        OpenWiringWindow();

    private void OpenWiringWindow(string? focusDestination = null)
    {
        // Phase 5.7: wiring without Voicemeeter installed is
        // display-only; explain via the guide popup.
        _viewModel.MaybeShowVoicemeeterGuide();
        if (_wiringWindow == null)
        {
            _wiringWindow = new WiringWindow(_viewModel, focusDestination)
            {
                Owner = this
            };
            _wiringWindow.Closed += (_, _) => _wiringWindow = null;
            _wiringWindow.Show();
        }
        else
        {
            _wiringWindow.FocusDestination(focusDestination);
        }
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        UpdateCaptionState();
        if (WindowState == WindowState.Minimized && _viewModel.MinimizeToTray)
        {
            _viewModel.SetPollingPaused(true);
            Hide();
            _trayIconService.ShowBalloonTip("SoundRoute", "トレイに最小化しました。クリックでクイック音量、ダブルクリックで開く、右クリックでメニュー。");
        }
        else if (WindowState != WindowState.Minimized)
        {
            _viewModel.SetPollingPaused(false);
        }
    }

    private void ToggleTrayPopup()
    {
        if (_trayPopup is { IsVisible: true })
        {
            _trayPopup.Hide();
            return;
        }
        // The tray click that just deactivated/hid the popup must
        // not immediately reopen it.
        if ((DateTime.UtcNow - _trayPopupHiddenUtc).TotalMilliseconds < 350)
            return;

        if (_trayPopup == null)
        {
            _trayPopup = new TrayPopupWindow(_viewModel);
            _trayPopup.OpenMainRequested += (_, _) => RestoreFromTray();
            _trayPopup.IsVisibleChanged += (_, _) =>
            {
                if (_trayPopup is { IsVisible: false })
                {
                    _trayPopupHiddenUtc = DateTime.UtcNow;
                    // Back to tray-only: pause polling again unless
                    // the main window is up.
                    if (!IsVisible || WindowState == WindowState.Minimized)
                        _viewModel.SetPollingPaused(true);
                }
            };
        }
        _trayPopup.ShowNearTaskbar();
    }

    private void RestoreFromTray()
    {
        Dispatcher.BeginInvoke(() =>
        {
            // A tray double-click first toggles the quick popup via
            // the single-click path; close it so only the main
            // window remains, and debounce any trailing tray click.
            if (_trayPopup is { IsVisible: true })
                _trayPopup.Hide();
            _trayPopupHiddenUtc = DateTime.UtcNow;

            Show();
            if (WindowState == WindowState.Minimized)
                WindowState = WindowState.Normal;
            // Bring to the foreground even if it was already visible
            // behind other windows, without staying always-on-top.
            Topmost = true;
            Activate();
            Topmost = false;
            Focus();
            _viewModel.SetPollingPaused(false);
        });
    }


    // ---- Phase 2.7 drag reorder (lift + insertion line) -------------------
    // Pattern: grabbed card lifts with a shadow, a green line marks the
    // insertion position, dropping commits the new order to config.
    // A plain click (no drag) on a device/mic card still switches device.

    private ItemsControl? _dragList;
    private object? _dragItem;
    private FrameworkElement? _dragContainer;
    private Point _dragStart;
    private bool _dragging;
    private int _dragTargetIndex = -1;
    private InsertionLineAdorner? _insertionAdorner;

    // Phase 5.24: ⚙ opens the tabbed settings window (the former
    // context menu + in-window drawers are consolidated there).
    private void OnSettingsClick(object sender, RoutedEventArgs e) =>
        OpenSettingsWindow(0);

    private void OpenSettingsWindow(int tabIndex)
    {
        if (_settingsWindow == null)
        {
            _settingsWindow = new SettingsWindow(_viewModel, tabIndex)
            {
                Owner = this
            };
            _settingsWindow.Closed += (_, _) => _settingsWindow = null;
            _settingsWindow.Show();
        }
        else
        {
            _settingsWindow.SelectTab(tabIndex);
        }
    }

    private static bool IsInteractiveSource(DependencyObject? source)
    {
        for (var current = source; current != null;
             current = VisualTreeHelper.GetParent(current))
        {
            if (current is Button or Slider or TextBox or CheckBox or ComboBox or
                System.Windows.Controls.Primitives.Thumb)
                return true;
            if (current is ItemsControl)
                return false;
        }
        return false;
    }

    private static FrameworkElement? FindItemContainer(ItemsControl list, DependencyObject? source)
    {
        for (var current = source; current != null;
             current = VisualTreeHelper.GetParent(current))
        {
            if (current is FrameworkElement element &&
                list.ItemContainerGenerator.IndexFromContainer(element) >= 0)
                return element;
            if (ReferenceEquals(current, list))
                return null;
        }
        return null;
    }

    private void OnDragMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ItemsControl list || IsInteractiveSource(e.OriginalSource as DependencyObject))
            return;

        var container = FindItemContainer(list, e.OriginalSource as DependencyObject);
        if (container?.DataContext == null)
            return;

        _dragList = list;
        _dragContainer = container;
        _dragItem = container.DataContext;
        _dragStart = e.GetPosition(list);
        _dragging = false;
        _dragTargetIndex = -1;
    }

    private void OnDragMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragList == null || _dragItem == null || e.LeftButton != MouseButtonState.Pressed)
            return;
        if (!ReferenceEquals(sender, _dragList))
            return;

        var position = e.GetPosition(_dragList);
        if (!_dragging)
        {
            if (Math.Abs(position.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(position.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
                return;

            _dragging = true;
            _dragList.CaptureMouse();
            if (_dragContainer != null)
            {
                // Lift: shadow + slight transparency while carrying.
                _dragContainer.Effect = new DropShadowEffect
                {
                    BlurRadius = 18,
                    ShadowDepth = 6,
                    Opacity = 0.55,
                    Color = Colors.Black
                };
                _dragContainer.Opacity = 0.75;
            }
            var layer = AdornerLayer.GetAdornerLayer(_dragList);
            if (layer != null)
            {
                _insertionAdorner = new InsertionLineAdorner(_dragList);
                layer.Add(_insertionAdorner);
            }
        }

        // Phase 5.28/5.29: edge auto-scroll for the vertical row
        // lists; shift the position by the scrolled amount so the
        // insertion target recomputes against the new scroll offset.
        var scrolled = AutoScrollRowDrag(e);
        if (scrolled != 0)
            position = new Point(position.X, position.Y + scrolled);
        UpdateInsertionTarget(position);
        e.Handled = true;
    }

    private void UpdateInsertionTarget(Point position)
    {
        if (_dragList == null) return;

        var count = _dragList.Items.Count;
        var target = count;

        // Phase 5.31: device / mic chips wrap horizontally, so the
        // insertion target follows reading order (row, then column)
        // and the line is vertical beside the target chip.
        if (_dragList.Tag as string is "render" or "micCards")
        {
            FrameworkElement? last = null;
            for (var i = 0; i < count; i++)
            {
                if (_dragList.ItemContainerGenerator.ContainerFromIndex(i)
                        is not FrameworkElement container)
                    continue;
                last = container;
                var topLeft = container.TranslatePoint(new Point(0, 0), _dragList);
                var aboveRow = position.Y < topLeft.Y;
                var inRowBeforeChip = position.Y <= topLeft.Y + container.ActualHeight &&
                                      position.X < topLeft.X + container.ActualWidth / 2;
                if (aboveRow || inRowBeforeChip)
                {
                    target = i;
                    _dragTargetIndex = target;
                    _insertionAdorner?.SetVertical(
                        Math.Max(2, topLeft.X - 3), topLeft.Y, container.ActualHeight);
                    return;
                }
            }
            if (last != null)
            {
                var topLeft = last.TranslatePoint(new Point(0, 0), _dragList);
                _insertionAdorner?.SetVertical(
                    topLeft.X + last.ActualWidth + 3, topLeft.Y, last.ActualHeight);
            }
            _dragTargetIndex = target;
            return;
        }

        // Phase 5.29: row lists are vertical, so the insertion
        // target / line follow Y.
        var lineY = _dragList.ActualHeight - 2;
        for (var i = 0; i < count; i++)
        {
            if (_dragList.ItemContainerGenerator.ContainerFromIndex(i)
                    is not FrameworkElement container)
                continue;
            var topLeft = container.TranslatePoint(new Point(0, 0), _dragList);
            var midY = topLeft.Y + container.ActualHeight / 2;
            if (position.Y < midY)
            {
                target = i;
                lineY = Math.Max(2, topLeft.Y - 4);
                break;
            }
            lineY = topLeft.Y + container.ActualHeight + 2;
        }

        _dragTargetIndex = target;
        _insertionAdorner?.SetY(lineY);
    }

    // Phase 5.28/5.29: while drag-reordering rows, hovering near the
    // top/bottom edge of the scroll area scrolls it so off-screen
    // rows can be reached. Returns the Y adjustment to apply to the
    // drag position so the insertion target stays under the cursor.
    private double AutoScrollRowDrag(MouseEventArgs e)
    {
        if (_dragList == null)
            return 0;

        ScrollViewer? scrollViewer = null;
        for (var current = VisualTreeHelper.GetParent(_dragList);
             current != null;
             current = VisualTreeHelper.GetParent(current))
        {
            if (current is ScrollViewer found)
            {
                scrollViewer = found;
                break;
            }
        }
        if (scrollViewer == null || scrollViewer.ScrollableHeight <= 0)
            return 0;

        var y = e.GetPosition(scrollViewer).Y;
        const double edge = 28;
        const double step = 14;
        var before = scrollViewer.VerticalOffset;
        if (y < edge)
            scrollViewer.ScrollToVerticalOffset(Math.Max(0, before - step));
        else if (y > scrollViewer.ActualHeight - edge)
            scrollViewer.ScrollToVerticalOffset(
                Math.Min(scrollViewer.ScrollableHeight, before + step));
        return scrollViewer.VerticalOffset - before;
    }

    private void OnDragMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragList == null || _dragItem == null)
            return;

        var list = _dragList;
        var item = _dragItem;
        var kind = list.Tag as string ?? string.Empty;
        var wasDragging = _dragging;
        var targetIndex = _dragTargetIndex;

        EndDragVisuals();

        if (wasDragging)
        {
            if (targetIndex >= 0)
            {
                // Insertion index counts the dragged item itself; convert to
                // the final index after removal.
                var currentIndex = list.Items.IndexOf(item);
                var finalIndex = targetIndex > currentIndex ? targetIndex - 1 : targetIndex;
                switch (kind)
                {
                    case "render" when item is DeviceCardViewModel card:
                        _viewModel.MoveRenderDevice(card, finalIndex);
                        break;
                    case "listenMixer":
                        _viewModel.MoveListenMixerChannel(item, finalIndex);
                        break;
                    case "micCards" when item is DeviceCardViewModel micCard:
                        _viewModel.MoveCaptureDevice(micCard, finalIndex);
                        break;
                }
            }
            e.Handled = true;
            return;
        }

        // Plain click on a device / mic card switches the default device
        // (interactive children and rename editing are excluded upstream).
        if (item is DeviceCardViewModel deviceCard && !deviceCard.IsEditingName)
        {
            if (kind is "render" or "micCards")
                _viewModel.SwitchDefaultByCard(deviceCard);
        }
    }

    private void EndDragVisuals()
    {
        if (_dragContainer != null)
        {
            _dragContainer.ClearValue(EffectProperty);
            // Clear (not set 1) so card style opacity triggers apply again.
            _dragContainer.ClearValue(OpacityProperty);
        }
        if (_insertionAdorner != null && _dragList != null)
            AdornerLayer.GetAdornerLayer(_dragList)?.Remove(_insertionAdorner);
        _insertionAdorner = null;
        _dragList?.ReleaseMouseCapture();
        _dragList = null;
        _dragItem = null;
        _dragContainer = null;
        _dragging = false;
        _dragTargetIndex = -1;
    }


    // ---- Phase 2.19 send wiring diagram (drag to connect) -------------
    // Sources on the left, destinations (Discord / OBS) on the right.
    // Only connected routes are drawn, as solid wires in source colours
    // (Phase 2.19: the faint dashed "possible route" wires and the
    // flowing dashed signal overlay are gone -- a wire on screen means
    // connected, and signal is shown by the solid wire pulsing).
    //
    // Interaction is drag-based (named patterns):
    //   * Drag from a source node: a preview wire follows the cursor,
    //     droppable destinations light up (drop-zone), dropping on one
    //     connects. Dropping anywhere else returns the wire (no change).
    //   * Drag an existing wire by its end: drop on the other
    //     destination to reconnect there, drop on empty space to
    //     disconnect, drop back on the same destination to keep it.
    //   * Esc cancels a drag. A plain click on a wire still toggles it,
    //     and click-source-then-destination still works as a fallback.
    // State lives in config routingLinks; mapped sources write through
    // to the real Voicemeeter B1/B2 sends via the view model.

    private string? _selectedRoutingSource;

    private static readonly (string Source, string ColorHex)[] RoutingSources =
    [
        ("solocast", "#A78BFA"),
        ("wireless", "#F472B6"),
        ("pcapps", "#4ADE80"),
        ("capture", "#38BDF8"),
        ("discordvoice", "#FBBF24")
    ];

    private static readonly string[] RoutingDestinations = ["discord", "streammix", "bus3"];

    // Live wire visuals by (source, destination), rebuilt by RedrawRouting
    // so a drag can dim the wire being carried.
    private readonly Dictionary<(string, string), List<UIElement>> _routingWireVisuals = new();

    // Drag state. A candidate is recorded on mouse-down (source node or
    // wire); it becomes a real drag past the system drag threshold.
    private string? _routingDragSource;
    private string? _routingDragFromDestination; // set when carrying an existing wire
    private Point _routingDragStart;
    private bool _routingDragging;
    private string? _routingDropHover;
    private Path? _routingPreviewWire;
    private Ellipse? _routingPreviewPort;
    private bool _routingRedrawPending;
    private bool _suppressRoutingClick;
    // Phase 2.20: signature of the last drawn diagram; identical
    // redraw requests (meter ticks, snapshot polls) are skipped
    // instead of rebuilding every wire and restarting animations.
    private string? _lastRoutingSignature;
    private static readonly Dictionary<Color, SolidColorBrush> RoutingBrushCache = new();

    private static SolidColorBrush RoutingBrush(Color color)
    {
        if (!RoutingBrushCache.TryGetValue(color, out var brush))
        {
            brush = new SolidColorBrush(color);
            brush.Freeze();
            RoutingBrushCache[color] = brush;
        }
        return brush;
    }

    // Phase 2.32: node surfaces are vertical gradients (tint bleeding
    // from the top into near-black), matching BrushNodeGrad, instead of
    // the flat solid fills the redraw used to stamp over the style.
    private static readonly Dictionary<(Color, byte), LinearGradientBrush> RoutingNodeBrushCache = new();

    private static LinearGradientBrush RoutingNodeBrush(Color tint, byte alpha)
    {
        if (!RoutingNodeBrushCache.TryGetValue((tint, alpha), out var brush))
        {
            brush = new LinearGradientBrush(
                Color.FromArgb(alpha, tint.R, tint.G, tint.B),
                Color.FromRgb(0x0C, 0x0F, 0x14), 90);
            brush.GradientStops.Insert(1,
                new GradientStop(Color.FromRgb(0x16, 0x1B, 0x23), 0.55));
            brush.Freeze();
            RoutingNodeBrushCache[(tint, alpha)] = brush;
        }
        return brush;
    }

    private Button? RoutingSourceNode(string sourceId) => sourceId switch
    {
        "solocast" => SrcNodeSoloCast,
        "wireless" => SrcNodeWireless,
        "pcapps" => SrcNodePcApps,
        "capture" => SrcNodeCapture,
        "discordvoice" => SrcNodeDiscordVoice,
        _ => null
    };

    private Button? RoutingDestinationNode(string destinationId) => destinationId switch
    {
        "discord" => DestNodeDiscord,
        "streammix" => DestNodeStreamMix,
        "bus3" => DestNodeBus3,
        _ => null
    };

    private static Color RoutingSourceColor(string sourceId)
    {
        foreach (var (source, colorHex) in RoutingSources)
            if (source == sourceId)
                return (Color)ColorConverter.ConvertFromString(colorHex);
        return Colors.White;
    }

    private bool RoutingSourceSignalActive(string sourceId) => sourceId switch
    {
        "solocast" => _viewModel.SoloCast.IsSignalActive,
        "wireless" => _viewModel.Wireless.IsSignalActive,
        "pcapps" => _viewModel.PcApps.IsSignalActive,
        "capture" => _viewModel.Capture.IsSignalActive,
        _ => false
    };

    private Point RoutingSourcePort(string sourceId)
    {
        var node = RoutingSourceNode(sourceId)!;
        return node.TranslatePoint(
            new Point(node.ActualWidth, node.ActualHeight / 2), RoutingGrid);
    }

    private Point RoutingDestinationPort(string destinationId)
    {
        var node = RoutingDestinationNode(destinationId)!;
        return node.TranslatePoint(
            new Point(0, node.ActualHeight / 2), RoutingGrid);
    }

    private void OnRoutingGridSizeChanged(object sender, SizeChangedEventArgs e) =>
        RedrawRouting();

    /// <summary>
    /// Phase 5.3/5.29: 送信先 panel fold/unfold is a Visibility
    /// binding; only the wiring diagram needs a redraw once the
    /// nodes have size again.
    /// </summary>
    private void ApplySendPanelLayout()
    {
        if (_viewModel.IsSendPanelVisible)
            Dispatcher.BeginInvoke(() => RedrawRouting());
    }

    // Phase 5.29: responsive breakpoint. At/above it the record
    // stack moves beside the listen stack (two columns); below it
    // everything stacks in one portrait column.
    private const double TwoColumnMinWidth = 900;
    private bool? _twoColumnLayout;

    /// <summary>
    /// Phase 5.23/5.29: 録音・送信 show/hide plus responsive columns.
    /// Hidden collapses the record stack (Visibility binding) and
    /// the listen stack takes the full width in both modes. Display
    /// only: mic routing, hotkeys and the wiring window keep
    /// working while hidden.
    /// </summary>
    private void ApplyResponsiveLayout()
    {
        var twoColumn = ActualWidth >= TwoColumnMinWidth
                        && _viewModel.IsRecordPaneVisible;
        if (_twoColumnLayout == twoColumn)
            return;
        _twoColumnLayout = twoColumn;

        if (twoColumn)
        {
            PaneGapColumn.Width = new GridLength(12);
            RecordColumn.Width = new GridLength(1, GridUnitType.Star);
            ListenColumn.Width = new GridLength(1.15, GridUnitType.Star);
            Grid.SetRow(RecordStack, 0);
            Grid.SetColumn(RecordStack, 2);
            // Phase 5.33: pane areas are boxed; the vertical gap is
            // only needed when stacked in one column.
            RecordStack.Margin = new Thickness(0);
        }
        else
        {
            PaneGapColumn.Width = new GridLength(0);
            RecordColumn.Width = new GridLength(0);
            ListenColumn.Width = new GridLength(1, GridUnitType.Star);
            Grid.SetRow(RecordStack, 1);
            Grid.SetColumn(RecordStack, 0);
            RecordStack.Margin = new Thickness(0, 12, 0, 0);
        }
        Dispatcher.BeginInvoke(() => RedrawRouting());
    }

    // ---- click fallback (source select -> destination) -----------------

    private void OnRoutingSourceClick(object sender, RoutedEventArgs e)
    {
        if (_suppressRoutingClick)
        {
            _suppressRoutingClick = false;
            return;
        }
        if (sender is not Button { Tag: string sourceId })
            return;
        _selectedRoutingSource = _selectedRoutingSource == sourceId ? null : sourceId;
        RedrawRouting();
    }

    private void OnRoutingDestinationClick(object sender, RoutedEventArgs e)
    {
        if (_suppressRoutingClick)
        {
            _suppressRoutingClick = false;
            return;
        }
        if (sender is not Button { Tag: string destinationId })
            return;
        if (_selectedRoutingSource == null)
        {
            // Phase 2.26: plain click on Discord / OBS opens the
            // wiring window focused on that destination.
            OpenWiringWindow(destinationId);
            return;
        }
        _viewModel.ToggleRoutingLink(_selectedRoutingSource, destinationId);
        _selectedRoutingSource = null;
        RedrawRouting();
    }

    // ---- drag to connect / reconnect / disconnect ----------------------

    private void OnRoutingPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || _routingDragging)
            return;

        // A wire hit-area carries its (source, destination) in Tag;
        // grabbing it carries that existing connection. A source node
        // starts a new connection. Anything else is left alone.
        string? sourceId = null;
        string? fromDestination = null;
        for (var current = e.OriginalSource as DependencyObject;
             current != null && !ReferenceEquals(current, RoutingGrid);
             current = VisualTreeHelper.GetParent(current))
        {
            if (current is Path { Tag: (string wireSource, string wireDestination) })
            {
                sourceId = wireSource;
                fromDestination = wireDestination;
                break;
            }
            if (current is Button { Tag: string nodeTag } &&
                RoutingSourceNode(nodeTag) != null)
            {
                sourceId = nodeTag;
                break;
            }
        }
        if (sourceId == null)
            return;

        _routingDragSource = sourceId;
        _routingDragFromDestination = fromDestination;
        _routingDragStart = e.GetPosition(RoutingGrid);
        _routingDragging = false;
        _routingDropHover = null;
    }

    private void OnRoutingPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_routingDragSource == null)
            return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            // Released outside the diagram: drop the stale candidate.
            if (!_routingDragging)
                _routingDragSource = _routingDragFromDestination = null;
            return;
        }

        var position = e.GetPosition(RoutingGrid);
        if (!_routingDragging)
        {
            if (Math.Abs(position.X - _routingDragStart.X) <
                    SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(position.Y - _routingDragStart.Y) <
                    SystemParameters.MinimumVerticalDragDistance)
                return;
            BeginRoutingDrag();
        }

        UpdateRoutingDrag(position);
        e.Handled = true;
    }

    private void BeginRoutingDrag()
    {
        _routingDragging = true;
        _selectedRoutingSource = null;
        RoutingGrid.CaptureMouse();
        RoutingGrid.Cursor = Cursors.Hand;

        // Dim the wire being carried; the preview wire replaces it.
        if (_routingDragFromDestination != null &&
            _routingWireVisuals.TryGetValue(
                (_routingDragSource!, _routingDragFromDestination), out var visuals))
            foreach (var visual in visuals)
                visual.Opacity = 0.15;

        var color = RoutingSourceColor(_routingDragSource!);
        _routingPreviewWire = new Path
        {
            IsHitTestVisible = false,
            Stroke = RoutingBrush(color),
            StrokeThickness = 3,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Effect = new DropShadowEffect
            {
                BlurRadius = 10,
                ShadowDepth = 0,
                Opacity = 0.7,
                Color = color
            }
        };
        _routingPreviewPort = new Ellipse
        {
            Width = 12,
            Height = 12,
            Fill = new SolidColorBrush(color),
            Stroke = Brushes.White,
            StrokeThickness = 2,
            IsHitTestVisible = false
        };
        RoutingCanvas.Children.Add(_routingPreviewWire);
        RoutingCanvas.Children.Add(_routingPreviewPort);
        UpdateRoutingDrag(_routingDragStart);
    }

    private void UpdateRoutingDrag(Point position)
    {
        if (_routingDragSource == null || _routingPreviewWire == null ||
            _routingPreviewPort == null)
            return;

        _routingDropHover = RoutingDestinationAt(position);
        // Snap the loose end onto the hovered destination's port.
        var end = _routingDropHover != null
            ? RoutingDestinationPort(_routingDropHover)
            : position;
        _routingPreviewWire.Data =
            RoutingWireGeometry(RoutingSourcePort(_routingDragSource), end);
        Canvas.SetLeft(_routingPreviewPort, end.X - 6);
        Canvas.SetTop(_routingPreviewPort, end.Y - 6);
        UpdateRoutingDropGlow();
    }

    // Drop-zone pattern: while dragging, every destination this source
    // may connect to lights up; the one under the cursor lights stronger.
    private void UpdateRoutingDropGlow()
    {
        foreach (var destinationId in RoutingDestinations)
        {
            var node = RoutingDestinationNode(destinationId);
            if (node == null || _routingDragSource == null)
                continue;
            var droppable =
                MainViewModel.IsRoutingPairAllowed(_routingDragSource, destinationId);
            var hovered = droppable && _routingDropHover == destinationId;
            // Phase 2.33: rose glow = dropping here disconnects.
            var disconnecting = hovered && _routingDragFromDestination == null &&
                _viewModel.IsLinkEnabled(_routingDragSource, destinationId);
            node.BorderBrush = new SolidColorBrush(disconnecting
                ? Color.FromRgb(0xFD, 0xA4, 0xAF)
                : hovered
                    ? Color.FromRgb(0xC7, 0xD2, 0xFE)
                    : droppable
                        ? Color.FromRgb(0x81, 0x8C, 0xF8)
                        : Color.FromRgb(0x3A, 0x42, 0x4E));
            node.BorderThickness = new Thickness(hovered ? 3 : droppable ? 2 : 1);
            node.Background = RoutingNodeBrush(
                disconnecting
                    ? Color.FromRgb(0xF4, 0x3F, 0x5E)
                    : Color.FromRgb(0x81, 0x8C, 0xF8),
                hovered ? (byte)0x66 : droppable ? (byte)0x38 : (byte)0x2E);
        }
    }

    private string? RoutingDestinationAt(Point position)
    {
        foreach (var destinationId in RoutingDestinations)
        {
            var node = RoutingDestinationNode(destinationId);
            if (node == null || node.ActualWidth == 0)
                continue;
            var topLeft = node.TranslatePoint(new Point(0, 0), RoutingGrid);
            var bounds = new Rect(topLeft.X - 8, topLeft.Y - 8,
                node.ActualWidth + 16, node.ActualHeight + 16);
            if (bounds.Contains(position))
                return destinationId;
        }
        return null;
    }

    private void OnRoutingPreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_routingDragSource == null || e.ChangedButton != MouseButton.Left)
            return;

        var sourceId = _routingDragSource;
        var fromDestination = _routingDragFromDestination;
        var wasDragging = _routingDragging;
        var dropDestination = wasDragging
            ? RoutingDestinationAt(e.GetPosition(RoutingGrid))
            : null;
        // Phase 2.20: do not remove the preview wire yet. It stays on
        // screen until the real wire replaces it in the same redraw,
        // so there is no blank gap between drop and drawing.
        if (wasDragging)
            _routingDragging = false;
        else
            EndRoutingDrag();

        if (!wasDragging)
        {
            // Plain click: a wire click toggles that connection; a source
            // node click falls through to the click-select fallback.
            if (fromDestination != null)
            {
                _viewModel.ToggleRoutingLink(sourceId, fromDestination);
                e.Handled = true;
            }
            return;
        }

        // The Button under the cursor would otherwise also see a click.
        // Clear the flag after this input cycle in case no click fires
        // (mouse capture was held by the grid), so it cannot eat the
        // next genuine click.
        _suppressRoutingClick = true;
        Dispatcher.BeginInvoke(() => _suppressRoutingClick = false,
            DispatcherPriority.Background);
        e.Handled = true;

        var droppable = dropDestination != null &&
            MainViewModel.IsRoutingPairAllowed(sourceId, dropDestination);
        var changed = false;
        if (fromDestination == null)
        {
            // Phase 2.33: dragging a source onto a destination it is
            // already wired to disconnects (toggle); onto an unwired
            // destination it connects. Invalid drop: wire returns.
            if (droppable)
            {
                _viewModel.ToggleRoutingLink(sourceId, dropDestination!);
                changed = true;
            }
        }
        else if (!droppable && dropDestination == null)
        {
            // Existing wire dropped on empty space: disconnect.
            _viewModel.SetRoutingLink(sourceId, fromDestination, false);
            changed = true;
        }
        else if (droppable && dropDestination != fromDestination)
        {
            // Existing wire moved to the other destination: reconnect.
            // (Dropped back on the same destination, or on a destination
            // this source may not feed, the wire simply returns.)
            _viewModel.SetRoutingLink(sourceId, fromDestination, false);
            _viewModel.SetRoutingLink(sourceId, dropDestination!, true);
            changed = true;
        }
        // SetRoutingLink already redrew optimistically (replacing the
        // preview wire atomically); only a no-change drop needs a
        // forced redraw to restore the dimmed wire and drop glow.
        EndRoutingDrag();
        if (!changed)
            RedrawRouting(force: true);
    }

    private void OnRoutingPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_routingDragging && e.Key == Key.Escape)
        {
            EndRoutingDrag();
            RedrawRouting(force: true);
            e.Handled = true;
        }
    }

    private void EndRoutingDrag()
    {
        if (_routingPreviewWire != null)
            RoutingCanvas.Children.Remove(_routingPreviewWire);
        if (_routingPreviewPort != null)
            RoutingCanvas.Children.Remove(_routingPreviewPort);
        _routingPreviewWire = null;
        _routingPreviewPort = null;
        _routingDragSource = null;
        _routingDragFromDestination = null;
        _routingDragging = false;
        _routingDropHover = null;
        RoutingGrid.ReleaseMouseCapture();
        RoutingGrid.ClearValue(CursorProperty);
        if (_routingRedrawPending)
        {
            _routingRedrawPending = false;
            RedrawRouting();
        }
    }

    // ---- drawing --------------------------------------------------------

    private string RoutingSignature()
    {
        var parts = new List<string>
        {
            $"{RoutingGrid.ActualWidth:F0}x{RoutingGrid.ActualHeight:F0}",
            _viewModel.IsBus3Available ? "B3" : "-",
            _selectedRoutingSource ?? "-"
        };
        foreach (var (sourceId, _) in RoutingSources)
        {
            var node = RoutingSourceNode(sourceId);
            parts.Add(node == null ? "?" : $"{node.ActualWidth:F0}");
            parts.Add(RoutingSourceSignalActive(sourceId) ? "1" : "0");
            foreach (var destinationId in RoutingDestinations)
                parts.Add(_viewModel.IsLinkEnabled(sourceId, destinationId) ? "1" : "0");
        }
        return string.Join("|", parts);
    }

    private void RedrawRouting(bool force = false)
    {
        if (!IsLoaded || RoutingCanvas == null)
            return;
        if (_routingDragging)
        {
            // Never rebuild the canvas under an active drag (the preview
            // wire lives there); redraw once the drag ends.
            _routingRedrawPending = true;
            return;
        }
        // Phase 2.20: skip identical rebuilds. Meter ticks and the
        // ~1s snapshot both request redraws; rebuilding every wire
        // (and restarting pulse animations) each time competed with
        // the drop redraw and made the diagram feel sluggish.
        var signature = RoutingSignature();
        if (!force && signature == _lastRoutingSignature &&
            RoutingCanvas.Children.Count > 0)
            return;
        _lastRoutingSignature = signature;
        RoutingCanvas.Children.Clear();
        _routingWireVisuals.Clear();

        foreach (var (sourceId, colorHex) in RoutingSources)
        {
            var sourceNode = RoutingSourceNode(sourceId);
            if (sourceNode == null || sourceNode.ActualWidth == 0)
                continue;
            var color = (Color)ColorConverter.ConvertFromString(colorHex);
            var anyEnabled = RoutingDestinations.Any(d =>
                MainViewModel.IsRoutingPairAllowed(sourceId, d) &&
                _viewModel.IsLinkEnabled(sourceId, d));

            // Node tint: selected = thick source-colour frame, connected
            // = source-colour frame, otherwise the plain border.
            var selected = _selectedRoutingSource == sourceId;
            sourceNode.BorderBrush = RoutingBrush(
                selected || anyEnabled ? color : Color.FromRgb(0x3A, 0x42, 0x4E));
            sourceNode.BorderThickness = new Thickness(selected ? 2 : 1);
            sourceNode.Background = selected
                ? RoutingNodeBrush(color, 0x59)
                : RoutingNodeBrush(Color.FromRgb(0x46, 0x52, 0x5E), 0x2E);

            var start = RoutingSourcePort(sourceId);

            foreach (var destinationId in RoutingDestinations)
            {
                if (!MainViewModel.IsRoutingPairAllowed(sourceId, destinationId) ||
                    !_viewModel.IsLinkEnabled(sourceId, destinationId))
                    continue; // Phase 2.19: unconnected routes are not drawn.
                var destNode = RoutingDestinationNode(destinationId);
                if (destNode == null || destNode.ActualWidth == 0)
                    continue;
                var end = RoutingDestinationPort(destinationId);
                var signal = RoutingSourceSignalActive(sourceId);
                var geometry = RoutingWireGeometry(start, end);
                var visuals = new List<UIElement>();

                // Wide invisible hit area: click toggles, drag carries
                // the wire to reconnect / disconnect.
                var hit = new Path
                {
                    Data = geometry,
                    Stroke = Brushes.Transparent,
                    StrokeThickness = 14,
                    Cursor = Cursors.Hand,
                    Tag = (sourceId, destinationId),
                    ToolTip = "ドラッグで繋ぎ替え／外す、クリックで切断"
                };
                RoutingCanvas.Children.Add(hit);
                visuals.Add(hit);

                var wire = new Path
                {
                    Data = geometry,
                    IsHitTestVisible = false,
                    Stroke = new SolidColorBrush(color),
                    StrokeThickness = selected ? 3.5 : 2.5,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    Opacity = signal ? 1.0 : 0.7
                };
                if (signal)
                {
                    // Signal is moving: the solid wire pulses (Phase 2.19
                    // replaces the flowing dashed overlay).
                    wire.BeginAnimation(UIElement.OpacityProperty,
                        new DoubleAnimation(0.55, 1.0, TimeSpan.FromSeconds(0.45))
                        {
                            AutoReverse = true,
                            RepeatBehavior = RepeatBehavior.Forever
                        });
                }
                RoutingCanvas.Children.Add(wire);
                visuals.Add(wire);

                // Port dots at both ends.
                visuals.Add(AddRoutingPort(start, color));
                visuals.Add(AddRoutingPort(end, color));
                _routingWireVisuals[(sourceId, destinationId)] = visuals;
            }
        }

        // Destination nodes glow as candidates while a source is selected
        // by click (during a drag, UpdateRoutingDropGlow owns this).
        foreach (var destinationId in RoutingDestinations)
        {
            var destNode = RoutingDestinationNode(destinationId);
            if (destNode == null)
                continue;
            var candidate = _selectedRoutingSource != null &&
                MainViewModel.IsRoutingPairAllowed(_selectedRoutingSource, destinationId);
            destNode.BorderBrush = RoutingBrush(candidate
                ? Color.FromRgb(0x81, 0x8C, 0xF8)
                : Color.FromRgb(0x3A, 0x42, 0x4E));
            destNode.BorderThickness = new Thickness(candidate ? 2 : 1);
            destNode.Background = RoutingNodeBrush(Color.FromRgb(0x5B, 0x4F, 0xB0), candidate ? (byte)0x4D : (byte)0x2E);
        }
    }

    private Ellipse AddRoutingPort(Point center, Color fill)
    {
        var port = new Ellipse
        {
            Width = 8,
            Height = 8,
            Fill = RoutingBrush(fill),
            Stroke = RoutingBrush(Color.FromRgb(0x10, 0x10, 0x12)),
            StrokeThickness = 1.5,
            IsHitTestVisible = false
        };
        Canvas.SetLeft(port, center.X - 4);
        Canvas.SetTop(port, center.Y - 4);
        RoutingCanvas.Children.Add(port);
        return port;
    }

    private static PathGeometry RoutingWireGeometry(Point start, Point end)
    {
        var dx = Math.Max(36, Math.Abs(end.X - start.X) / 2);
        var figure = new PathFigure { StartPoint = start, IsClosed = false };
        figure.Segments.Add(new BezierSegment(
            new Point(start.X + dx, start.Y),
            new Point(end.X - dx, end.Y),
            end, isStroked: true));
        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        geometry.Freeze();
        return geometry;
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        // Close every auxiliary window, not just some: the switch
        // popup is only Hide()n after showing, so leaving it open
        // (hidden) kept the process alive after exit -- the exe
        // stayed locked and could not be replaced on update.
        // Tray residence is Hide() on minimize, unaffected by this.
        _switchPopup?.Close();
        _trayPopup?.Close();
        _wiringWindow?.Close();
        _settingsWindow?.Close();
        _hotkeyService.HotkeyPressed -= OnHotkeyPressed;
        _hotkeyService.Dispose();
        _trayIconService.Dispose();
        _viewModel.Dispose();
        // Belt and braces with ShutdownMode=OnMainWindowClose:
        // exiting must always end the process.
        Application.Current.Shutdown();
    }
}
