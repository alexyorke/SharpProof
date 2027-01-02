using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// A local function that is not expanded runs as an unknown call. Any later unknown call can run a nested
// function that an earlier one stored, suspended or deferred, so each variable that nested functions change
// is unknown after every such call.
[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class UnknownLocalFunctionCallTests
{
    private const string Types = """
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using System.Threading.Tasks;
        using SharpProof.Attributes;
        public sealed class Box { public int F; }
        public sealed class Node { public Node[] Children = new Node[0]; public int V; }
        public static class Callbacks
        {
            private static event Action s_stored;
            public static void Keep(Action a) { s_stored += a; }
            public static void Run() { s_stored?.Invoke(); }
        }
        """;

    private const string Zero = "public static int M(int k, Box b) { Contract.Ensures(Contract.Result<int>() == 0); ";
    private const string Awaiting =
        "public static int Pos(int x) { Contract.Requires(x > 0); return x; } public static async Task<int> M(int k) { ";

    [TestCase("int x = 0; var t = Core(k); return x; async Task Core(int a) { x = 1; await Task.Delay(a); }")]
    [TestCase("int x = 0; var t = Core(k); x = 0; t.Wait(); return x; async Task Core(int a) { await Task.Delay(a); x = 1; }")]
    [TestCase(
        "Box x = null; var t = Core(k); x = null; t.Wait(); return x == null ? 0 : 1; async Task Core(int a) { await Task.Delay(a); x = new Box(); }"
    )]
    [TestCase(
        "decimal x = 0m; var t = Core(k); x = 0m; t.Wait(); return x == 0m ? 0 : 1; async Task Core(int a) { await Task.Delay(a); x = 1m; }"
    )]
    [TestCase(
        "(int A, int B) x = (0, 0); var t = Core(k); x = (0, 0); t.Wait(); return x.A; async Task Core(int a) { await Task.Delay(a); x.A = 1; }"
    )]
    [TestCase(
        "Box x = null; Fire(); x = null; Callbacks.Run(); return x == null ? 0 : 1; async void Fire() { await Task.Yield(); x = new Box(); }"
    )]
    [TestCase(
        "Box x = null; int r = 0; for (int i = 0; i < 3; i++) { x = null; Callbacks.Run(); if (x != null) r = 1; Fire(); } return r; async void Fire() { await Task.Yield(); x = new Box(); }"
    )]
    public async Task AVariableThatAnAsyncLocalFunctionChangesIsNotProven(string body)
    {
        await AssertNotProvenAsync(Zero + body + " }");
    }

    [TestCase(
        "Box x = null; Keep(); x = null; Callbacks.Run(); return x == null ? 0 : 1; void Keep() { dynamic d = k; d.ToString(); Callbacks.Keep(() => { x = new Box(); }); }"
    )]
    [TestCase(
        "Box x = null; int r = 0; for (int i = 0; i < 3; i++) { x = null; Callbacks.Run(); if (x != null) r = 1; Keep(); } return r; void Keep() { dynamic d = k; d.ToString(); Callbacks.Keep(() => { x = new Box(); }); }"
    )]
    [TestCase(
        "Box x = null; Outer(); x = null; Callbacks.Run(); return x == null ? 0 : 1; void Outer() { Inner(); void Inner() { Callbacks.Keep(() => { x = new Box(); }); } }"
    )]
    [TestCase(
        "Box x = null; int r = 0; for (int i = 0; i < 2; i++) { r += Read(); Keep(); } return r; void Keep() { dynamic d = k; d.ToString(); Callbacks.Keep(() => { x = new Box(); }); } int Read() { x = null; Callbacks.Run(); return x == null ? 0 : 1; }"
    )]
    public async Task AVariableThatAStoredCallbackChangesIsNotProven(string body)
    {
        await AssertNotProvenAsync(Zero + body + " }");
    }

    [TestCase(
        "Box x = null; try { Set(); } catch (Exception) { return x == null ? 0 : 1; } return 0; void Set() { x = new Box(); dynamic d = k; d.Foo(); }"
    )]
    [TestCase(
        "Box x = null; try { Set(); } catch (Exception) when (x != null) { return 1; } catch (Exception) { return 0; } return 0; void Set() { x = new Box(); dynamic d = k; d.Foo(); }"
    )]
    [TestCase(
        "Box x = null; try { Set(); } finally { if (x != null) k = 7; } return k == 7 ? 1 : 0; void Set() { dynamic d = k; d.ToString(); x = new Box(); }"
    )]
    [TestCase("int x = 0; int y = x + Set(); return y + x; int Set() { dynamic d = k; d.ToString(); x = 1; return 0; }")]
    [TestCase("int x = 0; Set(); return x; void Set() { ref int r = ref x; dynamic d = k; d.ToString(); r = 1; }")]
    [TestCase("var xs = new List<int>(); Set(1); return xs.Count; void Set(int n) { dynamic d = n; d.ToString(); xs = new List<int> { 1 }; }")]
    public async Task AVariableThatAnUnknownLocalFunctionChangesIsNotProven(string body)
    {
        await AssertNotProvenAsync(Zero + body + " }");
    }

    [TestCase(
        "Box x = null; foreach (var i in Items()) { } return x == null ? 0 : 1; IEnumerable<int> Items() { x = new Box(); yield return 1; }"
    )]
    [TestCase("int x = 0; var it = Items(); x = 0; int n = it.Count(); return x; IEnumerable<int> Items() { x = 5; yield return 1; }")]
    [TestCase(
        "int x = 0; foreach (var i in Get()) { } return x; IEnumerable<int> Get() { return Items(); IEnumerable<int> Items() { x = 1; yield return 1; } }"
    )]
    [TestCase(
        "return N(); static int N() { int x = 0; foreach (var i in Items()) { } return x; IEnumerable<int> Items() { x = 1; yield return 1; } }"
    )]
    public async Task AVariableThatADeferredIteratorChangesIsNotProven(string body)
    {
        await AssertNotProvenAsync(Zero + body + " }");
    }

    [TestCase("int x = 1; await Core(); return Pos(x); async Task Core() { await Task.Yield(); x = 0; }")]
    [TestCase("Box x = null; await Core(); return Pos(x == null ? 1 : 0); async Task Core() { await Task.Yield(); x = new Box(); }")]
    [TestCase(
        "Box x = null; var t = Core(); x = null; await t; return Pos(x == null ? 1 : 0); async Task Core() { await Task.Yield(); x = new Box(); }"
    )]
    [TestCase(
        "Box x = null; Keep(); x = null; await Task.Yield(); return Pos(x == null ? 1 : 0); void Keep() { dynamic d = k; d.ToString(); Callbacks.Keep(() => { x = new Box(); }); }"
    )]
    [TestCase(
        "Box x = null; try { await Core(); } catch (Exception) { return Pos(x == null ? 1 : 0); } return 1; async Task Core() { x = new Box(); await Task.Yield(); throw new Exception(); }"
    )]
    [TestCase(
        "try { return Pos(await Core()); } catch (InvalidOperationException) { return 0; } async Task<int> Core() { await Task.Yield(); k = 0; return 0; }"
    )]
    public async Task AVariableThatAnAwaitedLocalFunctionChangesIsNotProven(string body)
    {
        await AssertNotProvenAsync(Awaiting + body + " }");
    }

    // The local function is still pending when the owner reads the variable, and changes it before the second read.
    [TestCase("int x = 0; var t = Core(); var before = x; await t; return Pos(x == before ? 1 : 0); async Task Core() { await Task.Yield(); x = 1; }")]
    [TestCase("Box x = null; var t = Core(); var before = x; await t; return Pos(x == before ? 1 : 0); async Task Core() { await Task.Yield(); x = new Box(); }")]
    // The write is reached only through a second nested function or lambda.
    [TestCase("Box x = null; await Core(); return Pos(x == null ? 1 : 0); async Task Core() { await Task.Yield(); Set(); } void Set() { x = new Box(); }")]
    [TestCase("Box x = null; await Core(); return Pos(x == null ? 1 : 0); async Task Core() { await Task.Yield(); Action set = () => { x = new Box(); }; set(); }")]
    [TestCase("Box x = null; await Core(); return Pos(x == null ? 1 : 0); async Task Core() { await Inner(); async Task Inner() { await Task.Yield(); x = new Box(); } }")]
    public async Task APendingOrIndirectWriteIsNotProvenAbsent(string body)
    {
        await AssertNotProvenAsync(Awaiting + body + " }");
    }

    [TestCase("int x = 0; ref int r = ref x; var t = Core(); r = 0; t.Wait(); return x; async Task Core() { await Task.Yield(); x = 1; }")]
    [TestCase("int x = 0; ref int r = ref x; var t = Core(); x = 0; t.Wait(); return r; async Task Core() { await Task.Yield(); x = 1; }")]
    [TestCase("Box x = null; ref Box r = ref x; var t = Core(); r = null; t.Wait(); return r == null ? 0 : 1; async Task Core() { await Task.Yield(); x = new Box(); }")]
    [TestCase("int x = 0; ref int r = ref x; Set(); return r; void Set() { dynamic d = k; d.ToString(); x = 1; }")]
    public async Task ACapturedVariableWithAReferenceAliasIsNotProven(string body)
    {
        await AssertNotProvenAsync(Zero.Replace(", Box b", "", StringComparison.Ordinal) + body + " }");
    }

    [TestCase("[EnforcePure] public static Task M(Box b) { return Core(b); async Task Core(Box p) { await Task.Yield(); b = p; p.F = 1; } }")]
    [TestCase("[EnforcePure] public static void M(Box b) { Fire(); async void Fire() { b.F = 1; await Task.Yield(); } }")]
    [TestCase("[DoesNotThrow] public static void M(Box b) { Fire(); async void Fire() { b.F = 1; await Task.Yield(); } }")]
    [TestCase("[ZeroAllocations] public static Task M(int k) { return Core(k); async Task Core(int p) { await Task.Yield(); k = p; } }")]
    [TestCase(
        "public int F; public int M(int k) { Contract.Requires(F == 0); Contract.Ensures(Contract.Result<int>() == 0); var t = Core(k); return F; async Task Core(int a) { F = 1; await Task.Yield(); k = a; } }"
    )]
    public async Task AnEffectOfAnUnknownLocalFunctionIsNotProvenAbsent(string member)
    {
        await AssertNotProvenAsync(member);
    }

    [TestCase("int y = 0; var t = Core(k); return y; async Task Core(int a) { await Task.Delay(a); k = a; b = null; }")]
    [TestCase("int x = 0; int before = x; var t = Core(k); return before; async Task Core(int a) { x = 1; await Task.Delay(a); }")]
    [TestCase("if (b == null) return 0; var t = Core(k); return b == null ? 1 : 0; async Task Core(int a) { b.F = a; await Task.Delay(a); k = a; }")]
    [TestCase("Box x = null; var t = Core(k); t.Wait(); x = null; return x == null ? 0 : 1; async Task Core(int a) { await Task.Delay(a); x = b; }")]
    [TestCase("int y = 0; try { var t = Core(); t.Wait(); } catch (Exception) { return y; } return y; async Task Core() { await Task.Yield(); b = null; }")]
    [TestCase("int y = 0; Fire(); return y; async void Fire() { await Task.Yield(); b = null; }")]
    [TestCase("string s = null; int y = 0; Set(); return y; void Set() { dynamic d = k; d.ToString(); s = \"x\"; }")]
    [TestCase("int y = 0; foreach (var i in Items()) { } return y; IEnumerable<int> Items() { b = null; yield return 1; }")]
    [TestCase("int x = 0; Set(); return x; void Set() { x = 0; }")]
    [TestCase("nint x = 0; void Inc() { x++; } Inc(); return 0;")]
    public async Task AValueThatNoNestedFunctionChangesIsProven(string body)
    {
        await AssertProvenAsync(Zero + body + " }");
    }

    [TestCase(
        "public static Task<int> M(int k, int n) { Contract.Requires(n > 0); Contract.Ensures(n > 0); if (k < 0) throw new ArgumentOutOfRangeException(nameof(k)); return Core(k); async Task<int> Core(int a) { var sum = 0; while (a > 0) { a--; await Task.Delay(a); sum += a; k = a; } return sum; } }"
    )]
    [TestCase(
        Awaiting
            + "Node last = null; await Walk(new Node()); return Pos(1); async Task Walk(Node x) { last = x; await Task.Yield(); foreach (var c in x.Children) { await Walk(c); } } }"
    )]
    [TestCase(Awaiting + "int x = 1; await Core(); x = 1; return Pos(x); async Task Core() { await Task.Yield(); x = 0; } }")]
    [TestCase(
        Awaiting + "try { return await Core() + Pos(1); } catch (Exception) { return 1; } async Task<int> Core() { await Task.Yield(); k = 0; return 2; } }"
    )]
    public async Task ClaimsAroundAnAsyncLocalFunctionAreProven(string member)
    {
        await AssertProvenAsync(member);
    }

    [Test]
    public async Task ANativeIntLocalWrittenByALocalFunctionLowersWithoutProvingItsValue()
    {
        await AssertNotProvenAsync(Zero + "nint x = 0; void Inc() { x++; } Inc(); return (int)x; }");
    }

    private static async Task AssertProvenAsync(string member)
    {
        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task AssertNotProvenAsync(string member)
    {
        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
        Assert.That(result.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody));
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        using var project = await ShadowTestProject.CreateAsync(Types + "\npublic sealed class C { " + member + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static claim => claim.CallableId.Contains("C.M", StringComparison.Ordinal));
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
