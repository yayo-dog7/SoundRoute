using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using SoundRoute.Models;

namespace SoundRoute.Services;

/// <summary>
/// Loads and persists local routing configuration JSON under %APPDATA%\SoundRoute\config.json.
/// </summary>
public sealed class ConfigService
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly LocalLogger _logger;
    private readonly object _saveLock = new();

    public ConfigService(LocalLogger logger)
    {
        _logger = logger;
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        ConfigDirectory = Path.Combine(appData, "SoundRoute");
        ConfigPath = Path.Combine(ConfigDirectory, "config.json");
    }

    public string ConfigDirectory { get; }
    public string ConfigPath { get; }

    public RoutingConfig LoadOrCreate()
    {
        try
        {
            Directory.CreateDirectory(ConfigDirectory);
            if (!File.Exists(ConfigPath))
            {
                var defaults = RoutingConfig.CreateDefault();
                Save(defaults);
                _logger.Info($"Created default config at {ConfigPath}");
                return defaults;
            }

            var json = File.ReadAllText(ConfigPath);
            var loaded = JsonSerializer.Deserialize<RoutingConfig>(json, SerializerOptions);
            if (loaded is null)
            {
                _logger.Warn("Config JSON deserialized to null; falling back to defaults.");
                return RoutingConfig.CreateDefault();
            }

            if (loaded.Devices.Count == 0)
                loaded.Devices = RoutingConfig.CreateDefault().Devices;

            // Fill newly introduced Phase 2 / 2.1 defaults when loading an older config.json.
            var defaultsForMerge = RoutingConfig.CreateDefault();
            loaded.Hotkeys ??= defaultsForMerge.Hotkeys;
            if (loaded.PollingIntervalMs < 66)
                loaded.PollingIntervalMs = 66;
            if (loaded.SessionRefreshIntervalMs < 500)
                loaded.SessionRefreshIntervalMs = 1000;
            if (loaded.PlaybackCycleSlots.Count == 0)
                loaded.PlaybackCycleSlots = defaultsForMerge.PlaybackCycleSlots;
            if (loaded.RecordingCycleSlots.Count == 0)
                loaded.RecordingCycleSlots = defaultsForMerge.RecordingCycleSlots;
            // Phase 2.4: two-tap connection state for older config.json files.
            loaded.RoutingLinks ??= new();
            if (loaded.RoutingLinks.Count == 0)
                loaded.RoutingLinks = defaultsForMerge.RoutingLinks;

            // Phase 2.6 defaults for older config.json files.
            loaded.DeviceNames ??= new();
            loaded.AppNames ??= new();
            loaded.AppOutputEndpoints ??= new();
            // Phase 5.20: legacy fields (profiles / per-device app
            // volumes) load for compatibility and are never used.
            loaded.AppVolumesByDevice ??= new();
            loaded.Profiles ??= new();
            loaded.ActiveProfile ??= string.Empty;
            loaded.CollapsedChannels ??= new();
            loaded.HiddenChannels ??= new();
            // Phase 2.7 drag-reorder lists for older config.json files.
            loaded.RenderDeviceOrder ??= new();
            loaded.ListenMixerOrder ??= new();
            loaded.SendMixerOrder ??= new();
            loaded.AggregateAppSessions ??= true;
            loaded.MixerVisible ??= true;
            // Phase 5.3: 送信先 panel starts folded for older config.json files.
            loaded.SendPanelVisible ??= false;
            // Phase 5.23: 録音・送信 pane shown unless hidden in ⚙.
            loaded.RecordPaneVisible ??= true;
            // Phase 5.7: Voicemeeter guide popup opt-out.
            loaded.VoicemeeterGuideDismissed ??= false;
            // Phase 5.19: update check on by default.
            loaded.UpdateCheckEnabled ??= true;
            // Send destination (B1 only since v1.2.0); older
            // config.json files get the Discord default. Leftover
            // B2/B3 entries are pruned by the view-model migration.
            loaded.PendingAppOutputResets ??= new();
            loaded.MixDestinations ??= new();
            foreach (var def in defaultsForMerge.MixDestinations)
            {
                var entry = loaded.MixDestinations.FirstOrDefault(m =>
                    string.Equals(m.Bus, def.Bus, StringComparison.OrdinalIgnoreCase));
                if (entry == null)
                    loaded.MixDestinations.Add(def);
                else
                {
                    entry.Bus = def.Bus;
                    if (string.IsNullOrWhiteSpace(entry.Name))
                        entry.Name = def.Name;
                    entry.ReceiverLabel ??= string.Empty;
                    entry.IconKind ??= string.Empty;
                    entry.IconFile ??= string.Empty;
                }
            }
            loaded.MixDestinations = loaded.MixDestinations
                .OrderBy(m => m.Bus, StringComparer.OrdinalIgnoreCase).ToList();
            // Phase 4: capture monitor settings for older config.json files.
            loaded.CaptureMonitor ??= new CaptureMonitorConfig();
            // Phase 5: dongle auto-switch settings for older config.json files.
            loaded.DongleAutoSwitch ??= new DongleAutoSwitchConfig();
            foreach (var device in loaded.Devices)
            {
                if (string.Equals(device.SlotId, "capture", StringComparison.OrdinalIgnoreCase) &&
                    device.DisplayName is "Switch2 Capture" or "Fire TV Capture")
                    device.DisplayName = "キャプチャーボード";
            }

            // Phase 2.3: FiiO is shown like every other listening device.
            // Migrate only the old default display strings; user-customised
            // names/subtitles stay untouched.
            foreach (var device in loaded.Devices)
            {
                if (!string.Equals(device.SlotId, "fiio", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (device.DisplayName.StartsWith("FiiO K11 ", StringComparison.Ordinal))
                    device.DisplayName = "FiiO K11";
                if (device.Subtitle.StartsWith("ミキサー", StringComparison.Ordinal) ||
                    device.Subtitle.StartsWith("USB DAC ·", StringComparison.Ordinal))
                    device.Subtitle = "USB DAC";
            }

            return loaded;
        }
        catch (Exception ex)
        {
            _logger.Error($"Failed to load config from {ConfigPath}; using defaults.", ex);
            return RoutingConfig.CreateDefault();
        }
    }

    public void Save(RoutingConfig config)
    {
        // Phase 5.9: saves arrive from background tasks while the UI
        // thread mutates dictionaries; serialize one at a time so a
        // concurrent save cannot throw or write a torn file.
        lock (_saveLock)
        try
        {
            Directory.CreateDirectory(ConfigDirectory);
            var json = JsonSerializer.Serialize(config, SerializerOptions);
            File.WriteAllText(ConfigPath, json);
        }
        catch (Exception ex)
        {
            _logger.Error($"Failed to save config to {ConfigPath}.", ex);
        }
    }
}
