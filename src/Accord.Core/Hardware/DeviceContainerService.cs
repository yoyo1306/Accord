using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Accord.Core.Audio;
using Accord.Core.Models;
using Microsoft.Win32;

namespace Accord.Core.Hardware;

/// <summary>
/// Lists and renames Windows Device Containers (the exact hardware devices shown in
/// "Périphériques et imprimantes" and Windows 11 Settings -> Bluetooth & devices:
/// keyboards, monitors, Xbox controllers, mice, USB card readers, hubs, etc.).
/// </summary>
public static class DeviceContainerService
{
    private const string ContainersBase = @"SYSTEM\CurrentControlSet\Control\DeviceContainers";
    private const string EnumBase = @"SYSTEM\CurrentControlSet\Enum";
    private const string FriendlyNamePropSubPath = @"Properties\{656a3bb3-ecc0-43fd-8477-2ae0a58a0828}\3000";
    private const uint DevPropTypeStringRegType = 0x00120000; // DEVPROP_TYPE_STRING (18 << 16) in PnP Properties store

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static string HardwareBackupPath => Path.Combine(AppPaths.DataDir, "Accord.devices.backup.json");

    public static List<HardwareDevice> LoadAllDevices()
    {
        var result = new List<HardwareDevice>();
        var backups = LoadBackups();
        var backupSet = new HashSet<string>(backups.Select(b => b.ContainerId), StringComparer.OrdinalIgnoreCase);

        var keys = new[]
        {
            new DEVPROPCOMPKEY { Key = new DEVPROPKEY { FmtId = new Guid("b725f130-47ef-101a-a5f1-02608c9eebac"), Pid = 10 } },     // DEVPKEY_NAME
            new DEVPROPCOMPKEY { Key = new DEVPROPKEY { FmtId = new Guid("656a3bb3-ecc0-43fd-8477-2ae0a58a0828"), Pid = 12288 } },  // DEVPKEY_DeviceContainer_FriendlyName
            new DEVPROPCOMPKEY { Key = new DEVPROPKEY { FmtId = new Guid("78c34fc8-104a-4aca-9ea4-524d52996e57"), Pid = 97 } },     // DEVPKEY_DeviceContainer_PrimaryCategory
            new DEVPROPCOMPKEY { Key = new DEVPROPKEY { FmtId = new Guid("78c34fc8-104a-4aca-9ea4-524d52996e57"), Pid = 55 } },     // DEVPKEY_DeviceContainer_IsConnected
            new DEVPROPCOMPKEY { Key = new DEVPROPKEY { FmtId = new Guid("78c34fc8-104a-4aca-9ea4-524d52996e57"), Pid = 70 } }      // DEVPKEY_DeviceContainer_IsLocalMachine
        };

        int hr = DevGetObjects(2 /* DevObjectTypeDeviceContainer */, 0, (uint)keys.Length, keys, 0, IntPtr.Zero, out uint count, out IntPtr ptr);
        if (hr < 0 || ptr == IntPtr.Zero) return result;

        try
        {
            int objSize = Marshal.SizeOf<DEV_OBJECT>();
            int propSize = Marshal.SizeOf<DEVPROPERTY>();

            for (int i = 0; i < count; i++)
            {
                DEV_OBJECT obj = Marshal.PtrToStructure<DEV_OBJECT>(IntPtr.Add(ptr, i * objSize));
                string cid = obj.pszObjectId ?? string.Empty;
                if (string.IsNullOrWhiteSpace(cid)) continue;

                string name = string.Empty;
                string friendly = string.Empty;
                string category = string.Empty;
                bool connected = false;
                bool isLocalMachine = false;

                for (int p = 0; p < obj.cPropertyCount; p++)
                {
                    DEVPROPERTY prop = Marshal.PtrToStructure<DEVPROPERTY>(IntPtr.Add(obj.pProperties, p * propSize));
                    if (prop.Buffer == IntPtr.Zero || prop.BufferSize == 0) continue;

                    uint pid = prop.CompKey.Key.Pid;
                    if (pid == 10 && prop.Type == 18) name = Marshal.PtrToStringUni(prop.Buffer) ?? string.Empty;
                    else if (pid == 12288 && prop.Type == 18) friendly = Marshal.PtrToStringUni(prop.Buffer) ?? string.Empty;
                    else if (pid == 97 && prop.Type == 18) category = Marshal.PtrToStringUni(prop.Buffer) ?? string.Empty;
                    else if (pid == 55 && prop.Type == 17) connected = Marshal.ReadByte(prop.Buffer) != 0;
                    else if (pid == 70 && prop.Type == 17) isLocalMachine = Marshal.ReadByte(prop.Buffer) != 0;
                }

                // Exclude the PC itself and virtual/network printers
                if (isLocalMachine) continue;
                if (category.StartsWith("PrintFax", StringComparison.OrdinalIgnoreCase)) continue;

                List<string> members = ReadContainerMembers(cid);
                string display = !string.IsNullOrWhiteSpace(friendly) ? friendly : name;
                if (string.IsNullOrWhiteSpace(display))
                {
                    display = ReadPrimaryEnumDisplayName(members);
                }
                display = display.Trim();
                if (string.IsNullOrWhiteSpace(display)) continue;

                result.Add(new HardwareDevice
                {
                    ContainerId = cid,
                    DisplayName = display,
                    RawContainerName = name,
                    ContainerFriendlyName = friendly,
                    PrimaryCategory = category,
                    IsConnected = connected,
                    MemberInstanceIds = members,
                    HasBackup = backupSet.Contains(cid)
                });
            }
        }
        finally
        {
            DevFreeObjects(count, ptr);
        }

        result.Sort((a, b) =>
        {
            int connCmp = b.IsConnected.CompareTo(a.IsConnected);
            if (connCmp != 0) return connCmp;
            return string.Compare(a.DisplayName, b.DisplayName, StringComparison.CurrentCultureIgnoreCase);
        });

        return result;
    }

