using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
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
/// Uses SeBackupPrivilege + SeRestorePrivilege + REG_OPTION_BACKUP_RESTORE to write
/// SYSTEM-protected PnP DeviceContainers\Properties cleanly without altering ACLs/SDDL.
/// </summary>
public static class DeviceContainerService
{
    private const string ContainersBase = @"SYSTEM\CurrentControlSet\Control\DeviceContainers";
    private const string EnumBase = @"SYSTEM\CurrentControlSet\Enum";
    private const string BthDevicesBase = @"SYSTEM\CurrentControlSet\Services\BTHPORT\Parameters\Devices";
    private const uint DevPropTypeStringRegType = 0xFFFF0012; // 0xFFFF0000 | DEVPROP_TYPE_STRING (0x12) in Windows PnP Properties store
    private const uint LegacyBadPropType = 0x00120000;
    private const uint RegSzType = 1;
    private const uint RegBinaryType = 3;
    private const uint RegOptionBackupRestore = 0x00000004;
    private const uint KeyQueryValue = 0x0001;
    private const uint KeyWrite = 0x20006;
    private const uint KeySetValue = 0x0002;
    private const uint KeyCreateSubKey = 0x0004;
    private const uint DeleteAccess = 0x00010000;
    private static readonly IntPtr HKeyLocalMachine = unchecked((IntPtr)0x80000002);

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

                if (isLocalMachine) continue;
                if (category.StartsWith("PrintFax", StringComparison.OrdinalIgnoreCase)) continue;

                List<string> members = ReadContainerMembers(cid);
                string display = !string.IsNullOrWhiteSpace(friendly) ? friendly : name;
                if (string.IsNullOrWhiteSpace(display))
                {
                    display = ReadPrimaryEnumDisplayName(members);
                }
                display = CleanIndirectString(display);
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

        string? mac = ExtractBluetoothMac(device.MemberInstanceIds);
        if (!string.IsNullOrEmpty(mac))
        {
            backup.BluetoothMac = mac;
            using RegistryKey? bth = Registry.LocalMachine.OpenSubKey($@"{BthDevicesBase}\{mac}");
            if (bth is not null)
            {
                backup.OriginalBthName = ReadBthUtf8(bth.GetValue("Name") as byte[]);
                backup.OriginalBthFriendlyName = ReadBthUtf8(bth.GetValue("FriendlyName") as byte[]);
                backup.OriginalBthLeName = ReadBthUtf8(bth.GetValue("LEName") as byte[]);
            }
        }

