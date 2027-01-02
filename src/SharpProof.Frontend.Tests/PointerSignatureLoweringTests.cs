using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class PointerSignatureLoweringTests
{
    private const string SupportingTypes = """
        public struct UnmanagedPair { public int Left; public int Right; }
        public unsafe sealed class PointerBox
        {
            public int* Pointer;
            public readonly int* ReadOnlyPointer;
            public static int* StaticPointer;
            public delegate*<int> Callback;
            public int* AutoPointer { get; set; }
            public delegate*<int> AutoCallback { get; set; }
            public PointerBox(int* initial) { ReadOnlyPointer = initial; }
        }
        public static unsafe class PointerHelpers
        {
            public static int* Identity(int* p) => p;
            public static void Clear(out int* p) { p = null; }
            public static void Assign(ref int* p, int* q) { p = q; }
            [System.Runtime.InteropServices.DllImport("native")]
            public static extern int NativeRead(void* p);
        }
        """;

    [TestCase("public static void Target(int* value) { }")]
    [TestCase("public static void Target(void* value) { }")]
    [TestCase("public static void Target(byte** value) { }")]
    [TestCase("public static void Target(UnmanagedPair* value) { }")]
    [TestCase("public static int* Target(int* value) => value;")]
    [TestCase("public static int* Target() => null;")]
    [TestCase("public static int* Target() => default;")]
    [TestCase("public static int* Target() => default(int*);")]
    [TestCase("public static int* Target(bool flag, int* value) => flag ? value : null;")]
    [TestCase("public static int* Target(bool flag, int* value) => flag ? null : value;")]
    [TestCase("public static void* Target(int* value) => value;")]
    [TestCase("public static int* Target(void* value) => (int*)value;")]
    [TestCase("public static byte* Target(int* value) => (byte*)value;")]
    [TestCase("public static bool Target(int* value) => value == null;")]
    [TestCase("public static bool Target(int* value) => value != null;")]
    [TestCase("public static bool Target(int* value) => value == default;")]
    [TestCase("public static bool Target(int* left, int* right) => left == right;")]
    [TestCase("public static bool Target(int* left, byte* right) => left == right;")]
    [TestCase("public static void Target(delegate*<int> callback) { }")]
    [TestCase("public static void Target(delegate* unmanaged[Cdecl]<void*, int> callback) { }")]
    [TestCase("public static delegate*<int> Target(delegate*<int> callback) => callback;")]
    [TestCase("public static delegate*<int> Target() => null;")]
    [TestCase("public static delegate*<int> Target() => default;")]
    [TestCase("public static delegate*<int> Target(bool flag, delegate*<int> callback) => flag ? callback : null;")]
    [TestCase("public static void* Target(delegate*<int> callback) => callback;")]
    [TestCase("public static delegate*<int> Target(void* value) => (delegate*<int>)value;")]
    [TestCase("public static bool Target(delegate*<int> callback) => callback == null;")]
    [TestCase("public static bool Target(delegate*<int> a, delegate*<int> b) => a == b;")]
    [TestCase("public static bool Target(in int* value) => value != null;")]
    [TestCase("public static bool Target(ref readonly int* value) => value != null;")]
    [TestCase("public static bool Target(in delegate*<int> callback) => callback != null;")]
    [TestCase("public static int* Target(int* value) { int* local = default; local = value; return local; }")]
    [TestCase("public static int* Target(int* value) => PointerHelpers.Identity(value);")]
    [TestCase("public static int Target(int* value) => PointerHelpers.NativeRead(value);")]
    [TestCase("public static void Target(PointerBox box, int* value) { if (box != null) box.Pointer = value; }")]
    [TestCase("public static int* Target(PointerBox box) => box != null ? box.Pointer : null;")]
    [TestCase("public static void Target(int* value) { PointerBox.StaticPointer = value; }")]
    [TestCase("public static void Target(PointerBox box, delegate*<int> callback) { if (box != null) box.Callback = callback; }")]
    [TestCase("public static int Target(int* value) => *value;")]
    [TestCase("public static int Target(int* value, int index) => value[index];")]
    [TestCase("public static int Target(UnmanagedPair* value) => value->Left;")]
    [TestCase("public static int*[] Target(int n) => n >= 0 ? new int*[n] : new int*[] { null };")]
    [TestCase("public static int* Target(int*[] items, int index) => items != null && index >= 0 && index < items.Length ? items[index] : null;")]
    [TestCase("public static void Target(int*[] items, int* value) { if (items != null && items.Length > 0) items[0] = value; }")]
    [TestCase("public static void Target(int* value) { *value = 1; }")]
    [TestCase("public static void Target(int* value, int index) { value[index] = 1; }")]
    [TestCase("public static void Target(UnmanagedPair* value) { value->Left = 1; }")]
    [TestCase("public static int* Target(int* value) => value + 1;")]
    [TestCase("public static int* Target(int* value) => 1 + value;")]
    [TestCase("public static int* Target(int* value) => value - 1;")]
    [TestCase("public static long Target(int* a, int* b) => a - b;")]
    [TestCase("public static bool Target(int* a, int* b) => a < b;")]
    [TestCase("public static bool Target(int* a, int* b) => a <= b;")]
    [TestCase("public static bool Target(int* a, int* b) => a > b;")]
    [TestCase("public static bool Target(int* a, int* b) => a >= b;")]
    [TestCase("public static long Target(int* value) => (long)value;")]
    [TestCase("public static nint Target(int* value) => (nint)value;")]
    [TestCase("public static int Target(int* value) => checked((int)value);")]
    [TestCase("public static int* Target(long address) => (int*)address;")]
    [TestCase("public static int* Target(nint address) => (int*)address;")]
    [TestCase("public static int Target(delegate*<int> callback) => callback();")]
    [TestCase("public static int Target(delegate* unmanaged[Cdecl]<int, int> callback, int x) => callback(x);")]
    public async Task PointerAndFunctionPointerSignaturesLowerExactly(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var (lowered, _) = await LowerMemberAsync(member);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [TestCase("public static bool Target(byte* start, byte* end) => start < end;", false, false)]
    [TestCase("public static long Target(byte* start, byte* end) => end - start;", false, false)]
    [TestCase("public static long Target(int* p) => (long)p;", false, false)]
    [TestCase("public static byte* Target(ulong address) => (byte*)address;", false, false)]
    [TestCase("public static int Target(int* p) => checked((int)p);", false, true)]
    [TestCase("public static int* Target(int* p, int n) => p + n;", true, true)]
    [TestCase("public static int* Target(int* p, int n) => unchecked(p + n);", true, false)]
    public async Task PointerValuesKeepTypedResultsAndOnlyPossibleOverflow(string member, bool checkOverflow, bool canOverflow)
    {
        var (lowered, context) = await LowerMemberAsync(member, checkOverflow);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        Assert.That(instructions.OfType<IrCallInstruction>(), Is.Empty);
        var resultType = context.Type(context.Target.ReturnType);
        Assert.That(instructions.OfType<IrHavocInstruction>().Any(havoc =>
            havoc.Origin == IrHavocOrigin.Approximation &&
            havoc.Variables.Any(variable => context.Factory.GetVariableInfo(variable).Type == resultType)), Is.True);
        Assert.That(instructions.OfType<IrThrowInstruction>().Select(static item => item.ExceptionKind),
            Is.EqualTo(canOverflow ? new[] { IrExceptionKind.Overflow } : Array.Empty<IrExceptionKind>()));
    }

    [TestCase("public static void Target(out int* result) { result = null; }")]
    [TestCase("public static void Target(out int* result, int* value) { result = value; }")]
    [TestCase("public static void Target(ref int* target, int* value) { target = value; }")]
    [TestCase("public static void Target(ref int* a, ref int* b) { var t = a; a = b; b = t; }")]
    [TestCase("public static void Target(out delegate*<int> result) { result = null; }")]
    [TestCase("public static void Target(ref delegate*<int> target, delegate*<int> value) { target = value; }")]
    [TestCase("public static void Target(out int* result) { PointerHelpers.Clear(out result); }")]
    [TestCase("public static void Target(ref int* target, int* value) { PointerHelpers.Assign(ref target, value); }")]
    public async Task WritablePointerReferenceParametersEmitParameterWrites(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var (lowered, _) = await LowerMemberAsync(member);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToImmutableArray();
        Assert.That(instructions.OfType<IrWriteInstruction>().Any(static write => write.Region == IrWriteRegion.Parameter), Is.True);
    }

    [Test]
    public async Task PointerAutoPropertiesAndReadOnlyConstructorStoreLowerExactly()
    {
        var compilation = Compile("public static unsafe class Subject { }");
        var box = compilation.GetTypeByMetadataName("PointerBox")!;

        foreach (var propertyName in new[] { "AutoPointer", "AutoCallback" })
        {
            var property = box.GetMembers(propertyName).OfType<IPropertySymbol>().Single();
            foreach (var accessor in new[] { property.GetMethod!, property.SetMethod! })
            {
                var syntax = (AccessorDeclarationSyntax)accessor.DeclaringSyntaxReferences.Single().GetSyntax(TestContext.CurrentContext.CancellationToken);
                var context = new TotalLoweringContext(new IrFactory(), accessor)
                {
                    Compilation = compilation,
                    AdmitsReferenceParameters = true,
                };
                context.ModelReceiver();
                var lowered = RoslynProgramLowering.LowerAutoAccessor(context, syntax);

                Assert.That(lowered, Is.Not.Null, propertyName + "." + accessor.Name);
                Assert.That(lowered!.IsExact, Is.True, propertyName + "." + accessor.Name);
            }
        }

        var constructor = box.InstanceConstructors.Single(static ctor => ctor.Parameters.Length == 1);
        var ctorSyntax = (ConstructorDeclarationSyntax)constructor.DeclaringSyntaxReferences.Single().GetSyntax(TestContext.CurrentContext.CancellationToken);
        var model = compilation.GetSemanticModel(ctorSyntax.SyntaxTree);
        var graph = ControlFlowGraph.Create(ctorSyntax, model, TestContext.CurrentContext.CancellationToken)!;
        var ctorContext = new TotalLoweringContext(new IrFactory(), constructor)
        {
            Compilation = compilation,
            AdmitsReferenceParameters = true,
        };
        ctorContext.ModelReceiver();
        var ctorLowered = RoslynProgramLowering.LowerCandidate(
            graph,
            ctorContext,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            static _ => null,
            opaqueCalls: true
        );

        Assert.That(ctorLowered.IsExact, Is.True, ctorLowered.Classification.Abstention.ToString());
    }

    [Test]
    public async Task PointerNullContractRequiresBindsInClauseLowering()
    {
        var source = """
            using SharpProof.Attributes;
            public static unsafe class Subject
            {
                public static bool Pointer(int* p) { Contract.Requires(p != null); return p != null; }
                public static bool Func(delegate*<int> fn) { Contract.Requires(fn != null); return fn != null; }
            }
            """;
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp13), "pointer-contract.cs");
        var compilation = CSharpCompilation.Create(
            "PointerContractSubject",
            [tree],
            TestMetadataReferences.Platform.Add(MetadataReference.CreateFromFile(typeof(SharpProof.Attributes.Contract).Assembly.Location)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true)
        );
        CompilationAssert.NoErrors(compilation);
        var subject = compilation.GetTypeByMetadataName("Subject")!;
        foreach (var name in new[] { "Pointer", "Func" })
        {
            var method = subject.GetMembers(name).OfType<IMethodSymbol>().Single();
            var factory = new IrFactory();
            var context = new TotalLoweringContext(factory, method)
            {
                Compilation = compilation,
                AdmitsOutParameters = true,
                AdmitsReferenceParameters = true,
            };
            var binding = new SharpProof.Compiler.Semantics.TotalContractBinder(compilation, factory).BindTotal(
                context,
                TestContext.CurrentContext.CancellationToken
            );
            Assert.That(binding.Failure, Is.EqualTo(SharpProof.Compiler.Semantics.ContractBindingFailure.None), name);
            Assert.That(binding.Clauses, Has.Length.EqualTo(1), name);
            var printer = new IrPrinter(factory);
            var printed = printer.Print(binding.Clauses[0].Value);
            TestContext.Out.WriteLine(name + " Value: " + printed + " ; Safe: " + printer.Print(binding.Clauses[0].SafeCondition));
            Assert.That(binding.Clauses[0].Value, Is.InstanceOf<IrBinaryTerm>(), name + ": " + printed);
        }
        await Task.CompletedTask;
    }

    [Test]
    public async Task DistinctFunctionPointerTypesProduceDistinctTypeDisplays()
    {
        var compilation = Compile(
            """
            public static unsafe class Subject
            {
                public static void M(
                    delegate*<int> a,
                    delegate*<long> b,
                    delegate* unmanaged[Cdecl, SuppressGCTransition]<int, int> c,
                    delegate* unmanaged[SuppressGCTransition, Cdecl]<int, int> d,
                    delegate*<int>[] e,
                    delegate*<long>[] f,
                    int* g,
                    long* h)
                { }
            }
            """
        );
        var method = compilation.GetTypeByMetadataName("Subject")!.GetMembers("M").OfType<IMethodSymbol>().Single();
        var parameters = method.Parameters;

        Assert.That(
            CompilerIdentityBridge.CreateTypeDisplay(parameters[0].Type),
            Is.Not.EqualTo(CompilerIdentityBridge.CreateTypeDisplay(parameters[1].Type))
        );
        Assert.That(
            CompilerIdentityBridge.CreateTypeDisplay(parameters[2].Type),
            Is.EqualTo(CompilerIdentityBridge.CreateTypeDisplay(parameters[3].Type))
        );
        Assert.That(
            CompilerIdentityBridge.CreateTypeDisplay(parameters[4].Type),
            Is.Not.EqualTo(CompilerIdentityBridge.CreateTypeDisplay(parameters[5].Type))
        );
        Assert.That(
            CompilerIdentityBridge.CreateTypeDisplay(parameters[6].Type),
            Is.Not.EqualTo(CompilerIdentityBridge.CreateTypeDisplay(parameters[7].Type))
        );
        await Task.CompletedTask;
    }

    [TestCase("public static int* Target(int value) => &value;")]
    [TestCase("public static int* Target(int* value) { value++; return value; }")]
    [TestCase("public static int* Target(int* value) { value += 2; return value; }")]
    [TestCase("public static int* Target(int* value) { var p = value; p++; return p; }")]
    [TestCase("public static delegate*<int> Target() => &Sample; private static int Sample() => 0;")]
    [TestCase("public static int* Target() { int* p = stackalloc int[4]; return p; }")]
    public async Task UnsafePointerOperationsRemainRejected(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var (lowered, _) = await LowerMemberAsync(member);

        Assert.That(lowered.IsExact, Is.False);
    }

    [TestCase("public static int Target(int[] values) { fixed (int* p = values) { return *p; } }")]
    [TestCase("public static int Target(int[] values) { fixed (int* p = values) { return p[1]; } }")]
    [TestCase("public static int Target(int[] values) { fixed (int* p = values) { *p = 5; } return values[0]; }")]
    [TestCase("public static char Target(string value) { fixed (char* p = value) { return *p; } }")]
    [TestCase("public static int Target(int[] left, int[] right) { fixed (int* p = left, q = right) { return *p + *q; } }")]
    [TestCase("public static int Target() { int[] values = { 7 }; fixed (int* p = values) { return *p; } }")]
    [TestCase("public static int* Target(int[] values) { fixed (int* p = values) { return p; } }")]
    public async Task FixedStatementsLowerExactly(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var (lowered, _) = await LowerMemberAsync(member);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    private static CSharpCompilation Compile(string subjectDeclaration, bool checkOverflow = false)
    {
        var source = SupportingTypes + "\n" + subjectDeclaration;
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp13), "pointer-subject.cs");
        var compilation = CSharpCompilation.Create(
            "PointerSignatureSubject",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, checkOverflow: checkOverflow, allowUnsafe: true)
        );
        CompilationAssert.NoErrors(compilation);
        return compilation;
    }

    private static async Task<(FrontendProgramLoweringResult Result, TotalLoweringContext Context)> LowerMemberAsync(
        string member, bool checkOverflow = false)
    {
        var compilation = Compile("public static unsafe class Subject { " + member + " }", checkOverflow);
        var tree = compilation.SyntaxTrees.Single();
        var model = compilation.GetSemanticModel(tree);
        var methodSyntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(static syntax => syntax.Identifier.ValueText == "Target");
        var symbol = model.GetDeclaredSymbol(methodSyntax, TestContext.CurrentContext.CancellationToken)!;
        var graph = ControlFlowGraph.Create(methodSyntax, model, TestContext.CurrentContext.CancellationToken)!;
        var context = new TotalLoweringContext(new IrFactory(), symbol)
        {
            Compilation = compilation,
            AdmitsOutParameters = true,
            AdmitsReferenceParameters = true,
            AdmitsUnknownInitializerCalls = true,
        };
        var lowered = RoslynProgramLowering.LowerCandidate(
            graph,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            static _ => null,
            opaqueCalls: true
        );
        return (lowered, context);
    }
}
