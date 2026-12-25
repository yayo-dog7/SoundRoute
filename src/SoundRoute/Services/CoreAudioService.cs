using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using SoundRoute.Models;

namespace SoundRoute.Services;

/// <summary>
/// Windows Core Audio (WASAPI) implementation using NAudio.Wasapi.
/// Supports endpoint enumeration, metering, SimpleAudioVolume control, and endpoint mute toggling.
/// Never modifies audio formats or Voicemeeter routing.
/// </summary>
public sealed class CoreAudioService : IAudioService
{
    private readonly LocalLogger _logger;
    private readonly object _syncLock = new();
    // Session scans/writes get their own locks (Phase 5.16/5.18,
    // kept in 5.20 for switch immediacy). They used to share
    // _syncLock with device Refresh() and the 66ms meter reads, so
    // session work queued behind full device re-enumeration and
    // meter polls (and vice versa). Fresh session enumeration does
    // not touch _cachedDevices, so it never needed the device lock.
    // _sessionLock guards only the cached snapshot fields (held for
    // microseconds); the full all-endpoints session scan runs under
    // _scanLock and session WRITES (fader edits) under _writeLock, so
    // a fader write never queues behind a full scan of every
    // endpoint. All walks use fresh COM objects, so scan/write
    // concurrency is safe; writes still serialize against each other.
    private readonly object _sessionLock = new();
    private readonly object _scanLock = new();
    private readonly object _writeLock = new();
    // Phase 5.18: endpoint format/friendly-name caches for Refresh().
    // SafeGetFormat activates IAudioClient per active endpoint and
    // FriendlyName reads the property store; both were paid for every
    // endpoint on every Refresh(), which runs on each device event
    // burst around a switch. Invalidated on property-change events.
    private readonly object _nameCacheLock = new();
    private readonly Dictionary<string, string> _friendlyNameCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (int SampleRate, int Channels, string Description)> _formatCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _processCacheLock = new();
    private readonly Dictionary<string, MMDevice> _cachedDevices = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AudioDeviceInfo> _deviceSnapshots = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<uint, string> _processNameCache = new();
    private readonly Dictionary<uint, string?> _processPathCache = new();
    private readonly MMDeviceEnumerator _enumerator;
    private readonly NotificationClient _notificationClient;
    private readonly System.Threading.Timer _debounceTimer;
    // Phase 2.25: max-wait debounce state. Bluetooth connects emit a
    // burst of endpoint events over several seconds (A2DP, then HFP
    // mic, then default switches); the old plain debounce reset its
    // 150ms timer on EVERY event, so the refresh kept being postponed
    // until the burst went quiet -- that was the "Bluetooth device
    // takes ages to appear" delay. Now the first event arms the timer
    // and later events can never push it past MaxDebounceWaitMs.
    private readonly object _debounceLock = new();
    private DateTime? _firstPendingEventUtc;
    private DateTime _lastPropertyRefreshUtc = DateTime.MinValue;
    private readonly System.Threading.Timer _followUpTimer;
    private List<AudioSessionInfo> _cachedSessions = new();
    private DateTime _lastSessionRefreshUtc = DateTime.MinValue;
    private readonly TimeSpan _sessionCacheTtl = TimeSpan.FromMilliseconds(1000);
    private bool _disposed;
    private int _lastLoggedSessionTotal = -1;

    public event EventHandler? DevicesChanged;

    public CoreAudioService(LocalLogger logger)
    {
        _logger = logger;
        _enumerator = new MMDeviceEnumerator();
        _notificationClient = new NotificationClient(this);
        _debounceTimer = new System.Threading.Timer(OnDebounceElapsed, null, Timeout.Infinite, Timeout.Infinite);
        _followUpTimer = new System.Threading.Timer(OnFollowUpElapsed, null, Timeout.Infinite, Timeout.Infinite);

        try
        {
            _enumerator.RegisterEndpointNotificationCallback(_notificationClient);
        }
        catch (Exception ex)
        {
            _logger.Error("Failed to register IMMNotificationClient callback.", ex);
        }

        Refresh();
    }

