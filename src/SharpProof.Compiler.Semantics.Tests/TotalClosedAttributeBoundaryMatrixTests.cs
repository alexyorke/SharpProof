using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;
using SharpProof.Frontend;
using SharpProof.Ir;

namespace SharpProof.Compiler.Semantics.Test;

[TestFixture]
public sealed class TotalClosedAttributeBoundaryMatrixTests
{
    [TestCase("string?")]
    [TestCase("int[]?")]
    [TestCase("object?")]
    public async Task PublicNotNullBindingRetainsNaturalNullAndNonNullReferenceValues(string typeName)
    {
        ArgumentNullException.ThrowIfNull(typeName);

        var compilation = CreateCompilation(typeName, "NonNull");
        var target = await GetTargetAsync(compilation);
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, target);
        var bound = new TotalContractBinder(compilation, factory).BindTotal(context);

        Assert.That(bound.IsSuccess, Is.True, bound.Failure.ToString());
        Assert.That(bound.Clauses, Has.Length.EqualTo(2));

        var type = factory.GetVariableInfo(context.Parameters[0].Entry).Type;
        object nonNull = typeName switch
        {
            "string?" => "value",
            "int[]?" => new[] { 1 },
            _ => new object(),
        };
        var loadContext = new AssemblyLoadContext("ClosedNotNullBoundary", isCollectible: true);
        try
        {
            using var image = Emit(compilation);
            var runtime = loadContext.LoadFromStream(image).GetType("Target")!.GetMethod("Read")!;
            foreach (var input in ImmutableArray.Create<object?>(null, nonNull))
            {
                Assert.That(runtime.Invoke(null, [input]), Is.SameAs(input));
                var value =
                    input == null
                        ? factory.CreateNullValue(type)
                        : typeName switch
                        {
                            "string?" => factory.CreateStringValue((string)input),
                            "int[]?" => factory.CreateSequenceValue(
                                type,
                                [factory.CreateIntegerValue(factory.GetTypeInfo(type).ElementType!.Value, 1L)]
                            ),
                            _ => factory.CreateReferenceValue(type, input),
                        };
                var supplied = global::System
                    .Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(context.Parameters[0].Entry, value)
                    .SetItem(context.Result!.Value, value);
                foreach (var clause in bound.Clauses)
                {
                    Assert.That(clause.Evidence, Is.EqualTo(BoundContractEvidence.ClosedAttribute));
                    Assert.That(new IrInterpreter(factory).Evaluate(clause.Value, supplied).Value!.Boolean, Is.EqualTo(input != null));
                    Assert.That(new IrInterpreter(factory).Evaluate(clause.SafeCondition, supplied).Value!.Boolean, Is.True);
                }
            }
        }
        finally
        {
            loadContext.Unload();
        }
    }

    private static CSharpCompilation CreateCompilation(string typeName, string attribute)
    {
        System.ArgumentNullException.ThrowIfNull(attribute);
        System.ArgumentNullException.ThrowIfNull(typeName);
        var compilation = TestCompilation.Create(
            "ClosedAttributeBoundaryMatrix",
            $$"""
            #nullable enable
            using SharpProof.Attributes;
            public static class Target {
                [return: {{attribute}}]
                public static {{typeName}} Read([{{attribute}}] {{typeName}} value) => value;
            }
            public static class Caller {
                public static void Call() { _ = Target.Read(default); }
            }
            """
        );
        TestCompilation.AssertNoErrors(compilation);
        return compilation;
    }

    private static async Task<IMethodSymbol> GetTargetAsync(Compilation compilation)
    {
        System.ArgumentNullException.ThrowIfNull(compilation);
        var tree = compilation.SyntaxTrees.Single();
        var operation = compilation
            .GetSemanticModel(tree)
            .GetOperation(
                (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
                    .DescendantNodes()
                    .OfType<InvocationExpressionSyntax>()
                    .Single()
            );
        Assert.That(operation, Is.InstanceOf<IInvocationOperation>());
        var target = ((IInvocationOperation)operation!).TargetMethod;
        Assert.That(SymbolEqualityComparer.Default.Equals(target.ContainingAssembly, compilation.Assembly), Is.True);
        Assert.That(SymbolEqualityComparer.Default.Equals(target.Parameters[0].Type, target.ReturnType), Is.True);
        Assert.That(target.Parameters[0].GetAttributes(), Has.Length.EqualTo(1));
        Assert.That(target.GetReturnTypeAttributes(), Has.Length.EqualTo(1));
        return target;
    }

    private static MemoryStream Emit(Compilation compilation)
    {
        System.ArgumentNullException.ThrowIfNull(compilation);
        var image = new MemoryStream();
        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        return image;
    }
}
