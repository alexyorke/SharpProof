using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// An opaque call invalidates the whole heap, so a by-reference place matters
// only when the caller keeps its value in a slot. These tests pin both sides:
// places without a slot need nothing more, and every tracked slot is forgotten.
[TestFixture]
public sealed class UntrackedReferencePlaceLoweringTests
{
    private const string Support = """
        public struct Point { public int X; public int Y; }
        public class Owner { public int Value; public Point P; public Point[] Ps; public Owner Next; }
        public class Sink { public Sink(ref int value) { value = 0; } public Sink(ref int value, in int input) { value = input - 1; } }
        public class Reader { public int Copy; public Reader(in int input) { Copy = input; } public Reader(in int first, in int last) { Copy = first; } }
        public static class Store
        {
            public static int Count; public static int Other; public static volatile int Shared;
            [System.ThreadStatic] public static int Local;
        }
        public static class Late { public static int Count = int.Parse("1"); static Late() { } }
        public sealed class Failure : System.Exception { public Failure(ref int value) : base("write") { value++; } }
        public static class Calls
        {
            public static void Zero(ref int value) { value = 0; }
            public static void Mixed(ref int left, out int right) { left++; right = 2; var reference = __makeref(left); }
            public static void Both(ref int left, ref int right) { left = 1; right = 2; }
            public static void Lower(ref int left, in int right) { left = right - 1; }
            public static void Swap<T>(ref T left, ref T right) { var old = left; left = right; right = old; }
        }
        """;

    private const string ExplicitLayout =
        "[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit)] public struct Box { "
        + "[System.Runtime.InteropServices.FieldOffset(0)] public int X; [System.Runtime.InteropServices.FieldOffset(0)] public int Overlap; ";

    [TestCase("static void Run(int[] a, int i, int j) => Calls.Swap(ref a[i], ref a[j]);")]
    [TestCase("static void Run(string[] a) => Calls.Swap(ref a[0], ref a[1]);")]
    [TestCase("static void Run(Owner o) => Calls.Zero(ref o.P.X);")]
    [TestCase("static void Run(Owner o) => Calls.Zero(ref o.Next.Next.Next.Value);")]
    [TestCase("static void Run(Owner o, int i) => Calls.Zero(ref o.Ps[i].X);")]
    [TestCase("static void Run(Point[] a) => new Sink(ref a[0].Y);")]
    [TestCase("static object Run(int[] a) => new Failure(ref a[0]);")]
    [TestCase("static int Run(int x) { var a = new int[1]; Calls.Mixed(ref a[0], out x); return x; }")]
    [TestCase("static void Run(int[] a) => System.Threading.Volatile.Write(ref a[0], 1);")]
    [TestCase("static void Run() => Calls.Zero(ref Store.Count);")]
    [TestCase("static void Run() { try { Calls.Zero(ref Store.Count); } catch { } }")]
    [TestCase("static object Run() => new Sink(ref Store.Count);")]
    [TestCase("static object Run() => new Reader(in Store.Count);")]
    [TestCase("static object Run(Owner o) => new Reader(in o.P.X);")]
    [TestCase("static object Run(int[] a) => new Reader(in a[0]);")]
    [TestCase("static object Run(Owner o, int n) { try { return new Reader(in n, o.Value); } catch { return null; } }")]
    public void PlacesWithoutASlotNeedOnlyTheOpaqueCall(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var (lowered, context) = Lower(Support + "public static class Subject { public " + member + " }");

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        _ = SingleOpaqueCall(lowered, context);
    }

    // Both parameters name one location. Expanding the callee would give them
    // separate storage and conclude that the location holds 1.
    [TestCase("static int Run(Owner o) { Calls.Both(ref o.Value, ref o.Value); return o.Value; }")]
    [TestCase("static int Run(int[] a) { Calls.Both(ref a[0], ref a[0]); return a[0]; }")]
    [TestCase("static int Run(Owner o, Owner q) { Calls.Both(ref o.P.X, ref q.P.X); return o.P.X; }")]
    [TestCase("static int Run() { Calls.Both(ref Store.Count, ref Store.Count); return Store.Count; }")]
    [TestCase("static int Run(Point p) { Calls.Both(ref p.X, ref p.X); return p.X; }")]
    [TestCase("static int Run(int n) { Calls.Lower(ref n, in n); return n; }")]
    [TestCase("static int Run(int n) { Calls.Both(ref n, ref n); return n; }")]
    [TestCase("static int Run(ref int n) { Calls.Both(ref n, ref n); return n; }")]
    [TestCase("static int Run(Point p) { Calls.Mixed(ref p.X, out p.X); return p.X; }")]
    public void PossiblyAliasedPlacesNeverReachAnExpandedCallee(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var source = Support + "public static class Subject { public " + member + " }";
        var (lowered, context) = Lower(source);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        _ = SingleOpaqueCall(lowered, context);
        Assert.That(Lower(source, unknownCalls: false).Lowered.IsExact, Is.False);
    }

    // Another thread or an unfinished type initializer can own these locations.
    [TestCase("Store.Shared")]
    [TestCase("Store.Local")]
    [TestCase("Late.Count")]
    public void StaticsWithoutOrdinaryStorageStayRejected(string place)
    {
        var (lowered, _) = Lower(Support + "public static class Subject { public static void Run() => Calls.Zero(ref " + place + "); }");

        Assert.That(lowered.IsExact, Is.False);
    }

