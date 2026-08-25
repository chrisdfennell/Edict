namespace Edict.GroupPolicy;

/// <summary>
/// Who Edict is acting as.
/// </summary>
/// <remarks>
/// The account Edict runs as is the person making the change: Edict never
/// impersonates, so the process identity is the honest author (D12). Shared so
/// that the history, the recipe repository and anything else that records an
/// author all name the same person the same way.
/// </remarks>
public static class EdictActor
{
    public static string Current()
    {
        // This project targets net10.0 rather than net10.0-windows, so the identity
        // lookup is guarded even though Edict only ever runs on Windows.
        if (!OperatingSystem.IsWindows())
        {
            return Environment.UserName;
        }

        try
        {
            return System.Security.Principal.WindowsIdentity.GetCurrent().Name;
        }
        catch (Exception)
        {
            return Environment.UserName;
        }
    }
}
