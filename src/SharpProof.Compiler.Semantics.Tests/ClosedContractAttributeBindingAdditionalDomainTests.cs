using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Compiler.Semantics.Test;

[TestFixture]
internal sealed class ClosedContractAttributeBindingAdditionalDomainTests
{
    private static readonly ImmutableArray<string> MarkerNames = ["MarkerAttribute", "PositiveAttribute"];

    [TestCase("NonNull", "string", ContractBindingFailure.UnsupportedExpression)]
    [TestCase("Positive", "int", ContractBindingFailure.UnsupportedExpression)]
    [TestCase("InRange(-2L, 2L)", "int", ContractBindingFailure.UnsupportedExpression)]
    public void EveryRealClosedAttributeFamilyRejectsAValidBooleanIrValue(
        string attributeText,
        string sourceType,
        ContractBindingFailure expectedFailure
    )
    {
        ArgumentNullException.ThrowIfNull(attributeText);
        ArgumentNullException.ThrowIfNull(sourceType);

        var compilation = CreateParameterCompilation(attributeText, sourceType);
        var api = ContractApiSymbols.TryCreate(compilation)!;
        var parameter = GetMethod(compilation, "Read").Parameters.Single();
        var attributes = parameter.GetAttributes();

        Assert.That(attributes, Has.Length.EqualTo(1));
        Assert.That(attributes[0].ApplicationSyntaxReference, Is.Not.Null);

        var factory = new IrFactory();
        var variable = factory.CreateVariable("legalBoolean", factory.BooleanType);
        var value = factory.Variable(variable);
        var valueRequests = 0;
        var operationCalls = 0;
        var result = ClosedContractAttributeBinding.BindValue(
            factory,
            api.Selections,
            attributes,
            parameter.Type,
            parameter.RefKind,
            () =>
            {
                valueRequests++;
                return value;
            },
            parameter.Name,
            BoundContractKind.Requires,
            syntax =>
            {
                operationCalls++;
                return factory.CreateOperation("held-boolean-projection");
            }
        );

        Assert.That(factory.GetTypeInfo(value.Type).Kind, Is.EqualTo(IrTypeKind.Boolean));
        Assert.That(result.Failure, Is.EqualTo(expectedFailure));
        Assert.That(result.Clauses, Is.Empty);
        Assert.That(valueRequests, Is.EqualTo(1));
        Assert.That(operationCalls, Is.Zero);
    }

    [TestCase("NonNull", "string")]
    [TestCase("Positive", "int")]
    [TestCase("InRange(1L, 3L)", "int")]
    public void MissingLegalIrValueFailsClosedForRealAnnotations(string attributeText, string sourceType)
    {
        ArgumentNullException.ThrowIfNull(attributeText);
        ArgumentNullException.ThrowIfNull(sourceType);

        var compilation = CreateParameterCompilation(attributeText, sourceType);
        var api = ContractApiSymbols.TryCreate(compilation)!;
        var parameter = GetMethod(compilation, "Read").Parameters.Single();
        var valueRequests = 0;
        var operationCalls = 0;
        var factory = new IrFactory();
        var result = ClosedContractAttributeBinding.BindValue(
            factory,
            api.Selections,
            parameter.GetAttributes(),
            parameter.Type,
            parameter.RefKind,
            () =>
            {
                valueRequests++;
                return null;
            },
            parameter.Name,
            BoundContractKind.Requires,
            syntax =>
            {
                operationCalls++;
                return factory.CreateOperation("held-missing-value");
            }
        );

        Assert.That(result.Failure, Is.EqualTo(ContractBindingFailure.InvalidClosedAttribute));
        Assert.That(result.Clauses, Is.Empty);
        Assert.That(valueRequests, Is.EqualTo(1));
        Assert.That(operationCalls, Is.Zero);
    }

