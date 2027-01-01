using NUnit.Framework;
using SharpProof.CompilerCollector;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class UnexpandedSourceCalleeTests
{
    private const string Opaque = "decimal? z = 2m; z++; ";

    [TestCase("", "public static int N; static void H() { N++; _ }", "int a = N; H(); return N == a;")]
    [TestCase(
        "Box b",
        "public sealed class Box { public int X; } static void H(Box v) { v.X++; _ }",
        "int a = b.X; H(b); return b.X == a;"
    )]
    [TestCase(
        "Box b",
        "public sealed class Box { public int X; } static void H(this Box v) { v.X++; _ }",
        "int a = b.X; b.H(); return b.X == a;"
    )]
    [TestCase("int[] xs", "static void H(int[] v) { v[0]++; _ }", "int a = xs[0]; H(xs); return xs[0] == a;")]
    [TestCase("", "static void H(int[] v) { v[0]++; _ }", "var xs = new int[1]; H(xs); return xs[0] == 0;")]
    [TestCase(
        "",
        "public sealed class Box { public int X; } static void H(Box v) { v.X++; _ }",
        "var b = new Box(); H(b); return b.X == 0;"
    )]
    [TestCase("Box b", "public sealed class Box { public int X; public void H() { X++; _ } }", "int a = b.X; b.H(); return b.X == a;")]
    [TestCase("", "public struct S { public int X; public void H() { X++; _ } }", "var s = new S(); s.H(); return s.X == 0;")]
    [TestCase(
        "ref S p",
        "public struct S { public int X; } public static S[] All; static void H() { All[0].X++; _ }",
        "int a = p.X; H(); return p.X == a;"
    )]
    [TestCase(
        "",
        "static void H(System.Collections.Generic.List<int> v) { v.Add(1); _ }",
        "var l = new System.Collections.Generic.List<int>(); l.Add(1); H(l); return l.Count == 1;"
    )]
    [TestCase(
        "",
        "static void H(System.Collections.Generic.Dictionary<int, int> v) { v[2] = 1; _ }",
        "var d = new System.Collections.Generic.Dictionary<int, int>(); d[1] = 1; H(d); return d.Count == 1;"
    )]
    [TestCase("", "static void H(System.Action v) { v(); _ }", "int x = 0; System.Action w = () => x = 1; H(w); return x == 0;")]
    [TestCase("", "static void H(System.Action v) { v(); _ }", "int x = 0; void W() => x = 1; H(W); return x == 0;")]
    [TestCase("", "static System.Action s_a; static void H() { s_a(); _ }", "int x = 0; s_a = () => x = 1; H(); return x == 0;")]
    [TestCase("", "static void H() { _ throw new System.Exception(); }", "try { H(); } catch { return false; } return true;")]
    [TestCase(
        "Box b",
        "public sealed class Box { public int X; public int P { get => X; set { X = value; _ } } }",
        "b.X = 0; b.P = 5; return b.X == 0;"
    )]
    [TestCase(
        "Box b",
        "public sealed class Box { public int X; public int P { get { X++; _ return X; } } }",
        "int a = b.X; var p = b.P; return b.X == a;"
    )]
    [TestCase(
        "V x",
        "public sealed class V { public static int N; public static V operator +(V a, V b) { N++; _ return a; } }",
        "int a = V.N; var r = x + x; return V.N == a;"
    )]
    [TestCase(
        "",
        "public static class Other { public static int N; } public static class T { public static readonly int V = Other.N++; public static void H() { _ } }",
        "int a = Other.N; T.H(); return Other.N == a;"
    )]
    [TestCase(
        "Box b",
        "public sealed class Box { public int X; } static void H(Box v) { v.X++; _ }",
        "int a = b.X; for (int i = 0; i < 2; i++) { H(b); } return b.X == a;"
    )]
    [TestCase("", "public static int N; static void H() { N++; _ }", "int a = N; try { } finally { H(); } return N == a;")]
    [TestCase(
        "Box<int> b",
        "public sealed class Box<T> { public T V = default!; } static void H<T>(Box<T> v, T x) { v.V = x; _ }",
        "int a = b.V; H(b, a + 1); return b.V == a;"
    )]
    [TestCase("int x", "static int H(int v) { _ return v; }", "int a = H(x); return H(x) == a;")]
    public async Task NothingItMayChangeIsAssumed(string parameters, string members, string body)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(members);
        ArgumentNullException.ThrowIfNull(body);

        var claim = await VerifyAsync(Subject(parameters, members, body));

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), claim.Reason.ToString());
    }

    [TestCase("Counter c = default; void Set() { c.Value++; } Set(); return c.Value == 0;", "Unknown")]
    [TestCase("Counter c = default; var copy = c; void Set() { c.Value++; } Set(); return copy.Value == 0;", "Proven")]
    [TestCase(
        "Counter c = default; void Set() { c.Value++; throw new System.Exception(); } try { Set(); } catch { return c.Value == 0; } return true;",
        "Unknown"
    )]
    // A nested Increase() denotes the same hoisted cell as Set's enclosing
    // body (C# captures variables), so its write is tracked exactly like a
    // direct write. Runtime: n == 1 becomes 2 before the return/throw, so
    // the predicates below are false on the reachable path (Refuted), and
    // the catch filter in the last case observes n != 0 then returns false.
    [TestCase("int n = 1; void Set() { void Increase() { n++; } Increase(); } Set(); return n == 1;", "Refuted")]
    [TestCase("int old = x; void Set() { void Increase() { x++; } Increase(); } Set(); return x == old;", "Refuted")]
    [TestCase(
        "int n = 1; void Set() { void Increase() { n++; } Increase(); throw new System.Exception(); } try { Set(); } catch { return n == 1; } return true;",
        "Refuted"
    )]
    [TestCase("int i = 0; void Set(int a) { void Assign() { x = a; } Assign(); } Set(i++); return i == 1;", "Proven")]
    [TestCase("int n = 1; void Set() { System.Action write = () => n++; write(); } Set(); return n == 1;", "Unknown")]
    [TestCase("int n = 1; void Set() { void Increase() { n++; } Increase(); } int keep = 2; Set(); return keep == 2;", "Proven")]
    [TestCase("int old = N; void Set() { void Increase() { x++; N++; } Increase(); } Set(); return N == old;", "Unknown")]
    [TestCase("int old = x; int Read(int i) { x++; return i == 0 ? x : Read(i - 1); } Read(1); return old == x;", "Unknown")]
    // Postcondition only: the body returns the literal true; the violated
    // Requires(0 > 0) is the separate CallPrecondition claim, not this one.
    [TestCase("void Set(int i) { Contract.Requires(i > 0); void Increase() { x++; } Increase(); } Set(0); return true;", "Proven")]
    [TestCase(
        "int n = 0; void Set() { void Increase() { n++; } Increase(); throw new System.Exception(); } try { Set(); } catch when (n != 0) { return false; } return true;",
        "Refuted"
    )]
    public async Task UnknownLocalCallsInvalidateCapturedCellsOnEitherExit(string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(Subject("int x", "static int N; public struct Counter { public int Value; }", body));

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("int n = 0; H(n = 1, n += 2, n *= 3); return n == 9;", "Proven")]
    [TestCase("int n = 0; H(n++, n++, n++); return n == 3;", "Proven")]
    [TestCase("return H(0, 1) == 1;", "Unknown")]
    [TestCase("var box = new Box(); H(0, box); return box.X == 0;", "Unknown")]
    [TestCase("try { H(-1, 1); } catch { return false; } return true;", "Unknown")]
    [TestCase("var a = Empty<int>(); int i = 0; H(i++, i++); return i == 2;", "Proven")]
    [TestCase("var a = Empty<int>(); H(0, 1); return a.Length == 0;", "Unknown")]
    public async Task ExpandedSourceArgumentsKeepEvaluationButDoNotExposeArrayContents(string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            Subject(
                "",
                "static T[] Empty<T>() => System.Array.Empty<T>(); "
                    + "public sealed class Box { public int X; } static int H(int first, params object[] values) { "
                    + "if (values[0] is Box b) b.X++; if (first < 0) throw new System.Exception(); return values.Length; }",
                body
            )
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("static void Alias() { All[0].X++; _ } public bool Target() { E int a = X; Alias(); return X == a; }")]
    [TestCase("readonly void Alias() { All[0].X++; _ } public bool Target() { E int a = X; Alias(); return X == a; }")]
    [TestCase("readonly int G { get { All[0].X++; _ return 0; } } public bool Target() { E int a = X; var g = G; return X == a; }")]
    public async Task AStructThisIsNotAssumedUnchanged(string members)
    {
        ArgumentNullException.ThrowIfNull(members);

        var claim = await VerifyAsync(
            "public struct S { public int X; public static S[] All; "
                + members
                    .Replace("_ ", Opaque, StringComparison.Ordinal)
                    .Replace("E ", "Contract.Ensures(Contract.Result<bool>()); ", StringComparison.Ordinal)
                + " }"
        );

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), claim.Reason.ToString());
    }

    [TestCase("", "static void H() { _ }", "H(); return true;")]
    [TestCase("int x", "static int H(int v) { _ return v; }", "var a = H(x); return x == x;")]
    public async Task ABodyThatCallsItStillLowers(string parameters, string members, string body)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(members);
        ArgumentNullException.ThrowIfNull(body);

        var claim = await VerifyAsync(Subject(parameters, members, body));

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    [TestCase("return x == 300;", "Proven")]
    [TestCase("return N == 0;", "Unknown")]
    public async Task ABodyItsExpansionsLeaveNoBudgetForRunsThemAsUnknownCalls(string last, string outcome)
    {
        ArgumentNullException.ThrowIfNull(last);
        ArgumentNullException.ThrowIfNull(outcome);

        var work = string.Concat(Enumerable.Repeat("N++; ", 60));
        var body = string.Concat(Enumerable.Repeat("H(); ", 100)) + "int x = 0; " + string.Concat(Enumerable.Repeat("x++; ", 300)) + last;
        var claim = await VerifyAsync(Subject("", "public static int N; static void H() { " + work + "}", body));

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("return true;", "Proven")]
    [TestCase("return N == 0;", "Unknown")]
    public async Task RecoveringDiscardedWorkKeepsTheUnknownCall(string last, string outcome)
    {
        ArgumentNullException.ThrowIfNull(last);
        ArgumentNullException.ThrowIfNull(outcome);

        var work = string.Concat(Enumerable.Repeat("n = n + 1; ", 120));
        var calls = string.Concat(Enumerable.Repeat("H(0); ", 100));
        var helper =
            "public static int N; static async System.Threading.Tasks.Task H(int n) { "
            + work
            + "N = n; var value = __refvalue(__makeref(n), int); }";
        var claim = await VerifyAsync(Subject("", helper, "N = 0; " + calls + last));

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("", "int x = 0; H(ref x, out _); return true;", "Proven")]
    [TestCase("", "int x = 0; H(ref x, out _); return x == 0;", "Unknown")]
    [TestCase("", "int x = 0; H(ref x, out var y); return y == 0;", "Unknown")]
    [TestCase("int x", "x = 0; H(ref x, out var y); return x == y;", "Unknown")]
    [TestCase("ref int x, ref int y", "int prior = y; H(ref x, out _); return y == prior;", "Unknown")]
    [TestCase("ref int x", "int prior = x; H(ref x, out _); return x == prior;", "Unknown")]
    [TestCase("", "int x = 0; N = 0; H(ref x, out _); return N == 0;", "Unknown")]
    public async Task AnUnknownReferenceCallForgetsOutputsAndAliases(string parameters, string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            Subject(parameters, "public static int N; static void H(ref int x, out int y) { x++; y = 2; N++; _ }", body)
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("int x", "Clear(ref x); return true;", "Proven")]
    [TestCase("int x", "x = 1; Clear(ref x); return x == 1;", "Unknown")]
    [TestCase("int x", "Clear(ref x); return x == 0;", "Unknown")]
    [TestCase("", "Get<int>(out var y); return y == 0;", "Unknown")]
    [TestCase("ref int x, ref int y", "int before = y; Clear(ref x); return y == before;", "Unknown")]
    [TestCase("System.Guid g", "N = 0; Change(ref g); return N == 0;", "Unknown")]
    [TestCase("System.Guid g", "Change(ref g); return true;", "Proven")]
    [TestCase("", "int? x = 1; Reset(ref x); return x.HasValue;", "Refuted")]
    [TestCase("", "int? x = 1; Reset(ref x); return !x.HasValue;", "Proven")]
    [TestCase(
        "",
        "Cell x = default; void Update(ref Cell c) { decimal? d = 2m; d++; c = new Cell(1); } Update(ref x); return x.Value == 0;",
        "Unknown"
    )]
    [TestCase(
        "",
        "Cell x = default; var copy = x; void Update(ref Cell c) { decimal? d = 2m; d++; c = new Cell(1); } Update(ref x); return copy.Value == 0;",
        "Proven"
    )]
    [TestCase(
        "",
        "Cell x = default; void Update(ref Cell c) { c = new Cell(1); throw new System.Exception(); } try { Update(ref x); } catch { return x.Value == 0; } return true;",
        "Refuted"
    )]
    [TestCase(
        "",
        "Cell x = default; void Update(ref Cell c) { c = new Cell(1); throw new System.Exception(); } try { Update(ref x); } catch { return x.Value == 1; } return true;",
        "Proven"
    )]
    [TestCase("", "var x = new Cell(1); Clear(ref x); return x.Value == 1;", "Refuted")]
    [TestCase("", "var x = new Cell(1); Clear(ref x); return x.Value == 0;", "Proven")]
    public async Task GenericAndStructCallsTrackRepresentedOutputsAndForgetUnknownEffects(string parameters, string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            Subject(
                parameters,
                "static int N; static void Change(ref System.Guid g) { g = default; N++; } "
                    + "static void Reset(ref int? x) { x = null; } "
                    + "public readonly struct Cell { public readonly int Value; public Cell(int n) { Value = n; } } "
                    + "static void Clear<T>(ref T x) { var a = __makeref(x); x = default; } static void Get<T>(out T y) { y = default; var a = __makeref(y); }",
                body
            )
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
        Assert.That(claim.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody));
    }

    [TestCase("int i = 0; s.Read(i++); return i == 1;", "Proven")]
    [TestCase("int i = 0; At(i++).Read(i *= 2); return i == 2;", "Proven")]
    [TestCase("return s.Read(1) == 1;", "Unknown")]
    [TestCase("N = 0; var value = s.Computed; return N == 0;", "Unknown")]
    [TestCase("try { s.Read(-1); } catch { return false; } return true;", "Unknown")]
    [TestCase("try { a[0].Read(1); } catch { return false; } return true;", "Refuted")]
    public async Task ReadonlyStructCallsKeepEvaluationFaultsAndEffects(string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            Subject(
                "S<int> s, S<int>[] a",
                "static int N; static S<int> At(int i) => default; public readonly struct S<T> { "
                    + "public int Read(int x) { if (x < 0) throw new System.Exception(); return x; } public int Computed => ++N; }",
                body
            )
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
        Assert.That(claim.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody));
    }

    [TestCase("int n = 0; Read(n++, n++); return n == 2;", "Proven")]
    [TestCase("return Read(0, 1) == 0;", "Unknown")]
    [TestCase("N = 0; Read(0, 1); return N == 0;", "Unknown")]
    [TestCase("try { Read(0, 1); } catch { return false; } return true;", "Unknown")]
    [TestCase("int n = 1; Write(ref n, out var m); return true;", "Proven")]
    [TestCase("int n = 1; Write(ref n, out var m); return n == 1;", "Unknown")]
    [TestCase("int n = 1; Write(ref n, out var m); return m == 0;", "Unknown")]
    public async Task NativeImportsKeepArgumentEvaluationAndForgetEffects(string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            Subject(
                "",
                "public static int N; [System.Runtime.InteropServices.DllImport(\"unused\")] static extern int Read(int x, int y); "
                    + "[System.Runtime.InteropServices.DllImport(\"unused\")] static extern void Write(ref int n, out int m);",
                body
            )
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("int n = 0; Native.Read(n++, n++); return n == 2;", "Proven")]
    [TestCase("return Native.Read(0, 1) == 0;", "Unknown")]
    [TestCase("N = 0; Native.Read(0, 1); return N == 0;", "Unknown")]
    [TestCase("try { Native.Read(0, 1); } catch { return false; } return true;", "Unknown")]
    [TestCase("int n = 1; Native.Write(ref n, out var m); return true;", "Proven")]
    [TestCase("int n = 1; Native.Write(ref n, out var m); return n == 1;", "Unknown")]
    [TestCase("int n = 1; Native.Write(ref n, out var m); return m == 0;", "Unknown")]
    public async Task GeneratedNativeImportsKeepArgumentEvaluationAndForgetEffects(string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            Subject(
                "",
                "public static int N; static partial class Native { public static partial int Read(int x, int y); "
                    + "public static partial void Write(ref int n, out int m); } "
                    + "static partial class Native { [System.Runtime.InteropServices.DllImport(\"unused\")] public static extern partial int Read(int x, int y); "
                    + "[System.Runtime.InteropServices.DllImport(\"unused\")] public static extern partial void Write(ref int n, out int m); }",
                body
            )
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("I s", "int n = 1; s.Read(ref n, out var m, 0); return n == 1;", "Unknown")]
    [TestCase("I s", "int n = 1; s.Read(ref n, out var m, 0); return m == 0;", "Unknown")]
    [TestCase("I s", "int n = 1; return s.Read(ref n, out var m, 0) == 0;", "Unknown")]
    [TestCase("I s", "int n = 1; N = 0; s.Read(ref n, out var m, 0); return N == 0;", "Unknown")]
    [TestCase("I s, ref int n, ref int alias", "int old = alias; s.Read(ref n, out var m, 0); return alias == old;", "Unknown")]
    [TestCase("I s, out int n", "s.Get(out n); return n == 0;", "Unknown")]
    [TestCase("I s, int n", "int i = 0; s.Read(ref n, out var m, i++); return i == 1;", "Proven")]
    [TestCase("I s, int n", "s.Read(ref n, out var m, (s = null) == null ? 1 : 0); return false;", "Unknown")]
    [TestCase("B b, int n", "b.Change(ref n); return n == 1;", "Unknown")]
    [TestCase("D d, int n", "d.Change(ref n); return n == 2;", "Proven")]
    [TestCase("I s, int n", "int i = 0; try { s.Read(ref n, out var m, i++); } catch { return i == 1; } return i == 1;", "Proven")]
    [TestCase("I s", "int n = 0; try { s.Get(out n); } catch { return n == 0; } return true;", "Unknown")]
    [TestCase("I s", "int n = 0; try { s.Get(out n); } catch when (n != 0) { return false; } return true;", "Unknown")]
    [TestCase(
        "B b, ref int n, ref int alias",
        "int old = alias; try { b.Change(ref n); } catch { return alias == old; } return true;",
        "Unknown"
    )]
    [TestCase(
        "B b",
        "int n = 0; int seen = 0; try { try { b.Change(ref n); } finally { seen = n; } } catch { return seen == 0; } return true;",
        "Unknown"
    )]
    public async Task DispatchedWritesForgetOutputsAndAliasesButKeepArgumentEvaluation(string parameters, string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            Subject(
                parameters,
                "public static int N; public interface I { int Read(ref int n, out int m, int arg); void Get(out int x); } "
                    + "public class B { public virtual void Change(ref int n) { n = 1; } } "
                    + "public sealed class D : B { public override void Change(ref int n) { n = 2; } }",
                body
            )
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("int i = 0; Write(b.View, ref x, i++); return i == 1;", "Proven")]
    [TestCase("int old = a[0]; Write(b.View, ref x, 0); return a[0] == old;", "Unknown")]
    [TestCase("int old = alias; Write(b.View, ref x, 0); return alias == old;", "Unknown")]
    [TestCase("int old = N; Write(b.View, ref x, 0); return N == old;", "Unknown")]
    [TestCase("int i = 0; try { Write(b.View, ref x, i++); } catch { return i == 1; } return true;", "Unknown")]
    public async Task ASpanGetterCanThrowBeforeLaterArgumentsAndChangeStorage(string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            Subject(
                "Buffer b, ref int x, ref int alias, int[] a",
                "public static int N; public struct Buffer { public System.DateTime Created; public int[] Data; "
                    + "public readonly System.ReadOnlySpan<int> View { get { N++; if (Data == null) throw new System.Exception(); return Data; } } } "
                    + "static void Write(System.ReadOnlySpan<int> data, ref int n, int i) { n = data[i]; }",
                body
            )
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("", "int i = 0; r.Read(out x, i++); return i == 1;", "Proven")]
    [TestCase("", "r.Read(out x, 0); return x == null;", "Unknown")]
    [TestCase("", "var old = alias; r.Read(out x, 0); return old == alias;", "Unknown")]
    [TestCase("", "x = null; try { r.Read(out x, 0); } catch { return x == null; } return true;", "Unknown")]
    [TestCase("Contract.Requires(n > 0);", "r.Read(out x, 0); return true;", "Unknown")]
    public async Task ConstructedOutputsInvalidateCallerStorage(string contract, string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(contract);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            "public static class Subject { "
                + "public class Item<T> { } public class TryRead<T> { public void Read(out Item<T> item, int n) { "
                + contract
                + " item = new Item<T>(); if (n == 0) throw new System.Exception(); } } "
                + "public static bool Target<U>(TryRead<U> r, ref Item<U> x, ref Item<U> alias) { "
                + "Contract.Ensures(Contract.Result<bool>()); "
                + body
                + " } }"
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("", "int i = 0; Write(ref a[i++], i++); return i == 2;", "Proven")]
    [TestCase("", "int i = 0; Write(ref node.Next, i++); return i == 1;", "Proven")]
    [TestCase(
        "",
        "int i = 0; if (a != null) return true; try { Write(ref a[i++], i++); } catch { return i == 2; } return true;",
        "Refuted"
    )]
    [TestCase(
        "",
        "int i = 0; if (a != null) return true; try { Write(ref a[i++], i++); } catch { return i == 1; } return false;",
        "Proven"
    )]
    [TestCase(
        "",
        "int i = 0; if (node != null) return true; try { Write(ref node.Next, i++); } catch { return i == 0; } return false;",
        "Proven"
    )]
    [TestCase(
        "",
        "int i = 0; if (a == null || a.Length == 0) return true; try { Write(ref a[0], i++); } catch { return i == 1; } return true;",
        "Unknown"
    )]
    [TestCase(
        "",
        "int i = 0; if (a == null) return true; try { Write(ref a[a.Length], i++); } catch { return i == 0; } return false;",
        "Proven"
    )]
    [TestCase("", "var old = alias; Write(ref a[0], 0); return alias == old;", "Unknown")]
    [TestCase("", "var old = node.Next; Write(ref node.Next, 0); return node.Next == old;", "Unknown")]
    [TestCase("", "var old = alias; try { Write(ref node.Next, 0); } catch { return alias == old; } return true;", "Unknown")]
    [TestCase("Contract.Requires(i > 0);", "Write(ref a[0], 0); return true;", "Unknown")]
    public async Task TakingAHeapAddressPreservesFaultOrderAndForgetsAliases(string contract, string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(contract);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            Subject(
                "Node[] a, Node node, ref Node alias",
                "public class Node { public Node Next; } static void Write(ref Node value, int i) { "
                    + contract
                    + " value = null; if (i == 0) throw new System.Exception(); }",
                body
            )
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("int i = 0; Set(data, i++); return i == 1;", "Proven")]
    [TestCase("int old = a[0]; Set(data, 0); return a[0] == old;", "Unknown")]
    [TestCase("int old = alias; Set(data, 0); return alias == old;", "Unknown")]
    [TestCase("int old = alias; try { Set(data, 0); } catch { return alias == old; } return true;", "Unknown")]
    public async Task AByValueSpanCanReachOtherCallerStorage(string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            Subject(
                "System.Span<int> data, int[] a, ref int alias",
                "static T[] Set<T>(System.Span<T> data, int i) { data[i] = default; throw new System.Exception(); }",
                body
            )
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("Read(out int x, int i)", "x = 1;", "Read", 0)]
    [TestCase("Read<T>(out T x, int i)", "x = default;", "Read<int>", 1)]
    public async Task ExtensionBlockPreconditionsRequireARepresentableCall(string signature, string body, string call, int uncheckedCount)
    {
        ArgumentNullException.ThrowIfNull(signature);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(call);

        var source = $$"""
            using SharpProof.Attributes;
            public class Node { }
            public static class E {
                extension(Node node) {
                    public void {{signature}} { Contract.Requires(i > 0); {{body}} }
                }
            }
            public static class Subject {
                public static void Caller(Node n) { n.{{call}}(out _, 0); }
            }
            """;
        var compilation = TestCompilation.Create(
            "ExtensionContract",
            [("Subject.cs", source)],
            Microsoft.CodeAnalysis.CSharp.LanguageVersion.Preview
        );
        CompilationAssert.NoErrors(compilation);
        var discovery = new ClaimManifestBuilder(compilation).Build();
        using var project = await ShadowTestProject.CreateAsync(
            CompilerManifestArtifactProducer.Create(
                compilation,
                "/project",
                "net10.0",
                WorkerFeatureSet.All,
                discovery,
                WorkerBudgets.DefaultMaximumExpressionDepth,
                TestContext.CurrentContext.CancellationToken
            )
        );

        Assert.That(project.Artifact.Manifest.UncheckedCallSites, Is.EqualTo(uncheckedCount));
        Assert.That(
            project.Artifact.Manifest.Claims.Count(static claim => claim.Kind == WorkerClaimKind.CallPrecondition),
            Is.EqualTo(1 - uncheckedCount)
        );
    }

    [TestCase("int i = 0; n.Read(out var x, i++); return i == 1;", "Proven")]
    [TestCase("if (n != null) return true; n.Read(out var x, 0); return false;", "Refuted")]
    [TestCase("n.Read(out var x, 0); return x == 1;", "Proven")]
    [TestCase("if (n != null) return true; n.Fetch<int>(out var x); return false;", "Unknown")]
    [TestCase("n.Fetch<int>(out var x); return x == 0;", "Unknown")]
    [TestCase("int i = 0; nodes[i++].Fetch<int>(out var x); return i == 1;", "Proven")]
    [TestCase("int i = 0; nodes[i++].Read(out var x, i++); return i == 2;", "Proven")]
    [TestCase(
        "int i = 0; if (nodes != null) return true; try { nodes[i++].Read(out var x, i++); } catch { return i == 1; } return false;",
        "Proven"
    )]
    [TestCase("int x = 0; try { n.Read(out x, 0); } catch { return x == 0; } return true;", "Proven")]
    [TestCase("int x = 0; try { n.Read(out x, 0); } catch { return x == 0; } return x == 0;", "Refuted")]
    public async Task ExtensionReceiversMayBeNullAndRunBeforeTheArguments(string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var source =
            "using SharpProof.Attributes; public class Node { } public static class E { "
            + "extension(Node node) { public void Read(out int x, int i) { x = 1; } public void Fetch<T>(out T x) { x = default; var a = __makeref(x); } } } "
            + "public static class Subject { public static bool Target(Node n, Node[] nodes) { "
            + "Contract.Ensures(Contract.Result<bool>()); "
            + body
            + " } }";
        var compilation = TestCompilation.Create(
            "ExtensionBlock",
            [("Subject.cs", source)],
            Microsoft.CodeAnalysis.CSharp.LanguageVersion.Preview
        );
        CompilationAssert.NoErrors(compilation);
        var discovery = new ClaimManifestBuilder(compilation).Build();
        using var project = await ShadowTestProject.CreateAsync(
            CompilerManifestArtifactProducer.Create(
                compilation,
                "/project",
                "net10.0",
                WorkerFeatureSet.All,
                discovery,
                WorkerBudgets.DefaultMaximumExpressionDepth,
                TestContext.CurrentContext.CancellationToken
            )
        );
        var claim = await VerifyAsync(project);

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("I s, ref State state, ref int x", "int old = x; s.Read(ref state); return x == old;", "Unknown")]
    [TestCase("I s, ref State state", "return s.Read(ref state) == 0;", "Unknown")]
    [TestCase("I s, ref State state", "int keep = 1; s.Read(ref state); return keep == 1;", "Proven")]
    [TestCase("ref State state, ref int x", "int old = x; Read(ref state); return x == old;", "Unknown")]
    [TestCase("System.Span<int> data, int[] a", "int old = a[0]; Write(data, out var n); return a[0] == old;", "Unknown")]
    [TestCase("System.Span<int> data", "Write(data, out var n); return n == 1;", "Unknown")]
    [TestCase("System.Span<int> data", "int i = 0; Write(data, out var n, i++); return i == 1;", "Proven")]
    [TestCase("System.Span<int> data", "int i = 0; Write(data.Slice(i++), out var n); return i == 1;", "Proven")]
    [TestCase("System.Span<int> data", "Write(data.Slice(1), out var n); return n == 1;", "Unknown")]
    [TestCase("System.Span<int> data, int[] a", "int old = a[0]; Write(data.Slice(1, 2), out var n); return a[0] == old;", "Unknown")]
    [TestCase("System.Span<int> data", "int i = 0; Write(data.Slice(i++).Slice(i++), out var n); return i == 2;", "Proven")]
    [TestCase("System.Span<int> data", "int i = 0; Write(data[i++..].Slice(i++), out var n); return i == 2;", "Proven")]
    [TestCase("System.Span<int> data, int[] a", "int old = a[0]; Write(data.Slice(0).Slice(0), out var n); return a[0] == old;", "Unknown")]
    [TestCase(
        "System.Span<int> data",
        "int i = 0; try { Write(data.Slice(1).Slice(i++), out var n); } catch { return i == 1; } return true;",
        "Unknown"
    )]
    [TestCase(
        "System.Span<int> data",
        "int i = 0; try { Write(data.Slice(1), out var n, i++); } catch { return i == 1; } return true;",
        "Unknown"
    )]
    public async Task ForwardedRefLikeInputsInvalidateReachableStorage(string parameters, string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            Subject(
                parameters,
                "public ref struct State { public ref int Value; } public interface I { int Read(ref State state); } "
                    + "static int Read(ref State state) => ++state.Value; "
                    + "static void Write(System.Span<int> data, out int n, int i = 0) { n = 1; data[i]++; "
                    + Opaque
                    + "}",
                body
            )
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("", "int i = 0; Write(ref state, in n, i++); return i == 1;", "Proven")]
    [TestCase("", "int old = alias; Write(ref state, in n, 1); return alias == old;", "Unknown")]
    [TestCase("", "int old = n; Write(ref state, in n, 1); return n == old;", "Unknown")]
    [TestCase("", "int i = 0; Write(ref state, i++, 1); return i == 1;", "Proven")]
    [TestCase("Contract.Requires(i > 0);", "Write(ref state, in n, 0); return true;", "Unknown")]
    public async Task MixedReferencesInvalidateBothInputsAndAliases(string contract, string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(contract);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            Subject(
                "ref State state, in int n, ref int alias",
                "public ref struct State { public ref int Value; } static void Write(ref State s, in int value, int i) { "
                    + contract
                    + " s.Value = value + 1; }",
                body
            )
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("CheckState(ref state, 1, 0)", "Proven")]
    [TestCase("CheckState(ref state, 0, 1)", "Refuted")]
    [TestCase("CheckState(ref state, i, ++i)", "Refuted")]
    public async Task RefLikeCallsCheckPreconditionsWithArgumentsEvaluatedInOrder(string call, string outcome)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(outcome);

        using var project = await ShadowTestProject.CreateAsync(
            "using SharpProof.Attributes; public static class Subject { "
                + "public ref struct State { public int N; } "
                + "static void CheckState(ref State s, int x, int y) { Contract.Requires(x > 0); s.N = y; } "
                + "public static bool Caller(ref State state) { Contract.Ensures(Contract.Result<bool>()); int i = 0; "
                + call
                + "; return true; } }"
        );
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.Kind == WorkerClaimKind.CallPrecondition && claim.CallableId.Contains("Subject.Caller", StringComparison.Ordinal)
        );

        Assert.That(
            response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId).Outcome,
            Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome))
        );
    }

    [TestCase("I s", "int n = 1; s.Read(in n); return n == 1;", "Unknown")]
    [TestCase("I s, int n", "return s.Read(in n) == n;", "Unknown")]
    [TestCase("I s, in int n, ref int other", "int old = other; s.Read(n); return other == old;", "Unknown")]
    [TestCase("I s", "int i = 0; s.Read(i++); return i == 1;", "Proven")]
    [TestCase("I s", "int i = 0; int n = 1; s.Read(in n, i++); return i == 1;", "Proven")]
    [TestCase("I s", "int n = 1; try { s.Read(in n); } catch { return n == 1; } return true;", "Unknown")]
    [TestCase("I s", "int i = 0; int n = 1; try { s.Read(in n, i++); } catch { return i == 1; } return i == 1;", "Proven")]
    [TestCase(
        "I s, in int n, ref int alias",
        "int old = alias; try { s.Read(in n); } catch { return alias == old; } return true;",
        "Unknown"
    )]
    [TestCase("S s", "int i = 0; try { Read(in s, i++); } catch { return i == 1; } return i == 1;", "Proven")]
    [TestCase("I s, int n", "int old = N; try { s.Read(in n); } catch { return N == old; } return true;", "Unknown")]
    [TestCase("S s", "int old = N; try { Read(in s); } catch { return N == old; } return true;", "Proven")]
    [TestCase("S s", "int old = N; Read(in s); return N == old;", "Unknown")]
    [TestCase("S s", "int i = 0; Read(in s, i++); return i == 1;", "Proven")]
    public async Task UnknownReadOnlyCallsForgetExposedStorageAndEvaluateArgumentsOnce(string parameters, string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            Subject(
                parameters,
                "public static int N; public interface I { int Read(in int n, int arg = 0); } "
                    + "public struct S { public int X; } static int Read(in S s, int arg = 0) { N++; return s.X; }",
                body
            )
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("", "int i = 0; Fire(i++); return i == 1;", "Proven")]
    [TestCase("", "N = 0; Fire(1); return N == 0;", "Unknown")]
    [TestCase("", "N = 0; Fire(1); return N == 1;", "Unknown")]
    [TestCase("", "try { Fire(0); } catch { return false; } return true;", "Unknown")]
    [TestCase("Contract.Requires(n > 0);", "Fire(0); return true;", "Unknown")]
    public async Task AsyncVoidCallsEvaluateArgumentsWithoutAssumingCompletion(string contract, string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(contract);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            Subject(
                "",
                "static int N; static async void Fire(int n) { " + contract + " await System.Threading.Tasks.Task.Yield(); N = n; }",
                body
            )
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("int i = 0; Values(i++); return i == 1;", "Proven")]
    [TestCase("int i = 0; Values(i++); return i == 0;", "Refuted")]
    [TestCase("N = 0; Values(1); return N == 1;", "Unknown")]
    [TestCase("return Values(1) == null;", "Refuted")]
    [TestCase("return Values(1) != null;", "Proven")]
    public async Task CallingAnAsyncIteratorEvaluatesArgumentsWithoutExecutingTheBody(string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            Subject(
                "",
                "public static int N; static async System.Collections.Generic.IAsyncEnumerable<int> Values(int n) "
                    + "{ N = n; await System.Threading.Tasks.Task.Yield(); yield return N; }",
                body
            )
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("", "int n = 0; try { Change(ref n); } catch { return n == 0; } return true;", "Refuted")]
    [TestCase("", "int n = 0; try { Change(ref n); } catch when (n != 0) { return false; } return true;", "Refuted")]
    [TestCase(
        "",
        "int n = 0; int seen = 0; try { try { Change(ref n); } finally { seen = n; } } catch { return seen == 0; } return true;",
        "Refuted"
    )]
    [TestCase("ref int n, ref int alias", "int old = alias; try { Change(ref n); } catch { return alias == old; } return true;", "Unknown")]
    [TestCase("", "int n = 0; int keep = 4; try { Change(ref n); } catch { } return keep == 4;", "Proven")]
    [TestCase("", "int n = 0; int i = 0; try { Change(ref n, i++); } catch { } return i == 1;", "Proven")]
    [TestCase("", "int n = 0; try { Fill(out n); } catch { return n == 0; } return true;", "Refuted")]
    [TestCase("", "int n = 0; try { Fill(out n); } catch { } return n == 0;", "Refuted")]
    [TestCase(
        "",
        "int n = 0; int seen = 0; try { try { Fill(out n); } finally { seen = n; } } catch { return seen == 0; } return true;",
        "Refuted"
    )]
    [TestCase(
        "",
        "int n = 0; int seen = 0; try { try { Fill(out n); } finally { seen = n; } } catch { return seen == 1; } return true;",
        "Proven"
    )]
    [TestCase("", "int n = 0; try { Fill(out n); } catch when (n != 0) { return false; } return true;", "Refuted")]
    [TestCase("ref int n, ref int alias", "int old = alias; try { Fill(out n); } catch { return alias == old; } return true;", "Unknown")]
    [TestCase("", "int n = 0; int keep = 4; try { Fill(out n); } catch { } return keep == 4;", "Proven")]
    [TestCase("", "int i = 0; try { Fill(out _, i++); } catch { } return i == 1;", "Proven")]
    public async Task AHandlerCanObserveAWriteBeforeTheCalleeThrows(string parameters, string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            Subject(
                parameters,
                "static void Change(ref int n, int arg = 0) { n = 1; throw new System.Exception(); } "
                    + "static void Fill(out int n, int arg = 0) { n = 1; throw new System.Exception(); }",
                body
            )
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("N = 7; int Read() => this.N; return Read() == 7;", true)]
    [TestCase("N = 7; int Read() => N; N = 8; return Read() == 7;", false)]
    [TestCase("N = 5; int Add() => N + x; x = 4; return Add() == 9;", true)]
    [TestCase("N = 5; void Change() { N = 8; } Change(); return N == 8;", true)]
    [TestCase("N = 5; void Change() { N = 8; } Change(); return N == 5;", false)]
    [TestCase("N = 5; int y = 3; void Change() { y += N; } Change(); return y == 3;", false)]
    public async Task LocalFunctionUsesItsOwnersActualReceiver(string body, bool proven)
    {
        ArgumentNullException.ThrowIfNull(body);

        var claim = await VerifyAsync(
            "public class B { public int N; public bool Target(int x) { " + "Contract.Ensures(Contract.Result<bool>()); " + body + " } }"
        );

        Assert.That(claim.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), claim.Reason.ToString());
    }

    [TestCase("int i = 0; var t = Make(i++); return i == 1;", "Proven")]
    [TestCase("N = 0; var t = Make(1); return N == 0;", "Unknown")]
    [TestCase("N = 0; var t = Make(1); return N == 1;", "Unknown")]
    [TestCase("var t = Make(1); return t.IsCompleted;", "Unknown")]
    public async Task UnknownValueTaskCallsKeepArgumentsAndForgetEffects(string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            Subject(
                "",
                "public static int N; static async System.Threading.Tasks.ValueTask<T> Make<T>(T n) "
                    + "{ N = 1; await System.Threading.Tasks.Task.Yield(); return n; }",
                body
            )
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("int i = 0; Write(ref s, i++); return i == 1;", "Proven")]
    [TestCase("int prior = x; Write(ref s, 1); return prior == x;", "Unknown")]
    [TestCase("return Write(ref s, 1) == 1;", "Unknown")]
    [TestCase("int prior = N; Write(ref s, 1); return prior == N;", "Unknown")]
    public async Task AForwardedGenericRefStructCanAliasRootInputs(string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            Subject(
                "ref State<int> s, ref int x",
                "public static int N; public ref struct State<T> { public ref int X; } "
                    + "static int Write<T>(ref State<T> state, int n) { state.X = n; N++; return n; }",
                body
            )
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("I", "int n = 0; Item.Read(ref n); return n == 0;", "Unknown")]
    [TestCase("I", "int n = 0; Item.Read(ref n); return false;", "Unknown")]
    [TestCase("struct, I", "int n = 0; Item.Read(ref n); return false;", "Unknown")]
    [TestCase("I", "int n = 0; new B<T>().Item.Read(ref n); return false;", "Unknown")]
    [TestCase("I", "int i = 0; int n = 1; Item.Read(ref n, i++); return i == 1;", "Proven")]
    [TestCase("struct, I", "int n = 0; int keep = 2; Item.Read(ref n); return keep == 2;", "Proven")]
    public async Task DispatchOnAReadOnlyGenericFieldIncludesDefaultStructs(string constraint, string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(constraint);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            "public interface I { int Read(ref int n, int arg = 0); } "
                + "public struct Counter : I { public int Read(ref int n, int arg) => ++n; } "
                + "public class B<T> where T : "
                + constraint
                + " { public readonly T Item; "
                + "public bool Target() { Contract.Ensures(Contract.Result<bool>()); "
                + body
                + " } }"
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("int i = 0; B b = Make(i++); return i == 1;", "Proven")]
    [TestCase("N = 0; B b = Make(0); return N == 0;", "Unknown")]
    public async Task ConversionOfACallTemporaryHasUnknownEffects(string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            "public class B { } public readonly struct A { static int N; static A Make(int n) => default; "
                + "public static implicit operator B(in A x) { N++; return null; } "
                + "public static bool Target() { Contract.Ensures(Contract.Result<bool>()); "
                + body
                + " } }"
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("int i = 0; B b = new Holder()[i++]; return i == 1;", "Proven")]
    [TestCase("N = 0; B b = new Holder()[0]; return N == 0;", "Unknown")]
    [TestCase("try { B b = new Holder()[0]; } catch { return false; } return true;", "Proven")]
    public async Task ConversionOfAPropertyTemporaryPreservesEvaluationAndStaticWrites(string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            "public class B { } public sealed class Holder { public A this[int index] => default; } "
                + "public readonly struct A { static int N; public static implicit operator B(in A x) { N++; return null; } "
                + "public static bool Target() { Contract.Ensures(Contract.Result<bool>()); "
                + body
                + " } }"
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("", "int i = 0; B b = Make(i++); return i == 1;", "Proven")]
    [TestCase("", "N = 0; B b = Make(0); return N == 0;", "Unknown")]
    [TestCase("", "B b = Make(0); return b != null;", "Refuted")]
    [TestCase("", "try { B b = Make(0); } catch { return false; } return true;", "Proven")]
    [TestCase("Contract.Requires(false);", "B b = Make(0); return true;", "Unknown")]
    public async Task AConversionFromAStructPreservesEffects(string requires, string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(requires);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            "public class B { } public struct A { static int N; static A Make(int n) => default; "
                + "public static implicit operator B(A x) { "
                + requires
                + " N++; return null; } "
                + "public static bool Target() { Contract.Ensures(Contract.Result<bool>()); "
                + body
                + " } }"
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("System.Collections.Generic.IList<int> b = a; return (object)b == (object)a;", "Proven")]
    [TestCase("System.Collections.Generic.IEnumerable<int> b = a; if (a == null) return b == null; return b != null;", "Proven")]
    [TestCase("System.Collections.Generic.IEnumerable<int> b = a; return (object)b == (object)a;", "Proven")]
    [TestCase("System.Collections.Generic.IEnumerable<int> b = a; return (b == null) == (a == null);", "Proven")]
    [TestCase("System.Collections.Generic.IEnumerable<int> b = Forward(a); return (object)b == (object)a;", "Proven")]
    [TestCase("System.Array b = a; return (object)b == (object)a;", "Proven")]
    [TestCase("System.Array b = a; return (a is null) == (b is null);", "Proven")]
    [TestCase("System.Collections.Generic.IEnumerable<int> b = a; return b != null;", "Refuted")]
    [TestCase("System.Collections.Generic.IEnumerable<int> b = a; return b == null;", "Refuted")]
    [TestCase("int i = 0; System.Collections.Generic.IList<int> b = Read<int>(i++); return i == 1;", "Proven")]
    [TestCase("System.Collections.Generic.IList<int> b = Read<int>(0); return b == null;", "Unknown")]
    [TestCase("int n = a[0]; Mutate(a); return a[0] == n;", "Refuted")]
    public async Task WideningAnArrayKeepsItsIdentityAndPossibleMutations(string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            Subject(
                "int[] a",
                "static T[] Read<T>(int i) => null; "
                    + "static int[] Forward(int[] data) => data; static void Mutate(System.Collections.Generic.IList<int> xs) { xs[0]++; }",
                body
            )
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("", "int i = 0; Box<int> b = i++; return i == 1;", "Proven")]
    [TestCase("", "Box<int>.Count = 0; Box<int> b = 1; return Box<int>.Count == 0;", "Unknown")]
    [TestCase("", "try { Box<int> b = 1; } catch { return false; } return true;", "Unknown")]
    [TestCase("Contract.Requires(false);", "Box<int> b = 1; return true;", "Unknown")]
    public async Task ConstructedConversionPreservesOperandEffectsAndCallerObligations(string requires, string body, string outcome)
    {
        var claim = await VerifyAsync(
            "public readonly struct Box<T> { public static int Count; public static implicit operator Box<T>(T value) { "
                + requires
                + " Count++; return default; } } "
                + Subject("", "", body)
        );
        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("", "int i = 0; B b = a[i++]; return i == 1;", "Proven")]
    [TestCase("", "B b = x; return b != null;", "Refuted")]
    [TestCase("", "x.N = 0; B b = x; return x.N == 0;", "Refuted")]
    [TestCase("", "try { B b = x; } catch { return false; } return true;", "Refuted")]
    [TestCase("Contract.Requires(x != null);", "B b = x; return true;", "Unknown")]
    public async Task AnImplicitClassConversionRunsOnceWithAllEffects(string requires, string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(requires);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            "public class A { public int N; } public class B { "
                + "public static implicit operator B(A x) { "
                + requires
                + " x.N++; return null; } "
                + "public static bool Target(A x, A[] a) { Contract.Ensures(Contract.Result<bool>()); "
                + body
                + " } }"
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("return i == 1;", "Proven")]
    [TestCase("return i == 0;", "Unknown", true)]
    [TestCase("return x.HasValue;", "Unknown")]
    public async Task WrappingAnOpaqueStructKeepsTheOperandEffects(string body, string outcome, bool unreplayable = false)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            "public static class C { static System.Guid Read(int n) => default; public static bool Target() { "
                + "Contract.Ensures(Contract.Result<bool>()); int i = 0; System.Guid? x = Read(i++); "
                + body
                + " } }"
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
        if (unreplayable)
        {
            Assert.That(claim.Reason, Is.EqualTo(WorkerClaimReason.CounterexampleNotReplayable));
        }
    }

    [TestCase("int n = 0; d(ref n, 1); return n == 0;", "Unknown")]
    [TestCase("int n = 0; return d(ref n, 1) == 0;", "Unknown")]
    [TestCase("int i = 0; int n = 0; d(ref n, i++); return i == 1;", "Proven")]
    [TestCase("int old = alias; d(ref x, 1); return alias == old;", "Unknown")]
    [TestCase("int old = alias; try { d(ref x, 1); } catch { return alias == old; } return true;", "Unknown")]
    [TestCase("int i = 0; try { d(ref x, i++); } catch { } return i == 1;", "Proven")]
    public async Task WritableDelegateArgumentsKeepEffectsAndForgetAliases(string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(Subject("D d, ref int x, ref int alias", "public delegate int D(ref int n, int i);", body));

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("", "int i = 0; Read(i++, xs); return i == 1;", "Proven")]
    [TestCase("", "return Read(1, xs) == 1;", "Unknown")]
    [TestCase("", "N = 0; Read(1, xs); return N == 0;", "Unknown")]
    [TestCase("Contract.Requires(n > 0);", "Read(0, xs); return true;", "Unknown")]
    public async Task ExplicitParamsCollectionsPreserveArgumentEffects(string contract, string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(contract);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var source =
            "using SharpProof.Attributes; "
            + Subject(
                "System.Collections.Generic.List<int> xs",
                "static int N; static int Read(int n, params System.Collections.Generic.List<int> values) { "
                    + contract
                    + " N++; return n; }",
                body
            );
        var compilation = TestCompilation.Create(
            "ParamsCollection",
            [("Subject.cs", source)],
            Microsoft.CodeAnalysis.CSharp.LanguageVersion.CSharp13
        );
        CompilationAssert.NoErrors(compilation);
        var discovery = new ClaimManifestBuilder(compilation).Build();
        using var project = await ShadowTestProject.CreateAsync(
            CompilerManifestArtifactProducer.Create(
                compilation,
                "/project",
                "net9.0",
                WorkerFeatureSet.All,
                discovery,
                WorkerBudgets.DefaultMaximumExpressionDepth,
                TestContext.CurrentContext.CancellationToken
            )
        );
        var claim = await VerifyAsync(project);

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("", "int i = 0; Write(out N, i++); return i == 1;", "Proven")]
    [TestCase("", "int old = alias; Write(out N, 1); return alias == old;", "Unknown")]
    [TestCase("", "N = 0; try { Write(out N, 0); } catch { return N == 0; } return true;", "Unknown")]
    [TestCase("Contract.Requires(i > 0);", "Write(out N, 0); return true;", "Unknown")]
    public async Task OutputFieldsAreForgottenOnBothExits(string contract, string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(contract);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            "public class Box { public int N; static void Write(out int x, int i) { "
                + contract
                + " x = 1; if (i == 0) throw new System.Exception(); } public bool Target(ref int alias) { "
                + "Contract.Ensures(Contract.Result<bool>()); "
                + body
                + " } }"
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("", "", "N = 0; Change(ref N); return N == 0;", "Unknown")]
    [TestCase("", "", "N = 0; try { Change(ref N); } catch { return N == 0; } return true;", "Unknown")]
    [TestCase("", "", "int i = 0; Change(ref N, i++); return i == 1;", "Proven")]
    [TestCase("ref int alias", "", "int old = alias; Change(ref N); return alias == old;", "Unknown")]
    [TestCase("", "Contract.Requires(x > 0);", "Change(ref N); return true;", "Unknown")]
    public async Task ACallByReferenceToAFieldInvalidatesAliases(string inputs, string contract, string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(contract);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            "public class Box { public int N; static void Change(ref int x, int i = 0) { "
                + contract
                + " x++; if (i == 0) throw new System.Exception(); } public bool Target("
                + inputs
                + ") { Contract.Ensures(Contract.Result<bool>()); "
                + body
                + " } }"
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("int v = 5; try { d.TryGetValue(k, out v); } catch { return v == 5; } return true;", "Unknown")]
    [TestCase("int v = 5; try { d.TryGetValue(k, out v); } catch { } return v == 5;", "Unknown")]
    [TestCase("int v = 5; try { d.TryGetValue(k, out var w); v = w; } catch { } return v == 5;", "Unknown")]
    [TestCase("int keep = 5; int v = 0; try { d.TryGetValue(k, out v); } catch { } return keep == 5;", "Proven")]
    [TestCase("int i = 0; try { d.TryGetValue(i++ == 0 ? \"a\" : \"b\", out var v); } catch { } return i == 1;", "Proven")]
    public async Task AFrameworkOutCallInAProtectedRegionForgetsItsVariables(string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            "public class Box { public bool Target(System.Collections.Generic.Dictionary<string, int> d, string k) { "
                + "Contract.Ensures(Contract.Result<bool>()); "
                + body
                + " } }"
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("int i = 0; System.Threading.Interlocked.Add(ref N, i++); return i == 1;", "Proven")]
    [TestCase("int keep = 4; System.Threading.Interlocked.Increment(ref N); return keep == 4;", "Proven")]
    [TestCase("N = 0; System.Threading.Interlocked.Increment(ref N); return N == 1;", "Unknown")]
    [TestCase("N = 0; System.Threading.Interlocked.Increment(ref N); return N == 0;", "Unknown")]
    [TestCase("N = 0; var r = System.Threading.Interlocked.Increment(ref N); return r == 1;", "Unknown")]
    [TestCase("N = 0; var r = System.Threading.Volatile.Read(ref N); return r == 0;", "Unknown")]
    [TestCase("N = 0; System.Threading.Volatile.Write(ref N, 1); return N == 1;", "Unknown")]
    [TestCase("N = 0; var r = System.Threading.Thread.VolatileRead(ref N); return r == 0;", "Unknown")]
    [TestCase("N = 0; System.Threading.Thread.VolatileWrite(ref N, 1); return N == 1;", "Unknown")]
    [TestCase("int local = 0; int other = 7; System.Threading.Thread.VolatileWrite(ref local, 1); return other == 7;", "Proven")]
    [TestCase(
        "int local = 0; try { System.Threading.Thread.VolatileWrite(ref local, 1); } catch { return local == 0; } return true;",
        "Unknown"
    )]
    [TestCase("N = 0; try { System.Threading.Interlocked.Exchange(ref N, 1); } catch { return N == 0; } return true;", "Unknown")]
    [TestCase("int local = 0; System.Threading.Interlocked.Increment(ref local); return local == 1;", "Unknown")]
    [TestCase("int local = 0; int other = 7; System.Threading.Interlocked.Increment(ref local); return other == 7;", "Proven")]
    public async Task AnAtomicFrameworkCallForgetsTheVariablesItWasGiven(string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            "public class Box { public int N; public bool Target() { " + "Contract.Ensures(Contract.Result<bool>()); " + body + " } }"
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("int keep = 4; System.Threading.Interlocked.Increment(ref S); return keep == 4;", "Proven")]
    [TestCase("S = 0; System.Threading.Interlocked.Increment(ref S); return S == 0;", "Unknown")]
    [TestCase("S = 0; System.Threading.Interlocked.Increment(ref S); return S == 1;", "Unknown")]
    [TestCase("S = 0; var r = System.Threading.Volatile.Read(ref S); return r == 0;", "Unknown")]
    [TestCase("S = 0; try { System.Threading.Interlocked.Exchange(ref S, 1); } catch { return S == 0; } return true;", "Unknown")]
    public async Task AnAtomicFrameworkCallMayTakeAStaticFieldOfItsOwnType(string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            "public class Box { static int S; public bool Target() { " + "Contract.Ensures(Contract.Result<bool>()); " + body + " } }"
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("int keep = 4; System.Threading.LazyInitializer.EnsureInitialized(ref item); return keep == 4;", "Proven")]
    [TestCase("System.Threading.LazyInitializer.EnsureInitialized(ref item); return item == null;", "Unknown")]
    [TestCase(
        "try { System.Threading.LazyInitializer.EnsureInitialized(ref item); } catch { return item == null; } return true;",
        "Unknown"
    )]
    public async Task LazyInitializationForgetsTheTargetOnBothExits(string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            "public class Box { public bool Target() { " + "Contract.Ensures(Contract.Result<bool>()); object item = null; " + body + " } }"
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase(
        "int keep = 4; System.Collections.Immutable.ImmutableInterlocked.Update(ref owner.items, static list => list); return keep == 4;",
        "Proven"
    )]
    [TestCase(
        "owner.n = 0; System.Collections.Immutable.ImmutableInterlocked.Update(ref owner.items, static list => list); return owner.n == 0;",
        "Unknown"
    )]
    [TestCase(
        "owner.n = 0; try { System.Collections.Immutable.ImmutableInterlocked.Update(ref owner.items, static list => list); } catch { return owner.n == 0; } return true;",
        "Unknown"
    )]
    public async Task ImmutableInterlockedInvalidatesHeapReadsOnBothExits(string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            "public class Box { public int n; public System.Collections.Immutable.ImmutableArray<int> items; "
                + "public bool Target(Box owner) { Contract.Ensures(Contract.Result<bool>()); "
                + body
                + " } }"
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("System.Threading.Monitor.Enter(gate, ref taken); return !taken;", "Unknown")]
    [TestCase("try { System.Threading.Monitor.TryEnter(gate, ref taken); } catch { return !taken; } return true;", "Unknown")]
    [TestCase("int keep = 4; System.Threading.Monitor.TryEnter(gate, ref taken); return keep == 4;", "Proven")]
    [TestCase(
        "try { System.Threading.Monitor.TryEnter(gate, ref taken); return true; } finally { if (taken) System.Threading.Monitor.Exit(gate); }",
        "Unknown"
    )]
    public async Task ExplicitMonitorCallsInvalidateTheirLockFlag(string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            "public class Box { public bool Target(object gate) { "
                + "Contract.Ensures(Contract.Result<bool>()); bool taken = false; "
                + body
                + " } }"
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("N = 0; Change(ref N); return N == 0;", "Unknown")]
    [TestCase("int i = 0; Change(ref N, i++); return i == 1;", "Proven")]
    [TestCase("N = 0; try { Change(ref N); } catch { return N == 0; } return true;", "Unknown")]
    public async Task AGetterMayExposeItsOwnFieldByReference(string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            "public class Box { public int N; static void Change(ref int x, int i = 0) { "
                + "x++; if (i == 0) throw new System.Exception(); } public bool Value { get { "
                + "Contract.Ensures(Contract.Result<bool>()); "
                + body
                + " } } }"
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("int keep = 4; source.CopyTo(data); return keep == 4;", "Proven")]
    [TestCase("data[0] = 0; source.CopyTo(data); return data[0] == 0;", "Unknown")]
    [TestCase("data[0] = 0; try { source.CopyTo(data); } catch { return data[0] == 0; } return true;", "Unknown")]
    public async Task CopyingAReadOnlySequenceInvalidatesTheDestination(string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            "using System.Buffers; public class Box { public bool Target(ReadOnlySequence<byte> source, byte[] data) { "
                + "Contract.Ensures(Contract.Result<bool>()); "
                + body
                + " } }"
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("int keep = 4; Encoding.UTF8.GetString(source.Slice(2)); return keep == 4;", "Proven")]
    [TestCase("data[0] = 'a'; Encoding.UTF8.GetChars(source, data); return data[0] == 'a';", "Unknown")]
    [TestCase("data[0] = 'a'; try { Encoding.UTF8.GetChars(source, data); } catch { return data[0] == 'a'; } return true;", "Unknown")]
    public async Task SequenceEncodingRetainsDestinationEffects(string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            "using System.Buffers; using System.Text; public class Box { "
                + "public bool Target(ReadOnlySequence<byte> source, char[] data) { "
                + "Contract.Ensures(Contract.Result<bool>()); "
                + body
                + " } }"
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("int keep = 4; JsonSerializer.Deserialize<int>(ref reader); return keep == 4;", "Proven")]
    [TestCase("int keep = 4; JsonNode.Parse(ref reader); return keep == 4;", "Proven")]
    [TestCase("long before = reader.BytesConsumed; JsonNode.Parse(ref reader); return reader.BytesConsumed == before;", "Unknown")]
    [TestCase(
        "long before = reader.BytesConsumed; JsonSerializer.Deserialize<int>(ref reader); return reader.BytesConsumed == before;",
        "Unknown"
    )]
    [TestCase(
        "long before = reader.BytesConsumed; try { JsonDocument.ParseValue(ref reader); } catch { return reader.BytesConsumed == before; } return true;",
        "Unknown"
    )]
    public async Task JsonReadersForgetPriorStateOnBothExits(string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            "using System.Text.Json; using System.Text.Json.Nodes; public class Box { public bool Target(ref Utf8JsonReader reader) { "
                + "Contract.Ensures(Contract.Result<bool>()); "
                + body
                + " } }"
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("int keep = 4; Utf8Formatter.TryFormat(12, data, out _); return keep == 4;", "Proven")]
    [TestCase("data[0] = 0; Utf8Formatter.TryFormat(12, data, out _); return data[0] == 0;", "Unknown")]
    [TestCase("int count = 0; try { Utf8Formatter.TryFormat(12, data, out count); } catch { return count == 0; } return true;", "Unknown")]
    public async Task Utf8FormattingInvalidatesBufferAndCount(string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            "using System.Buffers.Text; public class Box { public bool Target(byte[] data) { "
                + "Contract.Ensures(Contract.Result<bool>()); "
                + body
                + " } }"
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("int keep = 4; Base64.DecodeFromUtf8InPlace(data, out _); return keep == 4;", "Proven")]
    [TestCase("data[0] = 0; Base64.DecodeFromUtf8InPlace(data, out _); return data[0] == 0;", "Unknown")]
    [TestCase(
        "int count = 0; try { Base64Url.TryDecodeFromUtf8(data, data, out count); } catch { return count == 0; } return true;",
        "Unknown"
    )]
    public async Task Base64InvalidatesBufferAndCount(string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            "using System.Buffers.Text; public class Box { public bool Target(byte[] data) { "
                + "Contract.Ensures(Contract.Result<bool>()); "
                + body
                + " } }"
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("int keep = 4; encoder.Flush(data, out _); return keep == 4;", "Proven")]
    [TestCase("data[0] = 0; encoder.Flush(data, out _); return data[0] == 0;", "Unknown")]
    [TestCase("int count = 0; try { encoder.Flush(data, out count); } catch { return count == 0; } return true;", "Unknown")]
    public async Task BrotliEncoderInvalidatesBufferAndCount(string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            "using System.IO.Compression; public class Box { public bool Target(byte[] data, ref BrotliEncoder encoder) { "
                + "Contract.Ensures(Contract.Result<bool>()); "
                + body
                + " } }"
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("int n = 0; Item.Read(ref n); return n == 0;", "Unknown")]
    [TestCase("int n = 0; Item.Read(ref n); return false;", "Unknown")]
    [TestCase("int n = 0; int keep = 4; Item.Read(ref n); return keep == 4;", "Proven")]
    public async Task DispatchThroughAnOpaqueStructFieldForgetsWrites(string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            "public interface I { void Read(ref int n); } public struct S<T> where T : I { "
                + "public T Item; public bool Target() { Contract.Ensures(Contract.Result<bool>()); "
                + body
                + " } }"
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("return i == 0;", "Unknown")]
    [TestCase("return i == 1;", "Unknown")]
    [TestCase("return i == 0 || i == 1;", "Proven")]
    public async Task CoalescingAnOpaqueNullableKeepsBothPaths(string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            "public static class C { static System.Guid Read(int n) => default; "
                + "public static bool Target(System.Guid? input) { Contract.Ensures(Contract.Result<bool>()); "
                + "int i = 0; var x = input ?? Read(i++); "
                + body
                + " } }"
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("", "int n = 0; Run(n++); return n == 1;", "Proven")]
    [TestCase("", "return Run(1) == 1;", "Unknown")]
    [TestCase("", "N = 0; Run(1); return N == 0;", "Unknown")]
    [TestCase("Contract.Requires((bool)(state != null));", "Run(1); return true;", "Unknown")]
    public async Task OmittingAnOptionalDynamicArgumentPreservesAllEffects(string contract, string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(contract);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            Subject("", "static int N; static int Run(int n, dynamic state = null) { " + contract + " N++; _ return n; }", body)
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("double[][,]? grid = null", "", "int n = 0; Run(n++); return n == 1;", "Proven")]
    [TestCase("double[][,]? grid = null", "", "return Run(1) == 1;", "Proven")]
    [TestCase("double[][,]? grid = null", "", "N = 0; Run(1); return N == 0;", "Unknown")]
    [TestCase("double[][,]? grid = null", "Contract.Requires(n > 0);", "Run(0); return true;", "Proven")]
    [TestCase("int[,]? grid = null", "", "N = 0; Run(1); return N == 0;", "Unknown")]
    [TestCase("double[][,]? grid = null", "Contract.Requires(grid == null);", "Run(1); return true;", "Proven")]
    public async Task OmittingAnOptionalArrayOutsideTheValueDomainPreservesAllEffects(
        string optional,
        string contract,
        string body,
        string outcome
    )
    {
        ArgumentNullException.ThrowIfNull(optional);
        ArgumentNullException.ThrowIfNull(contract);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            Subject("", "static int N; static int Run(int n, " + optional + ") { " + contract + " N++; return n; }", body)
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("", "int x = 0; int v = Read(ref x); return v == 0;", "Unknown")]
    [TestCase("", "int x = 0; int v = Read(ref x); return x == 0;", "Unknown")]
    [TestCase("", "int x = 0; int i = 0; int v = Read(ref x, i++); return i == 1;", "Proven")]
    [TestCase("Contract.Requires(n > 0);", "int x = 0; int v = Read(ref x); return true;", "Unknown")]
    [TestCase("", "int x = 0; int i = 0; Consume(Read(ref x, i++)); return i == 1;", "Proven")]
    public async Task CopyingAReferenceResultRetainsTheCallEffects(string contract, string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(contract);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            Subject(
                "",
                "static ref int Read(ref int n, int unused = 0) { " + contract + " n++; return ref n; } static void Consume(int n) { }",
                body
            )
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("return i == 1 && snapshot.Length == 1;", "Proven")]
    [TestCase("return x == 0;", "Unknown")]
    public async Task AReadOnlyReferenceSnapshotPreservesArgumentAndCallEffects(string claim, string outcome)
    {
        ArgumentNullException.ThrowIfNull(claim);
        ArgumentNullException.ThrowIfNull(outcome);

        var result = await VerifyAsync(Subject(
            "",
            "static ref readonly int Read(ref int value, int offset) { value++; return ref value; }",
            "int x = 0; int i = 0; var snapshot = new[] { Read(ref x, i++) }; " + claim
        ));

        Assert.That(result.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody));
        Assert.That(result.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), result.Reason.ToString());
    }

    [TestCase("", "N = 0; Write(ref a); return N == 0;", "Unknown")]
    [TestCase("", "int i = 0; Write(ref a, i++); return i == 1;", "Proven")]
    [TestCase("Contract.Requires(n > 0);", "Write(ref a); return true;", "Unknown")]
    public async Task ConstructedStructReferenceKeepsCallerStorage(string contract, string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(contract);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            Subject(
                "ref System.ArraySegment<int> a",
                "static int N; static void Write<T>(ref System.ArraySegment<T> s, int n = 0) { " + contract + " N++; s = default; }",
                body
            )
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("string[] a", "string old = a[0]; Read(a); return a[0] == old;", "Unknown")]
    [TestCase("string[] a", "return Read(a) == 1;", "Unknown")]
    [TestCase("System.ArraySegment<int> a", "int old = N; Copy(a, out var n); return N == old;", "Unknown")]
    [TestCase("System.ArraySegment<int> a", "Copy(a, out var n); return n == 1;", "Unknown")]
    [TestCase("System.ArraySegment<int> a", "int i = 0; Copy(a, out var n, i++); return i == 1;", "Proven")]
    [TestCase("System.ArraySegment<int>[] a", "int i = 0; Copy(a[i++], out var n); return i == 1;", "Proven")]
    public async Task ByValueConstructedArgumentsKeepEvaluationAndInvalidateAliases(string parameters, string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            Subject(
                parameters,
                "public static int N; static int Read<T>(T[] a) { a[0] = default!; return 1; } "
                    + "static void Copy<T>(System.ArraySegment<T> a, out int n, int v = 0) { N++; n = 1; }",
                body
            )
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("return Empty<int>(1) != null;", "Unknown")]
    [TestCase("return !Get<int?>().HasValue;", "Proven")]
    [TestCase("int old = N; Empty<int>(1); return N == old;", "Unknown")]
    [TestCase("int old = N; View(1); return N == old;", "Unknown")]
    [TestCase("int i = 1; View(i++); return i == 2;", "Proven")]
    [TestCase("int i = 1; Empty<int>(i++); return i == 2;", "Proven")]
    public async Task ConstructedResultsPreserveArgumentEvaluationAndForgetEffects(string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            Subject(
                "",
                "public static int N; static T[] Empty<T>(int n) { N += n; return null!; } "
                    + "static T Get<T>() => default!; static System.ReadOnlySpan<T> View<T>(T n) { N++; return default; }",
                body
            )
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("ArrayResult<int>(1)", "Proven")]
    [TestCase("ArrayResult<int>(0)", "Refuted")]
    [TestCase("View<int>(1)", "Proven")]
    [TestCase("View<int>(0)", "Refuted")]
    [TestCase("Check(value: 1)", "Proven")]
    [TestCase("Check(0)", "Refuted")]
    [TestCase("Check()", "Refuted")]
    public async Task PartialMethodsAndConstructedResultsCheckPreconditions(string call, string outcome)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(outcome);

        using var project = await ShadowTestProject.CreateAsync(
            "using SharpProof.Attributes; public static partial class Subject { "
                + "private static partial int Check(int value = 0); "
                + "private static partial int Check(int actual) { Contract.Requires(actual > 0); return actual; } "
                + "static T[] ArrayResult<T>(int n) { Contract.Requires(n > 0); return null!; } "
                + "static System.ReadOnlySpan<T> View<T>(int n) { Contract.Requires(n > 0); return default; } "
                + "public static void Caller() { "
                + call
                + "; } }"
        );
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.Kind == WorkerClaimKind.CallPrecondition && claim.CallableId.Contains("Subject.Caller", StringComparison.Ordinal)
        );

        Assert.That(
            response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId).Outcome,
            Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome))
        );
    }

    [TestCase("int old = P.X; P.Update(out var n); return old == P.X;", "Unknown")]
    [TestCase("P.Update(out var n); return n == 1;", "Unknown")]
    [TestCase("int i = 0; P.Update(out var n, i++); return i == 1;", "Proven")]
    [TestCase("int i = 0; P.Skip(ref i); return i == 0;", "Proven")]
    public async Task PartialCallsKeepEvaluationAndForgetWrites(string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            Subject(
                "",
                "public static partial class P { public static int X; "
                    + "public static partial void Update(out int n, int k = 0); public static partial void Update(out int n, int k) { n = ++X; } "
                    + "static partial void Absent(int n); public static void Skip(ref int i) { Absent(i++); } }",
                body
            )
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
    }

    [TestCase("Imported(1)", "Proven")]
    [TestCase("Imported(0)", "Refuted")]
    [TestCase("Native.Declared(1)", "Proven")]
    [TestCase("Native.Declared(0)", "Refuted")]
    [TestCase("Native.Implemented(1)", "Proven")]
    [TestCase("Native.Implemented(0)", "Refuted")]
    [TestCase("Checked(1)", "Proven")]
    [TestCase("Checked(0)", "Refuted")]
    [TestCase("CheckOutput(1, out _)", "Proven")]
    [TestCase("CheckOutput(0, out _)", "Refuted")]
    [TestCase("CheckGeneric<int>(1, out _)", "Proven")]
    [TestCase("CheckGeneric<int>(0, out _)", "Refuted")]
    [TestCase("default(S<int>).Read(1)", "Proven")]
    [TestCase("default(S<int>).Read(0)", "Refuted")]
    [TestCase("CheckedDynamic(1)", "Proven")]
    [TestCase("CheckedDynamic(0)", "Refuted")]
    public async Task ItsPreconditionsAreChecked(string call, string outcome)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(outcome);

        using var project = await ShadowTestProject.CreateAsync(
            "using SharpProof.Attributes; public static class Subject { "
                + "public readonly struct S<T> { public int Read(int x) { Contract.Requires(x > 0); return x; } } "
                + "[System.Runtime.InteropServices.DllImport(\"unused\")] static extern int Imported([Positive] int x); "
                + "public static partial class Native { public static partial int Declared([Positive] int x); public static partial int Implemented(int x); } "
                + "public static partial class Native { [System.Runtime.InteropServices.DllImport(\"unused\")] public static extern partial int Declared(int x); "
                + "[System.Runtime.InteropServices.DllImport(\"unused\")] public static extern partial int Implemented([Positive] int x); } "
                + "public static int Checked(int x) { Contract.Requires(x > 0); "
                + Opaque
                + "return x; } "
                + "public static int CheckedDynamic(int x, dynamic state = null) { Contract.Requires(x > 0); "
                + Opaque
                + "return x; } "
                + "public static int CheckOutput(int x, out int y) { Contract.Requires(x > 0); "
                + Opaque
                + "y = x; return x; } "
                + "public static int CheckGeneric<T>(int x, out T y) { Contract.Requires(x > 0); y = default; return x; } "
                + "public static int Caller() { return "
                + call
                + "; } }"
        );
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.Kind == WorkerClaimKind.CallPrecondition && claim.CallableId.Contains("Subject.Caller", StringComparison.Ordinal)
        );

        Assert.That(
            response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId).Outcome,
            Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome))
        );
    }

    [TestCase("int n = x; Copy(n, out n); return n == x;", "Unknown")]
    [TestCase("int n = x; return Copy(in n, out n) == x;", "Unknown")]
    [TestCase("int n = x; int before = x; Copy(n, out n); return x == before;", "Proven")]
    public async Task AliasedReadOnlyAndWritableArgumentsForgetOnlyTheExposedLocal(string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(Subject(
            "int x",
            "static int Copy(in int a, out int b) { b = 42; return a; }",
            body
        ));

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
        Assert.That(claim.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody));
    }

    [TestCase("long n = x; Copy(n, out n); return n == x;", "Unknown")]
    [TestCase("long n = x; return Copy(in n, out n) == x;", "Unknown")]
    [TestCase("long n = x; int i = 0; Copy(n, out n, i++); return i == 1;", "Proven")]
    [TestCase("long n = x; if (other != null) return true; other.Copy(in n, out n, 0, other = this); return false;", "Proven")]
    public async Task AnInstanceCallCanAliasTheReadonlyAndWritableArguments(string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            "public class B { private long Copy(in long a, out long b, int step = 0, B next = null) { b = 42; return a; } "
                + "public bool Target(long x, B other) { Contract.Ensures(Contract.Result<bool>()); "
                + body
                + " } }"
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
        Assert.That(claim.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody));
    }

    [TestCase("S<int> s", "int i = 0; s.Change(i++); return i == 1;", "Proven")]
    [TestCase("S<int> s", "N = 0; s.Change(1); return N == 0;", "Unknown")]
    [TestCase("S<int> s", "int x = 1; s.Bump(ref x, out var y); return x == 1;", "Unknown")]
    [TestCase("S<int> s", "int x = 1; s.Bump(ref x, out var y); return y == 0;", "Unknown")]
    [TestCase("S<int> s", "int x = 1; int keep = 5; s.Bump(ref x, out _); return keep == 5;", "Proven")]
    [TestCase("S<int> s", "int x = 0; try { s.Bump(ref x, out _); } catch { return x == 0; } return true;", "Unknown")]
    [TestCase("S<int> s", "int i = 0; var v = s.GetRef(i++); return i == 1;", "Proven")]
    [TestCase("S<int> s", "N = 0; var v = s.GetRef(1); return N == 0;", "Unknown")]
    [TestCase("ref R r, ref int alias", "int old = alias; r.Write(1); return alias == old;", "Unknown")]
    [TestCase("ref R r", "int i = 0; r.Write(i++); return i == 1;", "Proven")]
    [TestCase("ref R r", "int keep = 4; r.Write(1); return keep == 4;", "Proven")]
    [TestCase("ref R r", "int x = 0; try { r.WriteOut(out x); } catch { return x == 0; } return true;", "Unknown")]
    [TestCase("ref R r", "int i = 0; var span = r.GetSpan(i++); return i == 1;", "Proven")]
    [TestCase("", "var a = new Modeled(1); int keep = a.Count; a.Reset(); return keep == 1;", "Proven")]
    [TestCase("", "var a = new Modeled(1); var b = a; a.Reset(); return b.Count == 1;", "Unknown")]
    [TestCase("", "var a = new Modeled(1); a.Reset(); return a.Count == 1;", "Unknown")]
    [TestCase("", "var a = new Modeled(1); try { a.Fail(); } catch { return a.Count == 1; } return true;", "Unknown")]
    [TestCase("", "var p = new Pair(); p.Left = new Modeled(1); p.Left.Bump(); return p.Left.Count == 1;", "Unknown")]
    [TestCase("", "var p = new Pair(); p.Left = new Modeled(1); p.Left.Bump(); return p.Left.Count == 0;", "Unknown")]
    [TestCase("ref Modeled m", "int before = m.Count; m.Bump(); return m.Count == before;", "Unknown")]
    public async Task StructInstanceOpaqueCallsPreserveEvaluationAndInvalidateReceiverAndOutputs(
        string parameters,
        string body,
        string outcome
    )
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(
            Subject(
                parameters,
                "public static int N; public struct S<T> { public int[] Arr; public int F; public void Change(int n) { F += n; N++; } "
                    + "public void Bump(ref int x, out int y) { x++; y = 2; N++; throw new System.Exception(); } "
                    + "public ref int GetRef(int n) { N += n; return ref Arr[0]; } } "
                    + "public ref struct R { public ref int Target; public void Write(int n) { Target += n; N++; } "
                    + "public void WriteOut(out int x) { x = 1; throw new System.Exception(); } "
                    + "public System.Span<byte> GetSpan(int n) { N += n; return default; } } "
                    + "public struct Modeled { public int Count; public Modeled(int c) { Count = c; } public void Bump() { Count++; } "
                    + "public void Reset() { this = default; } public void Fail() { Count = 99; throw new System.Exception(); } } "
                    + "public struct Pair { public Modeled Left; }",
                body
            )
        );

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
        Assert.That(claim.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody));
    }

    [TestCase("int i = 0; ReadInner(key, ref output, i++); return i == 1;", "Proven")]
    [TestCase("int old = output; ReadInner(key, ref output, 0); return output == old;", "Unknown")]
    [TestCase("int old = alias; ReadInner(key, ref output, 0); return alias == old;", "Unknown")]
    public async Task StructInstanceAllowsRefStructParametersPreserveEvaluationAndForgetAliases(string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var source =
            "using SharpProof.Attributes; public readonly struct Ctx<TKey> where TKey : allows ref struct { "
            + "private int ReadInner(TKey key, ref int output, int n) { output += n; return 0; } "
            + "public bool Target(TKey key, ref int output, ref int alias) { Contract.Ensures(Contract.Result<bool>()); "
            + body
            + " } }";
        var compilation = TestCompilation.Create(
            "AllowsRefStruct",
            [("Subject.cs", source)],
            Microsoft.CodeAnalysis.CSharp.LanguageVersion.CSharp13
        );
        CompilationAssert.NoErrors(compilation);
        var discovery = new ClaimManifestBuilder(compilation).Build();
        using var project = await ShadowTestProject.CreateAsync(
            CompilerManifestArtifactProducer.Create(
                compilation,
                "/project",
                "net10.0",
                WorkerFeatureSet.All,
                discovery,
                WorkerBudgets.DefaultMaximumExpressionDepth,
                TestContext.CurrentContext.CancellationToken
            )
        );
        var claim = await VerifyAsync(project);

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
        Assert.That(claim.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody));
    }

    private static string Subject(string parameters, string members, string body)
    {
        return "public static class Subject { "
            + members.Replace("_ ", Opaque, StringComparison.Ordinal)
            + " public static bool Target("
            + parameters
            + ") { Contract.Ensures(Contract.Result<bool>()); "
            + body
            + " } }";
    }

    private static async Task<WorkerClaimResult> VerifyAsync(string subject)
    {
        using var project = await ShadowTestProject.CreateAsync("using SharpProof.Attributes; " + subject);
        return await VerifyAsync(project);
    }

    private static async Task<WorkerClaimResult> VerifyAsync(ShadowTestProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.Errors, Is.Empty);
        var claim = response.Manifest.Claims.Single(static claim => claim.Kind == WorkerClaimKind.Postcondition);
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
