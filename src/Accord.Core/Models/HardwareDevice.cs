namespace Accord.Core.Models;

public sealed class HardwareDevice
{
    public string ContainerId { get; set; } = string.Empty; // "{guid}"
    public string DisplayName { get; set; } = string.Empty;
    public string RawContainerName { get; set; } = string.Empty;
    public string ContainerFriendlyName { get; set; } = string.Empty;
    public string PrimaryCategory { get; set; } = string.Empty;
    public bool IsConnected { get; set; }
    public List<string> MemberInstanceIds { get; set; } = new();
    public bool HasBackup { get; set; }

    public string CategoryLabel => PrimaryCategory switch
    {
        var c when c.StartsWith("Display.Monitor", StringComparison.OrdinalIgnoreCase) => "Écran",
        var c when c.StartsWith("Input.Keyboard", StringComparison.OrdinalIgnoreCase) => "Clavier",
        var c when c.StartsWith("Input.Mouse", StringComparison.OrdinalIgnoreCase) => "Souris",
        var c when c.StartsWith("Input.Gaming", StringComparison.OrdinalIgnoreCase) => "Manette",
        var c when c.StartsWith("Audio.Earbuds", StringComparison.OrdinalIgnoreCase) => "Écouteurs",
        var c when c.StartsWith("Audio", StringComparison.OrdinalIgnoreCase) => "Audio",
        var c when c.StartsWith("Communication.Phone", StringComparison.OrdinalIgnoreCase) => "Téléphone",
        var c when c.StartsWith("Network", StringComparison.OrdinalIgnoreCase) => "Réseau / Sans fil",
        var c when c.StartsWith("Storage", StringComparison.OrdinalIgnoreCase) => "Stockage",
        _ => "Périphérique"
    };

    public string StateLabel => IsConnected ? "Connecté" : "Déconnecté";

    public string PrimaryInstanceSummary =>
        MemberInstanceIds.Count > 0 ? MemberInstanceIds[0] : ContainerId;
}

public sealed class HardwareDeviceBackup
{
    public string ContainerId { get; set; } = string.Empty;
    public string SavedDisplayName { get; set; } = string.Empty;
    public bool HadContainerFriendlyName { get; set; }
    public string OriginalContainerFriendlyName { get; set; } = string.Empty;
    public Dictionary<string, string?> OriginalEnumFriendlyNames { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string BluetoothMac { get; set; } = string.Empty;
    public string OriginalBthName { get; set; } = string.Empty;
    public string OriginalBthFriendlyName { get; set; } = string.Empty;
    public string OriginalBthLeName { get; set; } = string.Empty;
}
