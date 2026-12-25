namespace SoundRoute.Models;

/// <summary>
/// Local configuration stored under %APPDATA%\SoundRoute\config.json.
/// Device matching prioritizes EndpointId; NameContains is used only as a fallback
/// when EndpointId has not yet been filled in by the user.
/// </summary>
public sealed class RoutingConfig
{
    /// <summary>Phase 5.20: profiles removed. Kept only so older
    /// config.json files still load; never read or written by logic.</summary>
    public string ActiveProfile { get; set; } = string.Empty;
    public int PollingIntervalMs { get; set; } = 66;
    public int SessionRefreshIntervalMs { get; set; } = 1000;
    public double SignalActiveThreshold { get; set; } = 0.015;
    public bool ChangeCommunicationsDevice { get; set; } = true;
    public bool MinimizeToTray { get; set; } = true;
    public HotkeyConfig Hotkeys { get; set; } = new();
    public List<string> PlaybackCycleSlots { get; set; } = new();
    public List<string> RecordingCycleSlots { get; set; } = new();
    public List<DeviceSlotMapping> Devices { get; set; } = new();
    /// <summary>Phase 5.20: profiles removed; see ActiveProfile.</summary>
    public List<ProfileDefinition> Profiles { get; set; } = new();

    /// <summary>
    /// Phase 2.4 two-tap connection state (input slot -&gt; destination slot).
    /// Display/config only for now: real routing changes land in Phase 3+.
    /// The listening-device switch in the header remains the real default switch.
    /// </summary>
    public List<RoutingLink> RoutingLinks { get; set; } = new();

    /// <summary>Phase 2.6: user-assigned display names keyed by Endpoint ID.</summary>
    public Dictionary<string, string> DeviceNames { get; set; } = new();

    /// <summary>Phase 2.16: user-assigned app display names keyed by the
    /// stable app group key (lower-cased display name / "system_sounds"),
    /// so a rename holds in both aggregated and per-session display and
    /// across restarts. Removing the entry restores the default name.</summary>
    public Dictionary<string, string> AppNames { get; set; } = new();

    /// <summary>Phase 2.21: per-app output endpoint, keyed by the stable
    /// app group key (same key as AppNames) with the render Endpoint ID
    /// as the value. No entry = Windows default output. Windows itself
    /// persists the preference per executable, but SoundRoute also
    /// reapplies it when a new process/session of the app appears, so
    /// the routing survives app restarts even where Windows forgets.</summary>
    public Dictionary<string, string> AppOutputEndpoints { get; set; } = new();

    /// <summary>Phase 5.20: per-device app-volume memory removed
    /// (user decision). Kept only so older config.json files still
    /// load; the values are read and discarded, never applied.
    /// App volume/mute is whatever Windows holds for the sessions.</summary>
    public Dictionary<string, Dictionary<string, AppVolumeSetting>> AppVolumesByDevice { get; set; } = new();

    /// <summary>Phase 2.6: aggregate same-app sessions (true) or show each session (false).</summary>
    public bool? AggregateAppSessions { get; set; } = true;

    /// <summary>Phase 2.6: mixer section visibility (both tabs).</summary>
    public bool? MixerVisible { get; set; } = true;

    /// <summary>Phase 5.3: 送信先 (Discord / OBS mixing) panel expanded.
    /// Streaming is optional, so the panel starts folded (false) and
    /// the user opens it with the 「送信する音をミックス」 button; the
    /// choice is remembered across restarts.</summary>
    public bool? SendPanelVisible { get; set; } = false;

    /// <summary>Phase 5.23: right pane (録音・送信: mics + send
    /// destinations) shown. Most people have a single mic and never
    /// mix, so the whole pane can be hidden from the ⚙ menu and the
    /// listen pane takes the full width; the choice is remembered
    /// across restarts. Display only — mic/hotkey/wiring behaviour
    /// keeps running while hidden.</summary>
    public bool? RecordPaneVisible { get; set; } = true;

    /// <summary>Phase 5.14: user-chosen send destinations, one per
    /// Voicemeeter virtual bus (B1/B2 on Banana, B3 on Potato).
    /// Name is the destination label shown on the wiring diagram
    /// (defaults Discord / OBS / 送信先3); ReceiverLabel optionally
    /// overrides the small receiver-device line under it (empty =
    /// the actual Voicemeeter Out Bx endpoint name).</summary>
    public List<MixDestinationConfig> MixDestinations { get; set; } = new();