    public IReadOnlyList<AudioDeviceInfo> GetDevices()
    {
        lock (_syncLock)
        {
            // Endpoint volume/mute changes (ours via the shared bar,
            // or external via the Windows tray) fire no
            // IMMNotificationClient event, and Refresh() does not run
            // on the ~1s poll. Without re-reading here the snapshot
            // kept the pre-drag volume and the next snapshot apply
            // snapped the shared volume bar back to the old value,
            // making it look broken. Re-read live for active
            // endpoints; GetDevices runs at poll cadence, not per
            // meter tick.
            foreach (var info in _deviceSnapshots.Values)
            {
                if (info.Status != AudioDeviceStatus.Active)
                    continue;
                if (!_cachedDevices.TryGetValue(info.EndpointId, out var device))
                    continue;
                try
                {
                    info.VolumeScalar = Math.Clamp(
                        device.AudioEndpointVolume.MasterVolumeLevelScalar, 0f, 1f);
                    info.IsMuted = device.AudioEndpointVolume.Mute;
                }
                catch
                {
                    // Some virtual endpoints may not expose
                    // AudioEndpointVolume; keep the snapshot value.
                }
            }
            return _deviceSnapshots.Values
                .OrderBy(d => d.Direction)
                .ThenByDescending(d => d.Status == AudioDeviceStatus.Active)
                .ThenByDescending(d => d.IsDefault)
                .ThenBy(d => d.FriendlyName, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }
    }

    public IReadOnlyDictionary<string, float> ReadDevicePeaks()
    {
        var peaks = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        // Phase 5.18: copy the handles under the lock, read peaks
        // outside it. This runs every 66ms; holding _syncLock across
        // ~15 COM meter reads made Refresh() (and vice versa) wait.
        // A device disposed by a concurrent Refresh() just throws
        // into the per-device catch below.
        List<(string Id, MMDevice Device, AudioDeviceInfo Info)> targets;
        lock (_syncLock)
        {
            if (_disposed) return peaks;
            targets = _cachedDevices
                .Where(kv => _deviceSnapshots.TryGetValue(kv.Key, out var info) &&
                             info.Status == AudioDeviceStatus.Active)
                .Select(kv => (kv.Key, kv.Value, _deviceSnapshots[kv.Key]))
                .ToList();
            foreach (var id in _cachedDevices.Keys)
                if (!peaks.ContainsKey(id))
                    peaks[id] = 0f;
        }
        foreach (var (id, device, info) in targets)
        {
            try
            {
                var peak = device.AudioMeterInformation.MasterPeakValue;
                peaks[id] = Math.Clamp(peak, 0f, 1f);
                info.PeakLevel = peaks[id];
            }
            catch
            {
                peaks[id] = 0f;
            }
        }
        return peaks;
    }

    public void InvalidateSessionCache()
    {
        lock (_sessionLock)
        {
            _lastSessionRefreshUtc = DateTime.MinValue;
        }
    }

    public IReadOnlyList<AudioSessionInfo> GetAppSessions(bool forceRefresh = false)
    {
        // Phase 2.6.1: only the COM session walk runs under _syncLock.
        // Process name/path resolution (OpenProcess, MainModule) used to run
        // inside the lock too, so a slow enumeration blocked Refresh() and
        // the 66ms meter reads behind it and the mixer showed up late.
        var raw = new List<(uint Pid, string? RawDisplayName, float Volume, bool Muted,
            float Peak, string SessionId, string DeviceId, string DeviceName, bool IsActive)>();
        var activePids = new HashSet<uint>();
        SessionScanStats? scanStats = null;
        var scanWatch = Stopwatch.StartNew();
        long scanLockWaitMs = 0;
        long scanWalkMs = 0;

        lock (_sessionLock)
        {
            if (_disposed) return new List<AudioSessionInfo>();

            if (!forceRefresh &&
                _lastSessionRefreshUtc != DateTime.MinValue &&
                (DateTime.UtcNow - _lastSessionRefreshUtc) < _sessionCacheTtl)
            {
                return _cachedSessions.ToList();
            }
        }

        // Phase 5.18: the walk runs under _scanLock only, so fader
        // writes (under _writeLock) never queue behind a full
        // all-endpoints scan right after a device switch.
        lock (_scanLock)
        {
            scanLockWaitMs = scanWatch.ElapsedMilliseconds;
            if (_disposed) return new List<AudioSessionInfo>();
            if (!forceRefresh)
            {
                lock (_sessionLock)
                {
                    if (_lastSessionRefreshUtc != DateTime.MinValue &&
                        (DateTime.UtcNow - _lastSessionRefreshUtc) < _sessionCacheTtl)
                        return _cachedSessions.ToList();
                }
            }

            // Phase 2.9: enumerate sessions from FRESH MMDevice objects on
            // every scan instead of the cached devices. The cached path
            // could return 0 sessions at startup even though Chrome etc.
            // were playing: the cached MMDevice/AudioSessionManager pair
            // is created on one thread (UI, STA) and then used from
            // thread-pool threads, its SessionCollection caches the
            // AudioSessionControl objects, and the old loop disposed
            // those shared controls after reading them -- so later reads
            // hit disposed/stale COM objects and whole devices were
            // skipped by the per-device catch. Fresh enumeration (all
            // Active render endpoints, incl. Voicemeeter Input / CABLE
            // Input where apps may actually be routed) removes the
            // stale-cache, cross-apartment and double-dispose failure
            // modes at once. Per-session errors are isolated so one bad
            // session can no longer wipe out its whole device.
            scanStats = ForEachFreshRenderSession((deviceId, deviceName, session, state) =>
            {
                var pid = session.GetProcessID;
                activePids.Add(pid);

                float volume = 0f;
                bool muted = false;
                float peak = 0f;

                try
                {
                    volume = Math.Clamp(session.SimpleAudioVolume.Volume, 0f, 1f);
                    muted = session.SimpleAudioVolume.Mute;
                }
                catch
                {
                    // Ignore inaccessible volume controls on protected sessions.
                }

                // Phase 5.18: peak only for active sessions (inactive
                // ones report 0 anyway) and reuse the state the walk
                // already read instead of a second COM call per session.
                if (state == AudioSessionState.AudioSessionStateActive)
                {
                    try
                    {
                        peak = Math.Clamp(session.AudioMeterInformation.MasterPeakValue, 0f, 1f);
                    }
                    catch
                    {
                        // Ignore inaccessible meter info.
                    }
                }

                string? rawDisplayName = null;
                try { rawDisplayName = session.DisplayName; } catch { }

                string? rawSessionId = null;
                try { rawSessionId = session.GetSessionIdentifier; } catch { }
                rawSessionId ??= $"{pid}:{raw.Count}";

                raw.Add((pid, rawDisplayName, volume, muted, peak,
                    $"{deviceId}::{rawSessionId}", deviceId, deviceName,
                    state == AudioSessionState.AudioSessionStateActive));
            });
            scanWalkMs = scanWatch.ElapsedMilliseconds - scanLockWaitMs;
        }

        // Phase 2.10 crash fix: WASAPI can report two sessions with the
        // SAME session identifier on one endpoint (seen with Discord:
        // identical GetSessionIdentifier, empty grouping GUID). Keeping
        // both produced duplicate mixer-row keys downstream and the next
        // poll crashed in ToDictionary ("An item with the same key has
        // already been added") on the Dispatcher -- a crash loop.
        // Dedupe by SessionId here, first wins; volume/mute writes match
        // by SessionId and still reach every duplicate session.
        var dedupedRaw = new List<(uint Pid, string? RawDisplayName, float Volume, bool Muted,
            float Peak, string SessionId, string DeviceId, string DeviceName, bool IsActive)>(raw.Count);
        var seenSessionIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in raw)
        {
            if (seenSessionIds.Add(r.SessionId))
                dedupedRaw.Add(r);
            else
                _logger.Info($"Duplicate audio session identifier ignored: {r.SessionId}");
        }

        // Outside _syncLock: resolve process names/paths and build results.
        var result = new List<AudioSessionInfo>(dedupedRaw.Count);
        foreach (var r in dedupedRaw)
        {
            var processName = ResolveProcessName(r.Pid);
            var displayName = BuildDisplayName(r.RawDisplayName, processName, r.Pid);
            result.Add(new AudioSessionInfo
            {
                SessionId = r.SessionId,
                GroupKey = r.Pid == 0
                    ? "system_sounds"
                    : displayName.Trim().ToLowerInvariant(),
                ProcessId = r.Pid,
                ProcessName = processName,
                DisplayName = displayName,
                ExecutablePath = ResolveExecutablePath(r.Pid),
                DeviceId = r.DeviceId,
                DeviceName = r.DeviceName,
                VolumeScalar = r.Volume,
                IsMuted = r.Muted,
                PeakLevel = r.Peak,
                IsActive = r.IsActive
            });
        }

        // Prune exited PIDs from the caches so memory stays bounded.
        lock (_processCacheLock)
        {
            var stalePids = _processNameCache.Keys.Where(pid => !activePids.Contains(pid)).ToList();
            foreach (var stale in stalePids)
            {
                _processNameCache.Remove(stale);
                _processPathCache.Remove(stale);
            }
            var stalePaths = _processPathCache.Keys.Where(pid => !activePids.Contains(pid)).ToList();
            foreach (var stale in stalePaths)
            {
                _processPathCache.Remove(stale);
            }
        }

        if (result.Count == 0)
        {
            // Phase 2.9: full breakdown so a 0-session startup can be
            // diagnosed from the log alone: how many render endpoints
            // were scanned, how many sessions each held, and how many
            // were dropped as Expired / errored.
            _logger.Warn(
                $"GetAppSessions returned 0 sessions. {scanStats?.Describe() ?? "no scan stats"}");
        }
        else if (result.Count != _lastLoggedSessionTotal)
        {
            _logger.Info(
                $"GetAppSessions: {result.Count} sessions. {scanStats?.Describe() ?? ""}");
        }
        _lastLoggedSessionTotal = result.Count;

        var sorted = result
            .OrderByDescending(s => s.IsActive)
            .ThenByDescending(s => s.PeakLevel)
            .ThenBy(s => s.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        lock (_sessionLock)
        {
            if (!_disposed)
            {
                _cachedSessions = sorted;
                // Phase 2.8: never cache an empty result. The 1s TTL used
                // to serve the transient startup-empty list to the next
                // poll as well, stretching the blank mixer to ~2s (it
                // "appeared when switching tabs" only because time had
                // passed; tab switching itself triggers no re-read).
                _lastSessionRefreshUtc = sorted.Count > 0
                    ? DateTime.UtcNow
                    : DateTime.MinValue;
            }
        }

        // Phase 5.18: switch-lag breakdown. Only log slow scans so the
        // 1s poll does not spam; a switch-time scan over ~80ms shows up
        // here with its lock-wait / COM-walk split.
        if (scanWatch.ElapsedMilliseconds > 80)
            _logger.Info(
                $"GetAppSessions slow: total={scanWatch.ElapsedMilliseconds}ms " +
                $"scanLockWait={scanLockWaitMs}ms walk={scanWalkMs}ms " +
                $"resolve={scanWatch.ElapsedMilliseconds - scanLockWaitMs - scanWalkMs}ms " +
                $"sessions={sorted.Count} force={forceRefresh}");
        return sorted.ToList();
    }

    /// <summary>Phase 2.9 diagnostics for one session scan.</summary>
    private sealed class SessionScanStats
    {
        public int DevicesScanned;
        public int DevicesFailed;
        public int SessionsTotal;
        public int SessionsExpired;
        public int SessionErrors;
        public int SessionsKept;
        public List<string> PerDevice { get; } = new();

        public string Describe() =>
            $"renderEndpoints={DevicesScanned} failed={DevicesFailed} " +
            $"sessionsTotal={SessionsTotal} kept={SessionsKept} " +
            $"expired={SessionsExpired} sessionErrors={SessionErrors} " +
            $"perDevice=[{string.Join("; ", PerDevice)}]";
    }

    /// <summary>
    /// Phase 2.9: walks every Active render endpoint (including virtual
    /// ones such as Voicemeeter Input / CABLE Input, where apps may be
    /// routed instead of the default device) using freshly created
    /// MMDevice objects, and invokes <paramref name="action"/> for each
    /// non-Expired session. Caller must hold _syncLock.
    /// Individual AudioSessionControl objects are NOT disposed here:
    /// they are owned by the device's SessionCollection, and disposing
    /// them was one of the stale-object failure modes. Disposing the
    /// fresh MMDevice releases the whole chain.
    /// </summary>
    private SessionScanStats ForEachFreshRenderSession(
        Action<string, string, AudioSessionControl, AudioSessionState> action,
        IReadOnlyCollection<string>? onlyDeviceIds = null)
    {
        var stats = new SessionScanStats();
        MMDeviceEnumerator? enumerator = null;
        try
        {
            enumerator = new MMDeviceEnumerator();
            // Phase 5.18: targeted writes know their endpoint id(s)
            // (session ids are "{deviceId}::{sessionId}"), so fetch
            // those devices directly instead of enumerating every
            // active render endpoint and walking all their sessions
            // on every fader step.
            var devices = new List<MMDevice>();
            if (onlyDeviceIds is { Count: > 0 })
            {
                foreach (var id in onlyDeviceIds)
                {
                    try { devices.Add(enumerator.GetDevice(id)); }
                    catch { stats.DevicesFailed++; }
                }
            }
            else
            {
                foreach (var device in enumerator.EnumerateAudioEndPoints(
                             DataFlow.Render, DeviceState.Active))
                    devices.Add(device);
            }
            foreach (var device in devices)
            {
                var deviceName = SafeGetFriendlyName(device);
                var total = 0;
                var kept = 0;
                var expired = 0;
                var errors = 0;
                try
                {
                    var deviceId = device.ID;
                    stats.DevicesScanned++;
                    var sessions = device.AudioSessionManager.Sessions;
                    total = sessions.Count;
                    for (var i = 0; i < sessions.Count; i++)
                    {
                        try
                        {
                            var session = sessions[i];
                            var state = session.State;
                            if (state == AudioSessionState.AudioSessionStateExpired)
                            {
                                expired++;
                                continue;
                            }
                            action(deviceId, deviceName, session, state);
                            kept++;
                        }
                        catch (Exception ex)
                        {
                            errors++;
                            _logger.Warn(
                                $"Session read failed on '{deviceName}' #{i}: {ex.GetType().Name}: {ex.Message}");
                        }
                    }
                }
                catch (Exception ex)
                {
                    stats.DevicesFailed++;
                    _logger.Warn(
                        $"Session enumeration failed on '{deviceName}': {ex.GetType().Name}: {ex.Message}");
                }
                finally
                {
                    stats.SessionsTotal += total;
                    stats.SessionsExpired += expired;
                    stats.SessionErrors += errors;
                    stats.SessionsKept += kept;
                    if (total > 0 || errors > 0)
                        stats.PerDevice.Add(
                            $"{deviceName}: total={total} kept={kept} expired={expired} err={errors}");
                    try { device.Dispose(); } catch { }
                }
            }
        }
        catch (Exception ex)
        {
            stats.DevicesFailed++;
            _logger.Warn(
                $"Fresh render endpoint enumeration failed: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            try { enumerator?.Dispose(); } catch { }
        }
        return stats;
    }

    /// <summary>Phase 5.18: endpoint ids embedded in session ids
    /// ("{deviceId}::{sessionId}").</summary>
    private static List<string> TargetDeviceIds(IEnumerable<string> sessionIds) =>
        sessionIds
            .Select(id => id.Split("::", 2)[0])
            .Where(id => id.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    public bool TrySetSessionsVolume(IEnumerable<string> sessionIds, float volumeScalar, out string? errorMessage)
    {
        errorMessage = null;
        var targetIds = new HashSet<string>(sessionIds, StringComparer.OrdinalIgnoreCase);
        if (targetIds.Count == 0)
        {
            errorMessage = "対象セッションがありません。";
            return false;
        }

        var clamped = Math.Clamp(volumeScalar, 0f, 1f);
        var updated = 0;
        var watch = Stopwatch.StartNew();

        lock (_writeLock)
        {
            if (_disposed)
            {
                errorMessage = "オーディオサービスは終了しています。";
                return false;
            }

            // Phase 2.9: fresh enumeration, same as GetAppSessions
            // (cached session controls may already be disposed).
            // Phase 5.18: only the target endpoint(s), under the
            // write lock so fader edits never queue behind a scan.
            ForEachFreshRenderSession((deviceId, deviceName, session, state) =>
            {
                var pid = session.GetProcessID;
                string? rawSessionId = null;
                try { rawSessionId = session.GetSessionIdentifier; } catch { }
                rawSessionId ??= $"{pid}:?";
                if (!targetIds.Contains($"{deviceId}::{rawSessionId}"))
                    return;
                session.SimpleAudioVolume.Volume = clamped;
                updated++;
            }, TargetDeviceIds(targetIds));
        }
        if (watch.ElapsedMilliseconds > 50)
            _logger.Info($"TrySetSessionsVolume slow: {watch.ElapsedMilliseconds}ms updated={updated}");

        if (updated == 0)
        {
            errorMessage = "対象セッションが見つかりませんでした。";
            return false;
        }

        lock (_sessionLock)
        {
            foreach (var cached in _cachedSessions)
            {
                if (targetIds.Contains(cached.SessionId))
                    cached.VolumeScalar = clamped;
            }
        }
        return true;
    }

    public bool TrySetSessionsMute(IEnumerable<string> sessionIds, bool isMuted, out string? errorMessage)
    {
        errorMessage = null;
        var targetIds = new HashSet<string>(sessionIds, StringComparer.OrdinalIgnoreCase);
        if (targetIds.Count == 0)
        {
            errorMessage = "対象セッションがありません。";
            return false;
        }

        var updated = 0;
        var watch = Stopwatch.StartNew();

        lock (_writeLock)
        {
            if (_disposed)
            {
                errorMessage = "オーディオサービスは終了しています。";
                return false;
            }

            // Phase 2.9: fresh enumeration, same as GetAppSessions
            // (cached session controls may already be disposed).
            // Phase 5.18: targeted endpoints + write lock, as above.
            ForEachFreshRenderSession((deviceId, deviceName, session, state) =>
            {
                var pid = session.GetProcessID;
                string? rawSessionId = null;
                try { rawSessionId = session.GetSessionIdentifier; } catch { }
                rawSessionId ??= $"{pid}:?";
                if (!targetIds.Contains($"{deviceId}::{rawSessionId}"))
                    return;
                session.SimpleAudioVolume.Mute = isMuted;
                updated++;
            }, TargetDeviceIds(targetIds));
        }
        if (watch.ElapsedMilliseconds > 50)
            _logger.Info($"TrySetSessionsMute slow: {watch.ElapsedMilliseconds}ms updated={updated}");

        if (updated == 0)
        {
            errorMessage = "対象セッションが見つかりませんでした。";
            return false;
        }

        lock (_sessionLock)
        {
            foreach (var cached in _cachedSessions)
            {
                if (targetIds.Contains(cached.SessionId))
                    cached.IsMuted = isMuted;
            }
        }
        return true;
    }


    public bool TryToggleDeviceMute(string endpointId, out bool newMuteState, out string? errorMessage)
    {
        newMuteState = false;
        errorMessage = null;

        if (string.IsNullOrWhiteSpace(endpointId))
        {
            errorMessage = "ミュート対象デバイスの Endpoint ID が空です。";
            return false;
        }

        lock (_syncLock)
        {
            if (_disposed)
            {
                errorMessage = "オーディオサービスは終了しています。";
                return false;
            }

            if (!_cachedDevices.TryGetValue(endpointId, out var device))
            {
                errorMessage = "対象デバイスが見つかりませんでした。";
                return false;
            }

            try
            {
                var current = device.AudioEndpointVolume.Mute;
                newMuteState = !current;
                device.AudioEndpointVolume.Mute = newMuteState;
                if (_deviceSnapshots.TryGetValue(endpointId, out var info))
                    info.IsMuted = newMuteState;
                return true;
            }
            catch (Exception ex)
            {
                errorMessage = $"ミュート切替に失敗: {ex.Message}";
                _logger.Warn($"Failed to toggle mute on '{endpointId}': {ex.Message}");
                return false;
            }
        }
    }

    public bool TrySetDeviceVolume(string endpointId, float volumeScalar, out string? errorMessage)
    {
        errorMessage = null;
        if (string.IsNullOrWhiteSpace(endpointId))
        {
            errorMessage = "音量対象デバイスの Endpoint ID が空です。";
            return false;
        }

        lock (_syncLock)
        {
            if (_disposed)
            {
                errorMessage = "オーディオサービスは終了しています。";
                return false;
            }

            if (!_cachedDevices.TryGetValue(endpointId, out var device))
            {
                errorMessage = "対象デバイスが見つかりませんでした。";
                return false;
            }

            try
            {
                var clamped = Math.Clamp(volumeScalar, 0f, 1f);
                device.AudioEndpointVolume.MasterVolumeLevelScalar = clamped;
                // Keep the snapshot in step so a snapshot apply
                // before the next GetDevices re-read cannot revert
                // the bar to the pre-drag value.
                if (_deviceSnapshots.TryGetValue(endpointId, out var info))
                    info.VolumeScalar = clamped;
                return true;
            }
            catch (Exception ex)
            {
                errorMessage = $"デバイス音量変更に失敗: {ex.Message}";
                _logger.Warn($"Failed to set volume on '{endpointId}': {ex.Message}");
                return false;
            }
        }
    }

    public bool TrySetDeviceMute(string endpointId, bool isMuted, out string? errorMessage)
    {
        errorMessage = null;
        if (string.IsNullOrWhiteSpace(endpointId))
        {
            errorMessage = "ミュート対象デバイスの Endpoint ID が空です。";
            return false;
        }

        lock (_syncLock)
        {
            if (_disposed)
            {
                errorMessage = "オーディオサービスは終了しています。";
                return false;
            }

            if (!_cachedDevices.TryGetValue(endpointId, out var device))
            {
                errorMessage = "対象デバイスが見つかりませんでした。";
                return false;
            }

            try
            {
                device.AudioEndpointVolume.Mute = isMuted;
                if (_deviceSnapshots.TryGetValue(endpointId, out var info))
                    info.IsMuted = isMuted;
                return true;
            }
            catch (Exception ex)
            {
                errorMessage = $"ミュート変更に失敗: {ex.Message}";
                _logger.Warn($"Failed to set mute on '{endpointId}': {ex.Message}");
                return false;
            }
        }
    }

    public void Refresh()
    {
        var watch = Stopwatch.StartNew();
        long lockWaitMs;
        lock (_syncLock)
        {
            lockWaitMs = watch.ElapsedMilliseconds;
            if (_disposed) return;

            DisposeCachedDevices();
            _deviceSnapshots.Clear();
            lock (_sessionLock)
                _lastSessionRefreshUtc = DateTime.MinValue;

            var defaultRender = SafeGetDefaultId(DataFlow.Render, Role.Multimedia);
            var defaultRenderConsole = SafeGetDefaultId(DataFlow.Render, Role.Console);
            var defaultRenderComm = SafeGetDefaultId(DataFlow.Render, Role.Communications);
            var defaultCapture = SafeGetDefaultId(DataFlow.Capture, Role.Multimedia);
            var defaultCaptureConsole = SafeGetDefaultId(DataFlow.Capture, Role.Console);
            var defaultCaptureComm = SafeGetDefaultId(DataFlow.Capture, Role.Communications);

            EnumerateDirection(DataFlow.Render, AudioDirection.Render,
                defaultRender ?? defaultRenderConsole, defaultRenderConsole, defaultRenderComm);
            EnumerateDirection(DataFlow.Capture, AudioDirection.Capture,
                defaultCapture ?? defaultCaptureConsole, defaultCaptureConsole, defaultCaptureComm);
        }
        // Phase 5.18: switch-lag breakdown for device re-enumeration.
        if (watch.ElapsedMilliseconds > 30)
            _logger.Info(
                $"Refresh slow: total={watch.ElapsedMilliseconds}ms " +
                $"syncLockWait={lockWaitMs}ms devices={_deviceSnapshots.Count}");
    }

    /// <summary>Phase 5.18: see IAudioService.MarkDefaultEndpoint.</summary>
    public void MarkDefaultEndpoint(string endpointId, bool includeCommunications)
    {
        if (string.IsNullOrWhiteSpace(endpointId)) return;
        lock (_syncLock)
        {
            if (!_deviceSnapshots.TryGetValue(endpointId, out var target))
                return;
            foreach (var info in _deviceSnapshots.Values)
            {
                if (info.Direction != target.Direction)
                    continue;
                var isTarget = string.Equals(info.EndpointId, endpointId,
                    StringComparison.OrdinalIgnoreCase);
                info.IsDefault = isTarget;
                if (includeCommunications)
                    info.IsDefaultCommunications = isTarget;
            }
        }
    }

    private void EnumerateDirection(
        DataFlow flow,
        AudioDirection direction,
        string? defaultId,
        string? defaultConsoleId,
        string? defaultCommId)
    {
        try
        {
            var collection = _enumerator.EnumerateAudioEndPoints(flow, DeviceState.All);
            foreach (var device in collection)
            {
                try
                {
                    var id = device.ID;
                    var state = device.State;
                    var status = MapState(state);
                    var friendlyName = SafeGetFriendlyName(device);
                    // Phase 5.18: format cache (IAudioClient activation
                    // per active endpoint per Refresh otherwise).
                    (int sampleRate, int channels, string formatDesc) format;
                    if (status != AudioDeviceStatus.Active)
                    {
                        format = (0, 0, MapStateLabel(status));
                    }
                    else
                    {
                        (int SampleRate, int Channels, string Description) cachedFormat;
                        lock (_nameCacheLock)
                            _formatCache.TryGetValue(id, out cachedFormat);
                        if (cachedFormat.Description != null)
                        {
                            format = cachedFormat;
                        }
                        else
                        {
                            format = SafeGetFormat(device);
                            if (format.sampleRate > 0)
                                lock (_nameCacheLock)
                                    _formatCache[id] = format;
                        }
                    }
                    var (sampleRate, channels, formatDesc) = format;

                    float volume = 0f;
                    bool muted = false;
                    if (status == AudioDeviceStatus.Active)
                    {
                        try
                        {
                            volume = Math.Clamp(device.AudioEndpointVolume.MasterVolumeLevelScalar, 0f, 1f);
                            muted = device.AudioEndpointVolume.Mute;
                        }
                        catch
                        {
                            // Some virtual endpoints may not expose AudioEndpointVolume.
                        }
                    }

                    var info = new AudioDeviceInfo
                    {
                        EndpointId = id,
                        FriendlyName = friendlyName,
                        Direction = direction,
                        Status = status,
                        FormatDescription = formatDesc,
                        SampleRate = sampleRate,
                        Channels = channels,
                        IsDefault = (defaultId != null && id.Equals(defaultId, StringComparison.OrdinalIgnoreCase)) ||
                                    (defaultConsoleId != null && id.Equals(defaultConsoleId, StringComparison.OrdinalIgnoreCase)),
                        IsDefaultCommunications = defaultCommId != null && id.Equals(defaultCommId, StringComparison.OrdinalIgnoreCase),
                        VolumeScalar = volume,
                        IsMuted = muted
                    };

                    _cachedDevices[id] = device;
                    _deviceSnapshots[id] = info;
                }
                catch (Exception ex)
                {
                    _logger.Warn($"Failed to read endpoint metadata: {ex.Message}");
                    device.Dispose();
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Error($"Failed to enumerate {flow} endpoints.", ex);
        }
    }

    private string? SafeGetDefaultId(DataFlow flow, Role role)
    {
        try
        {
            if (!_enumerator.HasDefaultAudioEndpoint(flow, role))
                return null;

            using var device = _enumerator.GetDefaultAudioEndpoint(flow, role);
            return device.ID;
        }
        catch
        {
            return null;
        }
    }

    private string SafeGetFriendlyName(MMDevice device)
    {
        // Phase 5.18: cached by endpoint id (property-store read per
        // endpoint per Refresh/scan otherwise); invalidated when
        // Windows reports a property change for the endpoint.
        string id;
        try { id = device.ID; }
        catch { return string.Empty; }
        lock (_nameCacheLock)
        {
            if (_friendlyNameCache.TryGetValue(id, out var cached))
                return cached;
        }
        string name;
        try
        {
            name = device.FriendlyName;
        }
        catch
        {
            return id;
        }
        lock (_nameCacheLock)
            _friendlyNameCache[id] = name;
        return name;
    }

    private void InvalidateEndpointCaches(string endpointId)
    {
        lock (_nameCacheLock)
        {
            _friendlyNameCache.Remove(endpointId);
            _formatCache.Remove(endpointId);
        }
    }

    private static (int sampleRate, int channels, string description) SafeGetFormat(MMDevice device)
    {
        try
        {
            var fmt = device.AudioClient.MixFormat;
            var khz = fmt.SampleRate / 1000.0;
            var khzText = Math.Abs(khz - Math.Round(khz)) < 0.01
                ? $"{khz:0} kHz"
                : $"{khz:0.0} kHz";
            var chText = fmt.Channels switch
            {
                1 => "Mono",
                2 => "Stereo",
                _ => $"{fmt.Channels}ch"
            };
            return (fmt.SampleRate, fmt.Channels, $"{khzText} · {chText}");
        }
        catch
        {
            return (0, 0, "Format N/A");
        }
    }

    // Phase 2.6.1: called outside _syncLock; caches have their own lock and
    // the slow process lookup itself runs unlocked.
    private string ResolveProcessName(uint pid)
    {
        if (pid == 0) return "System Sounds";
        lock (_processCacheLock)
        {
            if (_processNameCache.TryGetValue(pid, out var cached)) return cached;
        }

        string name;
        try
        {
            using var proc = Process.GetProcessById((int)pid);
            name = proc.ProcessName;
        }
        catch
        {
            name = $"PID {pid}";
        }

        lock (_processCacheLock)
        {
            _processNameCache[pid] = name;
        }
        return name;
    }

    private string? ResolveExecutablePath(uint pid)
    {
        if (pid == 0) return null;
        lock (_processCacheLock)
        {
            if (_processPathCache.TryGetValue(pid, out var cached)) return cached;
        }

        var path = AppIconService.TryResolveExecutablePath(pid);
        lock (_processCacheLock)
        {
            _processPathCache[pid] = path;
        }
        return path;
    }

    private static string BuildDisplayName(string? rawDisplayName, string processName, uint pid)
    {
        if (pid == 0) return "System Sounds";
        if (!string.IsNullOrWhiteSpace(rawDisplayName) && !rawDisplayName.StartsWith("@", StringComparison.Ordinal))
        {
            return rawDisplayName;
        }
        return processName;
    }

    private static AudioDeviceStatus MapState(DeviceState state) => state switch
    {
        DeviceState.Active => AudioDeviceStatus.Active,
        DeviceState.Disabled => AudioDeviceStatus.Disabled,
        DeviceState.NotPresent => AudioDeviceStatus.NotPresent,
        DeviceState.Unplugged => AudioDeviceStatus.Unplugged,
        _ => AudioDeviceStatus.Unknown
    };

    private static string MapStateLabel(AudioDeviceStatus status) => status switch
    {
        AudioDeviceStatus.Disabled => "無効",
        AudioDeviceStatus.NotPresent => "未接続",
        AudioDeviceStatus.Unplugged => "プラグ未接続",
        _ => "不明"
    };

    // Phase 2.25: upper bound from the first event of a burst to the
    // refresh actually running, no matter how many events follow.
    private const int MaxDebounceWaitMs = 250;

    private void ScheduleRefreshNotification(int delayMs = 50)
    {
        if (_disposed) return;
        lock (_debounceLock)
        {
            var now = DateTime.UtcNow;
            _firstPendingEventUtc ??= now;
            var elapsedMs = (now - _firstPendingEventUtc.Value).TotalMilliseconds;
            var dueMs = (int)Math.Clamp(
                Math.Min(delayMs, MaxDebounceWaitMs - elapsedMs), 0, MaxDebounceWaitMs);
            _debounceTimer.Change(dueMs, Timeout.Infinite);
        }
    }

    /// <summary>
    /// Phase 2.25: Bluetooth endpoints often settle in stages (render
    /// appears, then the mic profile, then names/format properties).
    /// One extra refresh ~1.2s after an add/state-change catches the
    /// later stages without waiting for the 1s session poll. Re-armed
    /// by each such event, so a burst produces one follow-up.
    /// </summary>
    private void ScheduleFollowUpRefresh()
    {
        if (_disposed) return;
        _followUpTimer.Change(1200, Timeout.Infinite);
    }

    private void OnFollowUpElapsed(object? state)
    {
        if (_disposed) return;
        // Phase 5.10: raise first; the handler re-enumerates async.
        DevicesChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnDebounceElapsed(object? state)
    {
        if (_disposed) return;
        DateTime? firstEventUtc;
        lock (_debounceLock)
        {
            firstEventUtc = _firstPendingEventUtc;
            _firstPendingEventUtc = null;
        }
        // Phase 5.10: Refresh() used to run here, before the log and
        // the raise. Refresh takes _syncLock, which the fresh session
        // scan holds for its whole COM walk, so during a device switch
        // this blocked 11-14s -- the "DevicesChanged raised 11000ms
        // after first endpoint event" log lines. The debounce itself
        // was fine (250ms max wait); the delay was lock contention in
        // Refresh. Raise immediately and let the handler re-enumerate
        // on its async path (forceRefreshAudio).
        if (firstEventUtc is { } t)
            _logger.Info(
                $"DevicesChanged raised {(DateTime.UtcNow - t).TotalMilliseconds:0}ms after first endpoint event.");
        DevicesChanged?.Invoke(this, EventArgs.Empty);
    }

    private void DisposeCachedDevices()
    {
        foreach (var device in _cachedDevices.Values)
        {
            try
            {
                device.Dispose();
            }
            catch
            {
                // Best effort release.
            }
        }
        _cachedDevices.Clear();
    }

    public void Dispose()
    {
        // Phase 5.16: session ops check _disposed under _sessionLock.
        lock (_sessionLock) { _disposed = true; }
        lock (_syncLock)
        {
            _disposed = true;

            _debounceTimer.Dispose();
            _followUpTimer.Dispose();

            try
            {
                _enumerator.UnregisterEndpointNotificationCallback(_notificationClient);
            }
            catch
            {
                // Ignore during shutdown.
            }

            DisposeCachedDevices();
            _enumerator.Dispose();
        }
    }

    private sealed class NotificationClient : IMMNotificationClient
    {
        private readonly CoreAudioService _owner;

        public NotificationClient(CoreAudioService owner)
        {
            _owner = owner;
        }

        public void OnDeviceStateChanged(string deviceId, DeviceState newState)
        {
            try
            {
                _owner._logger.Info($"Device state changed: id={deviceId}, state={newState}");
                _owner.ScheduleRefreshNotification(50);
                _owner.ScheduleFollowUpRefresh();
            }
            catch
            {
                // Keep COM callback safe.
            }
        }

        public void OnDeviceAdded(string pwstrDeviceId)
        {
            try
            {
                _owner._logger.Info($"Device added: id={pwstrDeviceId}");
                _owner.ScheduleRefreshNotification(50);
                _owner.ScheduleFollowUpRefresh();
            }
            catch
            {
                // Keep COM callback safe.
            }
        }

        public void OnDeviceRemoved(string deviceId)
        {
            try
            {
                _owner._logger.Info($"Device removed: id={deviceId}");
                _owner.ScheduleRefreshNotification(50);
            }
            catch
            {
                // Keep COM callback safe.
            }
        }

        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
        {
            try
            {
                _owner._logger.Info($"Default device changed: flow={flow}, role={role}, id={defaultDeviceId}");
                _owner.ScheduleRefreshNotification(30);
            }
            catch
            {
                // Keep COM callback safe.
            }
        }

        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key)
        {
            // Phase 2.25: property updates are noisy, but a Bluetooth
            // endpoint's friendly name/format often arrives via property
            // changes after the add event. Refresh at most once per 2s
            // from this path (max-wait debounce still bounds latency);
            // the follow-up refresh covers most settling anyway.
            try
            {
                // Phase 5.18: name/format may have changed; drop caches
                // even if the refresh itself is throttled below.
                _owner.InvalidateEndpointCaches(pwstrDeviceId);
                lock (_owner._debounceLock)
                {
                    var now = DateTime.UtcNow;
                    if ((now - _owner._lastPropertyRefreshUtc).TotalSeconds < 2)
                        return;
                    _owner._lastPropertyRefreshUtc = now;
                }
                _owner.ScheduleRefreshNotification(200);
            }
            catch
            {
                // Keep COM callback safe.
            }
        }
    }
}
