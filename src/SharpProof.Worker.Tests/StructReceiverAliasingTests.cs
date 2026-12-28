using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// C# gives a member of a struct that is not called on a copy the place that
// holds the struct. It takes the place before the arguments, and the member
// reads it when it runs: after the arguments, and again after any code it calls
// that can reach the place.
[TestFixture]
public sealed class StructReceiverAliasingTests
{
    private const string Types = """
        using SharpProof.Attributes;
        public struct Cell
        {
            public int Number;
            public Cell(int number) { Number = number; }
            public readonly int Plus(int ignored) => Number;
            public readonly int Second(int first, int second) => Number;
            public readonly int this[int ignored] => Number;
            public readonly int Required(int ignored) { Contract.Requires(Number == 1); return 0; }
            public readonly bool Same(System.Action action) { var before = Number; action(); return before == Number; }
            public readonly bool Replacing(ref Pair other) { var before = Number; other = default; return before == Number; }
            public readonly bool Storing(ref Pair other) { var before = Number; other.Left = new Cell(5); return before == Number; }
        }
        public struct Pair
        {
            public Cell Left;
            public int Right;
            public int Bump() { Left = new Cell(5); return 0; }
            public int Probe() { Left = new Cell(1); return Left.Plus(Bump()); }
        }
        public sealed class Built
        {
            private readonly Cell cell;
            public readonly int Seen;
            public Built() { cell = new Cell(1); Seen = cell.Plus((cell = new Cell(5)).Number); }
        }
        public struct Wrapped
        {
            public Cell Inner;
            public int Seen;
            public Wrapped(int ignored) { Inner = new Cell(1); Seen = 0; Seen = Inner.Plus((Inner = new Cell(5)).Number); }
        }
        public sealed class Holder
        {
            public Cell Field;
            public readonly Cell Constant;
            public int Auto { get; set; }
            public int Reset() { Field = new Cell(5); return 0; }
        }
        public static class Writers
        {
            public static Cell Shared;
            public static int ClearShared() { Shared = new Cell(5); return 0; }
            public static int Overwrite(Cell[] cells) { cells[0] = new Cell(5); return 0; }
            public static int Replace(ref Pair pair) { pair = default; return 0; }
            public static int Zero() => 0;
        }
        """;