    /// <summary>Phase 5.7: user checked 「今後表示しない」 on the
    /// Voicemeeter install guide popup. The guide can still be
    /// reopened from the ⚙ settings menu.</summary>
    public bool? VoicemeeterGuideDismissed { get; set; } = false;

    /// <summary>Phase 5.19: check GitHub Releases for a newer
    /// version on launch (notification only, no auto-update).</summary>
    public bool? UpdateCheckEnabled { get; set; } = true;

    /// <summary>v1.0.3: SoundSwitch-style on-screen popup when the
    /// default output/mic changes (hotkey, click, INZONE auto-switch).
    /// Position is one of 右上/右下/左上/左下/中央上/中央下; opacity 30-100%.</summary>
    public bool? SwitchPopupEnabled { get; set; } = true;
    public string SwitchPopupPosition { get; set; } = "右下";
    public double SwitchPopupOpacityPercent { get; set; } = 92;

    /// <summary>Phase 2.6 folded channels. Superseded by HiddenChannels in
    /// Phase 2.15; kept so older config.json files still load.</summary>
    public List<string> CollapsedChannels { get; set; } = new();

    /// <summary>Phase 2.15: hidden channels (device slot id / "app:" + session
    /// group key). Toggled from the settings checkboxes or the column ✕.</summary>
    public List<string> HiddenChannels { get; set; } = new();

    /// <summary>Phase 2.7: user order of listening-device cards (Endpoint IDs).</summary>
    public List<string> RenderDeviceOrder { get; set; } = new();

    /// <summary>Phase 2.7: user order of listen-tab mixer columns
    /// ("device:capture" / "app:&lt;groupKey&gt;").</summary>
    public List<string> ListenMixerOrder { get; set; } = new();

    /// <summary>Phase 2.7: user order of send-tab mixer columns / mic cards
    /// ("device:solocast" / "device:wireless").</summary>
    public List<string> SendMixerOrder { get; set; } = new();

    /// <summary>Phase 4: built-in capture-board monitor (replaces the
    /// external mono-to-stereo + VB-Cable chain). Enabled is the last
    /// on/off state; AutoStart starts it on launch regardless.</summary>
    public CaptureMonitorConfig CaptureMonitor { get; set; } = new();

    /// <summary>Phase 5: INZONE Buds dongle auto-switch (buds out of the
    /// case -&gt; default output to INZONE Buds-Game, back in the case
    /// -&gt; restore the previous default). Replaces the external
    /// DongleAudioSwitch tool.</summary>
    public DongleAutoSwitchConfig DongleAutoSwitch { get; set; } = new();

