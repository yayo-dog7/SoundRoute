using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SoundRoute.Models;
using SoundRoute.Services;

namespace SoundRoute.ViewModels;

public sealed class DeviceCardViewModel : ObservableObject
{
    private string _displayName = string.Empty;
    private string _subtitle = string.Empty;
    private string _endpointId = string.Empty;
    private double _meterLevel;
    private double _volumePercent;
    private bool _isMuted;
    private bool _isConnected;
    private string _statusReason = string.Empty;
    private bool _isDefault;
    private bool _isDefaultComm;
    private bool _isSignalActive;
    private bool _isCurrentPath;
    private bool _isExpandedByUser;
    private bool _isSelectedSource;
    private bool _isDestinationCandidate;
    private bool _isConnectedToSelected;
    private ImageSource? _customImage;

    // Phase 2.5 mixer channel: user fader/mute edits go through callbacks
    // wired by MainViewModel (optimistic UI + async apply + rollback).
    internal Action<DeviceCardViewModel, double, double, int>? VolumeChangedCallback { get; set; }
    internal Action<DeviceCardViewModel, string>? RenameCallback { get; set; }
    internal Action<DeviceCardViewModel>? HideCallback { get; set; }

    private bool _isEditingName;
    private string _editableName = string.Empty;
    private bool _isHidden;
    private bool _isSelectionDisabled;
    private string _selectionDisabledText = string.Empty;

    public ICommand BeginRenameCommand { get; }
    public ICommand CommitRenameCommand { get; }
    public ICommand CancelRenameCommand { get; }
    public ICommand HideCommand { get; }

    public bool IsEditingName
    {
        get => _isEditingName;
        private set => SetProperty(ref _isEditingName, value);
    }

    public string EditableName
    {
        get => _editableName;
        set => SetProperty(ref _editableName, value);
    }

    /// <summary>Phase 2.15: channel hidden entirely (persisted). Replaces
    /// the Phase 2.6 fold-to-one-row behaviour.</summary>
    public bool IsHidden
    {
        get => _isHidden;
        set => SetProperty(ref _isHidden, value);
    }

    /// <summary>Safety: the currently selected (default) device cannot be
    /// hidden, so the live route is always visible.</summary>
    public bool CanHide => !IsDefault;

    /// <summary>Phase 5.8: card shown but not selectable as the default
    /// device (INZONE Buds while both buds are in the case / the dongle
    /// does not answer). Click and hotkey cycle are
    /// blocked in SwitchDefaultByCard / CyclePlaybackDevice; rename,
    /// hide, drag reorder and the fader keep working so the volume can
    /// still be preset.</summary>
    public bool IsSelectionDisabled
    {
        get => _isSelectionDisabled;
        set
        {
            if (SetProperty(ref _isSelectionDisabled, value))
                OnPropertyChanged(nameof(HasSelectionDisabledText));
        }
    }

    /// <summary>Short reason shown on the card while selection is
    /// disabled (ケース収納中 / 未接続). Empty otherwise.</summary>
    public string SelectionDisabledText
    {
        get => _selectionDisabledText;
        set
        {
            if (SetProperty(ref _selectionDisabledText, value))
                OnPropertyChanged(nameof(HasSelectionDisabledText));
        }
    }

    public bool HasSelectionDisabledText =>
        IsSelectionDisabled && !string.IsNullOrEmpty(SelectionDisabledText);

    /// <summary>Accent colour for the card icon (known slots keep their colour).</summary>
    public string AccentHex { get; init; } = "#4ADE80";

    /// <summary>Unsmoothed/smoothed raw peak (0..1) before dB display scaling.</summary>
    public double RawPeak { get; set; }
    internal Action<DeviceCardViewModel, bool, bool, int>? MuteToggledCallback { get; set; }
    private bool _suppressVolumeCallback;
    private double _lastConfirmedVolumePercent;
    private DateTime _lastUserEditUtc = DateTime.MinValue;
    private int _volumeSeq;
    private int _muteSeq;

    public int CurrentVolumeSeq => Volatile.Read(ref _volumeSeq);
    public int CurrentMuteSeq => Volatile.Read(ref _muteSeq);

    public ICommand ToggleMuteCommand { get; }

    public DeviceCardViewModel()
    {
        ToggleExpandedCommand = new RelayCommand(_ => IsExpandedByUser = !IsExpandedByUser);
        BeginRenameCommand = new RelayCommand(_ =>
        {
            EditableName = DisplayName;
            IsEditingName = true;
        });
        CommitRenameCommand = new RelayCommand(_ =>
        {
            var name = EditableName.Trim();
            IsEditingName = false;
            if (name.Length == 0 || name == DisplayName) return;
            DisplayName = name;
            RenameCallback?.Invoke(this, name);
        });
        CancelRenameCommand = new RelayCommand(_ => IsEditingName = false);
        HideCommand = new RelayCommand(_ => HideCallback?.Invoke(this));
        ToggleMuteCommand = new RelayCommand(_ =>
        {
            var previous = _isMuted;
            var target = !previous;
            _lastUserEditUtc = DateTime.UtcNow;
            IsMuted = target;
            var seq = Interlocked.Increment(ref _muteSeq);
            MuteToggledCallback?.Invoke(this, target, previous, seq);
        });
    }

    public string MuteButtonText => IsMuted ? "解除" : "ミュート";

    public void ConfirmVolume(double confirmedPercent, int seq)
    {
        if (seq >= Volatile.Read(ref _volumeSeq))
            _lastConfirmedVolumePercent = confirmedPercent;
    }

    public void RevertVolume(double previousPercent)
    {
        _suppressVolumeCallback = true;
        try
        {
            _lastConfirmedVolumePercent = previousPercent;
            VolumePercent = previousPercent;
        }
        finally { _suppressVolumeCallback = false; }
    }

    public void RevertMute(bool previousMuted) => IsMuted = previousMuted;

    /// <summary>Snapshot sync that never fights an in-progress user fader drag.</summary>
    public void SyncVolumeMuteFromSnapshot(double volumePercent, bool isMuted)
    {
        if ((DateTime.UtcNow - _lastUserEditUtc).TotalMilliseconds < 650)
            return;
        _suppressVolumeCallback = true;
        try
        {
            _lastConfirmedVolumePercent = volumePercent;
            VolumePercent = volumePercent;
            IsMuted = isMuted;
        }
        finally { _suppressVolumeCallback = false; }
    }

    public string SlotId { get; init; } = string.Empty;
    public bool IsVirtualOutput { get; init; }
    /// <summary>Phase 2.12: microphone column on the send tab.</summary>
    public bool IsMicrophone { get; init; }
    public ICommand ToggleExpandedCommand { get; }

    /// <summary>Last time this card carried signal (5s hold against fold flapping).</summary>
    public DateTime LastSignalActiveUtc { get; set; } = DateTime.MinValue;

    /// <summary>True while this card is on the live route (selected output / active input).</summary>
    public bool IsCurrentPath
    {
        get => _isCurrentPath;
        set
        {
            if (SetProperty(ref _isCurrentPath, value))
                NotifyCardState();
        }
    }

    /// <summary>Phase 2.4 two-tap: this input is selected as the connection source.</summary>
    public bool IsSelectedSource
    {
        get => _isSelectedSource;
        set => SetProperty(ref _isSelectedSource, value);
    }

    /// <summary>Phase 2.4 two-tap: a source is selected and this card can be tapped as destination.</summary>
    public bool IsDestinationCandidate
    {
        get => _isDestinationCandidate;
        set
        {
            if (SetProperty(ref _isDestinationCandidate, value))
                OnPropertyChanged(nameof(DestinationHintText));
        }
    }

    /// <summary>Whether this destination is currently connected to the selected source.</summary>
    public bool IsConnectedToSelected
    {
        get => _isConnectedToSelected;
        set
        {
            if (SetProperty(ref _isConnectedToSelected, value))
                OnPropertyChanged(nameof(DestinationHintText));
        }
    }

    public string DestinationHintText =>
        !IsDestinationCandidate ? string.Empty
        : IsConnectedToSelected ? "クリックで切断"
        : "クリックで接続";

    public bool IsExpandedByUser
    {
        get => _isExpandedByUser;
        set
        {
            if (SetProperty(ref _isExpandedByUser, value))
                NotifyCardState();
        }
    }

    /// <summary>Unused cards fold to a single row; click toggles manual expansion.</summary>
    public bool IsCardExpanded => IsCurrentPath || IsExpandedByUser;
    public bool IsHighlighted => IsCurrentPath || IsExpandedByUser;
    public string ExpandGlyph => IsCardExpanded ? "▾" : "▸";

    private void NotifyCardState()
    {
        OnPropertyChanged(nameof(IsCardExpanded));
        OnPropertyChanged(nameof(IsHighlighted));
        OnPropertyChanged(nameof(ExpandGlyph));
    }

    public string DisplayName
    {
        get => _displayName;
        set => SetProperty(ref _displayName, value);
    }

    public string Subtitle
    {
        get => _subtitle;
        set => SetProperty(ref _subtitle, value);
    }

    public string EndpointId
    {
        get => _endpointId;
        set => SetProperty(ref _endpointId, value);
    }

    public double MeterLevel
    {
        get => _meterLevel;
        set
        {
            if (value > 0 && Math.Abs(_meterLevel - value) < 0.005)
                return;
            SetProperty(ref _meterLevel, value);
        }
    }

    public double VolumePercent
    {
        get => _volumePercent;
        set
        {
            var clamped = Math.Clamp(Math.Round(value), 0, 100);
            if (!SetProperty(ref _volumePercent, clamped))
                return;
            OnPropertyChanged(nameof(VolumeText));
            if (!_suppressVolumeCallback && VolumeChangedCallback != null)
            {
                _lastUserEditUtc = DateTime.UtcNow;
                var seq = Interlocked.Increment(ref _volumeSeq);
                VolumeChangedCallback(this, clamped, _lastConfirmedVolumePercent, seq);
            }
        }
    }

    public string VolumeText => IsMuted ? "MUTE" : $"{VolumePercent:0}%";

    public bool IsMuted
    {
        get => _isMuted;
        set
        {
            if (SetProperty(ref _isMuted, value))
            {
                OnPropertyChanged(nameof(VolumeText));
                OnPropertyChanged(nameof(MuteButtonText));
            }
        }
    }

    public bool IsConnected
    {
        get => _isConnected;
        set
        {
            if (SetProperty(ref _isConnected, value))
                OnPropertyChanged(nameof(IsDisconnected));
        }
    }

    public bool IsDisconnected => !IsConnected;

    public string StatusReason
    {
        get => _statusReason;
        set
        {
            if (SetProperty(ref _statusReason, value))
                OnPropertyChanged(nameof(HasStatusReason));
        }
    }

    public bool HasStatusReason => !string.IsNullOrEmpty(StatusReason);

    public bool IsDefault
    {
        get => _isDefault;
        set
        {
            if (SetProperty(ref _isDefault, value))
                OnPropertyChanged(nameof(CanHide));
        }
    }

    public bool IsDefaultComm
    {
        get => _isDefaultComm;
        set => SetProperty(ref _isDefaultComm, value);
    }

    public bool IsSignalActive
    {
        get => _isSignalActive;
        set => SetProperty(ref _isSignalActive, value);
    }

    public ImageSource? CustomImage
    {
        get => _customImage;
        set
        {
            if (SetProperty(ref _customImage, value))
                OnPropertyChanged(nameof(HasCustomImage));
        }
    }

    public bool HasCustomImage => CustomImage != null;
}


/// <summary>Phase 2.21: one selectable per-app output destination.
/// EndpointId "" = Windows default output (no per-app preference).</summary>
public sealed class AppOutputOptionViewModel
{
    public string EndpointId { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;
    public bool IsDefault => EndpointId.Length == 0;
    public override string ToString() => Label;
}

public sealed class AppSessionItemViewModel : ObservableObject
{
    private readonly Action<AppSessionItemViewModel, double, double, int> _onVolumeChanged;
    private readonly Action<AppSessionItemViewModel, bool, bool, int> _onMuteToggled;
    private double _volumePercent;
    private double _lastConfirmedVolumePercent;
    private bool _isMuted;
    private bool _lastConfirmedMuted;
    private double _peakLevel;
    private bool _isActive;
    private bool _isPlaying;
    private int _sessionCount = 1;
    private ImageSource? _appIcon;
    private bool _suppressCallback;
    private DateTime _lastUserEditUtc = DateTime.MinValue;
    private int _volumeSeq;
    private int _muteSeq;
    private bool _isHidden;
    private string _detailText = string.Empty;

    internal Action<AppSessionItemViewModel>? HideCallback { get; set; }

    /// <summary>Phase 2.21: user picked a new output destination.</summary>
    internal Action<AppSessionItemViewModel, AppOutputOptionViewModel, AppOutputOptionViewModel?>? OutputChangedCallback { get; set; }

    private IReadOnlyList<AppOutputOptionViewModel> _outputOptions = [];
    private AppOutputOptionViewModel? _selectedOutputOption;
    private bool _suppressOutputCallback;
    private List<uint> _processIds = new();
    private string _actualDeviceName = string.Empty;

    /// <summary>Phase 2.21: processes behind this row (per-app routing
    /// is applied per PID). Empty / PID 0 rows (System Sounds) cannot
    /// be routed.</summary>
    public List<uint> ProcessIds
    {
        get => _processIds;
        internal set
        {
            _processIds = value;
            OnPropertyChanged(nameof(CanSelectOutput));
        }
    }

    public string? ExecutablePath { get; internal set; }

    /// <summary>Endpoint name the session is actually playing on now.</summary>
    public string ActualDeviceName
    {
        get => _actualDeviceName;
        internal set => SetProperty(ref _actualDeviceName, value);
    }

    public bool CanSelectOutput => _processIds.Any(pid => pid != 0);

    public IReadOnlyList<AppOutputOptionViewModel> OutputOptions
    {
        get => _outputOptions;
        internal set => SetProperty(ref _outputOptions, value);
    }

    public AppOutputOptionViewModel? SelectedOutputOption
    {
        get => _selectedOutputOption;
        set
        {
            if (value == null || ReferenceEquals(_selectedOutputOption, value))
                return;
            var previous = _selectedOutputOption;
            if (!SetProperty(ref _selectedOutputOption, value))
                return;
            if (!_suppressOutputCallback)
                OutputChangedCallback?.Invoke(this, value, previous);
        }
    }

    /// <summary>Set the selector without firing the change callback
    /// (snapshot sync / rollback after a failed apply).</summary>
    internal void SetSelectedOutputSilently(AppOutputOptionViewModel? option)
    {
        _suppressOutputCallback = true;
        try { SelectedOutputOption = option; }
        finally { _suppressOutputCallback = false; }
    }
    public ICommand HideCommand { get; private set; } = null!;

    /// <summary>Phase 2.16: rename callback; null name = reset to default.</summary>
    internal Action<AppSessionItemViewModel, string?>? RenameCallback { get; set; }
    public ICommand BeginRenameCommand { get; private set; } = null!;
    public ICommand CommitRenameCommand { get; private set; } = null!;
    public ICommand CancelRenameCommand { get; private set; } = null!;

    private bool _isEditingName;
    private string _editableName = string.Empty;
    private string _defaultDisplayName = string.Empty;
    private string _nameSuffix = string.Empty;
    private string? _customName;

    public bool IsEditingName
    {
        get => _isEditingName;
        private set => SetProperty(ref _isEditingName, value);
    }

    public string EditableName
    {
        get => _editableName;
        set => SetProperty(ref _editableName, value);
    }

    /// <summary>Apps can always be hidden (no live-route safety needed);
    /// lets the app column reuse the device rename context menu.</summary>
    public bool CanHide => true;

    /// <summary>Phase 2.15: app column hidden entirely (persisted).</summary>
    public bool IsHidden
    {
        get => _isHidden;
        set => SetProperty(ref _isHidden, value);
    }

    public string DetailText
    {
        get => _detailText;
        set => SetProperty(ref _detailText, value);
    }

    public AppSessionItemViewModel(
        Action<AppSessionItemViewModel, double, double, int> onVolumeChanged,
        Action<AppSessionItemViewModel, bool, bool, int> onMuteToggled)
    {
        _onVolumeChanged = onVolumeChanged;
        _onMuteToggled = onMuteToggled;
        ToggleMuteCommand = new RelayCommand(_ => TriggerMuteToggle());
        HideCommand = new RelayCommand(_ => HideCallback?.Invoke(this));
        BeginRenameCommand = new RelayCommand(_ =>
        {
            EditableName = _customName ?? _defaultDisplayName;
            IsEditingName = true;
        });
        CommitRenameCommand = new RelayCommand(_ =>
        {
            var name = EditableName.Trim();
            IsEditingName = false;
            // Empty (or re-typing the default) restores the default name.
            var custom = name.Length == 0 ||
                         string.Equals(name, _defaultDisplayName, StringComparison.Ordinal)
                ? null
                : name;
            if (string.Equals(custom, _customName, StringComparison.Ordinal))
                return;
            ApplyCustomName(custom);
            RenameCallback?.Invoke(this, custom);
        });
        CancelRenameCommand = new RelayCommand(_ => IsEditingName = false);
    }

    /// <summary>Phase 2.16: apply a custom name (null = default) and
    /// refresh the label. Called on commit and on every snapshot sync so
    /// all rows of the same app stay in step across display modes.</summary>
    internal void ApplyCustomName(string? customName)
    {
        var normalized = string.IsNullOrWhiteSpace(customName) ? null : customName.Trim();
        if (string.Equals(normalized, _customName, StringComparison.Ordinal))
            return;
        _customName = normalized;
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(DisplayLabel));
    }

    public string GroupKey { get; init; } = string.Empty;

    /// <summary>Phase 2.16: stable per-app key for the custom-name config
    /// (aggregated group key). Unlike GroupKey it is the same in
    /// per-session display, where GroupKey is the volatile SessionId.</summary>
    public string RenameKey { get; set; } = string.Empty;

    /// <summary>Default (WASAPI/process) name without any " #n" suffix.</summary>
    public string DefaultDisplayName
    {
        get => _defaultDisplayName;
        set
        {
            if (SetProperty(ref _defaultDisplayName, value))
            {
                OnPropertyChanged(nameof(DisplayName));
                OnPropertyChanged(nameof(DisplayLabel));
            }
        }
    }

    /// <summary>Per-session numbering suffix (" #1") kept after a rename.</summary>
    public string NameSuffix
    {
        get => _nameSuffix;
        set
        {
            if (SetProperty(ref _nameSuffix, value))
            {
                OnPropertyChanged(nameof(DisplayName));
                OnPropertyChanged(nameof(DisplayLabel));
            }
        }
    }

    public string DisplayName => (_customName ?? _defaultDisplayName) + _nameSuffix;
    public List<string> SessionIds { get; set; } = new();

    public ICommand ToggleMuteCommand { get; }

    public int CurrentVolumeSeq => Volatile.Read(ref _volumeSeq);
    public int CurrentMuteSeq => Volatile.Read(ref _muteSeq);

    public ImageSource? AppIcon
    {
        get => _appIcon;
        set => SetProperty(ref _appIcon, value);
    }

    public int SessionCount
    {
        get => _sessionCount;
        private set
        {
            if (SetProperty(ref _sessionCount, value))
                OnPropertyChanged(nameof(DisplayLabel));
        }
    }

    // Phase 2.29: no "(n)" session-count suffix (user: ()の数字はいらない).
    public string DisplayLabel => DisplayName;

    public double VolumePercent
    {
        get => _volumePercent;
        set
        {
            var clamped = Math.Clamp(Math.Round(value), 0, 100);
            if (!SetProperty(ref _volumePercent, clamped))
                return;

            OnPropertyChanged(nameof(VolumeText));
            if (!_suppressCallback)
            {
                _lastUserEditUtc = DateTime.UtcNow;
                var seq = Interlocked.Increment(ref _volumeSeq);
                _onVolumeChanged(this, clamped, _lastConfirmedVolumePercent, seq);
            }
        }
    }

    public string VolumeText => $"{VolumePercent:0}%";
    public string MuteButtonText => IsMuted ? "解除" : "ミュート";

    public bool IsMuted
    {
        get => _isMuted;
        set
        {
            if (SetProperty(ref _isMuted, value))
            {
                OnPropertyChanged(nameof(VolumeText));
                OnPropertyChanged(nameof(MuteButtonText));
            }
        }
    }

    public double PeakLevel
    {
        get => _peakLevel;
        set
        {
            if (value > 0 && Math.Abs(_peakLevel - value) < 0.005)
                return;
            if (SetProperty(ref _peakLevel, value))
            {
                IsPlaying = value >= 0.006;
            }
        }
    }

    public bool IsActive
    {
        get => _isActive;
        set => SetProperty(ref _isActive, value);
    }

    public bool IsPlaying
    {
        get => _isPlaying;
        private set => SetProperty(ref _isPlaying, value);
    }

    private void TriggerMuteToggle()
    {
        var previousMute = _isMuted;
        var targetMute = !previousMute;
        _lastUserEditUtc = DateTime.UtcNow;
        IsMuted = targetMute;
        var seq = Interlocked.Increment(ref _muteSeq);
        _onMuteToggled(this, targetMute, previousMute, seq);
    }

    public void ConfirmVolume(double confirmedPercent, int seq)
    {
        if (seq >= Volatile.Read(ref _volumeSeq))
            _lastConfirmedVolumePercent = confirmedPercent;
    }

    public void ConfirmMute(bool confirmedMuted, int seq)
    {
        if (seq >= Volatile.Read(ref _muteSeq))
            _lastConfirmedMuted = confirmedMuted;
    }

    public void RevertVolume(double previousVolumePercent)
    {
        _suppressCallback = true;
        try
        {
            _lastConfirmedVolumePercent = previousVolumePercent;
            VolumePercent = previousVolumePercent;
        }
        finally
        {
            _suppressCallback = false;
        }
    }

    public void RevertMute(bool previousMuted)
    {
        _lastConfirmedMuted = previousMuted;
        IsMuted = previousMuted;
    }

    public void SyncFromCoreAudio(
        double volumePercent,
        bool isMuted,
        double peakLevel,
        bool isActive,
        List<string> sessionIds,
        ImageSource? icon)
    {
        SessionIds = sessionIds;
        SessionCount = sessionIds.Count;
        PeakLevel = peakLevel;
        IsActive = isActive;

        if (icon != null && !ReferenceEquals(_appIcon, icon))
            AppIcon = icon;

        // Avoid snapping slider/mute back during active optimistic user adjustment.
        if ((DateTime.UtcNow - _lastUserEditUtc).TotalMilliseconds < 650)
            return;

        _suppressCallback = true;
        try
        {
            _lastConfirmedVolumePercent = volumePercent;
            _lastConfirmedMuted = isMuted;
            VolumePercent = volumePercent;
            IsMuted = isMuted;
        }
        finally
        {
            _suppressCallback = false;
        }
    }
}

internal sealed record AggregatedAppSessionSnapshot(
    string GroupKey,
    string DisplayName,
    List<string> SessionIds,
    double VolumePercent,
    bool IsMuted,
    double PeakLevel,
    bool IsActive,
    ImageSource Icon,
    string DetailText = "",
    // Phase 2.16: stable app key + per-session " #n" suffix (optional
    // params stay last; constructions use named arguments).
    string RenameKey = "",
    string NameSuffix = "",
    // Phase 2.21: processes + actual endpoint(s) behind the row, for
    // per-app output routing and the wiring-diagram correspondence.
    List<uint>? ProcessIds = null,
    string? ExecutablePath = null,
    string ActualDeviceName = "");

/// <summary>
/// Phase 2.10: one row of the shortcut-key settings drawer. The gesture
/// itself lives in HotkeyConfig; this row only displays it and forwards
/// capture/clear requests to MainViewModel via callbacks.
/// </summary>
public sealed class HotkeyBindingViewModel : ObservableObject
{
    public string ActionId { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;

    internal Func<string?>? GestureProvider { get; set; }
    internal Action<HotkeyBindingViewModel>? CaptureCallback { get; set; }
    internal Action<HotkeyBindingViewModel>? ClearCallback { get; set; }

    private bool _isCapturing;
    public bool IsCapturing
    {
        get => _isCapturing;
        internal set
        {
            if (SetProperty(ref _isCapturing, value))
            {
                OnPropertyChanged(nameof(DisplayText));
                OnPropertyChanged(nameof(CaptureButtonText));
            }
        }
    }

    public string Gesture => GestureProvider?.Invoke() ?? string.Empty;

    public string DisplayText => IsCapturing
        ? "キーを押してください…（Escで取消）"
        : string.IsNullOrWhiteSpace(Gesture) ? "（未割り当て）" : Gesture;

    public string CaptureButtonText => IsCapturing ? "取消" : "変更";

    public ICommand CaptureCommand { get; }
    public ICommand ClearCommand { get; }

    public HotkeyBindingViewModel()
    {
        CaptureCommand = new RelayCommand(_ => CaptureCallback?.Invoke(this));
        ClearCommand = new RelayCommand(_ => ClearCallback?.Invoke(this));
    }

    public void NotifyGestureChanged()
    {
        OnPropertyChanged(nameof(Gesture));
        OnPropertyChanged(nameof(DisplayText));
    }
}


/// <summary>Phase 2.15: one row of the ⚙ 表示項目 settings drawer.
/// Checked = shown. Unchecking hides the column (persisted); the selected
/// (default) device row is disabled so the live route cannot be hidden.</summary>
public sealed class VisibilitySettingItemViewModel : ObservableObject
{
    public string Key { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;
    public string Detail { get; init; } = string.Empty;
    public string Note { get; init; } = string.Empty;
    public bool CanToggle { get; init; } = true;

    /// <summary>Returns false when the change is rejected (safety guard),
    /// in which case the checkbox reverts.</summary>
    internal Func<VisibilitySettingItemViewModel, bool, bool>? ChangedCallback { get; set; }

    private bool _isVisible = true;
    private bool _suppressCallback;

    public bool IsVisible
    {
        get => _isVisible;
        set
        {
            if (_isVisible == value) return;
            if (!_suppressCallback && ChangedCallback != null &&
                !ChangedCallback(this, value))
            {
                // Rejected: keep the old state and tell the checkbox.
                OnPropertyChanged();
                return;
            }
            SetProperty(ref _isVisible, value);
        }
    }

    internal void SetVisibleSilently(bool value)
    {
        _suppressCallback = true;
        try { IsVisible = value; }
        finally { _suppressCallback = false; }
    }
}

/// <summary>Phase 2.26: one app source node of the wiring window.
/// Connected state is derived from the app's effective output endpoint
/// (VAIO for normal apps, AUX for Discord) plus the shared strip's
/// B1/B2 sends, so the window always shows where the sound really
/// goes. Replaces the Phase 2.22 stream-app checkbox drawer.</summary>
public sealed class WiringAppSourceInfo
{
    public string AppKey { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;
    public string Detail { get; init; } = string.Empty;
    public ImageSource? Icon { get; init; }
    public bool CanRoute { get; init; }
    public bool IsDiscordApp { get; init; }
    public bool ConnectedDiscord { get; init; }
    public bool ConnectedStream { get; init; }
    /// <summary>Phase 5.14: B3 destination (Potato only).</summary>
    public bool ConnectedBus3 { get; init; }
    public bool IsPlaying { get; init; }
}

/// <summary>Phase 5.14: one user-named send destination on a
/// Voicemeeter virtual bus (B1 = "discord", B2 = "streammix",
/// B3 = "bus3"; ids unchanged so saved wires keep working).
/// Name / ReceiverLabel edits write straight back to config;
/// an empty name falls back to the default (Discord / OBS /
/// 送信先3) and an empty receiver label shows the actual
/// Voicemeeter Out Bx endpoint name.</summary>
public sealed class MixDestinationViewModel : ObservableObject
{
    public string DestinationId { get; init; } = string.Empty;
    public string BusLabel { get; init; } = string.Empty;
    public string DefaultName { get; init; } = string.Empty;
    public Action<MixDestinationViewModel>? ChangedCallback { get; init; }

    private string _name = string.Empty;
    public string Name
    {
        get => _name;
        set
        {
            if (SetProperty(ref _name, value ?? string.Empty))
            {
                OnPropertyChanged(nameof(DisplayName));
                NotifyIconChanged();
                ChangedCallback?.Invoke(this);
            }
        }
    }

    /// <summary>Name shown on the wiring nodes (never blank).</summary>
    public string DisplayName =>
        string.IsNullOrWhiteSpace(_name) ? DefaultName : _name.Trim();

    // ---- Phase 5.15: selectable destination icon --------------------
    private string _iconKind = string.Empty;
    /// <summary>Icon choice: empty = auto, "none", "discord", a
    /// preset glyph key, or "custom" (user image). Edited from the
    /// wiring window; persisted via ChangedCallback.</summary>
    public string IconKind
    {
        get => _iconKind;
        set
        {
            if (SetProperty(ref _iconKind, value ?? string.Empty))
            {
                NotifyIconChanged();
                ChangedCallback?.Invoke(this);
            }
        }
    }

    private string _iconFile = string.Empty;
    /// <summary>File name of the copied custom icon image.</summary>
    public string IconFile
    {
        get => _iconFile;
        set
        {
            if (SetProperty(ref _iconFile, value ?? string.Empty))
            {
                _iconImage = null;
                NotifyIconChanged();
                ChangedCallback?.Invoke(this);
            }
        }
    }

    private string EffectiveIconKind =>
        string.IsNullOrWhiteSpace(_iconKind)
            ? (DisplayName == "Discord" ? "discord" : "none")
            : _iconKind.Trim().ToLowerInvariant();

    /// <summary>Discord logo only when chosen (auto = while B1 keeps
    /// that name); a renamed destination must not wear it by default.</summary>
    public bool ShowBrandIcon => EffectiveIconKind == "discord";

    private static readonly Dictionary<string, string> PresetGlyphs = new()
    {
        ["speaker"] = "\uE767", ["mic"] = "\uE720",
        ["video"] = "\uE714", ["phone"] = "\uE717",
        ["game"] = "\uE7FC", ["music"] = "\uE8D6",
        ["record"] = "\uE7C8", ["headphone"] = "\uE7F6"
    };

    public string IconGlyph =>
        PresetGlyphs.TryGetValue(EffectiveIconKind, out var glyph)
            ? glyph : string.Empty;
    public bool HasIconGlyph => IconGlyph.Length > 0;

