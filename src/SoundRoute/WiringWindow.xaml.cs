using IOPath = System.IO.Path;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using SoundRoute.ViewModels;

namespace SoundRoute;

/// <summary>
/// Phase 2.26: dedicated wiring window, opened by clicking the
/// Discord / OBS destination nodes on the main window (which keeps
/// the overview diagram). Sources on the left -- the same five fixed
/// sources as the overview, in the same order (SoloCast, Wireless,
/// PCの音, キャプチャーボード, Discord相手の声; Phase 2.34), then
/// every app -- destinations (Discord / OBS) on the right;
/// drag a wire to connect, drag an existing wire to reconnect or
/// disconnect, click source-then-destination or click a wire as a
/// fallback. Only connected routes are drawn (solid wires in source
/// colours, pulsing while signal moves), same rules as the overview.
///
/// App wires are real: connecting an app points its per-app output at
/// Voicemeeter VAIO (Discord app: AUX, so the call voice stays
/// separated) and enables that strip's B1/B2 send; disconnecting
/// returns it to the default output (see MainViewModel.SetAppWire).
/// Mic Gain/Comp sliders live at the bottom of this window.
/// </summary>
public partial class WiringWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly DispatcherTimer _refreshTimer;

    private sealed record SourceState(
        string Key,
        string Label,
        string Detail,
        string ColorHex,
        ImageSource? Icon,
        bool CanConnectDiscord,
        bool CanConnectStream,
        bool CanConnectBus3,
        bool ConnectedDiscord,
        bool ConnectedStream,
        bool ConnectedBus3,
        bool SignalActive);

    private static readonly string[] Destinations = ["discord", "streammix", "bus3"];

    private static readonly string[] AppPalette =
        ["#4ADE80", "#38BDF8", "#F472B6", "#FBBF24", "#A78BFA", "#FB923C", "#2DD4BF", "#F87171"];

    private readonly Dictionary<string, Button> _sourceNodes = new();
    private readonly Dictionary<(string, string), List<UIElement>> _wireVisuals = new();
    private List<SourceState> _sources = new();
    private string? _nodeSignature;
    private string? _wireSignature;
    private string? _selectedSource;
    private MixDestinationViewModel? _editingDestination;

    // Drag state (same pattern as the main overview diagram).
    private string? _dragSource;
    private string? _dragFromDestination;
    private Point _dragStart;
    private bool _dragging;
    private string? _dropHover;
    private Path? _previewWire;
    private Ellipse? _previewPort;
    private bool _redrawPending;
    private bool _suppressClick;

    private static readonly Dictionary<Color, SolidColorBrush> BrushCache = new();

    private static SolidColorBrush BrushFor(Color color)
    {
        if (!BrushCache.TryGetValue(color, out var brush))
        {
            brush = new SolidColorBrush(color);
            brush.Freeze();
            BrushCache[color] = brush;
        }
        return brush;
    }

    // Phase 2.32: node surfaces are vertical gradients (tint bleeding
    // from the top into near-black), matching BrushNodeGrad, instead of
    // the flat solid fills the redraw used to stamp over the style.
    private static readonly Dictionary<(Color, byte), LinearGradientBrush> NodeBrushCache = new();

    private static LinearGradientBrush NodeBrush(Color tint, byte alpha)
    {
        if (!NodeBrushCache.TryGetValue((tint, alpha), out var brush))
        {
            brush = new LinearGradientBrush(
                Color.FromArgb(alpha, tint.R, tint.G, tint.B),
                Color.FromRgb(0x0C, 0x0F, 0x14), 90);
            brush.GradientStops.Insert(1,
                new GradientStop(Color.FromRgb(0x16, 0x1B, 0x23), 0.55));
            brush.Freeze();
            NodeBrushCache[(tint, alpha)] = brush;
        }
        return brush;
    }

    public WiringWindow(MainViewModel viewModel, string? focusDestination = null)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        // Phase 5.15: the clicked destination is no longer kept as a
        // selection/highlight -- it did nothing. focusDestination is
        // accepted for call-site compatibility and ignored.
        _ = focusDestination;
        BuildDestinationEditUi();

        _viewModel.RoutingVisualChanged += OnRoutingVisualChanged;
        // App list / connection state can also change via the 1s
        // session poll without a routing event; refresh on a timer
        // too (signature-guarded, so idle ticks cost nothing).
        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _refreshTimer.Tick += (_, _) => Refresh();
        _refreshTimer.Start();

        PreviewKeyDown += OnPreviewKeyDown;
        StateChanged += OnWindowStateChanged;
        Loaded += (_, _) => Refresh(force: true);
        Closed += (_, _) =>
        {
            _refreshTimer.Stop();
            _viewModel.RoutingVisualChanged -= OnRoutingVisualChanged;
        };
    }

    /// <summary>Bring the already-open window forward. Phase 5.15:
    /// no destination selection state any more (highlight only, no
    /// function -- removed at the user's question).</summary>
    public void FocusDestination(string? destinationId)
    {
        _ = destinationId;
        Refresh(force: true);
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
    }

    private void OnRoutingVisualChanged(object? sender, EventArgs e) => Refresh();

    // ---- caption buttons (custom title bar) ---------------------------

    private void OnMinimizeClick(object sender, RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void OnMaximizeRestoreClick(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        var maximized = WindowState == WindowState.Maximized;
        MaximizeGlyph.Text = maximized ? "\uE923" : "\uE922";
        // Maximized windows overhang the screen edge by the resize
        // border; pad the root so nothing is clipped, square corners.
        RootBorder.Margin = new Thickness(maximized ? 8 : 4);
        RootBorder.CornerRadius = new CornerRadius(maximized ? 0 : 16);
        Refresh(force: true);
    }

    // ---- source states -------------------------------------------------

    private List<SourceState> BuildSourceStates()
    {
        // Phase 2.34: the five fixed sources match the main overview
        // diagram (same keys, order and colours). PCの音 is the VAIO
        // strip aggregate; Discord相手の声 is the Discord app itself
        // (always listed -- disabled with 「Discord未起動」 when
        // Discord has no session, instead of vanishing). The app
        // breakdown below excludes Discord, which this node covers.
        var discordVoice = _viewModel.GetDiscordVoiceWiringSource();
        var states = new List<SourceState>
        {
            new("solocast", _viewModel.SoloCast.DisplayName, "マイク", "#A78BFA", null,
                true, true, true,
                _viewModel.IsLinkEnabled("solocast", "discord"),
                _viewModel.IsLinkEnabled("solocast", "streammix"),
                _viewModel.IsLinkEnabled("solocast", "bus3"),
                _viewModel.SoloCast.IsSignalActive),
            new("wireless", _viewModel.Wireless.DisplayName, "マイク", "#F472B6", null,
                true, true, true,
                _viewModel.IsLinkEnabled("wireless", "discord"),
                _viewModel.IsLinkEnabled("wireless", "streammix"),
                _viewModel.IsLinkEnabled("wireless", "bus3"),
                _viewModel.Wireless.IsSignalActive),
            new("pcapps", _viewModel.PcAppsSourceLabel, "アプリ全部の音", "#4ADE80", null,
                true, true, true,
                _viewModel.IsLinkEnabled("pcapps", "discord"),
                _viewModel.IsLinkEnabled("pcapps", "streammix"),
                _viewModel.IsLinkEnabled("pcapps", "bus3"),
                _viewModel.PcApps.IsSignalActive),
            new("capture", _viewModel.Capture.DisplayName, "キャプチャーボード", "#38BDF8", null,
                true, true, true,
                _viewModel.IsLinkEnabled("capture", "discord"),
                _viewModel.IsLinkEnabled("capture", "streammix"),
                _viewModel.IsLinkEnabled("capture", "bus3"),
                _viewModel.Capture.IsSignalActive),
            discordVoice != null
                ? new SourceState("discordvoice", discordVoice.Label,
                    discordVoice.Detail, "#FBBF24", discordVoice.Icon,
                    // Never back into Discord (loop), OBS only.
                    false, discordVoice.CanRoute, discordVoice.CanRoute,
                    false, discordVoice.ConnectedStream, discordVoice.ConnectedBus3,
                    discordVoice.IsPlaying)
                : new SourceState("discordvoice",
                    _viewModel.DiscordVoiceSourceLabel, "Discord未起動",
                    "#FBBF24", null,
                    false, false, false,
                    false,
                    // A leftover strip wire stays visible (and can be
                    // pulled off) even while Discord is closed.
                    _viewModel.IsLinkEnabled("discordvoice", "streammix"),
                    _viewModel.IsLinkEnabled("discordvoice", "bus3"),
                    false)
        };
        foreach (var app in _viewModel.GetWiringAppSources())
        {
            states.Add(new SourceState(
                "app:" + app.AppKey,
                app.Label,
                app.Detail,
                app.IsDiscordApp ? "#FBBF24" : AppColor(app.AppKey),
                app.Icon,
                app.CanRoute && !app.IsDiscordApp,
                app.CanRoute,
                app.CanRoute,
                app.ConnectedDiscord,
                app.ConnectedStream,
                app.ConnectedBus3,
                app.IsPlaying));
        }
        return states;
    }

    private static string AppColor(string appKey)
    {
        var hash = 0;
        foreach (var ch in appKey)
            hash = hash * 31 + char.ToLowerInvariant(ch);
        return AppPalette[Math.Abs(hash) % AppPalette.Length];
    }

    private SourceState? StateOf(string key) =>
        _sources.FirstOrDefault(s => s.Key == key);

    private static bool IsConnected(SourceState state, string destinationId) =>
        destinationId switch
        {
            "discord" => state.ConnectedDiscord,
            "bus3" => state.ConnectedBus3,
            _ => state.ConnectedStream
        };

    private static bool CanConnect(SourceState state, string destinationId) =>
        destinationId switch
        {
            "discord" => state.CanConnectDiscord,
            "bus3" => state.CanConnectBus3,
            _ => state.CanConnectStream
        };

    /// <summary>Apply one wire change through the view model (fixed
    /// sources write the Voicemeeter B1/B2 sends; apps also move
    /// their per-app output endpoint).</summary>
    private bool ApplyConnection(string sourceKey, string destinationId, bool enabled)
    {
        if (sourceKey.StartsWith("app:", StringComparison.Ordinal))
            return _viewModel.SetAppWire(sourceKey[4..], destinationId, enabled);
        // Phase 2.34: Discord相手の声 also moves the Discord app onto
        // AUX (or clears a leftover wire while Discord is closed).
        if (sourceKey == "discordvoice")
            return _viewModel.SetDiscordVoiceWire(destinationId, enabled);
        _viewModel.SetRoutingLink(sourceKey, destinationId, enabled);
        return true;
    }

    // ---- node building / drawing ---------------------------------------

    private void Refresh(bool force = false)
    {
        if (!IsLoaded)
            return;
        if (_dragging)
        {
            _redrawPending = true;
            return;
        }

        _sources = BuildSourceStates();
        var nodeSignature = string.Join("\n", _sources.Select(s =>
            $"{s.Key}|{s.Label}|{s.Detail}|{s.CanConnectDiscord}|{s.CanConnectStream}"));
        if (force || nodeSignature != _nodeSignature)
        {
            _nodeSignature = nodeSignature;
            RebuildSourceNodes();
            force = true;
        }
        RedrawWires(force);
    }

    private void RebuildSourceNodes()
    {
        SourceStack.Children.Clear();
        _sourceNodes.Clear();
        foreach (var state in _sources)
        {
            var color = (Color)ColorConverter.ConvertFromString(state.ColorHex);
            var content = new Grid();
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            if (state.Icon != null)
            {
                var iconBorder = new Border
                {
                    Width = 26,
                    Height = 26,
                    CornerRadius = new CornerRadius(8),
                    Background = NodeBrush(Color.FromRgb(0x55, 0x60, 0x6C), 0x66),
                    BorderBrush = BrushFor(Color.FromRgb(0x55, 0x60, 0x6C)),
                    BorderThickness = new Thickness(1),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 8, 0),
                    Child = new Image
                    {
                        Source = state.Icon,
                        Width = 19,
                        Height = 19,
                        Stretch = Stretch.Uniform
                    }
                };
                RenderOptions.SetBitmapScalingMode(
                    (Image)iconBorder.Child, BitmapScalingMode.HighQuality);
                Grid.SetColumn(iconBorder, 0);
                content.Children.Add(iconBorder);
            }
            else
            {
                var dot = new Ellipse
                {
                    Width = 10,
                    Height = 10,
                    Fill = BrushFor(color),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(4, 0, 10, 0)
                };
                Grid.SetColumn(dot, 0);
                content.Children.Add(dot);
            }

            var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            texts.Children.Add(new TextBlock
            {
                Text = state.Label,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                // Phase 2.27: wrap in full, never ellipsis (見切れNG).
                TextWrapping = TextWrapping.Wrap
            });
            texts.Children.Add(new TextBlock
            {
                Text = state.Detail,
                FontSize = 9.5,
                Foreground = BrushFor(Color.FromRgb(0xA9, 0xB3, 0xBD)),
                // Phase 2.27: wrap in full, never ellipsis (見切れNG).
                TextWrapping = TextWrapping.Wrap
            });
            Grid.SetColumn(texts, 1);
            content.Children.Add(texts);

            var node = new Button
            {
                Tag = state.Key,
                // MinHeight (not fixed Height) so wrapped label/detail
                // lines are never clipped.
                MinHeight = 48,
                Margin = new Thickness(0, 0, 0, 8),
                Style = (Style)FindResource("RoutingNodeButtonStyle"),
                Content = content,
                ToolTip = state.CanConnectDiscord || state.CanConnectStream || state.CanConnectBus3
                    ? "ドラッグで結ぶ"
                    : state.Detail
            };
            node.Click += OnSourceClick;
            _sourceNodes[state.Key] = node;
            SourceStack.Children.Add(node);
        }
        // Phase 2.34: five fixed sources are always listed; the hint
        // is about the app breakdown below them being empty.
        if (!_sources.Any(s => s.Key.StartsWith("app:", StringComparison.Ordinal)))
        {
            SourceStack.Children.Add(new TextBlock
            {
                Text = "再生中のアプリが並びます",
                FontSize = 10.5,
                Foreground = BrushFor(Color.FromRgb(0xA9, 0xB3, 0xBD)),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(2, 4, 0, 0)
            });
        }
    }

    private Button? DestinationNode(string destinationId) => destinationId switch
    {
        "discord" => DestNodeDiscord,
        "streammix" => DestNodeStreamMix,
        "bus3" => DestNodeBus3,
        _ => null
    };

    // Phase 5.15: wires leave from a fixed gutter just right of the
    // source list instead of each node's right edge. While scrolling,
    // the port Y follows the node but clamps inside the viewport, so
    // a connected-but-scrolled-away source still shows its wire
    // ending at the top/bottom of the gutter (hollow port) instead
    // of the wire vanishing or crossing the node list.
    private double GutterX => SourceScroll.ActualWidth + 8;

    private Point SourcePort(string sourceKey, out bool clamped)
    {
        var node = _sourceNodes[sourceKey];
        var center = node.TranslatePoint(
            new Point(0, node.ActualHeight / 2), WiringGrid);
        var y = Math.Clamp(center.Y, 16, Math.Max(16, WiringGrid.ActualHeight - 16));
        clamped = Math.Abs(y - center.Y) > 0.5;
        return new Point(GutterX, y);
    }

    private Point SourcePort(string sourceKey) => SourcePort(sourceKey, out _);

    private Point DestinationPort(string destinationId)
    {
        var node = DestinationNode(destinationId)!;
        return node.TranslatePoint(new Point(0, node.ActualHeight / 2), WiringGrid);
    }

    private string WireSignature()
    {
        var parts = new List<string>
        {
            $"{WiringGrid.ActualWidth:F0}x{WiringGrid.ActualHeight:F0}",
            $"{SourceScroll.VerticalOffset:F0}",
            _selectedSource ?? "-"
        };
        foreach (var state in _sources)
        {
            parts.Add(state.Key);
            parts.Add(state.ConnectedDiscord ? "1" : "0");
            parts.Add(state.ConnectedStream ? "1" : "0");
            parts.Add(state.ConnectedBus3 ? "1" : "0");
            parts.Add(state.SignalActive ? "1" : "0");
        }
        return string.Join("|", parts);
    }

    private void RedrawWires(bool force = false)
    {
        if (!IsLoaded || WiringCanvas == null)
            return;
        if (_dragging)
        {
            _redrawPending = true;
            return;
        }
        var signature = WireSignature();
        if (!force && signature == _wireSignature && WiringCanvas.Children.Count > 0)
            return;
        _wireSignature = signature;
        WiringCanvas.Children.Clear();
        _wireVisuals.Clear();
        // Wires never cross the source list / scrollbar.
        WiringCanvas.Clip = new RectangleGeometry(new Rect(
            GutterX - 7, 0,
            Math.Max(0, WiringGrid.ActualWidth - GutterX + 7),
            WiringGrid.ActualHeight));
        var gutter = new Line
        {
            X1 = GutterX, X2 = GutterX, Y1 = 8,
            Y2 = Math.Max(8, WiringGrid.ActualHeight - 8),
            Stroke = BrushFor(Color.FromRgb(0x2C, 0x34, 0x3D)),
            StrokeThickness = 1,
            IsHitTestVisible = false
        };
        WiringCanvas.Children.Add(gutter);

        foreach (var state in _sources)
        {
            if (!_sourceNodes.TryGetValue(state.Key, out var node))
                continue;
            var color = (Color)ColorConverter.ConvertFromString(state.ColorHex);
            var anyConnected = state.ConnectedDiscord || state.ConnectedStream || state.ConnectedBus3;
            var selected = _selectedSource == state.Key;
            node.BorderBrush = BrushFor(
                selected || anyConnected ? color : Color.FromRgb(0x3A, 0x42, 0x4E));
            node.BorderThickness = new Thickness(selected ? 2 : 1);
            node.Background = selected
                ? NodeBrush(color, 0x59)
                : NodeBrush(Color.FromRgb(0x46, 0x52, 0x5E), 0x2E);
            node.Opacity = state.CanConnectDiscord || state.CanConnectStream || state.CanConnectBus3 ? 1.0 : 0.55;

            if (!anyConnected)
                continue;
            var start = SourcePort(state.Key, out var clamped);
            foreach (var destinationId in Destinations)
            {
                if (!IsConnected(state, destinationId))
                    continue;
                var destNode = DestinationNode(destinationId);
                if (destNode == null || destNode.ActualWidth == 0)
                    continue;
                var end = DestinationPort(destinationId);
                var geometry = WireGeometry(start, end);
                var visuals = new List<UIElement>();

                var hit = new Path
                {
                    Data = geometry,
                    Stroke = Brushes.Transparent,
                    StrokeThickness = 14,
                    Cursor = Cursors.Hand,
                    Tag = (state.Key, destinationId),
                    ToolTip = "ドラッグで繋ぎ替え／外す、クリックで切断"
                };
                WiringCanvas.Children.Add(hit);
                visuals.Add(hit);

                var wire = new Path
                {
                    Data = geometry,
                    IsHitTestVisible = false,
                    Stroke = new SolidColorBrush(color),
                    StrokeThickness = selected ? 3.5 : 2.5,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    Opacity = state.SignalActive ? 1.0 : 0.7
                };
                if (state.SignalActive)
                {
                    wire.BeginAnimation(OpacityProperty,
                        new DoubleAnimation(0.55, 1.0, TimeSpan.FromSeconds(0.45))
                        {
                            AutoReverse = true,
                            RepeatBehavior = RepeatBehavior.Forever
                        });
                }
                WiringCanvas.Children.Add(wire);
                visuals.Add(wire);
                visuals.Add(AddPort(start, color, hollow: clamped));
                visuals.Add(AddPort(end, color));
                _wireVisuals[(state.Key, destinationId)] = visuals;
            }
        }

        // Destination emphasis only while a source is selected
        // (click fallback candidates). No idle selection frame.
        foreach (var destinationId in Destinations)
        {
            var destNode = DestinationNode(destinationId);
            if (destNode == null)
                continue;
            var selectedState = _selectedSource != null ? StateOf(_selectedSource) : null;
            var candidate = selectedState != null && CanConnect(selectedState, destinationId);
            destNode.BorderBrush = BrushFor(candidate
                ? Color.FromRgb(0x81, 0x8C, 0xF8)
                : Color.FromRgb(0x3A, 0x42, 0x4E));
            destNode.BorderThickness = new Thickness(candidate ? 2 : 1);
            destNode.Background = NodeBrush(Color.FromRgb(0x5B, 0x4F, 0xB0), candidate ? (byte)0x4D : (byte)0x2E);
        }
    }

    private Ellipse AddPort(Point center, Color fill, bool hollow = false)
    {
        var port = new Ellipse
        {
            Width = 8,
            Height = 8,
            // Hollow = source is scrolled out of view; the wire is
            // parked at the gutter end until it scrolls back.
            Fill = hollow ? Brushes.Transparent : BrushFor(fill),
            Stroke = hollow
                ? BrushFor(fill)
                : BrushFor(Color.FromRgb(0x10, 0x10, 0x12)),
            StrokeThickness = 1.5,
            IsHitTestVisible = false
        };
        Canvas.SetLeft(port, center.X - 4);
        Canvas.SetTop(port, center.Y - 4);
        WiringCanvas.Children.Add(port);
        return port;
    }

    private static PathGeometry WireGeometry(Point start, Point end)
    {
        var dx = Math.Max(40, Math.Abs(end.X - start.X) / 2);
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

    private void OnWiringGridSizeChanged(object sender, SizeChangedEventArgs e) =>
        Refresh(force: true);

    private void OnSourceScrollChanged(object sender, ScrollChangedEventArgs e) =>
        RedrawWires(force: true);

    // ---- click fallback -------------------------------------------------

    private void OnSourceClick(object sender, RoutedEventArgs e)
    {
        if (_suppressClick)
        {
            _suppressClick = false;
            return;
        }
        if (sender is not Button { Tag: string sourceKey })
            return;
        _selectedSource = _selectedSource == sourceKey ? null : sourceKey;
        RedrawWires(force: true);
    }

    private void OnDestinationClick(object sender, RoutedEventArgs e)
    {
        if (_suppressClick)
        {
            _suppressClick = false;
            return;
        }
        if (sender is not Button { Tag: string destinationId })
            return;
        // Phase 5.15: clicking a destination alone does nothing
        // (selection was highlight-only). It only completes the
        // click fallback after a source was clicked; name/icon
        // editing is right-click / double-click.
        if (_selectedSource != null && StateOf(_selectedSource) is { } state)
        {
            var nowConnected = !IsConnected(state, destinationId);
            if (!nowConnected || CanConnect(state, destinationId))
                ApplyConnection(_selectedSource, destinationId, nowConnected);
            _selectedSource = null;
        }
        Refresh(force: true);
    }

    // ---- drag to connect / reconnect / disconnect -----------------------

    private void OnWiringPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || _dragging)
            return;

        string? sourceKey = null;
        string? fromDestination = null;
        for (var current = e.OriginalSource as DependencyObject;
             current != null && !ReferenceEquals(current, WiringGrid);
             current = VisualTreeHelper.GetParent(current))
        {
            if (current is Path { Tag: (string wireSource, string wireDestination) })
            {
                sourceKey = wireSource;
                fromDestination = wireDestination;
                break;
            }
            if (current is Button { Tag: string nodeTag } &&
                _sourceNodes.ContainsKey(nodeTag))
            {
                sourceKey = nodeTag;
                break;
            }
            // Scrollbar of the source list: leave it alone.
            if (current is System.Windows.Controls.Primitives.ScrollBar)
                return;
        }
        if (sourceKey == null)
            return;

        _dragSource = sourceKey;
        _dragFromDestination = fromDestination;
        _dragStart = e.GetPosition(WiringGrid);
        _dragging = false;
        _dropHover = null;
    }

    private void OnWiringPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragSource == null)
            return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            if (!_dragging)
                _dragSource = _dragFromDestination = null;
            return;
        }

        var position = e.GetPosition(WiringGrid);
        if (!_dragging)
        {
            if (Math.Abs(position.X - _dragStart.X) <
                    SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(position.Y - _dragStart.Y) <
                    SystemParameters.MinimumVerticalDragDistance)
                return;
            BeginDrag();
        }

        UpdateDrag(position);
        e.Handled = true;
    }

    private void BeginDrag()
    {
        _dragging = true;
        _selectedSource = null;
        WiringGrid.CaptureMouse();
        WiringGrid.Cursor = Cursors.Hand;

        if (_dragFromDestination != null &&
            _wireVisuals.TryGetValue((_dragSource!, _dragFromDestination), out var visuals))
            foreach (var visual in visuals)
                visual.Opacity = 0.15;

        var state = StateOf(_dragSource!);
        var color = state != null
            ? (Color)ColorConverter.ConvertFromString(state.ColorHex)
            : Colors.White;
        _previewWire = new Path
        {
            IsHitTestVisible = false,
            Stroke = BrushFor(color),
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
        _previewPort = new Ellipse
        {
            Width = 12,
            Height = 12,
            Fill = new SolidColorBrush(color),
            Stroke = Brushes.White,
            StrokeThickness = 2,
            IsHitTestVisible = false
        };
        WiringCanvas.Children.Add(_previewWire);
        WiringCanvas.Children.Add(_previewPort);
        UpdateDrag(_dragStart);
    }

    private void UpdateDrag(Point position)
    {
        if (_dragSource == null || _previewWire == null || _previewPort == null)
            return;

        _dropHover = DestinationAt(position);
        var end = _dropHover != null ? DestinationPort(_dropHover) : position;
        _previewWire.Data = WireGeometry(SourcePort(_dragSource), end);
        Canvas.SetLeft(_previewPort, end.X - 6);
        Canvas.SetTop(_previewPort, end.Y - 6);
        UpdateDropGlow();
    }

    private void UpdateDropGlow()
    {
        var state = _dragSource != null ? StateOf(_dragSource) : null;
        foreach (var destinationId in Destinations)
        {
            var node = DestinationNode(destinationId);
            if (node == null || state == null)
                continue;
            var droppable = CanConnect(state, destinationId);
            var hovered = droppable && _dropHover == destinationId;
            // Phase 2.33: rose glow = dropping here disconnects.
            var disconnecting = hovered && _dragFromDestination == null &&
                IsConnected(state, destinationId);
            node.BorderBrush = new SolidColorBrush(disconnecting
                ? Color.FromRgb(0xFD, 0xA4, 0xAF)
                : hovered
                    ? Color.FromRgb(0xC7, 0xD2, 0xFE)
                    : droppable
                        ? Color.FromRgb(0x81, 0x8C, 0xF8)
                        : Color.FromRgb(0x3A, 0x42, 0x4E));
            node.BorderThickness = new Thickness(hovered ? 3 : droppable ? 2 : 1);
            node.Background = NodeBrush(
                disconnecting
                    ? Color.FromRgb(0xF4, 0x3F, 0x5E)
                    : Color.FromRgb(0x81, 0x8C, 0xF8),
                hovered ? (byte)0x66 : droppable ? (byte)0x38 : (byte)0x2E);
        }
    }

    private string? DestinationAt(Point position)
    {
        foreach (var destinationId in Destinations)
        {
            var node = DestinationNode(destinationId);
            if (node == null || node.ActualWidth == 0)
                continue;
            var topLeft = node.TranslatePoint(new Point(0, 0), WiringGrid);
            var bounds = new Rect(topLeft.X - 8, topLeft.Y - 8,
                node.ActualWidth + 16, node.ActualHeight + 16);
            if (bounds.Contains(position))
                return destinationId;
        }
        return null;
    }

    private void OnWiringPreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragSource == null || e.ChangedButton != MouseButton.Left)
            return;

        var sourceKey = _dragSource;
        var fromDestination = _dragFromDestination;
        var wasDragging = _dragging;
        var dropDestination = wasDragging
            ? DestinationAt(e.GetPosition(WiringGrid))
            : null;
        // Keep the preview wire until the real wire replaces it in the
        // same redraw (no blank gap), as on the main diagram.
        if (wasDragging)
            _dragging = false;
        else
            EndDrag();

        if (!wasDragging)
        {
            if (fromDestination != null)
            {
                ApplyConnection(sourceKey, fromDestination, false);
                e.Handled = true;
                Refresh(force: true);
            }
            return;
        }

        _suppressClick = true;
        Dispatcher.BeginInvoke(() => _suppressClick = false,
            DispatcherPriority.Background);
        e.Handled = true;

        var state = StateOf(sourceKey);
        var droppable = dropDestination != null && state != null &&
                        CanConnect(state, dropDestination);
        var changed = false;
        if (fromDestination == null)
        {
            if (droppable)
            {
                // Phase 2.33: re-wiring an already-connected pair
                // disconnects it (toggle), same as the main diagram.
                changed = ApplyConnection(sourceKey, dropDestination!,
                    !IsConnected(state!, dropDestination!));
            }
        }
        else if (!droppable && dropDestination == null)
        {
            changed = ApplyConnection(sourceKey, fromDestination, false);
        }
        else if (droppable && dropDestination != fromDestination)
        {
            ApplyConnection(sourceKey, fromDestination, false);
            changed = ApplyConnection(sourceKey, dropDestination!, true);
        }
        EndDrag();
        Refresh(force: true);
        _ = changed;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_dragging && e.Key == Key.Escape)
        {
            EndDrag();
            Refresh(force: true);
            e.Handled = true;
        }
    }

    // ---- Phase 5.15: destination name / icon editing ------------------

    private static readonly (string Kind, string Label, string Glyph)[] IconPresets =
    [
        ("", "自動", ""),
        ("none", "なし", ""),
        ("discord", "Discord", ""),
        ("speaker", "スピーカー", "\uE767"),
        ("mic", "マイク", "\uE720"),
        ("video", "動画", "\uE714"),
        ("phone", "通話", "\uE717"),
        ("game", "ゲーム", "\uE7FC"),
        ("music", "音楽", "\uE8D6"),
        ("record", "録画", "\uE7C8"),
        ("headphone", "ヘッドホン", "\uE7F6")
    ];

    private void BuildDestinationEditUi()
    {
        foreach (var destinationId in Destinations)
        {
            var node = DestinationNode(destinationId);
            if (node == null)
                continue;
            node.ToolTip = "ドラッグで結ぶ／右クリックで名前・アイコンを変更";
            var menu = new ContextMenu();
            var item = new MenuItem { Header = "名前・アイコンを変更" };
            var id = destinationId;
            item.Click += (_, _) => OpenDestinationEditor(id);
            menu.Items.Add(item);
            node.ContextMenu = menu;
            node.MouseDoubleClick += (_, _) => OpenDestinationEditor(id);
        }
        foreach (var (kind, label, glyph) in IconPresets)
        {
            var content = new StackPanel { Orientation = Orientation.Horizontal };
            if (glyph.Length > 0)
                content.Children.Add(new TextBlock
                {
                    Text = glyph,
                    FontFamily = new FontFamily("Segoe MDL2 Assets"),
                    FontSize = 13,
                    Margin = new Thickness(0, 0, 5, 0),
                    VerticalAlignment = VerticalAlignment.Center
                });
            content.Children.Add(new TextBlock
            {
                Text = label,
                VerticalAlignment = VerticalAlignment.Center
            });
            var button = new Button
            {
                Content = content,
                Tag = kind,
                Style = (Style)FindResource("GhostButtonStyle"),
                Padding = new Thickness(9, 4, 9, 4),
                Margin = new Thickness(0, 0, 6, 6)
            };
            button.Click += OnIconPresetClick;
            DestIconPresets.Children.Add(button);
        }
    }

    private void OpenDestinationEditor(string destinationId)
    {
        _editingDestination = _viewModel.MixDestinations.FirstOrDefault(d =>
            string.Equals(d.DestinationId, destinationId,
                StringComparison.OrdinalIgnoreCase));
        if (_editingDestination == null)
            return;
        DestEditOverlay.DataContext = _editingDestination;
        DestEditOverlay.Visibility = Visibility.Visible;
        DestEditName.Focus();
        DestEditName.SelectAll();
    }

    private void CloseDestinationEditor()
    {
        DestEditOverlay.Visibility = Visibility.Collapsed;
        DestEditOverlay.DataContext = null;
        _editingDestination = null;
        Refresh(force: true);
    }

    private void OnDestEditCloseClick(object sender, RoutedEventArgs e) =>
        CloseDestinationEditor();

    private void OnDestEditBackdropClick(object sender, MouseButtonEventArgs e) =>
        CloseDestinationEditor();

    private void OnIconPresetClick(object sender, RoutedEventArgs e)
    {
        if (_editingDestination != null &&
            sender is Button { Tag: string kind })
            _editingDestination.IconKind = kind;
    }

    private void OnDestIconPickImageClick(object sender, RoutedEventArgs e)
    {
        if (_editingDestination == null)
            return;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "送信先アイコンの画像を選ぶ",
            Filter = "画像ファイル|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.ico"
        };
        if (dialog.ShowDialog(this) != true)
            return;
        try
        {
            // Copy into %APPDATA%\SoundRoute\icons so the icon keeps
            // working after the original file moves.
            var dir = IOPath.Combine(
                Environment.GetFolderPath(
                    Environment.SpecialFolder.ApplicationData),
                "SoundRoute", "icons");
            System.IO.Directory.CreateDirectory(dir);
            var fileName = _editingDestination.BusLabel.ToLowerInvariant() +
                IOPath.GetExtension(dialog.FileName).ToLowerInvariant();
            System.IO.File.Copy(dialog.FileName, IOPath.Combine(dir, fileName),
                overwrite: true);
            _editingDestination.IconFile = fileName;
            _editingDestination.IconKind = "custom";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this,
                "画像を取り込めませんでした: " + ex.Message,
                "SoundRoute", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void EndDrag()
    {
        if (_previewWire != null)
            WiringCanvas.Children.Remove(_previewWire);
        if (_previewPort != null)
            WiringCanvas.Children.Remove(_previewPort);
        _previewWire = null;
        _previewPort = null;
        _dragSource = null;
        _dragFromDestination = null;
        _dragging = false;
        _dropHover = null;
        WiringGrid.ReleaseMouseCapture();
        WiringGrid.ClearValue(CursorProperty);
        if (_redrawPending)
        {
            _redrawPending = false;
            Refresh();
        }
    }
}