    [Test]
    public void OutParameterIsRejectedBeforeRequestingItsIrValue()
    {
        var compilation = TestCompilation.Create(
            "ClosedAttributeOutParameter",
            """
            using SharpProof.Attributes;
            public static class Target {
                public static void Read([Positive] out int value) { value = 0; }
            }
            """
        );
        var api = ContractApiSymbols.TryCreate(compilation)!;
        var parameter = GetMethod(compilation, "Read").Parameters.Single();

        Assert.That(parameter.RefKind, Is.EqualTo(RefKind.Out));

        var factory = new IrFactory();
        var variable = factory.CreateVariable("entry", factory.IntegerType);
        var value = factory.Variable(variable);
        var valueRequests = 0;
        var operationCalls = 0;
        var result = ClosedContractAttributeBinding.BindValue(
            factory,
            api.Selections,
            parameter.GetAttributes(),
            parameter.Type,
            parameter.RefKind,
            () =>
            {
                valueRequests++;
                return value;
            },
            parameter.Name,
            BoundContractKind.Requires,
            syntax =>
            {
                operationCalls++;
                return factory.CreateOperation("held-out-parameter");
            }
        );

        Assert.That(result.Failure, Is.EqualTo(ContractBindingFailure.InvalidClosedAttribute));
        Assert.That(result.Clauses, Is.Empty);
        Assert.That(valueRequests, Is.Zero);
        Assert.That(operationCalls, Is.Zero);
    }

    [Test]
    public void RealNonContractMarkerIsSkippedAroundAClosedAnnotation()
    {
        var compilation = TestCompilation.Create(
            "ClosedAttributeMarker",
            """
            using System;
            using SharpProof.Attributes;
            public sealed class MarkerAttribute : Attribute { }
            public static class Target {
                public static void Read([Marker, Positive] int value) { }
            }
            """
        );
        var api = ContractApiSymbols.TryCreate(compilation)!;
        var parameter = GetMethod(compilation, "Read").Parameters.Single();
        var attributes = parameter.GetAttributes();

        Assert.That(attributes.Select(static attribute => attribute.AttributeClass!.Name), Is.EqualTo(MarkerNames));

        var factory = new IrFactory();
        var variable = factory.CreateVariable("value", factory.IntegerType);
        var value = factory.Variable(variable);
        var valueRequests = 0;
        var operationSiteBuilder = ImmutableArray.CreateBuilder<SyntaxNode?>();
        var result = ClosedContractAttributeBinding.BindValue(
            factory,
            api.Selections,
            attributes,
            parameter.Type,
            parameter.RefKind,
            () =>
            {
                valueRequests++;
                return value;
            },
            parameter.Name,
            BoundContractKind.Requires,
            syntax =>
            {
                operationSiteBuilder.Add(syntax);
                return factory.CreateOperation("held-marker-control");
            }
        );
        var operationSites = operationSiteBuilder.ToImmutable();

        Assert.That(result.Failure, Is.EqualTo(ContractBindingFailure.None));
        Assert.That(result.Clauses, Has.Length.EqualTo(1));
        Assert.That(result.Clauses[0].DiagnosticText, Is.EqualTo("[Positive] value"));
        Assert.That(result.Clauses[0].SourceSyntax, Is.Not.Null);
        Assert.That(valueRequests, Is.EqualTo(1));
        Assert.That(operationSites, Has.Length.EqualTo(1));
        Assert.That(operationSites[0], Is.Not.Null);

        var interpreter = new IrInterpreter(factory);
        var negative = global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(
            variable,
            factory.CreateIntegerValue(factory.IntegerType, -1)
        );
        var positive = global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(
            variable,
            factory.CreateIntegerValue(factory.IntegerType, 2)
        );

        Assert.That(interpreter.Evaluate(result.Clauses[0].Condition, negative).Value!.Boolean, Is.False);
        Assert.That(interpreter.Evaluate(result.Clauses[0].Condition, positive).Value!.Boolean, Is.True);
    }

    [TestCase("text")]
    [TestCase("count")]
    public void MetadataAttributesWithoutSourceSyntaxAreRejected(string parameterName)
    {
        ArgumentNullException.ThrowIfNull(parameterName);

        var (consumer, method) = CreateMetadataConsumer();
        var api = ContractApiSymbols.TryCreate(consumer)!;
        var parameter = method.Parameters.Single(candidate => candidate.Name == parameterName);
        var attributes = parameter.GetAttributes();

        Assert.That(attributes, Is.Not.Empty);
        Assert.That(attributes.All(static attribute => attribute.ApplicationSyntaxReference is null), Is.True);

        var factory = new IrFactory();
        var type = parameterName == "text" ? factory.StringType : factory.IntegerType;
        var variable = factory.CreateVariable(parameter.Name, type);
        var value = factory.Variable(variable);
        var valueRequests = 0;
        var operationCalls = 0;
        var result = ClosedContractAttributeBinding.BindValue(
            factory,
            api.Selections,
            attributes,
            parameter.Type,
            parameter.RefKind,
            () =>
            {
                valueRequests++;
                return value;
            },
            parameter.Name,
            BoundContractKind.Requires,
            syntax =>
            {
                operationCalls++;
                return factory.CreateOperation("held-metadata-attribute");
            }
        );

        Assert.That(result.Failure, Is.EqualTo(ContractBindingFailure.InvalidClosedAttribute));
        Assert.That(result.Clauses, Is.Empty);
        Assert.That(valueRequests, Is.Zero);
        Assert.That(operationCalls, Is.Zero);
    }