        return backup;
    }

    public static void RenameContainer(string containerId, string newName)
    {
        if (string.IsNullOrWhiteSpace(containerId)) throw new ArgumentException("ContainerId vide.", nameof(containerId));
        if (string.IsNullOrWhiteSpace(newName)) throw new ArgumentException("Le nom est vide.", nameof(newName));

        EnsureAdminAndPrivileges();
        string trimmed = newName.Trim();

        // 1. Set DEVPKEY_DeviceContainer_FriendlyName via REG_OPTION_BACKUP_RESTORE (works cleanly on SYSTEM-only keys)
        WriteContainerFriendlyNameProperty(containerId, trimmed);

        // 2. Also update FriendlyName on primary non-audio Enum devnode(s) (e.g. DISPLAY\..., BTHLE\DEV_..., USB\...)
        List<string> members = ReadContainerMembers(containerId);
        foreach (string inst in SelectEditableMemberInstances(members))
        {
            TryWriteEnumFriendlyName(inst, trimmed);
        }

        // 3. For Bluetooth / Bluetooth LE devices, also update BTHPORT\Parameters\Devices\<MAC> (Name, FriendlyName, LEName)
        string? mac = ExtractBluetoothMac(members);
        if (!string.IsNullOrEmpty(mac))
        {
            TryWriteBthPortNames(mac, trimmed, trimmed, trimmed);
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

        if (!string.IsNullOrEmpty(backup.BluetoothMac))
        {
            TryWriteBthPortNames(
                backup.BluetoothMac,
                backup.OriginalBthName,
                backup.OriginalBthFriendlyName,
                backup.OriginalBthLeName);
        }

        BroadcastDeviceChange();
    }

    /// <summary>
    /// Repairs any DeviceContainer FriendlyName property previously written with type 0x00120000
    /// by converting it in-place to the valid Windows PnP property type 0xFFFF0012.
    /// </summary>
    public static int RepairContainerPropertyTypes()
    {
        EnsureAdminAndPrivileges();
        int repaired = 0;

        using RegistryKey? root = Registry.LocalMachine.OpenSubKey(ContainersBase);
        if (root is null) return 0;

        foreach (string cid in root.GetSubKeyNames())
        {
            string leafPath = $@"{ContainersBase}\{cid}\Properties\{{656a3bb3-ecc0-43fd-8477-2ae0a58a0828}}\3000";
            int openErr = RegCreateKeyExW(HKeyLocalMachine, leafPath, 0, null, RegOptionBackupRestore, KeyQueryValue | KeySetValue, IntPtr.Zero, out IntPtr hLeaf, out uint disp);
            if (openErr != 0) continue;

            try
            {
                if (disp == 1 /* REG_CREATED_NEW_KEY */)
                {
                    // Don't leave empty keys on untouched containers
                    RegCloseKey(hLeaf);
                    hLeaf = IntPtr.Zero;
                    DeleteContainerFriendlyNameProperty(cid);
                    continue;
                }

                uint cb = 0;
                int q1 = RegQueryValueExW(hLeaf, string.Empty, IntPtr.Zero, out uint type, null, ref cb);
                if (q1 == 0 && type == LegacyBadPropType && cb > 0 && cb <= 4096)
                {
                    byte[] data = new byte[cb];
                    if (RegQueryValueExW(hLeaf, string.Empty, IntPtr.Zero, out _, data, ref cb) == 0)
                    {
                        if (RegSetValueExW(hLeaf, string.Empty, 0, DevPropTypeStringRegType, data, cb) == 0)
                        {
                            repaired++;
                        }
                    }
                }
            }
            finally
            {
                if (hLeaf != IntPtr.Zero) RegCloseKey(hLeaf);
            }
        }

        if (repaired > 0) BroadcastDeviceChange();
        return repaired;
    }

    /// <summary>
    /// Syncs any already-renamed Bluetooth container FriendlyName into BTHPORT\Parameters\Devices\<MAC>
    /// so Windows 11 Bluetooth Quick Settings and Périphériques et imprimantes show the custom name.
    /// </summary>
    public static void SyncRenamedBluetoothDevices()
    {
        EnsureAdminAndPrivileges();
        foreach (HardwareDevice dev in LoadAllDevices())
        {
            if (string.IsNullOrWhiteSpace(dev.ContainerFriendlyName)) continue;
            string? mac = ExtractBluetoothMac(dev.MemberInstanceIds);
            if (!string.IsNullOrEmpty(mac))
            {
                TryWriteBthPortNames(mac, dev.ContainerFriendlyName, dev.ContainerFriendlyName, dev.ContainerFriendlyName);
            }
        }
        BroadcastDeviceChange();
    }

    private static string? ExtractBluetoothMac(List<string> members)
    {
        foreach (string inst in members)
        {
            int idx = inst.IndexOf("DEV_", StringComparison.OrdinalIgnoreCase);
            if (idx < 0) continue;
            if (!inst.StartsWith(@"BTHLE\", StringComparison.OrdinalIgnoreCase) &&
                !inst.StartsWith(@"BTHENUM\", StringComparison.OrdinalIgnoreCase))
                continue;

            int start = idx + 4;
            if (start + 12 > inst.Length) continue;
            string candidate = inst.Substring(start, 12);
            if (candidate.All(Uri.IsHexDigit))
            {
                return candidate.ToLowerInvariant();
            }
        }
        return null;
    }

    private static string ReadBthUtf8(byte[]? bytes)
    {
        if (bytes is null || bytes.Length == 0) return string.Empty;
        return Encoding.UTF8.GetString(bytes).TrimEnd('\0');
    }

    private static void TryWriteBthPortNames(string mac, string name, string friendlyName, string leName)
    {
        string subPath = $@"{BthDevicesBase}\{mac}";
        int err = RegCreateKeyExW(HKeyLocalMachine, subPath, 0, null, RegOptionBackupRestore, KeyQueryValue | KeySetValue, IntPtr.Zero, out IntPtr hKey, out _);
        if (err != 0) return;

        try
        {
            if (!string.IsNullOrEmpty(name))
            {
                byte[] b = Encoding.UTF8.GetBytes(name + "\0");
                RegSetValueExW(hKey, "Name", 0, RegBinaryType, b, (uint)b.Length);
            }

            byte[] fb = Encoding.UTF8.GetBytes((friendlyName ?? string.Empty) + "\0");
            RegSetValueExW(hKey, "FriendlyName", 0, RegBinaryType, fb, (uint)fb.Length);

            // Only update LEName if it already exists on this Bluetooth LE device
            uint cb = 0;
            if (!string.IsNullOrEmpty(leName) &&
                RegQueryValueExW(hKey, "LEName", IntPtr.Zero, out _, null, ref cb) == 0)
            {
                byte[] lb = Encoding.UTF8.GetBytes(leName + "\0");
                RegSetValueExW(hKey, "LEName", 0, RegBinaryType, lb, (uint)lb.Length);
            }
        }
        finally
        {
            RegCloseKey(hKey);
        }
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
        // Create/open each segment with REG_OPTION_BACKUP_RESTORE (requires SeBackupPrivilege + SeRestorePrivilege)
        string propsPath = $@"{ContainersBase}\{containerId}\Properties";
        string guidPath = $@"{propsPath}\{{656a3bb3-ecc0-43fd-8477-2ae0a58a0828}}";
        string leafPath = $@"{guidPath}\3000";

        IntPtr hProps = OpenOrCreateWithBackupRestore(HKeyLocalMachine, propsPath, KeyCreateSubKey | KeySetValue);
        try
        {
            IntPtr hGuid = OpenOrCreateWithBackupRestore(hProps, "{656a3bb3-ecc0-43fd-8477-2ae0a58a0828}", KeyCreateSubKey | KeySetValue);
            try
            {
                IntPtr hLeaf = OpenOrCreateWithBackupRestore(hGuid, "3000", KeySetValue);
                try
                {
                    byte[] utf16 = Encoding.Unicode.GetBytes(value + "\0");
                    int err = RegSetValueExW(hLeaf, string.Empty, 0, DevPropTypeStringRegType, utf16, (uint)utf16.Length);
                    if (err != 0) throw new Win32Exception(err);
                }
                finally
                {
                    RegCloseKey(hLeaf);
                }
            }
            finally
            {
                RegCloseKey(hGuid);
            }
        }
        finally
        {
            RegCloseKey(hProps);
        }
    }

    private static void DeleteContainerFriendlyNameProperty(string containerId)
    {
        string guidPath = $@"{ContainersBase}\{containerId}\Properties\{{656a3bb3-ecc0-43fd-8477-2ae0a58a0828}}";
        int openErr = RegCreateKeyExW(HKeyLocalMachine, guidPath, 0, null, RegOptionBackupRestore, KeyWrite | DeleteAccess, IntPtr.Zero, out IntPtr hGuid, out _);
        if (openErr != 0) return;
        try
        {
            RegDeleteTreeW(hGuid, "3000");
        }
        finally
        {
            RegCloseKey(hGuid);
        }
    }

    private static void TryWriteEnumFriendlyName(string instanceId, string value)
    {
        string subPath = $@"{EnumBase}\{instanceId}";
        int err = RegCreateKeyExW(HKeyLocalMachine, subPath, 0, null, RegOptionBackupRestore, KeySetValue, IntPtr.Zero, out IntPtr hKey, out _);
        if (err != 0) return;
        try
        {
            byte[] utf16 = Encoding.Unicode.GetBytes(value + "\0");
            RegSetValueExW(hKey, "FriendlyName", 0, RegSzType, utf16, (uint)utf16.Length);
        }
        finally
        {
            RegCloseKey(hKey);
        }
    }

    private static void TryDeleteEnumFriendlyName(string instanceId)
    {
        string subPath = $@"{EnumBase}\{instanceId}";
        int err = RegCreateKeyExW(HKeyLocalMachine, subPath, 0, null, RegOptionBackupRestore, KeySetValue, IntPtr.Zero, out IntPtr hKey, out _);
        if (err != 0) return;
        try
        {
            RegDeleteValueW(hKey, "FriendlyName");
        }
        finally
        {
            RegCloseKey(hKey);
        }
    }

    private static IntPtr OpenOrCreateWithBackupRestore(IntPtr parentKey, string subKey, uint access)
    {
        int err = RegCreateKeyExW(
            parentKey,
            subKey,
            0,
            null,
            RegOptionBackupRestore,
            access,
            IntPtr.Zero,
            out IntPtr hKey,
            out _);

        if (err != 0)
        {
            throw new Win32Exception(err, $"Impossible d'ouvrir {subKey} (code {err}).");
        }
        return hKey;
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
    private static extern int RegCreateKeyExW(
        IntPtr hKey,
        string lpSubKey,
        uint reserved,
        string? lpClass,
        uint dwOptions,
        uint samDesired,
        IntPtr lpSecurityAttributes,
        out IntPtr phkResult,
        out uint lpdwDisposition);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegQueryValueExW(IntPtr hKey, string lpValueName, IntPtr reserved, out uint lpType, byte[]? lpData, ref uint lpcbData);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegSetValueExW(IntPtr hKey, string lpValueName, uint reserved, uint dwType, byte[] lpData, uint cbData);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegDeleteValueW(IntPtr hKey, string lpValueName);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegDeleteTreeW(IntPtr hKey, string? lpSubKey);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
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
