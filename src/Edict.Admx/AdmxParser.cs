using System.Globalization;
using System.Xml.Linq;
using Edict.Admx.Model;

namespace Edict.Admx;

/// <summary>
/// Reads a single .admx file into <see cref="AdmxDocument"/>. Does no resolution:
/// display strings stay as "$(string.X)" and category references stay prefixed,
/// because neither can be resolved until every file in the store is loaded.
/// </summary>
public static class AdmxParser
{
    /// <summary>
    /// The namespace the schema documents. Microsoft does not use it consistently —
    /// see <see cref="Parse(string, XDocument)"/> — so this is a default for authoring,
    /// not something to match against.
    /// </summary>
    public static readonly XNamespace Ns =
        "http://schemas.microsoft.com/GroupPolicy/2006/07/PolicyDefinitions";

    public static AdmxDocument Parse(string fileName, Stream stream) =>
        Parse(fileName, XDocument.Load(stream, LoadOptions.None));

    public static AdmxDocument Parse(string fileName, XDocument document)
    {
        var root = document.Root
            ?? throw new AdmxParseException(fileName, "The file has no root element.");

        // Microsoft ships policy definitions under at least three different root
        // namespaces — the documented schemas.microsoft.com one, an older
        // www.microsoft.com variant, and a number of files with no namespace at all
        // (Camera.admx, LAPS.admx, DeliveryOptimization.admx among them). Matching a
        // hard-coded namespace silently drops those files. Take the root's own
        // namespace as authoritative and check only the element name.
        if (root.Name.LocalName != "policyDefinitions")
        {
            throw new AdmxParseException(
                fileName,
                $"Expected a policyDefinitions root element but found '{root.Name.LocalName}'.");
        }

        var ns = root.Name.Namespace;

        var namespaces = root.Element(ns + "policyNamespaces")
            ?? throw new AdmxParseException(fileName, "No policyNamespaces element was declared.");

        var target = namespaces.Element(ns + "target");

        var targetPrefix = target?.Attribute("prefix")?.Value
            ?? throw new AdmxParseException(fileName, "No target namespace prefix was declared.");

        var targetNamespace = target.Attribute("namespace")?.Value
            ?? throw new AdmxParseException(fileName, "No target namespace was declared.");

        var usings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            // A file can refer to its own namespace by its own prefix.
            [targetPrefix] = targetNamespace,
        };

        foreach (var element in namespaces.Elements(ns + "using"))
        {
            var prefix = element.Attribute("prefix")?.Value;
            var value = element.Attribute("namespace")?.Value;

            if (prefix is not null && value is not null)
            {
                usings[prefix] = value;
            }
        }

