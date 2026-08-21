namespace Edict.GroupPolicy;

/// <summary>
/// Categories of gateway failure that the UI should present differently. Anything
/// we cannot classify stays <see cref="Unknown"/> and surfaces verbatim — guessing
/// at a cause is worse than showing the raw error.
/// </summary>
public enum GroupPolicyErrorCategory
{
    Unknown,

    /// <summary>The GroupPolicy PowerShell module is not installed (RSAT missing).</summary>
    ModuleMissing,

    /// <summary>Windows PowerShell 5.1 could not be started at all.</summary>
    PowerShellUnavailable,

    /// <summary>No domain controller could be reached.</summary>
    DomainUnavailable,

    /// <summary>The caller lacks rights on the requested object.</summary>
    AccessDenied,

    /// <summary>The script ran but returned output we could not parse.</summary>
    UnexpectedOutput,

    /// <summary>The script exceeded its time budget and was killed.</summary>
    Timeout,
}

public class GroupPolicyException : Exception
{
    public GroupPolicyException(
        GroupPolicyErrorCategory category,
        string message,
        string? detail = null,
        Exception? inner = null)
        : base(message, inner)
    {
        Category = category;
        Detail = detail;
    }

    public GroupPolicyErrorCategory Category { get; }

    /// <summary>Raw diagnostic text — PowerShell's error record, stderr, or similar.</summary>
    public string? Detail { get; }

    /// <summary>A concrete next step for the operator, where one exists.</summary>
    public string? Remedy => Category switch
    {
        GroupPolicyErrorCategory.ModuleMissing =>
            "Install the Group Policy management tools, then restart Edict:\r\n" +
            "Add-WindowsCapability -Online -Name Rsat.GroupPolicy.Management.Tools~~~~0.0.1.0",
        GroupPolicyErrorCategory.PowerShellUnavailable =>
            "Windows PowerShell 5.1 (powershell.exe) could not be launched. Edict requires it " +
            "because the GroupPolicy module is a .NET Framework binary module.",
        GroupPolicyErrorCategory.DomainUnavailable =>
            "Check that this machine can reach a domain controller for the configured domain.",
        GroupPolicyErrorCategory.AccessDenied =>
            "The account Edict is running as lacks rights to read this object. Edict runs as the " +
            "signed-in administrator and does not impersonate.",
        _ => null,
    };
}
