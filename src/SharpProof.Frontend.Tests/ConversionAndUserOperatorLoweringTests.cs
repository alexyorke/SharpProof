using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using NUnit.Framework;
using SharpProof.Compiler.Semantics;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class ConversionAndUserOperatorLoweringTests
{
    private static FrontendProgramLoweringResult LowerOpaque(TypedProgramSubject subject)
    {
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target)
        {
            AdmitsUnknownInitializerCalls = true,
        };
        return RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );
    }

    [TestCase("double Target(nint x) => (double)x;", false)]
    [TestCase("float Target(nuint x) => (float)x;", false)]
    [TestCase("decimal Target(nint x) => (decimal)x;", false)]
    [TestCase("nint Target(double x) => unchecked((nint)x);", false)]
    [TestCase("nuint Target(float x) => unchecked((nuint)x);", false)]
    [TestCase("nint Target(double x) => checked((nint)x);", true)]
    [TestCase("nuint Target(float x) => checked((nuint)x);", true)]
    [TestCase("long? Target(nint? x) => checked((long?)x);", false)]
    [TestCase("ulong? Target(nuint? x) => checked((ulong?)x);", false)]
    [TestCase("nint? Target(int? x) => checked((nint?)x);", false)]
    [TestCase("nuint? Target(uint? x) => checked((nuint?)x);", false)]
    [TestCase("int? Target(nint? x) => checked((int?)x);", true)]
    [TestCase("nint? Target(long? x) => checked((nint?)x);", true)]
    [TestCase("nuint? Target(nint? x) => checked((nuint?)x);", true)]
    [TestCase("int? Target(nint? x) => unchecked((int?)x);", false)]
    [TestCase("long? Target(nint x) => x;", false)]
    [TestCase("nint? Target(int x) => x;", false)]
    [TestCase("Flags? Target(nint? x) => checked((Flags?)x); public enum Flags : byte { None = 0 }", true)]
    [TestCase("Flags? Target(nint? x) => unchecked((Flags?)x); public enum Flags : byte { None = 0 }", false)]
    public void FloatingAndNullableNativeIntegerConversionsKeepOverflowBounds(string member, bool canOverflow)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        var result = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var throws = result.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrThrowInstruction>().ToArray();
        Assert.That(throws.Any(static t => t.ExceptionKind == IrExceptionKind.Overflow), Is.EqualTo(canOverflow));
    }

    [TestCase("double Target(nint x) => (double)x;", false)]
    [TestCase("float Target(nuint x) => (float)x;", false)]
    [TestCase("decimal Target(nint x) => (decimal)x;", false)]
    [TestCase("nint Target(double x) => unchecked((nint)x);", false)]
    [TestCase("nuint Target(float x) => unchecked((nuint)x);", false)]
    [TestCase("nint Target(double x) => checked((nint)x);", true)]
    [TestCase("nuint Target(float x) => checked((nuint)x);", true)]
    public void NativeFloatingConversionsLowerWithoutOpaqueCalls(string member, bool canOverflow)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        var result = subject.Lower();

        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var throws = result.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrThrowInstruction>().ToArray();
        Assert.That(throws.Any(static t => t.ExceptionKind == IrExceptionKind.Overflow), Is.EqualTo(canOverflow));
    }

    [TestCase("nint? Target(int? x) => (nint?)x;")]
    [TestCase("long? Target(nint x) => (long?)x;")]
    public void NullableNativeIntegerConversionsStayRejectedWithoutOpaqueCalls(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);

        Assert.That(subject.Lower().IsExact, Is.False);
    }

    [TestCase("int Target(nint? x) => unchecked((int)x);", false)]
    [TestCase("long Target(nint? x) => checked((long)x);", false)]
    [TestCase("ulong Target(nuint? x) => checked((ulong)x);", false)]
    [TestCase("int Target(nint? x) => checked((int)x);", true)]
    [TestCase("uint Target(nuint? x) => checked((uint)x);", true)]
    [TestCase("ulong Target(nint? x) => checked((ulong)x);", true)]
    [TestCase("Flags Target(nint? x) => checked((Flags)x); public enum Flags : byte { None = 0 }", true)]
    [TestCase("nint Target(int? x) => checked((nint)x);", false)]
    [TestCase("nint Target(long? x) => checked((nint)x);", true)]
    public void NullableUnwrapNativeIntegerConversionsPreservePresenceAndOverflowFaults(string member, bool canOverflow)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        var result = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var throws = result.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrThrowInstruction>().ToArray();
        Assert.That(throws.Any(static t => t.ExceptionKind == IrExceptionKind.Unknown), Is.True);
        Assert.That(throws.Any(static t => t.ExceptionKind == IrExceptionKind.Overflow), Is.EqualTo(canOverflow));
    }

    [TestCase("bool Target<T>(T value) => value is bool;", false)]
    [TestCase("int? Target<T>(T value) => value as int?;", false)]
    [TestCase("ulong? Target<T>(T value) => value as ulong?;", false)]
    [TestCase("int Target<T>(T value) => (int)(object)value;", true)]
    [TestCase("T Target<T>(int value) => (T)(object)value;", true)]
    [TestCase("T? Target<T>(object value) where T : struct => (T?)value;", false)]
    public void TypeParameterValueConversionsPreserveNullAndCastFaults(string member, bool mayThrowNullReference)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        var result = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var throws = result.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrThrowInstruction>().ToArray();
        Assert.That(throws.Any(static t => t.ExceptionKind == IrExceptionKind.NullReference), Is.EqualTo(mayThrowNullReference));
    }

    [TestCase("bool Target(Holder h) => h.Item;")]
    [TestCase("bool Target(Derived d) => d;")]
    [TestCase("int Target(Derived d) => (int)d;")]
    [TestCase("int Target(Holder h) => (int)h.Item;")]
    [TestCase("ulong Target(UnsignedToken t) => (ulong)t;")]
    [TestCase("byte Target(Token t) => checked((byte)t);")]
    [TestCase("long Target(Token t) => t;")]
    [TestCase("double Target(Token t) => t;")]
    [TestCase("Base Target(Token t) => t;")]
    [TestCase("Wrapper Target(byte b) => b;")]
    public void SourceUserDefinedConversionsWithStandardStepsLower(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        const string declarations =
            "public class Base { public static implicit operator bool(Base b) => b != null; public static explicit operator int(Base b) => 1; } "
            + "public sealed class Derived : Base { } "
            + "public sealed class Holder { public Derived Item { get; } } "
            + "public readonly struct Token { public static implicit operator int(Token t) => 1; public static implicit operator Derived(Token t) => new Derived(); } "
            + "public readonly struct UnsignedToken { public static implicit operator uint(UnsignedToken t) => 1u; } "
            + "public readonly struct Wrapper { public static implicit operator Wrapper(int x) => default; }";
        using var subject = TypedProgramSubject.Create(member, declarations);
        var lowered = LowerOpaque(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [TestCase("int Target(int n) => (int)new Meters(n);")]
    [TestCase("int Target(int n) { long wide = new Meters(n); return (int)wide; }")]
    [TestCase("int Target(int n) { Meters distance = (byte)n; return (int)distance; }")]
    [TestCase("int Target(int n) { var distance = new Meters(n++); return (int)distance + n; }")]
    public void SourceConversionsReplayTheBodyAndStandardSteps(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        const string declarations = """
            public readonly struct Meters
            {
                public readonly int Value;
                public Meters(int value) { Value = value; }
                public static implicit operator int(Meters value) => value.Value;
                public static implicit operator Meters(int value) => new Meters(value);
            }
            """;
        using var subject = TypedProgramSubject.Create(member, declarations);
        var lowered = subject.LowerSourceCalls();

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        foreach (var n in new[] { -1, 0, 42, 256 })
        {
            var replay = subject.Execute(lowered, [n]);
            Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
            Assert.That(replay.ReturnValue!.Integer, Is.EqualTo((int)subject.Invoke([n])!));
        }
    }

    [TestCase("int[][] Target(Grid grid) => grid;")]
    [TestCase("int[][] Target(Grid grid) => -grid;")]
    public void SourceOperatorsReturnJaggedArraysThroughTheCallFrame(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        const string declarations = """
            public readonly struct Grid
            {
                public readonly int Height;
                public static implicit operator int[][](Grid grid) => new int[grid.Height][];
                public static int[][] operator -(Grid grid) => new int[grid.Height][];
            }
            """;
        using var subject = TypedProgramSubject.Create(member, declarations);
        var lowered = subject.LowerSourceCalls();

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        Assert.That(instructions.OfType<IrCallInstruction>(), Is.Empty);
        Assert.That(instructions.OfType<IrAllocationInstruction>().Count(static allocation => allocation.Length != null), Is.EqualTo(1));
    }

    [TestCase("bool Target(Value v) => v;")]
    [TestCase("bool Target() { Value local = default; return local; }")]
    [TestCase("bool Target(Box b) => b.Field;")]
    [TestCase("bool Target(Value[] a) => a[0];")]
    [TestCase("bool Target(Value? v) => v == null || !v.Value;")]
    [TestCase("bool Target(GenericValue<int> v) => v;")]
    [TestCase("bool Target(GenericValue<int> a, GenericValue<int> b) => a == b;")]
    [TestCase("bool Target(UnexpandedIn a) => !a;")]
    public void ReadOnlySourceConversionsAndOperatorsLowerForLocalsParametersAndFields(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        const string declarations =
            "public readonly struct Value { public readonly int Number; public static implicit operator bool(in Value v) => v.Number != 0; } "
            + "public readonly struct GenericValue<T> { public static implicit operator bool(in GenericValue<T> v) => System.Environment.TickCount != 0; "
            + "public static bool operator ==(in GenericValue<T> a, in GenericValue<T> b) => System.Environment.TickCount != 0; "
            + "public static bool operator !=(in GenericValue<T> a, in GenericValue<T> b) => System.Environment.TickCount == 0; } "
            + "public readonly struct UnexpandedIn { public static bool operator !(in UnexpandedIn v) => System.Environment.TickCount != 0; } "
            + "public sealed class Box { public Value Field; }";
        using var subject = TypedProgramSubject.Create(member, declarations);
        var lowered = LowerOpaque(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [TestCase("bool Target(Flag? f) => (bool)f;", true)]
    [TestCase("bool? Target(Flag? f) => f;", false)]
    [TestCase("bool? Target(Flag f) => f;", false)]
    [TestCase("ulong Target(UnsignedToken? t) => checked((ulong)t);", true)]
    [TestCase("ulong? Target(UnsignedToken? t) => checked((ulong?)t);", false)]
    [TestCase("byte Target(Token? t) => checked((byte)t);", true)]
    [TestCase("int Target(System.IntPtr? p) => (int)p;", true)]
    [TestCase("long? Target(System.IntPtr? p) => (long?)p;", false)]
    [TestCase("Flag? Target(Flag? a, Flag? b) => a + b;", false)]
    [TestCase("Flag? Target(Flag? a) => -a;", false)]
    [TestCase("bool Target(Flag? a, Flag? b) => a == b;", false)]
    public void LiftedUserDefinedConversionsAndOperatorsLower(string member, bool unwrapsNullable)
    {
        ArgumentNullException.ThrowIfNull(member);
        const string declarations =
            "[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit)] "
            + "public readonly struct Flag { [System.Runtime.InteropServices.FieldOffset(0)] public readonly int N; "
            + "public static implicit operator bool(in Flag f) => f.N != 0; "
            + "public static Flag operator +(in Flag a, in Flag b) => default; "
            + "public static Flag operator -(in Flag a) => default; "
            + "public static bool operator ==(in Flag a, in Flag b) => a.N == b.N; "
            + "public static bool operator !=(in Flag a, in Flag b) => a.N != b.N; } "
            + "public readonly struct Token { public static implicit operator int(Token t) => 1; } "
            + "public readonly struct UnsignedToken { public static implicit operator uint(UnsignedToken t) => 1u; }";
        using var subject = TypedProgramSubject.Create(member, declarations);
        var lowered = LowerOpaque(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var calls = lowered
            .Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrCallInstruction>()
            .Select(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name))
            .ToArray();
        Assert.That(calls.Any(static name => name.Contains("get_Value", StringComparison.Ordinal)), Is.EqualTo(unwrapsNullable));
    }

    [TestCase("System.TimeSpan Target(System.TimeSpan t) => -t;")]
    [TestCase("System.TimeSpan Target(System.TimeSpan t) => +t;")]
    [TestCase("System.Numerics.BigInteger Target(System.Numerics.BigInteger x) => -x;")]
    [TestCase("System.Numerics.BigInteger Target(System.Numerics.BigInteger x) => ~x;")]
    [TestCase("System.Numerics.Vector3 Target(System.Numerics.Vector3 v) => -v;")]
    [TestCase("System.Int128 Target(System.Int128 x) => -x;")]
    public void MetadataUnaryOperatorsLowerAsOpaqueCalls(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var calls = lowered
            .Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrCallInstruction>()
            .Select(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name))
            .ToArray();
        Assert.That(calls.Count(static name => name.Contains("op_", StringComparison.Ordinal)), Is.EqualTo(1));
    }

    [TestCase("int[][] Target(Grid grid) => grid;", "op_Implicit")]
    [TestCase("int[][] Target(Grid grid) => -grid;", "op_UnaryNegation")]
    [TestCase("int[][] Target(Grid a, Grid b) => a + b;", "op_Addition")]
    [TestCase("bool Target(Grid a, int[][] b) => a == b;", "op_Equality")]
    [TestCase("Grid Target(Grid a, int[][] b) => a - b;", "op_Subtraction")]
    [TestCase("Grid Target(Grid a, int[][] b) { a += b; return a; }", "op_Addition")]
    [TestCase("dynamic Target(Grid a, Grid b) => a * b;", "op_Multiply")]
    public void MetadataOperatorsUsingJaggedOrDynamicTypesRetainOpaqueEffects(string member, string expectedOperator)
    {
        ArgumentNullException.ThrowIfNull(member);
        const string declaration = """
            public readonly struct Grid
            {
                public static implicit operator int[][](Grid grid) => new int[2][];
                public static int[][] operator -(in Grid grid) => new int[3][];
                public static int[][] operator +(Grid a, Grid b) => new int[2][];
                public static Grid operator +(Grid a, int[][] b) => a;
                public static bool operator ==(Grid a, int[][] b) => b != null;
                public static bool operator !=(Grid a, int[][] b) => b == null;
                public static Grid operator -(Grid a, in int[][] b) => a;
                public static dynamic operator *(Grid a, Grid b) => a;
            }
            """;
        var library = CSharpCompilation.Create(
            "ExternalGridLibrary",
            [CSharpSyntaxTree.ParseText(declaration)],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        using var image = new MemoryStream();
        Assert.That(library.Emit(image).Success, Is.True);
        var references = TestMetadataReferences.Platform.Add(MetadataReference.CreateFromImage(image.ToArray()));
        using var subject = TypedProgramSubject.Create(member, references: references);
        Assert.That(subject.LowerSourceCalls(arrayModels: false, opaqueCalls: false).IsExact, Is.False);
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();
        Assert.That(subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name), Does.Contain(expectedOperator));
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
    }

    [Test]
    public async Task ExternalMetadataUnaryAndReadOnlyOperatorsLower()
    {
        const string declaration =
            "public readonly struct ExtFlag { public readonly int Value; "
            + "public static bool operator true(in ExtFlag f) => f.Value != 0; "
            + "public static bool operator false(in ExtFlag f) => f.Value == 0; "
            + "public static bool operator !(in ExtFlag f) => f.Value == 0; "
            + "public static ExtFlag operator &(in ExtFlag a, in ExtFlag b) => a; "
            + "public static ExtFlag operator |(in ExtFlag a, in ExtFlag b) => a; "
            + "public static implicit operator bool(in ExtFlag f) => f.Value != 0; }";
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary);
        var library = CSharpCompilation.Create(
            "ExternalOperatorLibrary",
            [CSharpSyntaxTree.ParseText(declaration)],
            TestMetadataReferences.Platform,
            options
        );
        using var image = new MemoryStream();
        Assert.That(library.Emit(image).Success, Is.True);

        var tree = CSharpSyntaxTree.ParseText(
            "public static class Consumer { "
                + "public static bool CheckTrue(ExtFlag f) => f ? true : false; "
                + "public static bool CheckNot(ExtFlag f) => !f; "
                + "public static bool CheckConvert(ExtFlag f) => f; "
                + "public static ExtFlag CheckAnd(ExtFlag a, ExtFlag b) => a && b; "
                + "public static ExtFlag CheckOr(ExtFlag a, ExtFlag b) => a || b; }"
        );
        var compilation = CSharpCompilation.Create(
            "Consumer",
            [tree],
            TestMetadataReferences.Platform.Add(MetadataReference.CreateFromImage(image.ToArray())),
            options
        );
        var model = compilation.GetSemanticModel(tree);
        var methods = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .ToArray();

        foreach (var method in methods)
        {
            var context = new TotalLoweringContext(new IrFactory(), model.GetDeclaredSymbol(method)!);
            var lowered = RoslynProgramLowering.LowerCandidate(
                ControlFlowGraph.Create(method, model)!,
                context,
                static _ => true,
                null,
                TestContext.CurrentContext.CancellationToken,
                opaqueCalls: true
            );

            Assert.That(lowered.IsExact, Is.True, method.Identifier.ValueText + ": " + lowered.Classification.Abstention);
        }
    }

    [TestCase("Flag Target(Flag a, Flag b) => a && b;")]
    [TestCase("Flag Target(Flag a, Flag b) => a || b;")]
    public void SourceUserDefinedShortCircuitOperatorsLowerWithOpaqueCalls(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        const string declarations =
            "public readonly struct Flag { "
            + "public static bool operator true(in Flag x) => System.Environment.TickCount != 0; "
            + "public static bool operator false(in Flag x) => System.Environment.TickCount == 0; "
            + "public static Flag operator &(in Flag x, in Flag y) => x; "
            + "public static Flag operator |(in Flag x, in Flag y) => x; }";
        using var subject = TypedProgramSubject.Create(member, declarations);
        var lowered = LowerOpaque(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var calls = lowered
            .Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrCallInstruction>()
            .Select(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name))
            .ToArray();
        Assert.That(calls, Has.Length.EqualTo(2));
    }

    [TestCase("public static Wrapper Target(int x) => x;", "public static implicit operator Wrapper(double value) { SharpProof.Attributes.Contract.Requires(true); return default; }", true)]
    [TestCase("public static Wrapper Target(int x) => x;", "public static implicit operator Wrapper(double value) => default;", false)]
    public async Task SourceUserConversionWithStandardStepEnforcesPreconditionGateInSession(
        string targetMember,
        string operatorMember,
        bool hasPrecondition)
    {
        ArgumentNullException.ThrowIfNull(targetMember);
        ArgumentNullException.ThrowIfNull(operatorMember);

        var source =
            "public readonly struct Wrapper { "
            + operatorMember
            + " } public static class Subject { "
            + targetMember
            + " }";
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp12), "UserConv.cs", cancellationToken: token);
        var compilation = CSharpCompilation.Create(
            "UserConvPreconditions",
            [tree],
            TestMetadataReferences.WithSharpProof,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);
        var model = compilation.GetSemanticModel(tree);
        var root = await tree.GetRootAsync(token);
        var targetSyntax = root.DescendantNodes().OfType<MethodDeclarationSyntax>().Single(static method => method.Identifier.ValueText == "Target");
        var operatorSyntax = root.DescendantNodes().OfType<ConversionOperatorDeclarationSyntax>().Single();
        var targetSymbol = model.GetDeclaredSymbol(targetSyntax, token)!;
        var operatorSymbol = model.GetDeclaredSymbol(operatorSyntax, token)!;
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, targetSymbol) { Compilation = compilation };
        var targetGraph = ControlFlowGraph.Create(targetSyntax, model, token)!;
        var operatorGraph = ControlFlowGraph.Create(operatorSyntax, model, token)!;
        var preparedCount = 0;

        bool Prepare(TotalLoweringContext candidate)
        {
            if (!SymbolEqualityComparer.Default.Equals(candidate.Target, operatorSymbol.OriginalDefinition))
            { return false; }
            preparedCount++;
            var binding = new TotalContractBinder(compilation, factory).BindTotal(candidate);
            Assert.That(binding.IsSuccess, Is.True, binding.Failure.ToString());
            candidate.SourceCallPreconditions =
            [
                .. binding.Clauses
                    .Where(static clause => clause.Kind == BoundContractKind.Requires)
                    .Select(static clause => new TotalSourcePrecondition(clause.Value, clause.SafeCondition, clause.SourceOperation)),
            ];
            return RoslynProgramLowering.LowerCandidate(operatorGraph, candidate, static _ => true, null, token, opaqueCalls: true).IsExact;
        }

        var session = new TotalSourceCallSession(compilation, Prepare, null, token, opaqueCalls: true);
        var lowered = new RoslynTotalProgramLowerer(context, token, session).Lower(targetGraph);

        Assert.That(preparedCount, Is.GreaterThanOrEqualTo(1));
        if (hasPrecondition)
        {
            // TotalSourceCallSession.TryPrepare continues to refuse conversions with preconditions.
            Assert.That(lowered.IsExact, Is.False);
        }
        else
        {
            Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
            Assert.That(lowered.CallPreconditions, Is.Empty);
        }
    }

    [TestCase("public static int? Target(Outer.Token? value) => value;", "public static readonly Token Zero = new(0);", "", true)]
    [TestCase("public static Outer.Token Target(Outer.Token a, Outer.Token b) => a && b;", "public static readonly Token Zero = new(0);", "", true)]
    [TestCase("public static int? Target(Outer.Token? value) => value;", "public static readonly Token Zero = Init(); static Token Init() { System.Console.WriteLine(\"bad\"); return default; }", "", false)]
    [TestCase("public static int? Target(Outer.Token? value) => value;", "public static readonly Token Zero = new(0);", "SharpProof.Attributes.Contract.Requires(true); ", false)]
    public async Task NestedTypeOpaqueUserOperatorsHonorOwnInitializerAndPreconditionGates(
        string targetMember,
        string tokenInitializer,
        string conversionBodyPrefix,
        bool expectedExact)
    {
        var source = $$"""
            public static class Outer
            {
                static Outer() { System.Console.WriteLine("outer"); }
                public readonly struct Token
                {
                    {{tokenInitializer}}
                    public readonly int Value;
                    public Token(int value) { Value = value; }
                    public static implicit operator int(in Token value) { {{conversionBodyPrefix}}return value.Value; }
                    public static bool operator true(Token value) => value.Value != 0;
                    public static bool operator false(Token value) => value.Value == 0;
                    public static Token operator &(Token a, Token b) => a;
                }
            }
            public static class Consumer
            {
                {{targetMember}}
            }
            """;
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp12), "NestedOp.cs", cancellationToken: token);
        var compilation = CSharpCompilation.Create(
            "NestedUserOperators",
            [tree],
            TestMetadataReferences.WithSharpProof,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);
        var model = compilation.GetSemanticModel(tree);
        var root = await tree.GetRootAsync(token);
        var targetSyntax = root.DescendantNodes().OfType<MethodDeclarationSyntax>().Single(static m => m.Identifier.ValueText == "Target");
        var targetSymbol = model.GetDeclaredSymbol(targetSyntax, token)!;
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, targetSymbol) { Compilation = compilation };
        var graph = ControlFlowGraph.Create(targetSyntax, model, token)!;

        bool Prepare(TotalLoweringContext candidate)
        {
            var binding = new TotalContractBinder(compilation, factory).BindTotal(candidate);
            if (!binding.IsSuccess)
            { return false; }
            candidate.SourceCallPreconditions =
            [
                .. binding.Clauses
                    .Where(static clause => clause.Kind == BoundContractKind.Requires)
                    .Select(static clause => new TotalSourcePrecondition(clause.Value, clause.SafeCondition, clause.SourceOperation)),
            ];
            return candidate.Target.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(token) is BaseMethodDeclarationSyntax body
                && RoslynProgramLowering.LowerCandidate(ControlFlowGraph.Create(body, model, token)!, candidate, static _ => true, null, token, opaqueCalls: true).IsExact;
        }

        var session = new TotalSourceCallSession(compilation, Prepare, null, token, opaqueCalls: true);
        var lowered = new RoslynTotalProgramLowerer(context, token, session).Lower(graph);

        Assert.That(lowered.IsExact, Is.EqualTo(expectedExact), lowered.Classification.Abstention.ToString());
    }

    [Test]
    public async Task ExternalMetadataInOperatorWithIdentityConversionExposesLocalStorage()
    {
        const string declaration =
            "public struct ExtCell { public int Value; "
            + "public static int operator +(in ExtCell c) { System.Runtime.CompilerServices.Unsafe.AsRef(in c).Value = 99; return 0; } }";
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary);
        var library = CSharpCompilation.Create(
            "ExtCellLibrary",
            [CSharpSyntaxTree.ParseText(declaration)],
            TestMetadataReferences.Platform,
            options
        );
        using var image = new MemoryStream();
        Assert.That(library.Emit(image).Success, Is.True);

        var tree = CSharpSyntaxTree.ParseText(
            "public static class Consumer { "
                + "public static int CheckIdentityCast(ExtCell c) { _ = +(ExtCell)c; return c.Value; } "
                + "public static int CheckDirect(ExtCell c) { _ = +c; return c.Value; } }"
        );
        var compilation = CSharpCompilation.Create(
            "Consumer",
            [tree],
            TestMetadataReferences.Platform.Add(MetadataReference.CreateFromImage(image.ToArray())),
            options
        );
        CompilationAssert.NoErrors(compilation);
        var model = compilation.GetSemanticModel(tree);
        var methods = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .ToArray();

        foreach (var method in methods)
        {
            var symbol = model.GetDeclaredSymbol(method)!;
            var factory = new IrFactory();
            var context = new TotalLoweringContext(factory, symbol) { Compilation = compilation };
            var paramVar = context.Variable(symbol.Parameters[0]);
            var graph = ControlFlowGraph.Create(method, model, TestContext.CurrentContext.CancellationToken)!;
            var lowered = RoslynProgramLowering.LowerCandidate(
                graph,
                context,
                static _ => true,
                null,
                TestContext.CurrentContext.CancellationToken,
                opaqueCalls: true
            );

            Assert.That(lowered.IsExact, Is.True, $"{method.Identifier.ValueText}: {lowered.Classification.Abstention}");
            var writesParam = lowered.Program.Blocks
                .SelectMany(static block => block.Instructions)
                .OfType<IrAssignInstruction>()
                .Any(assign => assign.Target == paramVar);
            Assert.That(writesParam, Is.True, $"{method.Identifier.ValueText} did not emit IrAssignInstruction for parameter storage");
        }
    }
}
