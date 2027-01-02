using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class EventLoweringTests
{
    [TestCase("class", "bool Has(Box other) => other.E != null;", true)]
    [TestCase("struct", "bool Has() => E != null;", false)]
    [TestCase("struct", "bool Has(Box other) => other.E != null;", false)]
    [TestCase("struct", "bool Has(Box[] values) => values[0].E != null;", true)]
    public void EventReadsKeepTheReceiverFaultsAndStateRead(string kind, string member, bool nullFault)
    {
        var tree = CSharpSyntaxTree.ParseText(
            "public " + kind + " Box { public event System.Action E; public " + member + " }");
        var compilation = CSharpCompilation.Create("EventReceiver", [tree], TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        CompilationAssert.NoErrors(compilation);
        var model = compilation.GetSemanticModel(tree);
        var method = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Single();
        var context = new TotalLoweringContext(new IrFactory(), (IMethodSymbol)model.GetDeclaredSymbol(method)!)
        {
            AdmitsReferenceParameters = true
        };
        context.ModelReceiver();
        var lowered = RoslynProgramLowering.LowerCandidate(ControlFlowGraph.Create(method, model)!, context,
            static _ => true, null, TestContext.CurrentContext.CancellationToken, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(block => block.Instructions).ToImmutableArray();
        var read = instructions.OfType<IrHavocInstruction>().Single(instruction =>
            IrOperationSites.ReadsState(context.Factory, instruction.Operation));
        Assert.That(read.Origin, Is.EqualTo(IrHavocOrigin.Approximation));
        Assert.That(instructions.OfType<IrThrowInstruction>().Any(thrown => thrown.ExceptionKind == IrExceptionKind.NullReference),
            Is.EqualTo(nullFault));
    }

    [TestCase("void Target() { S?.Invoke(); } public static event System.Action S;")]
    [TestCase("void Target() { S(); } public static event System.Action S;")]
    [TestCase("void Target() { var h = S; if (h != null) h(); } public static event System.Action S;")]
    [TestCase("void Target() { if (S is { } h) h(); } public static event System.Action S;")]
    [TestCase("bool Target() { return S != null; } public static event System.Action S;")]
    [TestCase("void Target(System.Action h) { S += h; } public static event System.Action S;")]
    [TestCase("void Target(System.Action h) { S -= h; } public static event System.Action S;")]
    [TestCase("void Target() { S += () => { }; } public static event System.Action S;")]
    [TestCase("void Target() { S += H; } static void H() { } public static event System.Action S;")]
    [TestCase("void Target(Box b, System.Action h) { b.E += h; } public sealed class Box { public event System.Action E; }")]
    [TestCase("void Target(Box b, System.Action h) { b.E -= h; } public sealed class Box { public event System.Action E; }")]
    [TestCase(
        "void Target(Box b, System.Action h) { b.E += h; } public sealed class Box { public event System.Action E { add { } remove { } } }"
    )]
    [TestCase(
        "void Target(Box b, System.Action h) { b.E -= h; } public sealed class Box { public event System.Action E { add { } remove { } } }"
    )]
    [TestCase(
        "void Target(Box b, System.Action h) { b.E += h; } public sealed class Box { static Box() { System.Console.WriteLine(); } public event System.Action E { add { } remove { } } }"
    )]
    [TestCase(
        "void Target(System.Action h) { Box.E += h; } public sealed class Box { public static event System.Action E { add { } remove { } } }"
    )]
    [TestCase(
        "void Target(System.Action h) { Box.E -= h; } public sealed class Box { public static event System.Action E { add { } remove { } } }"
    )]
    [TestCase(
        "void Target(System.Action h) { Box.E += h; } public struct Box { public static event System.Action E { add { } remove { } } }"
    )]
    [TestCase(
        "void Target(System.Func<Box> f, System.Action h) { f().E += h; } public struct Box { public event System.Action E { add { } remove { } } }"
    )]
    [TestCase(
        "void Target(Box b, System.Action h, bool f) { b.E += f ? h : null; } public sealed class Box { public event System.Action E; }"
    )]
    [TestCase("void Target(System.AppDomain d, System.EventHandler h) { d.ProcessExit += h; }")]
    [TestCase("void Target(System.EventHandler h) { System.AppDomain.CurrentDomain.ProcessExit -= h; }")]
    [TestCase("void Target(I i, System.Action h) { i.E += h; } public interface I { event System.Action E; }")]
    [TestCase(
        "void Target(B b, System.Action h) { b.E += h; } public class B { public virtual event System.Action E { add { } remove { } } }"
    )]
    public void EventUseLowersExactly(string members)
    {
        using var subject = TypedProgramSubject.Create(members);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var instructions = lowered.Program.Blocks.SelectMany(block => block.Instructions).ToImmutableArray();

        Assert.That(instructions.OfType<IrAssumeInstruction>(), Is.Empty);
    }

    [TestCase("int Target(int n) { System.Action h; (h, n) = (S, n + 1); h?.Invoke(); return n; } public static event System.Action S;")]
    [TestCase("(System.Action, int) Target(int n) => (S, n); public static event System.Action S;")]
    [TestCase("(int, (System.Action, int)) Target(int n) => (n, (S, n)); public static event System.Action S;")]
    public void EventTupleValuesKeepTheStorageRead(string members)
    {
        using var subject = TypedProgramSubject.Create(members);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var reads = lowered.Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrHavocInstruction>()
            .Where(read => IrOperationSites.ReadsStaticField(subject.Factory, read.Operation));
        Assert.That(reads.Count(), Is.EqualTo(1));
    }

    [TestCase("void Target() { S = null; } public static event System.Action S;")]
    [TestCase("void Target(System.Action h) { S = h; } public static event System.Action S;")]
    [TestCase("void Target(System.Action h) { ((S, _), _) = ((h, 0), 1); } public static event System.Action S;")]
    [TestCase("void Target(System.Action h) { S ??= h; } public static event System.Action S;")]
    [TestCase("void Target() { System.Threading.Interlocked.Exchange(ref S, null); } public static event System.Action S;")]
    [TestCase("void Target() { ref System.Action r = ref S; r = null; } public static event System.Action S;")]
    [TestCase(
        "void Target(System.Action h) { Box.E += h; } public sealed class Box { static Box() { System.Console.WriteLine(); } public static event System.Action E { add { } remove { } } }"
    )]
    [TestCase(
        "void Target(Box b, System.Action h) { b.E += h; } public struct Box { public event System.Action E { add { } remove { } } }"
    )]
    [TestCase(
        "void Target(System.Action h) { Box.S += h; } public sealed class Box { public static event System.Action S; static Box() { System.Console.WriteLine(); } }"
    )]
    public void EventWriteOrUncheckedAccessorStillAbstains(string members)
    {
        using var subject = TypedProgramSubject.Create(members);

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void ExplicitAccessorsRequireACompleteCheckWithoutPreconditions(bool checkedAccessor)
    {
        using var subject = TypedProgramSubject.Create(
            "void Target(Box b, System.Action h) { b.E += h; }",
            "public sealed class Box { public event System.Action E { add { } remove { } } }"
        );
        var lowering = RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            subject.Context,
            callee =>
            {
                if (checkedAccessor)
                {
                    callee.SourceCallPreconditions =
                    [
                        new(callee.Factory.Boolean(true), callee.Factory.Boolean(true), callee.Factory.CreateOperation("requires")),
                    ];
                }
                return checkedAccessor;
            },
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(lowering.IsExact, Is.False);
    }

    [Test]
    public void ExplicitAccessorRetainsOpaqueEffectsAndChecksTheOriginalReceiver()
    {
        using var subject = TypedProgramSubject.Create(
            "void Target(Box b, System.Action h) { b.E += Replace(b = null, h); } "
                + "static System.Action Replace(Box other, System.Action h) => h;",
            "public sealed class Box { public event System.Action E { add { } remove { } } }"
        );
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var call = instructions.OfType<IrCallInstruction>().Single();

        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(
            instructions.OfType<IrThrowInstruction>().Any(static instruction => instruction.ExceptionKind == IrExceptionKind.NullReference),
            Is.True
        );
    }

    [Test]
    public void PartialEventExplicitAccessorLowersExactly()
    {
        using var subject = TypedProgramSubject.Create(
            "void Target(Box b, System.Action h) { b.E += h; } "
                + "public partial class Box { public partial event System.Action E; } "
                + "public partial class Box { public partial event System.Action E { add { } remove { } } }",
            languageVersion: Microsoft.CodeAnalysis.CSharp.LanguageVersion.Preview
        );

        Assert.That(
            subject.LowerSourceCalls(false, opaqueCalls: true).IsExact,
            Is.True
        );
    }
}