    private static CSharpCompilation CreateParameterCompilation(string attributeText, string sourceType)
    {
        System.ArgumentNullException.ThrowIfNull(attributeText);
        System.ArgumentNullException.ThrowIfNull(sourceType);
        return TestCompilation.Create(
            "ClosedAttributeParameterDomain",
            $$"""
            using SharpProof.Attributes;
            public static class Target {
                public static void Read([{{attributeText}}] {{sourceType}} value) { }
            }
            """
        );
    }

    // An attribute read from another assembly has no source text, so the display is built from what
    // the validation knows: the range's bounds, or the attribute's name, followed by the value.
    [Test]
    public void MetadataAttributeDisplayIsBuiltFromTheValidationAndBoundedByTheDisplayLimit()
    {
        var (consumer, method) = CreateMetadataConsumer();
        var api = ContractApiSymbols.TryCreate(consumer)!;
        var parameter = method.Parameters.Single(static candidate => candidate.Name == "count");
        string Display(string attributeName, string valueName)
        {
            var attribute = parameter.GetAttributes().Single(candidate => candidate.AttributeClass!.Name == attributeName);
            var validation = ClosedContractAttributeValidator.Validate(
                attribute,
                parameter.Type,
                parameter.RefKind,
                api.Selections,
                includeUnsigned64: true
            );
            return ClosedContractAttributeBinding.FormatDiagnosticText(attribute, validation, valueName);
        }
        var limit = ClosedContractAttributeBinding.MaximumDiagnosticConditionLength;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Display("InRangeAttribute", "count"), Is.EqualTo("[InRange(1, 3)] count"));
            Assert.That(Display("PositiveAttribute", "count"), Is.EqualTo("[Positive] count"));
            // The text, a separator and the name fit exactly at the limit and not one character past it.
            Assert.That(Display("PositiveAttribute", new string('n', limit - "[Positive]".Length - 1)), Has.Length.EqualTo(limit));
            Assert.That(
                Display("PositiveAttribute", new string('n', limit - "[Positive]".Length)),
                Is.EqualTo("[condition exceeds the display limit]")
            );
            Assert.That(Display("InRangeAttribute", new string('n', limit)), Is.EqualTo("[condition exceeds the display limit]"));
        }
    }

    private static (CSharpCompilation Consumer, IMethodSymbol Method) CreateMetadataConsumer()
    {
        var library = TestCompilation.Create(
            "ClosedAttributeMetadataLibrary",
            """
            using SharpProof.Attributes;
            public static class Library {
                public static void Read([NonNull] string text, [Positive, InRange(1L, 3L)] int count) { }
            }
            """
        );
        using var image = new MemoryStream();
        var emit = library.Emit(image);
        Assert.That(
            emit.Success,
            Is.True,
            string.Join(
                System.Environment.NewLine,
                emit.Diagnostics.Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            )
        );

        var consumer = TestCompilation
            .Create("ClosedAttributeMetadataConsumer", "public static class Consumer {}")
            .AddReferences(MetadataReference.CreateFromImage(ImmutableArray.Create(image.GetBuffer(), 0, checked((int)image.Length))));
        TestCompilation.AssertNoErrors(consumer);
        var method = consumer.GetTypeByMetadataName("Library")!.GetMembers("Read").OfType<IMethodSymbol>().Single();
        return (consumer, method);
    }

    private static IMethodSymbol GetMethod(CSharpCompilation compilation, string name)
    {
        System.ArgumentNullException.ThrowIfNull(compilation);
        System.ArgumentNullException.ThrowIfNull(name);
        using var image = new MemoryStream();
        Assert.That(compilation.Emit(image).Success, Is.True);
        var method = compilation.GetTypeByMetadataName("Target")!.GetMembers(name).OfType<IMethodSymbol>().Single();
        Assert.That(SymbolEqualityComparer.Default.Equals(method.ContainingAssembly, compilation.Assembly), Is.True);
        return method;
    }
}
