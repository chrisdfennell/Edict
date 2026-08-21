using Edict.Admx.Model;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Edict.Admx;

/// <summary>
/// Reads a policy definitions folder — the domain Central Store, or the local
/// store as a fallback — and produces a resolved catalog.
/// </summary>
public sealed class PolicyDefinitionsLoader
{
    private readonly ILogger<PolicyDefinitionsLoader> _logger;

    public PolicyDefinitionsLoader(ILogger<PolicyDefinitionsLoader>? logger = null) =>
        _logger = logger ?? NullLogger<PolicyDefinitionsLoader>.Instance;

    /// <summary>The Central Store path for a domain, which is where GPMC looks first.</summary>
    public static string CentralStorePath(string domain) =>
        $@"\\{domain}\SYSVOL\{domain}\Policies\PolicyDefinitions";

    public static string LocalStorePath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "PolicyDefinitions");

    /// <summary>
    /// Chooses the Central Store when it exists and holds definitions, otherwise the
    /// local store. Which one was used is recorded on the catalog, because the two can
    /// disagree and an operator editing against the wrong one gets confusing results.
    /// </summary>
    public string ResolveStorePath(string? domain, out bool isCentralStore)
    {
        if (!string.IsNullOrWhiteSpace(domain))
        {
            var central = CentralStorePath(domain);

            try
            {
                if (Directory.Exists(central) && Directory.EnumerateFiles(central, "*.admx").Any())
                {
                    isCentralStore = true;
                    return central;
                }

                _logger.LogInformation(
                    "No Central Store with policy definitions at {Path}; using the local store.",
                    central);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(
                    ex,
                    "Could not read the Central Store at {Path}; using the local store.",
                    central);
            }
        }

        isCentralStore = false;
        return LocalStorePath();
    }

    /// <summary>
    /// Loads every .admx in <paramref name="storePath"/> with its .adml for
    /// <paramref name="language"/>, falling back to en-US and then to any available
    /// language folder.
    /// </summary>
    public PolicyCatalog Load(string storePath, bool isCentralStore, string language = "en-US")
    {
        if (!Directory.Exists(storePath))
        {
            throw new DirectoryNotFoundException($"No policy definitions folder at '{storePath}'.");
        }

        var resolvedLanguage = ResolveLanguage(storePath, language);
        var problems = new List<CatalogProblem>();
        var pairs = new List<AdmxPair>();

        var files = Directory.EnumerateFiles(storePath, "*.admx").OrderBy(f => f, StringComparer.OrdinalIgnoreCase);

        foreach (var path in files)
        {
            var fileName = Path.GetFileName(path);

            AdmxDocument admx;

            try
            {
                using var stream = File.OpenRead(path);
                admx = AdmxParser.Parse(fileName, stream);
            }
            catch (Exception ex) when (ex is AdmxParseException or System.Xml.XmlException or IOException)
            {
                // One bad file must not cost the operator the whole catalogue.
                problems.Add(new CatalogProblem(CatalogProblemSeverity.Error, fileName, ex.Message));
                _logger.LogWarning(ex, "Skipped {File}", fileName);
                continue;
            }

            pairs.Add(new AdmxPair(admx, LoadAdml(storePath, resolvedLanguage, fileName, problems)));
        }

        _logger.LogInformation(
            "Loaded {FileCount} ADMX files from {Path} ({Language})",
            pairs.Count,
            storePath,
            resolvedLanguage);

        return new PolicyCatalogBuilder()
            .Build(pairs, storePath, isCentralStore, resolvedLanguage, problems);
    }

    private AdmlDocument? LoadAdml(
        string storePath,
        string language,
        string admxFileName,
        List<CatalogProblem> problems)
    {
        var admlName = Path.ChangeExtension(admxFileName, ".adml");
        var admlPath = Path.Combine(storePath, language, admlName);

        if (!File.Exists(admlPath))
        {
            problems.Add(new CatalogProblem(
                CatalogProblemSeverity.Warning,
                admxFileName,
                $"No '{admlName}' in the '{language}' folder, so this file's settings show " +
                "their internal names instead of display names."));
            return null;
        }

        try
        {
            using var stream = File.OpenRead(admlPath);
            return AdmlParser.Parse(admlName, stream);
        }
        catch (Exception ex) when (ex is AdmxParseException or System.Xml.XmlException or IOException)
        {
            problems.Add(new CatalogProblem(CatalogProblemSeverity.Error, admlName, ex.Message));
            _logger.LogWarning(ex, "Skipped {File}", admlName);
            return null;
        }
    }

    private string ResolveLanguage(string storePath, string requested)
    {
        if (Directory.Exists(Path.Combine(storePath, requested)))
        {
            return requested;
        }

        const string fallback = "en-US";

        if (!string.Equals(requested, fallback, StringComparison.OrdinalIgnoreCase)
            && Directory.Exists(Path.Combine(storePath, fallback)))
        {
            _logger.LogWarning(
                "No '{Requested}' language folder in {Path}; falling back to {Fallback}.",
                requested,
                storePath,
                fallback);
            return fallback;
        }

        // Last resort: any language folder that actually contains .adml files.
        var any = Directory.EnumerateDirectories(storePath)
            .FirstOrDefault(d => Directory.EnumerateFiles(d, "*.adml").Any());

        if (any is not null)
        {
            var name = Path.GetFileName(any);
            _logger.LogWarning(
                "No '{Requested}' or '{Fallback}' language folder in {Path}; using {Actual}.",
                requested,
                fallback,
                storePath,
                name);
            return name;
        }

        return requested;
    }
}