    public static RoutingConfig CreateDefault()
    {
        return new RoutingConfig
        {
            PollingIntervalMs = 66,
            SessionRefreshIntervalMs = 1000,
            SignalActiveThreshold = 0.015,
            ChangeCommunicationsDevice = true,
            MinimizeToTray = true,
            Hotkeys = new HotkeyConfig(),
            PlaybackCycleSlots = ["edifier", "fiio", "inzone"],
            RecordingCycleSlots = ["solocast", "wireless", "discord"],
            RoutingLinks =
            [
                new RoutingLink { SourceId = "capture", DestinationId = "edifier", Enabled = true },
                new RoutingLink { SourceId = "capture", DestinationId = "fiio", Enabled = true },
                new RoutingLink { SourceId = "capture", DestinationId = "inzone", Enabled = true },
                new RoutingLink { SourceId = "pcapps", DestinationId = "edifier", Enabled = true },
                new RoutingLink { SourceId = "pcapps", DestinationId = "fiio", Enabled = true },
                new RoutingLink { SourceId = "pcapps", DestinationId = "inzone", Enabled = true },
                new RoutingLink { SourceId = "solocast", DestinationId = "discord", Enabled = true },
                new RoutingLink { SourceId = "wireless", DestinationId = "discord", Enabled = true },
                new RoutingLink { SourceId = "solocast", DestinationId = "streammix", Enabled = true },
                new RoutingLink { SourceId = "wireless", DestinationId = "streammix", Enabled = true },
                new RoutingLink { SourceId = "pcapps", DestinationId = "streammix", Enabled = true },
                new RoutingLink { SourceId = "capture", DestinationId = "streammix", Enabled = true },
                new RoutingLink { SourceId = "discordvoice", DestinationId = "streammix", Enabled = false },
                new RoutingLink { SourceId = "solocast", DestinationId = "bus3", Enabled = false },
                new RoutingLink { SourceId = "wireless", DestinationId = "bus3", Enabled = false },
                new RoutingLink { SourceId = "pcapps", DestinationId = "bus3", Enabled = false },
                new RoutingLink { SourceId = "capture", DestinationId = "bus3", Enabled = false },
                new RoutingLink { SourceId = "discordvoice", DestinationId = "bus3", Enabled = false }
            ],
            MixDestinations =
            [
                new MixDestinationConfig { Bus = "B1", Name = "Discord" },
                new MixDestinationConfig { Bus = "B2", Name = "OBS" },
                new MixDestinationConfig { Bus = "B3", Name = "送信先3" }
            ],
            Devices =
            [
                new DeviceSlotMapping
                {
                    SlotId = "solocast",
                    DisplayName = "SoloCast Mic",
                    Subtitle = "USB",
                    NameContains = ["SoloCast", "HyperX"],
                    ColorHex = "#A78BFA"
                },
                new DeviceSlotMapping
                {
                    SlotId = "wireless",
                    DisplayName = "Wireless Mic",
                    Subtitle = "2.4 GHz",
                    NameContains = ["Wireless Microphone", "Wireless Mic"],
                    ColorHex = "#F472B6"
                },
                new DeviceSlotMapping
                {
                    SlotId = "capture",
                    DisplayName = "キャプチャーボード",
                    Subtitle = "MiraBox",
                    NameContains = ["MiraBox", "デジタル オーディオ インターフェイス", "Digital Audio Interface", "CABLE Output"],
                    ColorHex = "#38BDF8",
                    FormatNote = "48 kHz (MS2109)"
                },
                new DeviceSlotMapping
                {
                    SlotId = "edifier",
                    DisplayName = "EDIFIER M60",
                    Subtitle = "Speakers",
                    NameContains = ["EDIFIER M60", "M60"],
                    BandColorHex = "#38FB923C"
                },
                new DeviceSlotMapping
                {
                    SlotId = "fiio",
                    DisplayName = "FiiO K11",
                    Subtitle = "USB DAC",
                    NameContains = ["FiiO K11", "K11"],
                    BandColorHex = "#2EE2E8F0",
                },
                new DeviceSlotMapping
                {
                    SlotId = "inzone",
                    DisplayName = "INZONE Buds",
                    Subtitle = "Dongle",
                    NameContains = ["INZONE Buds", "INZONE"],
                    BandColorHex = "#3860A5FA"
                },
                new DeviceSlotMapping
                {
                    SlotId = "discord",
                    DisplayName = "Discord",
                    Subtitle = "Voicemeeter Out B1",
                    NameContains = ["Voicemeeter Out B1", "Out B1"],
                    BandColorHex = "#4D5865F2",
                    IsVirtualOutput = true
                }
            ]
        };
    }
}

public sealed class DeviceSlotMapping
{
    public string SlotId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Subtitle { get; set; } = string.Empty;

    /// <summary>
    /// Exact Windows Core Audio Endpoint ID (preferred).
    /// Fill this in %APPDATA%\SoundRoute\config.json after inspecting the device list.
    /// </summary>
    public string? EndpointId { get; set; }

    /// <summary>
    /// Fallback substring matchers against FriendlyName when EndpointId is empty.
    /// </summary>
    public List<string> NameContains { get; set; } = new();

    /// <summary>
    /// Optional local path to a user-provided PNG/image (manufacturer images are never bundled).
    /// </summary>
    public string? LocalImagePath { get; set; }

    /// <summary>
    /// Optional note displayed instead of/alongside raw Windows MixFormat (e.g. MiraBox MS2109 quirk).
    /// </summary>
    public string? FormatNote { get; set; }

    public string? ColorHex { get; set; }
    public string? BandColorHex { get; set; }
    public bool IsVirtualOutput { get; set; }
}

