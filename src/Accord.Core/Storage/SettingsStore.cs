using System.Text;
using System.Text.Json;
using Accord.Core.Models;

namespace Accord.Core.Storage;

public static class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static AppSettings Load()
    {
        try
        {
            string path = AppPaths.SettingsPath;
            AppSettings settings;
            if (!File.Exists(path))
            {
                settings = new AppSettings();
            }
            else
            {
                string json = File.ReadAllText(path, Encoding.UTF8);
                settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
            }

            settings.Profiles ??= new ProfileTargets();
            settings.SwitcherProfiles ??= new List<SwitcherProfile>();
            settings.PollIntervalSeconds = Math.Clamp(settings.PollIntervalSeconds, 1, 15);
            if (!string.Equals(settings.PriorityMode, "Strict", StringComparison.OrdinalIgnoreCase))
            {
                settings.PriorityMode = "LastConnected";
            }

            if (settings.SwitcherProfiles.Count == 0)
            {
                settings.SwitcherProfiles = CreateDefaultProfiles(settings.Profiles);
            }

            return settings;
        }
        catch
        {
            var fallback = new AppSettings();
            fallback.SwitcherProfiles = CreateDefaultProfiles(fallback.Profiles);
            return fallback;
        }
    }

    public static List<SwitcherProfile> CreateDefaultProfiles(ProfileTargets? legacy = null)
    {
        legacy ??= new ProfileTargets();
        return
        [
            new SwitcherProfile
            {
                Id = "quest",
                Name = "Quest",
                Icon = "Vr",
                DetectionMode = "Process",
                DetectionValue = "OculusDash",
                PlaybackEndpointId = legacy.QuestPlaybackId ?? string.Empty,
                RecordingEndpointId = legacy.QuestRecordingId ?? string.Empty,
                PlaybackPattern = "*Oculus Virtual Audio*;*Quest*",
                PlaybackExclude = "*Hands-Free*",
                RecordingPattern = "*Oculus Virtual Audio*;*Quest*",
                Enabled = true
            },
            new SwitcherProfile
            {
                Id = "pixel",
                Name = "Pixel Buds",
                Icon = "Earbuds",
                DetectionMode = "Bluetooth",
                DetectionValue = "Pixel Buds",
                PlaybackEndpointId = legacy.PixelPlaybackId ?? string.Empty,
                RecordingEndpointId = legacy.PixelRecordingId ?? string.Empty,
                PlaybackPattern = "*Pixel Buds*",
                PlaybackExclude = "*Hands-Free*",
                RecordingPattern = "*Pixel Buds*",
                Enabled = true
            },
            new SwitcherProfile
            {
                Id = "razer",
                Name = "Razer",
                Icon = "Headset",
                DetectionMode = "RazerHid",
                DetectionValue = string.Empty,
                PlaybackEndpointId = legacy.RazerPlaybackId ?? string.Empty,
                RecordingEndpointId = legacy.RazerRecordingId ?? string.Empty,
                PlaybackPattern = "*BlackShark*;*Razer*",
                PlaybackExclude = "*Chat*;*Hands-Free*",
                RecordingPattern = "*BlackShark*;*Razer*",
                Enabled = true
            },
            new SwitcherProfile
            {
                Id = "screen",
                Name = "Écran",
                Icon = "Monitor",
                DetectionMode = "Fallback",
                DetectionValue = string.Empty,
                PlaybackEndpointId = legacy.ScreenPlaybackId ?? string.Empty,
                RecordingEndpointId = string.Empty,
                PlaybackPattern = "*Evnia*;*Philips*",
                PlaybackExclude = string.Empty,
                RecordingPattern = string.Empty,
                Enabled = true
            }
        ];
    }

    public static void Save(AppSettings settings)
    {
        string path = AppPaths.SettingsPath;
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        string json = JsonSerializer.Serialize(settings, JsonOptions);
        string tmp = $"{path}.{Environment.ProcessId}.tmp";
        File.WriteAllText(tmp, json, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    public static WatcherStatus? LoadWatcherStatus()
    {
        try
        {
            string path = AppPaths.WatcherStatusPath;
            if (!File.Exists(path)) return null;
            string json = File.ReadAllText(path, Encoding.UTF8);
            return JsonSerializer.Deserialize<WatcherStatus>(json, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    public static void SaveWatcherStatus(WatcherStatus status)
    {
        try
        {
            string path = AppPaths.WatcherStatusPath;
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            string json = JsonSerializer.Serialize(status, JsonOptions);
            string tmp = $"{path}.{Environment.ProcessId}.tmp";
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            // Non-fatal status broadcast failure.
        }
    }
}
