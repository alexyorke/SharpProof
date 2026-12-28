using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Xml.Linq;
using NUnit.Framework;
using SharpProof.Attributes;

namespace SharpProof.Attributes.Test;

[TestFixture]
[SuppressMessage(
    "Performance",
    "CA1812:Avoid uninstantiated internal classes",
    Justification = "NUnit instantiates test fixtures through reflection.")]
internal sealed class PublicApiDocumentationTests
{
    [Test]
    public async Task IntelliSenseFileExactlyDocumentsTheSupportedPublicApi()
    {
        var documentedBuilder = ImmutableDictionary.CreateBuilder<string, XElement>(StringComparer.Ordinal);
        foreach (var element in XDocument.Parse(await File.ReadAllTextAsync(GetDocumentationPath(), TestContext.CurrentContext.CancellationToken)).Descendants("member"))
        {
            var name = (string?)element.Attribute("name") ??
                throw new InvalidOperationException("A documentation member has no name.");
            if (!documentedBuilder.TryAdd(name, element))
            {
                throw new ArgumentException("An item with the same key has already been added. Key: " + name);
            }
        }
        var documented = documentedBuilder.ToImmutable();
        var expected = GetPublicApiMembers();

        Assert.That(
            documented.Keys,
            Is.EquivalentTo(expected.Keys),
            "The IntelliSense XML member set must exactly match the supported " +
            "SharpProof.Attributes public surface.");

        foreach (var (id, member) in expected)
        {
            var element = documented[id];
            Assert.That(
                element.Element("summary")?.Value,
                Is.Not.Null.And.Not.Empty,
                id + " must have a nonempty summary.");
            foreach (var parameter in GetParameters(member))
            {
                AssertNamedElement(element, "param", parameter.Name!, id);
            }
            if (member is MethodInfo method)
            {
                foreach (var argument in method.GetGenericArguments())
                {
                    AssertNamedElement(element, "typeparam", argument.Name, id);
                }

                if (method.ReturnType != typeof(void))
                {
                    Assert.That(
                        element.Element("returns")?.Value,
                        Is.Not.Null.And.Not.Empty,
                        id + " must document its return value.");
                }
            }
            if (member is PropertyInfo)
            {
                Assert.That(
                    element.Element("value")?.Value,
                    Is.Not.Null.And.Not.Empty,
                    id + " must document its property value.");
            }
        }
    }

    private static ImmutableSortedDictionary<string, MemberInfo> GetPublicApiMembers()
    {
        var result = ImmutableSortedDictionary.CreateBuilder<string, MemberInfo>(StringComparer.Ordinal);
        void AddMember(string key, MemberInfo member)
        {
            ArgumentNullException.ThrowIfNull(key);
            ArgumentNullException.ThrowIfNull(member);
            if (!result.TryAdd(key, member))
            {
                throw new ArgumentException("An item with the same key has already been added. Key: " + key);
            }
        }
        foreach (var type in typeof(Contract).Assembly.GetExportedTypes())
        {
            AddMember("T:" + GetTypeName(type), type);
            foreach (var constructor in type.GetConstructors(
                         BindingFlags.Public |
                         BindingFlags.Instance |
                         BindingFlags.DeclaredOnly))
            {
                AddMember(GetMethodId(constructor), constructor);
            }
            foreach (var method in type.GetMethods(
                         BindingFlags.Public |
                         BindingFlags.Static |
                         BindingFlags.Instance |
                         BindingFlags.DeclaredOnly))
            {
                if (!method.IsSpecialName)
                {
                    AddMember(GetMethodId(method), method);
                }
            }
            foreach (var property in type.GetProperties(
                         BindingFlags.Public |
                         BindingFlags.Static |
                         BindingFlags.Instance |
                         BindingFlags.DeclaredOnly))
            {
                AddMember(
                    "P:" + GetTypeName(type) + "." + property.Name,
                    property);
            }
            foreach (var field in type.GetFields(
                         BindingFlags.Public |
                         BindingFlags.Static |
                         BindingFlags.DeclaredOnly))
            {
                AddMember(
                    "F:" + GetTypeName(type) + "." + field.Name,
                    field);
            }
        }
        return result.ToImmutable();
    }

    private static string GetMethodId(MethodBase method)
    {
        var declaringType = method.DeclaringType ??
            throw new InvalidOperationException(
                "A public method has no declaring type.");
        var name = method.IsConstructor ? "#ctor" : method.Name;
        if (method.IsGenericMethodDefinition)
        {
            name += "``" + method.GetGenericArguments().Length;
        }

        var parameters = method.GetParameters().ToImmutableArray();
        var parameterList = parameters.Length == 0
            ? string.Empty
            : "(" + string.Join(
                ",",
                parameters.Select(static parameter =>
                    GetParameterTypeName(parameter.ParameterType))) + ")";
        return "M:" + GetTypeName(declaringType) + "." + name + parameterList;
    }

    private static string GetTypeName(Type type)
    {
        System.ArgumentNullException.ThrowIfNull(type);
        return (type.FullName ?? type.Name).Replace('+', '.');
    }

    private static string GetParameterTypeName(Type type)
    {
        System.ArgumentNullException.ThrowIfNull(type);
        // A documentation ID writes a ref or out parameter's type with a
        // trailing @.
        if (type.IsByRef)
        {
            return GetParameterTypeName(type.GetElementType()!) + "@";
        }
        return type.IsArray
            ? GetParameterTypeName(type.GetElementType()!) + "[]"
            : type.IsGenericParameter
                ? (type.DeclaringMethod == null ? "`" : "``") +
                    type.GenericParameterPosition
                : GetTypeName(type);
    }

    private static ImmutableArray<ParameterInfo> GetParameters(MemberInfo member)
    {
        System.ArgumentNullException.ThrowIfNull(member);
        return member is MethodBase method ? method.GetParameters().ToImmutableArray() : [];
    }

    private static void AssertNamedElement(
        XElement member,
        string elementName,
        string name,
        string id)
    {
        System.ArgumentNullException.ThrowIfNull(elementName);
        System.ArgumentNullException.ThrowIfNull(id);
        System.ArgumentNullException.ThrowIfNull(member);
        System.ArgumentNullException.ThrowIfNull(name);
        Assert.That(
            member.Elements(elementName).Any(element =>
                string.Equals(
                    (string?)element.Attribute("name"),
                    name,
                    StringComparison.Ordinal) &&
                !string.IsNullOrWhiteSpace(element.Value)),
            Is.True,
            id + " must document " + elementName + " '" + name + "'.");
    }

    private static string GetDocumentationPath()
    {
        var candidate = Path.Combine(
            AppContext.BaseDirectory,
            "SharpProof.Attributes.xml");
        if (File.Exists(candidate))
        {
            return candidate;
        }
        throw new InvalidOperationException(
            "Could not find generated SharpProof.Attributes.xml.");
    }
}
