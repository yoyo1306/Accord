namespace Accord.Core.Models;

public sealed class WatcherStatus
{
    public DateTime UpdatedUtc { get; set; }
    public int WatcherPid { get; set; }
    public string ActiveProfileId { get; set; } = string.Empty;
    public string ActiveProfile { get; set; } = "Écran";
    public bool ManualOverride { get; set; }
    public string PriorityMode { get; set; } = "LastConnected";

    public List<ProfileLiveState> Profiles { get; set; } = new();

    public string DefaultPlaybackName { get; set; } = string.Empty;
    public string DefaultRecordingName { get; set; } = string.Empty;
    public string LastEvent { get; set; } = string.Empty;
}

public sealed class ProfileLiveState
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Icon { get; set; } = "Headset";
    public string DetectionMode { get; set; } = "AudioEndpoint";
    public bool IsConnected { get; set; }
    public bool IsFallback { get; set; }
    public bool HasPlaybackEndpoint { get; set; }
    public string StatusText { get; set; } = string.Empty;
    public string PlaybackName { get; set; } = string.Empty;
    public string RecordingName { get; set; } = string.Empty;
}