    [Test]
    public void ACapturedTemporaryNeedsNoStorage()
    {
        var (lowered, _) = Lower(Support + "public static class Subject { public static object Run(Owner o) => new Reader(o?.Value ?? 0, o?.P.X ?? Store.Count); }");

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    // The later argument stores to the captured variable, so the capture is not a temporary.
    [TestCase("int n, bool b", "new Reader(in n, b ? 1 : 2)")]
    [TestCase("int[] a, bool b", "new Reader(in a[0], b ? a[0] = 1 : 2)")]
    public void ACapturedVariableIsNotATemporary(string parameters, string creation)
    {
        var (lowered, _) = Lower(Support + "public static class Subject { public static object Run(" + parameters + ") => " + creation + "; }");

        Assert.That(lowered.IsExact, Is.False);
    }

    [TestCase("Calls.Both(ref p.X, ref q.X);")]
    [TestCase("Calls.Swap(ref p.X, ref q.Y);")]
    public void EverySlotBehindAComponentIsForgotten(string call)
    {
        var (lowered, context) = Lower(Support + "public static class Subject { public static int Run(Point p, Point q) { " + call + " return p.X + q.X; } }");

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        foreach (var name in new[] { "p", "q" })
        { AssertForgottenAfterCall(lowered, context, context.Variables.Single(binding => binding.Symbol.Name == name).Variable); }
    }

    [TestCase("public struct Box { public int X; public double Scale; ", "Box")]
    [TestCase("public struct Box<T> { public int X; public T Item; ", "Box")]
    [TestCase(ExplicitLayout, "Box")]
    public void AnUnmodeledStructReceiverHasNoSlotToForget(string declaration, string name)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        ArgumentNullException.ThrowIfNull(name);

        foreach (var call in new[] { "Calls.Zero(ref X);", "new Sink(ref this.X);", "System.Threading.Volatile.Write(ref X, 0);" })
        {
            var (lowered, context) = Lower(Support + declaration + "public int Run() { " + call + " return X; } }", name);

            Assert.That(lowered.IsExact, Is.True, call + " " + lowered.Classification.Abstention);
            Assert.That(context.Receiver, Is.Null, call);
            _ = SingleOpaqueCall(lowered, context);
        }
    }

    [TestCase("Calls.Zero(ref @);")]
    [TestCase("new Sink(ref @);")]
    [TestCase("System.Threading.Volatile.Write(ref @, 0);")]
    [TestCase("int.TryParse(\"0\", out @);")]
    [TestCase("try { Calls.Zero(ref @); } catch { }")]
    [TestCase("try { System.Threading.Volatile.Write(ref @, 0); } catch { }")]
    public void ATrackedStructSlotIsForgottenWhenItsFieldIsPassed(string call)
    {
        ArgumentNullException.ThrowIfNull(call);

        var (local, localContext) = Lower(
            Support + "public static class Subject { public static int Run() { Point p = default; p.X = 1; "
                + call.Replace("@", "p.X", StringComparison.Ordinal) + " return p.X; } }");
        Assert.That(local.IsExact, Is.True, local.Classification.Abstention.ToString());
        var slot = localContext.Variables.Single(static binding => binding.Symbol.Name == "p").Variable;
        AssertForgottenAfterCall(local, localContext, slot);

        var (receiver, receiverContext) = Lower(
            Support + "public struct Subject { public int X; public int Run() { X = 1; "
                + call.Replace("@", "X", StringComparison.Ordinal) + " return X; } }");
        Assert.That(receiver.IsExact, Is.True, receiver.Classification.Abstention.ToString());
        Assert.That(receiverContext.Receiver, Is.Not.Null);
        AssertForgottenAfterCall(receiver, receiverContext, receiverContext.Receiver!.Current);
    }

    private static void AssertForgottenAfterCall(FrontendProgramLoweringResult lowered, TotalLoweringContext context, IrVarId slot)
    {
        _ = SingleOpaqueCall(lowered, context);
        // The call writes the slot on its normal continuation, or before the
        // branch when an enclosing handler can observe it.
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var unknowns = instructions.OfType<IrHavocInstruction>().SelectMany(static havoc => havoc.Variables).ToHashSet();
        Assert.That(instructions.OfType<IrAssignInstruction>().Any(assign => assign.Target == slot &&
            assign.Value is IrVariableTerm value && unknowns.Contains(value.Variable)), Is.True);
    }

    private static IrCallInstruction SingleOpaqueCall(FrontendProgramLoweringResult lowered, TotalLoweringContext context)
    {
        return lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>()
            .Single(call => IrOpaqueCallSite.Effects(context.Factory, call.Operation) == IrOpaqueCallEffects.All);
    }

    private static (FrontendProgramLoweringResult Lowered, TotalLoweringContext Context) Lower(string source, string type = "Subject",
        bool unknownCalls = true)
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp12), cancellationToken: token);
        var compilation = CSharpCompilation.Create("UntrackedReferencePlaceSubject", [tree], TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Assert.That(compilation.GetDiagnostics(token).Where(static item => item.Severity == DiagnosticSeverity.Error), Is.Empty);
        var method = tree.GetRoot(token).DescendantNodes().OfType<TypeDeclarationSyntax>()
            .Single(item => item.Identifier.ValueText == type)
            .Members.OfType<MethodDeclarationSyntax>().Single(static item => item.Identifier.ValueText == "Run");
        var model = compilation.GetSemanticModel(tree);
        var context = new TotalLoweringContext(new IrFactory(), model.GetDeclaredSymbol(method, token)!)
        {
            AdmitsReferenceParameters = true,
            AdmitsUnknownInitializerCalls = unknownCalls,
        };
        context.ModelReceiver();
        var lowered = RoslynProgramLowering.LowerCandidate(ControlFlowGraph.Create(method, model, token)!, context, static _ => true, null,
            token, opaqueCalls: true);
        return (lowered, context);
    }
}
