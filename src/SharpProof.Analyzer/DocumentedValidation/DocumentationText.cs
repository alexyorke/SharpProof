using System.Xml;
using System.Xml.Linq;

namespace SharpProof.Analyzer;

internal static class DocumentationText
{
    internal const string ReturnKey = "<return>";

    internal static string? ParameterText(XElement? member, string name)
    {
        name = RepositoryParameterGuard.NotNull(name, nameof(name));
        var parameter = member?.Elements("param").FirstOrDefault(element => (string?)element.Attribute("name") == name);
        return parameter is null ? null : Nonempty(Normalize(parameter.Value));
    }

    internal static string? ReturnText(XElement? member)
    {
        var returns = member?.Elements("returns").FirstOrDefault();
        return returns is null ? null : Nonempty(Normalize(returns.Value));
    }

    internal static string? DescriptionText(string documentationXml)
    {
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

    internal static XElement? Parse(string documentationXml)
    {
        documentationXml = RepositoryParameterGuard.NotNull(documentationXml, nameof(documentationXml));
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
