using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class PropertyPatternTests
{
    private const string Types =
        "using SharpProof.Attributes;\n"
        + "public class Node { public int Count; public string Name; public Node Next; }\n"
        + "public sealed class Log { public int Reads; }\n"
        + "public sealed class Watched { public Log Sink; public int Count; public int Seen { get { Sink.Reads++; return Count; } } }\n"
        + "public sealed class Leaf : Node { public int Extra; }\n"
        + "public struct Cell { public int Number; }\n"
        + "public readonly struct Extent { public readonly int Size; public Extent(int size) { Size = size; } }\n"
        + "public struct Counter { public int Number; public int Next { get { return ++Number; } } }\n";

    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); Node n = new Node { Count = 3 }; return n is { Count: 3 } ? 1 : 0; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); Node n = new Node { Count = 3 }; return n is { Count: 4 } ? 1 : 0; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); Node n = new Node { Count = 3, Name = \"a\" }; return n is { Count: > 1, Name: \"a\" } ? 1 : 0; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); var n = new Node { Next = new Node { Count = 3, Name = \"a\" } }; return n is { Next.Count: 3, Next.Name: \"a\" } ? 1 : 0; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); Node n = new Node { Count = 3, Name = \"a\" }; return n is { Count: > 1, Name: \"b\" } ? 1 : 0; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); Node n = new Node { Count = 3 }; return n is not { Count: 4 } ? 1 : 0; }"
    )]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 0); Node n = null; return n is { Count: 0 } ? 1 : 0; }")]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); Node n = null; return n is not { Count: 0 } ? 1 : 0; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 8); Node n = new Node { Count = 3 }; return n is { Count: 3 } m ? m.Count + 5 : -1; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); var w = new Watched { Sink = new Log(), Count = 1 }; var hit = w is { Count: 2, Seen: 2 }; return w.Sink.Reads; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); var w = new Watched { Sink = new Log(), Count = 1 }; var hit = w is { Count: 1, Seen: 2 }; return w.Sink.Reads; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); var w = new Watched { Sink = new Log(), Count = 1 }; Watched none = null; var hit = none is { Seen: 1 }; return w.Sink.Reads; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); object o = new Leaf { Extra = 2 }; return o is Leaf { Extra: 2 } ? 1 : 0; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); object o = new Node(); return o is Leaf { Extra: 0 } ? 1 : 0; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 2); var w = new Watched { Sink = new Log(), Count = 1 }; var hit = w is { Seen: 0 } || w is { Seen: 1 }; return w.Sink.Reads; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); var a = new int[1]; return a switch { { Length: 0 } => 0, { Length: 1 } => 1, _ => 2 }; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); var w = new Watched { Sink = new Log(), Count = 1 }; var hit = w switch { { Seen: 1 } => 1, _ => 2 }; return w.Sink.Reads; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); var w = new Watched { Sink = new Log(), Count = 1 }; var hit = w switch { { Seen: 0 } => 0, { Count: 1 } => 1, _ => 2 }; return w.Sink.Reads; }"
    )]
    [TestCase(
        "public static int M(int x) { Contract.Ensures(Contract.Result<int>() == (x > 0 ? x : 0)); Cell c = default; c.Number = x; return c is { Number: > 0 } v ? v.Number : 0; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 3); Cell c = default; c.Number = 3; if (c is { Number: > 0 } v) v.Number = -1; return c.Number; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 5); object o = new Extent(5); return o is Extent { Size: > 0 } e ? e.Size : 0; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); object o = 5; return o is Extent { Size: > 0 } e ? e.Size : 0; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); object o = null; return o is Extent { Size: > 0 } e ? e.Size : 0; }"
    )]
    [TestCase("[DoesNotThrow] public static int M(int x) { Cell c = default; c.Number = x; return c is { Number: > 0 } v ? 10 / v.Number : 0; }")]
    public async Task AnAllocatedObjectDecidesTheClaim(string member)
    {
        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("[DoesNotThrow] public static int M(string s) { return s is { Length: int n and >= 0 } ? 10 / n : 0; }")]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 2); var w = new Watched { Sink = new Log(), Count = 3 }; return w is { Seen: int n and > 0 } ? w.Sink.Reads : 0; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); Node n = new Node { Count = 3 }; return n is { Count: 4 } ? 1 : 0; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); Node n = new Node { Count = 3 }; return n is { Count: 3 } ? 1 : 0; }"
    )]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 1); Node n = null; return n is { Count: 0 } ? 1 : 0; }")]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == -1); Cell c = default; c.Number = 3; if (c is { Number: > 0 } v) v.Number = -1; return c.Number; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 5); object o = 5; return o is Extent { Size: > 0 } e ? e.Size : 0; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); object o = null; return o is Extent { Size: > 0 } e ? e.Size : 0; }"
    )]
    [TestCase("[DoesNotThrow] public static int M(int x) { Cell c = default; c.Number = x; return c is { Number: >= 0 } v ? 10 / v.Number : 0; }")]
    public async Task AnAllocatedObjectRefutesTheOtherClaim(string member)
    {
        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), result.Reason.ToString());
    }

    [TestCase(
        "public static int M(Node n) { Contract.Ensures(Contract.Result<int>() == 0 || Contract.Result<int>() == 1); return n is { Count: 3 } ? 1 : 0; }"
    )]
    [TestCase(
        "public static int M(Node n) { Contract.Ensures(Contract.Result<int>() == 0 || Contract.Result<int>() == 1); return n is { Count: > 1, Name: null } ? 1 : 0; }"
    )]
    [TestCase(
        "public static int M(string s) { Contract.Ensures(Contract.Result<int>() >= -1); return s is { Length: > 0 } t ? t.Length : -1; }"
    )]
    [TestCase("[DoesNotThrow] public static int M(string s) { return s is { Length: int n and > 0 } ? 10 / n : 0; }")]
    [TestCase(
        "public static int M(int x) { Contract.Ensures(Contract.Result<int>() == (x > 0 ? x : 0)); var n = new Node { Count = x }; return n is { Count: > 0 and int c } ? c : 0; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); var w = new Watched { Sink = new Log(), Count = 3 }; return w is { Seen: int n and > 0 } ? w.Sink.Reads : 0; }"
    )]
    public async Task AParameterOrAGetterHoldsForEitherAnswer(string member)
    {
        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("public static int M(Node n) { Contract.Ensures(Contract.Result<int>() == 1); return n is { Count: 3 } ? 1 : 0; }")]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 2); var w = new Watched { Sink = new Log(), Count = 1 }; var hit = w switch { { Seen: 0 } => 0, { Seen: 1 } => 1, _ => 2 }; return w.Sink.Reads; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 2); var w = new Watched { Sink = new Log(), Count = 1 }; var hit = w switch { ({ Seen: 0 }) => 0, ({ Seen: 1 }) => 1, _ => 2 }; return w.Sink.Reads; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 2); var n = new Node { Count = 1 }; return n switch { { Count: 1 } when (n.Count = 2) == 0 => 0, { Count: 1 } => 1, _ => 2 }; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 2); var w = new Watched { Sink = new Log(), Count = 1 }; switch (w) { case { Seen: 0 }: break; case { Seen: 1 }: break; } return w.Sink.Reads; }"
    )]
    [TestCase(
        "public sealed class Box { public Watched W; } public static int M() { Contract.Ensures(Contract.Result<int>() == 2); var w = new Watched { Sink = new Log(), Count = 1 }; var box = new Box { W = w }; var hit = box switch { { W: { Seen: 0 } } => 0, { W: { Seen: 1 } } => 1, _ => 2 }; return w.Sink.Reads; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); Counter c = default; return c is { Next: 1 } ? 1 : 0; }"
    )]
    public async Task ANeededAnswerForAParameterIsNotProven(string member)
    {
        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("b is { Child.Count: 1, Child.Name: \"x\" }")]
    [TestCase("wrap switch { { W.Child.Count: 0 } => 0, { W.Child.Count: 1 } => 1, _ => 2 }")]
    public async Task ExtendedPatternsReuseAGetter(string expression)
    {
        ArgumentNullException.ThrowIfNull(expression);

        var member = $$"""
            public sealed class Wrap { public Box W; }
            public sealed class Box {
                public Log Sink;
                public Node N;
                public Node Child { get { Sink.Reads++; return N; } }
            }
            public static int M() {
                Contract.Ensures(Contract.Result<int>() == 2);
                var b = new Box { Sink = new Log(), N = new Node { Count = 1, Name = "x" } };
                var wrap = new Wrap { W = b };
                var hit = {{expression}};
                return b.Sink.Reads;
            }
            """;
        await CheckSingleReadAsync(member);
    }

    [Test]
    public async Task SwitchCanReuseAFieldAcrossAMutatingGetter()
    {
        const string member = """
            public sealed class Tick { public int Count; public int Seen { get { Count++; return Count; } } }
            public static int M() {
                Contract.Ensures(Contract.Result<int>() == 2);
                var w = new Tick { Count = 1 };
                return w switch { { Count: 1, Seen: 0 } => 0, { Count: 1 } => 1, _ => 2 };
            }
            """;
        await CheckSingleReadAsync(member);
    }

    private static async Task CheckSingleReadAsync(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var image = new MemoryStream();
        Assert.That(
            TestCompilation
                .Create("SwitchReuse", "#undef SHARPPROOF_CONTRACTS\n" + Types + "public sealed class C { " + member + " }")
                .Emit(image)
                .Success,
            Is.True
        );
        image.Position = 0;
        var context = new System.Runtime.Loader.AssemblyLoadContext("SwitchReuse", isCollectible: true);
        try
        {
            Assert.That(context.LoadFromStream(image).GetType("C")!.GetMethod("M")!.Invoke(null, null), Is.EqualTo(1));
        }
        finally
        {
            context.Unload();
        }
        var result = await ResultAsync(member);
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(
        "public static int M(System.Exception e) { Contract.Ensures(Contract.Result<int>() == 0 || Contract.Result<int>() == 1); return e is System.ArgumentException { ParamName: \"a\" } ? 1 : 0; }"
    )]
    [TestCase(
        "public static int M(System.Exception e) { Contract.Ensures(Contract.Result<int>() == 1); return e is System.ArgumentException { ParamName: \"a\" } ? 1 : 0; }"
    )]
    public async Task AFrameworkGetterStaysUnknown(string member)
    {
        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var project = await ShadowTestProject.CreateAsync(Types + "public sealed class C { " + member + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete), string.Join("; ", response.Errors));
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal)
            && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
