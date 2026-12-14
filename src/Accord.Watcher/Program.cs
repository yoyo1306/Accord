using System.Runtime.InteropServices;
using Accord.Core;
using Accord.Core.Audio;
using Accord.Core.Models;
using Accord.Core.Storage;
using Accord.Core.Switching;
using Microsoft.Win32.SafeHandles;

namespace Accord.Watcher;

internal static class Program
{
    private static Mutex? _instanceMutex;

    [STAThread]
    private static int Main(string[] args)
    {
        bool testOnly = false;
        string? dataDir = null;

        for (int i = 0; i < args.Length; i++)
        {
            if (Eq(args[i], "--test-only") || Eq(args[i], "-TestOnly")) testOnly = true;
            else if (Eq(args[i], "--data-dir") && i + 1 < args.Length) dataDir = args[++i];
        }

        if (!string.IsNullOrWhiteSpace(dataDir)) AppPaths.ConfigureOverride(dataDir);
        AppPaths.EnsureInitialized();

        if (testOnly)
        {
            AttachParentConsole();
            return RunDiagnostic();
        }

        _instanceMutex = new Mutex(false, @"Local\Accord.Watcher");
        bool owned;
        try { owned = _instanceMutex.WaitOne(0); }
        catch (AbandonedMutexException) { owned = true; }
        if (!owned) return 0;

        RunLoop();
        return 0;
    }

    private static int RunDiagnostic()
    {
        var engine = new AudioSwitcherEngine();
        AppSettings settings = SettingsStore.Load();
        SwitcherEvaluation eval = engine.Evaluate(settings);
        EvaluatedProfile? winner = AudioSwitcherEngine.ResolvePriorityProfile(eval);

        Console.WriteLine($"DataDir={AppPaths.DataDir} (Portable={AppPaths.IsPortable}) | PriorityMode={settings.PriorityMode}");
        Console.WriteLine($"Selected -> {winner?.Profile.Name ?? "(aucun)"}");
        for (int i = 0; i < eval.Profiles.Count; i++)
        {
            EvaluatedProfile p = eval.Profiles[i];
            Console.WriteLine($"  #{i + 1} [{p.Profile.Name}] mode={p.Profile.DetectionMode} connected={p.IsConnected} ({p.StatusText})");
            Console.WriteLine($"       Play: {FormatEndpoint(p.Playback)}");
            if (p.Recording is not null || !string.IsNullOrWhiteSpace(p.Profile.RecordingPattern) || !string.IsNullOrWhiteSpace(p.Profile.RecordingEndpointId))
            {
                Console.WriteLine($"       Rec : {FormatEndpoint(p.Recording)}");
            }
        }
        return 0;
    }