        return new AdmxDocument
        {
            FileName = fileName,
            TargetPrefix = targetPrefix,
            TargetNamespace = targetNamespace,
            Usings = usings,
            Categories = ParseCategories(root, ns),
            SupportedOn = ParseSupportedOn(root, ns),
            Policies = ParsePolicies(root, ns, fileName),
        };
    }

    private static List<AdmxCategory> ParseCategories(XElement root, XNamespace ns)
    {
        var categories = new List<AdmxCategory>();

        var container = root.Element(ns + "categories");
        if (container is null)
        {
            return categories;
        }

        foreach (var element in container.Elements(ns + "category"))
        {
            var name = element.Attribute("name")?.Value;
            if (name is null)
            {
                continue;
            }

            categories.Add(new AdmxCategory(
                name,
                element.Attribute("displayName")?.Value ?? name,
                element.Element(ns + "parentCategory")?.Attribute("ref")?.Value));
        }

        return categories;
    }

    private static List<AdmxSupportedOn> ParseSupportedOn(XElement root, XNamespace ns)
    {
        var definitions = new List<AdmxSupportedOn>();

        var container = root.Element(ns + "supportedOn")?.Element(ns + "definitions");
        if (container is null)
        {
            return definitions;
        }

        foreach (var element in container.Elements(ns + "definition"))
        {
            var name = element.Attribute("name")?.Value;
            if (name is null)
            {
                continue;
            }

            definitions.Add(new AdmxSupportedOn(
                name,
                element.Attribute("displayName")?.Value ?? name));
        }

        return definitions;
    }

    private static List<AdmxPolicy> ParsePolicies(XElement root, XNamespace ns, string fileName)
    {
        var policies = new List<AdmxPolicy>();

        var container = root.Element(ns + "policies");
        if (container is null)
        {
            return policies;
        }

        foreach (var element in container.Elements(ns + "policy"))
        {
            var name = element.Attribute("name")?.Value;
            if (name is null)
            {
                continue;
            }

            var key = element.Attribute("key")?.Value;
            if (key is null)
            {
                // A policy with no registry key cannot be written or read. Failing the
                // file is better than carrying something that looks configurable and is not.
                throw new AdmxParseException(fileName, $"Policy '{name}' declares no registry key.");
            }

            policies.Add(new AdmxPolicy
            {
                Name = name,
                Class = ParseClass(element.Attribute("class")?.Value),
                DisplayName = element.Attribute("displayName")?.Value ?? name,
                ExplainText = element.Attribute("explainText")?.Value,
                PresentationRef = element.Attribute("presentation")?.Value,
                Key = key,
                ValueName = element.Attribute("valueName")?.Value,
                ParentCategoryRef = element.Element(ns + "parentCategory")?.Attribute("ref")?.Value,
                SupportedOnRef = element.Element(ns + "supportedOn")?.Attribute("ref")?.Value,
                EnabledValue = ParseValue(element.Element(ns + "enabledValue"), ns),
                DisabledValue = ParseValue(element.Element(ns + "disabledValue"), ns),
                EnabledList = ParseValueList(element.Element(ns + "enabledList"), ns),
                DisabledList = ParseValueList(element.Element(ns + "disabledList"), ns),
                Elements = ParseElements(element.Element(ns + "elements"), ns),
            });
        }

        return policies;
    }

    private static PolicyClass ParseClass(string? value) => value switch
    {
        "Machine" => PolicyClass.Machine,
        "User" => PolicyClass.User,
        _ => PolicyClass.Both,
    };

    /// <summary>Reads a value container such as enabledValue, trueValue, or an enum item's value.</summary>
    private static RegistryValue? ParseValue(XElement? container, XNamespace ns)
    {
        if (container is null)
        {
            return null;
        }

        if (container.Element(ns + "delete") is not null)
        {
            return RegistryValue.Delete();
        }

        var number = container.Element(ns + "decimal") ?? container.Element(ns + "longDecimal");
        if (number is not null)
        {
            var raw = number.Attribute("value")?.Value;
            return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? RegistryValue.Number(parsed)
                : null;
        }

        var text = container.Element(ns + "string");
        return text is not null ? RegistryValue.Text(text.Value.Trim()) : null;
    }

    private static List<PolicyRegistryWrite> ParseValueList(XElement? container, XNamespace ns)
    {
        var writes = new List<PolicyRegistryWrite>();

        if (container is null)
        {
            return writes;
        }

        // A list may set a default key that its items inherit.
        var defaultKey = container.Attribute("defaultKey")?.Value;

        foreach (var item in container.Elements(ns + "item"))
        {
            var valueName = item.Attribute("valueName")?.Value;
            var value = ParseValue(item.Element(ns + "value"), ns);

            if (valueName is null || value is null)
            {
                continue;
            }

            writes.Add(new PolicyRegistryWrite(
                item.Attribute("key")?.Value ?? defaultKey,
                valueName,
                value));
        }

        return writes;
    }

    private static List<AdmxElement> ParseElements(XElement? container, XNamespace ns)
    {
        var elements = new List<AdmxElement>();

        if (container is null)
        {
            return elements;
        }

        foreach (var element in container.Elements())
        {
            var kind = element.Name.LocalName switch
            {
                "boolean" => PolicyElementKind.Boolean,
                "decimal" => PolicyElementKind.Decimal,
                "longDecimal" => PolicyElementKind.LongDecimal,
                "text" => PolicyElementKind.Text,
                "multiText" => PolicyElementKind.MultiText,
                "enum" => PolicyElementKind.Enum,
                "list" => PolicyElementKind.List,
                _ => (PolicyElementKind?)null,
            };

            if (kind is null)
            {
                continue;
            }

            var id = element.Attribute("id")?.Value;
            if (id is null)
            {
                continue;
            }

            elements.Add(new AdmxElement
            {
                Id = id,
                Kind = kind.Value,
                ValueName = element.Attribute("valueName")?.Value,
                Key = element.Attribute("key")?.Value,
                Required = ParseBool(element.Attribute("required")?.Value),
                MinValue = ParseLong(element.Attribute("minValue")?.Value),
                MaxValue = ParseLong(element.Attribute("maxValue")?.Value),
                MaxLength = (int?)ParseLong(element.Attribute("maxLength")?.Value),
                Expandable = ParseBool(element.Attribute("expandable")?.Value),
                StoreAsText = ParseBool(element.Attribute("storeAsText")?.Value),
                ExplicitValue = ParseBool(element.Attribute("explicitValue")?.Value),
                ValuePrefix = element.Attribute("valuePrefix")?.Value,
                TrueValue = ParseValue(element.Element(ns + "trueValue"), ns),
                FalseValue = ParseValue(element.Element(ns + "falseValue"), ns),
                TrueList = ParseValueList(element.Element(ns + "trueList"), ns),
                FalseList = ParseValueList(element.Element(ns + "falseList"), ns),
                Items = ParseEnumItems(element, ns),
            });
        }

        return elements;
    }

    private static List<AdmxEnumItem> ParseEnumItems(XElement element, XNamespace ns)
    {
        var items = new List<AdmxEnumItem>();

        foreach (var item in element.Elements(ns + "item"))
        {
            var displayName = item.Attribute("displayName")?.Value;
            var value = ParseValue(item.Element(ns + "value"), ns);

            if (displayName is not null && value is not null)
            {
                items.Add(new AdmxEnumItem(
                    displayName,
                    value,
                    ParseValueList(item.Element(ns + "valueList"), ns)));
            }
        }

        return items;
    }

    private static bool ParseBool(string? value) =>
        string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);

    private static long? ParseLong(string? value) =>
        long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
}

public sealed class AdmxParseException : Exception
{
    public AdmxParseException(string fileName, string message, Exception? inner = null)
        : base($"{fileName}: {message}", inner)
    {
        FileName = fileName;
    }

    public string FileName { get; }
}
