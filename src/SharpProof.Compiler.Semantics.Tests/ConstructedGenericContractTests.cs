using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Attributes;
using SharpProof.Frontend;
using SharpProof.Ir;

namespace SharpProof.Compiler.Semantics.Test;

[TestFixture]
public sealed class ConstructedGenericContractTests
{
    [TestCase("dynamic", true)]
    [TestCase("object", false)]
    public async Task DynamicSignatureIdentityDoesNotCollapseIntoObject(string companionType, bool matches)
    {
        System.ArgumentNullException.ThrowIfNull(companionType);
        var source = $$"""
            using SharpProof.Attributes;
            public interface IReader { int Read(dynamic value, bool condition); }
            [ContractFor(typeof(IReader))]
            public static class ReaderContracts {
                public static int Read(IReader receiver, {{companionType}} value, bool condition) {
                    Contract.Requires(condition);
                    return 0;
                }
            }
            public static class Caller {
                public static int Call(IReader reader, object value, bool condition) => reader.Read(value, condition);
            }
            """;
        if (matches)
        {
            await AssertBindsAsync(source, expectedClauses: 1);
        }
        else
        {
            await AssertFailureAsync(source, ContractBindingFailure.CompanionSignatureMismatch);
        }
    }

    [TestCase("delegate*<int, (T Left, T Right)>")]
    [TestCase("delegate*<(T Left, T Right), void>")]
    [TestCase("System.Collections.Generic.List<(T Left, T Right)>")]
    [TestCase("Outer<(T Left, T Right)>.Item")]
    [TestCase("(T Left, T Right)[]")]
    public async Task UnmappedTupleTypesInsideGenericClausesRemainUnsupported(string clauseType)
    {
        System.ArgumentNullException.ThrowIfNull(clauseType);
        await AssertFailureAsync(
            $$"""
            using SharpProof.Attributes;
            public sealed class Outer<T> { public sealed class Item {} }
            public static unsafe class Reader<T> where T : class {
                public static int Read(int value) {
                    Contract.Requires(value > 0 && default({{clauseType}}) == null);
                    return value;
                }
            }
            public static class Caller {
                public static int Call(int value) => Reader<string>.Read(value);
            }
            """,
            ContractBindingFailure.UnsupportedExpression);
    }

