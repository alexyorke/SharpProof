using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class InterpolatedStringTests
{
    private const string Types = "using SharpProof.Attributes;\n";

    [TestCase("[DoesNotThrow] public static string M(int x) { return $\"line-{x}\"; }")]
    [TestCase("[DoesNotThrow] public static string M(int x) { var text = $\"{x}\"; return text; }")]
    [TestCase("[DoesNotThrow] public static string M(long x, byte y, ulong z) { return $\"{x}:{y}:{z}\"; }")]
    [TestCase("[DoesNotThrow] public static int M(int x) { return $\"{x}\".Length; }")]
    [TestCase(
        "[DoesNotThrow] public static string M(string name, int start) { Contract.Requires(name == null || name.Length < 1000); return $\"{name}({start})\"; }"
    )]
    [TestCase("[DoesNotThrow] public static string M(char c, bool flag) { return $\"{c}={flag}\"; }")]
    [TestCase("[DoesNotThrow] public static string M(string s) { Contract.Requires(s == null || s.Length < 1000); return $\"a{s}b\"; }")]
    [TestCase("[DoesNotThrow] public static string M(string s) { return $\"{s}\"; }")]
    [TestCase("[EnforcePure] public static string M(char c, bool flag) { return $\"{c}={flag}\"; }")]
    [TestCase(
        "[EnforcePure] public static string M(string s, char c) { Contract.Requires(s == null || s.Length < 1000); return $\"{s}{c}\"; }"
    )]
    [TestCase("[EnforcePure] public static string M(string s) { Contract.Requires(s == null || s.Length < 1000); return $\"a{s}\"; }")]
    [TestCase("[EnforcePure] public static string M() { return $\"proof\"; }")]
    [TestCase("[DoesNotThrow] public static string M(bool c, int a, int b) { return $\"{(c ? a : b)}-{a}\"; }")]
    [TestCase("[DoesNotThrow] public static string M(bool c, string s, string t) { return $\"{(c ? s : t)}\"; }")]
    [TestCase(
        "public static string M(string s) { Contract.Requires(s == \"x\"); Contract.Ensures(Contract.Result<string>() == \"<x>\"); return $\"<{s}>\"; }"
    )]
    [TestCase(
        "public static string M(string s) { Contract.Requires(s == \"x\"); Contract.Ensures(Contract.Result<string>() == \"{x}\"); return $\"{{{s}}}\"; }"
    )]
    [TestCase("public static string M(string s) { Contract.Ensures(Contract.Result<string>() != null); return $\"{s}\"; }")]
    [TestCase("public static string M(int x) { Contract.Ensures(Contract.Result<string>() != null); return $\"{x}\"; }")]
    [TestCase("public static string M(object o) { Contract.Ensures(Contract.Result<string>() != null); return $\"{(dynamic)o}\"; }")]
    [TestCase(
        "[DoesNotThrow] public static string M(string s) { Contract.Requires(s == null || s.Length < 1000); return \"a\" + $\"{s}\"; }"
    )]
    [TestCase(
        "[DoesNotThrow] public static string M(string s, string t) { Contract.Requires(s == null || s.Length < 1000); Contract.Requires(t == null || t.Length < 1000); return \"q\" + $\"{s}{t}\"; }"
    )]
    [TestCase(
        "[DoesNotThrow] public static string M(string s) { Contract.Requires(s == null || s.Length < 1000); return $\"{s}\" + \"b\"; }"
    )]
    [TestCase(
        "[DoesNotThrow] public static string M(string s, string t) { Contract.Requires(s == null || s.Length < 1000); Contract.Requires(t == null || t.Length < 1000); return $\"{$\"{s}\"}{t}\"; }"
    )]
    [TestCase("public static string M(int? n) { Contract.Ensures(Contract.Result<string>() != null); return $\"{n}\"; }")]
    [TestCase("public static string M(int x) { Contract.Ensures(Contract.Result<string>() != null); return $\"{x:D4}\"; }")]
    [TestCase("public static string M(double d) { Contract.Ensures(Contract.Result<string>() != null); return $\"{d,8:N2}\"; }")]
    [TestCase(
        "public struct P { public override string ToString() => \"p\"; } public static string M(P p) { Contract.Ensures(Contract.Result<string>() != null); return $\"{p}\"; }"
    )]
    [TestCase("public static string M<T>(T t) { Contract.Ensures(Contract.Result<string>() != null); return $\"{t}\"; }")]
    [TestCase(
        "public static int Count; public struct P { public override string ToString() { Count++; return \"p\"; } } public static int M(P p) { Contract.Ensures(Contract.Result<int>() == 7); var text = $\"{p}\"; return 7; }"
    )]
    [TestCase("public static int M(int? n, int x) { Contract.Ensures(Contract.Result<int>() == x); var text = $\"{n:D2}\"; return x; }")]
    [TestCase("[DoesNotThrow] public static string M(int x, bool b) { return $\"{x}{(b ? \"a\" : \"b\")}\"; }")]
    // FormattableStringFactory.Create only allocates object[] + ConcreteFormattableString and boxes value types without calling ToString().
    [TestCase("[DoesNotThrow] public static System.FormattableString M(int x) { return $\"{x}\"; }")]
    [TestCase("[DoesNotThrow] public static System.FormattableString M(string s, System.DayOfWeek d, double x) { return $\"{s}:{d}:{x}\"; }")]
    [TestCase("[DoesNotThrow] public static System.FormattableString M(bool b, char c) { return $\"{b}-{c}\"; }")]
    [TestCase(
        "public static int M(object o, bool b, int x) { Contract.Ensures(Contract.Result<int>() == x); var text = $\"{o}{(b ? 1 : 2)}\"; return x; }"
    )]
    public async Task AdmittedInterpolationsAreProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("""public static string M(dynamic value) { Contract.Ensures(Contract.Result<string>() != null); return $"[{value}]"; }""", true)]
    [TestCase("""public static int M(object value) { Contract.Ensures(Contract.Result<int>() == 1); int count = 0; _ = $"{(dynamic)value}{++count}"; return count; }""", true)]
    [TestCase("""public static int M(object value) { Contract.Ensures(Contract.Result<int>() == 0); int count = 0; _ = $"{(dynamic)value}{++count}"; return count; }""", false)]
    [TestCase("""[EnforcePure] public static string M(dynamic value) => $"[{value}]";""", false)]
    public async Task DynamicInterpolationPreservesEffectsAndTheResult(string member, bool proven)
    {
        using var project = await ShadowTestProject.CreateAsync(Types + "public static class C { " + member + " }", cacheEnabled: false);
        Assert.That(project.Snapshot.Callables.Single().Total?.IsBodyAbstraction, Is.False);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.ClaimResults.Single();
        Assert.That(claim.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), claim.Reason.ToString());
    }

    [TestCase("[EnforcePure] public static string M(int x) { return $\"{x}\"; }")]
    [TestCase("[EnforcePure] public static string M(uint x) { return $\"n={x}\"; }")]
    [TestCase("[DoesNotThrow] public static string M(object o) { return $\"[{o}]\"; }")]
    [TestCase("[EnforcePure] public static string M(object o) { return $\"[{o}]\"; }")]
    [TestCase("[DoesNotThrow] public static string M(string s, int x) { return $\"{s}{x}\"; }")]
    [TestCase("[DoesNotThrow] public static string M(string s, string t) { return $\"{s}{t}\"; }")]
    [TestCase("[DoesNotThrow] public static string M(int x) { return $\"{x,5}\"; }")]
    [TestCase("[DoesNotThrow] public static string M(int x) { return $\"{x:X}\"; }")]
    [TestCase("[DoesNotThrow] public static string M(double d) { return $\"{d}\"; }")]
    [TestCase("[DoesNotThrow] public static string M(int x) { return \"a\" + $\"{x}\"; }")]
    [TestCase("[DoesNotThrow] public static string M(int x) { var s = \"a\"; s += $\"{x}\"; return s; }")]
    [TestCase(
        "[DoesNotThrow] public static string M(string s, string t) { Contract.Requires(s == null || s.Length < 1000); Contract.Requires(t == null || t.Length < 1000); return $\"{string.Concat(s, t)}\"; }"
    )]
    [TestCase(
        "[DoesNotThrow] public static string M(string s, string t) { Contract.Requires(s == null || s.Length < 1000); Contract.Requires(t == null || t.Length < 1000); return \"q\" + $\"{string.Concat(s, t)}\"; }"
    )]
    [TestCase(
        "public static string M(int x) { Contract.Requires(x == 1); Contract.Ensures(Contract.Result<string>() == \"1\"); return $\"{x}\"; }"
    )]
    [TestCase(
        "public static string M(bool flag) { Contract.Ensures(Contract.Result<string>() == \"True\" || Contract.Result<string>() == \"False\"); return $\"{flag}\"; }"
    )]
    [TestCase("public static int M(char c) { Contract.Ensures(Contract.Result<int>() == 1); return $\"{c}\".Length; }")]
    [TestCase("[EnforcePure] public static string M(object o, bool b) { var z = 0; return $\"{o}{(b ? 1 / z : 2 / z)}\"; }")]
    [TestCase("[EnforcePure] public static string M(object o) { return $\"{(dynamic)o}\"; }")]
    public async Task UnmodeledFormattingStaysUnknown(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), result.Reason.ToString());
    }

    [TestCase(
        "public static int Count; public struct P { public override string ToString() { Count++; return \"p\"; } } public static int M(P p) { Contract.Ensures(Contract.Result<int>() == 0); var before = Count; var text = $\"{p}\"; return Count - before; }"
    )]
    [TestCase(
        "public static int Count; public struct P { public int F; public override string ToString() { Count++; return \"p\"; } } public static int M(P p) { Contract.Ensures(Contract.Result<int>() == 0); var before = Count; var text = $\"{p,4}\"; return Count - before; }"
    )]
    [TestCase(
        "public static int Count; public struct P : System.IFormattable { public string ToString(string f, System.IFormatProvider p) { Count++; return \"p\"; } } public static int M(P p) { Contract.Ensures(Contract.Result<int>() == 0); var before = Count; var text = $\"{p:X}\"; return Count - before; }"
    )]
    [TestCase(
        "public static int Count; public class V { public override string ToString() { Count++; return \"v\"; } } public static int M<T>(T t) where T : V { Contract.Ensures(Contract.Result<int>() == 0); var before = Count; var text = $\"{t}\"; return Count - before; }"
    )]
    [TestCase(
        "public static int Count; public struct P { public override string ToString() { Count++; return \"p\"; } } public static int M<T>(T t) where T : struct { Contract.Ensures(Contract.Result<int>() == 0); var before = Count; var text = $\"{t}\"; return Count - before; }"
    )]
    [TestCase(
        "public struct P { public override string ToString() => \"p\"; } [DoesNotThrow] public static string M(P p) { return $\"{p}\"; }"
    )]
    [TestCase(
        "public struct P { public override string ToString() => \"p\"; } [EnforcePure] public static string M(P p) { return $\"{p}\"; }"
    )]
    [TestCase("[DoesNotThrow] public static string M(int? n) { return $\"{n}\"; }")]
    [TestCase("[DoesNotThrow] public static string M(System.DateTime t) { return $\"{t:yyyy}\"; }")]
    [TestCase("[EnforcePure] public static string M(int? n) { return $\"{n}\"; }")]
    [TestCase(
        "public static bool M(int? n) { Contract.Ensures(Contract.Result<bool>() == false); var text = $\"{n}\"; return ReferenceEquals(text, string.Empty); }"
    )]
    [TestCase(
        "public static bool M(int x) { Contract.Ensures(Contract.Result<bool>() == false); var text = $\"{x:;;}\"; return ReferenceEquals(text, string.Empty); }"
    )]
    public async Task ValueHolesAreNotProvenAway(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("[ZeroAllocations] public static string M(char c) { return $\"{c}\"; }")]
    [TestCase("[ZeroAllocations] public static string M(int x) { return $\"{x}\"; }")]
    [TestCase("[ZeroAllocations] public static System.FormattableString M(int x) { return $\"{x}\"; }")]
    [TestCase("[DoesNotThrow] public static System.FormattableString M(object o) { return $\"{o}\"; }")]
    [TestCase("[DoesNotThrow] public static System.FormattableString M(int? n) { return $\"{n}\"; }")]
    [TestCase("public sealed class U { public override string ToString() { throw new System.InvalidOperationException(); } } [DoesNotThrow] public static System.FormattableString M(U u) { return $\"{u}\"; }")]
    [TestCase("public struct S { public override string ToString() { throw new System.InvalidOperationException(); } } [DoesNotThrow] public static System.FormattableString M(S s) { return $\"{s}\"; }")]
    [TestCase("public static int Count; public sealed class U { public override string ToString() { Count++; return \"u\"; } } public static int M(U u) { Contract.Ensures(Contract.Result<int>() == 0); var before = Count; System.FormattableString f = $\"{u}\"; return Count - before; }")]
    [TestCase("[ZeroAllocations] public static string M(object o) { return $\"{o}\"; }")]
    [TestCase("[DoesNotThrow] public static int M(int x, string s) { var text = $\"{x}\"; return s.Length; }")]
    [TestCase("[DoesNotThrow] public static int M(bool flag, int d) { var text = $\"{flag}\"; return 10 / d; }")]
    [TestCase(
        "[DoesNotThrow] public static string M(int n) { int z = 0; try { return $\"{n:Q}{1 / z}\"; } catch (System.DivideByZeroException) { return \"\"; } }"
    )]
    [TestCase(
        "[DoesNotThrow] public static string M(string s) { int z = 0; try { return $\"{s}{s}{s}{1 / z}\"; } catch (System.DivideByZeroException) { return \"\"; } }"
    )]
    [TestCase(
        "[DoesNotThrow] public static string M(string s, bool b) { int z = 0; try { return $\"{s}{s}{s}{(b ? 1 / z : 2 / z)}\"; } catch (System.DivideByZeroException) { return \"\"; } }"
    )]
    [TestCase(
        "[DoesNotThrow] public static string M(string s) { int z = 0; try { return $\"{s}{s}{s}{s}{(1 / z == 0 ? s : \"\")}\"; } catch (System.DivideByZeroException) { return \"\"; } }"
    )]
    [TestCase(
        "[DoesNotThrow] public static string M(string s) { int z = 0; var values = new string[1]; try { return $\"{s}{s}{s}{s}{values[1 / z]}\"; } catch (System.DivideByZeroException) { return \"\"; } }"
    )]
    [TestCase(
        "[DoesNotThrow] public static string M(int n, bool b) { int z = 0; var a = new int[1]; try { return $\"{n:Q}{a[b ? 1 / z : 2 / z]}\"; } catch (System.DivideByZeroException) { return \"\"; } }"
    )]
    [TestCase(
        "[DoesNotThrow] public static string M(string s, bool b) { int z = 0; var a = new string[1]; try { return $\"{s}{s}{a[b ? 1 / z : 2 / z]}{s}{s}\"; } catch (System.DivideByZeroException) { return \"\"; } }"
    )]
    [TestCase(
        "[DoesNotThrow] public static string M(int n, bool b) { int z = 0; try { return $\"{n:Q}{(b ? 1 / z : 2 / z)}\"; } catch (System.DivideByZeroException) { return \"\"; } }"
    )]
    [TestCase(
        "[DoesNotThrow] public static string M(string s, bool b) { int z = 0; try { return $\"{s}{s}{s,1}{(b ? 1 / z : 2 / z)}\"; } catch (System.DivideByZeroException) { return \"\"; } }"
    )]
    [TestCase(
        "public static int Count; public struct P { public override string ToString() { Count++; return \"p\"; } } public static int M(P p, bool b) { Contract.Ensures(Contract.Result<int>() == 0); var z = 0; var before = Count; try { var text = $\"{p}{(b ? 1 / z : 2 / z)}\"; } catch (System.DivideByZeroException) { } return Count - before; }"
    )]
    [TestCase(
        "public static int Count; public class V { public override string ToString() { Count = 1; return \"v\"; } } public static int M(V v, bool b) { Contract.Ensures(Contract.Result<int>() == 0); Count = 0; var seen = 0; var text = $\"{v}{(b ? seen = Count : seen = Count)}\"; return seen; }"
    )]
    public async Task AllocationsAndLaterFaultsAreNotProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task SourceDefinedDefaultHandlerCanThrowDuringFormatting(bool strings)
    {
        const string declarations = """
            namespace System.Runtime.CompilerServices {
                [InterpolatedStringHandler]
                public ref struct DefaultInterpolatedStringHandler {
                    public DefaultInterpolatedStringHandler(int literalLength, int formattedCount) { }
                    public void AppendLiteral(string value) { }
                    public void AppendFormatted(int value) => throw new System.InvalidOperationException();
                    public void AppendFormatted(string value) => throw new System.InvalidOperationException();
                    public string ToStringAndClear() => "";
                }
            }
            """;
        var member = strings
            ? "[DoesNotThrow] public static string M(string s) { Contract.Requires(s != null && s.Length == 1); return $\"{s}{s}{s}{s}{s}\"; }"
            : "[DoesNotThrow] public static string M(int value) => $\"{value}\";";
        using var image = new MemoryStream();
        var compilation = TestCompilation.Create(
            "CustomDefaultHandler",
            Types + "public static class C { " + member + " }\n" + declarations
        );

        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new System.Runtime.Loader.AssemblyLoadContext("CustomDefaultHandler", isCollectible: true);
        try
        {
            var method = runtime.LoadFromStream(image).GetType("C")!.GetMethod("M")!;
            if (strings)
            {
                Assert.Throws<InvalidOperationException>(() => method.CreateDelegate<Func<string, string>>()("x"));
            }
            else
            {
                Assert.Throws<InvalidOperationException>(() => method.CreateDelegate<Func<int, string>>()(1));
            }
        }
        finally
        {
            runtime.Unload();
        }
        var result = await ResultAsync(member, declarations);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("[DoesNotThrow]", "\"\" + value")]
    [TestCase("[AllowedCapabilities(SharpProofCapability.None)]", "$\"{value}\"")]
    public async Task FormattingAUserDefinedGuidRunsUserCode(string claim, string expression)
    {
        ArgumentNullException.ThrowIfNull(claim);
        ArgumentNullException.ThrowIfNull(expression);

        const string declarations = """
            namespace System
            {
                public struct Guid<T>
                {
                    public override string ToString()
                    {
                        Threading.Interlocked.Increment(ref C.Count);
                        throw new InvalidOperationException("failed");
                    }
                }
            }
            """;
        var result = await ResultAsync(
            "public static int Count; " + claim + " public static string M(System.Guid<int> value) => " + expression + ";",
            declarations
        );

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member, string declarations = "")
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(declarations);
        using var project = await ShadowTestProject.CreateAsync(Types + "public static class C { " + member + " }\n" + declarations);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal)
            && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
