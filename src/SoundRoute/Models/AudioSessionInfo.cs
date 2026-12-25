namespace SoundRoute.Models;

/// <summary>
/// Snapshot of an active per-application WASAPI audio session.
/// </summary>
public sealed class AudioSessionInfo
{
    public string SessionId { get; set; } = string.Empty;
    public string GroupKey { get; set; } = string.Empty;
    public uint ProcessId { get; set; }
    public string ProcessName { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string? ExecutablePath { get; set; }
    public string DeviceId { get; set; } = string.Empty;
    public string DeviceName { get; set; } = string.Empty;
    public float VolumeScalar { get; set; }
    public bool IsMuted { get; set; }
    public float PeakLevel { get; set; }
    public bool IsActive { get; set; }
}
