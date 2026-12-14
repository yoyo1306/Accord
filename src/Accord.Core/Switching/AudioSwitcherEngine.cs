using System.Diagnostics;
using System.Text.RegularExpressions;
using Accord.Core.Audio;
using Accord.Core.Hardware;
using Accord.Core.Models;
using Accord.Core.Storage;

namespace Accord.Core.Switching;

public sealed class EvaluatedProfile
{
    public required SwitcherProfile Profile { get; init; }
    public bool IsConnected { get; init; }
    public bool IsFallback => string.Equals(Profile.DetectionMode, "Fallback", StringComparison.OrdinalIgnoreCase);
    public string StatusText { get; init; } = string.Empty;
    public LiveAudioEndpoint? Playback { get; init; }
    public LiveAudioEndpoint? Recording { get; init; }
}

public sealed class SwitcherEvaluation
{
    public List<EvaluatedProfile> Profiles { get; } = new();

    public EvaluatedProfile? FindByIdOrName(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        return Profiles.FirstOrDefault(p =>
            string.Equals(p.Profile.Id, key, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(p.Profile.Name, key, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>
/// Dynamic, priority-ordered audio profile switcher and continuous mmsys.cpl name repair engine.
/// Supports user-defined profiles with AudioEndpoint, Bluetooth, Process, RazerHid, and Fallback detection.
/// </summary>
public sealed class AudioSwitcherEngine
{
    private readonly Dictionary<string, DateTime> _nameRepairCooldown = new(StringComparer.OrdinalIgnoreCase);

    public SwitcherEvaluation Evaluate(AppSettings? settings = null, List<DeviceBackup>? backups = null)
    {
        settings ??= SettingsStore.Load();
        backups ??= BackupStore.Load();

        List<LiveAudioEndpoint> devices = AudioCoreCom.ListActiveEndpoints();
        var evaluation = new SwitcherEvaluation();

        RazerHeadsetState? cachedRazerState = null;

        foreach (SwitcherProfile profile in settings.SwitcherProfiles)
        {
            if (!profile.Enabled) continue;

            string[] playIncludes = SplitPatterns(profile.PlaybackPattern);
            string[] playExcludes = SplitPatterns(profile.PlaybackExclude);
            string[] recIncludes = SplitPatterns(profile.RecordingPattern);

            DeviceBackup? playBackup = FindMatchingBackup(backups, "Render", playIncludes, playExcludes);
            DeviceBackup? recBackup = FindMatchingBackup(backups, "Capture", recIncludes, null);

            LiveAudioEndpoint? play = ResolveEndpoint(
                devices, "Playback", profile.PlaybackEndpointId, playBackup, playIncludes, playExcludes);

            LiveAudioEndpoint? rec = null;
            if (!string.IsNullOrWhiteSpace(profile.RecordingEndpointId) || recIncludes.Length > 0)
            {
                rec = ResolveEndpoint(devices, "Recording", profile.RecordingEndpointId, recBackup, recIncludes, ["*Hands-Free*"])
                      ?? ResolveEndpoint(devices, "Recording", profile.RecordingEndpointId, recBackup, recIncludes, null);
            }

            (bool connected, string statusText) = EvaluateConnection(profile, play, ref cachedRazerState);

            evaluation.Profiles.Add(new EvaluatedProfile
            {
                Profile = profile,
                IsConnected = connected,
                StatusText = statusText,
                Playback = play,
                Recording = rec
            });
        }

        return evaluation;
    }

    private static (bool IsConnected, string StatusText) EvaluateConnection(
        SwitcherProfile profile,
        LiveAudioEndpoint? play,
        ref RazerHeadsetState? cachedRazerState)
    {
        string mode = profile.DetectionMode ?? "AudioEndpoint";

        if (string.Equals(mode, "Fallback", StringComparison.OrdinalIgnoreCase))
        {
            return (false, play is not null ? "Disponible" : "Non trouvé");
        }

        if (play is null)
        {
            return (false, "Absent");
        }

        if (string.Equals(mode, "Bluetooth", StringComparison.OrdinalIgnoreCase))
        {
            string btMatch = !string.IsNullOrWhiteSpace(profile.DetectionValue) ? profile.DetectionValue : profile.Name;
            bool btOn = BluetoothDetector.IsDeviceConnected(btMatch);
            return (btOn, btOn ? "Connecté" : "Veille");
        }

        if (string.Equals(mode, "Process", StringComparison.OrdinalIgnoreCase))
        {
            bool running = IsProcessRunning(profile.DetectionValue);
            return (running, running ? "Actif" : "Veille");
        }

        if (string.Equals(mode, "RazerHid", StringComparison.OrdinalIgnoreCase))
        {
            cachedRazerState ??= RazerDongle.GetWirelessState();
            bool on = cachedRazerState == RazerHeadsetState.Connected;
            string label = cachedRazerState switch
            {
                RazerHeadsetState.Connected => "Connecté (2,4 GHz)",
                RazerHeadsetState.Disconnected => "Éteint",
                _ => "Dongle occupé"
            };
            return (on, label);
        }

        // Default: "AudioEndpoint" — connected whenever the Windows playback endpoint is Active
        return (true, "Actif");
    }

    public static EvaluatedProfile? ResolvePriorityProfile(SwitcherEvaluation evaluation)
    {
        // 1. First connected non-fallback profile in priority order
        EvaluatedProfile? connected = evaluation.Profiles.FirstOrDefault(p =>
            !p.IsFallback && p.IsConnected && p.Playback is not null);
        if (connected is not null) return connected;

        // 2. First available fallback profile
        EvaluatedProfile? fallback = evaluation.Profiles.FirstOrDefault(p =>
            p.IsFallback && p.Playback is not null);
        if (fallback is not null) return fallback;

        // 3. Any profile with an available playback endpoint
        return evaluation.Profiles.FirstOrDefault(p => p.Playback is not null);
    }

    public bool ApplyProfile(EvaluatedProfile? target, Action<string>? log = null)
    {
        if (target?.Playback is null) return false;

        AudioCoreCom.SetDefaultAllRoles(target.Playback.Id);
        if (target.Recording is not null)
        {
            AudioCoreCom.SetDefaultAllRoles(target.Recording.Id);
            log?.Invoke($"Profil {target.Profile.Name} | sortie={target.Playback.Name} | micro={target.Recording.Name}");
        }
        else
        {
            log?.Invoke($"Profil {target.Profile.Name} | sortie={target.Playback.Name}");
        }
        return true;
    }

    public bool EnsureApplied(EvaluatedProfile? target, Action<string>? log = null)
    {
        if (target?.Playback is null) return false;

        LiveAudioEndpoint? play = AudioCoreCom.GetDefaultEndpoint(0, 1);
        LiveAudioEndpoint? rec = AudioCoreCom.GetDefaultEndpoint(1, 1);

        bool need = !string.Equals(play?.Id, target.Playback.Id, StringComparison.OrdinalIgnoreCase);
        if (target.Recording is not null &&
            !string.Equals(rec?.Id, target.Recording.Id, StringComparison.OrdinalIgnoreCase))
        {
            need = true;
        }

        return need && ApplyProfile(target, log);
    }

    public void RepairSavedNames(List<DeviceBackup>? backups = null, Action<string>? log = null)
    {
        backups ??= BackupStore.Load();
        if (backups.Count == 0) return;

        List<LiveAudioEndpoint> devices = AudioCoreCom.ListActiveEndpoints();
        Dictionary<string, AudioRegistryService.ActiveHardwareInfo>? hwMap = null;
        DateTime now = DateTime.UtcNow;
        bool backupSelfHealed = false;
        var handledEndpoints = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = backups.Count - 1; i >= 0; i--)
        {
            DeviceBackup rec = backups[i];
            if (string.IsNullOrEmpty(rec.Id) || rec.IsHandsFree) continue;

            string expectedFlowLabel = string.Equals(rec.Flow, "Render", StringComparison.OrdinalIgnoreCase) ? "Playback" : "Recording";
            string fullId = rec.EndpointId;

            LiveAudioEndpoint? live = devices.FirstOrDefault(d =>
                string.Equals(d.Id, fullId, StringComparison.OrdinalIgnoreCase));

            bool resolvedViaHardware = false;
            string? resolvedRawId = null;

            if (live is null && (!string.IsNullOrEmpty(rec.Wave) || !string.IsNullOrEmpty(rec.Hw)))
            {
                hwMap ??= AudioRegistryService.ReadActiveHardwareMap();

                AudioRegistryService.ActiveHardwareInfo? hwHit = null;
                if (!string.IsNullOrEmpty(rec.Wave))
                {
                    hwHit = hwMap.Values.FirstOrDefault(h =>
                        string.Equals(h.Flow, rec.Flow, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(h.Wave, rec.Wave, StringComparison.OrdinalIgnoreCase));
                }

                if (hwHit is null && !string.IsNullOrEmpty(rec.Hw))
                {
                    var sameHw = hwMap.Values.Where(h =>
                        string.Equals(h.Flow, rec.Flow, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(h.Hw, rec.Hw, StringComparison.OrdinalIgnoreCase)).ToList();

                    hwHit = sameHw.Count == 1
                        ? sameHw[0]
                        : sameHw.FirstOrDefault(h =>
                            !string.IsNullOrEmpty(rec.Name) &&
                            string.Equals(h.Name, rec.Name, StringComparison.OrdinalIgnoreCase));
                }

                if (hwHit is not null)
                {
                    live = devices.FirstOrDefault(d =>
                        d.Flow == expectedFlowLabel &&
                        string.Equals(d.Id, hwHit.EndpointId, StringComparison.OrdinalIgnoreCase));
                    if (live is not null)
                    {
                        resolvedViaHardware = true;
                        resolvedRawId = hwHit.RawId;
                    }
                }
            }

            if (live is null) continue;

            if (!handledEndpoints.Add(live.Id))
            {
                backups.RemoveAt(i);
                backupSelfHealed = true;
                continue;
            }

            if (resolvedViaHardware && !string.IsNullOrEmpty(resolvedRawId) &&
                !string.Equals(rec.Id, resolvedRawId, StringComparison.OrdinalIgnoreCase))
            {
                log?.Invoke($"GUID mis à jour ({rec.Flow} {rec.Name}) : {rec.Id} -> {resolvedRawId}");
                rec.Id = resolvedRawId;
                backupSelfHealed = true;
            }

            string want = rec.SavedDisplay;
            if (string.IsNullOrEmpty(want) || string.Equals(live.Name, want, StringComparison.Ordinal))
            {
                _nameRepairCooldown.Remove(live.Id);
                continue;
            }

            if (_nameRepairCooldown.TryGetValue(live.Id, out DateTime until) && now < until)
            {
                continue;
            }

            string label = rec.SavedInterfaceLabel;
            if (string.IsNullOrEmpty(label)) continue;

            try
            {
                AudioCoreCom.SetInterfaceName(live.Id, label);
                log?.Invoke($"Nom réparé ({rec.Flow}) {live.Name} -> {want}");
                _nameRepairCooldown.Remove(live.Id);
            }
            catch (Exception ex)
            {
                log?.Invoke($"Échec réparation nom ({rec.Flow} {rec.Id}) : {ex.Message}");
                _nameRepairCooldown[live.Id] = now.AddSeconds(30);
            }
        }

        if (backupSelfHealed)
        {
            try { BackupStore.SaveAll(backups); } catch { }
        }
    }

    public static WatcherStatus BuildStatus(
        SwitcherEvaluation evaluation,
        EvaluatedProfile? activeProfile,
        bool manualOverride,
        string priorityMode,
        int watcherPid,
        string lastEvent)
    {
        LiveAudioEndpoint? defPlay = null;
        LiveAudioEndpoint? defRec = null;
        try
        {
            defPlay = AudioCoreCom.GetDefaultEndpoint(0, 1);
            defRec = AudioCoreCom.GetDefaultEndpoint(1, 1);
        }
        catch { }

        return new WatcherStatus
        {
            UpdatedUtc = DateTime.UtcNow,
            WatcherPid = watcherPid,
            ActiveProfileId = activeProfile?.Profile.Id ?? string.Empty,
            ActiveProfile = activeProfile?.Profile.Name ?? "Aucun",
            ManualOverride = manualOverride,
            PriorityMode = priorityMode,
            Profiles = evaluation.Profiles.Select(ep => new ProfileLiveState
            {
                Id = ep.Profile.Id,
                Name = ep.Profile.Name,
                Icon = ep.Profile.Icon,
                DetectionMode = ep.Profile.DetectionMode,
                IsConnected = ep.IsConnected,
                IsFallback = ep.IsFallback,
                HasPlaybackEndpoint = ep.Playback is not null,
                StatusText = ep.StatusText,
                PlaybackName = ep.Playback?.Name ?? string.Empty,
                RecordingName = ep.Recording?.Name ?? string.Empty
            }).ToList(),
            DefaultPlaybackName = defPlay?.Name ?? string.Empty,
            DefaultRecordingName = defRec?.Name ?? string.Empty,
            LastEvent = lastEvent
        };
    }

    private static bool IsProcessRunning(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return false;
        string clean = processName.Trim();
        if (clean.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            clean = clean[..^4];
        }
        if (string.IsNullOrEmpty(clean)) return false;

        try
        {
            Process[] procs = Process.GetProcessesByName(clean);
            bool running = procs.Length > 0;
            foreach (Process p in procs) p.Dispose();
            return running;
        }
        catch
        {
            return false;
        }
    }

    private static string[] SplitPatterns(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [];
        return raw.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static DeviceBackup? FindMatchingBackup(
        List<DeviceBackup> records,
        string flow,
        string[] includeAny,
        string[]? exclude)
    {
        if (includeAny.Length == 0) return null;
        for (int i = records.Count - 1; i >= 0; i--)
        {
            DeviceBackup rec = records[i];
            if (!string.Equals(rec.Flow, flow, StringComparison.OrdinalIgnoreCase)) continue;

            string candidate = $"{rec.Name} ({rec.Description})";
            if (!MatchesAny(candidate, includeAny) && !MatchesAny(rec.Name, includeAny) && !MatchesAny(rec.Description, includeAny))
                continue;

            if (exclude is not null && exclude.Length > 0 && MatchesAny(candidate, exclude))
                continue;

            return rec;
        }
        return null;
    }

    private static LiveAudioEndpoint? ResolveEndpoint(
        List<LiveAudioEndpoint> devices,
        string flowLabel,
        string? explicitEndpointId,
        DeviceBackup? backup,
        string[] includeAny,
        string[]? exclude)
    {
        if (!string.IsNullOrWhiteSpace(explicitEndpointId))
        {
            LiveAudioEndpoint? explicitHit = devices.FirstOrDefault(d =>
                d.Flow == flowLabel &&
                string.Equals(d.Id, explicitEndpointId, StringComparison.OrdinalIgnoreCase));
            if (explicitHit is not null) return explicitHit;
        }

        if (backup is not null)
        {
            string id = backup.EndpointId;
            LiveAudioEndpoint? byId = devices.FirstOrDefault(d =>
                d.Flow == flowLabel &&
                string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase));
            if (byId is not null) return byId;

            string friendly = string.IsNullOrEmpty(backup.Description) ? backup.Name : $"{backup.Name} ({backup.Description})";
            LiveAudioEndpoint? byName = devices.FirstOrDefault(d =>
                d.Flow == flowLabel &&
                string.Equals(d.Name, friendly, StringComparison.Ordinal));
            if (byName is not null) return byName;
        }

        if (includeAny.Length == 0) return null;

        foreach (string pattern in includeAny)
        {
            LiveAudioEndpoint? hit = devices.FirstOrDefault(d =>
                d.Flow == flowLabel &&
                Like(d.Name, pattern) &&
                (exclude is null || exclude.Length == 0 || !MatchesAny(d.Name, exclude)));
            if (hit is not null) return hit;
        }

        return null;
    }

    private static bool MatchesAny(string text, string[] patterns)
    {
        foreach (string p in patterns)
        {
            if (Like(text, p)) return true;
        }
        return false;
    }

    private static bool Like(string? text, string pattern)
    {
        string body = Regex.Escape(pattern ?? string.Empty).Replace("\\*", ".*").Replace("\\?", ".");
        return Regex.IsMatch(text ?? string.Empty, $"^{body}$", RegexOptions.IgnoreCase);
    }
}
