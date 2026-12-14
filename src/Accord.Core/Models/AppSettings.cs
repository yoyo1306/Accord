namespace Accord.Core.Models;

public sealed class AppSettings
{
    /// <summary>
    /// "Dark", "Light", or "System".
    /// </summary>
    public string Theme { get; set; } = "System";

    public bool ShowActive { get; set; } = true;
    public bool ShowDisabled { get; set; } = false;
    public bool ShowDisconnected { get; set; } = false;

    public int PollIntervalSeconds { get; set; } = 2;

    /// <summary>
    /// "LastConnected" (last headset powered on wins; falls back by priority order)
    /// or "Strict" (highest-priority active profile in SwitcherProfiles always wins).
    /// </summary>
    public string PriorityMode { get; set; } = "LastConnected";

    /// <summary>
    /// Ordered list of audio switching profiles (index 0 = highest priority, Fallback at bottom).
    /// </summary>
    public List<SwitcherProfile> SwitcherProfiles { get; set; } = new();

    /// <summary>
    /// Legacy v2.0/v2.1 explicit endpoint overrides (migrated automatically into SwitcherProfiles on first load).
    /// </summary>
    public ProfileTargets Profiles { get; set; } = new();

    /// <summary>
    /// Optional manual profile forced from the UI (profile Id or Name) or empty for automatic.
    /// Cleared automatically when a hardware connection state changes.
    /// </summary>
    public string ManualProfileOverride { get; set; } = string.Empty;
    public long ManualOverrideStamp { get; set; }
}

public sealed class SwitcherProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// "Earbuds", "Headset", "Vr", "Monitor", "Speaker", "Mic".
    /// </summary>
    public string Icon { get; set; } = "Headset";

    /// <summary>
    /// "AudioEndpoint" (active in Windows), "Bluetooth" (device name), "Process" (.exe name),
    /// "RazerHid" (BlackShark V3 Pro 2.4 GHz dongle), or "Fallback" (default output when no headset is active).
    /// </summary>
    public string DetectionMode { get; set; } = "AudioEndpoint";

    /// <summary>
    /// Optional match string for Bluetooth name (e.g. "Pixel Buds") or Process name (e.g. "OculusDash").
    /// </summary>
    public string DetectionValue { get; set; } = string.Empty;

    /// <summary>
    /// Optional explicit playback endpoint ID ("{0.0.0.00000000}.{guid}"). Empty = auto-detect via PlaybackPattern.
    /// </summary>
    public string PlaybackEndpointId { get; set; } = string.Empty;

    /// <summary>
    /// Optional explicit recording endpoint ID ("{0.0.1.00000000}.{guid}"). Empty = auto-detect via RecordingPattern or none.
    /// </summary>
    public string RecordingEndpointId { get; set; } = string.Empty;

    /// <summary>
    /// Semicolon-separated wildcard patterns for auto-detecting playback endpoint (e.g. "*Pixel Buds*").
    /// </summary>
    public string PlaybackPattern { get; set; } = string.Empty;

    /// <summary>
    /// Semicolon-separated wildcard exclusions for playback endpoint (e.g. "*Hands-Free*;*Chat*").
    /// </summary>
    public string PlaybackExclude { get; set; } = "*Hands-Free*";

    /// <summary>
    /// Semicolon-separated wildcard patterns for auto-detecting recording endpoint.
    /// </summary>
    public string RecordingPattern { get; set; } = string.Empty;

    public bool Enabled { get; set; } = true;
}

public sealed class ProfileTargets
{
    public string PixelPlaybackId { get; set; } = string.Empty;
    public string PixelRecordingId { get; set; } = string.Empty;
    public string RazerPlaybackId { get; set; } = string.Empty;
    public string RazerRecordingId { get; set; } = string.Empty;
    public string QuestPlaybackId { get; set; } = string.Empty;
    public string QuestRecordingId { get; set; } = string.Empty;
    public string ScreenPlaybackId { get; set; } = string.Empty;
}
