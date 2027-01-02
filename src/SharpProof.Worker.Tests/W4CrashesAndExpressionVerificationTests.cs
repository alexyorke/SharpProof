using System;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class W4CrashesAndExpressionVerificationTests
{
    private const string SupportingTypes = """
        using System;
        using System.Collections.Generic;
        using SharpProof.Attributes;

        public interface IFilterDefinition<T> { }
        public sealed class FilterContext<T> { public IFilterDefinition<T>? FilterDefinition { get; set; } }
        public sealed class DataGrid<T> { public List<IFilterDefinition<T>> FilterDefinitions { get; } = new(); }
        public sealed class Column<T> { public FilterContext<T> FilterContext { get; } = new(); }
        public sealed class HeaderCell<T>
        {
            public DataGrid<T> DataGrid { get; set; } = new();
            public Column<T> Column { get; set; } = new();
            public void ApplyFilter()
            {
                if (Column.FilterContext.FilterDefinition is { } def)
                { DataGrid.FilterDefinitions.Add(def); }
            }
        }
        public sealed class TreeRowContext<T> { public int Tag; }
        public sealed class TreeViewItem<T>
        {
            public TreeRowContext<T>? CurrentItemContext { get; set; }
            public TreeView<T>? TreeView { get; set; }
            public int OnItemClicked() => TreeView != null ? TreeView.OnItemClick(this) : 0;
        }
        public sealed class TreeView<T>
        {
            public int OnItemClick(TreeViewItem<T> clickedItem) =>
                clickedItem.CurrentItemContext is { } clickedRow ? clickedRow.Tag : -1;
        }
        public sealed record SealedRec(int A, string B);
        public sealed record SealedWithReq(int A)
        {
            private SealedWithReq(SealedWithReq other)
            {
                Contract.Requires(other.A > 0);
                A = other.A;
            }
        }
        public readonly struct Thickness
        {
            public readonly int V;
            public Thickness(int v) { V = v; }
            public static implicit operator Thickness(int v) => new(v);
        }
        public class BaseItem { }
        public sealed class ActionTarget { public static void StaticRun() { } }
        """;

    [TestCase(
        "[DoesNotThrow] public static int M<T>(TreeViewItem<T> item) { Contract.Requires(item != null); return item.OnItemClicked(); }"
    )]
    [TestCase("public static void M<T>(HeaderCell<T> cell) { Contract.Requires(cell != null); cell.ApplyFilter(); }", true)]
    [TestCase("[EnforcePure] [DoesNotThrow] [ZeroAllocations] public static bool M(Guid? g) => g == null || g != null;")]
    [TestCase("[EnforcePure] [DoesNotThrow] [ZeroAllocations] public static bool M(DateTime? d) => d != null;")]
    [TestCase("[EnforcePure] [DoesNotThrow] [ZeroAllocations] public static double? M(double? a, double? b) => -a + b;")]
    [TestCase("[EnforcePure] [DoesNotThrow] [ZeroAllocations] public static bool M(decimal? a) => a > 0;")]
    [TestCase("[EnforcePure] [DoesNotThrow] [ZeroAllocations] public static DateTime? M(bool c, DateTime d) => c ? d : null;")]
    [TestCase("[EnforcePure] [DoesNotThrow] [ZeroAllocations] public static int? M(DayOfWeek d) => (int?)d;")]
    [TestCase("[EnforcePure] [DoesNotThrow] [ZeroAllocations] public static DateTime? M(object o) => o as DateTime?;")]
    [TestCase(
        "public static int M(int? x) { Contract.Ensures(x.HasValue ? Contract.Result<int>() == x.Value : Contract.Result<int>() == -1); if (x is not { } v) return -1; return v; }"
    )]
    [TestCase("public static int M(DayOfWeek d) { Contract.Ensures(Contract.Result<int>() == (int)d); int? n = (int?)d; return n ?? -1; }")]
    [TestCase("[DoesNotThrow] public static int M(object o) { var a = o as int[]; return a != null ? a.Length : 0; }")]
    [TestCase("[DoesNotThrow] public static int M() { object o = new int[2]; var a = (int[])o; return a.Length; }")]
    [TestCase(
        "[DoesNotThrow] public static int M() { object o = new Action(ActionTarget.StaticRun); var a = (Action)o; return a != null ? 1 : 0; }"
    )]
    [TestCase("public static bool M() { Contract.Ensures(Contract.Result<bool>()); object o = true; return o is true; }")]
    [TestCase("public static bool M() { Contract.Ensures(!Contract.Result<bool>()); object o = \"abc\"; return o is \"def\"; }")]
    [TestCase("public static bool M() { Contract.Ensures(!Contract.Result<bool>()); object o = new object(); return o is \"abc\"; }")]
    [TestCase("[EnforcePure] [DoesNotThrow] [ZeroAllocations] public static bool M(object o) => o is true or false || o is \"x\";")]
    [TestCase("[EnforcePure] [DoesNotThrow] public static object M(Guid g) => (object)g;")]
    [TestCase("[EnforcePure] [DoesNotThrow] [ZeroAllocations] public static bool M<T>(object o) where T : struct => o is T;")]
    [TestCase("public static bool M<T>() { Contract.Ensures(!Contract.Result<bool>()); object? o = null; return o is T; }")]
    [TestCase(
        "public static bool M<T>() where T : struct { Contract.Ensures(!Contract.Result<bool>()); object? o = null; return o is T or string; }"
    )]
    [TestCase(
        "public static bool M<T>() where T : struct { Contract.Ensures(Contract.Result<bool>()); object? o = null; return o is not (T or string); }"
    )]
    [TestCase(
        "public static bool M<T>() where T : struct { Contract.Ensures(Contract.Result<bool>()); object o = new BaseItem(); return o is T or BaseItem; }"
    )]
    [TestCase("[DoesNotThrow] public static bool M<T>(T value) => value is int or string;")]
    [TestCase("[EnforcePure] [DoesNotThrow] [ZeroAllocations] public static T? M<T>(BaseItem b) where T : BaseItem => b as T;")]
    [TestCase("[DoesNotThrow] public static int M<T>(T value) => value is string s ? s.Length : 0;")]
    [TestCase("[DoesNotThrow] public static int M<T>(T value) => value is int[] a ? a.Length : 0;")]
    [TestCase("[DoesNotThrow] public static object M<T>(T value) => value is object o and not string ? o : null;")]
    [TestCase("[DoesNotThrow] public static object M<T>(T value) => value is object o and not System.Array ? o : null;")]
    [TestCase(
        "[EnforcePure] [DoesNotThrow] [ZeroAllocations] public static int M() { Contract.Ensures(Contract.Result<int>() == 4); return sizeof(int); }"
    )]
    [TestCase("[EnforcePure] [DoesNotThrow] [ZeroAllocations] public static ReadOnlySpan<byte> M() => \"OpusHead\"u8;")]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 43); return \"PRODUCT_DEFINITION_WITH_ASSOCIATED_DOCUMENTS\"u8.Length - 1; }"
    )]
    [TestCase("[DoesNotThrow] public static int M(int i) { Contract.Requires(i >= 0 && i < 4); return \"a\\0é\"u8[i]; }")]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 195); return \"a\\0é\"u8[2]; }")]
    [TestCase("[EnforcePure] [DoesNotThrow] [ZeroAllocations] public static Range M(Index a, Index b) => a..b;")]
    [TestCase("[EnforcePure] [DoesNotThrow] [ZeroAllocations] public static Index M(int n) { Contract.Requires(n >= 0); return ^n; }")]
    [TestCase("[DoesNotThrow] public static int M(int[] a) { Contract.Requires(a != null && a.Length >= 4); return a[0..4].Length; }")]
    [TestCase(
        "[DoesNotThrow] public static int M(byte[][][] batches) { Contract.Requires(batches != null && batches.Length >= 2); return batches[1..^1].Length; }"
    )]
    [TestCase("[DoesNotThrow] public static int M() { Thickness t = 5; return t.V; }")]
    public async Task ValidClaimsAreProven(string member, bool justComplete = false)
    {
        ArgumentNullException.ThrowIfNull(member);

        var claim = await RunAsync(member);
        if (!justComplete)
        {
            Assert.That(claim!.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
        }
    }

    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 8); return sizeof(int); }")]
    [TestCase("[DoesNotThrow] public static int M() => \"é\"u8[2];")]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 1); return \"é\"u8.Length; }")]
    [TestCase("public static bool M() { Contract.Ensures(Contract.Result<bool>()); object o = false; return o is true; }")]
    [TestCase("public static bool M() { Contract.Ensures(Contract.Result<bool>()); object o = (byte)0; return o is 0; }")]
    [TestCase("[DoesNotThrow] public static int M(object o) => ((int[])o).Length;")]
    [TestCase("[DoesNotThrow] public static int M() { object o = new object(); return ((int[])o).Length; }")]
    [TestCase("[DoesNotThrow] public static int M() { object o = new object(); var a = (Action)o; return a != null ? 1 : 0; }")]
    [TestCase("[DoesNotThrow] public static Index M(int n) => ^n;")]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() != 5); Thickness t = 5; return t.V; }")]
    [TestCase("[DoesNotThrow] public static int M(int[] a) { Contract.Requires(a != null && a.Length == 2); return a[0..5].Length; }")]
    [TestCase(
        "[DoesNotThrow] public static int M(byte[][][] batches) { Contract.Requires(batches != null && batches.Length == 1); return batches[1..^1].Length; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 2); DayOfWeek? d = DayOfWeek.Monday; return (int?)d ?? 0; }"
    )]
    public async Task InvalidClaimsAreRefuted(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var claim = await RunAsync(member);

        Assert.That(claim!.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), claim.Reason.ToString());
    }

    [TestCase("[EnforcePure] public static T M<T>() where T : new() => new T();")]
    [TestCase("[DoesNotThrow] public static T M<T>() where T : new() => new T();")]
    [TestCase("[ZeroAllocations] public static T M<T>() where T : new() => new T();")]
    [TestCase("[ZeroAllocations] public static object M(Guid g) => (object)g;")]
    [TestCase("[ZeroAllocations] public static int M<T>(T value) => value is string s ? s.Length : 0;")]
    [TestCase("[DoesNotThrow] public static int M<T>(T value) => value is IDisposable d ? 1 : 0;")]
    [TestCase(
        "[DoesNotThrow] public static System.Collections.IEnumerable M<T>(T value) => value is System.Collections.IEnumerable e and not string ? e : null;"
    )]
    [TestCase("[ZeroAllocations] public static object M<T>(T value) => value is object o and not string ? o : null;")]
    [TestCase("[ZeroAllocations] public static object M<T>(T value) => value is object o and not System.Array ? o : null;")]
    [TestCase("[DoesNotThrow] public static int M<T>(T value) => value is IDisposable d and not null ? 1 : 0;")]
    [TestCase("[ZeroAllocations] public static bool M<T>(T value) => value is int or string;")]
    [TestCase("[DoesNotThrow] public static bool M<T>(T value) => value is IDisposable or int;")]
    [TestCase("[DoesNotThrow] public static bool M<T>(object value) => value is T or string;")]
    [TestCase(
        "public static bool M<T>(object value) where T : struct { Contract.Requires(value != null); Contract.Ensures(Contract.Result<bool>()); return value is not null and T; }"
    )]
    [TestCase("[DoesNotThrow] public static decimal? M(decimal? a, decimal? b) => a + b;")]
    [TestCase("[DoesNotThrow] public static DateTime M(DateTime? d) => (DateTime)d;")]
    [TestCase("[DoesNotThrow] public static Action M(object o) => (Action)o;")]
    [TestCase("[ZeroAllocations] public static int[] M(int[] a) { Contract.Requires(a != null && a.Length >= 4); return a[0..4]; }")]
    [TestCase(
        "[ZeroAllocations] public static int M(byte[][][] batches) { Contract.Requires(batches != null && batches.Length == 3); return batches[1..^1].Length; }"
    )]
    [TestCase("[ZeroAllocations] public static SealedRec M(SealedRec r) { Contract.Requires(r != null); return r with { A = 1 }; }")]
    [TestCase("[DoesNotThrow] public static SealedRec M(SealedRec r) => r with { A = 1 };")]
    [TestCase("[DoesNotThrow] public static SealedWithReq M(SealedWithReq r) { Contract.Requires(r != null); return r with { A = 1 }; }")]
    [TestCase("public static bool M(Guid? g) { Contract.Ensures(Contract.Result<bool>()); return g == null; }")]
    [TestCase(
        "public static bool M(object o) { Contract.Requires(o != null); Contract.Ensures(Contract.Result<bool>()); return o is true; }"
    )]
    public async Task UnmodeledOrAmbiguousClaimsStayUnknown(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var claim = await RunAsync(member);

        Assert.That(claim!.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), claim.Reason.ToString());
    }

    private static async Task<WorkerClaimResult?> RunAsync(string member)
    {
        using var project = await ShadowTestProject.CreateAsync(SupportingTypes + "\npublic static class C { " + member + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(
            response.RunStatus,
            Is.EqualTo(WorkerRunStatus.Complete),
            response.FailureReason + " " + string.Join("; ", response.Errors.Select(static error => error.Code + ": " + error.Message))
        );
        var claim = response.Manifest.Claims.FirstOrDefault(static item =>
            item.CallableId.Contains("C.M", StringComparison.Ordinal)
            && item.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        return claim == null ? null : response.ClaimResults.Single(item => item.ClaimId == claim.ClaimId);
    }
}
