using SoundRoute.Models;

namespace SoundRoute.Services;

/// <summary>
/// Abstraction over Windows Core Audio (WASAPI) for endpoint enumeration, meters,
/// and Phase 2 per-application session volume/mute + device mute controls.
/// Default endpoint switching is intentionally isolated in <see cref="IDefaultDeviceSwitcher"/>.
/// Never exposes audio format mutation APIs.
/// </summary>
public interface IAudioService : IDisposable
{
    /// <summary>
    /// Fired when devices are added, removed, state-changed, or defaults change.
    /// May be raised from a background thread.
    /// </summary>
    event EventHandler? DevicesChanged;

    /// <summary>
    /// Enumerates current render and capture endpoints along with default/communications flags.
    /// </summary>
    IReadOnlyList<AudioDeviceInfo> GetDevices();

    /// <summary>
    /// Reads current peak meter values (0.0 - 1.0) keyed by Endpoint ID.
    /// Uses cached device handles to avoid COM churn.
    /// </summary>
    IReadOnlyDictionary<string, float> ReadDevicePeaks();

    /// <summary>
    /// Reads active per-application audio sessions (volume, mute, peak meter) across active render devices.
    /// Uses cached enumeration results unless <paramref name="forceRefresh"/> is true or the cache TTL has expired.
    /// </summary>
    IReadOnlyList<AudioSessionInfo> GetAppSessions(bool forceRefresh = false);

    /// <summary>
    /// Invalidates the cached per-application session snapshot so the next read re-enumerates COM sessions.
    /// </summary>
    void InvalidateSessionCache();

    /// <summary>
    /// Sets volume (0.0 - 1.0) on all matching WASAPI application sessions via SimpleAudioVolume.
    /// </summary>
    bool TrySetSessionsVolume(IEnumerable<string> sessionIds, float volumeScalar, out string? errorMessage);

    /// <summary>
    /// Sets mute state on all matching WASAPI application sessions via SimpleAudioVolume.
    /// </summary>
    bool TrySetSessionsMute(IEnumerable<string> sessionIds, bool isMuted, out string? errorMessage);

    /// <summary>
    /// Toggles endpoint mute state via AudioEndpointVolume (used for microphone mute hotkey/tray action).
    /// </summary>
    bool TryToggleDeviceMute(string endpointId, out bool newMuteState, out string? errorMessage);

    /// <summary>Sets endpoint master volume (0.0 - 1.0) via AudioEndpointVolume (mixer channel faders).</summary>
    bool TrySetDeviceVolume(string endpointId, float volumeScalar, out string? errorMessage);

    /// <summary>Sets endpoint mute state via AudioEndpointVolume (mixer channel mute).</summary>
    bool TrySetDeviceMute(string endpointId, bool isMuted, out string? errorMessage);

    /// <summary>
    /// Rebuilds cached device handles after plug/unplug events or manual refresh.
    /// </summary>
    void Refresh();

    /// <summary>
    /// Phase 5.18: reflect a default-endpoint switch SoundRoute just
    /// made in the cached device snapshot, so the post-switch path does
    /// not need a full Refresh() re-enumeration (all endpoints, both
    /// directions) just to confirm the new default. The next real
    /// Refresh() still reconciles everything from Windows.
    /// </summary>
    void MarkDefaultEndpoint(string endpointId, bool includeCommunications);
}
