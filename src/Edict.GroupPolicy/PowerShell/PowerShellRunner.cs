using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Edict.GroupPolicy.PowerShell;

/// <summary>
/// Runs an embedded Windows PowerShell 5.1 script and returns its raw stdout.
///
/// This is the only place in Edict that starts a PowerShell process, and the
/// scripts are the only PowerShell that exists. See DECISIONS.md D6.
/// </summary>
public sealed partial class PowerShellRunner
{
    // CreateProcess caps the whole command line at 32767 characters. Base64 of
    // UTF-16 runs about 2.7x the script's character count, so we stop well short
    // rather than let Windows truncate a script into something that parses but
    // does something else. Past this the script is staged to a file (see
    // StageScript) instead of being passed on the command line.
    private const int MaxEncodedCommandLength = 24_000;

    private static readonly Assembly ScriptAssembly = typeof(PowerShellRunner).Assembly;

    private readonly GroupPolicyOptions _options;
    private readonly ILogger<PowerShellRunner> _logger;

    public PowerShellRunner(IOptions<GroupPolicyOptions> options, ILogger<PowerShellRunner> logger)
    {
        _options = options.Value;
        _logger = logger;
    }

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9]*$", RegexOptions.CultureInvariant)]
    private static partial Regex ParameterNamePattern();

    public async Task<string> RunAsync(
        string scriptName,
        IReadOnlyDictionary<string, string?>? parameters = null,
        CancellationToken cancellationToken = default)
    {
        var command = BuildPrelude(parameters) + LoadScript(scriptName);
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(command));

        // Scripts that outgrow the command line are staged to a file and run with
        // -File. Same script, same prelude, different delivery.
        var staged = encoded.Length > MaxEncodedCommandLength
            ? StageScript(scriptName, command)
            : null;

        if (staged is not null)
        {
            _logger.LogDebug(
                "{Script} is {Length} characters encoded, past the {Limit} command-line budget; "
                + "staged to {Path}",
                scriptName,
                encoded.Length,
                MaxEncodedCommandLength,
                staged);
        }

        try
        {
            return await RunAsync(scriptName, encoded, staged, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            CleanUp(staged);
        }
    }

    private async Task<string> RunAsync(
        string scriptName,
        string encoded,
        string? stagedPath,
        CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _options.PowerShellPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            // PowerShell 5.1 writes redirected output in the console code page unless
            // told otherwise; the scripts set OutputEncoding to UTF-8 to match this.
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };

        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-NoLogo");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");

        if (stagedPath is null)
        {
            psi.ArgumentList.Add("-EncodedCommand");
            psi.ArgumentList.Add(encoded);
        }
        else
        {
            psi.ArgumentList.Add("-File");
            psi.ArgumentList.Add(stagedPath);
        }

        using var process = new Process { StartInfo = psi };

        var stopwatch = Stopwatch.StartNew();
        try
        {
            process.Start();
        }
        catch (Win32Exception ex)
        {
            throw new GroupPolicyException(
                GroupPolicyErrorCategory.PowerShellUnavailable,
                $"Could not start Windows PowerShell at '{_options.PowerShellPath}'.",
                ex.Message,
                ex);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(_options.TimeoutSeconds));

        var stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);

        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            TryKill(process);
            throw new GroupPolicyException(
                GroupPolicyErrorCategory.Timeout,
                $"'{scriptName}' did not finish within {_options.TimeoutSeconds} seconds and was stopped.");
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            throw;
        }

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);

        _logger.LogDebug(
            "{Script} exited with {ExitCode} in {ElapsedMs} ms",
            scriptName,
            process.ExitCode,
            stopwatch.ElapsedMilliseconds);

        // A non-zero exit with a well-formed failure envelope on stdout is the
        // scripts' normal way of reporting a handled error, so it is not treated
        // as a failure here. Callers classify the envelope. Only a non-zero exit
        // with nothing usable on stdout is a runner-level failure.
        if (process.ExitCode != 0 && string.IsNullOrWhiteSpace(stdout))
        {
            throw new GroupPolicyException(
                GroupPolicyErrorCategory.Unknown,
                $"'{scriptName}' failed with exit code {process.ExitCode} and produced no output.",
                string.IsNullOrWhiteSpace(stderr) ? null : stderr);
        }

        if (!string.IsNullOrWhiteSpace(stderr))
        {
            _logger.LogWarning("{Script} wrote to stderr: {Stderr}", scriptName, stderr);
        }

        return stdout;
    }

    /// <summary>
    /// Writes the script and its prelude to a private file so it can be run with
    /// <c>-File</c> instead of on the command line.
    /// </summary>
    /// <remarks>
    /// The BOM is not optional. Windows PowerShell 5.1 reads a file with no byte
    /// order mark as ANSI, which mangles every non-ASCII character in it — the
    /// scripts' em-dashes among them (this already bit us once, in the shipped
    /// deployment scripts).
    ///
    /// Each run gets its own directory with a random name, and the file is deleted
    /// afterwards. Edict runs as a domain administrator, so the script must not be
    /// written anywhere another user could have pre-planted a link in its place.
    /// </remarks>
    private string StageScript(string scriptName, string command)
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "Edict", "scripts", Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(directory);

            var path = Path.Combine(directory, scriptName);
            File.WriteAllText(path, command, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new GroupPolicyException(
                GroupPolicyErrorCategory.Unknown,
                $"'{scriptName}' is too large to pass on the command line and could not be "
                + $"staged to '{directory}'.",
                ex.Message,
                ex);
        }
    }

    private void CleanUp(string? stagedPath)
    {
        if (stagedPath is null)
        {
            return;
        }

        try
        {
            Directory.Delete(Path.GetDirectoryName(stagedPath)!, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A leftover script in the temp directory is untidy, not dangerous, and
            // failing the operation over it would turn a successful write into a
            // reported failure.
            _logger.LogWarning(ex, "Could not remove the staged script at {Path}", stagedPath);
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // Already gone.
        }
    }

    /// <summary>
    /// Emits <c>$Name = 'value'</c> assignments ahead of the script body. Values are
    /// single-quoted with doubled quotes, which in PowerShell is a literal string
    /// with no expansion — nothing in a value can escape into executable code.
    /// </summary>
    private static string BuildPrelude(IReadOnlyDictionary<string, string?>? parameters)
    {
        if (parameters is null || parameters.Count == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder();

        foreach (var (name, value) in parameters)
        {
            if (!ParameterNamePattern().IsMatch(name))
            {
                throw new ArgumentException(
                    $"'{name}' is not a valid PowerShell parameter name.",
                    nameof(parameters));
            }

            if (value is null)
            {
                builder.Append('$').Append(name).AppendLine(" = $null");
            }
            else
            {
                builder
                    .Append('$').Append(name).Append(" = '")
                    .Append(value.Replace("'", "''", StringComparison.Ordinal))
                    .AppendLine("'");
            }
        }

        return builder.ToString();
    }

    private static string LoadScript(string scriptName)
    {
        var resourceName = $"Edict.GroupPolicy.PowerShell.Scripts.{scriptName}";

        using var stream = ScriptAssembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException(
                $"Embedded script '{resourceName}' was not found. Available: " +
                string.Join(", ", ScriptAssembly.GetManifestResourceNames()));

        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