    public static HardwareDeviceBackup CaptureSnapshot(HardwareDevice device)
    {
        var backup = new HardwareDeviceBackup
        {
            ContainerId = device.ContainerId,
            SavedDisplayName = device.DisplayName,
            HadContainerFriendlyName = !string.IsNullOrWhiteSpace(device.ContainerFriendlyName),
            OriginalContainerFriendlyName = device.ContainerFriendlyName
        };

        foreach (string inst in SelectEditableMemberInstances(device.MemberInstanceIds))
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey($@"{EnumBase}\{inst}");
            if (key is null) continue;
            backup.OriginalEnumFriendlyNames[inst] = key.GetValue("FriendlyName") as string;
        }

        return backup;
    }

    public static void RenameContainer(string containerId, string newName)
    {
        if (string.IsNullOrWhiteSpace(containerId)) throw new ArgumentException("ContainerId vide.", nameof(containerId));
        if (string.IsNullOrWhiteSpace(newName)) throw new ArgumentException("Le nom est vide.", nameof(newName));

        EnsureAdminAndPrivileges();
        string trimmed = newName.Trim();

        // 1. Set DEVPKEY_DeviceContainer_FriendlyName on the container so "Périphériques et imprimantes" & Windows 11 Settings update
        WriteContainerFriendlyNameProperty(containerId, trimmed);

        // 2. Also update FriendlyName on primary non-audio Enum devnode(s) (e.g. DISPLAY\..., BTHLE\DEV_..., USB\...)
        List<string> members = ReadContainerMembers(containerId);
        foreach (string inst in SelectEditableMemberInstances(members))
        {
            TryWriteEnumFriendlyName(inst, trimmed);
        }

        BroadcastDeviceChange();
    }

    public static void RestoreContainer(HardwareDeviceBackup backup)
    {
        EnsureAdminAndPrivileges();

        if (backup.HadContainerFriendlyName && !string.IsNullOrWhiteSpace(backup.OriginalContainerFriendlyName))
        {
            WriteContainerFriendlyNameProperty(backup.ContainerId, backup.OriginalContainerFriendlyName);
        }
        else
        {
            // Apply SavedDisplayName or remove override if restoring to original un-overridden state
            DeleteContainerFriendlyNameProperty(backup.ContainerId);
        }

        foreach (var kv in backup.OriginalEnumFriendlyNames)
        {
            if (kv.Value is null)
            {
                TryDeleteEnumFriendlyName(kv.Key);
            }
            else
            {
                TryWriteEnumFriendlyName(kv.Key, kv.Value);
            }
        }

        BroadcastDeviceChange();
    }

    public static List<HardwareDeviceBackup> LoadBackups()
    {
        try
        {
            if (!File.Exists(HardwareBackupPath)) return new List<HardwareDeviceBackup>();
            string json = File.ReadAllText(HardwareBackupPath, Encoding.UTF8);
            return JsonSerializer.Deserialize<List<HardwareDeviceBackup>>(json, JsonOptions) ?? new List<HardwareDeviceBackup>();
        }
        catch
        {
            return new List<HardwareDeviceBackup>();
        }
    }

    public static HardwareDeviceBackup? FindBackup(string containerId) =>
        LoadBackups().FirstOrDefault(b => string.Equals(b.ContainerId, containerId, StringComparison.OrdinalIgnoreCase));

    public static void SaveBackup(HardwareDeviceBackup backup)
    {
        List<HardwareDeviceBackup> all = LoadBackups();
        int idx = all.FindIndex(b => string.Equals(b.ContainerId, backup.ContainerId, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0) all[idx] = backup;
        else all.Add(backup);

        string? dir = Path.GetDirectoryName(HardwareBackupPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = $"{HardwareBackupPath}.{Environment.ProcessId}.tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(all, JsonOptions), new UTF8Encoding(false));
        File.Move(tmp, HardwareBackupPath, overwrite: true);
    }

    private static List<string> ReadContainerMembers(string containerId)
    {
        var list = new List<string>();
        using RegistryKey? key = Registry.LocalMachine.OpenSubKey($@"{ContainersBase}\{containerId}\BaseContainers\{containerId}");
        if (key is null) return list;

        foreach (string valName in key.GetValueNames())
        {
            if (!string.IsNullOrWhiteSpace(valName)) list.Add(valName);
        }
        return list;
    }

    private static string ReadPrimaryEnumDisplayName(List<string> members)
    {
        foreach (string inst in members)
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey($@"{EnumBase}\{inst}");
            if (key is null) continue;
            string? fn = key.GetValue("FriendlyName") as string;
            if (!string.IsNullOrWhiteSpace(fn)) return CleanIndirectString(fn);
            string? desc = key.GetValue("DeviceDesc") as string;
            if (!string.IsNullOrWhiteSpace(desc)) return CleanIndirectString(desc);
        }
        return string.Empty;
    }

    private static string CleanIndirectString(string raw)
    {
        string s = raw.Trim();
        if (!s.StartsWith('@')) return s;

        int firstSemi = s.IndexOf(';');
        if (firstSemi < 0 || firstSemi + 1 >= s.Length) return s;

        string rest = s[(firstSemi + 1)..];
        int secondSemi = rest.IndexOf(';');
        if (secondSemi < 0) return rest.Trim();

        string template = rest[..secondSemi].Trim();
        string arg = rest[(secondSemi + 1)..].Trim();
        if (arg.StartsWith('(') && arg.EndsWith(')') && arg.Length >= 2)
        {
            arg = arg[1..^1];
        }

        if (template.Contains("%1", StringComparison.Ordinal))
        {
            return template.Replace("%1", arg, StringComparison.Ordinal).Trim();
        }
        return string.IsNullOrWhiteSpace(arg) ? template : $"{template} ({arg})";
    }

    private static List<string> SelectEditableMemberInstances(List<string> members)
    {
        var list = new List<string>();
        foreach (string inst in members)
        {
            // Never overwrite MMDEVAPI audio endpoints or generic HID sub-interfaces from here
            if (inst.StartsWith(@"SWD\MMDEVAPI\", StringComparison.OrdinalIgnoreCase)) continue;
            if (inst.StartsWith(@"SWD\DRIVERENUM\", StringComparison.OrdinalIgnoreCase)) continue;

            if (inst.StartsWith(@"DISPLAY\", StringComparison.OrdinalIgnoreCase) ||
                inst.StartsWith(@"BTHLE\DEV_", StringComparison.OrdinalIgnoreCase) ||
                inst.StartsWith(@"BTHENUM\DEV_", StringComparison.OrdinalIgnoreCase) ||
                inst.StartsWith(@"USB\", StringComparison.OrdinalIgnoreCase))
            {
                list.Add(inst);
            }
        }
        return list;
    }

    private static void WriteContainerFriendlyNameProperty(string containerId, string value)
    {
        string propsRoot = $@"{ContainersBase}\{containerId}\Properties";
        string propGuidPath = $@"{propsRoot}\{{656a3bb3-ecc0-43fd-8477-2ae0a58a0828}}";
        string propLeafPath = $@"{propGuidPath}\3000";

        WithProtectedRegistryAccess(propsRoot, () =>
        {
            using (RegistryKey? k1 = Registry.LocalMachine.CreateSubKey(propGuidPath, writable: true)) { }
            using (RegistryKey? k2 = Registry.LocalMachine.CreateSubKey(propLeafPath, writable: true)) { }

            byte[] utf16 = Encoding.Unicode.GetBytes(value + "\0");
            int openErr = RegOpenKeyExW(HKeyLocalMachine, propLeafPath, 0, KEY_SET_VALUE, out IntPtr hKey);
            if (openErr != 0) throw new Win32Exception(openErr);
            try
            {
                int setErr = RegSetValueExW(hKey, string.Empty, 0, DevPropTypeStringRegType, utf16, (uint)utf16.Length);
                if (setErr != 0) throw new Win32Exception(setErr);
            }
            finally
            {
                RegCloseKey(hKey);
            }
        });
    }

    private static void DeleteContainerFriendlyNameProperty(string containerId)
    {
        string propsRoot = $@"{ContainersBase}\{containerId}\Properties";
        string propGuidPath = $@"{propsRoot}\{{656a3bb3-ecc0-43fd-8477-2ae0a58a0828}}";

        WithProtectedRegistryAccess(propsRoot, () =>
        {
            using RegistryKey? guidKey = Registry.LocalMachine.OpenSubKey(propGuidPath, writable: true);
            guidKey?.DeleteSubKeyTree("3000", throwOnMissingSubKey: false);
        });
    }

    private static void TryWriteEnumFriendlyName(string instanceId, string value)
    {
        string subPath = $@"{EnumBase}\{instanceId}";
        try
        {
            using RegistryKey? k = Registry.LocalMachine.OpenSubKey(subPath, writable: true);
            k?.SetValue("FriendlyName", value, RegistryValueKind.String);
        }
        catch (UnauthorizedAccessException)
        {
            WithProtectedRegistryAccess(subPath, () =>
            {
                using RegistryKey? k = Registry.LocalMachine.OpenSubKey(subPath, writable: true);
                k?.SetValue("FriendlyName", value, RegistryValueKind.String);
            });
        }
        catch { }
    }

    private static void TryDeleteEnumFriendlyName(string instanceId)
    {
        string subPath = $@"{EnumBase}\{instanceId}";
        try
        {
            using RegistryKey? k = Registry.LocalMachine.OpenSubKey(subPath, writable: true);
            k?.DeleteValue("FriendlyName", throwOnMissingValue: false);
        }
        catch (UnauthorizedAccessException)
        {
            WithProtectedRegistryAccess(subPath, () =>
            {
                using RegistryKey? k = Registry.LocalMachine.OpenSubKey(subPath, writable: true);
                k?.DeleteValue("FriendlyName", throwOnMissingValue: false);
            });
        }
        catch { }
    }

    private static void WithProtectedRegistryAccess(string subKeyPath, Action action)
    {
        const AccessControlSections AllSections =
            AccessControlSections.Owner | AccessControlSections.Group | AccessControlSections.Access;
        var adminSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);

        string originalSddl;
        using (RegistryKey? key = Registry.LocalMachine.OpenSubKey(
            subKeyPath,
            RegistryKeyPermissionCheck.ReadWriteSubTree,
            RegistryRights.TakeOwnership | RegistryRights.ReadPermissions))
        {
            if (key is null) throw new InvalidOperationException("Clé registre introuvable : " + subKeyPath);
            RegistrySecurity sec = key.GetAccessControl(AllSections);
            originalSddl = sec.GetSecurityDescriptorSddlForm(AllSections);
            sec.SetOwner(adminSid);
            key.SetAccessControl(sec);
        }

        try
        {
            using (RegistryKey? key = Registry.LocalMachine.OpenSubKey(
                subKeyPath,
                RegistryKeyPermissionCheck.ReadWriteSubTree,
                RegistryRights.ChangePermissions | RegistryRights.ReadPermissions))
            {
                if (key is null) throw new InvalidOperationException("Impossible de modifier les permissions : " + subKeyPath);
                RegistrySecurity sec = key.GetAccessControl(AccessControlSections.Access);
                var rule = new RegistryAccessRule(
                    adminSid,
                    RegistryRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None,
                    AccessControlType.Allow);
                sec.AddAccessRule(rule);
                key.SetAccessControl(sec);
            }

            action();
        }
        finally
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(
                subKeyPath,
                RegistryKeyPermissionCheck.ReadWriteSubTree,
                RegistryRights.ChangePermissions | RegistryRights.ReadPermissions | RegistryRights.TakeOwnership);
            if (key is not null)
            {
                RegistrySecurity restore = key.GetAccessControl(AllSections);
                restore.SetSecurityDescriptorSddlForm(originalSddl, AllSections);
                key.SetAccessControl(restore);
            }
        }
    }

    private static void EnsureAdminAndPrivileges()
    {
        if (!AudioRegistryService.IsCurrentProcessElevated())
        {
            throw new UnauthorizedAccessException("Droits administrateur requis.");
        }

        EnablePrivilege("SeTakeOwnershipPrivilege");
        EnablePrivilege("SeRestorePrivilege");
        EnablePrivilege("SeBackupPrivilege");
    }

    private static void EnablePrivilege(string privilegeName)
    {
        if (!OpenProcessToken(Process.GetCurrentProcess().Handle, 0x0028, out IntPtr token))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            if (!LookupPrivilegeValue(null, privilegeName, out LUID luid))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            var tp = new TOKEN_PRIVILEGES { PrivilegeCount = 1, Luid = luid, Attributes = 0x00000002 };
            if (!AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally
        {
            CloseHandle(token);
        }
    }

    private static void BroadcastDeviceChange()
    {
        try
        {
            SendMessageTimeoutW(new IntPtr(0xFFFF /* HWND_BROADCAST */), 0x0219 /* WM_DEVICECHANGE */, new IntPtr(0x0007 /* DBT_DEVNODES_CHANGED */), IntPtr.Zero, 0x0002, 500, out _);
        }
        catch { }
    }

    private static readonly IntPtr HKeyLocalMachine = unchecked((IntPtr)0x80000002);
    private const uint KEY_SET_VALUE = 0x0002;

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVPROPKEY { public Guid FmtId; public uint Pid; }

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVPROPCOMPKEY { public DEVPROPKEY Key; public int Store; public IntPtr LocaleName; }

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVPROPERTY
    {
        public DEVPROPCOMPKEY CompKey;
        public uint Type;
        public uint BufferSize;
        public IntPtr Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DEV_OBJECT
    {
        public int ObjectType;
        [MarshalAs(UnmanagedType.LPWStr)] public string pszObjectId;
        public uint cPropertyCount;
        public IntPtr pProperties;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID { public uint LowPart; public int HighPart; }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_PRIVILEGES { public uint PrivilegeCount; public LUID Luid; public uint Attributes; }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int DevGetObjects(
        int objectType,
        uint queryFlags,
        uint cRequestedProperties,
        DEVPROPCOMPKEY[] pRequestedProperties,
        uint cFilterExpressionCount,
        IntPtr pFilter,
        out uint pcObjectCount,
        out IntPtr ppObjects);

    [DllImport("cfgmgr32.dll")]
    private static extern void DevFreeObjects(uint cObjectCount, IntPtr pObjects);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegOpenKeyExW(IntPtr hKey, string subKey, uint options, uint samDesired, out IntPtr phkResult);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegSetValueExW(IntPtr hKey, string lpValueName, uint reserved, uint dwType, byte[] lpData, uint cbData);

    [DllImport("advapi32.dll")]
    private static extern int RegCloseKey(IntPtr hKey);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LookupPrivilegeValue(string? lpSystemName, string lpName, out LUID lpLuid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(IntPtr tokenHandle, bool disableAllPrivileges, ref TOKEN_PRIVILEGES newState, int bufferLength, IntPtr previousState, IntPtr returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeoutW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);
}
