namespace PreySense.Core.Configuration;

/// <summary>
/// One registry value changed by the per-mode Windows extras: the value that was there before and the value
/// PreySense wrote. Restoring only happens while the current value is still PreySense's, so a change the user made
/// in the meantime is left alone.
/// </summary>
public sealed class OwnedRegistryBackup
{
    public string Hive { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;

    public bool ExistedBefore { get; set; }
    public string? OriginalKind { get; set; }
    public uint? OriginalDword { get; set; }
    public string? OriginalString { get; set; }

    public string AppliedKind { get; set; } = "DWord";
    public uint? AppliedDword { get; set; }
    public string? AppliedString { get; set; }

    public OwnedRegistryBackup Clone() => (OwnedRegistryBackup)MemberwiseClone();
}