    private ImageSource? _iconImage;
    public ImageSource? IconImage
    {
        get
        {
            if (EffectiveIconKind != "custom" ||
                string.IsNullOrWhiteSpace(_iconFile))
                return null;
            if (_iconImage != null)
                return _iconImage;
            try
            {
                var path = Path.Combine(
                    Environment.GetFolderPath(
                        Environment.SpecialFolder.ApplicationData),
                    "SoundRoute", "icons",
                    Path.GetFileName(_iconFile));
                if (!File.Exists(path))
                    return null;
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.UriSource = new Uri(path);
                image.EndInit();
                image.Freeze();
                _iconImage = image;
            }
            catch { _iconImage = null; }
            return _iconImage;
        }
    }
    public bool HasIconImage => IconImage != null;

    private void NotifyIconChanged()
    {
        OnPropertyChanged(nameof(ShowBrandIcon));
        OnPropertyChanged(nameof(IconGlyph));
        OnPropertyChanged(nameof(HasIconGlyph));
        OnPropertyChanged(nameof(IconImage));
        OnPropertyChanged(nameof(HasIconImage));
    }

    private string _receiverLabel = string.Empty;
    /// <summary>User override for the receiver-device line;
    /// empty = actual endpoint name.</summary>
    public string ReceiverLabel
    {
        get => _receiverLabel;
        set
        {
            if (SetProperty(ref _receiverLabel, value ?? string.Empty))
                ChangedCallback?.Invoke(this);
        }
    }

    private string _receiverDisplay = string.Empty;
    /// <summary>Effective receiver line under the node name.</summary>
    public string ReceiverDisplay
    {
        get => _receiverDisplay;
        internal set => SetProperty(ref _receiverDisplay, value);
    }

    private bool _isReady;
    /// <summary>Voicemeeter running and the bus endpoint active.</summary>
    public bool IsReady
    {
        get => _isReady;
        internal set => SetProperty(ref _isReady, value);
    }

    private bool _isAvailable = true;
    /// <summary>False for B3 until a Potato / Out B3 endpoint is
    /// seen; the node and its settings row stay hidden then.</summary>
    public bool IsAvailable
    {
        get => _isAvailable;
        internal set => SetProperty(ref _isAvailable, value);
    }

    internal void LoadSilently(string name, string receiverLabel,
        string iconKind = "", string iconFile = "")
    {
        _name = name ?? string.Empty;
        _receiverLabel = receiverLabel ?? string.Empty;
        _iconKind = iconKind ?? string.Empty;
        _iconFile = iconFile ?? string.Empty;
        _iconImage = null;
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(ReceiverLabel));
        OnPropertyChanged(nameof(IconKind));
        OnPropertyChanged(nameof(IconFile));
        NotifyIconChanged();
    }
}

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly IAudioService _audioService;
    private readonly IDefaultDeviceSwitcher _deviceSwitcher;
    private readonly IAppAudioPolicy? _appAudioPolicy;

    // Phase 2.21: per-app output destinations offered in the app
    // columns (default + virtual routing endpoints actually present),
    // rebuilt from each device snapshot when the set changes.
    private IReadOnlyList<AppOutputOptionViewModel> _appOutputOptions =
        [new AppOutputOptionViewModel { EndpointId = "", Label = "既定（通常出力）" }];
    private string _appOutputOptionsSignature = string.Empty;
    private IReadOnlyList<AudioDeviceInfo> _lastRenderDevices = [];
    // (app key, pid, endpoint) already reapplied this run, so the 1s
    // poll does not fight the user / Settings after the first apply.
    private readonly HashSet<string> _appliedAppOutputs = new(StringComparer.OrdinalIgnoreCase);
    // Phase 2.26: serialize per-app output applies so a rapid wire
    // connect -> disconnect in the wiring window cannot reorder.
    private readonly object _appOutputWriteLock = new();
    private Task _appOutputWriteChain = Task.CompletedTask;

    private string _pcAppsSourceLabel = "PCの音";
    /// <summary>Phase 2.21: wiring-diagram label for the PC-sound source,
    /// reflecting where non-Discord apps are actually routed.</summary>
    public string PcAppsSourceLabel
    {
        get => _pcAppsSourceLabel;
        private set => SetProperty(ref _pcAppsSourceLabel, value);
    }

    private string _pcAppsSourceToolTip = "PCの音";
    public string PcAppsSourceToolTip
    {
        get => _pcAppsSourceToolTip;
        private set => SetProperty(ref _pcAppsSourceToolTip, value);
    }

    private string _discordVoiceSourceLabel = "Discord相手の声";
    /// <summary>Phase 2.21: wiring-diagram label for the Discord-voice
    /// source; says whether Discord is actually separated onto AUX.</summary>
    public string DiscordVoiceSourceLabel
    {
        get => _discordVoiceSourceLabel;
        private set => SetProperty(ref _discordVoiceSourceLabel, value);
    }

    private string _discordVoiceSourceToolTip = "Discord相手の声";
    public string DiscordVoiceSourceToolTip
    {
        get => _discordVoiceSourceToolTip;
        private set => SetProperty(ref _discordVoiceSourceToolTip, value);
    }
    private readonly ConfigService _configService;
    private readonly AppIconService _iconService;
    private readonly VoicemeeterRemoteService _voicemeeter;
    private readonly InzoneBudsHidService _inzoneHid;
    private readonly LocalLogger _logger;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _meterTimer;
    private RoutingConfig _config;
    private int _sessionPollTick;
    private readonly int _sessionPollIntervalTicks;
    private string _lastDevicesSignature = string.Empty;
    private bool _disposed;

    // Async refresh & polling guards (keep UI thread non-blocking)
    private int _refreshInFlight;
    private int _refreshPending;
    private int _refreshPendingForceAudio;
    private int _refreshPendingForceSessions;
    private int _meterPollInFlight;

    // Phase 5.22: snapshot sequence numbers. Every captured device /
    // session snapshot gets a monotonic seq at capture time; applies
    // drop anything not newer than the last applied snapshot. The
    // refresh task queues a devices-only apply, then re-applies the
    // same devices with the sessions after the scan -- a newer
    // snapshot (device-change event / post-switch refresh) landing
    // between those two used to be overwritten by the stale second
    // apply, flipping IsDefault/confirmed back to the old device
    // ("一瞬戻る") and making the next hotkey cycle from the wrong
    // device ("結局切り替わらない").
    private int _snapshotSeq;
    private int _lastAppliedDevicesSeq;
    private int _lastAppliedSessionsSeq;

    // Optimistic default-endpoint switch tracking (prevent stale rollbacks)
    private int _renderSwitchGeneration;
    private int _captureSwitchGeneration;
    private string? _pendingRenderEndpointId;
    private string? _pendingCaptureEndpointId;
    // Phase 5.17: pending is held until a snapshot CONFIRMS the new
    // default (not merely until the COM call returns). A snapshot
    // enumerated before a rapid switch but applied after it used to
    // flip IsDefault/confirmed back to the old device, so the next
    // hotkey press cycled from the wrong device.
    private DateTime _pendingRenderSinceUtc;
    private DateTime _pendingCaptureSinceUtc;
    // Phase 5.17: serialize default-endpoint COM switches and app
    // session writes. Thread-pool tasks could otherwise execute out
    // of order when switching/editing quickly; a superseded switch
    // is skipped entirely (only the latest target is applied, the
    // SoundSwitch-style coalescing), and session writes re-check
    // their sequence inside the lock.
    private readonly object _defaultSwitchLock = new();
    private readonly object _sessionWriteLock = new();

    // Phase 5.20: per-device app-volume memory/restore was removed
    // (user decision); app volume/mute is whatever Windows holds for
    // the live sessions. This marker only tracks the confirmed
    // default render endpoint so stale pre-switch snapshots cannot
    // flip the UI back and a failed edit reverts only on its device.
    private string? _confirmedDefaultRenderEndpointId;

    private string _engineStatusText = "Core Audio monitoring";
    private string _defaultFormatSummary = "—";
    private string _defaultRenderName = "—";
    private string _defaultCaptureName = "—";
    private string _statusMessage = string.Empty;
    private bool _isStatusError;
    private DispatcherTimer? _statusDismissTimer;
    private DispatcherTimer? _configSaveDebounceTimer;
    private bool _isAppListExpanded = true;
    private bool _isDeviceListOpen;

    // Phase 2.6.1: mixer must never look blank/broken. True until the first
    // session snapshot is applied; consecutive empty snapshots are tolerated
    // briefly so a transient 0-session enumeration (default-device switch,
    // device re-enumeration) does not wipe every mixer row at once.
    private bool _isSessionsLoading = true;
    private int _consecutiveEmptySnapshots;
    // Phase 2.8: startup empty snapshots. The first enumeration right after
    // launch can transiently return 0 sessions; declaring "ありません" on
    // that first empty result (previous behaviour) made the mixer look
    // broken until the next 1s poll. Stay in the loading state and retry
    // quickly until sessions appear or several empties confirm none exist.
    private string? _lastApplyError;
    private bool _hasSeenSessions;
    private int _startupEmptySnapshots;
    private DispatcherTimer? _sessionRetryTimer;

    // Phase 2.4: active tab ("Listen" / "Send") and two-tap selection.
    private string _activeTab = "Listen";
    private string? _selectedSourceId;

    public event EventHandler? RoutingVisualChanged;
    public event EventHandler? HotkeysReloadRequested;
    /// <summary>Phase 2.10: key capture started; the window unregisters all
    /// global hotkeys so the pressed combination reaches the window instead
    /// of firing the old action.</summary>
    public event EventHandler? HotkeyCaptureStarted;
    public event EventHandler<string>? StatusSummaryChanged;
    /// <summary>Phase 5.24: open the tabbed settings window at the
    /// given tab (0=表示項目 / 1=ショートカットキー / 2=送信先 /
    /// 3=その他). The main window owns the window instance.</summary>
    public event EventHandler<int>? SettingsWindowRequested;

    public void RequestSettings(int tabIndex) =>
        SettingsWindowRequested?.Invoke(this, tabIndex);

    public DeviceCardViewModel SoloCast { get; } = new() { SlotId = "solocast", DisplayName = "SoloCast Mic", Subtitle = "USB", AccentHex = "#A78BFA", IsMicrophone = true };
    public DeviceCardViewModel Wireless { get; } = new() { SlotId = "wireless", DisplayName = "Wireless Mic", Subtitle = "2.4 GHz", AccentHex = "#F472B6", IsMicrophone = true };
    public DeviceCardViewModel Capture { get; } = new() { SlotId = "capture", DisplayName = "キャプチャーボード", Subtitle = "MiraBox", AccentHex = "#38BDF8" };
    public DeviceCardViewModel PcApps { get; } = new() { SlotId = "pcapps", DisplayName = "PC Apps", Subtitle = "WASAPI" };

    public DeviceCardViewModel Edifier { get; } = new() { SlotId = "edifier", DisplayName = "EDIFIER M60", Subtitle = "Speakers", AccentHex = "#FB923C" };
    public DeviceCardViewModel Fiio { get; } = new() { SlotId = "fiio", DisplayName = "FiiO K11", Subtitle = "USB DAC", AccentHex = "#E2E8F0" };
    public DeviceCardViewModel Inzone { get; } = new() { SlotId = "inzone", DisplayName = "INZONE Buds", Subtitle = "Dongle", AccentHex = "#60A5FA" };
    public DeviceCardViewModel Discord { get; } = new() { SlotId = "discord", DisplayName = "Discord", Subtitle = "Voicemeeter Out B1", IsVirtualOutput = true };
    public DeviceCardViewModel StreamMix { get; } = new() { SlotId = "streammix", DisplayName = "配信ミックス", Subtitle = "OBSへ送る音", IsVirtualOutput = true, IsCurrentPath = true, IsConnected = true };

    /// <summary>Phase 2.6: active render endpoints as selectable cards (dynamic).</summary>
    public ObservableCollection<DeviceCardViewModel> RenderDevices { get; } = new();
    private readonly Dictionary<string, DeviceCardViewModel> _dynamicRenderCards =
        new(StringComparer.OrdinalIgnoreCase);

    public ObservableCollection<AppSessionItemViewModel> AppSessions { get; } = new();

    /// <summary>Phase 2.7: listen-tab mixer columns (capture device + app
    /// sessions) in user order; rendered as vertical-fader columns.</summary>
    public ObservableCollection<object> ListenMixerChannels { get; } = new();

    /// <summary>Phase 2.12: send-tab microphone columns. SoloCast / Wireless
    /// are always present; other active capture endpoints (Bluetooth headset
    /// mics, webcam mics, ...) are enumerated dynamically, virtual endpoints
    /// excluded. Same column UI as the listening devices.</summary>
    public ObservableCollection<DeviceCardViewModel> CaptureDevices { get; } = new();
    private readonly Dictionary<string, DeviceCardViewModel> _dynamicCaptureCards =
        new(StringComparer.OrdinalIgnoreCase);

    private DeviceCardViewModel? _selectedRenderDevice;

    /// <summary>Phase 2.7: currently selected listening device; the master
    /// volume bar binds to this card (optimistic on switch).</summary>
    public DeviceCardViewModel? SelectedRenderDevice
    {
        get => _selectedRenderDevice;
        private set
        {
            if (SetProperty(ref _selectedRenderDevice, value))
                OnPropertyChanged(nameof(HasSelectedRenderDevice));
        }
    }

    public bool HasSelectedRenderDevice => _selectedRenderDevice != null;

    private DeviceCardViewModel? _selectedCaptureDevice;

    /// <summary>Phase 5.31: currently selected microphone; the mic
    /// section's single shared volume bar binds to this card, mirroring
    /// SelectedRenderDevice (optimistic on switch via RefreshCardStates).</summary>
    public DeviceCardViewModel? SelectedCaptureDevice
    {
        get => _selectedCaptureDevice;
        private set
        {
            if (SetProperty(ref _selectedCaptureDevice, value))
                OnPropertyChanged(nameof(HasSelectedCaptureDevice));
        }
    }

    public bool HasSelectedCaptureDevice => _selectedCaptureDevice != null;
    public ObservableCollection<AudioDeviceInfo> AllDevices { get; } = new();

    public ICommand RefreshCommand { get; }
    public ICommand SelectDefaultDeviceCommand { get; }
    public ICommand ToggleAppListCommand { get; }
    public ICommand ToggleDeviceListCommand { get; }
    public ICommand OpenConfigFolderCommand { get; }
    public ICommand SelectTabCommand { get; }
    public ICommand CardClickedCommand { get; }
    public ICommand CancelSelectionCommand { get; }
    public ICommand SelectRenderDeviceCommand { get; private set; } = null!;
    public ICommand ToggleHotkeySettingsCommand { get; private set; } = null!;
    public ICommand CloseHotkeySettingsCommand { get; private set; } = null!;
    public ICommand ResetHotkeysCommand { get; private set; } = null!;

    public HotkeyConfig Hotkeys => _config.Hotkeys;
    public bool MinimizeToTray => _config.MinimizeToTray;

    public string EngineStatusText
    {
        get => _engineStatusText;
        set => SetProperty(ref _engineStatusText, value);
    }

    private string _sessionStatusText = "アプリ 読み込み中…";

    /// <summary>Phase 2.8: footer session count, kept separate from the
    /// active-endpoint count (the old "(15 active)" was devices, not
    /// sessions, which read as a mismatch against the empty mixer).</summary>
    public string SessionStatusText
    {
        get => _sessionStatusText;
        private set => SetProperty(ref _sessionStatusText, value);
    }

    public string DefaultFormatSummary
    {
        get => _defaultFormatSummary;
        set => SetProperty(ref _defaultFormatSummary, value);
    }

    public string DefaultRenderName
    {
        get => _defaultRenderName;
        set
        {
            var previous = _defaultRenderName;
            if (SetProperty(ref _defaultRenderName, value))
            {
                StatusSummaryChanged?.Invoke(this, $"SoundRoute — 出力: {value}");
                NotifySwitchPopup(previous, value, isMic: false);
            }
        }
    }

    public string DefaultCaptureName
    {
        get => _defaultCaptureName;
        set
        {
            var previous = _defaultCaptureName;
            if (SetProperty(ref _defaultCaptureName, value))
                NotifySwitchPopup(previous, value, isMic: true);
        }
    }

    /// <summary>v1.0.3: raised when the default output/mic actually
    /// changes (hotkey, click, INZONE auto-switch, external change all
    /// funnel through the name setters). MainWindow shows the
    /// SoundSwitch-style popup; the in-window toast is untouched.</summary>
    public event Action<string, bool>? SwitchPopupRequested;

    private void NotifySwitchPopup(string previous, string current, bool isMic)
    {
        // Skip the initial fill-in from the placeholder and empty names.
        if (!SwitchPopupEnabled || previous == "—" ||
            string.IsNullOrWhiteSpace(current) || current == "—")
            return;
        SwitchPopupRequested?.Invoke(current, isMic);
    }

    public bool SwitchPopupEnabled
    {
        get => _config.SwitchPopupEnabled ?? true;
        set
        {
            if ((_config.SwitchPopupEnabled ?? true) == value) return;
            _config.SwitchPopupEnabled = value;
            OnPropertyChanged();
            SaveConfigAsync();
        }
    }

    public string[] SwitchPopupPositions { get; } =
        ["右上", "右下", "左上", "左下", "中央上", "中央下"];

    public string SwitchPopupPosition
    {
        get => SwitchPopupPositions.Contains(_config.SwitchPopupPosition)
            ? _config.SwitchPopupPosition : "右下";
        set
        {
            if (SwitchPopupPosition == value) return;
            _config.SwitchPopupPosition = value;
            OnPropertyChanged();
            SaveConfigAsync();
            // Preview so the user sees where it will appear.
            if (SwitchPopupEnabled)
                SwitchPopupRequested?.Invoke(
                    DefaultRenderName == "—" ? "出力デバイス" : DefaultRenderName,
                    false);
        }
    }

