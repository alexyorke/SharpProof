using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class FrameworkTypeIdentityTests
{
    [TestCase("[AsyncMethodBuilder(null)]")]
    [TestCase("[AsyncMethodBuilder(typeof(AsyncTaskMethodBuilder))]")]
    [TestCase("[AsyncMethodBuilder(typeof(AsyncValueTaskMethodBuilder<>))]")]
    [TestCase("[AsyncMethodBuilder(typeof(AsyncValueTaskMethodBuilder<int>))]")]
    [TestCase("[AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder)), AsyncMethodBuilder(typeof(AsyncValueTaskMethodBuilder))]")]
    public void ADefectiveBuilderAttributeDoesNotAdmitAnAsyncRoot(string attributes)
    {
        ArgumentNullException.ThrowIfNull(attributes);

        var compilation = Compile(
            "Builder",
            "using System.Runtime.CompilerServices; using System.Threading.Tasks; "
                + "public static class C { "
                + attributes
                + " public static async ValueTask M() { } }",
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var method = compilation.GetTypeByMetadataName("C")!.GetMembers("M").OfType<IMethodSymbol>().Single();

        Assert.That(TotalLoweringContext.IsAdmittedAsync(method, allowRootBuilders: true), Is.False);
    }

    [TestCase("Task", "AsyncTaskMethodBuilder", true)]
    [TestCase("Task<int>", "AsyncTaskMethodBuilder<>", true)]
    [TestCase("ValueTask", "AsyncValueTaskMethodBuilder", true)]
    [TestCase("ValueTask<int>", "AsyncValueTaskMethodBuilder<>", true)]
    [TestCase("ValueTask", "PoolingAsyncValueTaskMethodBuilder", false)]
    [TestCase("ValueTask<int>", "PoolingAsyncValueTaskMethodBuilder<>", false)]
    public void ReferencePackBuildersRespectTheInliningBoundary(string task, string builder, bool inline)
    {
        var source = "using System.Runtime.CompilerServices; using System.Threading.Tasks; public static class C { "
            + "[AsyncMethodBuilder(typeof(" + builder + "))] public static async " + task + " M() "
            + (task.Contains("<", StringComparison.Ordinal) ? "=> 1;" : "{ }") + " }";
        var compilation = CSharpCompilation.Create(
            "Builder",
            [CSharpSyntaxTree.ParseText(source, cancellationToken: TestContext.CurrentContext.CancellationToken)],
            TestMetadataReferences.ReferencePackWithSharpProof,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);
        var method = compilation.GetTypeByMetadataName("C")!.GetMembers("M").OfType<IMethodSymbol>().Single();

        Assert.That(TotalLoweringContext.IsAdmittedAsync(method, allowRootBuilders: true), Is.True);
        Assert.That(TotalLoweringContext.IsAdmittedAsync(method), Is.EqualTo(inline));
    }

    [Test]
    public void ASourceBuilderWithTheFrameworkNameCanStillChangeTheResult()
    {
        var compilation = Compile(
            "Builder",
            """
            using System;
            using System.Runtime.CompilerServices;
            using System.Threading.Tasks;
            namespace System.Runtime.CompilerServices
            {
                public struct AsyncTaskMethodBuilder<T>
                {
                    public static AsyncTaskMethodBuilder<T> Create() => default;
                    public Task<T> Task => System.Threading.Tasks.Task.FromResult(default(T));
                    public void Start<TMachine>(ref TMachine machine) where TMachine : IAsyncStateMachine => machine.MoveNext();
                    public void SetStateMachine(IAsyncStateMachine machine) { }
                    public void SetResult(T value) { }
                    public void SetException(Exception error) { }
                    public void AwaitOnCompleted<TAwaiter, TMachine>(ref TAwaiter awaiter, ref TMachine machine)
                        where TAwaiter : INotifyCompletion where TMachine : IAsyncStateMachine { }
                    public void AwaitUnsafeOnCompleted<TAwaiter, TMachine>(ref TAwaiter awaiter, ref TMachine machine)
                        where TAwaiter : ICriticalNotifyCompletion where TMachine : IAsyncStateMachine { }
                }
            }
            public static class C
            {
                [AsyncMethodBuilder(typeof(AsyncTaskMethodBuilder<>))]
                public static async Task<int> M() => 1;
            }
            """,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);
        var method = compilation.GetTypeByMetadataName("C")!.GetMembers("M").OfType<IMethodSymbol>().Single();

        Assert.That(TotalLoweringContext.IsAdmittedAsync(method), Is.False);
        Assert.That(TotalLoweringContext.IsAdmittedAsync(method, allowRootBuilders: true), Is.False);
    }

    [Test]
    public async Task ASourceTypeWithAFrameworkNameIsNotAFrameworkValue()
    {
        var compilation = Compile(
            "Shadow",
            "namespace System.Threading { public sealed class AsyncLocal<T> { } } "
                + "public class C { object M() => new System.Threading.AsyncLocal<int>(); }",
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var tree = compilation.SyntaxTrees.Single();
        var creation = (IObjectCreationOperation)
            compilation
                .GetSemanticModel(tree)
                .GetOperation(
                    (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
                        .DescendantNodes()
                        .OfType<ObjectCreationExpressionSyntax>()
                        .Single()
                )!;

        Assert.That(CSharpOperationSemantics.IsFrameworkValueCreation(creation, out _, out _), Is.False);
    }

    [Test]
    public void ASourceEncodingExtensionCannotUseTheFrameworkSequencePath()
    {
        var compilation = Compile(
            "System.Memory",
            "namespace System.Text { public static class EncodingExtensions { } }",
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var type = compilation.GetTypeByMetadataName("System.Text.EncodingExtensions")!;

        Assert.That(CSharpOperationSemantics.IsFrameworkEncodingExtensions(type), Is.False);
    }

    [TestCase("System.Threading.Tasks", true, "class Task", true)]
    [TestCase("System.Threading.Tasks", true, "class Task<T>", true)]
    [TestCase("System.Threading.Tasks", false, "class Task", false)]
    [TestCase("System.Threading.Tasks", true, "struct Task", false)]
    [TestCase("System.Threading.Tasks", true, "class Task<T, U>", false)]
    [TestCase("Other", true, "class Task<T>", false)]
    public void OnlyTheFrameworkTaskReferenceAssemblySuppliesAnEarlyTask(
        string name,
        bool useFrameworkIdentity,
        string declaration,
        bool admitted
    )
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(declaration);

        var platform = Compile("Consumer", "public class C { }", new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var framework = platform.References.Single(static reference =>
            reference.Display?.EndsWith("System.Threading.Tasks.dll", System.StringComparison.OrdinalIgnoreCase) == true
        );
        var identity = ((IAssemblySymbol)platform.GetAssemblyOrModuleSymbol(framework)!).Identity;
        var options = new CSharpCompilationOptions(
            OutputKind.DynamicallyLinkedLibrary,
            publicSign: useFrameworkIdentity,
            cryptoPublicKey: useFrameworkIdentity ? identity.PublicKey : default
        );
        var library = Compile(name, "namespace System.Threading.Tasks { public " + declaration + " { } }", options);
        using var image = new System.IO.MemoryStream();

        Assert.That(library.Emit(image, cancellationToken: TestContext.CurrentContext.CancellationToken).Success, Is.True);

        var reference = MetadataReference.CreateFromImage(image.ToArray());
        var consumer = platform.RemoveReferences(framework).AddReferences(reference);
        var assembly = (IAssemblySymbol)consumer.GetAssemblyOrModuleSymbol(reference)!;
        var type = assembly
            .GlobalNamespace.GetNamespaceMembers()
            .Single(static ns => ns.Name == "System")
            .GetNamespaceMembers()
            .Single(static ns => ns.Name == "Threading")
            .GetNamespaceMembers()
            .Single(static ns => ns.Name == "Tasks")
            .GetTypeMembers("Task")
            .Single();

        Assert.That(TotalLoweringContext.IsTaskType(type), Is.EqualTo(admitted));
    }

    [TestCase("System.Threading.Tasks", true, "struct AsyncVoidMethodBuilder", true)]
    [TestCase("System.Threading.Tasks", false, "struct AsyncVoidMethodBuilder", false)]
    [TestCase("Other", true, "struct AsyncVoidMethodBuilder", false)]
    [TestCase("System.Threading.Tasks", true, "class AsyncVoidMethodBuilder", false)]
    public void OnlyTheFrameworkTaskReferenceAssemblySuppliesAnEarlyAsyncVoidBuilder(
        string name,
        bool useFrameworkIdentity,
        string declaration,
        bool admitted
    )
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(declaration);

        var platform = Compile("Consumer", "public class C { }", new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var framework = platform.References.Single(static reference =>
            reference.Display?.EndsWith("System.Threading.Tasks.dll", System.StringComparison.OrdinalIgnoreCase) == true
        );
        var identity = ((IAssemblySymbol)platform.GetAssemblyOrModuleSymbol(framework)!).Identity;
        var token = TestContext.CurrentContext.CancellationToken;
        var coreTree = CSharpSyntaxTree.ParseText(
            """
            namespace System
            {
                public class Object { }
                public abstract class ValueType : Object { }
                public abstract class Enum : ValueType { }
                public struct Void { }
                public struct Boolean { }
                public struct Int32 { }
                public struct IntPtr { }
                public class String : Object { }
                public class Exception : Object { }
                public abstract class Attribute : Object { }
                public enum AttributeTargets { All = 32767 }
                public sealed class AttributeUsageAttribute : Attribute
                {
                    public AttributeUsageAttribute(AttributeTargets validOn) { }
                    public bool AllowMultiple { get; set; }
                    public bool Inherited { get; set; }
                }
                public sealed class Action : Object { }
                public struct RuntimeTypeHandle { }
            }
            namespace System.Runtime.CompilerServices
            {
                public interface IAsyncStateMachine { void MoveNext(); void SetStateMachine(IAsyncStateMachine stateMachine); }
                public interface INotifyCompletion { void OnCompleted(System.Action continuation); }
                public interface ICriticalNotifyCompletion : INotifyCompletion { void UnsafeOnCompleted(System.Action continuation); }
            }
            """,
            new CSharpParseOptions(LanguageVersion.Preview),
            cancellationToken: token
        );
        var coreCompilation = CSharpCompilation.Create(
            "System.Runtime",
            [coreTree],
            [],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        using var coreImage = new System.IO.MemoryStream();

        CompilationAssert.EmitSucceeded(coreCompilation.Emit(coreImage, cancellationToken: token));

        var coreRef = MetadataReference.CreateFromImage(coreImage.ToArray());
        var options = new CSharpCompilationOptions(
            OutputKind.DynamicallyLinkedLibrary,
            publicSign: useFrameworkIdentity,
            cryptoPublicKey: useFrameworkIdentity ? identity.PublicKey : default
        );
        var builderSource =
            "namespace System.Runtime.CompilerServices { public "
            + declaration
            + " { public static AsyncVoidMethodBuilder Create() => default; "
            + "public void Start<TStateMachine>(ref TStateMachine s) where TStateMachine : IAsyncStateMachine { } "
            + "public void SetStateMachine(IAsyncStateMachine s) { } public void SetResult() { } public void SetException(System.Exception e) { } "
            + "public void AwaitOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter a, ref TStateMachine s) where TAwaiter : INotifyCompletion where TStateMachine : IAsyncStateMachine { } "
            + "public void AwaitUnsafeOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter a, ref TStateMachine s) where TAwaiter : ICriticalNotifyCompletion where TStateMachine : IAsyncStateMachine { } } }";
        var library = CSharpCompilation.Create(
            name,
            [CSharpSyntaxTree.ParseText(builderSource, new CSharpParseOptions(LanguageVersion.Preview), cancellationToken: token)],
            [coreRef],
            options
        );
        using var image = new System.IO.MemoryStream();

        Assert.That(library.Emit(image, cancellationToken: token).Success, Is.True);

        var builderRef = MetadataReference.CreateFromImage(image.ToArray());
        var tree = CSharpSyntaxTree.ParseText(
            "public static class Subject { public static async void Target() { } }",
            new CSharpParseOptions(LanguageVersion.Preview),
            cancellationToken: token
        );
        var consumer = CSharpCompilation.Create(
            "EarlyConsumer",
            [tree],
            [coreRef, builderRef],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var method = consumer.GetTypeByMetadataName("Subject")!.GetMembers("Target").OfType<IMethodSymbol>().Single();

        Assert.That(TotalLoweringContext.IsAdmittedAsync(method, allowRootBuilders: true), Is.EqualTo(admitted));
        Assert.That(TotalLoweringContext.IsAdmittedAsync(method, allowRootBuilders: false), Is.False);
        if (admitted)
        {
            var duplicate = CSharpCompilation.Create(
                "Shadow.Builder",
                [CSharpSyntaxTree.ParseText(builderSource, new CSharpParseOptions(LanguageVersion.Preview), cancellationToken: token)],
                [coreRef],
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
            );
            using var duplicateImage = new System.IO.MemoryStream();
            Assert.That(duplicate.Emit(duplicateImage, cancellationToken: token).Success, Is.True);
            var ambiguous = consumer.AddReferences(MetadataReference.CreateFromImage(duplicateImage.ToArray()));
            var ambiguousMethod = ambiguous.GetTypeByMetadataName("Subject")!.GetMembers("Target").OfType<IMethodSymbol>().Single();
            Assert.That(TotalLoweringContext.IsAdmittedAsync(ambiguousMethod, allowRootBuilders: true), Is.False);
        }
    }

    [TestCase("return RuntimeHelpers.Box(ref MemoryMarshal.GetArrayDataReference(bytes), type.TypeHandle);", true)]
    [TestCase("return RuntimeHelpers.Box(ref MemoryMarshal.GetArrayDataReference((byte[])((dynamic)type).Value), type.TypeHandle);", true)]
    [TestCase("return RuntimeHelpers.Box(type: type.TypeHandle, target: ref MemoryMarshal.GetArrayDataReference(bytes));", false)]
    [TestCase("return RuntimeHelpers.Box(ref bytes[0], type.TypeHandle);", false)]
    [TestCase(
        "return RuntimeHelpers.Box(ref MemoryMarshal.GetArrayDataReference(bytes), ((System.Type)((dynamic)type).Value).TypeHandle);",
        true
    )]
    public async Task RuntimeBoxRequiresAFrameworkArrayDataReference(string body, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(body);

        var source =
            "using System.Runtime.CompilerServices; using System.Runtime.InteropServices; "
            + "public static class C { public static object Target(System.Type type) { "
            + "if (System.Nullable.GetUnderlyingType(type) is not null) return null; "
            + "byte[] bytes = new byte[RuntimeHelpers.SizeOf(type.TypeHandle)]; "
            + body
            + " } }";
        var (lowered, factory) = await LowerNet10Async(source);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (admitted)
        {
            var call = lowered
                .Program.Blocks.SelectMany(static block => block.Instructions)
                .OfType<IrCallInstruction>()
                .Single(item => item.Arguments.Length == 2);
            Assert.That(IrOpaqueCallSite.Effects(factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
            Assert.That(
                lowered
                    .Program.Blocks.Select(static block => block.Terminator)
                    .OfType<IrThrowInstruction>()
                    .Any(static thrown => thrown.ExceptionKind == IrExceptionKind.NullReference),
                Is.True
            );
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public void ThreadRequiresTheFrameworkIdentityInReferenceAssemblies(bool useFramework)
    {
        const string name = "System.Threading.Thread";
        var compilation = TestCompilation.CreateAgainstReferencePack("Consumer", [("Consumer.cs", "public class C { }")]);
        if (!useFramework)
        {
            var library = Compile(
                name,
                "namespace System.Threading { public sealed class Thread { } }",
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
            );
            using var image = new System.IO.MemoryStream();
            Assert.That(library.Emit(image, cancellationToken: TestContext.CurrentContext.CancellationToken).Success, Is.True);
            var reference = compilation.References.Single(static reference =>
                reference.Display?.EndsWith("System.Threading.Thread.dll", StringComparison.OrdinalIgnoreCase) == true
            );
            compilation = compilation.ReplaceReference(reference, MetadataReference.CreateFromImage(image.ToArray()));
        }

        var thread = compilation.GetTypeByMetadataName(name)!;

        Assert.That(thread.ContainingAssembly.Name, Is.EqualTo(name));
        Assert.That(CSharpOperationSemantics.IsBoundFrameworkType(thread, name, compilation), Is.EqualTo(useFramework));
    }

    [TestCase("Base64Url.TryDecodeFromUtf8(input, output, out count)", true)]
    [TestCase("Base64Url.TryEncodeToUtf8(input, output, out count)", true)]
    [TestCase("Base64Url.IsValid(input, out count)", true)]
    [TestCase("Base64Url.TryDecodeFromUtf8(input, output, out counts[0])", true)]
    public async Task Base64UrlAcceptsLocalAndArrayOutputs(string expression, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(expression);

        var (lowered, _) = await LowerNet10Async(
            "using System; using System.Buffers.Text; public class C { "
                + "public bool Target(ReadOnlySpan<byte> input, Span<byte> output, int[] counts) { "
                + "int count = 0; try { return "
                + expression
                + "; } catch { return false; } } }"
        );

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
    }

    [TestCase(
        "System.Buffers.OperationStatus Target(System.ReadOnlySpan<char> text, System.Span<byte> bytes, out int consumed, out int written) => System.Convert.FromHexString(text, bytes, out consumed, out written);",
        true
    )]
    [TestCase(
        "System.Buffers.OperationStatus Target(System.ReadOnlySpan<byte> text, System.Span<byte> bytes, out int consumed) => System.Convert.FromHexString(text, bytes, out consumed, out _);",
        true
    )]
    [TestCase(
        "System.Buffers.OperationStatus Target(System.ReadOnlySpan<char> text, System.Span<byte> bytes, out int count) => System.Convert.FromHexString(text, bytes, out count, out count);",
        false
    )]
    [TestCase(
        "System.Buffers.OperationStatus Target(System.ReadOnlySpan<char> text, System.Span<byte> bytes, int[] counts, out int written) => System.Convert.FromHexString(text, bytes, out counts[0], out written);",
        true
    )]
    [TestCase(
        """
        bool Target(System.ReadOnlySpan<byte> utf8Bytes, out System.ReadOnlySpan<byte> value, out int bytesConsumed)
        {
            var maxLength = (utf8Bytes.Length + 1) / 2;
            var buffer = new byte[maxLength];
            var status = System.Convert.FromHexString(utf8Bytes, buffer, out bytesConsumed, out var bytesWritten);
            if (status != System.Buffers.OperationStatus.Done)
            {
                value = default;
                return false;
            }
            value = System.MemoryExtensions.AsSpan(buffer, 0, bytesWritten);
            return true;
        }
        """,
        true
    )]
    public async Task DecodingHexadecimalUsesDistinctCountStorage(string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);

        var (lowered, _) = await LowerNet10Async(
            "public static class Subject { public static " + member + " }",
            admitsReferenceParameters: true
        );

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
    }

    private static async Task<(FrontendProgramLoweringResult Lowered, IrFactory Factory)> LowerNet10Async(
        string source,
        bool admitsReferenceParameters = false
    )
    {
        ArgumentNullException.ThrowIfNull(source);
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview), "framework.cs");
        var directory = Directory
            .GetDirectories(DotnetRoot.Path + "/packs/Microsoft.NETCore.App.Ref", "10.*")
            .Order(StringComparer.Ordinal)
            .Last();
        var references = Directory
            .GetFiles(Path.Combine(directory, "ref", "net10.0"), "*.dll")
            .Select(static path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create(
            "FrameworkSubject",
            [tree],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);
        var method = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single();
        var model = compilation.GetSemanticModel(tree);
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, (IMethodSymbol)model.GetDeclaredSymbol(method)!)
        {
            AdmitsReferenceParameters = admitsReferenceParameters,
        };
        var graph = ControlFlowGraph.Create(method, model)!;
        var lowered = RoslynProgramLowering.LowerCandidate(
            graph,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );
        return (lowered, factory);
    }

    [Test]
    public void ATypeOfAnEcmaSignedMscorlibIsAFrameworkType()
    {
        var key = new byte[] { 0, 0, 0, 0, 0, 0, 0, 0, 4, 0, 0, 0, 0, 0, 0, 0 };
        var library = Compile(
            "mscorlib",
            "namespace System { public sealed class Sample { } }",
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                publicSign: true,
                cryptoPublicKey: System.Collections.Immutable.ImmutableArray.Create(key)
            )
        );
        var platform = Compile("Consumer", "public class C { }", new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var image = new System.IO.MemoryStream();

        Assert.That(library.Emit(image, cancellationToken: TestContext.CurrentContext.CancellationToken).Success, Is.True);

        var compilation = platform
            .RemoveReferences(
                platform.References.Where(static reference =>
                    reference.Display?.EndsWith("mscorlib.dll", System.StringComparison.OrdinalIgnoreCase) == true
                )
            )
            .AddReferences(MetadataReference.CreateFromImage(image.ToArray()));

        Assert.That(
            CSharpOperationSemantics.IsBoundFrameworkType(compilation.GetTypeByMetadataName("System.Sample"), "System.Sample", compilation),
            Is.True
        );
    }

    private static CSharpCompilation Compile(string name, string source, CSharpCompilationOptions options)
    {
        var tree = CSharpSyntaxTree.ParseText(
            source,
            new CSharpParseOptions(LanguageVersion.Preview),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        return CSharpCompilation.Create(name, [tree], TestMetadataReferences.Platform, options);
    }
}
