using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// Soundness checks for generic, external-instance, static-local-function,
// unmodeled-initializer, and static-abstract/virtual interface method groups.
[TestFixture]
public sealed class GenericAndStaticMethodGroupTests
{
    private const string Types =
        "using System;\nusing SharpProof.Attributes;\n"
        + "public sealed class Generic<T> { public int Count; public T Echo(T x) { Count++; return x; } }\n"
        + "public class GenericBase<T> { public int Count; public virtual T Virtual(T x) { Count++; return x; } }\n"
        + "public interface IGeneric<T> { T Echo(T x); }\n"
        + "public sealed class Box { public int Count; public T Identity<T>(T x) { Count++; return x; } }\n"
        + "public static class GenericStatic<T> { public static T Echo(T x) { return x; } }\n"
        + "public static class EffectfulInit { public static int Count; static EffectfulInit() { Console.WriteLine(); } public static int Twice(int x) { Count++; return x + x; } }\n"
        + "public interface IStaticOp<T> { static abstract int Apply(int x); static virtual int Default(int x) { return x; } }\n";

    // Generic classes, generic interfaces, generic methods, external non-virtual instance methods,
    // arrays, and reference-constrained type parameters preserve exact null-check and allocation semantics.
    [TestCase("[DoesNotThrow] public Func<int, int> M(Generic<int> g) { return g.Echo; }", "Refuted")]
    [TestCase("[DoesNotThrow] public Func<int, int> M(Generic<int> g) { Contract.Requires(g != null); return g.Echo; }", "Proven")]
    [TestCase(
        "[DoesNotThrow] public Func<int, int> M() { Generic<int> g = null; try { return g.Echo; } catch (ArgumentException) { return null; } }",
        "Proven"
    )]
    [TestCase(
        "[DoesNotThrow] public Func<int, int> M() { Generic<int> g = null; try { return g.Echo; } catch (NullReferenceException) { return null; } }",
        "Refuted"
    )]
    [TestCase("[ZeroAllocations] public Func<int, int> M(Generic<int> g) { Contract.Requires(g != null); return g.Echo; }", "Refuted")]
    [TestCase("[EnforcePure] public Func<int, int> M(Generic<int> g) { Contract.Requires(g != null); return g.Echo; }", "Proven")]
    [TestCase("[DoesNotThrow] public Func<T, T> M<T>(Generic<T> g) { Contract.Requires(g != null); return g.Echo; }", "Proven")]
    [TestCase(
        "[DoesNotThrow] public Func<int, int> M() { GenericBase<int> g = null; try { return g.Virtual; } catch (NullReferenceException) { return null; } }",
        "Proven"
    )]
    [TestCase(
        "[DoesNotThrow] public Func<int, int> M() { GenericBase<int> g = null; try { return g.Virtual; } catch (ArgumentException) { return null; } }",
        "Refuted"
    )]
    [TestCase("[DoesNotThrow] public Func<int, int> M(IGeneric<int> g) { Contract.Requires(g != null); return g.Echo; }", "Unknown")]
    [TestCase("[EnforcePure] public Func<int, int> M(IGeneric<int> g) { Contract.Requires(g != null); return g.Echo; }", "Unknown")]
    [TestCase(
        "[DoesNotThrow] public Func<int, int> M() { Box b = null; try { return b.Identity<int>; } catch (ArgumentException) { return null; } }",
        "Proven"
    )]
    [TestCase(
        "[DoesNotThrow] public Func<string, bool> M() { string s = null; try { return s.Contains; } catch (ArgumentException) { return null; } }",
        "Proven"
    )]
    [TestCase("[DoesNotThrow] public Func<string, bool> M(string s) { Contract.Requires(s != null); return s.Contains; }", "Proven")]
    [TestCase("[ZeroAllocations] public Func<string, bool> M(string s) { Contract.Requires(s != null); return s.Contains; }", "Refuted")]
    [TestCase(
        "[DoesNotThrow] public Func<string> M() { int[] a = null; try { return a.ToString; } catch (NullReferenceException) { return null; } }",
        "Proven"
    )]
    [TestCase(
        "[DoesNotThrow] public Func<object> M() { int[] a = null; try { return a.Clone; } catch (ArgumentException) { return null; } }",
        "Proven"
    )]
    [TestCase(
        "[DoesNotThrow] public Func<string> M<T>(T x) where T : class { Contract.Requires(x != null); return x.ToString; }",
        "Proven"
    )]
    [TestCase("[DoesNotThrow] public Func<int, int> M<T>(T x) where T : GenericBase<int> { return x.Virtual; }", "Refuted")]
    // Static local functions and generic static method groups with type parameters in the delegate type.
    [TestCase("[DoesNotThrow] public static Func<int, int> M() { static int Local(int x) { return x + x; } return Local; }", "Proven")]
    [TestCase("[EnforcePure] public static Func<int, int> M() { static int Local(int x) { return x + x; } return Local; }", "Proven")]
    [TestCase("[ZeroAllocations] public static Func<int, int> M() { static int Local(int x) { return x + x; } return Local; }", "Unknown")]
    [TestCase(
        "public static int M(int x) { Contract.Ensures(Contract.Result<int>() == x + x); static int Local(int y) { return y + y; } Func<int, int> f = Local; return f(x); }",
        "Unknown"
    )]
    [TestCase("[DoesNotThrow] public static Func<T, T> M<T>() { return GenericStatic<T>.Echo; }", "Proven")]
    [TestCase("[EnforcePure] public static Func<T, T> M<T>() { return GenericStatic<T>.Echo; }", "Proven")]
    [TestCase("[ZeroAllocations] public static Func<T, T> M<T>() { return GenericStatic<T>.Echo; }", "Unknown")]
    // Unmodeled static constructors and static abstract/virtual interface method groups stay conservative unknown calls.
    [TestCase("[DoesNotThrow] public static Func<int, int> M() { return EffectfulInit.Twice; }", "Unknown")]
    [TestCase("[EnforcePure] public static Func<int, int> M() { return EffectfulInit.Twice; }", "Unknown")]
    [TestCase("[ZeroAllocations] public static Func<int, int> M() { return EffectfulInit.Twice; }", "Unknown")]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); Func<int, int> f = EffectfulInit.Twice; return 1; }",
        "Proven"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); int before = EffectfulInit.Count; Func<int, int> f = EffectfulInit.Twice; return EffectfulInit.Count == before ? 0 : 1; }",
        "Unknown"
    )]
    [TestCase("[DoesNotThrow] public static Func<int, int> M<T>() where T : IStaticOp<T> { return T.Apply; }", "Unknown")]
    [TestCase("[EnforcePure] public static Func<int, int> M<T>() where T : IStaticOp<T> { return T.Default; }", "Unknown")]
    [TestCase("[ZeroAllocations] public static Func<int, int> M<T>() where T : IStaticOp<T> { return T.Apply; }", "Unknown")]
    [TestCase(
        "public static int M<T>() where T : IStaticOp<T> { Contract.Ensures(Contract.Result<int>() == 1); Func<int, int> f = T.Apply; return 1; }",
        "Proven"
    )]
    [TestCase(
        "public static int M<T>(int x) where T : IStaticOp<T> { Contract.Ensures(Contract.Result<int>() == x); Func<int, int> f = T.Default; return f(x); }",
        "Unknown"
    )]
    public async Task ClaimsOverGenericAndStaticMethodGroups(string member, string outcome)
    {
        ArgumentNullException.ThrowIfNull(member);

        var expected = Enum.Parse<WorkerClaimOutcome>(outcome);
        using var project = await ShadowTestProject.CreateAsync(Types + "public sealed class C { " + member + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));

        var claim = response.Manifest.Claims.Single(static claim => claim.CallableId.Contains("C.M", StringComparison.Ordinal));
        var result = response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);

        Assert.That(result.Outcome, Is.EqualTo(expected), result.Reason.ToString());
    }
}