    public double SwitchPopupOpacityPercent
    {
        get => Math.Clamp(_config.SwitchPopupOpacityPercent, 30, 100);
        set
        {
            var clamped = Math.Clamp(Math.Round(value), 30, 100);
            if (Math.Abs(SwitchPopupOpacityPercent - clamped) < 0.5) return;
            _config.SwitchPopupOpacityPercent = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SwitchPopupOpacityText));
            SaveConfigAsync();
        }
    }

    public string SwitchPopupOpacityText =>
        $"{SwitchPopupOpacityPercent:0}%";

    private string _outputNowText = "出力: —";
    public string OutputNowText
    {
        get => _outputNowText;
        private set => SetProperty(ref _outputNowText, value);
    }

    private string _inputNowText = "入力: —";
    public string InputNowText
    {
        get => _inputNowText;
        private set => SetProperty(ref _inputNowText, value);
    }

    // ---- Phase 2.18: send wiring diagram ----
    // The long guide texts of Phase 2.17 were removed ("文字多すぎ");
    // destinations are now nodes in a wiring diagram and the only text
    // left is the small bus name under each destination (the name to
    // pick inside Discord / OBS), rebuilt from every device snapshot.
    private string _discordBusName = "Voicemeeter Out B1";
    public string DiscordBusName
    {
        get => _discordBusName;
        private set => SetProperty(ref _discordBusName, value);
    }

    private string _streamBusName = "Voicemeeter Out B2";
    public string StreamBusName
    {
        get => _streamBusName;
        private set => SetProperty(ref _streamBusName, value);
    }

    // ---- Phase 5.14: user-named send destinations -------------------
    /// <summary>B1 / B2 / B3 destinations in bus order; the wiring
    /// nodes bind to these, the ⚙ 送信先の設定 drawer edits them.</summary>
    public ObservableCollection<MixDestinationViewModel> MixDestinations { get; } = new();

    private bool _isBus3Available;
    /// <summary>True once a Potato (or an Out B3 endpoint) is seen;
    /// Banana PCs never show the third destination.</summary>
    public bool IsBus3Available
    {
        get => _isBus3Available;
        private set
        {
            if (SetProperty(ref _isBus3Available, value))
                RoutingVisualChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private bool _isBus3RouteReady;
    public bool IsBus3RouteReady
    {
        get => _isBus3RouteReady;
        private set => SetProperty(ref _isBus3RouteReady, value);
    }

    private bool _isMixDestinationSettingsOpen;
    public bool IsMixDestinationSettingsOpen
    {
        get => _isMixDestinationSettingsOpen;
        private set => SetProperty(ref _isMixDestinationSettingsOpen, value);
    }

    public ICommand ToggleMixDestinationSettingsCommand { get; private set; } = null!;
    public ICommand CloseMixDestinationSettingsCommand { get; private set; } = null!;
    public ICommand ResetMixDestinationsCommand { get; private set; } = null!;

    /// <summary>Display name of a wiring destination id.</summary>
    public string DestinationDisplayName(string destinationId) =>
        MixDestinations.FirstOrDefault(d =>
            string.Equals(d.DestinationId, destinationId,
                StringComparison.OrdinalIgnoreCase))?.DisplayName
        ?? destinationId;

    private void BuildMixDestinations()
    {
        MixDestinations.Clear();
        foreach (var (destinationId, bus, defaultName) in new[]
                 {
                     ("discord", "B1", "Discord"),
                     ("streammix", "B2", "OBS"),
                     ("bus3", "B3", "送信先3")
                 })
        {
            var entry = _config.MixDestinations.FirstOrDefault(m =>
                string.Equals(m.Bus, bus, StringComparison.OrdinalIgnoreCase));
            var item = new MixDestinationViewModel
            {
                DestinationId = destinationId,
                BusLabel = bus,
                DefaultName = defaultName,
                ReceiverDisplay = $"Voicemeeter Out {bus}",
                IsAvailable = bus != "B3" || _isBus3Available,
                ChangedCallback = OnMixDestinationChanged
            };
            item.LoadSilently(entry?.Name ?? defaultName,
                entry?.ReceiverLabel ?? string.Empty,
                entry?.IconKind ?? string.Empty,
                entry?.IconFile ?? string.Empty);
            MixDestinations.Add(item);
        }
    }

    private void OnMixDestinationChanged(MixDestinationViewModel item)
    {
        var entry = _config.MixDestinations.FirstOrDefault(m =>
            string.Equals(m.Bus, item.BusLabel, StringComparison.OrdinalIgnoreCase));
        if (entry == null)
        {
            entry = new MixDestinationConfig { Bus = item.BusLabel };
            _config.MixDestinations.Add(entry);
        }
        entry.Name = item.DisplayName;
        entry.ReceiverLabel = item.ReceiverLabel.Trim();
        entry.IconKind = item.IconKind.Trim();
        entry.IconFile = item.IconFile.Trim();
        SaveConfigAsync();
        RoutingVisualChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ResetMixDestinations()
    {
        foreach (var item in MixDestinations)
            item.LoadSilently(item.DefaultName, string.Empty);
        foreach (var entry in _config.MixDestinations)
        {
            entry.Name = MixDestinations.FirstOrDefault(d =>
                d.BusLabel == entry.Bus)?.DefaultName ?? entry.Name;
            entry.ReceiverLabel = string.Empty;
            entry.IconKind = string.Empty;
            entry.IconFile = string.Empty;
        }
        SaveConfigAsync();
        RoutingVisualChanged?.Invoke(this, EventArgs.Empty);
        ReportInfo("送信先を既定（Discord / OBS）に戻しました");
    }

    private bool _isDiscordRouteReady;
    public bool IsDiscordRouteReady
    {
        get => _isDiscordRouteReady;
        private set => SetProperty(ref _isDiscordRouteReady, value);
    }

    private bool _isStreamRouteReady;
    public bool IsStreamRouteReady
    {
        get => _isStreamRouteReady;
        private set => SetProperty(ref _isStreamRouteReady, value);
    }

    private string _voicemeeterWarningText = string.Empty;
    public string VoicemeeterWarningText
    {
        get => _voicemeeterWarningText;
        private set => SetProperty(ref _voicemeeterWarningText, value);
    }

    public bool HasVoicemeeterWarning => _voicemeeterWarningText.Length > 0;

    private DateTime _lastVoicemeeterProcessCheck = DateTime.MinValue;
    private bool _voicemeeterRunning = true;

    /// <summary>Phase 2.17: is the Voicemeeter app itself running? The
    /// virtual endpoints exist as long as the driver is installed, so
    /// endpoint presence alone does not mean audio actually flows.
    /// Checked at most every 5 seconds (snapshot arrives every ~1s).</summary>
    private bool IsVoicemeeterRunning()
    {
        var now = DateTime.UtcNow;
        if (now - _lastVoicemeeterProcessCheck < TimeSpan.FromSeconds(5))
            return _voicemeeterRunning;
        _lastVoicemeeterProcessCheck = now;
        try
        {
            foreach (var name in new[]
                 {
                     // Banana x64 is voicemeeter8x64 (the edition on
                     // the reference PC); Potato / basic names too.
                     "voicemeeter8x64", "voicemeeter8",
                     "voicemeeterpro_x64", "voicemeeterprox64", "voicemeeterpro",
                     "voicemeeter_x64", "voicemeeterx64", "voicemeeter"
                 })
            {
                var processes = Process.GetProcessesByName(name);
                try
                {
                    if (processes.Length > 0)
                    {
                        _voicemeeterRunning = true;
                        return true;
                    }
                }
                finally
                {
                    foreach (var process in processes)
                        process.Dispose();
                }
            }
            _voicemeeterRunning = false;
        }
        catch (Exception ex)
        {
            // If the check itself fails, do not cry wolf in the UI.
            _logger.Warn($"Voicemeeter process check failed: {ex.Message}");
            _voicemeeterRunning = true;
        }
        return _voicemeeterRunning;
    }

    // ---- Phase 3: Voicemeeter integration ----
    // The wiring diagram is backed by the real Potato strips when they
    // can be identified by label / device name. Unmapped sources remain
    // display-only; nothing here ever touches A-bus routing, default
    // devices or formats, so the FiiO K11 path is unaffected.
    private readonly Dictionary<string, int> _voicemeeterStripBySource =
        new(StringComparer.OrdinalIgnoreCase);
    private bool _applyingVoicemeeterState;

    // Phase 2.20: wires the user just connected/disconnected, held
    // optimistically until Voicemeeter's own state catches up. The
    // engine can lag a poll cycle behind a B1/B2 write, and the ~1s
    // snapshot used to read the old value and erase the new wire,
    // which then reappeared a second later ("drawing is slow").
    private readonly Dictionary<(string Source, string Destination), (bool Enabled, DateTime UntilUtc)>
        _pendingRoutingLinks = new();
    private readonly object _voicemeeterWriteLock = new();
    private Task _voicemeeterWriteChain = Task.CompletedTask;

    private string _voicemeeterStatusText = "Voicemeeter: 確認中…";
    public string VoicemeeterStatusText
    {
        get => _voicemeeterStatusText;
        private set => SetProperty(ref _voicemeeterStatusText, value);
    }

    private bool _isVoicemeeterConnected;
    public bool IsVoicemeeterConnected
    {
        get => _isVoicemeeterConnected;
        private set
        {
            if (SetProperty(ref _isVoicemeeterConnected, value))
            {
                OnPropertyChanged(nameof(CanAdjustSoloCast));
                OnPropertyChanged(nameof(CanAdjustWireless));
                OnPropertyChanged(nameof(ShowVoicemeeterLaunchButton));
            }
        }
    }

    private bool _voicemeeterDllAvailable;
    public bool ShowVoicemeeterLaunchButton =>
        _voicemeeterDllAvailable && !_isVoicemeeterConnected;

    public ICommand LaunchVoicemeeterCommand { get; private set; } = null!;

    // ---- Phase 5.7: Voicemeeter install guide popup -----------------
    // Shown when the user reaches for mixing (opens the 送信先 panel
    // or the wiring window) but Voicemeeter is not installed, so the
    // Discord / OBS sends cannot work. Never shown at startup, and
    // 「今後表示しない」 opts out permanently (⚙ menu reopens it).
    private bool _voicemeeterInstallKnown;
    private bool _isVoicemeeterGuideOpen;
    private bool _voicemeeterGuideDontShowAgain;

    public bool IsVoicemeeterGuideOpen
    {
        get => _isVoicemeeterGuideOpen;
        private set => SetProperty(ref _isVoicemeeterGuideOpen, value);
    }

    /// <summary>Checkbox state inside the guide popup; applied to
    /// config when the popup is closed.</summary>
    public bool VoicemeeterGuideDontShowAgain
    {
        get => _voicemeeterGuideDontShowAgain;
        set => SetProperty(ref _voicemeeterGuideDontShowAgain, value);
    }

    /// <summary>Guide button next to the status line: only when
    /// Voicemeeter is missing (the launch button covers the
    /// installed-but-not-running case).</summary>
    public bool ShowVoicemeeterGuideButton =>
        _voicemeeterInstallKnown && !_voicemeeterDllAvailable;

    public string VoicemeeterGuideStatusText => _voicemeeterDllAvailable
        ? "このPCにはVoicemeeterがインストールされています。"
        : "このPCにはVoicemeeterがまだインストールされていません。";

    public ICommand OpenVoicemeeterGuideCommand { get; private set; } = null!;
    public ICommand CloseVoicemeeterGuideCommand { get; private set; } = null!;
    public ICommand OpenVoicemeeterDownloadCommand { get; private set; } = null!;

    /// <summary>Open the guide if Voicemeeter is missing and the user
    /// has not opted out. Called from mixing-related actions only.</summary>
    public void MaybeShowVoicemeeterGuide()
    {
        if (!_voicemeeterInstallKnown || _voicemeeterDllAvailable ||
            (_config.VoicemeeterGuideDismissed ?? false) || IsVoicemeeterGuideOpen)
            return;
        VoicemeeterGuideDontShowAgain = false;
        IsVoicemeeterGuideOpen = true;
        _logger.Info("Voicemeeter guide popup shown (not installed).");
    }

    private void OpenVoicemeeterGuide()
    {
        // Explicit reopen from ⚙: show regardless of opt-out/install,
        // with the checkbox reflecting the saved opt-out.
        VoicemeeterGuideDontShowAgain = _config.VoicemeeterGuideDismissed ?? false;
        OnPropertyChanged(nameof(VoicemeeterGuideStatusText));
        IsVoicemeeterGuideOpen = true;
    }

    private void CloseVoicemeeterGuide()
    {
        if ((_config.VoicemeeterGuideDismissed ?? false) != VoicemeeterGuideDontShowAgain)
        {
            _config.VoicemeeterGuideDismissed = VoicemeeterGuideDontShowAgain;
            SaveConfigAsync();
        }
        IsVoicemeeterGuideOpen = false;
    }

    private void OpenVoicemeeterDownload()
    {
        try
        {
            // Official VB-Audio page for Voicemeeter Banana (the
            // edition SoundRoute's B1/B2 sends assume).
            Process.Start(new ProcessStartInfo
            {
                FileName = "https://vb-audio.com/Voicemeeter/banana.htm",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            _logger.Warn($"Failed to open Voicemeeter download page: {ex.Message}");
            ReportError("公式サイトを開けませんでした。ブラウザで vb-audio.com を開いてください。");
        }
    }

    // ---- Phase 4: built-in capture-board monitor ---------------------
    // Replaces mono-to-stereo + VB-Cable: board audio is captured and
    // played to the default output inside SoundRoute, following
    // default-device switches. Footer toggle + status; auto-start and
    // last on/off state persist in config (captureMonitor).
    private CaptureMonitorService? _captureMonitor;
    private bool _captureMonitorOn;
    private string _captureMonitorStatusText = "キャプチャ音: 停止中";
    private bool _captureMonitorHasSignal;
    private bool _captureMonitorLegacyWarning;

    /// <summary>Toggle state shown in the footer (desired on/off,
    /// independent of whether the board is currently present).</summary>
    public bool IsCaptureMonitorOn
    {
        get => _captureMonitorOn;
        private set
        {
            if (SetProperty(ref _captureMonitorOn, value))
                OnPropertyChanged(nameof(CaptureMonitorToggleText));
        }
    }

    public string CaptureMonitorToggleText => _captureMonitorOn ? "キャプチャ音を止める" : "キャプチャ音を聞く";

    public string CaptureMonitorStatusText
    {
        get => _captureMonitorStatusText;
        private set => SetProperty(ref _captureMonitorStatusText, value);
    }

    /// <summary>Signal dot: true while non-silent board audio arrives.</summary>
    public bool CaptureMonitorHasSignal
    {
        get => _captureMonitorHasSignal;
        private set => SetProperty(ref _captureMonitorHasSignal, value);
    }

    /// <summary>True when the old mono-to-stereo chain is also feeding
    /// VB-Cable while the built-in monitor is on (sound would double).</summary>
    public bool CaptureMonitorLegacyWarning
    {
        get => _captureMonitorLegacyWarning;
        private set => SetProperty(ref _captureMonitorLegacyWarning, value);
    }

    public bool CaptureMonitorAutoStart
    {
        get => _config.CaptureMonitor.AutoStart;
        set
        {
            if (_config.CaptureMonitor.AutoStart == value) return;
            _config.CaptureMonitor.AutoStart = value;
            OnPropertyChanged();
            SaveConfigAsync();
        }
    }

    public ICommand ToggleCaptureMonitorCommand { get; private set; } = null!;

    /// <summary>Phase 5.18: footer chip click toggles INZONE
    /// auto-switch; the chip always shows ON/OFF + buds state.</summary>
    public ICommand ToggleDongleAutoSwitchCommand { get; private set; } = null!;

    private void ToggleCaptureMonitor()
    {
        SetCaptureMonitor(!_captureMonitorOn, userInitiated: true);
    }

    private void SetCaptureMonitor(bool on, bool userInitiated)
    {
        _captureMonitor ??= CreateCaptureMonitor();
        IsCaptureMonitorOn = on;
        _config.CaptureMonitor.Enabled = on;
        SaveConfigAsync();
        if (on)
        {
            _captureMonitor.Start();
            if (userInitiated && _captureMonitor.IsLegacyPathActive)
                ReportError("旧mono-to-stereoも動いているようです。音が二重になるので止めてください");
        }
        else
        {
            _captureMonitor.Stop();
        }
        RefreshCaptureMonitorStatus();
    }

    private CaptureMonitorService CreateCaptureMonitor()
    {
        var service = new CaptureMonitorService(_logger);
        service.StateChanged += (_, _) =>
        {
            if (_disposed) return;
            _dispatcher.BeginInvoke(RefreshCaptureMonitorStatus, DispatcherPriority.Normal);
        };
        return service;
    }

    private void RefreshCaptureMonitorStatus()
    {
        if (_disposed) return;
        var monitor = _captureMonitor;
        CaptureMonitorHasSignal = monitor?.HasSignal ?? false;
        CaptureMonitorLegacyWarning = _captureMonitorOn && (monitor?.IsLegacyPathActive ?? false);
        CaptureMonitorStatusText = !_captureMonitorOn || monitor == null
            ? "キャプチャ音: 停止中"
            : monitor.State switch
            {
                CaptureMonitorState.Running => CaptureMonitorHasSignal
                    ? $"キャプチャ音: 再生中（信号あり）→ {monitor.RenderDeviceName}"
                    : $"キャプチャ音: 再生中（信号なし）→ {monitor.RenderDeviceName}",
                CaptureMonitorState.NoDevice => "キャプチャ音: デバイス未接続（接続で自動開始）",
                CaptureMonitorState.Error => $"キャプチャ音: エラー（{monitor.LastError}）",
                _ => "キャプチャ音: 停止中"
            };
        if (CaptureMonitorLegacyWarning)
            CaptureMonitorStatusText += " ※旧mono-to-stereoと二重の可能性";
    }

    // ---- Phase 5: INZONE Buds dongle auto-switch ---------------------
    // Replaces the external DongleAudioSwitch: buds out of the case ->
    // default output to INZONE Buds-Game, back in the case -> restore
    // the previous default. The USB dongle itself stays plugged in and
    // endpoint state cannot signal presence (real PC, 2026-12-25:
    // Game stays Active, Chat stays Disabled either way), so Phase 5.2
    // reads presence from the dongle HID battery query instead — the
    // existing tools' method (InzoneBudsHidService). HID changes feed
    // a fresh device snapshot into ApplyDevicesSnapshot, the ~1s poll
    // is the insurance path, and a 700ms stability window absorbs
    // flapping while the buds connect. Unknown HID answers (open
    // failure / I/O error) never count as an edge.
    //
    // Manual-change safety (edge-triggered, never level-triggered):
    //  - switching away by hand while the buds are out is never
    //    overridden; the next auto-switch waits for the next
    //    out-of-case edge.
    //  - restore on case-in only happens when the auto-switch set the
    //    INZONE default itself (config AutoSwitched, persisted across
    //    restarts); any manual default change clears that flag.
    //  - if Windows itself falls back to another device the moment
    //    the endpoint disappears, the remembered return target still
    //    wins, unless the user switched by hand around that moment.
    private bool? _donglePresent;        // confirmed presence (null = no baseline yet)
    private bool? _donglePendingPresent; // candidate presence awaiting stability
    private DateTime _donglePendingSinceUtc;
    private string? _dongleEndpointId;   // last seen INZONE Buds-Game endpoint
    private string _dongleEndpointSignature = string.Empty;
    private string _dongleStatusText = "INZONE自動切替 ON・確認中";
    private bool _dongleLegacyRunning;
    private bool _dongleLegacyWarned;
    private DateTime _dongleLegacyCheckedUtc = DateTime.MinValue;
    private DateTime _lastManualRenderSwitchUtc = DateTime.MinValue;
    private DateTime _dongleLastAutoSwitchUtc = DateTime.MinValue;

    /// <summary>Footer status: detected buds state / return target /
    /// legacy-tool warning. Short on purpose (no truncation).</summary>
    public string DongleStatusText
    {
        get => _dongleStatusText;
        private set => SetProperty(ref _dongleStatusText, value);
    }

    /// <summary>True while DongleAudioSwitch.exe is running; the
    /// auto-switch pauses and the footer status turns red.</summary>
    public bool DongleLegacyWarning
    {
        get => _dongleLegacyRunning;
        private set => SetProperty(ref _dongleLegacyRunning, value);
    }

    public bool DongleAutoSwitchEnabled
    {
        get => _config.DongleAutoSwitch.Enabled;
        set
        {
            if (_config.DongleAutoSwitch.Enabled == value) return;
            _config.DongleAutoSwitch.Enabled = value;
            if (value)
            {
                // First HID observation after enabling is a baseline
                // only: buds already out must not yank the default.
                _donglePresent = null;
                _donglePendingPresent = null;
            }
            // Phase 5.8: HID polling keeps running either way; it also
            // drives whether the INZONE card is selectable. The toggle
            // only gates the automatic switching itself.
            _inzoneHid.Start();
            if (!value && _config.DongleAutoSwitch.AutoSwitched)
            {
                // Turning the feature off hands the default back to the
                // user: no restore will fire when the buds go in.
                _config.DongleAutoSwitch.AutoSwitched = false;
            }
            OnPropertyChanged();
            OnPropertyChanged(nameof(DongleAutoSwitchMenuHeader));
            SaveConfigAsync();
            RefreshDongleStatusText();
            ReportInfo(value
                ? "INZONE自動切替: ON（ケースから出した時に切替）"
                : "INZONE自動切替: OFF");
        }
    }

    /// <summary>Phase 5.18: ⚙ menu label carries the current state in
    /// words (the checkmark alone was hard to read).</summary>
    public string DongleAutoSwitchMenuHeader =>
        _config.DongleAutoSwitch.Enabled ? "INZONE自動切替（ON）" : "INZONE自動切替（OFF）";

    // Update check + one-click update.
    private string _updateAvailableText = string.Empty;
    private string? _updateReleaseUrl;
    private UpdateCheckService.UpdateInfo? _updateInfo;
    private bool _updateInstalling;
    private DispatcherTimer? _updateCheckTimer;
    private string? _updateNotifiedVersion;

    /// <summary>Header badge text, from the assembly version so it
    /// can never drift from the actual release (it was hardcoded
    /// and stuck at v1.0.6).</summary>
    public string AppVersionText =>
        $"v{UpdateCheckService.CurrentVersion.ToString(3)}";

    public bool HasUpdateAvailable => !string.IsNullOrEmpty(_updateAvailableText);

    public string UpdateAvailableText
    {
        get => _updateAvailableText;
        private set
        {
            if (SetProperty(ref _updateAvailableText, value))
                OnPropertyChanged(nameof(HasUpdateAvailable));
        }
    }

    public bool UpdateCheckEnabled
    {
        get => _config.UpdateCheckEnabled ?? true;
        set
        {
            if ((_config.UpdateCheckEnabled ?? true) == value) return;
            _config.UpdateCheckEnabled = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(UpdateCheckMenuHeader));
            SaveConfigAsync();
            if (value)
            {
                StartUpdateCheck();
                StartUpdateCheckTimer();
            }
            else
            {
                _updateCheckTimer?.Stop();
            }
        }
    }

    public string UpdateCheckMenuHeader =>
        UpdateCheckEnabled ? "更新チェック（ON）" : "更新チェック（OFF）";

    public ICommand OpenUpdateReleaseCommand { get; private set; } = null!;

    /// <summary>Periodic re-check while resident (tray included):
    /// every 3 hours, so a release published during a long session
    /// is noticed without restarting. The toast is shown once per
    /// version; the footer button stays until updated.</summary>
    private void StartUpdateCheckTimer()
    {
        if (_updateCheckTimer != null)
        {
            if (!_updateCheckTimer.IsEnabled)
                _updateCheckTimer.Start();
            return;
        }
        _updateCheckTimer = new DispatcherTimer(
            DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromHours(3)
        };
        _updateCheckTimer.Tick += (_, _) =>
        {
            if (!_disposed && !_updateInstalling)
                StartUpdateCheck();
        };
        _updateCheckTimer.Start();
    }

    private void StartUpdateCheck()
    {
        if (!UpdateCheckEnabled) return;
        _ = Task.Run(async () =>
        {
            var info = await new UpdateCheckService(_logger).CheckAsync()
                .ConfigureAwait(false);
            if (info == null || _disposed) return;
            _dispatcher.BeginInvoke(() =>
            {
                if (_disposed) return;
                _updateReleaseUrl = info.ReleaseUrl;
                _updateInfo = info;
                if (_updateInstalling) return;
                UpdateAvailableText = $"新しいバージョン v{info.Version} があります（クリックで更新）";
                if (_updateNotifiedVersion != info.Version)
                {
                    _updateNotifiedVersion = info.Version;
                    ReportInfo(UpdateAvailableText, isUpdate: true);
                }
            });
        });
    }

    private void OpenUpdateRelease()
    {
        // One-click update: download, swap exe, relaunch. Falls
        // back to opening the release page when no asset is known.
        if (_updateInstalling) return;
        var info = _updateInfo;
        if (info == null || string.IsNullOrWhiteSpace(info.AssetUrl))
        {
            if (string.IsNullOrWhiteSpace(_updateReleaseUrl)) return;
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = _updateReleaseUrl,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                _logger.Warn($"Failed to open release page: {ex.Message}");
            }
            return;
        }

        _updateInstalling = true;
        UpdateAvailableText = $"v{info.Version} をダウンロード中… 0%";
        var progress = new Progress<int>(percent =>
            _dispatcher.BeginInvoke(() =>
            {
                if (!_disposed)
                    UpdateAvailableText =
                        $"v{info.Version} をダウンロード中… {percent}%";
            }));
        _ = Task.Run(async () =>
        {
            var ok = await new UpdateCheckService(_logger)
                .DownloadAndApplyAsync(info, progress)
                .ConfigureAwait(false);
            _dispatcher.BeginInvoke(() =>
            {
                _updateInstalling = false;
                if (ok)
                {
                    // New version already launched; exit this one.
                    Application.Current.Shutdown();
                }
                else if (!_disposed)
                {
                    UpdateAvailableText =
                        $"v{info.Version} の更新に失敗しました（クリックで再試行）";
                    ReportError("更新に失敗しました。ログを確認してください。");
                }
            });
        });
    }

    /// <summary>Called at the end of every ApplyDevicesSnapshot (UI
    /// thread): presence tracking, legacy-tool check, edge actions.</summary>
    private void UpdateDongleAutoSwitch(IReadOnlyList<AudioDeviceInfo> devices)
    {
        if (_disposed) return;

        var dongle = FindDongleGameEndpoint(devices);
        if (dongle != null)
            _dongleEndpointId = dongle.EndpointId;
        // Phase 5.2: presence comes from the dongle HID battery
        // query. Unknown / access-denied answers yield null and are
        // never treated as an edge; a missing dongle counts as absent
        // so a persisted auto-switch still restores. Buds reported
        // out but with no Game endpoint to switch to yet also defer.
        var hid = _inzoneHid.Latest;
        bool? present = hid.State switch
        {
            InzoneBudsPresenceState.OutOfCase => dongle != null ? true : null,
            InzoneBudsPresenceState.InCase => false,
            InzoneBudsPresenceState.DongleMissing => false,
            _ => null
        };

        // Diagnosis log: every INZONE endpoint (Game/Chat, render and
        // capture) with its state, whenever the set changes. This is
        // how the buds in/out signal is verified on the real machine.
        var signature = string.Join("|", devices
            .Where(d => d.FriendlyName.Contains("INZONE", StringComparison.OrdinalIgnoreCase))
            .OrderBy(d => d.Direction).ThenBy(d => d.FriendlyName, StringComparer.OrdinalIgnoreCase)
            .Select(d => $"{d.Direction}:{d.FriendlyName}={d.Status}{(d.IsDefault ? "*" : "")}"));
        if (signature != _dongleEndpointSignature)
        {
            _dongleEndpointSignature = signature;
            _logger.Info($"INZONE endpoints: {(signature.Length == 0 ? "(none)" : signature)}");
        }

        CheckDongleLegacyProcess();

        var defaultRender = devices.FirstOrDefault(d =>
            d.Direction == AudioDirection.Render && d.IsDefault);

        // External manual change (Windows settings / SoundSwitch)
        // while the buds are out: the user took over, so the pending
        // restore is cancelled and nothing is overridden later.
        if (_config.DongleAutoSwitch.AutoSwitched &&
            _donglePresent == true && present == true &&
            _pendingRenderEndpointId == null &&
            (DateTime.UtcNow - _dongleLastAutoSwitchUtc).TotalSeconds > 3 &&
            defaultRender != null &&
            !IsDongleEndpoint(defaultRender))
        {
            _config.DongleAutoSwitch.AutoSwitched = false;
            SaveConfigAsync();
            _logger.Info("Dongle auto-switch: manual default change detected, restore cancelled.");
        }

        // Stability window: a candidate state must hold for 700ms of
        // snapshots before it counts as an edge (connect flapping).
        var now = DateTime.UtcNow;
        if (present == null)
        {
            // No trustworthy HID answer: keep the confirmed state,
            // drop any pending candidate, fire nothing.
            _donglePendingPresent = null;
        }
        else if (_donglePendingPresent != present)
        {
            _donglePendingPresent = present;
            _donglePendingSinceUtc = now;
        }
        else if (_donglePresent != present &&
                 (now - _donglePendingSinceUtc).TotalMilliseconds >= 700)
        {
            var wasPresent = _donglePresent;
            _donglePresent = present;
            if (wasPresent == null)
            {
                // First confirmed observation is only a baseline: buds
                // already out at launch must not yank the default.
                // Exception: a persisted auto-switch whose buds went
                // back in while SoundRoute was closed still restores.
                if (present == false && _config.DongleAutoSwitch.AutoSwitched)
                    OnDongleBecameAbsent(devices, defaultRender);
            }
            else if (present == true)
            {
                OnDongleBecamePresent(devices, dongle!, defaultRender);
            }
            else
            {
                OnDongleBecameAbsent(devices, defaultRender);
            }
        }

        RefreshInzoneCardSelectability(devices);
        RefreshDongleStatusText();
    }

    /// <summary>Phase 5.8: while the buds are confirmed absent (both in
    /// the case, dongle not answering, or dongle missing) the INZONE
    /// output card(s) cannot be selected; taking a bud out re-enables
    /// them. Uses the confirmed (700ms-stable) presence, so connect
    /// flapping never flickers the card. Unknown / access-denied HID
    /// answers leave _donglePresent untouched, and before the first
    /// confirmed observation it is null: in both cases the card stays
    /// selectable exactly as before (never guess).</summary>
    private void RefreshInzoneCardSelectability(IReadOnlyList<AudioDeviceInfo> devices)
    {
        var inzoneEndpointIds = new HashSet<string>(
            devices
                .Where(d => d.FriendlyName.Contains(
                    "INZONE", StringComparison.OrdinalIgnoreCase))
                .Select(d => d.EndpointId),
            StringComparer.OrdinalIgnoreCase);
        // Only a currently-trustworthy absent answer disables the
        // card: if HID later becomes unreadable (Hub took the
        // collection, I/O error) the card is selectable again rather
        // than stuck disabled on a stale confirmed state.
        var hidState = _inzoneHid.Latest.State;
        var absent = _donglePresent == false &&
                     hidState is InzoneBudsPresenceState.InCase
                         or InzoneBudsPresenceState.DongleMissing;
        var reason = hidState == InzoneBudsPresenceState.InCase
            ? "ケース収納中"
            : "未接続";

        foreach (var card in RenderDevices.Concat(new[] { Inzone }).Distinct())
        {
            var isInzone =
                string.Equals(card.SlotId, "inzone", StringComparison.OrdinalIgnoreCase) ||
                inzoneEndpointIds.Contains(card.EndpointId) ||
                (_dongleEndpointId != null &&
                 string.Equals(card.EndpointId, _dongleEndpointId,
                     StringComparison.OrdinalIgnoreCase));
            card.IsSelectionDisabled = isInzone && absent;
            card.SelectionDisabledText = card.IsSelectionDisabled ? reason : string.Empty;
        }
    }

    /// <summary>Phase 5.2: HID presence changed (polling thread);
    /// re-apply a device snapshot on the UI thread so the edge logic
    /// in UpdateDongleAutoSwitch sees it promptly.</summary>
    private void OnInzoneHidChanged(object? sender, InzoneBudsHidResult result)
    {
        if (_disposed) return;
        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            var devices = _audioService.GetDevices();
            ApplyDevicesSnapshot(devices, Interlocked.Increment(ref _snapshotSeq));
        });
    }

    private void OnDongleBecamePresent(
        IReadOnlyList<AudioDeviceInfo> devices,
        AudioDeviceInfo dongle,
        AudioDeviceInfo? defaultRender)
    {
        if (!_config.DongleAutoSwitch.Enabled || _dongleLegacyRunning)
            return;
        if (defaultRender != null && IsDongleEndpoint(defaultRender) &&
            string.Equals(defaultRender.EndpointId, dongle.EndpointId, StringComparison.OrdinalIgnoreCase))
            return; // already the default; not our switch, no restore owed

        // Remember where to return to. An INZONE-family default (Chat)
        // is not a sensible return target; keep the older memory then.
        if (defaultRender != null && !IsDongleEndpoint(defaultRender))
        {
            _config.DongleAutoSwitch.ReturnEndpointId = defaultRender.EndpointId;
            _config.DongleAutoSwitch.ReturnDeviceName = CleanDeviceName(defaultRender.FriendlyName);
        }
        _config.DongleAutoSwitch.AutoSwitched = true;
        _dongleLastAutoSwitchUtc = DateTime.UtcNow;
        SaveConfigAsync();
        _logger.Info(
            $"Dongle auto-switch: buds out, default -> '{dongle.FriendlyName}' " +
            $"(return: {_config.DongleAutoSwitch.ReturnDeviceName ?? "fallback"})");

        if (SwitchDongleDefault(devices, dongle.EndpointId, dongle.FriendlyName))
            ReportInfo("INZONE Budsを検知 → 既定出力を切替");
        else
        {
            _config.DongleAutoSwitch.AutoSwitched = false;
            SaveConfigAsync();
        }
    }

    private void OnDongleBecameAbsent(
        IReadOnlyList<AudioDeviceInfo> devices,
        AudioDeviceInfo? defaultRender)
    {
        if (!_config.DongleAutoSwitch.AutoSwitched)
            return;
        _config.DongleAutoSwitch.AutoSwitched = false;
        SaveConfigAsync();

        if (!_config.DongleAutoSwitch.Enabled || _dongleLegacyRunning)
            return;

        // The user switched by hand around the case-in moment: their
        // choice stands, no restore on top of it.
        if ((DateTime.UtcNow - _lastManualRenderSwitchUtc).TotalSeconds < 5 &&
            defaultRender != null && !IsDongleEndpoint(defaultRender))
        {
            _logger.Info("Dongle auto-switch: manual switch near case-in, restore skipped.");
            return;
        }

        var target = FindDongleReturnTarget(devices);
        if (target == null)
        {
            _logger.Warn("Dongle auto-switch: no active return target found.");
            return;
        }
        if (defaultRender != null &&
            string.Equals(defaultRender.EndpointId, target.EndpointId, StringComparison.OrdinalIgnoreCase))
            return; // Windows already fell back to the return target

        _dongleLastAutoSwitchUtc = DateTime.UtcNow;
        _logger.Info(
            $"Dongle auto-switch: buds in case, default -> '{target.FriendlyName}'");
        if (SwitchDongleDefault(devices, target.EndpointId, target.FriendlyName))
            ReportInfo($"INZONE Buds収納 → {CleanDeviceName(target.FriendlyName)}へ復帰");
    }

    /// <summary>Remembered return endpoint if still active, else the
    /// first sensible active render device (known speakers first,
    /// virtual endpoints and INZONE excluded).</summary>
    private AudioDeviceInfo? FindDongleReturnTarget(IReadOnlyList<AudioDeviceInfo> devices)
    {
        var returnId = _config.DongleAutoSwitch.ReturnEndpointId;
        if (!string.IsNullOrWhiteSpace(returnId))
        {
            var remembered = devices.FirstOrDefault(d =>
                d.Direction == AudioDirection.Render &&
                d.Status == AudioDeviceStatus.Active &&
                string.Equals(d.EndpointId, returnId, StringComparison.OrdinalIgnoreCase));
            if (remembered != null && !IsDongleEndpoint(remembered))
                return remembered;
        }

        return devices
            .Where(d => d.Direction == AudioDirection.Render &&
                        d.Status == AudioDeviceStatus.Active &&
                        !IsDongleEndpoint(d) &&
                        !VirtualRenderTokens.Any(t =>
                            d.FriendlyName.Contains(t, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(d => d.FriendlyName.Contains("EDIFIER", StringComparison.OrdinalIgnoreCase) ? 0
                        : d.FriendlyName.Contains("FiiO", StringComparison.OrdinalIgnoreCase) ? 1
                        : 2)
            .ThenBy(d => d.FriendlyName, StringComparer.CurrentCultureIgnoreCase)
            .FirstOrDefault();
    }

    /// <summary>Switches the default render endpoint, reusing the card
    /// path (optimistic UI) when a card exists for the endpoint.</summary>
    private bool SwitchDongleDefault(
        IReadOnlyList<AudioDeviceInfo> devices, string endpointId, string friendlyName)
    {
        var card = RenderDevices.FirstOrDefault(c =>
            string.Equals(c.EndpointId, endpointId, StringComparison.OrdinalIgnoreCase));
        if (card != null)
            return SwitchDefaultByCard(card, fromDongleAutoSwitch: true);

        // No card (e.g. endpoint just vanished from the strip): switch
        // directly; formats/defaults of other roles are handled by
        // the same isolated PolicyConfig adapter. Phase 5.17: this
        // path goes through the same generation/pending bookkeeping
        // as the card path, so a rapid manual switch cannot be
        // overwritten by this late COM call.
        var includeComm = _config.ChangeCommunicationsDevice;
        var name = CleanDeviceName(friendlyName);
        var timeline = Stopwatch.StartNew();
        var previousConfirmedId = _confirmedDefaultRenderEndpointId;
        var previousRenderName = DefaultRenderName;
        _confirmedDefaultRenderEndpointId = endpointId;
        var gen = Interlocked.Increment(ref _renderSwitchGeneration);
        _pendingRenderEndpointId = endpointId;
        _pendingRenderSinceUtc = DateTime.UtcNow;
        DefaultRenderName = name;
        _logger.Info(
            $"Switch timeline: dongle -> '{name}' uiInitiation={timeline.ElapsedMilliseconds}ms");
        _ = Task.Factory.StartNew(() =>
        {
            bool ok;
            string? err;
            long lockWaitMs;
            lock (_defaultSwitchLock)
            {
                lockWaitMs = timeline.ElapsedMilliseconds;
                if (gen != Volatile.Read(ref _renderSwitchGeneration))
                    return; // superseded; the latest switch wins
                ok = _deviceSwitcher.TrySetDefaultEndpoint(endpointId, includeComm, out err);
            }
            _logger.Info(
                $"Switch timeline: dongle -> '{name}' comDone={timeline.ElapsedMilliseconds}ms " +
                $"switchLockWait={lockWaitMs}ms ok={ok}");
            _dispatcher.BeginInvoke(() =>
            {
                if (_disposed || gen != Volatile.Read(ref _renderSwitchGeneration))
                    return;
                if (ok)
                {
                    // Phase 5.18: mark the cached snapshot instead of a
                    // full Refresh() re-enumeration on the switch path;
                    // sessions-only refresh instead.
                    _audioService.MarkDefaultEndpoint(endpointId, includeComm);
                    _audioService.InvalidateSessionCache();
                    RefreshSnapshotAsync(forceRefreshAudio: false, forceRefreshSessions: true);
                    SchedulePostSwitchSessionRefresh(gen);
                }
                else
                {
                    _pendingRenderEndpointId = null;
                    _confirmedDefaultRenderEndpointId = previousConfirmedId;
                    DefaultRenderName = previousRenderName;
                    ReportError(err ?? $"「{name}」への切替に失敗しました。");
                }
            });
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        return true;
    }

    private static AudioDeviceInfo? FindDongleGameEndpoint(IReadOnlyList<AudioDeviceInfo> devices) =>
        devices
            .Where(d => d.Direction == AudioDirection.Render &&
                        d.FriendlyName.Contains("INZONE", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(d => d.FriendlyName.Contains("Game", StringComparison.OrdinalIgnoreCase))
            .ThenBy(d => d.FriendlyName.Contains("Chat", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(d => d.Status == AudioDeviceStatus.Active)
            .ThenByDescending(d => d.IsDefault)
            .FirstOrDefault();

    private bool IsDongleEndpoint(AudioDeviceInfo device) =>
        device.FriendlyName.Contains("INZONE", StringComparison.OrdinalIgnoreCase) ||
        (_dongleEndpointId != null &&
         string.Equals(device.EndpointId, _dongleEndpointId, StringComparison.OrdinalIgnoreCase));

    /// <summary>External DongleAudioSwitch detection (checked at most
    /// every 5s): while it runs, auto actions pause and the footer
    /// warns, so the two tools never fight over the default.</summary>
    private void CheckDongleLegacyProcess()
    {
        var now = DateTime.UtcNow;
        if ((now - _dongleLegacyCheckedUtc).TotalSeconds < 5)
            return;
        _dongleLegacyCheckedUtc = now;

        var running = false;
        try
        {
            var processes = Process.GetProcessesByName("DongleAudioSwitch");
            running = processes.Length > 0;
            foreach (var process in processes)
                process.Dispose();
        }
        catch
        {
            // Process enumeration is best-effort only.
        }

        if (running == _dongleLegacyRunning)
            return;
        DongleLegacyWarning = running;
        if (running && _config.DongleAutoSwitch.Enabled && !_dongleLegacyWarned)
        {
            _dongleLegacyWarned = true;
            ReportError("DongleAudioSwitchも動いているため、INZONE自動切替を一時停止しています");
        }
        if (!running)
            _dongleLegacyWarned = false;
    }


    private void RefreshDongleStatusText()
    {
        // Phase 5.18: the ON/OFF state is always in the text (the old
        // ON state showed only 装着中/収納中, so whether auto-switch
        // was enabled was not readable at a glance). The footer chip
        // dot is green for ON, grey for OFF, red for the legacy-tool
        // pause; clicking the chip toggles.
        if (!_config.DongleAutoSwitch.Enabled)
        {
            DongleStatusText = "INZONE自動切替 OFF";
            return;
        }
        if (_dongleLegacyRunning)
        {
            DongleStatusText = "INZONE自動切替 ON・二重のため停止中";
            return;
        }
        var hid = _inzoneHid.Latest;
        if (hid.State == InzoneBudsPresenceState.AccessDenied)
        {
            // INZONE Hub etc. holds the HID collection: say so instead
            // of guessing presence.
            DongleStatusText = "INZONE自動切替 ON・HID競合で検知不可";
            return;
        }
        DongleStatusText = _donglePresent switch
        {
            true => _config.DongleAutoSwitch.AutoSwitched &&
                    !string.IsNullOrWhiteSpace(_config.DongleAutoSwitch.ReturnDeviceName)
                ? $"INZONE自動切替 ON・装着中（収納で{_config.DongleAutoSwitch.ReturnDeviceName}へ復帰）"
                : hid.LeftPercent is { } left && left != 0xFF &&
                  hid.RightPercent is { } right && right != 0xFF
                    ? $"INZONE自動切替 ON・装着中 L{left}% R{right}%"
                    : "INZONE自動切替 ON・装着中",
            false => hid.State == InzoneBudsPresenceState.DongleMissing ||
                     _dongleEndpointId == null
                ? "INZONE自動切替 ON・未検出"
                : "INZONE自動切替 ON・収納中",
            _ => "INZONE自動切替 ON・確認中"
        };
    }

    public bool CanAdjustSoloCast =>
        _isVoicemeeterConnected && _voicemeeterStripBySource.ContainsKey("solocast");
    public bool CanAdjustWireless =>
        _isVoicemeeterConnected && _voicemeeterStripBySource.ContainsKey("wireless");

    private double _soloCastGainDb;
    public double SoloCastGainDb
    {
        get => _soloCastGainDb;
        set
        {
            if (SetProperty(ref _soloCastGainDb, Math.Round(value * 2) / 2))
            {
                OnPropertyChanged(nameof(SoloCastGainText));
                if (!_applyingVoicemeeterState &&
                    _voicemeeterStripBySource.TryGetValue("solocast", out var strip))
                    _voicemeeter.SetStripGainDb(strip, _soloCastGainDb);
            }
        }
    }
    public string SoloCastGainText => $"{_soloCastGainDb:+0.0;-0.0;0.0} dB";

    private double _soloCastComp;
    public double SoloCastComp
    {
        get => _soloCastComp;
        set
        {
            if (SetProperty(ref _soloCastComp, Math.Round(value, 1)))
            {
                OnPropertyChanged(nameof(SoloCastCompText));
                if (!_applyingVoicemeeterState &&
                    _voicemeeterStripBySource.TryGetValue("solocast", out var strip))
                    _voicemeeter.SetStripComp(strip, _soloCastComp);
            }
        }
    }
    public string SoloCastCompText => $"{_soloCastComp:0.0}";

    private double _wirelessGainDb;
    public double WirelessGainDb
    {
        get => _wirelessGainDb;
        set
        {
            if (SetProperty(ref _wirelessGainDb, Math.Round(value * 2) / 2))
            {
                OnPropertyChanged(nameof(WirelessGainText));
                if (!_applyingVoicemeeterState &&
                    _voicemeeterStripBySource.TryGetValue("wireless", out var strip))
                    _voicemeeter.SetStripGainDb(strip, _wirelessGainDb);
            }
        }
    }
    public string WirelessGainText => $"{_wirelessGainDb:+0.0;-0.0;0.0} dB";

    private double _wirelessComp;
    public double WirelessComp
    {
        get => _wirelessComp;
        set
        {
            if (SetProperty(ref _wirelessComp, Math.Round(value, 1)))
            {
                OnPropertyChanged(nameof(WirelessCompText));
                if (!_applyingVoicemeeterState &&
                    _voicemeeterStripBySource.TryGetValue("wireless", out var strip))
                    _voicemeeter.SetStripComp(strip, _wirelessComp);
            }
        }
    }
    public string WirelessCompText => $"{_wirelessComp:0.0}";

    /// <summary>Phase 3: identify which Potato strip each diagram source
    /// lives on, by strip label / hardware device name. The first
    /// virtual strip is the PC sound (Voicemeeter Input / VAIO).</summary>
    private Dictionary<string, int> MapVoicemeeterStrips(
        IReadOnlyList<VoicemeeterStripInfo> strips)
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var used = new HashSet<int>();
        void TryMap(string sourceId, Func<VoicemeeterStripInfo, bool> match)
        {
            var strip = strips.FirstOrDefault(st => !used.Contains(st.Index) && match(st));
            if (strip != null)
            {
                map[sourceId] = strip.Index;
                used.Add(strip.Index);
            }
        }
        static bool Contains(VoicemeeterStripInfo st, params string[] tokens) =>
            tokens.Any(t =>
                st.Label.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                st.DeviceName.Contains(t, StringComparison.OrdinalIgnoreCase));

        TryMap("solocast", st => Contains(st, "SoloCast", "Solo Cast", "HyperX"));
        TryMap("wireless", st => Contains(st, "Wireless"));
        TryMap("capture", st => Contains(st, "MiraBox", "CABLE", "Capture", "キャプチャ"));
        TryMap("discordvoice", st => Contains(st, "Discord"));
        // PC sound = first virtual input strip (Voicemeeter Input / VAIO).
        TryMap("pcapps", st => st.Index >= _voicemeeter.HardwareStripCount);
        // Fallback by strip order for anything name matching missed
        // (empty/mangled label or device name): hardware strips in
        // order are the two mics then the capture board on the
        // reference setup, virtual strips are PC sound then AUX.
        // Without this an unidentified mic stays display-only and
        // its wire/gain silently never reach Voicemeeter.
        foreach (var sourceId in new[] { "solocast", "wireless", "capture" })
        {
            if (!map.ContainsKey(sourceId))
                TryMap(sourceId, st => st.Index < _voicemeeter.HardwareStripCount);
        }
        if (!map.ContainsKey("discordvoice"))
            TryMap("discordvoice", st => st.Index >= _voicemeeter.HardwareStripCount);
        return map;
    }

    /// <summary>Phase 3: read Potato state and make the diagram show
    /// reality: mapped wires follow the actual B1/B2 sends, mic
    /// gain/comp sliders follow the strips. Called from the device
    /// snapshot (~1s); cheap when nothing is dirty.</summary>
    private void RefreshVoicemeeterState(bool voicemeeterProcessRunning)
    {
        _voicemeeter.EnsureLoggedIn();
        if (!_voicemeeterInstallKnown ||
            _voicemeeterDllAvailable != _voicemeeter.IsDllAvailable)
        {
            _voicemeeterInstallKnown = true;
            _voicemeeterDllAvailable = _voicemeeter.IsDllAvailable;
            OnPropertyChanged(nameof(ShowVoicemeeterLaunchButton));
            OnPropertyChanged(nameof(ShowVoicemeeterGuideButton));
            OnPropertyChanged(nameof(VoicemeeterGuideStatusText));
        }

        if (!_voicemeeter.IsLoggedIn ||
            (!voicemeeterProcessRunning && !_voicemeeter.IsServerRunning))
        {
            IsVoicemeeterConnected = false;
            VoicemeeterStatusText = !_voicemeeter.IsDllAvailable
                ? "Voicemeeter 未検出"
                : "Voicemeeter 未起動";
            return;
        }

        var strips = _voicemeeter.ReadStrips();
        if (strips.Count == 0)
        {
            IsVoicemeeterConnected = false;
            VoicemeeterStatusText = "Voicemeeter 応答なし";
            return;
        }

        var map = MapVoicemeeterStrips(strips);
        var mapChanged = map.Count != _voicemeeterStripBySource.Count ||
            map.Any(kv => !_voicemeeterStripBySource.TryGetValue(kv.Key, out var v) || v != kv.Value);
        if (mapChanged)
        {
            _voicemeeterStripBySource.Clear();
            foreach (var kv in map)
                _voicemeeterStripBySource[kv.Key] = kv.Value;
            OnPropertyChanged(nameof(CanAdjustSoloCast));
            OnPropertyChanged(nameof(CanAdjustWireless));
            _logger.Info("Voicemeeter strip map: " +
                string.Join(", ", map.Select(kv => $"{kv.Key}=Strip[{kv.Value}]")) +
                " | strips: " + string.Join("; ", strips.Select(st =>
                    $"[{st.Index}] label='{st.Label}' device='{st.DeviceName}' " +
                    $"gain={st.GainDb:0.0} B1={(st.SendB1 ? 1 : 0)} B2={(st.SendB2 ? 1 : 0)}")));
        }
        IsVoicemeeterConnected = true;

        var unmapped = new[] { "solocast", "wireless", "pcapps", "capture", "discordvoice" }
            .Count(id => !map.ContainsKey(id));
        VoicemeeterStatusText = unmapped == 0
            ? "Voicemeeter 接続中"
            : "Voicemeeter 接続中（一部表示のみ）";

        // Actual B1/B2 sends win over the saved diagram state.
        var linksChanged = false;
        _applyingVoicemeeterState = true;
        try
        {
            foreach (var (sourceId, stripIndex) in map)
            {
                var strip = strips.First(st => st.Index == stripIndex);
                if (IsLinkEnabled(sourceId, "discord") != strip.SendB1 &&
                    IsRoutingPairAllowed(sourceId, "discord") &&
                    !IsPendingRoutingLink(sourceId, "discord", strip.SendB1))
                {
                    SetLinkEnabled(sourceId, "discord", strip.SendB1);
                    linksChanged = true;
                }
                if (IsLinkEnabled(sourceId, "streammix") != strip.SendB2 &&
                    !IsPendingRoutingLink(sourceId, "streammix", strip.SendB2))
                {
                    SetLinkEnabled(sourceId, "streammix", strip.SendB2);
                    linksChanged = true;
                }
                // Phase 5.14: B3 (Potato only; reads as off elsewhere,
                // and the node is hidden then, so nothing shows).
                if (IsLinkEnabled(sourceId, "bus3") != strip.SendB3 &&
                    !IsPendingRoutingLink(sourceId, "bus3", strip.SendB3))
                {
                    SetLinkEnabled(sourceId, "bus3", strip.SendB3);
                    linksChanged = true;
                }
                if (sourceId == "solocast")
                {
                    SoloCastGainDb = strip.GainDb;
                    SoloCastComp = strip.Comp;
                }
                else if (sourceId == "wireless")
                {
                    WirelessGainDb = strip.GainDb;
                    WirelessComp = strip.Comp;
                }
            }
        }
        finally
        {
            _applyingVoicemeeterState = false;
        }

        if (linksChanged)
        {
            SaveConfigAsync();
            NotifyDiscordMixChanged(save: false);
            NotifyStreamMixChanged(save: false);
        }
        else if (_voicemeeter.IsParametersDirty())
        {
            RoutingVisualChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Phase 2.18: refresh the small bus-name labels and route
    /// readiness dots under the Discord / OBS destination nodes, using
    /// the bus endpoint names actually present on this PC.</summary>
    private void RefreshSendDestinationGuide(IReadOnlyList<AudioDeviceInfo> devices)
    {
        var captureDevices = devices
            .Where(d => d.Direction == AudioDirection.Capture)
            .ToList();
        var busB1 = captureDevices.FirstOrDefault(d =>
            d.FriendlyName.Contains("Out B1", StringComparison.OrdinalIgnoreCase));
        var busB2 = captureDevices.FirstOrDefault(d =>
            d.FriendlyName.Contains("Out B2", StringComparison.OrdinalIgnoreCase));
        var busB3 = captureDevices.FirstOrDefault(d =>
            d.FriendlyName.Contains("Out B3", StringComparison.OrdinalIgnoreCase));
        var anyBus = captureDevices.Any(d =>
            d.FriendlyName.Contains("Voicemeeter Out", StringComparison.OrdinalIgnoreCase));
        var running = IsVoicemeeterRunning();
        RefreshVoicemeeterState(running);
        // The Remote API probe is authoritative when it answers.
        running = running || _voicemeeter.IsServerRunning;

        DiscordBusName = ShortBusName(busB1?.FriendlyName, "Voicemeeter Out B1");
        StreamBusName = ShortBusName(busB2?.FriendlyName, "Voicemeeter Out B2");
        IsDiscordRouteReady = running && busB1?.Status == AudioDeviceStatus.Active;
        IsStreamRouteReady = running && busB2?.Status == AudioDeviceStatus.Active;
        IsBus3RouteReady = running && busB3?.Status == AudioDeviceStatus.Active;
        // Phase 5.14: B3 exists only on Potato. Show the third
        // destination only when the engine itself says Potato;
        // an Out B3 endpoint can linger on a Banana PC and must
        // not bring the destination back.
        IsBus3Available = _voicemeeter.VoicemeeterType == 3;
        // Effective receiver line per destination: the user's
        // override when set, else the actual endpoint name.
        foreach (var item in MixDestinations)
        {
            var (endpoint, fallback, ready) = item.BusLabel switch
            {
                "B1" => (busB1, "Voicemeeter Out B1", IsDiscordRouteReady),
                "B2" => (busB2, "Voicemeeter Out B2", IsStreamRouteReady),
                _ => (busB3, "Voicemeeter Out B3", IsBus3RouteReady)
            };
            item.ReceiverDisplay = string.IsNullOrWhiteSpace(item.ReceiverLabel)
                ? ShortBusName(endpoint?.FriendlyName, fallback)
                : item.ReceiverLabel.Trim();
            item.IsReady = ready;
            item.IsAvailable = item.BusLabel != "B3" || _isBus3Available;
        }
        if (MixDestinations.Count >= 2)
        {
            DiscordBusName = MixDestinations[0].ReceiverDisplay;
            StreamBusName = MixDestinations[1].ReceiverDisplay;
        }

        // Voicemeeter not running: nothing reaches Discord / OBS.
        var warning = !running && anyBus
            ? "⚠ Voicemeeter未起動 — 音は届きません"
            : string.Empty;
        if (!string.Equals(_voicemeeterWarningText, warning, StringComparison.Ordinal))
        {
            VoicemeeterWarningText = warning;
            OnPropertyChanged(nameof(HasVoicemeeterWarning));
        }
    }

    // ---- Phase 2.4 tabs & two-tap connection ----
    public string ActiveTab
    {
        get => _activeTab;
        private set
        {
            if (SetProperty(ref _activeTab, value))
            {
                OnPropertyChanged(nameof(IsListenTab));
                OnPropertyChanged(nameof(IsSendTab));
                SelectedSourceId = null;
                RoutingVisualChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    public bool IsListenTab => string.Equals(ActiveTab, "Listen", StringComparison.OrdinalIgnoreCase);
    public bool IsSendTab => string.Equals(ActiveTab, "Send", StringComparison.OrdinalIgnoreCase);

    public string? SelectedSourceId
    {
        get => _selectedSourceId;
        private set
        {
            if (SetProperty(ref _selectedSourceId, value))
            {
                OnPropertyChanged(nameof(HasSelectedSource));
                OnPropertyChanged(nameof(SelectionHintText));
                RefreshSelectionStates();
                RoutingVisualChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    public bool HasSelectedSource => _selectedSourceId != null;

    public string SelectionHintText => _selectedSourceId == null
        ? "入力カードをクリックすると、行き先を選べます"
        : $"接続元: {SourceDisplayName(_selectedSourceId)} — 行き先カードをクリック";

    private static string SourceDisplayName(string slotId) => slotId switch
    {
        "solocast" => "SoloCast",
        "wireless" => "Wireless",
        "capture" => "キャプチャ",
        "pcapps" => "PC Apps",
        _ => slotId
    };

    private static readonly string[] ListenSources = ["capture", "pcapps"];
    private static readonly string[] ListenDestinations = ["edifier", "fiio", "inzone"];
    private static readonly string[] SendSources = ["solocast", "wireless"];
    private static readonly string[] SendDestinations = ["discord", "streammix", "bus3"];

    /// <summary>Phase 2.33: close every open rename editor, saving the
    /// typed name (outside click / window deactivation). Inline-rename
    /// convention: clicking away confirms, Esc / 取消 discards.</summary>
    public void CommitRenameEditors()
    {
        foreach (var card in RenderDevices.Concat(CaptureDevices)
                     .Concat(AllCards).Distinct())
            if (card.IsEditingName)
                card.CommitRenameCommand.Execute(null);
        foreach (var app in AppSessions)
            if (app.IsEditingName)
                app.CommitRenameCommand.Execute(null);
    }

    public bool IsLinkEnabled(string sourceId, string destinationId) =>
        _config.RoutingLinks.Any(l =>
            string.Equals(l.SourceId, sourceId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(l.DestinationId, destinationId, StringComparison.OrdinalIgnoreCase) &&
            l.Enabled);

    private void SetLinkEnabled(string sourceId, string destinationId, bool enabled)
    {
        var link = _config.RoutingLinks.FirstOrDefault(l =>
            string.Equals(l.SourceId, sourceId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(l.DestinationId, destinationId, StringComparison.OrdinalIgnoreCase));
        if (link == null)
        {
            link = new RoutingLink { SourceId = sourceId, DestinationId = destinationId };
            _config.RoutingLinks.Add(link);
        }
        link.Enabled = enabled;
    }

    /// <summary>Phase 2.18: connections offered by the send wiring
    /// diagram. Every source may feed either destination except
    /// Discord相手の声 → Discord, which would loop the call back.</summary>
    public static bool IsRoutingPairAllowed(string sourceId, string destinationId) =>
        destinationId is "discord" or "streammix" or "bus3" &&
        sourceId is "solocast" or "wireless" or "pcapps" or "capture" or "discordvoice" &&
        !(sourceId == "discordvoice" && destinationId == "discord");

    /// <summary>Phase 2.18: toggle one wire of the send diagram and
    /// persist it to routingLinks. Display/selection only until the
    /// Phase 3 Voicemeeter bus control lands.</summary>
    public void ToggleRoutingLink(string sourceId, string destinationId) =>
        SetRoutingLink(sourceId, destinationId, !IsLinkEnabled(sourceId, destinationId));

    /// <summary>Phase 2.19: set one wire of the send diagram to an
    /// explicit state (drag connect / reconnect / disconnect) and
    /// persist it to routingLinks.</summary>
    // Phase 2.20: true while a just-made wire change is still being
    // confirmed by Voicemeeter. Once the engine reports the expected
    // value (or the grace period ends) the pending entry is dropped
    // and real state wins again.
    private bool IsPendingRoutingLink(string sourceId, string destinationId, bool actual)
    {
        if (!_pendingRoutingLinks.TryGetValue((sourceId, destinationId), out var pending))
            return false;
        if (pending.Enabled == actual || DateTime.UtcNow >= pending.UntilUtc)
        {
            _pendingRoutingLinks.Remove((sourceId, destinationId));
            return false;
        }
        return true;
    }

    public void SetRoutingLink(string sourceId, string destinationId, bool nowEnabled)
    {
        if (!IsRoutingPairAllowed(sourceId, destinationId) ||
            IsLinkEnabled(sourceId, destinationId) == nowEnabled)
            return;

        // Phase 2.20 optimistic: update state and redraw the wire in
        // this same input cycle, before any native call. Previously
        // the synchronous VBVMR_SetParameterFloat ran on the UI thread
        // between removing the drag preview and the first render of
        // the real wire, so the connection appeared late.
        SetLinkEnabled(sourceId, destinationId, nowEnabled);
        _pendingRoutingLinks[(sourceId, destinationId)] =
            (nowEnabled, DateTime.UtcNow + TimeSpan.FromSeconds(3));
        SaveConfigAsync();
        NotifyDiscordMixChanged(save: false, visual: false);
        NotifyStreamMixChanged(save: false, visual: false);
        RoutingVisualChanged?.Invoke(this, EventArgs.Empty);

        // Phase 3: when the source is mapped to a Voicemeeter strip,
        // the wire is real: write the B1/B2 send. Unmapped sources stay
        // display-only (status line says so). A-bus routing, default
        // devices and formats are never touched (FiiO path included).
        // Phase 2.20: the write itself runs in the background,
        // serialized so rapid toggles cannot reorder.
        if (_voicemeeterStripBySource.TryGetValue(sourceId, out var stripIndex))
        {
            var bus = destinationId switch
            {
                "streammix" => 2,
                "bus3" => 3,
                _ => 1
            };
            lock (_voicemeeterWriteLock)
            {
                _voicemeeterWriteChain = _voicemeeterWriteChain.ContinueWith(_ =>
                {
                    if (_voicemeeter.SetStripBusSend(stripIndex, bus, nowEnabled))
                        return;
                    _dispatcher.BeginInvoke(() =>
                    {
                        if (!_disposed)
                            ReportError("Voicemeeterへの反映に失敗しました（接続状態を確認してください）");
                    });
                }, TaskScheduler.Default);
            }
        }
    }

    // Stream-mix ingredients (config + wire display only until Phase 3).
    // Phase 2.18: each microphone is its own wire in the diagram.
    public bool StreamMixSoloCast
    {
        get => IsLinkEnabled("solocast", "streammix");
        set => SetRoutingLink("solocast", "streammix", value);
    }

    public bool StreamMixWireless
    {
        get => IsLinkEnabled("wireless", "streammix");
        set => SetRoutingLink("wireless", "streammix", value);
    }

    public bool StreamMixMic
    {
        get => IsLinkEnabled("solocast", "streammix") || IsLinkEnabled("wireless", "streammix");
        set
        {
            SetRoutingLink("solocast", "streammix", value);
            SetRoutingLink("wireless", "streammix", value);
        }
    }

    public bool StreamMixPcApps
    {
        get => IsLinkEnabled("pcapps", "streammix");
        set { SetLinkEnabled("pcapps", "streammix", value); NotifyStreamMixChanged(); }
    }

    public bool StreamMixCapture
    {
        get => IsLinkEnabled("capture", "streammix");
        set { SetLinkEnabled("capture", "streammix", value); NotifyStreamMixChanged(); }
    }

    public bool StreamMixDiscordVoice
    {
        get => IsLinkEnabled("discordvoice", "streammix");
        set { SetLinkEnabled("discordvoice", "streammix", value); NotifyStreamMixChanged(); }
    }

    // Phase 2.17: which microphones are sent to Discord. Both can be ON
    // at once (two-mic simultaneous output via Voicemeeter B1); the chips
    // on the Discord card toggle these links.
    public bool DiscordSendSoloCast
    {
        get => IsLinkEnabled("solocast", "discord");
        set => SetRoutingLink("solocast", "discord", value);
    }

    public bool DiscordSendWireless
    {
        get => IsLinkEnabled("wireless", "discord");
        set => SetRoutingLink("wireless", "discord", value);
    }

    private void NotifyDiscordMixChanged(bool save = true, bool visual = true)
    {
        OnPropertyChanged(nameof(DiscordSendSoloCast));
        OnPropertyChanged(nameof(DiscordSendWireless));
        if (save) SaveConfigAsync();
        RefreshSelectionStates();
        if (visual) RoutingVisualChanged?.Invoke(this, EventArgs.Empty);
    }

    private void NotifyStreamMixChanged(bool save = true, bool visual = true)
    {
        OnPropertyChanged(nameof(StreamMixMic));
        OnPropertyChanged(nameof(StreamMixSoloCast));
        OnPropertyChanged(nameof(StreamMixWireless));
        OnPropertyChanged(nameof(StreamMixPcApps));
        OnPropertyChanged(nameof(StreamMixCapture));
        OnPropertyChanged(nameof(StreamMixDiscordVoice));
        if (save) SaveConfigAsync();
        RefreshSelectionStates();
        if (visual) RoutingVisualChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RefreshSelectionStates()
    {
        var destinations = IsListenTab ? ListenDestinations : SendDestinations;
        foreach (var card in AllCards)
        {
            card.IsSelectedSource = _selectedSourceId != null &&
                string.Equals(card.SlotId, _selectedSourceId, StringComparison.OrdinalIgnoreCase);
            card.IsDestinationCandidate = _selectedSourceId != null &&
                destinations.Contains(card.SlotId, StringComparer.OrdinalIgnoreCase);
            card.IsConnectedToSelected = card.IsDestinationCandidate &&
                IsLinkEnabled(_selectedSourceId!, card.SlotId);
        }
    }

    private void OnCardClicked(string slotId)
    {
        var sources = IsListenTab ? ListenSources : SendSources;
        var destinations = IsListenTab ? ListenDestinations : SendDestinations;

        if (sources.Contains(slotId, StringComparer.OrdinalIgnoreCase))
        {
            SelectedSourceId = string.Equals(_selectedSourceId, slotId, StringComparison.OrdinalIgnoreCase)
                ? null
                : slotId;
            return;
        }

        if (_selectedSourceId == null ||
            !destinations.Contains(slotId, StringComparer.OrdinalIgnoreCase))
            return;

        var sourceId = _selectedSourceId;
        var nowEnabled = !IsLinkEnabled(sourceId, slotId);
        SetLinkEnabled(sourceId, slotId, nowEnabled);
        SaveConfigAsync();
        SelectedSourceId = null;
        RefreshSelectionStates();
        RoutingVisualChanged?.Invoke(this, EventArgs.Empty);

        var destName = FindCard(slotId)?.DisplayName ?? slotId;
        ReportInfo(nowEnabled
            ? $"{SourceDisplayName(sourceId)} → {destName} を接続しました"
            : $"{SourceDisplayName(sourceId)} → {destName} の接続を外しました");
    }

    private void SaveConfigAsync()
    {
        // Phase 5.9: debounce. Fader drags now remember on every edit
        // step; coalesce into one save 400ms after the last change so
        // serialization never races a burst of dictionary mutations.
        if (_configSaveDebounceTimer == null)
        {
            _configSaveDebounceTimer = new DispatcherTimer(
                DispatcherPriority.Background, _dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(400)
            };
            _configSaveDebounceTimer.Tick += (_, _) =>
            {
                _configSaveDebounceTimer!.Stop();
                var snapshot = _config;
                Task.Run(() =>
                {
                    try { _configService.Save(snapshot); }
                    catch (Exception ex)
                    {
                        _logger.Warn($"Async config save failed: {ex.Message}");
                    }
                });
            };
        }
        _configSaveDebounceTimer.Stop();
        _configSaveDebounceTimer.Start();
    }

    public string StatusMessage
    {
        get => _statusMessage;
        set
        {
            if (SetProperty(ref _statusMessage, value))
                OnPropertyChanged(nameof(HasStatusMessage));
        }
    }

    public bool HasStatusMessage => !string.IsNullOrEmpty(StatusMessage);

    public bool IsStatusError
    {
        get => _isStatusError;
        set => SetProperty(ref _isStatusError, value);
    }

    private bool _isStatusUpdate;

    /// <summary>True while the status toast is the update notice:
    /// the toast becomes clickable and starts the one-click
    /// update, matching what its text promises. Other toasts stay
    /// hit-test transparent.</summary>
    public bool IsStatusUpdate
    {
        get => _isStatusUpdate;
        private set => SetProperty(ref _isStatusUpdate, value);
    }

    public bool IsAppListExpanded
    {
        get => _isAppListExpanded;
        set
        {
            if (SetProperty(ref _isAppListExpanded, value))
            {
                if (value)
                    RefreshSnapshotAsync(forceRefreshAudio: false, forceRefreshSessions: true);
                RoutingVisualChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    /// <summary>Phase 2.6.1: true until the first session snapshot lands.</summary>
    public bool IsSessionsLoading
    {
        get => _isSessionsLoading;
        private set
        {
            if (SetProperty(ref _isSessionsLoading, value))
                OnPropertyChanged(nameof(MixerEmptyText));
        }
    }

    /// <summary>Phase 2.6.1: empty-mixer label distinguishes loading from none.</summary>
    public string MixerEmptyText => IsSessionsLoading
        ? "アプリ音声セッションを読み込み中…"
        : "アクティブなアプリ音声セッションはありません";

    public bool IsDeviceListOpen
    {
        get => _isDeviceListOpen;
        set
        {
            if (SetProperty(ref _isDeviceListOpen, value) && value)
                RefreshSnapshotAsync(forceRefreshAudio: false, forceRefreshSessions: false);
        }
    }

    /// <summary>Phase 2.6: aggregate same-app sessions, or list every session.</summary>
    public bool AggregateAppSessions
    {
        get => _config.AggregateAppSessions ?? true;
        set
        {
            if (AggregateAppSessions == value) return;
            _config.AggregateAppSessions = value;
            OnPropertyChanged();
            SaveConfigAsync();
            RefreshSnapshotAsync(forceRefreshAudio: false, forceRefreshSessions: true);
        }
    }

    /// <summary>Phase 2.12: アプリ音量 section show/hide (persisted as MixerVisible).</summary>
    public bool IsAppVolumeVisible
    {
        get => _config.MixerVisible ?? true;
        set
        {
            if (IsAppVolumeVisible == value) return;
            _config.MixerVisible = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(AppVolumeToggleText));
            SaveConfigAsync();
        }
    }

    public string AppVolumeToggleText => IsAppVolumeVisible ? "アプリ音量を隠す" : "アプリ音量を表示";

    public ICommand ToggleAppVolumeVisibilityCommand { get; private set; } = null!;

    /// <summary>Phase 5.3: 送信先 (Discord / OBS mixing) panel expanded.
    /// Folded by default — streaming is optional, so non-streamers get a
    /// mic-centred right pane; the 「送信する音をミックス」 button unfolds
    /// it and the choice is persisted as SendPanelVisible.</summary>
    public bool IsSendPanelVisible
    {
        get => _config.SendPanelVisible ?? false;
        set
        {
            if (IsSendPanelVisible == value) return;
            _config.SendPanelVisible = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SendPanelToggleText));
            OnPropertyChanged(nameof(SendPanelToggleTag));
            SaveConfigAsync();
            // Phase 5.7: reaching for mixing without Voicemeeter
            // installed explains itself via the guide popup.
            if (value)
                MaybeShowVoicemeeterGuide();
        }
    }

    public string SendPanelToggleText => IsSendPanelVisible ? "ミックスを閉じる" : "送信する音をミックス";

    /// <summary>Phase 5.4: string form for the mix button template
    /// trigger (chevron flip); a bool Tag would not match "True".</summary>
    public string SendPanelToggleTag => IsSendPanelVisible ? "True" : "False";

    /// <summary>Phase 5.23: whole right pane (録音・送信) shown.
    /// Hidden from the ⚙ menu for single-mic setups; the listen pane
    /// then takes the full width (MainWindow.ApplyResponsiveLayout).
    /// Display only — routing, hotkeys and the wiring window keep
    /// working while hidden.</summary>
    public bool IsRecordPaneVisible
    {
        get => _config.RecordPaneVisible ?? true;
        set
        {
            if (IsRecordPaneVisible == value) return;
            _config.RecordPaneVisible = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(RecordPaneMenuHeader));
            SaveConfigAsync();
        }
    }

    public string RecordPaneMenuHeader =>
        IsRecordPaneVisible ? "録音・送信を表示（ON）" : "録音・送信を表示（OFF）";

    public ICommand ToggleSendPanelVisibilityCommand { get; private set; } = null!;

    // ---- Phase 2.15 show/hide channels (replaces fold) ----
    // Main route is the ⚙ 表示項目 drawer: one checkbox per output device /
    // app column / microphone. The column ✕ and right-click menu hide too;
    // section headings show "非表示 N件" and reopen the drawer to restore.

    public ObservableCollection<VisibilitySettingItemViewModel> OutputVisibilityItems { get; } = new();
    public ObservableCollection<VisibilitySettingItemViewModel> AppVisibilityItems { get; } = new();
    public ObservableCollection<VisibilitySettingItemViewModel> MicVisibilityItems { get; } = new();

    private bool _isVisibilitySettingsOpen;
    public bool IsVisibilitySettingsOpen
    {
        get => _isVisibilitySettingsOpen;
        private set => SetProperty(ref _isVisibilitySettingsOpen, value);
    }

    public ICommand ToggleVisibilitySettingsCommand { get; private set; } = null!;
    public ICommand CloseVisibilitySettingsCommand { get; private set; } = null!;
    // Phase 5.25: 「すべて表示」goes through a confirmation modal in
    // the settings window (one misclick used to undo every hide).
    public ICommand RequestShowAllChannelsCommand { get; private set; } = null!;
    public ICommand ConfirmShowAllChannelsCommand { get; private set; } = null!;
    public ICommand CancelShowAllChannelsCommand { get; private set; } = null!;

    private bool _isShowAllConfirmOpen;
    public bool IsShowAllConfirmOpen
    {
        get => _isShowAllConfirmOpen;
        private set => SetProperty(ref _isShowAllConfirmOpen, value);
    }

    private string _showAllConfirmText = string.Empty;
    public string ShowAllConfirmText
    {
        get => _showAllConfirmText;
        private set => SetProperty(ref _showAllConfirmText, value);
    }

    private int _hiddenOutputCount;
    private int _hiddenAppCount;
    private int _hiddenMicCount;

    public bool HasHiddenOutput => _hiddenOutputCount > 0;
    public bool HasHiddenApp => _hiddenAppCount > 0;
    public bool HasHiddenMic => _hiddenMicCount > 0;
    public string HiddenOutputText => $"非表示 {_hiddenOutputCount}件";
    public string HiddenAppText => $"非表示 {_hiddenAppCount}件";
    public string HiddenMicText => $"非表示 {_hiddenMicCount}件";

    private string _lastVisibilitySignature = string.Empty;

    private bool IsHiddenKey(string key) =>
        !string.IsNullOrWhiteSpace(key) &&
        _config.HiddenChannels.Contains(key, StringComparer.OrdinalIgnoreCase);

    private void UpdateHiddenCounts()
    {
        _hiddenOutputCount = RenderDevices.Count(c => c.IsHidden);
        _hiddenAppCount = (Capture.IsHidden ? 1 : 0) + AppSessions.Count(a => a.IsHidden);
        _hiddenMicCount = CaptureDevices.Count(c => c.IsHidden);
        OnPropertyChanged(nameof(HasHiddenOutput));
        OnPropertyChanged(nameof(HasHiddenApp));
        OnPropertyChanged(nameof(HasHiddenMic));
        OnPropertyChanged(nameof(HiddenOutputText));
        OnPropertyChanged(nameof(HiddenAppText));
        OnPropertyChanged(nameof(HiddenMicText));
    }

    private void PersistHiddenKey(string key, bool hidden)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        _config.HiddenChannels.RemoveAll(k =>
            string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
        if (hidden) _config.HiddenChannels.Add(key);
        SaveConfigAsync();
    }

    /// <summary>Apply a hide/show change everywhere: config, the column
    /// itself, the settings checkbox, and the section counts.</summary>
    private void ApplyChannelHidden(string key, bool hidden)
    {
        PersistHiddenKey(key, hidden);
        foreach (var card in RenderDevices.Concat(CaptureDevices).Append(Capture).Distinct())
        {
            if (string.Equals(card.SlotId, key, StringComparison.OrdinalIgnoreCase))
                card.IsHidden = hidden;
        }
        foreach (var app in AppSessions)
        {
            if (string.Equals("app:" + app.GroupKey, key, StringComparison.OrdinalIgnoreCase))
                app.IsHidden = hidden;
        }
        foreach (var item in OutputVisibilityItems
                     .Concat(AppVisibilityItems).Concat(MicVisibilityItems))
        {
            if (string.Equals(item.Key, key, StringComparison.OrdinalIgnoreCase))
                item.SetVisibleSilently(!hidden);
        }
        UpdateHiddenCounts();
    }

    private void HideCard(DeviceCardViewModel card)
    {
        if (card.IsDefault)
        {
            ReportError($"「{card.DisplayName}」は選択中のため非表示にできません。");
            return;
        }
        ApplyChannelHidden(card.SlotId, hidden: true);
        ReportInfo($"「{card.DisplayName}」を非表示にしました（⚙設定の表示項目で戻せます）");
    }

    private void HideApp(AppSessionItemViewModel app)
    {
        ApplyChannelHidden("app:" + app.GroupKey, hidden: true);
        ReportInfo($"「{app.DisplayLabel}」を非表示にしました（⚙設定の表示項目で戻せます）");
    }

    private bool OnVisibilitySettingChanged(VisibilitySettingItemViewModel item, bool visible)
    {
        if (!visible)
        {
            // Safety: never hide the selected device, even if the row was
            // built before it became the default.
            var card = RenderDevices.Concat(CaptureDevices).FirstOrDefault(c =>
                string.Equals(c.SlotId, item.Key, StringComparison.OrdinalIgnoreCase));
            if (card is { IsDefault: true })
            {
                ReportError($"「{card.DisplayName}」は選択中のため非表示にできません。");
                RefreshVisibilitySettings(force: true);
                return false;
            }
        }
        ApplyChannelHidden(item.Key, hidden: !visible);
        return true;
    }

    /// <summary>Phase 5.25: open the confirmation modal instead of
    /// showing everything in one click. Nothing hidden = no modal,
    /// just a toast. Cancel (button / Esc / backdrop) does nothing.</summary>
    private void RequestShowAllChannels()
    {
        var hiddenCount = _config.HiddenChannels.Count;
        if (hiddenCount == 0)
        {
            ReportInfo("非表示の項目はありません");
            return;
        }
        ShowAllConfirmText = $"非表示の{hiddenCount}件をすべて表示しますか？";
        IsShowAllConfirmOpen = true;
    }

    private void ShowAllChannels()
    {
        _config.HiddenChannels.Clear();
        SaveConfigAsync();
        foreach (var card in RenderDevices.Concat(CaptureDevices).Append(Capture).Distinct())
            card.IsHidden = false;
        foreach (var app in AppSessions)
            app.IsHidden = false;
        UpdateHiddenCounts();
        RefreshVisibilitySettings(force: true);
        ReportInfo("すべての項目を表示しました");
    }

    /// <summary>Safety net: a device that becomes the default while hidden
    /// (external switch, hotkey) is shown again automatically.</summary>
    private void EnsureDefaultDevicesVisible()
    {
        foreach (var card in RenderDevices.Concat(CaptureDevices).Distinct())
        {
            if (card.IsDefault && card.IsHidden)
                ApplyChannelHidden(card.SlotId, hidden: false);
        }
    }

    private VisibilitySettingItemViewModel MakeVisibilityItem(
        string key, string label, string detail, bool isHidden, bool isDefault)
    {
        var item = new VisibilitySettingItemViewModel
        {
            Key = key,
            Label = label,
            Detail = detail,
            Note = isDefault ? "選択中" : string.Empty,
            CanToggle = !isDefault,
            ChangedCallback = OnVisibilitySettingChanged
        };
        item.SetVisibleSilently(!isHidden);
        return item;
    }

    private string BuildVisibilitySignature()
    {
        var parts = new List<string>();
        foreach (var c in RenderDevices)
            parts.Add($"o|{c.SlotId}|{c.DisplayName}|{c.Subtitle}|{c.IsHidden}|{c.IsDefault}");
        parts.Add($"a|capture|{Capture.DisplayName}|{Capture.Subtitle}|{Capture.IsHidden}|False");
        foreach (var a in AppSessions)
            parts.Add($"a|app:{a.GroupKey}|{a.DisplayLabel}|{a.DetailText}|{a.IsHidden}|False");
        foreach (var c in CaptureDevices)
            parts.Add($"m|{c.SlotId}|{c.DisplayName}|{c.Subtitle}|{c.IsHidden}|{c.IsDefault}");
        return string.Join("\n", parts);
    }

    /// <summary>Rebuild the settings checkbox lists. Signature-guarded so
    /// the 1s polling does not recreate rows while the user is clicking.</summary>
    private void RefreshVisibilitySettings(bool force = false)
    {
        var signature = BuildVisibilitySignature();
        if (!force && signature == _lastVisibilitySignature)
            return;
        _lastVisibilitySignature = signature;

        OutputVisibilityItems.Clear();
        foreach (var c in RenderDevices)
            OutputVisibilityItems.Add(MakeVisibilityItem(
                c.SlotId, c.DisplayName, c.Subtitle, c.IsHidden, c.IsDefault));

        AppVisibilityItems.Clear();
        AppVisibilityItems.Add(MakeVisibilityItem(
            Capture.SlotId, Capture.DisplayName, Capture.Subtitle, Capture.IsHidden, false));
        foreach (var a in AppSessions)
            AppVisibilityItems.Add(MakeVisibilityItem(
                "app:" + a.GroupKey, a.DisplayLabel, a.DetailText, a.IsHidden, false));

        MicVisibilityItems.Clear();
        foreach (var c in CaptureDevices)
            MicVisibilityItems.Add(MakeVisibilityItem(
                c.SlotId, c.DisplayName, c.Subtitle, c.IsHidden, c.IsDefault));

        UpdateHiddenCounts();
    }

    private static bool IsDiscordAppKey(string appKey) =>
        appKey.Contains("discord", StringComparison.OrdinalIgnoreCase);

    /// <summary>Phase 2.26: the endpoint a wired app is sent to:
    /// Discord voice is separated onto AUX, everything else (game
    /// etc.) onto VAIO.</summary>
    private AppOutputOptionViewModel? StreamTargetOption(string appKey)
    {
        var wantAux = IsDiscordAppKey(appKey);
        return _appOutputOptions.FirstOrDefault(o =>
            !o.IsDefault &&
            o.Label.Contains("Voicemeeter", StringComparison.OrdinalIgnoreCase) &&
            o.Label.Contains("AUX", StringComparison.OrdinalIgnoreCase) == wantAux);
    }

    // ---- Phase 2.26 wiring window: app sources -------------------------
    // The wiring window lists every app as a source node. An app is
    // "connected" to a destination when it is routed onto the matching
    // Voicemeeter strip (VAIO for normal apps, AUX for Discord, whose
    // voice must stay separated) and that strip's B1/B2 send to the
    // destination is on. Connecting an app therefore does two things:
    // point the app's output at VAIO/AUX (per-app endpoint, Phase 2.21)
    // and enable the strip wire. Disconnecting reroutes the app back
    // to the default output when that was its only destination; when
    // it also feeds the other destination, the shared strip wire to
    // this destination is turned off instead (other apps on the same
    // strip lose that destination too -- they share one strip, and
    // their lines update to match).

    /// <summary>Which Voicemeeter strip an app effectively feeds:
    /// "vaio", "aux", or null (default / CABLE / other). The selector
    /// state wins (optimistic, set synchronously on a wire change),
    /// then the configured endpoint, then where the session actually
    /// plays (set outside SoundRoute).</summary>
    private string? AppStripKind(AppSessionItemViewModel app)
    {
        static string? KindFromName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return null;
            if (name.Contains("AUX", StringComparison.OrdinalIgnoreCase) &&
                name.Contains("Voicemeeter", StringComparison.OrdinalIgnoreCase))
                return "aux";
            if (name.Contains("Voicemeeter Input", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("VAIO", StringComparison.OrdinalIgnoreCase))
                return "vaio";
            return null;
        }

        return KindFromName(app.SelectedOutputOption?.Label)
               ?? KindFromName(FindRenderDevice(
                   LookupAppOutputEndpoint(app.RenameKey))?.FriendlyName)
               ?? KindFromName(app.ActualDeviceName);
    }

    private WiringAppSourceInfo MakeWiringAppSource(
        AppSessionItemViewModel app, string? labelOverride = null)
    {
        var isDiscord = IsDiscordAppKey(app.RenameKey);
        var onStrip = AppStripKind(app) == (isDiscord ? "aux" : "vaio");
        var current = app.SelectedOutputOption?.Label ?? "既定（通常出力）";
        return new WiringAppSourceInfo
        {
            AppKey = app.RenameKey,
            Label = labelOverride ?? app.DisplayLabel,
            Detail = !app.CanSelectOutput
                ? "出力先を変更できないアプリです"
                : $"現在: {current}",
            Icon = app.AppIcon,
            CanRoute = app.CanSelectOutput,
            IsDiscordApp = isDiscord,
            ConnectedDiscord = onStrip && !isDiscord &&
                               IsLinkEnabled("pcapps", "discord"),
            ConnectedStream = onStrip && IsLinkEnabled(
                isDiscord ? "discordvoice" : "pcapps", "streammix"),
            ConnectedBus3 = onStrip && IsLinkEnabled(
                isDiscord ? "discordvoice" : "pcapps", "bus3"),
            IsPlaying = app.IsPlaying
        };
    }

    /// <summary>Phase 2.34: the Discord app behind the fixed
    /// 「Discord相手の声」 source, or null when Discord has no audio
    /// session (not running / not in a call). Before 2.34 the wiring
    /// window only listed Discord as one app node among the others
    /// (labelled just "Discord", and absent entirely without a
    /// session), while the main overview always shows the fixed
    /// 「Discord相手の声」 node -- the mismatch the user reported.</summary>
    private AppSessionItemViewModel? PrimaryDiscordApp() =>
        AppSessions
            .GroupBy(a => a.RenameKey, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .Where(a => IsDiscordAppKey(a.RenameKey))
            .OrderBy(a => a.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .FirstOrDefault();

    /// <summary>Phase 2.34: wiring info for the fixed
    /// 「Discord相手の声」 node, or null when Discord is not running
    /// (the window then shows the node disabled, 「Discord未起動」,
    /// instead of the node vanishing).</summary>
    public WiringAppSourceInfo? GetDiscordVoiceWiringSource() =>
        PrimaryDiscordApp() is { } app
            ? MakeWiringAppSource(app, DiscordVoiceSourceLabel)
            : null;

    /// <summary>App source nodes for the wiring window, one per app
    /// (aggregated by stable key), with derived connection state.
    /// Phase 2.34: the primary Discord app is excluded here because
    /// it is the fixed 「Discord相手の声」 node above the app list;
    /// showing it twice (once per name) was the confusion.</summary>
    public IReadOnlyList<WiringAppSourceInfo> GetWiringAppSources()
    {
        var discordKey = PrimaryDiscordApp()?.RenameKey;
        var apps = AppSessions
            .GroupBy(a => a.RenameKey, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .Where(a => !string.Equals(a.RenameKey, discordKey,
                StringComparison.OrdinalIgnoreCase))
            .OrderBy(a => a.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        return apps.Select(a => MakeWiringAppSource(a)).ToList();
    }

    /// <summary>Phase 2.34: connect / disconnect the fixed
    /// 「Discord相手の声」 node. With Discord running this is the
    /// app wire (route Discord onto AUX + B2 send), so the voice is
    /// really separated; without Discord, disconnecting still clears
    /// a leftover strip wire, and connecting is refused (the node is
    /// shown disabled).</summary>
    public bool SetDiscordVoiceWire(string destinationId, bool enabled)
    {
        if (PrimaryDiscordApp() is { } app)
            return SetAppWire(app.RenameKey, destinationId, enabled);
        if (!enabled && destinationId is "streammix" or "bus3")
        {
            SetRoutingLink("discordvoice", destinationId, false);
            return true;
        }
        return false;
    }

    /// <summary>Connect / disconnect one app source in the wiring
    /// window. Returns false when the change cannot be made (no
    /// VAIO/AUX endpoint, unroutable app, Discord loop).</summary>
    public bool SetAppWire(string appKey, string destinationId, bool enabled)
    {
        var app = AppSessions.FirstOrDefault(a =>
            string.Equals(a.RenameKey, appKey, StringComparison.OrdinalIgnoreCase));
        if (app == null || destinationId is not ("discord" or "streammix" or "bus3"))
            return false;
        var isDiscord = IsDiscordAppKey(appKey);
        if (isDiscord && destinationId == "discord")
        {
            ReportError($"Discord相手の声を{DestinationDisplayName(destinationId)}へ戻すとループするため、接続できません。");
            return false;
        }
        var stripSource = isDiscord ? "discordvoice" : "pcapps";
        var onStrip = AppStripKind(app) == (isDiscord ? "aux" : "vaio");

        if (enabled)
        {
            var target = StreamTargetOption(appKey);
            if (target == null)
            {
                ReportError("Voicemeeter (VAIO/AUX) が見つからないため、接続できません。");
                return false;
            }
            if (!app.CanSelectOutput)
            {
                ReportError($"「{app.DisplayName}」は出力先を変更できないアプリです。");
                return false;
            }
            // Per-app endpoint first (async apply + persist + rollback
            // in OnAppOutputChanged), then the shared strip wire.
            if (!ReferenceEquals(app.SelectedOutputOption, target))
                app.SelectedOutputOption = target;
            SetRoutingLink(stripSource, destinationId, true);
            ReportInfo(
                $"「{app.DisplayName}」の音を{DestinationDisplayName(destinationId)}へ送ります（{target.Label} 経由）");
            RoutingVisualChanged?.Invoke(this, EventArgs.Empty);
            return true;
        }

        // Disconnect.
        var connectedOther = onStrip && SendDestinations.Any(d =>
            d != destinationId && IsLinkEnabled(stripSource, d));
        if (connectedOther)
        {
            // Still feeding the other destination: keep the app on the
            // strip and turn the shared wire to this destination off.
            SetRoutingLink(stripSource, destinationId, false);
        }
        else
        {
            // Only destination: send the app back to the default
            // output. The strip wire stays for other apps on the same
            // strip; if none remain, turn it off so the overview
            // diagram does not show a wire carrying nothing.
            var fallback = _appOutputOptions.FirstOrDefault(o => o.IsDefault);
            if (fallback != null &&
                !ReferenceEquals(app.SelectedOutputOption, fallback))
                app.SelectedOutputOption = fallback;
            var othersOnStrip = AppSessions.Any(a =>
                !string.Equals(a.RenameKey, appKey, StringComparison.OrdinalIgnoreCase) &&
                AppStripKind(a) == (isDiscord ? "aux" : "vaio") &&
                IsDiscordAppKey(a.RenameKey) == isDiscord);
            if (onStrip && !othersOnStrip)
                SetRoutingLink(stripSource, destinationId, false);
        }
        ReportInfo(
            $"「{app.DisplayName}」の音を{DestinationDisplayName(destinationId)}へ送るのをやめました");
        RoutingVisualChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public string ConfigPath => _configService.ConfigPath;

    public string HotkeyHintText => _config.Hotkeys.Enabled
        ? $"再生:{GestureOrNone(_config.Hotkeys.SwitchPlayback)} / 録音:{GestureOrNone(_config.Hotkeys.SwitchRecording)} / ミュート:{GestureOrNone(_config.Hotkeys.ToggleMicMute)}"
        : "ショートカットキー無効";

    private static string GestureOrNone(string? gesture) =>
        string.IsNullOrWhiteSpace(gesture) ? "未割当" : gesture;

    // ---- Phase 2.10 shortcut-key settings ----
    // Edits apply immediately: mutate config, save, ask the window to
    // re-register. If registration fails (another app owns the key) the
    // previous assignment is restored and the error stays in the drawer.

    public ObservableCollection<HotkeyBindingViewModel> HotkeyBindings { get; } = new();

    private bool _isHotkeySettingsOpen;
    public bool IsHotkeySettingsOpen
    {
        get => _isHotkeySettingsOpen;
        private set => SetProperty(ref _isHotkeySettingsOpen, value);
    }

    private string _hotkeySettingsError = string.Empty;
    public string HotkeySettingsError
    {
        get => _hotkeySettingsError;
        private set
        {
            if (SetProperty(ref _hotkeySettingsError, value))
                OnPropertyChanged(nameof(HasHotkeySettingsError));
        }
    }

    public bool HasHotkeySettingsError => !string.IsNullOrEmpty(HotkeySettingsError);

    public bool HotkeysEnabled
    {
        get => _config.Hotkeys.Enabled;
        set
        {
            if (_config.Hotkeys.Enabled == value) return;
            ApplyHotkeyChange(cfg => cfg.Enabled = value,
                value ? "ショートカットキーを有効にしました" : "ショートカットキーを無効にしました");
        }
    }

    private HotkeyBindingViewModel? _capturingBinding;
    public bool IsCapturingHotkey => _capturingBinding != null;

    private HotkeyConfig? _hotkeyRollback;
    private string? _pendingHotkeySuccessMessage;

    private string? GetGesture(string actionId) => actionId switch
    {
        "playback" => _config.Hotkeys.SwitchPlayback,
        "recording" => _config.Hotkeys.SwitchRecording,
        "micmute" => _config.Hotkeys.ToggleMicMute,
        _ => null
    };

    private static void SetGesture(HotkeyConfig cfg, string actionId, string gesture)
    {
        switch (actionId)
        {
            case "playback": cfg.SwitchPlayback = gesture; break;
            case "recording": cfg.SwitchRecording = gesture; break;
            case "micmute": cfg.ToggleMicMute = gesture; break;
        }
    }

    private static HotkeyConfig CloneHotkeys(HotkeyConfig cfg) => new()
    {
        Enabled = cfg.Enabled,
        SwitchPlayback = cfg.SwitchPlayback ?? string.Empty,
        SwitchRecording = cfg.SwitchRecording ?? string.Empty,
        ToggleMicMute = cfg.ToggleMicMute ?? string.Empty
    };

    private void NotifyHotkeyBindingsChanged()
    {
        foreach (var binding in HotkeyBindings)
            binding.NotifyGestureChanged();
        OnPropertyChanged(nameof(HotkeysEnabled));
        OnPropertyChanged(nameof(HotkeyHintText));
        OnPropertyChanged(nameof(Hotkeys));
    }

    private void ApplyHotkeyChange(Action<HotkeyConfig> mutate, string successMessage)
    {
        // Any other row still capturing is cancelled: this change
        // re-registers hotkeys, which would break an ongoing capture.
        if (_capturingBinding != null)
        {
            _capturingBinding.IsCapturing = false;
            _capturingBinding = null;
            OnPropertyChanged(nameof(IsCapturingHotkey));
        }
        var previous = CloneHotkeys(_config.Hotkeys);
        mutate(_config.Hotkeys);
        _config.Hotkeys.SwitchPlayback ??= string.Empty;
        _config.Hotkeys.SwitchRecording ??= string.Empty;
        _config.Hotkeys.ToggleMicMute ??= string.Empty;

        // Duplicate / unparseable assignments are rejected before touching
        // the OS registration; the previous assignment stays in effect.
        var assigned = new[]
        {
            ("出力切替", _config.Hotkeys.SwitchPlayback),
            ("マイク切替", _config.Hotkeys.SwitchRecording),
            ("マイクミュート", _config.Hotkeys.ToggleMicMute)
        };
        string? validationError = null;
        foreach (var (label, gesture) in assigned)
        {
            if (string.IsNullOrWhiteSpace(gesture)) continue;
            if (!GlobalHotkeyService.TryParseGesture(gesture, out _, out _, out var parseError))
                validationError = $"「{label}」({gesture}) は使えません: {parseError}";
        }
        if (validationError == null)
        {
            var duplicate = assigned
                .Where(a => !string.IsNullOrWhiteSpace(a.Item2))
                .GroupBy(a => a.Item2.Trim(), StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault(g => g.Count() > 1);
            if (duplicate != null)
                validationError =
                    $"「{string.Join("」と「", duplicate.Select(d => d.Item1))}」に同じキー ({duplicate.Key}) は割り当てられません。";
        }

        if (validationError != null)
        {
            _config.Hotkeys = previous;
            HotkeySettingsError = validationError;
            NotifyHotkeyBindingsChanged();
            // Capture had unregistered everything; restore registration.
            HotkeysReloadRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        _hotkeyRollback = previous;
        _pendingHotkeySuccessMessage = successMessage;
        HotkeySettingsError = string.Empty;
        SaveConfigAsync();
        NotifyHotkeyBindingsChanged();
        HotkeysReloadRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Called by the window after every (re-)registration attempt.
    /// Returns true when a failed change was rolled back and the caller
    /// should register once more with the restored assignment.
    /// </summary>
    public bool OnHotkeysRegistered(IReadOnlyList<string> errors, bool isRollbackRetry = false)
    {
        if (errors.Count == 0)
        {
            if (!isRollbackRetry)
                HotkeySettingsError = string.Empty;
            if (_pendingHotkeySuccessMessage != null && !isRollbackRetry)
                ReportInfo(_pendingHotkeySuccessMessage);
            _pendingHotkeySuccessMessage = null;
            _hotkeyRollback = null;
            return false;
        }

        HotkeySettingsError = string.Join(" / ", errors) +
            (_hotkeyRollback != null && !isRollbackRetry
                ? " 元の割り当てに戻しました。"
                : string.Empty);
        _pendingHotkeySuccessMessage = null;
        if (_hotkeyRollback != null && !isRollbackRetry)
        {
            _config.Hotkeys = _hotkeyRollback;
            _hotkeyRollback = null;
            SaveConfigAsync();
            NotifyHotkeyBindingsChanged();
            return true;
        }
        _hotkeyRollback = null;
        return false;
    }

    public void SetHotkeySettingsError(string message) => HotkeySettingsError = message;

    private void CloseHotkeySettings()
    {
        if (_capturingBinding != null)
            CancelHotkeyCapture();
        IsHotkeySettingsOpen = false;
    }

    private void BeginOrCancelHotkeyCapture(HotkeyBindingViewModel binding)
    {
        if (_capturingBinding == binding)
        {
            CancelHotkeyCapture();
            return;
        }
        foreach (var b in HotkeyBindings)
            b.IsCapturing = b == binding;
        _capturingBinding = binding;
        HotkeySettingsError = string.Empty;
        OnPropertyChanged(nameof(IsCapturingHotkey));
        HotkeyCaptureStarted?.Invoke(this, EventArgs.Empty);
    }

    public void CancelHotkeyCapture()
    {
        if (_capturingBinding == null) return;
        _capturingBinding.IsCapturing = false;
        _capturingBinding = null;
        OnPropertyChanged(nameof(IsCapturingHotkey));
        // Re-register the (unchanged) assignments unregistered for capture.
        HotkeysReloadRequested?.Invoke(this, EventArgs.Empty);
    }

    public void CompleteHotkeyCapture(string gesture)
    {
        var binding = _capturingBinding;
        if (binding == null) return;
        binding.IsCapturing = false;
        _capturingBinding = null;
        OnPropertyChanged(nameof(IsCapturingHotkey));
        ApplyHotkeyChange(cfg => SetGesture(cfg, binding.ActionId, gesture),
            $"「{binding.Label}」を {gesture} に変更しました");
    }

    private void ClearHotkeyBinding(HotkeyBindingViewModel binding)
    {
        if (_capturingBinding == binding)
        {
            binding.IsCapturing = false;
            _capturingBinding = null;
            OnPropertyChanged(nameof(IsCapturingHotkey));
        }
        if (string.IsNullOrWhiteSpace(GetGesture(binding.ActionId)))
        {
            HotkeysReloadRequested?.Invoke(this, EventArgs.Empty);
            return;
        }
        ApplyHotkeyChange(cfg => SetGesture(cfg, binding.ActionId, string.Empty),
            $"「{binding.Label}」の割り当てを解除しました");
    }

    private void ResetHotkeys()
    {
        if (_capturingBinding != null)
        {
            _capturingBinding.IsCapturing = false;
            _capturingBinding = null;
            OnPropertyChanged(nameof(IsCapturingHotkey));
        }
        var defaults = new HotkeyConfig();
        ApplyHotkeyChange(cfg =>
        {
            cfg.Enabled = defaults.Enabled;
            cfg.SwitchPlayback = defaults.SwitchPlayback;
            cfg.SwitchRecording = defaults.SwitchRecording;
            cfg.ToggleMicMute = defaults.ToggleMicMute;
        }, "ショートカットキーを既定に戻しました");
    }

    public MainViewModel(
        IAudioService audioService,
        IDefaultDeviceSwitcher deviceSwitcher,
        ConfigService configService,
        LocalLogger logger)
    {
        _audioService = audioService;
        _deviceSwitcher = deviceSwitcher;
        _appAudioPolicy = deviceSwitcher as IAppAudioPolicy;
        _configService = configService;
        _iconService = new AppIconService();
        _voicemeeter = new VoicemeeterRemoteService(logger);
        _inzoneHid = new InzoneBudsHidService(logger);
        _inzoneHid.Changed += OnInzoneHidChanged;
        _logger = logger;
        _dispatcher = Application.Current.Dispatcher;
        _config = _configService.LoadOrCreate();

        RefreshCommand = new RelayCommand(_ => ManualRefresh());
        SelectDefaultDeviceCommand = new RelayCommand(p =>
        {
            if (p is string slotId && !string.IsNullOrWhiteSpace(slotId))
                SwitchDefaultBySlot(slotId);
        });
        ToggleAppListCommand = new RelayCommand(_ => IsAppListExpanded = !IsAppListExpanded);
        // Phase 5.24: former drawers open the settings window instead.
        ToggleDeviceListCommand = new RelayCommand(_ => RequestSettings(3));
        OpenConfigFolderCommand = new RelayCommand(_ => OpenConfigFolder());
        SelectTabCommand = new RelayCommand(p =>
        {
            if (p is string tab && !string.IsNullOrWhiteSpace(tab))
                ActiveTab = tab;
        });
        CardClickedCommand = new RelayCommand(p =>
        {
            if (p is string slotId && !string.IsNullOrWhiteSpace(slotId))
                OnCardClicked(slotId);
        });
        CancelSelectionCommand = new RelayCommand(_ => SelectedSourceId = null);
        ToggleAppVolumeVisibilityCommand = new RelayCommand(_ => IsAppVolumeVisible = !IsAppVolumeVisible);
        ToggleDongleAutoSwitchCommand = new RelayCommand(_ => DongleAutoSwitchEnabled = !DongleAutoSwitchEnabled);
        ToggleSendPanelVisibilityCommand = new RelayCommand(_ => IsSendPanelVisible = !IsSendPanelVisible);
        OpenVoicemeeterGuideCommand = new RelayCommand(_ => OpenVoicemeeterGuide());
        CloseVoicemeeterGuideCommand = new RelayCommand(_ => CloseVoicemeeterGuide());
        OpenVoicemeeterDownloadCommand = new RelayCommand(_ => OpenVoicemeeterDownload());
        SelectRenderDeviceCommand = new RelayCommand(p =>
        {
            if (p is DeviceCardViewModel card)
                SwitchDefaultByCard(card);
        });
        ToggleVisibilitySettingsCommand = new RelayCommand(_ =>
        {
            RefreshVisibilitySettings(force: true);
            RequestSettings(0);
        });
        CloseVisibilitySettingsCommand = new RelayCommand(_ => IsVisibilitySettingsOpen = false);
        RequestShowAllChannelsCommand = new RelayCommand(_ => RequestShowAllChannels());
        ConfirmShowAllChannelsCommand = new RelayCommand(_ =>
        {
            IsShowAllConfirmOpen = false;
            ShowAllChannels();
        });
        CancelShowAllChannelsCommand = new RelayCommand(_ => IsShowAllConfirmOpen = false);
        ToggleHotkeySettingsCommand = new RelayCommand(_ => RequestSettings(1));
        CloseHotkeySettingsCommand = new RelayCommand(_ => CloseHotkeySettings());
        ResetHotkeysCommand = new RelayCommand(_ => ResetHotkeys());
        LaunchVoicemeeterCommand = new RelayCommand(_ =>
        {
            // Phase 5.2: launch attempts probe for the server to
            // answer and can take seconds; keep them off the UI thread.
            ReportInfo("Voicemeeterを起動しています…");
            Task.Run(() =>
            {
                var launched = _voicemeeter.RunVoicemeeter();
                _dispatcher.BeginInvoke(() =>
                {
                    if (_disposed) return;
                    if (launched)
                        RefreshSnapshotAsync(
                            forceRefreshAudio: false, forceRefreshSessions: false);
                    else
                        ReportError("Voicemeeterを起動できませんでした");
                });
            });
        });
        ToggleCaptureMonitorCommand = new RelayCommand(_ => ToggleCaptureMonitor());
        // Phase 5.14: send-destination names (⚙ 送信先の設定 drawer).
        BuildMixDestinations();
        ToggleMixDestinationSettingsCommand = new RelayCommand(_ => RequestSettings(2));
        CloseMixDestinationSettingsCommand = new RelayCommand(_ =>
            IsMixDestinationSettingsOpen = false);
        ResetMixDestinationsCommand = new RelayCommand(_ => ResetMixDestinations());

        // Phase 2.10 shortcut-key settings rows.
        foreach (var (actionId, label) in new[]
                 {
                     ("playback", "出力切替"),
                     ("recording", "マイク切替"),
                     ("micmute", "マイクミュート")
                 })
        {
            var capturedId = actionId;
            HotkeyBindings.Add(new HotkeyBindingViewModel
            {
                ActionId = capturedId,
                Label = label,
                GestureProvider = () => GetGesture(capturedId),
                CaptureCallback = BeginOrCancelHotkeyCapture,
                ClearCallback = ClearHotkeyBinding
            });
        }

        // Phase 2.6/2.7: rename + channel fold + volume/mute for every card
        // (render cards drive the master-volume bar via AudioEndpointVolume).
        foreach (var card in AllCards)
            WireCardCallbacks(card);

        _audioService.DevicesChanged += OnDevicesChanged;

        // Expanding a card moves its port; redraw wires to follow.
        foreach (var card in HardwareSlots)
        {
            card.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(DeviceCardViewModel.IsCardExpanded))
                    RoutingVisualChanged?.Invoke(this, EventArgs.Empty);
            };
        }

        LoadCustomImages();
        SyncMixerChannelCollections();

        // Apply initial cached snapshot quickly, then refresh sessions/icons off UI thread.
        ApplyDevicesSnapshot(_audioService.GetDevices());
        RefreshSnapshotAsync(forceRefreshAudio: false, forceRefreshSessions: true);

        // Phase 5.2/5.8: HID presence polling always runs (shared
        // open; access-denied is reported, never guessed). It drives
        // the auto-switch when enabled and, since Phase 5.8, whether
        // the INZONE output card is selectable at all.
        _inzoneHid.Start();

        // Phase 5.19: update check on launch (silent on failure).
        OpenUpdateReleaseCommand = new RelayCommand(_ => OpenUpdateRelease());
        StartUpdateCheck();
        if (UpdateCheckEnabled)
            StartUpdateCheckTimer();

        // Phase 4: restore the capture monitor if it was left on and
        // auto-start is enabled. Legacy-path detection runs either way
        // so the footer warning is correct from the first toggle.
        _captureMonitor = CreateCaptureMonitor();
        _captureMonitor.OnDevicesChanged();
        if (_config.CaptureMonitor.AutoStart && _config.CaptureMonitor.Enabled)
            SetCaptureMonitor(on: true, userInitiated: false);
        else
            RefreshCaptureMonitorStatus();

        var intervalMs = Math.Clamp(_config.PollingIntervalMs, 66, 500);
        _sessionPollIntervalTicks = Math.Max(1, (int)Math.Round(Math.Clamp(_config.SessionRefreshIntervalMs, 500, 5000) / (double)intervalMs));
        _meterTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(intervalMs)
        };
        _meterTimer.Tick += OnMeterTimerTick;
        _meterTimer.Start();
    }

    // Cached arrays: these were collection expressions allocating a
    // fresh array on every access, including the 66ms meter tick.
    private DeviceCardViewModel[]? _hardwareSlots;
    private DeviceCardViewModel[] HardwareSlots =>
        _hardwareSlots ??= [SoloCast, Wireless, Capture, Edifier, Fiio, Inzone, Discord];

    private DeviceCardViewModel[]? _allCards;
    private DeviceCardViewModel[] AllCards =>
        _allCards ??= [SoloCast, Wireless, Capture, PcApps, Edifier, Fiio, Inzone, Discord, StreamMix];

    private DeviceCardViewModel? FindCard(string slotId) =>
        AllCards.FirstOrDefault(c => string.Equals(c.SlotId, slotId, StringComparison.OrdinalIgnoreCase));

    public void SetPollingPaused(bool paused)
    {
        if (_disposed) return;
        if (paused)
        {
            _meterTimer.Stop();
        }
        else if (!_meterTimer.IsEnabled)
        {
            RefreshSnapshotAsync(forceRefreshAudio: false, forceRefreshSessions: false);
            _meterTimer.Start();
            RoutingVisualChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void ReportError(string message)
    {
        IsStatusError = true;
        IsStatusUpdate = false;
        StatusMessage = message;
        ScheduleStatusDismiss(TimeSpan.FromSeconds(8));
    }

    public void ReportInfo(string message, bool isUpdate = false)
    {
        IsStatusError = false;
        IsStatusUpdate = isUpdate;
        StatusMessage = message;
        // Phase 2.7: the banner must not stay up forever; info auto-hides.
        // The update toast stays a bit longer so it can be clicked.
        ScheduleStatusDismiss(TimeSpan.FromSeconds(isUpdate ? 10 : 4));
    }

    private void ScheduleStatusDismiss(TimeSpan delay)
    {
        _statusDismissTimer ??= new DispatcherTimer(DispatcherPriority.Background, _dispatcher);
        _statusDismissTimer.Stop();
        _statusDismissTimer.Interval = delay;
        _statusDismissTimer.Tick -= OnStatusDismissTick;
        _statusDismissTimer.Tick += OnStatusDismissTick;
        _statusDismissTimer.Start();
    }

    private void OnStatusDismissTick(object? sender, EventArgs e)
    {
        _statusDismissTimer?.Stop();
        StatusMessage = string.Empty;
        IsStatusUpdate = false;
    }

    public bool SwitchDefaultBySlot(string slotId)
    {
        var card = FindCard(slotId)
            ?? RenderDevices.Concat(CaptureDevices).FirstOrDefault(c =>
                string.Equals(c.SlotId, slotId, StringComparison.OrdinalIgnoreCase));
        if (card == null)
        {
            ReportError($"スロット '{slotId}' が見つかりません。");
            return false;
        }
        return SwitchDefaultByCard(card);
    }

    /// <summary>Phase 2.6: switch the default endpoint for any card, including
    /// dynamically enumerated render devices (Bluetooth etc.).</summary>
    public bool SwitchDefaultByCard(DeviceCardViewModel card, bool fromDongleAutoSwitch = false)
    {
        if (card.IsEditingName) return false;
        // Phase 5.8: INZONE card while the buds are in the case (or the
        // dongle is absent) cannot be selected by click or slot. The dongle auto-switch itself is exempt: it only fires
        // on a confirmed out-of-case edge.
        if (card.IsSelectionDisabled && !fromDongleAutoSwitch)
        {
            ReportInfo(
                $"「{card.DisplayName}」は{card.SelectionDisabledText}のため選べません。");
            return false;
        }
        // Phase 2.15 safety: switching to a hidden device shows it again.
        if (card.IsHidden)
            ApplyChannelHidden(card.SlotId, hidden: false);
        if (!card.IsConnected || string.IsNullOrWhiteSpace(card.EndpointId))
        {
            ReportError($"「{card.DisplayName}」は未接続または利用不可のため切替できません。");
            return false;
        }

        var isRenderCard = RenderDevices.Contains(card) ||
                           card.SlotId is "edifier" or "fiio" or "inzone";
        var targetEndpointId = card.EndpointId;
        var targetName = card.DisplayName;
        var includeComm = _config.ChangeCommunicationsDevice;

        if (isRenderCard)
        {
            // Phase 5: a manual render switch away from INZONE cancels
            // the pending dongle restore and is never overridden while
            // the buds stay out (edge-triggered auto-switch).
            if (!fromDongleAutoSwitch)
            {
                _lastManualRenderSwitchUtc = DateTime.UtcNow;
                if (_config.DongleAutoSwitch.AutoSwitched &&
                    !targetName.Contains("INZONE", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(targetEndpointId, _dongleEndpointId, StringComparison.OrdinalIgnoreCase))
                {
                    _config.DongleAutoSwitch.AutoSwitched = false;
                    SaveConfigAsync();
                    RefreshDongleStatusText();
                }
            }

            // First-wins: a duplicated card reference must not throw here.
            var previous = new Dictionary<DeviceCardViewModel, bool>();
            foreach (var c in RenderDevices)
                previous.TryAdd(c, c.IsDefault);
            var prevRenderName = DefaultRenderName;
            var timeline = Stopwatch.StartNew();
            // Move the confirmed-default marker to the target at
            // switch initiation; pending (below) still clears only
            // when a snapshot confirms the new default.
            var previousConfirmedId = _confirmedDefaultRenderEndpointId;
            _confirmedDefaultRenderEndpointId = targetEndpointId;
            var gen = Interlocked.Increment(ref _renderSwitchGeneration);
            _pendingRenderEndpointId = targetEndpointId;
            _pendingRenderSinceUtc = DateTime.UtcNow;

            // Optimistic UI before the COM call.
            foreach (var c in RenderDevices)
                c.IsDefault = ReferenceEquals(c, card);
            DefaultRenderName = targetName;
            RefreshCardStates();
            ReportInfo($"既定デバイス切替: {targetName}");
            RoutingVisualChanged?.Invoke(this, EventArgs.Empty);
            _logger.Info(
                $"Switch timeline: render -> '{targetName}' uiInitiation={timeline.ElapsedMilliseconds}ms");

            _ = Task.Factory.StartNew(() =>
            {
                bool ok;
                string? err;
                long lockWaitMs;
                lock (_defaultSwitchLock)
                {
                    lockWaitMs = timeline.ElapsedMilliseconds;
                    // Phase 5.17: rapid switching coalesces to the
                    // latest target. A superseded switch never calls
                    // COM, so an intermediate device cannot land after
                    // the final one (SoundSwitch-style immediacy: the
                    // final press is the one that takes effect).
                    if (gen != Volatile.Read(ref _renderSwitchGeneration))
                        return;
                    ok = _deviceSwitcher.TrySetDefaultEndpoint(targetEndpointId, includeComm, out err);
                }
                _logger.Info(
                    $"Switch timeline: render -> '{targetName}' comDone={timeline.ElapsedMilliseconds}ms " +
                    $"switchLockWait={lockWaitMs}ms ok={ok}");

                _dispatcher.BeginInvoke(() =>
                {
                    if (_disposed) return;
                    if (gen != Volatile.Read(ref _renderSwitchGeneration))
                        return;

                    if (!ok)
                    {
                        _pendingRenderEndpointId = null;
                        foreach (var (c, wasDefault) in previous)
                            c.IsDefault = wasDefault;
                        DefaultRenderName = prevRenderName;
                        _confirmedDefaultRenderEndpointId = previousConfirmedId;
                        RefreshCardStates();
                        RoutingVisualChanged?.Invoke(this, EventArgs.Empty);
                        ReportError(err ?? $"「{targetName}」への切替に失敗しました。");
                        return;
                    }

                    // Phase 5.17: do not re-enumerate devices on the
                    // switch critical path, and keep pending until a
                    // snapshot confirms the new default (stale
                    // pre-switch snapshots are then ignored instead
                    // of flipping the UI/memory back).
                    // Phase 5.18: mark the cached snapshot (pending
                    // then clears on the next apply) and refresh
                    // sessions only; a full Refresh() plus full
                    // session scan here was switch-path lag.
                    _audioService.MarkDefaultEndpoint(targetEndpointId, includeComm);
                    // Phase 5.22: cached sessions are pre-switch;
                    // never let the 1s poll serve them as the new
                    // device's volumes. Follow-up refreshes catch
                    // apps whose sessions migrate late.
                    _audioService.InvalidateSessionCache();
                    RoutingVisualChanged?.Invoke(this, EventArgs.Empty);
                    RefreshSnapshotAsync(forceRefreshAudio: false, forceRefreshSessions: true);
                    SchedulePostSwitchSessionRefresh(gen);
                });
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            return true;
        }
        else
        {
            // Phase 2.12: optimistic state covers every microphone column
            // (known slots + dynamically enumerated capture devices).
            var previous = new Dictionary<DeviceCardViewModel, bool>();
            foreach (var c in CaptureDevices.Concat(new[] { SoloCast, Wireless, Discord }).Distinct())
                previous.TryAdd(c, c.IsDefault);
            var prevCaptureName = DefaultCaptureName;
            var gen = Interlocked.Increment(ref _captureSwitchGeneration);
            _pendingCaptureEndpointId = targetEndpointId;
            _pendingCaptureSinceUtc = DateTime.UtcNow;

            foreach (var c in previous.Keys)
                c.IsDefault = ReferenceEquals(c, card);
            DefaultCaptureName = targetName;
            RefreshCardStates();
            ReportInfo($"マイク切替: {targetName}");
            RoutingVisualChanged?.Invoke(this, EventArgs.Empty);

            Task.Run(() =>
            {
                bool ok;
                string? err;
                lock (_defaultSwitchLock)
                {
                    if (gen != Volatile.Read(ref _captureSwitchGeneration))
                        return;
                    ok = _deviceSwitcher.TrySetDefaultEndpoint(targetEndpointId, includeComm, out err);
                }

                _dispatcher.BeginInvoke(() =>
                {
                    if (_disposed) return;
                    if (gen != Volatile.Read(ref _captureSwitchGeneration))
                        return;

                    if (!ok)
                    {
                        _pendingCaptureEndpointId = null;
                        foreach (var (c, wasDefault) in previous)
                            c.IsDefault = wasDefault;
                        DefaultCaptureName = prevCaptureName;
                        RefreshCardStates();
                        RoutingVisualChanged?.Invoke(this, EventArgs.Empty);
                        ReportError(err ?? $"「{targetName}」への切替に失敗しました。");
                        return;
                    }

                    _audioService.MarkDefaultEndpoint(targetEndpointId, includeComm);
                    RoutingVisualChanged?.Invoke(this, EventArgs.Empty);
                    RefreshSnapshotAsync(forceRefreshAudio: false, forceRefreshSessions: true);
                });
            });

            return true;
        }
    }

    /// <summary>Phase 5.22: apps migrate their sessions to the new
    /// default asynchronously; a scan right after the switch can
    /// still see them on the old endpoint (basis fallback shows the
    /// old device's volume) and the 1s poll may then serve the
    /// cached pre-migration scan. Two short follow-ups (generation
    /// guarded, so a newer switch supersedes them) land the final
    /// per-device values promptly.</summary>
    private void SchedulePostSwitchSessionRefresh(int gen)
    {
        foreach (var delayMs in new[] { 400, 1200 })
        {
            var delay = delayMs;
            _ = Task.Run(async () =>
            {
                await Task.Delay(delay);
                if (_disposed || gen != Volatile.Read(ref _renderSwitchGeneration))
                    return;
                RefreshSnapshotAsync(forceRefreshAudio: false, forceRefreshSessions: true);
            });
        }
    }

    /// <summary>Phase 5.22: tray popup asks for fresh data on open
    /// (polling is paused while the main window is in the tray).</summary>
    public void RequestSnapshotRefresh() =>
        RefreshSnapshotAsync(forceRefreshAudio: false, forceRefreshSessions: true);

    public string CyclePlaybackDevice()
    {
        var available = RenderDevices
            .Where(c => c.IsConnected && !c.IsHidden && !c.IsSelectionDisabled &&
                        !string.IsNullOrWhiteSpace(c.EndpointId))
            .ToList();
        if (available.Count == 0)
        {
            var err = "切替可能な再生デバイスがありません。";
            ReportError(err);
            return err;
        }
        var currentIndex = available.FindIndex(c => c.IsDefault);
        var next = available[(currentIndex + 1) % available.Count];
        SwitchDefaultByCard(next);
        return $"出力 → {next.DisplayName}";
    }

    public string CycleRecordingDevice()
    {
        // Phase 2.12: cycle the microphone columns actually shown on the
        // send tab (virtual endpoints such as Voicemeeter Out B1 excluded).
        var available = CaptureDevices
            .Where(c => c.IsConnected && !c.IsHidden && !string.IsNullOrWhiteSpace(c.EndpointId))
            .ToList();
        if (available.Count == 0)
            return CycleDeviceBySlots(_config.RecordingCycleSlots, "録音");
        var currentIndex = available.FindIndex(c => c.IsDefault);
        var next = available[(currentIndex + 1) % available.Count];
        SwitchDefaultByCard(next);
        return $"マイク → {next.DisplayName}";
    }

    private string CycleDeviceBySlots(List<string> slots, string label)
    {
        var available = slots
            .Select(FindCard)
            .Where(c => c != null && c.IsConnected && !string.IsNullOrWhiteSpace(c.EndpointId))
            .Cast<DeviceCardViewModel>()
            .ToList();

        if (available.Count == 0)
        {
            var err = $"切替可能な{label}デバイスがありません。";
            ReportError(err);
            return err;
        }

        var currentIndex = available.FindIndex(c => c.IsDefault);
        var next = available[(currentIndex + 1) % available.Count];

        SwitchDefaultBySlot(next.SlotId);
        return $"既定{label} → {next.DisplayName}";
    }

    public string ToggleDefaultMicMute()
    {
        var defaultCaptureCard = CaptureDevices
            .Concat(new[] { SoloCast, Wireless, Capture })
            .Distinct()
            .FirstOrDefault(c => c.IsDefault && c.IsConnected && !string.IsNullOrWhiteSpace(c.EndpointId));
        var endpointId = defaultCaptureCard?.EndpointId;
        var displayName = defaultCaptureCard?.DisplayName;

        if (string.IsNullOrWhiteSpace(endpointId))
        {
            var fallback = AllDevices.FirstOrDefault(d =>
                d.Direction == AudioDirection.Capture && d.IsDefault && d.Status == AudioDeviceStatus.Active);
            if (fallback == null)
            {
                var err = "既定の録音デバイスが見つからないためミュート切替できません。";
                ReportError(err);
                return err;
            }
            endpointId = fallback.EndpointId;
            displayName = fallback.FriendlyName;
        }

        var previousMuted = defaultCaptureCard?.IsMuted ?? false;
        var optimisticMuted = !previousMuted;
        if (defaultCaptureCard != null)
            defaultCaptureCard.IsMuted = optimisticMuted;
        ReportInfo($"{displayName}: {(optimisticMuted ? "ミュート ON" : "ミュート OFF")}");

        Task.Run(() =>
        {
            var ok = _audioService.TryToggleDeviceMute(endpointId, out var actualMuted, out var error);
            IReadOnlyList<AudioDeviceInfo>? devices = null;
            var devicesSeq = 0;
            if (ok)
            {
                _audioService.Refresh();
                devices = _audioService.GetDevices();
                devicesSeq = Interlocked.Increment(ref _snapshotSeq);
            }

            _dispatcher.BeginInvoke(() =>
            {
                if (_disposed) return;
                if (!ok)
                {
                    if (defaultCaptureCard != null)
                        defaultCaptureCard.IsMuted = previousMuted;
                    ReportError(error ?? "マイクミュート切替に失敗しました。");
                    return;
                }

                if (devices != null)
                    ApplyDevicesSnapshot(devices, devicesSeq);
                ReportInfo($"{displayName}: {(actualMuted ? "ミュート ON" : "ミュート OFF")}");
            });
        });

        return $"{displayName}: {(optimisticMuted ? "ミュート ON" : "ミュート OFF")}";
    }


    private void OnSessionVolumeChanged(
        AppSessionItemViewModel item,
        double newVolumePercent,
        double previousVolumePercent,
        int seq)
    {
        // Capture the device this edit belongs to NOW, so a failed
        // write only reverts the row if it is still on that device.
        var editEndpointId = _confirmedDefaultRenderEndpointId;
        var sessionIds = item.SessionIds.ToList();
        var scalar = (float)(Math.Clamp(newVolumePercent, 0, 100) / 100.0);

        Task.Run(() =>
        {
            bool ok;
            string? error;
            // Phase 5.17: serialize session writes and re-check seq
            // inside the lock, so an earlier drag step can never
            // land after the final value.
            lock (_sessionWriteLock)
            {
                if (seq != item.CurrentVolumeSeq)
                    return;
                ok = _audioService.TrySetSessionsVolume(sessionIds, scalar, out error);
            }
            _dispatcher.BeginInvoke(() =>
            {
                if (_disposed) return;
                if (ok)
                {
                    item.ConfirmVolume(newVolumePercent, seq);
                    return;
                }

                if (seq == item.CurrentVolumeSeq)
                {
                    // Only revert the row if still on the edit's
                    // device; after a switch the row shows the new
                    // device's value and must not snap back.
                    if (string.Equals(_confirmedDefaultRenderEndpointId, editEndpointId,
                            StringComparison.OrdinalIgnoreCase))
                        item.RevertVolume(previousVolumePercent);
                    ReportError($"「{item.DisplayName}」音量変更失敗: {error}");
                }
            });
        });
    }

    private void OnSessionMuteToggled(
        AppSessionItemViewModel item,
        bool targetMute,
        bool previousMute,
        int seq)
    {
        var editEndpointId = _confirmedDefaultRenderEndpointId;
        var sessionIds = item.SessionIds.ToList();

        Task.Run(() =>
        {
            bool ok;
            string? error;
            lock (_sessionWriteLock)
            {
                if (seq != item.CurrentMuteSeq)
                    return;
                ok = _audioService.TrySetSessionsMute(sessionIds, targetMute, out error);
            }
            _dispatcher.BeginInvoke(() =>
            {
                if (_disposed) return;
                if (ok)
                {
                    item.ConfirmMute(targetMute, seq);
                    return;
                }

                if (seq == item.CurrentMuteSeq)
                {
                    if (string.Equals(_confirmedDefaultRenderEndpointId, editEndpointId,
                            StringComparison.OrdinalIgnoreCase))
                        item.RevertMute(previousMute);
                    ReportError($"「{item.DisplayName}」ミュート変更失敗: {error}");
                }
            });
        });
    }

    private void OnDeviceVolumeChanged(DeviceCardViewModel card, double newPercent, double previousPercent, int seq)
    {
        var endpointId = card.EndpointId;
        if (string.IsNullOrWhiteSpace(endpointId))
            return;
        var scalar = (float)(Math.Clamp(newPercent, 0, 100) / 100.0);
        Task.Run(() =>
        {
            if (seq != card.CurrentVolumeSeq)
                return;
            var ok = _audioService.TrySetDeviceVolume(endpointId, scalar, out var error);
            _dispatcher.BeginInvoke(() =>
            {
                if (_disposed) return;
                if (ok)
                {
                    card.ConfirmVolume(newPercent, seq);
                    return;
                }
                if (seq == card.CurrentVolumeSeq)
                {
                    card.RevertVolume(previousPercent);
                    ReportError($"「{card.DisplayName}」音量変更失敗: {error}");
                }
            });
        });
    }

    private void OnDeviceMuteToggled(DeviceCardViewModel card, bool targetMute, bool previousMute, int seq)
    {
        var endpointId = card.EndpointId;
        if (string.IsNullOrWhiteSpace(endpointId))
        {
            card.RevertMute(previousMute);
            ReportError($"「{card.DisplayName}」は未接続のためミュート切替できません。");
            return;
        }
        Task.Run(() =>
        {
            var ok = _audioService.TrySetDeviceMute(endpointId, targetMute, out var error);
            _dispatcher.BeginInvoke(() =>
            {
                if (_disposed) return;
                if (ok)
                {
                    ReportInfo($"{card.DisplayName}: {(targetMute ? "ミュート ON" : "ミュート OFF")}");
                    return;
                }
                if (seq == card.CurrentMuteSeq)
                {
                    card.RevertMute(previousMute);
                    ReportError($"「{card.DisplayName}」ミュート変更失敗: {error}");
                }
            });
        });
    }

    private void WireCardCallbacks(DeviceCardViewModel card)
    {
        card.VolumeChangedCallback = OnDeviceVolumeChanged;
        card.MuteToggledCallback = OnDeviceMuteToggled;
        card.RenameCallback = OnCardRenamed;
        card.HideCallback = HideCard;
        card.IsHidden = IsHiddenKey(card.SlotId);
    }


    private void OnCardRenamed(DeviceCardViewModel card, string name)
    {
        if (!string.IsNullOrWhiteSpace(card.EndpointId))
            _config.DeviceNames[card.EndpointId] = name;
        var mapping = _config.Devices.FirstOrDefault(m =>
            string.Equals(m.SlotId, card.SlotId, StringComparison.OrdinalIgnoreCase));
        if (mapping != null)
            mapping.DisplayName = name;
        SaveConfigAsync();
        RefreshCardStates();
        ReportInfo($"名前を変更しました: {name}");
    }

    /// <summary>Phase 2.16: custom app name for a stable app key, if any
    /// (case-insensitive; config keys keep the casing first written).</summary>
    private string? LookupAppName(string renameKey)
    {
        if (string.IsNullOrWhiteSpace(renameKey))
            return null;
        foreach (var pair in _config.AppNames)
        {
            if (string.Equals(pair.Key, renameKey, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(pair.Value))
                return pair.Value;
        }
        return null;
    }

    /// <summary>Phase 2.16: persist an app rename (null = back to the
    /// default name) and reflect it on every row of the same app.</summary>
    private void OnAppRenamed(AppSessionItemViewModel app, string? name)
    {
        var key = app.RenameKey;
        if (string.IsNullOrWhiteSpace(key))
            return;
        foreach (var existingKey in _config.AppNames.Keys
                     .Where(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
                     .ToList())
            _config.AppNames.Remove(existingKey);
        if (!string.IsNullOrWhiteSpace(name))
            _config.AppNames[key] = name;
        SaveConfigAsync();
        foreach (var row in AppSessions)
        {
            if (string.Equals(row.RenameKey, key, StringComparison.OrdinalIgnoreCase))
                row.ApplyCustomName(name);
        }
        RefreshVisibilitySettings();
        ReportInfo(name == null
            ? $"名前を既定に戻しました: {app.DisplayName}"
            : $"名前を変更しました: {name}");
    }


    // ---- Phase 2.21: per-app output destinations ----

    private string? LookupAppOutputEndpoint(string appKey)
    {
        if (string.IsNullOrWhiteSpace(appKey))
            return null;
        foreach (var pair in _config.AppOutputEndpoints)
        {
            if (string.Equals(pair.Key, appKey, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(pair.Value))
                return pair.Value;
        }
        return null;
    }

    private static bool IsVirtualRoutingEndpoint(AudioDeviceInfo device) =>
        VirtualRenderTokens.Any(t =>
            device.FriendlyName.Contains(t, StringComparison.OrdinalIgnoreCase)) ||
        device.FriendlyName.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase);

    private static string ShortEndpointLabel(AudioDeviceInfo device)
    {
        var name = device.FriendlyName;
        if (name.Contains("AUX", StringComparison.OrdinalIgnoreCase) &&
            name.Contains("Voicemeeter", StringComparison.OrdinalIgnoreCase))
            return "Voicemeeter AUX Input";
        if (name.Contains("Voicemeeter Input", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("VAIO", StringComparison.OrdinalIgnoreCase))
            return "Voicemeeter Input (VAIO)";
        if (name.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("CABLE In", StringComparison.OrdinalIgnoreCase))
            return "CABLE Input";
        return CleanDeviceName(name);
    }

    /// <summary>Rebuild the destination candidates from the device
    /// snapshot: Windows default + virtual routing endpoints actually
    /// present (Voicemeeter VAIO/AUX, CABLE Input, ...), plus any
    /// configured endpoint that is not in that set so the selector can
    /// always show the current choice.</summary>
    private void RefreshAppOutputOptions(IReadOnlyList<AudioDeviceInfo> devices)
    {
        _lastRenderDevices = devices
            .Where(d => d.Direction == AudioDirection.Render)
            .ToList();
        var candidates = _lastRenderDevices
            .Where(d => d.Status == AudioDeviceStatus.Active && IsVirtualRoutingEndpoint(d))
            .OrderBy(d => ShortEndpointLabel(d), StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        var configuredIds = _config.AppOutputEndpoints.Values
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        foreach (var id in configuredIds)
        {
            if (candidates.Any(d => string.Equals(d.EndpointId, id, StringComparison.OrdinalIgnoreCase)))
                continue;
            var device = _lastRenderDevices.FirstOrDefault(d =>
                string.Equals(d.EndpointId, id, StringComparison.OrdinalIgnoreCase));
            if (device != null)
                candidates.Add(device);
        }

        var signature = string.Join("|", candidates.Select(d => d.EndpointId));
        if (signature == _appOutputOptionsSignature && _appOutputOptions.Count > 1)
            return;
        _appOutputOptionsSignature = signature;

        var options = new List<AppOutputOptionViewModel>
        {
            new() { EndpointId = "", Label = "既定（通常出力）" }
        };
        options.AddRange(candidates.Select(d => new AppOutputOptionViewModel
        {
            EndpointId = d.EndpointId,
            Label = ShortEndpointLabel(d)
        }));
        _appOutputOptions = options;
        foreach (var app in AppSessions)
            SyncAppOutputSelection(app);
    }

    /// <summary>Point one app row's selector at its configured
    /// destination (default when unconfigured / endpoint gone).</summary>
    private void SyncAppOutputSelection(AppSessionItemViewModel app)
    {
        app.OutputOptions = _appOutputOptions;
        var configured = LookupAppOutputEndpoint(app.RenameKey);
        var selected = _appOutputOptions.FirstOrDefault(o =>
                           configured != null &&
                           string.Equals(o.EndpointId, configured, StringComparison.OrdinalIgnoreCase))
                       ?? _appOutputOptions[0];
        app.SetSelectedOutputSilently(selected);
    }

    /// <summary>User picked a destination in an app column: apply to
    /// every process behind the row (background), persist to config,
    /// roll the selector back and report on failure. The system
    /// default device and endpoint formats are never touched.</summary>
    private void OnAppOutputChanged(
        AppSessionItemViewModel app,
        AppOutputOptionViewModel selected,
        AppOutputOptionViewModel? previous)
    {
        var appKey = app.RenameKey;
        var pids = app.ProcessIds.Where(pid => pid != 0).Distinct().ToList();
        if (_appAudioPolicy == null || pids.Count == 0 || string.IsNullOrWhiteSpace(appKey))
        {
            app.SetSelectedOutputSilently(previous ?? _appOutputOptions[0]);
            ReportError($"「{app.DisplayName}」の出力先を変更できません（対象プロセスなし）");
            return;
        }

        var endpointId = selected.IsDefault ? null : selected.EndpointId;
        var displayName = app.DisplayName;
        lock (_appOutputWriteLock)
        {
            _appOutputWriteChain = _appOutputWriteChain.ContinueWith(_ =>
            {
            string? error = null;
            var ok = true;
            foreach (var pid in pids)
            {
                if (!_appAudioPolicy.TrySetAppDefaultEndpoint(pid, endpointId, out error))
                {
                    ok = false;
                    break;
                }
            }
            _dispatcher.BeginInvoke(() =>
            {
                if (_disposed) return;
                // Superseded by a newer wire change: the newer apply
                // owns the final state, do not persist/roll back here.
                if (!ReferenceEquals(app.SelectedOutputOption, selected))
                    return;
                if (!ok)
                {
                    app.SetSelectedOutputSilently(previous ?? _appOutputOptions[0]);
                    RoutingVisualChanged?.Invoke(this, EventArgs.Empty);
                    ReportError($"「{displayName}」出力先変更失敗: {error}");
                    return;
                }

                foreach (var existingKey in _config.AppOutputEndpoints.Keys
                             .Where(k => string.Equals(k, appKey, StringComparison.OrdinalIgnoreCase))
                             .ToList())
                    _config.AppOutputEndpoints.Remove(existingKey);
                if (endpointId != null)
                    _config.AppOutputEndpoints[appKey] = endpointId;
                SaveConfigAsync();
                foreach (var pid in pids)
                    _appliedAppOutputs.Add($"{appKey}|{pid}|{endpointId ?? ""}");
                // Same app may have several rows (per-session display).
                foreach (var row in AppSessions)
                {
                    if (string.Equals(row.RenameKey, appKey, StringComparison.OrdinalIgnoreCase))
                        SyncAppOutputSelection(row);
                }
                RefreshWiringSourceLabels();
                RoutingVisualChanged?.Invoke(this, EventArgs.Empty);
                ReportInfo(endpointId == null
                    ? $"「{displayName}」の出力先を既定に戻しました"
                    : $"「{displayName}」の出力先を {selected.Label} にしました");
                RefreshSnapshotAsync(forceRefreshAudio: false, forceRefreshSessions: true);
            });
            }, TaskScheduler.Default);
        }
    }

    /// <summary>Reapply configured destinations to newly seen processes
    /// (app restarted while SoundRoute was running, or first snapshot).
    /// Windows persists the preference per executable, but does not
    /// honour it on every build/launch, so SoundRoute reapplies once
    /// per (app, pid, endpoint) and then leaves it alone.</summary>
    private void ReapplyConfiguredAppOutputs()
    {
        if (_appAudioPolicy == null)
            return;
        foreach (var app in AppSessions)
        {
            var configured = LookupAppOutputEndpoint(app.RenameKey);
            if (configured == null)
                continue;
            foreach (var pid in app.ProcessIds.Where(pid => pid != 0).Distinct())
            {
                var marker = $"{app.RenameKey}|{pid}|{configured}";
                if (!_appliedAppOutputs.Add(marker))
                    continue;
                var appKey = app.RenameKey;
                Task.Run(() =>
                {
                    if (_appAudioPolicy.TryGetAppDefaultEndpoint(pid, out var current, out _) &&
                        string.Equals(current, configured, StringComparison.OrdinalIgnoreCase))
                        return;
                    if (_appAudioPolicy.TrySetAppDefaultEndpoint(pid, configured, out var error))
                    {
                        _logger.Info(
                            $"Reapplied app output: {appKey} pid={pid} endpoint='{configured}'.");
                        _dispatcher.BeginInvoke(() =>
                        {
                            if (!_disposed)
                                RefreshSnapshotAsync(forceRefreshAudio: false, forceRefreshSessions: true);
                        });
                    }
                    else
                    {
                        _logger.Warn(
                            $"Reapply app output failed: {appKey} pid={pid}: {error}");
                    }
                });
            }
        }
    }

    private AudioDeviceInfo? FindRenderDevice(string? endpointId) =>
        string.IsNullOrWhiteSpace(endpointId)
            ? null
            : _lastRenderDevices.FirstOrDefault(d =>
                string.Equals(d.EndpointId, endpointId, StringComparison.OrdinalIgnoreCase));

    /// <summary>Phase 2.28: source labels stay short names only
    /// ("PCの音" / "Discord相手の声") — no parenthetical state notes
    /// such as （未分離）/（AUX）/（VAIO）, which clipped in the node.
    /// Separation state is visible from the wires themselves and the
    /// wiring window; tooltips keep one short line.</summary>
    private void RefreshWiringSourceLabels()
    {
        DiscordVoiceSourceLabel = "Discord相手の声";
        DiscordVoiceSourceToolTip = "Discord相手の声";
        PcAppsSourceLabel = "PCの音";
        PcAppsSourceToolTip = "PCの音";
    }

    /// <summary>Phase 2.28: "Voicemeeter Out B1 (VB-Audio Voicemeeter
    /// VAIO)" -> "Voicemeeter Out B1". The parenthetical driver name
    /// only made the destination node wrap/clip.</summary>
    private static string ShortBusName(string? friendlyName, string fallback)
    {
        if (string.IsNullOrWhiteSpace(friendlyName))
            return fallback;
        var cut = friendlyName.IndexOfAny(['(', '（']);
        var name = (cut > 0 ? friendlyName[..cut] : friendlyName).Trim();
        return name.Length > 0 ? name : fallback;
    }

    /// <summary>Phase 2.28: app-column detail only. "スピーカー
    /// (EDIFIER M60)" -> "EDIFIER M60", "Voicemeeter Input (VAIO)" ->
    /// "Voicemeeter Input". Display-only; ActualDeviceName keeps the
    /// full name for routing logic.</summary>
    private static string ShortDeviceName(string? deviceName)
    {
        if (string.IsNullOrWhiteSpace(deviceName))
            return string.Empty;
        var open = deviceName.IndexOfAny(['(', '（']);
        if (open <= 0)
            return deviceName.Trim();
        var head = deviceName[..open].Trim();
        var close = deviceName.IndexOfAny([')', '）'], open + 1);
        var inside = close > open
            ? deviceName[(open + 1)..close].Trim()
            : string.Empty;
        // Generic form-factor prefix: the parenthetical is the real name.
        if (inside.Length > 0 &&
            head is "スピーカー" or "ヘッドホン" or "ヘッドセット" or "マイク" or
                    "Speakers" or "Headphones" or "Headset" or "Microphone")
            return inside;
        return head;
    }

    /// <summary>dB-scaled meter value: -60dB..0dB mapped to 0..1 so normal
    /// listening levels swing around the middle instead of hugging zero.</summary>
    internal static double ScalePeak(double rawPeak)
    {
        if (rawPeak <= 0.0001) return 0;
        var db = 20.0 * Math.Log10(Math.Min(rawPeak, 1.0));
        return Math.Clamp((db + 60.0) / 60.0, 0, 1);
    }

    private void LoadCustomImages()
    {
        foreach (var card in HardwareSlots)
        {
            var mapping = _config.Devices.FirstOrDefault(d =>
                string.Equals(d.SlotId, card.SlotId, StringComparison.OrdinalIgnoreCase));

            if (mapping == null || string.IsNullOrWhiteSpace(mapping.LocalImagePath))
                continue;

            try
            {
                if (!File.Exists(mapping.LocalImagePath))
                {
                    _logger.Warn($"Configured image not found for '{card.SlotId}': {mapping.LocalImagePath}");
                    continue;
                }

                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.UriSource = new Uri(mapping.LocalImagePath, UriKind.Absolute);
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.EndInit();
                bitmap.Freeze();
                card.CustomImage = bitmap;
            }
            catch (Exception ex)
            {
                _logger.Warn($"Failed to load image for '{card.SlotId}': {ex.Message}");
            }
        }
    }

    private void OnDevicesChanged(object? sender, EventArgs e)
    {
        if (_disposed) return;
        // Phase 4: capture monitor follows default-output switches and
        // board plug/unplug (endpoint-ID comparison inside; cheap when
        // nothing relevant changed). Runs off the UI thread.
        var monitor = _captureMonitor;
        if (monitor != null)
            Task.Run(() => monitor.OnDevicesChanged());
        // Phase 2.25: IMMNotificationClient path. CoreAudioService has
        // already refreshed its snapshot before raising this, so apply
        // the device list to the UI immediately at Normal priority
        // (debounced upstream with a 250ms max wait) instead of waiting
        // for the coalesced snapshot task / 1s poll. Sessions follow
        // via the usual async refresh, which stays as insurance.
        try
        {
            var devices = _audioService.GetDevices();
            var devicesSeq = Interlocked.Increment(ref _snapshotSeq);
            _dispatcher.BeginInvoke(() =>
            {
                if (_disposed) return;
                try
                {
                    ApplyDevicesSnapshot(devices, devicesSeq);
                    RoutingVisualChanged?.Invoke(this, EventArgs.Empty);
                }
                catch (Exception ex)
                {
                    _logger.Warn($"Device snapshot apply failed: {ex.GetType().Name}: {ex.Message}");
                }
            }, DispatcherPriority.Normal);
        }
        catch (Exception ex)
        {
            _logger.Warn($"DevicesChanged handling failed: {ex.Message}");
        }
        // Phase 5.18: if this event is (part of) our own switch, the
        // optimistic UI + MarkDefaultEndpoint already reflect it; a
        // forced full Refresh() + full session scan here only adds
        // lag within ~30ms of every switch. External changes (no
        // pending switch) still get the full refresh so the new
        // default is detected.
        if (_pendingRenderEndpointId != null || _pendingCaptureEndpointId != null)
            RefreshSnapshotAsync(forceRefreshAudio: false, forceRefreshSessions: true);
        else
            RefreshSnapshotAsync(forceRefreshAudio: true, forceRefreshSessions: true);
    }

    private void ManualRefresh()
    {
        _config = _configService.LoadOrCreate();
        _appOutputOptionsSignature = string.Empty;
        NotifyHotkeyBindingsChanged();
        OnPropertyChanged(nameof(MinimizeToTray));
        OnPropertyChanged(nameof(AggregateAppSessions));
        OnPropertyChanged(nameof(CaptureMonitorAutoStart));
        OnPropertyChanged(nameof(DongleAutoSwitchEnabled));
        OnPropertyChanged(nameof(DongleAutoSwitchMenuHeader));
        // Phase 5: re-baseline presence after a config reload so a
        // stale state cannot fire a spurious switch edge.
        _donglePresent = null;
        _donglePendingPresent = null;
        OnPropertyChanged(nameof(IsAppVolumeVisible));
        OnPropertyChanged(nameof(AppVolumeToggleText));
        BuildMixDestinations();
        OnPropertyChanged(nameof(IsSendPanelVisible));
        OnPropertyChanged(nameof(SendPanelToggleText));
        OnPropertyChanged(nameof(SendPanelToggleTag));
        OnPropertyChanged(nameof(IsRecordPaneVisible));
        OnPropertyChanged(nameof(RecordPaneMenuHeader));
        foreach (var card in AllCards.Concat(RenderDevices).Concat(CaptureDevices).Distinct())
            card.IsHidden = IsHiddenKey(card.SlotId);
        foreach (var app in AppSessions)
            app.IsHidden = IsHiddenKey("app:" + app.GroupKey);
        EnsureDefaultDevicesVisible();
        RefreshVisibilitySettings(force: true);
        LoadCustomImages();
        ApplyCaptureDisplayName();
        NotifyStreamMixChanged(save: false);
        NotifyDiscordMixChanged(save: false);
        HotkeysReloadRequested?.Invoke(this, EventArgs.Empty);
        RefreshSnapshotAsync(forceRefreshAudio: true, forceRefreshSessions: true);
    }

    /// <summary>
    /// Runs device/session enumeration and local icon extraction strictly off the UI thread.
    /// Coalesces concurrent triggers so rapid notifications never pile up.
    /// </summary>
    private void RefreshSnapshotAsync(bool forceRefreshAudio, bool forceRefreshSessions)
    {
        if (_disposed) return;

        if (Interlocked.CompareExchange(ref _refreshInFlight, 1, 0) != 0)
        {
            if (forceRefreshAudio) Interlocked.Exchange(ref _refreshPendingForceAudio, 1);
            if (forceRefreshSessions) Interlocked.Exchange(ref _refreshPendingForceSessions, 1);
            Interlocked.Exchange(ref _refreshPending, 1);
            return;
        }

        Task.Run(() =>
        {
            var refreshWatch = Stopwatch.StartNew();
            try
            {
                if (forceRefreshAudio)
                    _audioService.Refresh();
                var devicesMs = refreshWatch.ElapsedMilliseconds;

                var devices = _audioService.GetDevices();
                var devicesSeq = Interlocked.Increment(ref _snapshotSeq);

                // Phase 2.25: apply the device list BEFORE the session
                // scan. A newly connected Bluetooth endpoint used to wait
                // for the full fresh session enumeration of every render
                // endpoint (plus icon/process resolution) before its card
                // appeared, even though the device snapshot was already
                // ready. Devices first, sessions right after.
                _dispatcher.BeginInvoke(() =>
                {
                    if (_disposed) return;
                    try
                    {
                        ApplyDevicesSnapshot(devices, devicesSeq);
                        RoutingVisualChanged?.Invoke(this, EventArgs.Empty);
                    }
                    catch (Exception ex)
                    {
                        _logger.Warn($"Device snapshot apply failed: {ex.GetType().Name}: {ex.Message}");
                    }
                }, DispatcherPriority.Normal);

                // Phase 5.22: capture the aggregation basis and scan
                // start BEFORE the scan. If a switch lands while the
                // scan runs, the apply side can tell this snapshot
                // belongs to the previous device / pre-switch moment
                // and drop it instead of flashing the old volumes.
                var basisEndpointId = _confirmedDefaultRenderEndpointId;
                var scanStartedUtc = DateTime.UtcNow;
                var rawSessions = _audioService.GetAppSessions(forceRefreshSessions);
                var sessionsSeq = Interlocked.Increment(ref _snapshotSeq);
                var sessionsMs = refreshWatch.ElapsedMilliseconds;
                var aggregated = BuildAggregatedSessions(rawSessions, basisEndpointId);
                if (refreshWatch.ElapsedMilliseconds > 200)
                    _logger.Info(
                        $"RefreshSnapshot slow: total={refreshWatch.ElapsedMilliseconds}ms " +
                        $"devices={devicesMs}ms sessionsDone={sessionsMs}ms " +
                        $"forceAudio={forceRefreshAudio} forceSessions={forceRefreshSessions}");

                // Phase 2.6.1: Normal, not Background. The 66ms meter tick
                // also queues at Background, so snapshot application (mixer
                // rows appearing) could be starved behind meter/layout work
                // and the mixer looked like it never showed up.
                _dispatcher.BeginInvoke(() =>
                {
                    if (_disposed) return;
                    // Phase 2.10: this callback runs outside the background
                    // try/catch, so an exception here was an unhandled
                    // Dispatcher crash repeated every poll. Log and surface
                    // once per distinct message instead of dying.
                    try
                    {
                        // Same devicesSeq as the early apply above:
                        // dropped as already-applied, so it can never
                        // overwrite a newer snapshot that landed
                        // during the session scan.
                        ApplyDevicesSnapshot(devices, devicesSeq);
                        ApplyAppSessionsSnapshot(aggregated, sessionsSeq,
                            basisEndpointId, scanStartedUtc);
                        RoutingVisualChanged?.Invoke(this, EventArgs.Empty);
                    }
                    catch (Exception ex)
                    {
                        _logger.Warn($"Snapshot apply failed: {ex.GetType().Name}: {ex.Message}");
                        if (!string.Equals(_lastApplyError, ex.Message, StringComparison.Ordinal))
                        {
                            _lastApplyError = ex.Message;
                            ReportError($"表示更新でエラーが発生しました（継続します）: {ex.Message}");
                        }
                    }
                }, DispatcherPriority.Normal);
            }
            catch (Exception ex)
            {
                _logger.Warn($"Background audio refresh failed: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _refreshInFlight, 0);
                if (Interlocked.Exchange(ref _refreshPending, 0) == 1)
                {
                    var nextForceAudio = Interlocked.Exchange(ref _refreshPendingForceAudio, 0) == 1;
                    var nextForceSessions = Interlocked.Exchange(ref _refreshPendingForceSessions, 0) == 1;
                    RefreshSnapshotAsync(nextForceAudio, nextForceSessions);
                }
            }
        });
    }

    private void SyncAllDevicesCollection(IReadOnlyList<AudioDeviceInfo> devices, bool force = false)
    {
        var signature = string.Join("|", devices.Select(d => $"{d.EndpointId}:{d.Status}:{(d.IsDefault ? 1 : 0)}:{(d.IsDefaultCommunications ? 1 : 0)}"));
        if (!force && signature == _lastDevicesSignature && AllDevices.Count > 0)
            return;

        _lastDevicesSignature = signature;
        AllDevices.Clear();
        foreach (var d in devices)
            AllDevices.Add(d);
    }

    private void ApplyDevicesSnapshot(IReadOnlyList<AudioDeviceInfo> devices, int seq = 0)
    {
        // Phase 5.22: stale-snapshot guard (see _snapshotSeq).
        if (seq == 0)
            seq = Interlocked.Increment(ref _snapshotSeq);
        if (seq <= _lastAppliedDevicesSeq)
            return;
        _lastAppliedDevicesSeq = seq;

        // Phase 5.24: device list lives in the settings window;
        // keep it synced (signature guard makes this cheap).
        SyncAllDevicesCollection(devices);

        var defaultRender = devices.FirstOrDefault(d => d.Direction == AudioDirection.Render && d.IsDefault);
        var defaultCapture = devices.FirstOrDefault(d => d.Direction == AudioDirection.Capture && d.IsDefault);

        // Phase 5.17: pending render switch clears only when a
        // snapshot confirms the target as default. A snapshot
        // enumerated before the switch (still showing the old
        // default) is stale: it must not flip IsDefault/confirmed
        // back to the old device.
        // Expire after 5s so a vanished target cannot freeze
        // external-change detection forever.
        if (_pendingRenderEndpointId != null &&
            (string.Equals(defaultRender?.EndpointId, _pendingRenderEndpointId,
                 StringComparison.OrdinalIgnoreCase) ||
             DateTime.UtcNow - _pendingRenderSinceUtc > TimeSpan.FromSeconds(5)))
        {
            _pendingRenderEndpointId = null;
        }
        if (_pendingCaptureEndpointId != null &&
            (string.Equals(defaultCapture?.EndpointId, _pendingCaptureEndpointId,
                 StringComparison.OrdinalIgnoreCase) ||
             DateTime.UtcNow - _pendingCaptureSinceUtc > TimeSpan.FromSeconds(5)))
        {
            _pendingCaptureEndpointId = null;
        }

        // Preserve optimistic render/capture default while COM switch is still in flight.
        if (_pendingRenderEndpointId == null)
        {
            DefaultRenderName = defaultRender?.FriendlyName ?? "未検出";

            var confirmedId = defaultRender?.EndpointId;
            if (!string.IsNullOrWhiteSpace(confirmedId) &&
                !string.Equals(_confirmedDefaultRenderEndpointId, confirmedId,
                    StringComparison.OrdinalIgnoreCase))
            {
                var previousConfirmedId = _confirmedDefaultRenderEndpointId;
                _confirmedDefaultRenderEndpointId = confirmedId;
                // Phase 5.22: external default change (Windows
                // settings / SoundSwitch / ...). Cached sessions
                // belong to the old device; drop them and re-scan
                // so app volumes follow the new device instead of
                // sticking on the old values.
                if (previousConfirmedId != null)
                {
                    _audioService.InvalidateSessionCache();
                    RefreshSnapshotAsync(forceRefreshAudio: false, forceRefreshSessions: true);
                }
            }
        }
        if (_pendingCaptureEndpointId == null)
        {
            DefaultCaptureName = defaultCapture?.FriendlyName ?? "未検出";
        }

        DefaultFormatSummary = defaultRender?.FormatDescription ?? "—";

        var activeCount = devices.Count(d => d.Status == AudioDeviceStatus.Active);
        EngineStatusText = $"デバイス {activeCount}台";

        foreach (var card in HardwareSlots)
        {
            var mapping = _config.Devices.FirstOrDefault(m =>
                string.Equals(m.SlotId, card.SlotId, StringComparison.OrdinalIgnoreCase));

            var matched = FindMatchingDevice(devices, mapping);
            if (mapping != null && card.SlotId != "capture")
            {
                card.DisplayName = mapping.DisplayName;
            }
            if (matched != null &&
                _config.DeviceNames.TryGetValue(matched.EndpointId, out var customName) &&
                !string.IsNullOrWhiteSpace(customName))
            {
                card.DisplayName = customName;
            }

            if (matched == null)
            {
                card.IsConnected = false;
                card.EndpointId = mapping?.EndpointId ?? string.Empty;
                if (_pendingRenderEndpointId == null && _pendingCaptureEndpointId == null)
                    card.IsDefault = false;
                card.IsDefaultComm = false;
                card.MeterLevel = 0;
                card.IsSignalActive = false;
                card.StatusReason = mapping?.EndpointId is { Length: > 0 }
                    ? "切断"
                    : "未検出";
                card.Subtitle = mapping?.Subtitle ?? "—";
                continue;
            }

            card.EndpointId = matched.EndpointId;

            var isRenderCard = card.SlotId is "edifier" or "fiio" or "inzone";
            var isCaptureCard = card.SlotId is "solocast" or "wireless" or "discord";
            if (!(isRenderCard && _pendingRenderEndpointId != null) &&
                !(isCaptureCard && _pendingCaptureEndpointId != null))
            {
                card.IsDefault = matched.IsDefault;
            }

            card.IsDefaultComm = matched.IsDefaultCommunications;
            card.SyncVolumeMuteFromSnapshot(Math.Round(matched.VolumeScalar * 100.0), matched.IsMuted);

            if (matched.Status == AudioDeviceStatus.Active)
            {
                card.IsConnected = true;
                card.StatusReason = string.Empty;
                var formatText = !string.IsNullOrWhiteSpace(mapping?.FormatNote)
                    ? mapping.FormatNote
                    : matched.FormatDescription;
                card.Subtitle = string.IsNullOrWhiteSpace(mapping?.Subtitle)
                    ? formatText
                    : $"{mapping.Subtitle} · {formatText}";
            }
            else
            {
                card.IsConnected = false;
                card.MeterLevel = 0;
                card.IsSignalActive = false;
                card.StatusReason = matched.Status switch
                {
                    AudioDeviceStatus.Disabled => "無効",
                    AudioDeviceStatus.Unplugged => "未接続",
                    AudioDeviceStatus.NotPresent => "取り外し済み",
                    _ => "利用不可"
                };
                card.Subtitle = mapping?.Subtitle ?? matched.FormatDescription;
            }
        }

        SyncRenderDevices(devices);
        SyncCaptureDevices(devices);
        RefreshAppOutputOptions(devices);
        RefreshWiringSourceLabels();
        RefreshSendDestinationGuide(devices);
        EnsureDefaultDevicesVisible();
        RefreshVisibilitySettings();
        ApplyCaptureDisplayName();
        RefreshCardStates();
        // Phase 5: after the cards exist, so an auto-switch can reuse
        // the optimistic card path.
        UpdateDongleAutoSwitch(devices);
    }

    private static readonly string[] VirtualRenderTokens =
        ["Voicemeeter", "CABLE Input", "CABLE In", "Steam Streaming"];

    private static string CleanDeviceName(string friendlyName)
    {
        // "スピーカー (EDIFIER M60)" -> "EDIFIER M60", "ヘッドホン (OpenDots 2)" -> "OpenDots 2"
        var open = friendlyName.IndexOf('(');
        if (open > 0 && friendlyName.EndsWith(')'))
        {
            var inner = friendlyName[(open + 1)..^1].Trim();
            // Strip enumeration prefixes like "2- " / "3- ".
            var dash = inner.IndexOf("- ", StringComparison.Ordinal);
            if (dash is > 0 and <= 2)
                inner = inner[(dash + 2)..].Trim();
            if (inner.Length > 0) return inner;
        }
        return friendlyName;
    }

    /// <summary>Phase 2.6: enumerate active render endpoints (incl. Bluetooth)
    /// as selectable cards. Known slots keep their card/colour/custom image;
    /// other endpoints get a dynamic card. Virtual endpoints are excluded.</summary>
    private void SyncRenderDevices(IReadOnlyList<AudioDeviceInfo> devices)
    {
        var knownByEndpoint = new Dictionary<string, DeviceCardViewModel>(StringComparer.OrdinalIgnoreCase);
        foreach (var known in new[] { Edifier, Fiio, Inzone })
        {
            if (!string.IsNullOrWhiteSpace(known.EndpointId))
                knownByEndpoint[known.EndpointId] = known;
        }

        var active = devices
            .Where(d => d.Direction == AudioDirection.Render &&
                        d.Status == AudioDeviceStatus.Active &&
                        !VirtualRenderTokens.Any(t =>
                            d.FriendlyName.Contains(t, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        var palette = new[] { "#4ADE80", "#38BDF8", "#F472B6", "#FBBF24", "#A78BFA", "#FB923C" };
        var desired = new List<DeviceCardViewModel>();

        foreach (var device in active)
        {
            DeviceCardViewModel card;
            if (knownByEndpoint.TryGetValue(device.EndpointId, out var known))
            {
                card = known;
            }
            else if (_dynamicRenderCards.TryGetValue(device.EndpointId, out var existing))
            {
                card = existing;
            }
            else
            {
                card = new DeviceCardViewModel
                {
                    SlotId = "render:" + device.EndpointId,
                    AccentHex = palette[_dynamicRenderCards.Count % palette.Length]
                };
                WireCardCallbacks(card);
                _dynamicRenderCards[device.EndpointId] = card;
            }

            card.EndpointId = device.EndpointId;
            card.IsConnected = true;
            card.StatusReason = string.Empty;
            if (_pendingRenderEndpointId == null)
                card.IsDefault = device.IsDefault;
            card.IsDefaultComm = device.IsDefaultCommunications;
            card.SyncVolumeMuteFromSnapshot(Math.Round(device.VolumeScalar * 100.0), device.IsMuted);

            if (_config.DeviceNames.TryGetValue(device.EndpointId, out var custom) &&
                !string.IsNullOrWhiteSpace(custom))
            {
                card.DisplayName = custom;
            }
            else if (!knownByEndpoint.ContainsKey(device.EndpointId))
            {
                card.DisplayName = CleanDeviceName(device.FriendlyName);
            }

            if (!knownByEndpoint.ContainsKey(device.EndpointId))
            {
                card.Subtitle = device.FriendlyName.Contains("Hands-Free", StringComparison.OrdinalIgnoreCase)
                    ? $"通話用 · {device.FormatDescription}"
                    : device.FormatDescription;
            }
            desired.Add(card);
        }

        // Phase 2.7: user drag order first; unknown devices keep the old
        // stable order (known slots, then by name) after the ordered ones.
        var knownOrder = new[] { Edifier, Fiio, Inzone };
        desired = desired
            .Distinct()
            .OrderBy(c => OrderIndex(_config.RenderDeviceOrder, c.EndpointId, c.SlotId))
            .ThenBy(c => Array.IndexOf(knownOrder, c) is var i && i >= 0 ? i : 100)
            .ThenBy(c => c.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        for (var i = RenderDevices.Count - 1; i >= 0; i--)
        {
            if (!desired.Contains(RenderDevices[i]))
                RenderDevices.RemoveAt(i);
        }
        for (var i = 0; i < desired.Count; i++)
        {
            var current = RenderDevices.IndexOf(desired[i]);
            if (current < 0)
                RenderDevices.Insert(i, desired[i]);
            else if (current != i)
                RenderDevices.Move(current, i);
        }

        var stale = _dynamicRenderCards.Keys
            .Where(id => active.All(d => !string.Equals(d.EndpointId, id, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        foreach (var id in stale)
            _dynamicRenderCards.Remove(id);
    }

    private static readonly string[] VirtualCaptureTokens =
        ["Voicemeeter", "CABLE Output", "Steam Streaming", "NVIDIA Broadcast"];

    /// <summary>Phase 2.12: enumerate capture endpoints as microphone
    /// columns, mirroring SyncRenderDevices. SoloCast / Wireless are always
    /// shown (even while disconnected, so both mics are visible); other
    /// active capture endpoints get a dynamic column. Virtual endpoints
    /// (Voicemeeter Out, CABLE Output, ...) and the capture board (shown on
    /// the listen tab) are excluded.</summary>
    private void SyncCaptureDevices(IReadOnlyList<AudioDeviceInfo> devices)
    {
        var knownByEndpoint = new Dictionary<string, DeviceCardViewModel>(StringComparer.OrdinalIgnoreCase);
        foreach (var known in new[] { SoloCast, Wireless })
        {
            if (!string.IsNullOrWhiteSpace(known.EndpointId))
                knownByEndpoint[known.EndpointId] = known;
        }

        var active = devices
            .Where(d => d.Direction == AudioDirection.Capture &&
                        d.Status == AudioDeviceStatus.Active &&
                        !VirtualCaptureTokens.Any(t =>
                            d.FriendlyName.Contains(t, StringComparison.OrdinalIgnoreCase)) &&
                        !string.Equals(d.EndpointId, Capture.EndpointId, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(d.EndpointId, Discord.EndpointId, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var palette = new[] { "#A78BFA", "#F472B6", "#38BDF8", "#FBBF24", "#4ADE80", "#FB923C" };
        var desired = new List<DeviceCardViewModel> { SoloCast, Wireless };

        foreach (var device in active)
        {
            DeviceCardViewModel card;
            if (knownByEndpoint.TryGetValue(device.EndpointId, out var known))
            {
                card = known;
            }
            else if (_dynamicCaptureCards.TryGetValue(device.EndpointId, out var existing))
            {
                card = existing;
            }
            else
            {
                card = new DeviceCardViewModel
                {
                    SlotId = "capture:" + device.EndpointId,
                    AccentHex = palette[_dynamicCaptureCards.Count % palette.Length],
                    IsMicrophone = true
                };
                WireCardCallbacks(card);
                _dynamicCaptureCards[device.EndpointId] = card;
            }

            if (!knownByEndpoint.ContainsKey(device.EndpointId))
            {
                card.EndpointId = device.EndpointId;
                card.IsConnected = true;
                card.StatusReason = string.Empty;
                if (_pendingCaptureEndpointId == null)
                    card.IsDefault = device.IsDefault;
                card.IsDefaultComm = device.IsDefaultCommunications;
                card.SyncVolumeMuteFromSnapshot(Math.Round(device.VolumeScalar * 100.0), device.IsMuted);
                card.DisplayName =
                    _config.DeviceNames.TryGetValue(device.EndpointId, out var custom) &&
                    !string.IsNullOrWhiteSpace(custom)
                        ? custom
                        : CleanDeviceName(device.FriendlyName);
                card.Subtitle = device.FriendlyName.Contains("Hands-Free", StringComparison.OrdinalIgnoreCase)
                    ? $"通話用 · {device.FormatDescription}"
                    : device.FormatDescription;
            }
            desired.Add(card);
        }

        var knownOrder = new[] { SoloCast, Wireless };
        desired = desired
            .Distinct()
            .OrderBy(c => OrderIndex(_config.SendMixerOrder, MixerChannelKey(c), c.EndpointId, c.SlotId))
            .ThenBy(c => Array.IndexOf(knownOrder, c) is var i && i >= 0 ? i : 100)
            .ThenBy(c => c.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        for (var i = CaptureDevices.Count - 1; i >= 0; i--)
        {
            if (!desired.Contains(CaptureDevices[i]))
                CaptureDevices.RemoveAt(i);
        }
        for (var i = 0; i < desired.Count; i++)
        {
            var current = CaptureDevices.IndexOf(desired[i]);
            if (current < 0)
                CaptureDevices.Insert(i, desired[i]);
            else if (current != i)
                CaptureDevices.Move(current, i);
        }

        var stale = _dynamicCaptureCards.Keys
            .Where(id => active.All(d => !string.Equals(d.EndpointId, id, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        foreach (var id in stale)
            _dynamicCaptureCards.Remove(id);
    }

    private static AudioDeviceInfo? FindMatchingDevice(IReadOnlyList<AudioDeviceInfo> devices, DeviceSlotMapping? mapping)
    {
        if (mapping == null) return null;

        // 1) Endpoint ID takes strict priority (spec requirement).
        if (!string.IsNullOrWhiteSpace(mapping.EndpointId))
        {
            var byId = devices.FirstOrDefault(d =>
                string.Equals(d.EndpointId, mapping.EndpointId, StringComparison.OrdinalIgnoreCase));
            if (byId != null) return byId;
        }

        // 2) Fallback: substring match on FriendlyName (prefer Active).
        if (mapping.NameContains.Count > 0)
        {
            return devices
                .Where(d => mapping.NameContains.Any(token =>
                    !string.IsNullOrWhiteSpace(token) &&
                    d.FriendlyName.Contains(token, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(d => d.Status == AudioDeviceStatus.Active)
                .ThenByDescending(d => d.IsDefault)
                .FirstOrDefault();
        }

        return null;
    }

    /// <summary>Capture-board card label: a user-renamed name wins,
    /// then a customised device-mapping name, else the generic
    /// 「キャプチャーボード」. (Was part of the removed profile state.)</summary>
    private void ApplyCaptureDisplayName()
    {
        if (string.IsNullOrWhiteSpace(Capture.EndpointId) ||
            !_config.DeviceNames.ContainsKey(Capture.EndpointId))
        {
            var captureMapping = _config.Devices.FirstOrDefault(m =>
                string.Equals(m.SlotId, "capture", StringComparison.OrdinalIgnoreCase));
            Capture.DisplayName =
                captureMapping != null &&
                !string.IsNullOrWhiteSpace(captureMapping.DisplayName)
                    ? captureMapping.DisplayName
                    : "キャプチャーボード";
        }
    }

    private void OnMeterTimerTick(object? sender, EventArgs e)
    {
        if (_disposed) return;

        // Phase 4: signal dot / status text follow the capture peak.
        if (_captureMonitorOn)
            RefreshCaptureMonitorStatus();

        // Refresh app sessions off UI thread using cached interval (~1000ms default).
        _sessionPollTick++;
        var shouldPollSessions = _sessionPollTick >= _sessionPollIntervalTicks;
        if (shouldPollSessions)
        {
            _sessionPollTick = 0;
            RefreshSnapshotAsync(forceRefreshAudio: false, forceRefreshSessions: false);
        }

        // Read hardware peak meters off the UI thread so COM latency never stalls interaction.
        if (Interlocked.CompareExchange(ref _meterPollInFlight, 1, 0) != 0)
            return;

        Task.Run(() =>
        {
            try
            {
                var peaks = _audioService.ReadDevicePeaks();
                _dispatcher.BeginInvoke(() =>
                {
                    if (_disposed) return;
                    ApplyMeterPeaks(peaks);
                }, DispatcherPriority.Background);
            }
            catch
            {
                // Keep background meter polling resilient.
            }
            finally
            {
                Interlocked.Exchange(ref _meterPollInFlight, 0);
            }
        });
    }

    /// <summary>
    /// Phase 2.3: mark which cards are on the live route. Those stay bright
    /// and expanded; everything else dims and folds to one row.
    /// Returns true when any card state flipped (wires/ports may have moved).
    /// </summary>
    private bool RefreshCardStates()
    {
        var now = DateTime.UtcNow;
        bool Recent(DeviceCardViewModel c) =>
            c.IsSignalActive || (now - c.LastSignalActiveUtc) < TimeSpan.FromSeconds(5);

        var changed = false;
        void Set(DeviceCardViewModel card, bool value)
        {
            if (card.IsCurrentPath != value)
            {
                card.IsCurrentPath = value;
                changed = true;
            }
        }

        foreach (var render in RenderDevices)
            Set(render, render.IsDefault);
        SelectedRenderDevice = RenderDevices.FirstOrDefault(c => c.IsDefault)
                               ?? SelectedRenderDevice;
        // Phase 5.31: mic shared volume bar follows the default mic the
        // same way (keeps the last mic while the default is a virtual
        // endpoint such as Voicemeeter Out B1, which has no chip).
        SelectedCaptureDevice = CaptureDevices.FirstOrDefault(c => c.IsDefault)
                                ?? SelectedCaptureDevice;
        Set(Discord, Discord.IsDefaultComm || Recent(Discord));
        Set(SoloCast, Recent(SoloCast) || SoloCast.IsDefault);
        Set(Wireless, Recent(Wireless) || Wireless.IsDefault);
        foreach (var mic in CaptureDevices)
            Set(mic, Recent(mic) || mic.IsDefault);
        Set(Capture, Recent(Capture));
        Set(PcApps, Recent(PcApps));

        RefreshCurrentPlace();
        return changed;
    }

    private void RefreshCurrentPlace()
    {
        var listening = RenderDevices.FirstOrDefault(c => c.IsDefault)?.DisplayName
            ?? DefaultRenderName;
        OutputNowText = $"出力: {listening}";

        var activeMics = new List<string>();
        if (SoloCast.IsSignalActive) activeMics.Add("SoloCast");
        if (Wireless.IsSignalActive) activeMics.Add("Wireless");
        foreach (var mic in CaptureDevices.Where(c =>
                     c.IsSignalActive && c != SoloCast && c != Wireless))
            activeMics.Add(mic.DisplayName);
        // Show the actual microphone in use, never the raw virtual endpoint
        // name (e.g. Voicemeeter Out B1). Signal first, then the default mic
        // slot, then whichever mics are connected (they feed B1 via Voicemeeter).
        string micName;
        if (activeMics.Count > 0)
            micName = string.Join(" + ", activeMics);
        else if (SoloCast.IsDefault)
            micName = "SoloCast";
        else if (Wireless.IsDefault)
            micName = "Wireless";
        else if (CaptureDevices.FirstOrDefault(c => c.IsDefault) is { } defaultMic)
            micName = defaultMic.DisplayName;
        else
        {
            var connected = new List<string>();
            if (SoloCast.IsConnected) connected.Add("SoloCast");
            if (Wireless.IsConnected) connected.Add("Wireless");
            micName = connected.Count > 0 ? string.Join(" / ", connected) : "—";
        }
        InputNowText = $"入力: {micName}";
    }

    private bool IsHardwareSlot(DeviceCardViewModel card)
    {
        foreach (var slot in HardwareSlots)
            if (ReferenceEquals(slot, card))
                return true;
        return false;
    }

    private void ApplyMeterPeaks(IReadOnlyDictionary<string, float> peaks)
    {
        var threshold = _config.SignalActiveThreshold;
        var offThreshold = threshold * 0.6;
        var visualDirty = false;

        // Allocation-free equivalent of
        // HardwareSlots.Concat(RenderDevices).Concat(CaptureDevices).Distinct()
        // (this runs every meter tick, ~15x/s): dynamic collections can
        // contain the fixed slot cards, so skip reference duplicates.
        void ApplyCard(DeviceCardViewModel card)
        {
            double rawPeak = 0;
            if (card.IsConnected && !string.IsNullOrEmpty(card.EndpointId) &&
                peaks.TryGetValue(card.EndpointId, out var p))
            {
                rawPeak = p;
            }

            // Smooth fall, instant attack on the raw peak; display is
            // dB-scaled so normal levels swing visibly (Phase 2.6).
            var next = rawPeak > card.RawPeak ? rawPeak : (card.RawPeak * 0.68 + rawPeak * 0.32);
            if (next < 0.002) next = 0;
            card.RawPeak = next;
            card.MeterLevel = ScalePeak(next);

            // Hysteresis prevents rapid wire redraw flicker near the threshold.
            var active = card.IsConnected && (card.IsSignalActive ? next >= offThreshold : next >= threshold);
            if (active)
                card.LastSignalActiveUtc = DateTime.UtcNow;
            if (active != card.IsSignalActive)
            {
                card.IsSignalActive = active;
                visualDirty = true;
            }
        }

        foreach (var card in HardwareSlots)
            ApplyCard(card);
        foreach (var card in RenderDevices)
            if (!IsHardwareSlot(card))
                ApplyCard(card);
        foreach (var card in CaptureDevices)
            if (!IsHardwareSlot(card))
                ApplyCard(card);

        // Aggregate PC Apps peak from active render sessions.
        var maxSessionPeak = AppSessions.Count > 0 ? AppSessions.Max(s => s.PeakLevel) : 0;
        var pcNext = maxSessionPeak > PcApps.MeterLevel ? maxSessionPeak : (PcApps.MeterLevel * 0.68 + maxSessionPeak * 0.32);
        if (pcNext < 0.01) pcNext = 0;
        PcApps.MeterLevel = pcNext;
        PcApps.IsConnected = true;
        var pcActive = PcApps.IsSignalActive
            ? pcNext >= ScalePeak(offThreshold)
            : pcNext >= ScalePeak(threshold);
        if (pcActive)
            PcApps.LastSignalActiveUtc = DateTime.UtcNow;
        if (pcActive != PcApps.IsSignalActive)
        {
            PcApps.IsSignalActive = pcActive;
            visualDirty = true;
        }

        if (RefreshCardStates())
            visualDirty = true;

        if (visualDirty)
        {
            RoutingVisualChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private List<AggregatedAppSessionSnapshot> BuildAggregatedSessions(IReadOnlyList<AudioSessionInfo> rawSessions, string? basisEndpointId)
    {
        if (!AggregateAppSessions)
        {
            // Phase 2.6: one row per session (e.g. Chrome splits sessions per
            // tab; tab titles are not exposed by WASAPI, so rows are numbered).
            // Phase 2.10 crash fix: sessions sharing one SessionId
            // (duplicate WASAPI identifier, e.g. Discord) must merge into
            // a single row. Two rows with the same GroupKey crashed the
            // next snapshot apply in ToDictionary.
            var merged = rawSessions
                .GroupBy(s => s.SessionId ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .Select(g =>
                {
                    var ordered = g.OrderByDescending(x => x.IsActive)
                                   .ThenByDescending(x => x.PeakLevel)
                                   .ToList();
                    var primary = ordered[0];
                    return new AudioSessionInfo
                    {
                        SessionId = primary.SessionId,
                        GroupKey = primary.GroupKey,
                        ProcessId = primary.ProcessId,
                        ProcessName = primary.ProcessName,
                        DisplayName = primary.DisplayName ?? string.Empty,
                        ExecutablePath = ordered.Select(x => x.ExecutablePath)
                                                .FirstOrDefault(p => !string.IsNullOrWhiteSpace(p)),
                        DeviceId = primary.DeviceId,
                        DeviceName = primary.DeviceName,
                        VolumeScalar = primary.VolumeScalar,
                        IsMuted = ordered.All(x => x.IsMuted),
                        PeakLevel = ordered.Max(x => x.PeakLevel),
                        IsActive = ordered.Any(x => x.IsActive)
                    };
                })
                .ToList();
            var totals = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in merged)
                totals[s.DisplayName] = totals.TryGetValue(s.DisplayName, out var c) ? c + 1 : 1;
            var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            return merged
                .Select(s =>
                {
                    seen.TryGetValue(s.DisplayName, out var n);
                    seen[s.DisplayName] = n + 1;
                    var suffix = totals[s.DisplayName] > 1
                        ? $" #{n + 1}"
                        : string.Empty;
                    var isSystem = s.ProcessId == 0;
                    return new AggregatedAppSessionSnapshot(
                        GroupKey: s.SessionId,
                        DisplayName: s.DisplayName,
                        // Phase 2.16: stable app key (same as the
                        // aggregated group key) so a rename applies in
                        // both display modes and survives restarts.
                        RenameKey: string.IsNullOrEmpty(s.GroupKey)
                            ? s.DisplayName.Trim().ToLowerInvariant()
                            : s.GroupKey,
                        NameSuffix: suffix,
                        SessionIds: [s.SessionId],
                        VolumePercent: Math.Round(s.VolumeScalar * 100.0),
                        IsMuted: s.IsMuted,
                        PeakLevel: ScalePeak(s.PeakLevel),
                        IsActive: s.IsActive,
                        Icon: _iconService.GetIcon(s.ExecutablePath, isSystemSounds: isSystem),
                        DetailText: ShortDeviceName(s.DeviceName),
                        ProcessIds: [s.ProcessId],
                        ExecutablePath: s.ExecutablePath,
                        ActualDeviceName: s.DeviceName);
                })
                .OrderByDescending(g => g.IsActive)
                .ThenByDescending(g => g.PeakLevel)
                .ThenBy(g => g.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }

        // Aggregate duplicate sessions (e.g., System Sounds across multiple endpoints or multi-process apps).
        return rawSessions
            .GroupBy(s => string.IsNullOrEmpty(s.GroupKey) ? s.DisplayName.Trim().ToLowerInvariant() : s.GroupKey,
                     StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var ordered = g.OrderByDescending(x => x.IsActive)
                               .ThenByDescending(x => x.PeakLevel)
                               .ToList();
                var primary = ordered[0];
                var exePath = ordered.Select(x => x.ExecutablePath)
                                     .FirstOrDefault(p => !string.IsNullOrWhiteSpace(p));
                var isSystem = primary.ProcessId == 0 ||
                               string.Equals(g.Key, "system_sounds", StringComparison.OrdinalIgnoreCase);
                var icon = _iconService.GetIcon(exePath, isSystemSounds: isSystem);

                // Phase 5.21: Windows keeps per-device app volume.
                // Display/operate ONLY the sessions on the current
                // default render endpoint. Averaging across endpoints
                // showed a value that exists nowhere, and writing to
                // every endpoint's session overwrote each device's
                // remembered volume with the same value.
                var basis = ordered
                    .Where(x => string.Equals(x.DeviceId, basisEndpointId,
                        StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (basis.Count == 0)
                {
                    // App routed elsewhere (e.g. VAIO/AUX) or default
                    // not confirmed yet: use the primary session's
                    // endpoint only, never all endpoints.
                    basis = ordered
                        .Where(x => string.Equals(x.DeviceId, primary.DeviceId,
                            StringComparison.OrdinalIgnoreCase))
                        .ToList();
                }
                var basisPrimary = basis[0];

                return new AggregatedAppSessionSnapshot(
                    GroupKey: g.Key,
                    DisplayName: primary.DisplayName,
                    RenameKey: g.Key,
                    SessionIds: basis.Select(x => x.SessionId).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                    VolumePercent: Math.Round(basis.Average(x => x.VolumeScalar) * 100.0),
                    IsMuted: basis.All(x => x.IsMuted),
                    PeakLevel: ScalePeak(ordered.Max(x => x.PeakLevel)),
                    IsActive: ordered.Any(x => x.IsActive),
                    Icon: icon,
                    DetailText: ShortDeviceName(basisPrimary.DeviceName),
                    ProcessIds: ordered.Select(x => x.ProcessId)
                        .Distinct().ToList(),
                    ExecutablePath: exePath,
                    ActualDeviceName: basisPrimary.DeviceName);
            })
            .OrderByDescending(g => g.IsActive)
            .ThenByDescending(g => g.PeakLevel)
            .ThenBy(g => g.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private void ApplyAppSessionsSnapshot(
        IReadOnlyList<AggregatedAppSessionSnapshot> groups,
        int seq,
        string? basisEndpointId,
        DateTime scanStartedUtc)
    {
        // Phase 5.22: drop stale session snapshots instead of
        // flashing the previous device's volumes / write targets.
        if (seq <= _lastAppliedSessionsSeq)
            return;
        _lastAppliedSessionsSeq = seq;

        var confirmedId = _confirmedDefaultRenderEndpointId;
        var staleBasis = basisEndpointId != null && confirmedId != null &&
            !string.Equals(basisEndpointId, confirmedId, StringComparison.OrdinalIgnoreCase);
        var preSwitchScan = _pendingRenderEndpointId != null &&
            scanStartedUtc < _pendingRenderSinceUtc;
        if (staleBasis || preSwitchScan)
        {
            _logger.Info(
                $"Stale session snapshot dropped (staleBasis={staleBasis} " +
                $"preSwitchScan={preSwitchScan}); re-scanning.");
            RefreshSnapshotAsync(forceRefreshAudio: false, forceRefreshSessions: true);
            return;
        }

        if (groups.Count > 0)
        {
            _hasSeenSessions = true;
            _startupEmptySnapshots = 0;
            IsSessionsLoading = false;
        }
        else if (!_hasSeenSessions)
        {
            // Phase 2.8: no sessions seen yet (startup). A transient empty
            // first enumeration must not flip the label to "ありません";
            // keep "読み込み中…" and retry in 300ms. Only after 8 empty
            // snapshots accept that there are really no app sessions.
            // Phase 2.9: raised 8 -> 20 (~6s) together with the fresh
            // session enumeration in CoreAudioService; the 1s poll keeps
            // running afterwards either way and will populate the mixer
            // as soon as a scan returns sessions.
            _startupEmptySnapshots++;
            if (_startupEmptySnapshots < 20)
            {
                _logger.Info(
                    $"Startup empty session snapshot #{_startupEmptySnapshots}; still loading, retrying.");
                ScheduleSessionRetry();
                return;
            }
            IsSessionsLoading = false;
            SessionStatusText = "アプリ 0件";
        }
        else
        {
            IsSessionsLoading = false;
        }

        // Phase 2.6.1: a transient empty enumeration (sessions Expired /
        // not yet recreated during a default-device switch or device
        // re-enumeration) must not wipe the whole mixer. Keep the current
        // rows through two consecutive empty snapshots (~2s of polling);
        // only a third confirms the sessions are really gone.
        if (groups.Count == 0 && AppSessions.Count > 0)
        {
            _consecutiveEmptySnapshots++;
            if (_consecutiveEmptySnapshots <= 2)
            {
                _logger.Info(
                    $"Empty session snapshot #{_consecutiveEmptySnapshots}; keeping {AppSessions.Count} mixer rows.");
                return;
            }
        }
        else
        {
            _consecutiveEmptySnapshots = 0;
        }

        // Phase 2.10 crash fix: never ToDictionary over possibly-duplicated
        // keys. Existing rows and incoming groups are both first-wins by
        // GroupKey; surplus duplicate rows are pruned instead of throwing
        // "An item with the same key has already been added" every poll.
        var dedupedGroups = new List<AggregatedAppSessionSnapshot>(groups.Count);
        var seenGroupKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var g in groups)
        {
            if (seenGroupKeys.Add(g.GroupKey ?? string.Empty))
                dedupedGroups.Add(g);
            else
                _logger.Warn($"Duplicate mixer group key ignored: {g.GroupKey}");
        }

        var existingByKey = new Dictionary<string, AppSessionItemViewModel>(
            StringComparer.OrdinalIgnoreCase);
        for (var i = AppSessions.Count - 1; i >= 0; i--)
        {
            var key = AppSessions[i].GroupKey ?? string.Empty;
            if (!seenGroupKeys.Contains(key) || existingByKey.ContainsKey(key))
                AppSessions.RemoveAt(i);
            else
                existingByKey[key] = AppSessions[i];
        }

        foreach (var g in dedupedGroups)
        {
            if (existingByKey.TryGetValue(g.GroupKey ?? string.Empty, out var existing))
            {
                existing.DetailText = g.DetailText;
                existing.RenameKey = g.RenameKey;
                existing.DefaultDisplayName = g.DisplayName;
                existing.NameSuffix = g.NameSuffix;
                existing.ApplyCustomName(LookupAppName(g.RenameKey));
                existing.ProcessIds = g.ProcessIds ?? new();
                existing.ExecutablePath = g.ExecutablePath;
                existing.ActualDeviceName = g.ActualDeviceName;
                SyncAppOutputSelection(existing);
                // Windows session values as-is (Phase 5.20: no
                // per-device memory layered on top).
                existing.SyncFromCoreAudio(g.VolumePercent, g.IsMuted, g.PeakLevel, g.IsActive, g.SessionIds, g.Icon);
            }
            else
            {
                var item = new AppSessionItemViewModel(OnSessionVolumeChanged, OnSessionMuteToggled)
                {
                    GroupKey = g.GroupKey ?? string.Empty,
                    RenameKey = g.RenameKey,
                    DefaultDisplayName = g.DisplayName,
                    NameSuffix = g.NameSuffix,
                    DetailText = g.DetailText
                };
                item.ApplyCustomName(LookupAppName(g.RenameKey));
                item.ProcessIds = g.ProcessIds ?? new();
                item.ExecutablePath = g.ExecutablePath;
                item.ActualDeviceName = g.ActualDeviceName;
                item.HideCallback = HideApp;
                item.RenameCallback = OnAppRenamed;
                item.OutputChangedCallback = OnAppOutputChanged;
                SyncAppOutputSelection(item);
                item.IsHidden = IsHiddenKey("app:" + g.GroupKey);
                item.SyncFromCoreAudio(g.VolumePercent, g.IsMuted, g.PeakLevel, g.IsActive, g.SessionIds, g.Icon);
                AppSessions.Add(item);
                existingByKey[g.GroupKey ?? string.Empty] = item;
            }
        }

        ReapplyConfiguredAppOutputs();
        RefreshWiringSourceLabels();
        SyncMixerChannelCollections();
        RefreshVisibilitySettings();
        var totalSessions = AppSessions.Sum(x => x.SessionCount);
        SessionStatusText = $"アプリ {totalSessions}件";
    }

    /// <summary>Phase 2.8: quick one-shot session re-enumeration while the
    /// startup snapshot is still empty (instead of waiting for the 1s poll).</summary>
    private void ScheduleSessionRetry()
    {
        if (_disposed) return;
        _sessionRetryTimer ??= new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(300)
        };
        _sessionRetryTimer.Stop();
        _sessionRetryTimer.Tick -= OnSessionRetryTick;
        _sessionRetryTimer.Tick += OnSessionRetryTick;
        _sessionRetryTimer.Start();
    }

    private void OnSessionRetryTick(object? sender, EventArgs e)
    {
        _sessionRetryTimer?.Stop();
        if (_disposed || _hasSeenSessions) return;
        RefreshSnapshotAsync(forceRefreshAudio: false, forceRefreshSessions: true);
    }

    // ---- Phase 2.7 drag reorder -------------------------------------------

    private static int OrderIndex(List<string> order, params string[] keys)
    {
        for (var i = 0; i < order.Count; i++)
        {
            if (keys.Any(k => string.Equals(order[i], k, StringComparison.OrdinalIgnoreCase)))
                return i;
        }
        return int.MaxValue;
    }

    private static string MixerChannelKey(object item) => item switch
    {
        DeviceCardViewModel card => "device:" + card.SlotId,
        AppSessionItemViewModel app => "app:" + app.GroupKey,
        _ => string.Empty
    };

    private static void MoveInCollection<T>(ObservableCollection<T> collection, T item, int targetIndex)
    {
        var current = collection.IndexOf(item);
        if (current < 0) return;
        targetIndex = Math.Clamp(targetIndex, 0, collection.Count - 1);
        if (current != targetIndex)
            collection.Move(current, targetIndex);
    }

    /// <summary>Drag-reorder a listening-device card; order persists by Endpoint ID.</summary>
    public void MoveRenderDevice(DeviceCardViewModel card, int targetIndex)
    {
        MoveInCollection(RenderDevices, card, targetIndex);
        _config.RenderDeviceOrder = RenderDevices
            .Select(c => string.IsNullOrWhiteSpace(c.EndpointId) ? c.SlotId : c.EndpointId)
            .ToList();
        SaveConfigAsync();
    }

    /// <summary>Drag-reorder a listen-tab mixer column (capture / app session).</summary>
    public void MoveListenMixerChannel(object item, int targetIndex)
    {
        MoveInCollection(ListenMixerChannels, item, targetIndex);
        _config.ListenMixerOrder = ListenMixerChannels.Select(MixerChannelKey).ToList();
        SaveConfigAsync();
    }

    /// <summary>Drag-reorder a send-tab microphone column.</summary>
    public void MoveCaptureDevice(DeviceCardViewModel card, int targetIndex)
    {
        MoveInCollection(CaptureDevices, card, targetIndex);
        _config.SendMixerOrder = CaptureDevices.Select(MixerChannelKey).ToList();
        SaveConfigAsync();
    }

    private static void SyncCollection(ObservableCollection<object> target, List<object> desired)
    {
        for (var i = target.Count - 1; i >= 0; i--)
        {
            if (!desired.Contains(target[i]))
                target.RemoveAt(i);
        }
        for (var i = 0; i < desired.Count; i++)
        {
            var current = target.IndexOf(desired[i]);
            if (current < 0)
                target.Insert(i, desired[i]);
            else if (current != i)
                target.Move(current, i);
        }
    }

    /// <summary>Rebuild the unified column collections in user order
    /// (diff-sync so in-progress fader drags are not disturbed).</summary>
    private void SyncMixerChannelCollections()
    {
        var listen = new List<object> { Capture };
        listen.AddRange(AppSessions);
        listen = listen
            .OrderBy(item => OrderIndex(_config.ListenMixerOrder, MixerChannelKey(item)))
            .ToList();
        SyncCollection(ListenMixerChannels, listen);

        // Phase 2.12: microphone columns are synced from the device
        // snapshot (SyncCaptureDevices); seed the two known mics so both
        // are visible from the first frame.
        if (CaptureDevices.Count == 0)
        {
            CaptureDevices.Add(SoloCast);
            CaptureDevices.Add(Wireless);
        }
    }

    private void OpenConfigFolder()
    {
        try
        {
            Directory.CreateDirectory(_configService.ConfigDirectory);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = _configService.ConfigDirectory,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            _logger.Warn($"Failed to open config folder: {ex.Message}");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // Flush the debounced config save so a change just before
        // closing is not lost with the 400ms debounce timer.
        _configSaveDebounceTimer?.Stop();
        try { _configService.Save(_config); }
        catch (Exception ex)
        {
            _logger.Warn($"Final config save failed: {ex.Message}");
        }
        _meterTimer.Stop();
        _updateCheckTimer?.Stop();
        _sessionRetryTimer?.Stop();
        _audioService.DevicesChanged -= OnDevicesChanged;
        _captureMonitor?.Dispose();
        _inzoneHid.Changed -= OnInzoneHidChanged;
        _inzoneHid.Dispose();
        _voicemeeter.Dispose();
        _audioService.Dispose();
    }
}