    private static void RunLoop()
    {
        var engine = new AudioSwitcherEngine();
        string activeProfileId = string.Empty;
        var wasConnected = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        bool manualOverride = false;
        long lastManualStamp = 0;
        string lastEvent = "Surveillance démarrée";

        void Log(string msg)
        {
            lastEvent = msg;
            AppPaths.AppendLog(AppPaths.WatcherLogPath, msg);
        }

        try
        {
            AppSettings settings = SettingsStore.Load();
            List<DeviceBackup> backups = BackupStore.Load();
            SwitcherEvaluation eval = engine.Evaluate(settings, backups);

            lastManualStamp = settings.ManualOverrideStamp;
            EvaluatedProfile? initial;
            if (!string.IsNullOrWhiteSpace(settings.ManualProfileOverride))
            {
                initial = eval.FindByIdOrName(settings.ManualProfileOverride)
                    ?? AudioSwitcherEngine.ResolvePriorityProfile(eval);
                manualOverride = initial is not null;
            }
            else
            {
                initial = AudioSwitcherEngine.ResolvePriorityProfile(eval);
            }

            activeProfileId = initial?.Profile.Id ?? string.Empty;
            string summary = string.Join(", ", eval.Profiles.Where(p => !p.IsFallback).Select(p => $"{p.Profile.Name}={p.IsConnected}"));
            Log($"Surveillance démarrée ({summary} -> {initial?.Profile.Name ?? "Aucun"} | mode={settings.PriorityMode})");

            engine.RepairSavedNames(backups, Log);
            engine.ApplyProfile(initial, Log);

            foreach (EvaluatedProfile ep in eval.Profiles)
            {
                wasConnected[ep.Profile.Id] = ep.IsConnected;
            }

            SettingsStore.SaveWatcherStatus(AudioSwitcherEngine.BuildStatus(
                eval, initial, manualOverride, settings.PriorityMode, Environment.ProcessId, lastEvent));
        }
        catch (Exception ex)
        {
            Log("Erreur démarrage : " + ex.Message);
        }

        while (true)
        {
            int pollSeconds = 2;
            try
            {
                AppSettings settings = SettingsStore.Load();
                pollSeconds = Math.Clamp(settings.PollIntervalSeconds, 1, 15);
                bool strictMode = string.Equals(settings.PriorityMode, "Strict", StringComparison.OrdinalIgnoreCase);
                List<DeviceBackup> backups = BackupStore.Load();

                engine.RepairSavedNames(backups, Log);
                SwitcherEvaluation eval = engine.Evaluate(settings, backups);

                bool hardwareChanged = false;
                EvaluatedProfile? target = eval.FindByIdOrName(activeProfileId);

                // 1. Handle manual override triggered from UI
                if (settings.ManualOverrideStamp != lastManualStamp)
                {
                    lastManualStamp = settings.ManualOverrideStamp;
                    if (!string.IsNullOrWhiteSpace(settings.ManualProfileOverride))
                    {
                        EvaluatedProfile? requested = eval.FindByIdOrName(settings.ManualProfileOverride);
                        if (requested is not null)
                        {
                            target = requested;
                            activeProfileId = requested.Profile.Id;
                            manualOverride = true;
                            engine.ApplyProfile(target, Log);
                        }
                    }
                    else
                    {
                        manualOverride = false;
                        target = AudioSwitcherEngine.ResolvePriorityProfile(eval);
                        activeProfileId = target?.Profile.Id ?? string.Empty;
                        engine.ApplyProfile(target, Log);
                    }
                }

                // 2. Detect newly connected or disconnected profiles
                EvaluatedProfile? newlyConnected = null;
                foreach (EvaluatedProfile ep in eval.Profiles)
                {
                    if (ep.IsFallback) continue;
                    bool prev = wasConnected.TryGetValue(ep.Profile.Id, out bool w) && w;
                    if (ep.IsConnected && !prev)
                    {
                        hardwareChanged = true;
                        newlyConnected ??= ep;
                    }
                    else if (!ep.IsConnected && prev)
                    {
                        hardwareChanged = true;
                    }
                }

                // 3. Apply switching rules (Strict vs LastConnected)
                if (strictMode)
                {
                    if (hardwareChanged) manualOverride = false;
                    if (!manualOverride)
                    {
                        EvaluatedProfile? best = AudioSwitcherEngine.ResolvePriorityProfile(eval);
                        if (best is not null && !string.Equals(best.Profile.Id, activeProfileId, StringComparison.OrdinalIgnoreCase))
                        {
                            target = best;
                            activeProfileId = best.Profile.Id;
                            engine.ApplyProfile(target, Log);
                        }
                        else
                        {
                            target = best;
                            engine.EnsureApplied(target, Log);
                        }
                    }
                    else
                    {
                        engine.EnsureApplied(target, Log);
                    }
                }
                else
                {
                    // LastConnected: a newly connected device wins immediately; disconnecting falls back by priority order
                    if (newlyConnected is not null)
                    {
                        target = newlyConnected;
                        activeProfileId = newlyConnected.Profile.Id;
                        manualOverride = false;
                        engine.ApplyProfile(target, Log);
                    }
                    else if (!manualOverride && (target is null || (!target.IsFallback && !target.IsConnected) || target.Playback is null))
                    {
                        EvaluatedProfile? best = AudioSwitcherEngine.ResolvePriorityProfile(eval);
                        if (best is not null)
                        {
                            target = best;
                            activeProfileId = best.Profile.Id;
                            engine.ApplyProfile(target, Log);
                        }
                    }
                    else
                    {
                        engine.EnsureApplied(target, Log);
                    }
                }

                if (hardwareChanged && !string.IsNullOrWhiteSpace(settings.ManualProfileOverride))
                {
                    settings.ManualProfileOverride = string.Empty;
                    settings.ManualOverrideStamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    lastManualStamp = settings.ManualOverrideStamp;
                    SettingsStore.Save(settings);
                }

                wasConnected.Clear();
                foreach (EvaluatedProfile ep in eval.Profiles)
                {
                    wasConnected[ep.Profile.Id] = ep.IsConnected;
                }

                SettingsStore.SaveWatcherStatus(AudioSwitcherEngine.BuildStatus(
                    eval, target, manualOverride, settings.PriorityMode, Environment.ProcessId, lastEvent));
            }
            catch (Exception ex)
            {
                Log("Erreur boucle : " + ex.Message);
            }

            Thread.Sleep(pollSeconds * 1000);
        }
    }

    private static string FormatEndpoint(LiveAudioEndpoint? endpoint) =>
        endpoint is null ? "(absent)" : $"{endpoint.Name} {endpoint.Id}";

    private static bool Eq(string a, string b) =>
        string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static void AttachParentConsole()
    {
        IntPtr existing = GetStdHandle(-11);
        if (existing != IntPtr.Zero && existing != new IntPtr(-1))
        {
            Console.SetOut(new StreamWriter(new FileStream(new SafeFileHandle(existing, false), FileAccess.Write)) { AutoFlush = true });
            return;
        }
        if (!AttachConsole(-1)) return;
        IntPtr handle = CreateFile("CONOUT$", 0x40000000, 2, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (handle == new IntPtr(-1)) return;
        SetStdHandle(-11, handle);
        Console.SetOut(new StreamWriter(new FileStream(new SafeFileHandle(handle, true), FileAccess.Write)) { AutoFlush = true });
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int stdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetStdHandle(int stdHandle, IntPtr handle);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFile(
        string name,
        uint access,
        uint share,
        IntPtr security,
        uint disposition,
        uint flags,
        IntPtr template);
}