public sealed class HotkeyConfig
{
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Default hotkeys use Ctrl+Alt+Shift+... to avoid colliding with SoundSwitch defaults
    /// (typically Ctrl+Alt+F11 / Ctrl+Alt+F7 / Ctrl+Alt+M).
    /// </summary>
    public string SwitchPlayback { get; set; } = "Ctrl+Alt+Shift+P";
    public string SwitchRecording { get; set; } = "Ctrl+Alt+Shift+R";
    public string ToggleMicMute { get; set; } = "Ctrl+Alt+Shift+M";
}

/// <summary>Phase 5.20: legacy profile definition; kept only so
/// older config.json files still load. Unused.</summary>
public sealed class ProfileDefinition
{
    public string Name { get; set; } = string.Empty;
    public string CaptureDisplayName { get; set; } = "キャプチャーボード";

    /// <summary>
    /// Optional slot ID to switch as default render device when activating this profile.
    /// </summary>
    public string? DefaultRenderSlot { get; set; }

    /// <summary>
    /// Optional slot ID to switch as default capture device when activating this profile.
    /// </summary>
    public string? DefaultCaptureSlot { get; set; }

    public List<string> EnabledSources { get; set; } = new();
    public List<string> ListenSources { get; set; } = new();
    public List<string> SendSources { get; set; } = new();
    public List<string> ActiveOutputs { get; set; } = new();
}

/// <summary>Phase 4: built-in capture-board monitor settings.</summary>
public sealed class CaptureMonitorConfig
{
    /// <summary>Last on/off state; restored on launch when AutoStart is on.</summary>
    public bool Enabled { get; set; }

    /// <summary>Start the monitor automatically on launch (restores
    /// the last Enabled state).</summary>
    public bool AutoStart { get; set; } = true;
}

/// <summary>Phase 5: INZONE Buds dongle auto-switch settings.</summary>
public sealed class DongleAutoSwitchConfig
{
    /// <summary>Master switch. On by default; paused automatically
    /// while the external DongleAudioSwitch process is running so the
    /// two never fight over the default device.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Endpoint ID of the default output that was active
    /// before the auto-switch to INZONE Buds-Game; restored when the
    /// buds go back into the case.</summary>
    public string? ReturnEndpointId { get; set; }

    /// <summary>Display name of the return target (status text only).</summary>
    public string? ReturnDeviceName { get; set; }

    /// <summary>True while the current INZONE default was set by the
    /// auto-switch (persisted so a restart while the buds are out
    /// still restores correctly when they go back in the case).
    /// Cleared by any manual default change.</summary>
    public bool AutoSwitched { get; set; }
}

/// <summary>Phase 5.20: legacy per-device app-volume entry; kept
/// only so older config.json files still load. Unused.</summary>
public sealed class AppVolumeSetting
{
    public double VolumePercent { get; set; } = 100;
    public bool IsMuted { get; set; }
}

/// <summary>Phase 5.14: one user-named send destination on a
/// Voicemeeter virtual bus. Bus is "B1" / "B2" / "B3"; the wiring
/// destination ids stay "discord" (B1) / "streammix" (B2) /
/// "bus3" (B3) so saved routing links keep working.</summary>
public sealed class MixDestinationConfig
{
    public string Bus { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;

    /// <summary>Optional receiver-device display under the name
    /// (e.g. what to pick in the receiving app). Empty = show the
    /// actual Voicemeeter Out Bx endpoint name.</summary>
    public string ReceiverLabel { get; set; } = string.Empty;

    /// <summary>Phase 5.15: destination icon choice. Empty = auto
    /// (Discord logo while B1 keeps that name, otherwise none);
    /// "none" / "discord" / a preset glyph key ("speaker", "mic",
    /// "video", "phone", "game", "music", "record") / "custom".</summary>
    public string IconKind { get; set; } = string.Empty;

    /// <summary>Phase 5.15: file name (only) of a user-picked icon
    /// image copied under %APPDATA%\SoundRoute\icons\.</summary>
    public string IconFile { get; set; } = string.Empty;
}

/// <summary>One two-tap connection between an input slot and a destination slot.</summary>
public sealed class RoutingLink
{
    public string SourceId { get; set; } = string.Empty;
    public string DestinationId { get; set; } = string.Empty;
    public bool Enabled { get; set; }
}