    [TestCase("owner")]
    [TestCase("nullable")]
    [TestCase("typekind")]
    public async Task DistinctGenericCallerSignaturesRemainRejected(string mismatch)
    {
        var targetType = mismatch == "nullable" ? "TLeft?" : "TLeft";
        var companionType = mismatch switch
        {
            "owner" => "TRight",
            "nullable" => "TLeft",
            "typekind" => "int",
            _ => throw new ArgumentOutOfRangeException(nameof(mismatch))
        };
        await AssertFailureAsync(
            $$"""
            using SharpProof.Attributes;
            public interface IReader {
                int Read<TLeft, TRight>({{targetType}} value, TRight other, bool condition)
                    where TLeft : class where TRight : class;
            }
            [ContractFor(typeof(IReader))]
            public static class ReaderContracts {
                public static int Read<TLeft, TRight>(IReader receiver, {{companionType}} value, TRight other, bool condition)
                    where TLeft : class where TRight : class {
                    Contract.Requires(condition);
                    return 0;
                }
            }
            public static class Caller {
                public static int Call<TLeft, TRight>(IReader reader, TLeft value, TRight other, bool condition)
                    where TLeft : class where TRight : class => reader.Read(value, other, condition);
            }
            """,
            ContractBindingFailure.CompanionSignatureMismatch);
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public async Task GenericCompanionConstraintOrderTriage(bool reorder, bool concrete)
    {
        var companionConstraints = reorder ? "ICloneable, IDisposable" : "IDisposable, ICloneable";
        var caller = concrete
            ? "public static int Call(IReader reader, Value value, bool condition) => reader.Read(value, condition);"
            : "public static int Call<T>(IReader reader, T value, bool condition) where T : class, IDisposable, ICloneable => reader.Read(value, condition);";
        await AssertBindsAsync(
            $$"""
            using System;
            using SharpProof.Attributes;
            public interface IReader {
                int Read<T>(T value, bool condition) where T : class, IDisposable, ICloneable;
            }
            [ContractFor(typeof(IReader))]
            public static class ReaderContracts {
                public static int Read<T>(IReader receiver, T value, bool condition) where T : class, {{companionConstraints}} {
                    Contract.Requires(condition);
                    return 0;
                }
            }
            public sealed class Value : IDisposable, ICloneable {
                public void Dispose() {}
                public object Clone() => new Value();
            }
            public static class Caller { {{caller}} }
            """,
            expectedClauses: 1);
    }

    [TestCase("T*")]
    [TestCase("delegate*<T, T>")]
    public async Task CompoundPointerTypesInsideGenericClausesCannotBecomeProofEvidence(string type)
    {
        System.ArgumentNullException.ThrowIfNull(type);
        await AssertFailureAsync(
            $$"""
            using SharpProof.Attributes;
            public static unsafe class Reader<T> where T : unmanaged {
                public static int Read(int value) {
                    Contract.Requires(default({{type}}) == null);
                    return value;
                }
            }
            public static class Caller {
                public static int Call(int value) => Reader<int>.Read(value);
            }
            """,
            ContractBindingFailure.UnsupportedExpression);
    }

    [TestCase("Cdecl", "Cdecl, SuppressGCTransition")]
    [TestCase("Cdecl, SuppressGCTransition", "Cdecl")]
    [TestCase("Cdecl, SuppressGCTransition", "Cdecl, SuppressGCTransition, MemberFunction")]
    [TestCase("Cdecl, SuppressGCTransition, MemberFunction", "Cdecl, SuppressGCTransition")]
    [TestCase("Cdecl, SuppressGCTransition", "Cdecl, MemberFunction")]
    [TestCase("Cdecl, MemberFunction", "Cdecl, SuppressGCTransition")]
    public async Task FunctionPointerCompanionMustPreserveEveryCallingConvention(
        string targetConventions, string companionConventions)
    {
        System.ArgumentNullException.ThrowIfNull(companionConventions);
        System.ArgumentNullException.ThrowIfNull(targetConventions);
        await AssertFailureAsync(
            $$"""
            using SharpProof.Attributes;
            public unsafe interface IReader {
                void Read(delegate* unmanaged[{{targetConventions}}]<int, int> callback);
            }
            [ContractFor(typeof(IReader))]
            public static unsafe class ReaderContracts {
                public static void Read(IReader receiver, delegate* unmanaged[{{companionConventions}}]<int, int> callback) {}
            }
            public static unsafe class Caller {
                public static void Call(IReader reader, delegate* unmanaged[{{targetConventions}}]<int, int> callback) => reader.Read(callback);
            }
            """,
            ContractBindingFailure.CompanionSignatureMismatch);
    }

    [Test]
    public async Task GenericCompanionConstraintTypeMustMatch()
    {
        await AssertFailureAsync(
            """
            using System;
            using SharpProof.Attributes;
            public interface IReader {
                int Read<T>(T value) where T : IDisposable;
            }
            [ContractFor(typeof(IReader))]
            public static class ReaderContracts {
                public static int Read<T>(IReader receiver, T value) where T : ICloneable {
                    Contract.Requires(value != null);
                    return 0;
                }
            }
            public static class Caller {
                public static int Call<T>(IReader reader, T value) where T : IDisposable => reader.Read(value);
            }
            """,
            ContractBindingFailure.CompanionSignatureMismatch);
    }

    [Test]
    public async Task GenericCompanionConstraintOrderDoesNotChangeContractIdentity()
    {
        await AssertBindsAsync(
            """
            using System;
            using SharpProof.Attributes;
            public interface IReader {
                int Read<T>(T value, bool condition) where T : class, IDisposable, ICloneable;
            }
            [ContractFor(typeof(IReader))]
            public static class ReaderContracts {
                public static int Read<T>(IReader receiver, T value, bool condition) where T : class, ICloneable, IDisposable {
                    Contract.Requires(condition);
                    return 0;
                }
            }
            public static class Caller {
                public static int Call<T>(IReader reader, T value, bool condition) where T : class, IDisposable, ICloneable => reader.Read(value, condition);
            }
            """,
            expectedClauses: 1);
    }

    [Test]
    public async Task InParameterCompanionPreservesReadOnlySignature()
    {
        await AssertBindsAsync(
            """
            using SharpProof.Attributes;

            public interface IReader {
                int Read(in int value);
            }

            [ContractFor(typeof(IReader))]
            public static class ReaderContracts {
                public static int Read(IReader receiver, in int value) {
                    Contract.Requires(value > 0);
                    return value;
                }
            }

            public static class Caller {
                public static int Call(IReader reader, in int value) =>
                    reader.Read(in value);
            }
            """,
            expectedClauses: 1);
    }

    [Test]
    public async Task RefParameterCompanionCannotReplaceReadOnlyInput()
    {
        await AssertFailureAsync(
            """
            using SharpProof.Attributes;

            public interface IReader {
                int Read(in int value);
            }

            [ContractFor(typeof(IReader))]
            public static class ReaderContracts {
                public static int Read(IReader receiver, ref int value) {
                    Contract.Requires(value > 0);
                    return value;
                }
            }

            public static class Caller {
                public static int Call(IReader reader, in int value) =>
                    reader.Read(in value);
            }
            """,
            ContractBindingFailure.CompanionSignatureMismatch);
    }

    [Test]
    public async Task OuterTypeParametersAreSpecializedForNestedMembers()
    {
        await AssertBindsAsync(
            """
            using SharpProof.Attributes;

            public sealed class Outer<T> where T : class {
                public sealed class Reader {
                    public T Read(T value) {
                        Contract.Ensures(
                            Contract.Result<T>() != null);
                        return value;
                    }
                }
            }

            public static class Caller {
                public static string Call(
                    Outer<string>.Reader reader,
                    string value) => reader.Read(value);
            }
            """,
            expectedClauses: 1);
    }

    [Test]
    public async Task NestedNamedTypesPreserveConstructedContainingTypes()
    {
        await AssertBindsAsync(
            """
            using SharpProof.Attributes;

            public sealed class Outer<T> {
                public sealed class Value {
                }

                public sealed class Reader {
                    public Value Read(Value value) {
                        Contract.Requires(value != null);
                        Contract.Ensures(
                            Contract.Result<Value>() != null);
                        return value;
                    }
                }
            }

            public static class Caller {
                public static Outer<string>.Value Call(
                    Outer<string>.Reader reader,
                    Outer<string>.Value value) => reader.Read(value);
            }
            """,
            expectedClauses: 2);
    }

    [Test]
    public async Task NamedTypeArgumentsAreRecursivelySpecialized()
    {
        await AssertBindsAsync(
            """
            using System.Collections.Generic;
            using SharpProof.Attributes;

            public interface IRepository<T> where T : class {
                List<T> Read(List<T> value);
            }

            [ContractFor(typeof(IRepository<>))]
            public static class RepositoryContracts<T> where T : class {
                public static List<T> Read(
                    IRepository<T> receiver,
                    List<T> value) {
                    Contract.Requires(value != null);
                    Contract.Ensures(
                        Contract.Result<List<T>>() != null);
                    return value;
                }
            }

            public static class Caller {
                public static List<string> Call(
                    IRepository<string> repository,
                    List<string> value) => repository.Read(value);
            }
            """,
            expectedClauses: 2);
    }

    [Test]
    public async Task ArrayElementTypesAreRecursivelySpecialized()
    {
        await AssertBindsAsync(
            """
            using SharpProof.Attributes;

            public interface IRepository<T> where T : class {
                T[] Read(T[] value);
            }

            [ContractFor(typeof(IRepository<>))]
            public static class RepositoryContracts<T> where T : class {
                public static T[] Read(
                    IRepository<T> receiver,
                    T[] value) {
                    Contract.Requires(value != null);
                    Contract.Ensures(Contract.Result<T[]>() != null);
                    return value;
                }
            }

            public static class Caller {
                public static string[] Call(
                    IRepository<string> repository,
                    string[] value) => repository.Read(value);
            }
            """,
            expectedClauses: 2);
    }

    [Test]
    public async Task PointerContractExpressionsAbstain()
    {
        await AssertFailureAsync(
            """
            using SharpProof.Attributes;

            public unsafe interface IBuffer<T> where T : unmanaged {
                void Read(T* value);
            }

            [ContractFor(typeof(IBuffer<>))]
            public static unsafe class BufferContracts<T>
                where T : unmanaged {
                public static void Read(
                    IBuffer<T> receiver,
                    T* value) {
                    Contract.Requires(value != null);
                }
            }

            public static unsafe class Caller {
                public static void Call(
                    IBuffer<int> buffer,
                    int* value) => buffer.Read(value);
            }
            """,
            ContractBindingFailure.UnsupportedExpression);
    }

    [Test]
    public async Task FunctionPointerContractExpressionsAbstain()
    {
        await AssertFailureAsync(
            """
            using SharpProof.Attributes;

            public unsafe interface ITransformer<T> where T : unmanaged {
                delegate*<T, T> Map(delegate*<T, T> value);
            }

            [ContractFor(typeof(ITransformer<>))]
            public static unsafe class TransformerContracts<T>
                where T : unmanaged {
                public static delegate*<T, T> Map(
                    ITransformer<T> receiver,
                    delegate*<T, T> value) {
                    Contract.Requires(value != null);
                    return value;
                }
            }

            public static unsafe class Caller {
                public static delegate*<int, int> Call(
                    ITransformer<int> transformer,
                    delegate*<int, int> value) => transformer.Map(value);
            }
            """,
            ContractBindingFailure.UnsupportedExpression);
    }

    [Test]
    public async Task FunctionPointerRefReadonlyContractExpressionsAbstain()
    {
        await AssertFailureAsync(
            """
            using SharpProof.Attributes;

            public unsafe interface IReader<T> where T : unmanaged {
                void Read(delegate*<ref readonly T, void> callback);
            }

            [ContractFor(typeof(IReader<>))]
            public static unsafe class ReaderContracts<T>
                where T : unmanaged {
                public static void Read(
                    IReader<T> receiver,
                    delegate*<ref readonly T, void> callback) {
                    Contract.Requires(callback != null);
                }
            }

            public static unsafe class Caller {
                public static void Call(
                    IReader<int> reader,
                    delegate*<ref readonly int, void> callback) =>
                    reader.Read(callback);
            }
            """,
            ContractBindingFailure.UnsupportedExpression);
    }

    [Test]
    public async Task ConstructedPartialGenericMethodUsesItsImplementationBody()
    {
        await AssertBindsAsync(
            """
            using SharpProof.Attributes;

            public static partial class Target<T> where T : class {
                public static partial T Read(T value);
                public static partial T Read(T value) {
                    Contract.Requires(value != null);
                    return value;
                }
            }

            public static class Caller {
                public static string Call(string value) =>
                    Target<string>.Read(value);
            }
            """,
            expectedClauses: 1);
    }

    [Test]
    public async Task ConstructedPartialGenericCompanionUsesItsImplementationBody()
    {
        await AssertBindsAsync(
            """
            using SharpProof.Attributes;

            public interface ITarget<T> where T : class {
                T Read(T value);
            }

            [ContractFor(typeof(ITarget<>))]
            public static partial class TargetContracts<T> where T : class {
                public static partial T Read(
                    ITarget<T> receiver,
                    T value);
                public static partial T Read(
                    ITarget<T> receiver,
                    T value) {
                    Contract.Requires(value != null);
                    return value;
                }
            }

            public static class Caller {
                public static string Call(
                    ITarget<string> target,
                    string value) => target.Read(value);
            }
            """,
            expectedClauses: 1);
    }

    [Test]
    public async Task ConstructedPartialMethodTypeParametersAreSpecialized()
    {
        await AssertBindsAsync(
            """
            using SharpProof.Attributes;

            public static partial class Target {
                public static partial T Read<T>(T value) where T : class;
                public static partial T Read<T>(T value) where T : class {
                    Contract.Requires(value != null);
                    Contract.Ensures(Contract.Result<T>() != null);
                    return value;
                }
            }

            public static class Caller {
                public static string Call(string value) =>
                    Target.Read<string>(value);
            }
            """,
            expectedClauses: 2);
    }

    [Test]
    public async Task NotNullTypeParametersAreAdmittedAfterSpecialization()
    {
        await AssertBindsAsync(
            """
            using SharpProof.Attributes;

            public static class Target {
                public static T[] Read<T>(T[] value) where T : notnull {
                    Contract.Requires(value.Length >= 0);
                    return value;
                }
            }

            public static class Caller {
                public static string[] Call(string[] value) =>
                    Target.Read<string>(value);
            }
            """,
            expectedClauses: 1);
    }

    [Test]
    public async Task NotNullGenericValueSpecializationFailsClosed()
    {
        var compilation = CreateCompilation(
            """
            using SharpProof.Attributes;

            public static class Target {
                public static void Read<T>([NonNull] T value) { }
            }

            public static class Caller {
                public static void Call() => Target.Read<int>(1);
            }
            """);
        var target = (await GetConstructedTargetsAsync(compilation, "Target.Read"))
            .Single();

        var result = new ContractBinder(compilation)
            .Bind(target);

        Assert.That(result.IsSuccess, Is.False);
        Assert.That(
            result.Failure,
            Is.EqualTo(ContractBindingFailure.InvalidClosedAttribute));
    }

    [Test]
    public async Task BindingCachePreservesConstructedMethodNullability()
    {
        var fixture = await CreateConstructedMethodFixtureAsync();

        var first = fixture.Binder.Bind(fixture.Targets[0]);
        var second = fixture.Binder.Bind(fixture.Targets[1]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.IsSuccess, Is.True, first.Failure.ToString());
            Assert.That(second.IsSuccess, Is.True, second.Failure.ToString());
            Assert.That(
                first.Contracts!.Target.TypeArguments[0].NullableAnnotation,
                Is.EqualTo(NullableAnnotation.NotAnnotated));
            Assert.That(
                second.Contracts!.Target.TypeArguments[0].NullableAnnotation,
                Is.EqualTo(NullableAnnotation.Annotated));
        }
    }

