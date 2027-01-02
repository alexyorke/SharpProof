using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// An update stores to the receiver that was evaluated before its right-hand side, whatever computes the next value.
[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class PlaceUpdateTests
{
    private const string Types = """
        #nullable disable
        using System;
        using SharpProof.Attributes;
        public readonly struct Money
        {
            public readonly int Cents;
            public Money(int cents) { Cents = cents; }
            public static Money operator +(Money a, Money b) => new Money(unchecked(a.Cents + b.Cents));
        }
        public struct Line { public Money Price; public int Count; }
        public sealed class Account
        {
            public Money Balance;
            public int? Limit;
            public int Version;
            public string Note;
            public Line Line;
            public Account Parent;
            public DateTime Due;
            public Money Auto { get; set; }
            public static Money Total;
            public static int? Hits;
            public static int Runs;
            public static TimeSpan Elapsed;
            public static Action Handler;
            public Action Changed;
            public Node Node;
            public Noisy Noisy;
            private double _rate;
            public double Rate { get { return _rate; } set { if (value > 1) throw new ArgumentException(); Runs++; _rate = value; } }
        }
        public sealed class Node
        {
            public int Value;
            public static Node operator +(Node a, int b) { return new Node { Value = b }; }
        }
        public struct Noisy
        {
            public int Value;
            public static Noisy operator +(Noisy a, int b) { Account.Runs = Account.Runs + 1; a.Value = checked(a.Value + b); return a; }
            public static Noisy operator -(Noisy a, Account b) { b.Noisy = new Noisy { Value = 5 }; b.Version = 9; return a; }
        }
        public static class Late
        {
            public static Money Total;
            static Late() { if (Environment.TickCount > 0) throw new InvalidOperationException(); }
        }
        public static class Change
        {
            public static int Version(Account a) { a.Version = 5; return 1; }
            public static Money Balance(Account a) { a.Balance = new Money(5); return new Money(1); }
        }

        """;

    private const string Two = "Contract.Requires(a != null); Contract.Requires(b != null); ";
    private const string Holds = "Contract.Ensures(Contract.Result<bool>()); ";

    [TestCase("public static bool M(Account a, Money m) { Contract.Requires(a != null); " + Holds
        + "int old = a.Balance.Cents; a.Balance += m; return a.Balance.Cents == unchecked(old + m.Cents); }")]
    [TestCase("public static bool M(Account a, Money m) { Contract.Requires(a != null); " + Holds
        + "int old = a.Auto.Cents; a.Auto += m; return a.Auto.Cents == unchecked(old + m.Cents); }")]
    [TestCase("public static bool M(Account a, Account b, Money m) { " + Two + "Contract.Requires(a != b); " + Holds
        + "int old = b.Balance.Cents; a.Balance += m; return b.Balance.Cents == old; }")]
    [TestCase("public static bool M(Account a, Money m) { Contract.Requires(a != null); " + Holds
        + "a.Version = 3; a.Balance += m; return a.Version == 3; }")]
    [TestCase("public static bool M(Account a) { Contract.Requires(a != null); " + Holds
        + "int? none = null; return (a.Limit += none) == null; }")]
    [TestCase("[DoesNotThrow] public static void M(Account a, int n) { Contract.Requires(a != null); a.Limit += n; }")]
    [TestCase("public static int M(int x, bool c) { Contract.Ensures(Contract.Result<int>() == (c ? 6 : 1)); int v = 1; ref int r = ref v; r += c ? (v = 5) : 0; return v; }")]
    [TestCase("public static int M(int[] x, bool c) { Contract.Requires(x != null && x.Length > 0); Contract.Ensures(Contract.Result<int>() == (c ? 6 : 1)); "
        + "x[0] = 1; ref int r = ref x[0]; r += c ? (x[0] = 5) : 0; return x[0]; }")]
    [TestCase("public static int M(Account a, bool c) { Contract.Requires(a != null); Contract.Ensures(Contract.Result<int>() == (c ? 6 : 1)); "
        + "a.Version = 1; ref int r = ref a.Version; r += c ? (a.Version = 5) : 0; return a.Version; }")]
    [TestCase("public static bool M(Account a, Money m) { Contract.Requires(a != null); " + Holds
        + "a.Line.Count = 2; a.Line.Price = default; a.Line.Price += m; return a.Line.Count == 2 && a.Line.Price.Cents == m.Cents; }")]
    [TestCase("public static bool M(Account a, Account b, bool c) { " + Two + "Contract.Requires(a != b); " + Holds
        + "b.Version = 1; a.Note += c ? \"x\" : \"y\"; return b.Version == 1; }")]
    [TestCase("[DoesNotThrow] public static void M(Account a, Money m) { Contract.Requires(a != null); a.Balance += m; }")]
    [TestCase("[DoesNotThrow] public static void M(Money m) { Account.Total += m; }")]
    [TestCase("public static bool M(Account a) { Contract.Requires(a != null); " + Holds
        + "a.Version = 1; a.Version += Change.Version(a); return a.Version == 2; }")]
    [TestCase("public static bool M(Account a) { Contract.Requires(a != null); " + Holds
        + "a.Balance = new Money(1); a.Balance += Change.Balance(a); return a.Balance.Cents == 2; }")]
    [TestCase("public static bool M(Account a) { Contract.Requires(a != null); " + Holds
        + "a.Noisy = default; a.Noisy -= a; return a.Noisy.Value == 0 && a.Version == 9; }")]
    [TestCase("public static bool M(Account a, Account b) { " + Two + "Contract.Requires(a != b); " + Holds
        + "a.Version = 1; b.Version = 1; Account c = a; a.Version += (a = b).Version; return c.Version == 2 && b.Version == 1; }")]
    [TestCase("[DoesNotThrow] public static void M(int n) { Account.Hits += n; }")]
    public async Task AValidUpdateIsProven(string member)
    {
        Assert.That(await OutcomeAsync(member), Is.EqualTo(WorkerClaimOutcome.Proven));
    }

    [TestCase("public static bool M(Account a, Money m) { Contract.Requires(a != null); " + Holds
        + "int old = a.Balance.Cents; a.Balance += m; return a.Balance.Cents == old; }")]
    [TestCase("public static bool M(Account a, Account b, Money m) { " + Two + Holds
        + "int old = b.Balance.Cents; a.Balance += m; return b.Balance.Cents == old; }")]
    [TestCase("public static bool M(Account a, Account b, Money m) { " + Two + Holds
        + "int old = b.Auto.Cents; a.Auto += m; return b.Auto.Cents == old; }")]
    [TestCase("public static bool M(Account a, Account b) { " + Two + Holds
        + "a.Limit = 1; b.Limit = 1; a.Limit += 3; return b.Limit == 1; }")]
    [TestCase("public static bool M(Account a) { Contract.Requires(a != null); " + Holds
        + "a.Limit = 1; a.Limit += (a.Limit = 5).Value; return a.Limit == 10; }")]
    [TestCase("public static bool M(Account a, Account b) { " + Two + "Contract.Requires(a != b); " + Holds
        + "a.Balance = default; b.Balance = default; var c = a; a.Balance += (a = b).Balance + new Money(1); return c.Balance.Cents == 0; }")]
    [TestCase("public static bool M(Account a, bool c) { Contract.Requires(a != null); " + Holds
        + "a.Limit = 1; a.Limit += c ? (a.Limit = 5).Value : 0; return !c || a.Limit == 10; }")]
    [TestCase("public static bool M(Account a, Account b, Money m) { " + Two + Holds
        + "a.Line.Price = default; b.Line.Price = default; a.Line.Price += m; return b.Line.Price.Cents == 0; }")]
    [TestCase("public static bool M(Account a, Money m) { Contract.Requires(a != null && a.Parent != null); " + Holds
        + "a.Parent.Balance = default; ref Money r = ref a.Parent.Balance; r += m; return a.Parent.Balance.Cents == 0; }")]
    [TestCase("public static bool M(Account a) { Contract.Requires(a != null && a.Parent != null); " + Holds
        + "a.Parent.Limit = 1; ref int? r = ref a.Parent.Limit; r += 2; return a.Parent.Limit == 1; }")]
    [TestCase("public static bool M(Account a, bool c) { Contract.Requires(a != null && a.Parent != null); " + Holds
        + "a.Parent.Version = 1; ref int r = ref a.Parent.Version; r += c ? (a.Parent.Version = 5) : 0; return !c || a.Parent.Version == 10; }")]
    [TestCase("public static int M(int x, bool c) { Contract.Ensures(Contract.Result<int>() == (c ? 10 : 1)); int v = 1; ref int r = ref v; r += c ? (v = 5) : 0; return v; }")]
    [TestCase("public static int M(int[] x, bool c) { Contract.Requires(x != null && x.Length > 0); Contract.Ensures(Contract.Result<int>() == (c ? 10 : 1)); "
        + "x[0] = 1; ref int r = ref x[0]; r += c ? (x[0] = 5) : 0; return x[0]; }")]
    [TestCase("public static int M(Account a, bool c) { Contract.Requires(a != null); Contract.Ensures(Contract.Result<int>() == (c ? 10 : 1)); "
        + "a.Version = 1; ref int r = ref a.Version; r += c ? (a.Version = 5) : 0; return a.Version; }")]
    [TestCase("public static bool M(Money m) { " + Holds
        + "int old = Account.Total.Cents; Account.Total += m; return Account.Total.Cents == old; }")]
    [TestCase("public static bool M(Account a, TimeSpan t) { Contract.Requires(a != null); " + Holds
        + "DateTime old = a.Due; a.Due += t; return a.Due == old; }")]
    [TestCase("public static bool M(Account a) { Contract.Requires(a != null); " + Holds
        + "a.Version = 1; a.Version += Change.Version(a); return a.Version == 6; }")]
    [TestCase("public static bool M(Account a) { Contract.Requires(a != null); " + Holds
        + "a.Balance = new Money(1); a.Balance += Change.Balance(a); return a.Balance.Cents == 6; }")]
    [TestCase("public static bool M(Account a, Account b) { " + Two + Holds
        + "a.Balance = new Money(1); a.Balance += Change.Balance(b); return a.Balance.Cents == 6 || a != b; }")]
    [TestCase("public static bool M(Account a, Account b) { " + Two + "Contract.Requires(a != b); " + Holds
        + "a.Version = 1; b.Version = 1; Account c = a; a.Version += (a = b).Version; return c.Version == 1; }")]
    [TestCase("public static bool M(Account a) { Contract.Requires(a != null); " + Holds
        + "int old = Account.Runs; a.Noisy += 1; return Account.Runs == old; }")]
    [TestCase("public static bool M(Account a) { Contract.Requires(a != null); " + Holds
        + "a.Version = 1; a.Noisy -= a; return a.Version == 1; }")]
    [TestCase("public static bool M(Account a) { Contract.Requires(a != null); " + Holds
        + "a.Noisy = default; a.Noisy -= a; return a.Noisy.Value == 5; }")]
    [TestCase("public static bool M(Account a, Account b) { " + Two + Holds
        + "b.Noisy = default; a.Noisy -= b; return b.Noisy.Value == 0; }")]
    [TestCase("public static bool M(Account a, int n) { Contract.Requires(a != null); " + Holds
        + "a.Balance = default; for (int i = 0; i < n; i++) { a.Balance += new Money(1); } return a.Balance.Cents == 0; }")]
    [TestCase("public static bool M(Account a, int n) { Contract.Requires(a != null); " + Holds
        + "a.Node = new Node(); Node old = a.Node; a.Node += n; return a.Node == old; }")]
    [TestCase("public static bool M(Account a, double d) { Contract.Requires(a != null); " + Holds
        + "int old = Account.Runs; a.Rate += d; return Account.Runs == old; }")]
    [TestCase("public static bool M(Account a, int n) { Contract.Requires(a != null); " + Holds
        + "a.Noisy = default; try { a.Noisy += n; } catch (OverflowException) { } return a.Noisy.Value == 0; }")]
    [TestCase("[DoesNotThrow] public static void M(Account a, double d) { Contract.Requires(a != null); a.Rate += d; }")]
    [TestCase("[DoesNotThrow] public static void M(Account a, int n) { Contract.Requires(a != null); a.Noisy += n; }")]
    [TestCase("[DoesNotThrow] public static void M(Money m) { Late.Total += m; }")]
    [TestCase("[ZeroAllocations] public static void M(Account a, int n) { Contract.Requires(a != null); a.Node += n; }")]
    [TestCase("[ZeroAllocations] public static void M(Account a, string s, bool c) { Contract.Requires(a != null); a.Note += c ? s : \"y\"; }")]
    [TestCase("[ZeroAllocations] public static void M(Action h) { Account.Handler += h; }")]
    [TestCase("[DoesNotThrow] public static void M(Action h) { Account.Handler += h; }")]
    [TestCase("public static bool M(Action h) { " + Holds + "Action old = Account.Handler; Account.Handler += h; return Account.Handler == old; }")]
    [TestCase("public static bool M(Action h) { " + Holds + "Account.Handler = null; Account.Handler += h; return Account.Handler == null; }")]
    [TestCase("[ZeroAllocations] public static void M(Account a, Action h, bool c) { Contract.Requires(a != null); a.Changed += c ? h : null; }")]
    [TestCase("[DoesNotThrow] public static void M(Account a, Money m) { a.Balance += m; }")]
    [TestCase("[DoesNotThrow] public static void M(Account a, TimeSpan t) { Contract.Requires(a != null); a.Due += t; }")]
    [TestCase("[DoesNotThrow] public static void M(Account a) { Contract.Requires(a != null); checked { a.Limit += 1; } }")]
    [TestCase("[DoesNotThrow] public static void M(TimeSpan t) { Account.Elapsed += t; }")]
    public async Task AFalseClaimAboutAnUpdateIsNotProven(string member)
    {
        Assert.That(await OutcomeAsync(member), Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    [TestCase("[EnforcePure] public static void M(Account a, Money m) { Contract.Requires(a != null); a.Balance += m; }")]
    [TestCase("[EnforcePure] public static void M(Money m) { Account.Total += m; }")]
    [TestCase("[EnforcePure] public static void M(int n) { Account.Hits += n; }")]
    public async Task AnUpdateIsNotPure(string member)
    {
        Assert.That(await OutcomeAsync(member), Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    private static async Task<WorkerClaimOutcome> OutcomeAsync(string member)
    {
        using var project = await ShadowTestProject.CreateAsync(Types + "public static class C { " + member + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal)
            && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        var result = response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
        TestContext.Out.WriteLine(result.Outcome + " " + result.Reason);
        return result.Outcome;
    }
}
