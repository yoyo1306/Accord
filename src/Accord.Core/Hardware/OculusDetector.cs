using System.Diagnostics;

namespace Accord.Core.Hardware;

/// <summary>
/// Detects whether an Oculus / Meta Quest Link or Air Link VR session is currently active.
/// Oculus Virtual Audio Device remains in DeviceState=Active even when idle, whereas
/// OVRServer_x64 launches OculusDash.exe exclusively while a Link/Air Link session is connected.
/// </summary>
public static class OculusDetector
{
    public static bool IsQuestLinkActive()
    {
        try
        {
            Process[] procs = Process.GetProcessesByName("OculusDash");
            bool active = procs.Length > 0;
            foreach (Process p in procs) p.Dispose();
            return active;
        }
        catch
        {
            return false;
        }
    }
}
