using System.Text.Json;

namespace Edict.GroupPolicy.PowerShell;

/// <summary>
/// Unwraps the JSON envelope every script returns, turning a reported failure into
/// a typed <see cref="GroupPolicyException"/>.
///
/// Shared by every operation so that error classification cannot drift between the
/// read path and the write path.
/// </summary>
internal static class ScriptEnvelopeReader
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    public static T Read<T>(string json, string what)
    {
        ScriptEnvelope<T>? envelope;

        try
        {
            envelope = JsonSerializer.Deserialize<ScriptEnvelope<T>>(json, SerializerOptions);
        }
        catch (JsonException ex)
        {
            throw new GroupPolicyException(
                GroupPolicyErrorCategory.UnexpectedOutput,
                $"{what} returned output that was not valid JSON.",
                Truncate(json),
                ex);
        }

        if (envelope is null)
        {
            throw new GroupPolicyException(
                GroupPolicyErrorCategory.UnexpectedOutput,
                $"{what} returned no output.");
        }

        if (!envelope.Ok)
        {
            throw ToException(envelope.Error);
        }

        if (envelope.Data is null)
        {
            throw new GroupPolicyException(
                GroupPolicyErrorCategory.UnexpectedOutput,
                $"{what} reported success but returned no data.");
        }

        return envelope.Data;
    }

    public static GroupPolicyException ToException(ScriptError? error)
    {
        var category = error?.Category switch
        {
            "ModuleMissing" => GroupPolicyErrorCategory.ModuleMissing,
            "DomainUnavailable" => GroupPolicyErrorCategory.DomainUnavailable,
            "AccessDenied" => GroupPolicyErrorCategory.AccessDenied,
            "UnexpectedOutput" => GroupPolicyErrorCategory.UnexpectedOutput,
            "Timeout" => GroupPolicyErrorCategory.Timeout,
            _ => GroupPolicyErrorCategory.Unknown,
        };

        return new GroupPolicyException(
            category,
            error?.Message ?? "The script reported an unspecified failure.",
            error?.Detail);
    }

    private static string Truncate(string value) =>
        value.Length <= 2000 ? value : value[..2000] + "…";
}