    [Test]
    public async Task ClauseInventoryCachePreservesConstructedMethodNullability()
    {
        var fixture = await CreateConstructedMethodFixtureAsync();

        var first = fixture.Binder.GetClauseInventory(fixture.Targets[0]);
        var second = fixture.Binder.GetClauseInventory(fixture.Targets[1]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                first.Callable.TypeArguments[0].NullableAnnotation,
                Is.EqualTo(NullableAnnotation.NotAnnotated));
            Assert.That(
                second.Callable.TypeArguments[0].NullableAnnotation,
                Is.EqualTo(NullableAnnotation.Annotated));
        }
    }

    private static async Task<ConstructedMethodFixture> CreateConstructedMethodFixtureAsync()
    {
        var compilation = CreateCompilation(
            """
            using SharpProof.Attributes;

            public static class Target {
                public static T Echo<T>(T value) {
                    Contract.Requires(true);
                    return value;
                }
            }

            public static class Caller {
                public static void Call() {
                    _ = Target.Echo<string>("");
                    _ = Target.Echo<string?>(null);
                }
            }
            """);
        return new(
            compilation,
            await GetConstructedTargetsAsync(compilation, "Target.Echo"),
            new ContractBinder(compilation));
    }

    [Test]
    public async Task SharedCompanionResolutionCachePreservesMethodNullability()
    {
        var compilation = CreateCompilation(
            """
            using SharpProof.Attributes;

            public interface ITarget {
                T Echo<T>(T value);
            }

            [ContractFor(typeof(ITarget))]
            public static class TargetContracts {
                public static T Echo<T>(ITarget receiver, T value) {
                    Contract.Requires(true);
                    return value;
                }
            }

            public static class Caller {
                public static void Call(ITarget target) {
                    _ = target.Echo<string>("");
                    _ = target.Echo<string?>(null);
                }
            }
            """);
        var targets = await GetConstructedTargetsAsync(compilation, "target.Echo");

        var first = new ContractBinder(compilation)
            .Bind(targets[0]);
        var second = new ContractBinder(compilation)
            .Bind(targets[1]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.IsSuccess, Is.True, first.Failure.ToString());
            Assert.That(second.IsSuccess, Is.True, second.Failure.ToString());
            Assert.That(
                first.Contracts!.Source.TypeArguments[0].NullableAnnotation,
                Is.EqualTo(NullableAnnotation.NotAnnotated));
            Assert.That(
                second.Contracts!.Source.TypeArguments[0].NullableAnnotation,
                Is.EqualTo(NullableAnnotation.Annotated));
        }
    }

    [Test]
    public async Task ConstructedPartialCompanionMethodTypeParametersAreSpecialized()
    {
        await AssertBindsAsync(
            """
            using SharpProof.Attributes;

            public interface ITarget {
                T Read<T>(T value) where T : class;
            }

            [ContractFor(typeof(ITarget))]
            public static partial class TargetContracts {
                public static partial T Read<T>(
                    ITarget receiver,
                    T value) where T : class;
                public static partial T Read<T>(
                    ITarget receiver,
                    T value) where T : class {
                    Contract.Requires(value != null);
                    Contract.Ensures(Contract.Result<T>() != null);
                    return value;
                }
            }

            public static class Caller {
                public static string Call(ITarget target, string value) =>
                    target.Read<string>(value);
            }
            """,
            expectedClauses: 2);
    }

    [Test]
    public async Task ConstructedPartialRejectsResultInsideRequires()
    {
        await AssertFailureAsync(
            """
            using SharpProof.Attributes;

            public static partial class Target<T> where T : class {
                public static partial T Read(T value);
                public static partial T Read(T value) {
                    Contract.Requires(Contract.Result<T>() != null);
                    return value;
                }
            }

            public static class Caller {
                public static string Call(string value) =>
                    Target<string>.Read(value);
            }
            """,
            ContractBindingFailure.ResultOutsideEnsures);
    }

    [Test]
    public async Task ConstructedPartialCompanionRejectsResultInsideRequires()
    {
        await AssertFailureAsync(
            """
            using SharpProof.Attributes;

            public interface ITarget<T> where T : class {
                T Read(T value);
            }

            [ContractFor(typeof(ITarget<>))]
            public static partial class TargetContracts<T> where T : class {
                public static partial T Read(ITarget<T> receiver, T value);
                public static partial T Read(ITarget<T> receiver, T value) {
                    Contract.Requires(Contract.Result<T>() != null);
                    return value;
                }
            }

            public static class Caller {
                public static string Call(ITarget<string> target, string value) =>
                    target.Read(value);
            }
            """,
            ContractBindingFailure.ResultOutsideEnsures);
    }

    private static async Task AssertBindsAsync(string source, int expectedClauses)
    {
        System.ArgumentNullException.ThrowIfNull(source);
        var compilation = CreateCompilation(source);
        var tree = compilation.SyntaxTrees.Single();
        var invocation = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .Last();
        var target = compilation.GetSemanticModel(tree)
            .GetSymbolInfo(invocation)
            .Symbol as IMethodSymbol ??
            throw new InvalidOperationException(invocation.ToString());

        var result = new ContractBinder(compilation)
            .Bind(target);

        Assert.That(result.IsSuccess, Is.True, result.Failure.ToString());
        Assert.That(
            result.Contracts!.Clauses,
            Has.Length.EqualTo(expectedClauses));
    }

    private static async Task AssertFailureAsync(
        string source,
        ContractBindingFailure expectedFailure)
    {
        System.ArgumentNullException.ThrowIfNull(source);
        var compilation = CreateCompilation(source);
        var tree = compilation.SyntaxTrees.Single();
        var invocation = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .Last();
        var target = compilation.GetSemanticModel(tree)
            .GetSymbolInfo(invocation)
            .Symbol as IMethodSymbol ??
            throw new InvalidOperationException(invocation.ToString());

        // Expression failures belong to the Total binder, which may reject
        // the whole target before reaching the expression; either way the
        // clause never becomes proof evidence.
        if (expectedFailure == ContractBindingFailure.UnsupportedExpression)
        {
            var factory = new IrFactory();
            var total = new TotalContractBinder(compilation, factory)
                .BindTotal(new TotalLoweringContext(factory, target));
            Assert.That(total.IsSuccess, Is.False);
            return;
        }

        var result = new ContractBinder(compilation)
            .Bind(target);

        Assert.That(result.IsSuccess, Is.False);
        Assert.That(result.Failure, Is.EqualTo(expectedFailure));
    }

    private static async Task<ImmutableArray<IMethodSymbol>> GetConstructedTargetsAsync(
        CSharpCompilation compilation,
        string expressionPrefix)
    {
        System.ArgumentNullException.ThrowIfNull(compilation);
        System.ArgumentNullException.ThrowIfNull(expressionPrefix);
        var tree = compilation.SyntaxTrees.Single();
        var semanticModel = compilation.GetSemanticModel(tree);
        return [.. (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .Where(invocation => invocation.Expression.ToString()
                .StartsWith(expressionPrefix, StringComparison.Ordinal))
            .Select(invocation => semanticModel.GetSymbolInfo(invocation).Symbol)
            .OfType<IMethodSymbol>()];
    }

    private static CSharpCompilation CreateCompilation(string source)
    {
        System.ArgumentNullException.ThrowIfNull(source);
        return TestCompilation.Create(
            "ConstructedContracts",
            source,
            allowUnsafe: true);
    }

    private sealed record ConstructedMethodFixture(
        CSharpCompilation Compilation,
        ImmutableArray<IMethodSymbol> Targets,
        ContractBinder Binder)
    {
        public CSharpCompilation Compilation { get; init; } = Compilation ?? throw new System.ArgumentNullException(nameof(Compilation));
        public ContractBinder Binder { get; init; } = Binder ?? throw new System.ArgumentNullException(nameof(Binder));
        public ImmutableArray<IMethodSymbol> Targets { get; init; } = Targets.IsDefault ? throw new System.ArgumentException("Array must be initialized.", nameof(Targets)) : Targets;
    }

}