    // Execution returns something else than 1 for each: an argument stores into
    // the place after the member has taken it and before the member reads it.
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); var p = new Pair(); p.Left = new Cell(1); return p.Left.Plus((p = default).Right); }"
    )]
    [TestCase(
        "public static int M(Pair p) { Contract.Ensures(Contract.Result<int>() == 1); p.Left = new Cell(1); return p.Left.Plus((p = default).Right); }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); var p = new Pair(); p.Left = new Cell(1); return p.Left[(p = default).Right]; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); var p = new Pair(); p.Left = new Cell(1); return p.Left.Plus((p.Left = new Cell(5)).Number); }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); var p = new Pair(); p.Left = new Cell(1); return p.Left.Plus(p.Bump()); }"
    )]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 1); var p = new Pair(); return p.Probe(); }")]
    // A branching argument makes the compiler's graph capture the receiver and
    // every earlier argument.
    [TestCase(
        "public static int M(bool b) { Contract.Requires(b); Contract.Ensures(Contract.Result<int>() == 1); var p = new Pair(); p.Left = new Cell(1); return p.Left.Plus(b ? (p = default).Right : 0); }"
    )]
    [TestCase(
        "public static int M(bool b) { Contract.Ensures(Contract.Result<int>() == 1); var p = new Pair(); p.Left = new Cell(1); return p.Left.Second((p = default).Right, b ? 1 : 0); }"
    )]
    // A constructor may store into a readonly field.
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 1); return new Built().Seen; }")]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 1); return new Wrapped(0).Seen; }")]
    // A struct held in an object, an element or a static field.
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); var h = new Holder(); h.Field = new Cell(1); return h.Field.Plus(h.Reset()); }"
    )]
    [TestCase(
        "public static int M(Cell[] a) { Contract.Requires(a != null && a.Length > 0); Contract.Ensures(Contract.Result<int>() == 1); a[0] = new Cell(1); return a[0].Plus(Writers.Overwrite(a)); }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); Writers.Shared = new Cell(1); return Writers.Shared.Plus(Writers.ClearShared()); }"
    )]
    // A struct variable passed by reference alongside a field of it.
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); var p = new Pair(); p.Left = new Cell(1); return p.Left.Plus(Writers.Replace(ref p)); }"
    )]
    public async Task AReceiverTheArgumentsStoreIntoIsNotProven(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        Assert.That(Execute(member), Is.Not.EqualTo(1));

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task APreconditionOnTheReceiverSeesWhatTheArgumentsDid()
    {
        var result = await ResultAsync(
            "public static int M() { var p = new Pair(); p.Left = new Cell(1); return p.Left.Required((p = default).Right); }",
            WorkerClaimKind.CallPrecondition
        );

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    // The member itself runs code that may store into the place: a delegate, or
    // a store through a ref parameter that holds it. A call inside a try with a
    // filter is lowered into the caller's own graph.
    [TestCase(
        "public static bool M(Holder h, System.Action a) { Contract.Requires(h != null); Contract.Ensures(Contract.Result<bool>()); return h.Field.Same(a); }"
    )]
    [TestCase(
        "public static bool M(Holder h, System.Action a, bool f) { Contract.Requires(h != null); Contract.Ensures(Contract.Result<bool>()); "
            + "try { return h.Field.Same(a); } catch (System.Exception) when (f) { return true; } }"
    )]
    [TestCase(
        "public static bool M(Cell[] c, System.Action a, bool f) { Contract.Requires(c != null && c.Length > 0); Contract.Ensures(Contract.Result<bool>()); "
            + "try { return c[0].Same(a); } catch (System.Exception) when (f) { return true; } }"
    )]
    [TestCase(
        "public static bool M() { Contract.Ensures(Contract.Result<bool>()); var p = new Pair(); p.Left = new Cell(1); return p.Left.Replacing(ref p); }"
    )]
    [TestCase(
        "public static bool M() { Contract.Ensures(Contract.Result<bool>()); var p = new Pair(); p.Left = new Cell(1); return p.Left.Storing(ref p); }"
    )]
    [TestCase(
        "public static bool Inner() { var p = new Pair(); p.Left = new Cell(1); return p.Left.Replacing(ref p); } "
            + "public static bool M(bool f) { Contract.Ensures(Contract.Result<bool>()); try { return Inner(); } catch (System.Exception) when (f) { return true; } }"
    )]
    [TestCase(
        "public static bool Inner() { var p = new Pair(); p.Left = new Cell(1); return p.Left.Storing(ref p); } "
            + "public static bool M(bool f) { Contract.Ensures(Contract.Result<bool>()); try { return Inner(); } catch (System.Exception) when (f) { return true; } }"
    )]
    public async Task CodeTheMemberRunsMayStoreIntoItsReceiver(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    // A call through a type parameter that the frame specializes to a struct runs the struct's own
    // override of an object member on the place that holds it: the override may store into it, so the
    // claim is not proven. A readonly override or a member the struct does not override cannot, so a
    // claim that holds is never refuted.
    private const string Overrides =
        "public struct Mutating { public int N; public override int GetHashCode() { N = 5; return 0; } } "
        + "public struct Reading { public int N; public override readonly int GetHashCode() => 0; } "
        + "static void Hash<T>(ref T t) where T : struct { _ = t.GetHashCode(); } "
        + "static void Kind<T>(ref T t) where T : struct { _ = t.GetType(); } ";

    [Test]
    public async Task AnOverrideThroughATypeParameterMayStoreIntoTheStruct()
    {
        var member =
            Overrides
            + "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); var s = new Mutating(); Hash(ref s); return s.N; }";

        Assert.That(Execute(member), Is.EqualTo(5));

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("Hash")]
    [TestCase("Kind")]
    public async Task AReadOnlyOverrideOrAnInheritedMemberIsNotRefuted(string call)
    {
        System.ArgumentNullException.ThrowIfNull(call);

        var member =
            Overrides
            + "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); var s = new Reading(); "
            + call
            + "(ref s); return s.N; }";

        Assert.That(Execute(member), Is.EqualTo(0));

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Refuted), result.Reason.ToString());
    }

    // Arguments that only read leave the receiver as it was read.
    [TestCase("int x", "x + p.Right")]
    [TestCase("bool b, int x", "b ? x : -x")]
    [TestCase("bool b, int x", "b && x > 0 ? 1 : 0")]
    [TestCase("int? n", "n ?? 0")]
    [TestCase("int[] a", "a != null && a.Length > 0 ? a[0] : (int)0L")]
    [TestCase("Holder h", "h == null ? default : h.Auto")]
    public async Task ArgumentsThatOnlyReadKeepTheReceiver(string parameters, string argument)
    {
        System.ArgumentNullException.ThrowIfNull(parameters);
        System.ArgumentNullException.ThrowIfNull(argument);

        var result = await ResultAsync(
            "public static int M("
                + parameters
                + ") { Contract.Ensures(Contract.Result<int>() == 1); "
                + "var p = new Pair(); p.Left = new Cell(1); return p.Left.Plus("
                + argument
                + "); }"
        );

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    // C# copies a value before the arguments, and no code can store into a
    // readonly field outside its constructor.
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 1); return new Cell(1).Plus(Writers.Zero()); }")]
    [TestCase(
        "public static bool M(Holder h) { Contract.Requires(h != null); Contract.Ensures(Contract.Result<bool>()); var before = h.Constant.Number; return before == h.Constant.Plus(Writers.Zero()); }"
    )]
    [TestCase(
        "public static bool M(Holder h) { Contract.Requires(h != null); Contract.Ensures(Contract.Result<bool>()); var before = h.Field.Number; return before == h.Field.Plus(0); }"
    )]
    // A branching argument captures the converted one before it.
    [TestCase(
        "public static int M(bool b, char c) { Contract.Ensures(Contract.Result<int>() == 1); var p = new Pair(); p.Left = new Cell(1); return p.Left.Second(c, b ? 1 : 0); }"
    )]
    public async Task AReceiverNoArgumentCanChangeIsStillRead(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static string Source(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);
        return Types + "\npublic static class C { " + member + " }\n";
    }

    // What `C.M` returns when run, with the contract calls compiled out.
    private static object? Execute(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);
        var source = Source(member);
        using var image = new MemoryStream();
        var emission = TestCompilation
            .Create("StructReceiverOracle", source)
            .RemoveAllSyntaxTrees()
            .AddSyntaxTrees(CSharpSyntaxTree.ParseText(source))
            .Emit(image);
        Assert.That(emission.Success, Is.True, string.Join("\n", emission.Diagnostics));
        image.Position = 0;
        var context = new System.Runtime.Loader.AssemblyLoadContext("StructReceiverOracle", isCollectible: true);
        try
        {
            var method = context.LoadFromStream(image).GetType("C")!.GetMethod("M")!;
            return method.Invoke(
                null,
                [
                    .. method
                        .GetParameters()
                        .Select(static parameter =>
                            parameter.ParameterType == typeof(bool) ? true
                            : parameter.ParameterType.IsArray ? Array.CreateInstance(parameter.ParameterType.GetElementType()!, 1)
                            : Activator.CreateInstance(parameter.ParameterType)
                        ),
                ]
            );
        }
        finally
        {
            context.Unload();
        }
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member, WorkerClaimKind kind = WorkerClaimKind.Postcondition)
    {
        System.ArgumentNullException.ThrowIfNull(member);
        using var project = await ShadowTestProject.CreateAsync(Source(member));
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(
            response.RunStatus,
            Is.EqualTo(WorkerRunStatus.Complete),
            response.FailureReason + ": " + string.Join("; ", response.Errors.Select(static error => error.ToString()))
        );
        var claim = response.Manifest.Claims.Single(claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal) && claim.Kind == kind
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
