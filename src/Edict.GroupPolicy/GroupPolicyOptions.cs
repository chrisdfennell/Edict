namespace Edict.GroupPolicy;

public sealed class GroupPolicyOptions
{
    public const string SectionName = "GroupPolicy";

    /// <summary>
    /// DNS name of the domain to manage. Null or empty means "whatever domain this
    /// machine is joined to", resolved inside the script.
    /// </summary>
    public string? Domain { get; set; }

    /// <summary>
    /// Path to Windows PowerShell 5.1. Not pwsh: the GroupPolicy module is a
    /// .NET Framework binary module and will not load anywhere else.
    /// Sysnative is not used because Edict runs 64-bit.
    /// </summary>
    public string PowerShellPath { get; set; } =
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell",
            "v1.0",
            "powershell.exe");

    /// <summary>How long a single script may run before it is killed.</summary>
    public int TimeoutSeconds { get; set; } = 120;
}
