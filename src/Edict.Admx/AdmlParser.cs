using System.Xml.Linq;
using Edict.Admx.Model;

namespace Edict.Admx;

/// <summary>
/// Reads a single .adml file: the localized string table, and the presentation
/// table that supplies labels and defaults for a policy's inputs.
/// </summary>
public static class AdmlParser
{
    /// <summary>
    /// Presentation elements that carry a refId. Each maps to an ADMX element of the
    /// same id. Anything else in a presentation (plain text, spacers) is layout only.
    /// </summary>
    private static readonly string[] LabelledItems =
    [
        "decimalTextBox",
        "longDecimalTextBox",
        "textBox",
        "comboBox",
        "checkBox",
        "dropdownList",
        "listBox",
        "multiTextBox",
    ];

    public static AdmlDocument Parse(string fileName, Stream stream) =>
        Parse(fileName, XDocument.Load(stream, LoadOptions.None));

    public static AdmlDocument Parse(string fileName, XDocument document)
    {
        var root = document.Root
            ?? throw new AdmxParseException(fileName, "The file has no root element.");

        // As with .admx, Microsoft ships these under more than one root namespace and
        // sometimes under none. Take the root's own namespace rather than matching a
        // hard-coded one. See the note in AdmxParser.
        if (root.Name.LocalName != "policyDefinitionResources")
        {
            throw new AdmxParseException(
                fileName,
                $"Expected a policyDefinitionResources root element but found '{root.Name.LocalName}'.");
        }

        var ns = root.Name.Namespace;
        var resources = root.Element(ns + "resources");

        var strings = new Dictionary<string, string>(StringComparer.Ordinal);
        var stringTable = resources?.Element(ns + "stringTable");

        if (stringTable is not null)
        {
            foreach (var entry in stringTable.Elements(ns + "string"))
            {
                var id = entry.Attribute("id")?.Value;
                if (id is not null)
                {
                    // Explain text is authored with significant line breaks but
                    // incidental indentation. Trim the edges, keep the middle.
                    strings[id] = entry.Value.Trim();
                }
            }
        }

        var presentations = new Dictionary<string, AdmlPresentation>(StringComparer.Ordinal);
        var presentationTable = resources?.Element(ns + "presentationTable");

        if (presentationTable is not null)
        {
            foreach (var entry in presentationTable.Elements(ns + "presentation"))
            {
                var id = entry.Attribute("id")?.Value;
                if (id is null)
                {
                    continue;
                }

                presentations[id] = new AdmlPresentation(id, ParsePresentationItems(entry, ns));
            }
        }

        return new AdmlDocument
        {
            FileName = fileName,
            Strings = strings,
            Presentations = presentations,
        };
    }

    private static Dictionary<string, AdmlPresentationItem> ParsePresentationItems(XElement presentation, XNamespace ns)
    {
        var items = new Dictionary<string, AdmlPresentationItem>(StringComparer.Ordinal);

        foreach (var element in presentation.Elements())
        {
            if (!LabelledItems.Contains(element.Name.LocalName, StringComparer.Ordinal))
            {
                continue;
            }

            var refId = element.Attribute("refId")?.Value;
            if (refId is null)
            {
                continue;
            }

            items[refId] = new AdmlPresentationItem(
                refId,
                ReadLabel(element, ns),
                ReadDefault(element, ns));
        }

        return items;
    }

    /// <summary>
    /// Most presentation elements carry their label as their own text. textBox and
    /// listBox instead nest it in a &lt;label&gt; child.
    /// </summary>
    private static string? ReadLabel(XElement element, XNamespace ns)
    {
        var nested = element.Element(ns + "label");
        if (nested is not null)
        {
            return Blank(nested.Value.Trim());
        }

        // Take only direct text so a nested defaultValue does not leak into the label.
        var text = string.Concat(element.Nodes().OfType<XText>().Select(t => t.Value)).Trim();
        return Blank(text);
    }

    private static string? ReadDefault(XElement element, XNamespace ns)
    {
        // Attribute form: decimalTextBox defaultValue, checkBox defaultChecked,
        // dropdownList defaultItem.
        var attribute = element.Attribute("defaultValue")?.Value
            ?? element.Attribute("defaultChecked")?.Value
            ?? element.Attribute("defaultItem")?.Value;

        if (attribute is not null)
        {
            return attribute;
        }

        var nested = element.Element(ns + "defaultValue");
        return nested is not null ? Blank(nested.Value.Trim()) : null;
    }

    private static string? Blank(string value) => value.Length == 0 ? null : value;
}
