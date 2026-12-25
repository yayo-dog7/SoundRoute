namespace SoundRoute.Models;

public enum AudioDirection
{
    Render,
    Capture
}

public enum AudioDeviceStatus
{
    Active,
    Disabled,
    NotPresent,
    Unplugged,
    Unknown
}

/// <summary>
/// Read-only snapshot of a Windows Core Audio endpoint.
/// </summary>
public sealed class AudioDeviceInfo
{
    public string EndpointId { get; init; } = string.Empty;
    public string FriendlyName { get; init; } = string.Empty;
    public AudioDirection Direction { get; init; }
    public AudioDeviceStatus Status { get; init; } = AudioDeviceStatus.Unknown;
    public string FormatDescription { get; init; } = "—";
    public int SampleRate { get; init; }
    public int Channels { get; init; }
    public bool IsDefault { get; set; }
    public bool IsDefaultCommunications { get; set; }
    public float VolumeScalar { get; set; }
    public bool IsMuted { get; set; }
    public float PeakLevel { get; set; }
}
