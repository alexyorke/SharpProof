using System.Xml;
using System.Xml.Linq;

namespace SharpProof.Analyzer;

// The normalized documentation text that a review sidecar entry is keyed by. The
// analyzer reads no sentence from it. It only locates the text a person reviewed, so
// an accepted claim applies to exactly the words it was proposed from.
internal static class DocumentationText
{
    // Subject key for the <returns> text. A parameter name can never equal it, since
    // it is not a valid C# identifier.
    internal const string ReturnKey = "<return>";

    // The normalized text of one parameter, or null when there is none.
    internal static string? ParameterText(string documentationXml, string name)
    {
        documentationXml = RepositoryParameterGuard.NotNull(documentationXml, nameof(documentationXml));
        name = RepositoryParameterGuard.NotNull(name, nameof(name));
        var member = Parse(documentationXml);
        var parameter = member?.Elements("param").FirstOrDefault(element => (string?)element.Attribute("name") == name);
        return parameter is null ? null : Nonempty(Normalize(parameter.Value));
    }

    // The normalized text of the <returns> element, or null when there is none.
    internal static string? ReturnText(string documentationXml)
    {
        documentationXml = RepositoryParameterGuard.NotNull(documentationXml, nameof(documentationXml));
        var returns = Parse(documentationXml)?.Elements("returns").FirstOrDefault();
        return returns is null ? null : Nonempty(Normalize(returns.Value));
    }

    // The normalized text of a property's summary, value and remarks, in document
    // order, or null when it has none of them.
    internal static string? DescriptionText(string documentationXml)
    {
        documentationXml = RepositoryParameterGuard.NotNull(documentationXml, nameof(documentationXml));
        var member = Parse(documentationXml);
        if (member is null)
        {
            return null;
        }

        var texts = member.Elements()
            .Where(static element => element.Name.LocalName is "summary" or "value" or "remarks")
            .Select(static element => element.Value);
        return Nonempty(Normalize(string.Join(" ", texts)));
    }

    internal static string Normalize(string text)
    {
        text = RepositoryParameterGuard.NotNull(text, nameof(text));
        return string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    private static string? Nonempty(string text)
    {
        return text.Length == 0 ? null : text;
    }

    // Malformed or empty XML has no text.
    private static XElement? Parse(string documentationXml)
    {
        if (string.IsNullOrWhiteSpace(documentationXml))
        {
            return null;
        }

        try
        {
            return XElement.Parse(documentationXml);
        }
        catch (XmlException)
        {
            return null;
        }
    }
}
