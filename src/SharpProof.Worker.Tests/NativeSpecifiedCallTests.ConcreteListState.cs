using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

internal sealed partial class NativeSpecifiedCallTests
{
    [TestCase("Contract.Requires(data != null); var before = data.Count; return data.Count - before;", 0)]
    [TestCase("Contract.Requires(data != null && data.Count > 0); data[0] = 17; return data[0];", 17)]
    [TestCase("Contract.Requires(data != null && data.Count > 0 && data[0] == 23); return data[0];", 23)]
    [TestCase("Contract.Requires(data != null && data.Count < 100); var before = data.Count; data.Add(17); return data.Count - before;", 1)]
    [TestCase("Contract.Requires(data != null); var index = data.Count; data.Add(29); return data[index];", 29)]
    [TestCase("Contract.Requires(data != null && data.Count > 0); var before = data.Count; data[0] = 17; return data.Count - before;", 0)]
    [TestCase("Contract.Requires(data != null && data.Count > 0); var alias = data; alias[0] = 31; return data[0];", 31)]
    [TestCase("Contract.Requires(data != null && data.Count == 23); return data.Count;", 23)]
    public async Task ConcreteListParametersShareCountAndContents(string body, int expected)
    {
        await CheckInterfaceArrayContractAsync(
            "System.Collections.Generic.List<int> data",
            "Contract.Ensures(Contract.Result<int>() == " + expected + "); " + body,
            WorkerClaimOutcome.Proven
        );
    }

    [TestCase(
        "System.Collections.Generic.List<int>",
        "Contract.Requires(data != null && data.Count == 1 && data[0] == 23); return data[0];",
        "24",
        WorkerClaimOutcome.Refuted
    )]
    [TestCase(
        "System.Collections.Generic.List<int>",
        "Contract.Requires(data != null && data.Count == 1); data[0] = 17; return data[0];",
        "18",
        WorkerClaimOutcome.Refuted
    )]
    [TestCase(
        "System.Collections.Generic.List<object>",
        "Contract.Requires(data != null && data.Count == 1 && data[0] == null); return data[0] == null ? 1 : 0;",
        "1",
        WorkerClaimOutcome.Proven
    )]
    [TestCase(
        "System.Collections.Generic.List<bool>",
        "Contract.Requires(data != null && data.Count == 1 && data[0]); return data[0] ? 1 : 0;",
        "1",
        WorkerClaimOutcome.Proven
    )]
    [TestCase(
        "System.Collections.Generic.IList<int>",
        "Contract.Requires(data != null); data[0] = 17; return data[0];",
        "17",
        WorkerClaimOutcome.Unknown
    )]
    public async Task ConcreteListEntryClaimsPreserveDomainsAndRejectWrongClaims(
        string type,
        string body,
        string expected,
        WorkerClaimOutcome outcome
    )
    {
        await CheckInterfaceArrayContractAsync(type + " data", "Contract.Ensures(Contract.Result<int>() == " + expected + "); " + body, outcome);
    }

    [Test]
    public async Task FromEndListUpdatesPreserveTheSelectedSlot()
    {
        const string parameters = "System.Collections.Generic.List<int> data, int n";
        const string requires = "Contract.Requires(data != null && data.Count == 2 && n == 2 && data[0] == 17); ";
        await CheckInterfaceArrayContractAsync(
            parameters,
            requires + "Contract.Ensures(Contract.Result<int>() == 18); data[^n]++; return data[^n];",
            WorkerClaimOutcome.Proven
        );
        await CheckInterfaceArrayContractAsync(
            parameters,
            requires + "Contract.Ensures(Contract.Result<int>() == 17); data[^n]++; return data[0];",
            WorkerClaimOutcome.Refuted
        );
    }

    [Test]
    public async Task ConcreteListSourceHelpersShareCallerState()
    {
        await CheckInterfaceArrayContractAsync(
            "",
            "Contract.Ensures(Contract.Result<int>() == 240); var data = new System.Collections.Generic.List<int>() { 17 }; return Use(data);",
            WorkerClaimOutcome.Proven,
            members: "private static int Use(System.Collections.Generic.List<int> data) { data.Add(23); return data.Count * 100 + data[0] + data[1]; }"
        );
    }

    [TestCase("var values = new System.Collections.Generic.List<int>(0); return values.Count;", 0)]
    [TestCase("var values = new System.Collections.Generic.List<int>(4); values.Add(17); return values[0];", 17)]
    [TestCase("int n = 3; System.Collections.Generic.IList<int> view = new System.Collections.Generic.List<int>(capacity: n++); view.Add(n); return 10 * view[0] + n;", 44)]
    public async Task ListCapacityConstructionPreservesEmptyStateAndArgumentOrder(string body, int expected)
    {
        await CheckInterfaceArrayContractAsync(
            "",
            "Contract.Ensures(Contract.Result<int>() == " + expected + "); " + body,
            WorkerClaimOutcome.Proven
        );
    }

    [TestCase(37, WorkerClaimOutcome.Proven)]
    [TestCase(17, WorkerClaimOutcome.Unknown)]
    public async Task ListCapacityAliasesObserveLaterStores(int expected, WorkerClaimOutcome outcome)
    {
        await CheckInterfaceArrayContractAsync(
            "int capacity",
            "Contract.Requires(capacity >= 0 && capacity < 100); Contract.Ensures(Contract.Result<int>() == " + expected + "); "
                + "var data = new System.Collections.Generic.List<int>(capacity); System.Collections.Generic.IList<int> alias = data; "
                + "alias.Add(17); data[0] = 37; return alias[0];",
            outcome
        );
    }

    [TestCase(-1)]
    [TestCase(int.MinValue)]
    public async Task NegativeListCapacityCannotReturnNormally(int capacity)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = new List<int>(capacity));
        await CheckInterfaceArrayContractAsync(
            "",
            "Contract.Ensures(Contract.Result<int>() == 0); var data = new System.Collections.Generic.List<int>(" + capacity + "); return 1;",
            WorkerClaimOutcome.Proven
        );
    }

    [Test]
    public async Task ListCapacityConstructionRetainsFailureAndAllocationEffects()
    {
        await CheckInterfaceArrayEffectsAsync(
            "[DoesNotThrow, ZeroAllocations, EnforcePure]",
            "int capacity",
            "return new System.Collections.Generic.List<int>(capacity).Count;",
            false,
            false,
            false
        );
    }

    [Test]
    public async Task LocalAssignmentReceiverRetainsFreshListCount()
    {
        await CheckInterfaceArrayContractAsync(
            "",
            "Contract.Ensures(Contract.Result<int>() == 0); System.Collections.Generic.IList<int> alias = null; return (alias = new System.Collections.Generic.List<int>()).Count;",
            WorkerClaimOutcome.Proven
        );
    }

    [TestCase("sbyte", "sbyte.MinValue")]
    [TestCase("byte", "byte.MaxValue")]
    [TestCase("short", "short.MinValue")]
    [TestCase("ushort", "ushort.MaxValue")]
    [TestCase("char", "char.MaxValue")]
    [TestCase("int", "int.MinValue")]
    [TestCase("uint", "uint.MaxValue")]
    [TestCase("long", "long.MinValue")]
    [TestCase("ulong", "ulong.MaxValue")]
    public async Task ConcreteListEntryContentsKeepScalarBits(string type, string extreme)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(extreme);

        await CheckInterfaceArrayContractAsync(
            "System.Collections.Generic.List<" + type + "> data",
            "Contract.Requires(data != null && data.Count == 1 && data[0] == "
                + extreme
                + "); Contract.Ensures(Contract.Result<int>() == 1); return data[0] == "
                + extreme
                + " ? 1 : 0;",
            WorkerClaimOutcome.Proven
        );
    }

    [Test]
    public async Task ConcreteListEntrySnapshotsSurviveLaterStores()
    {
        await CheckInterfaceArrayContractAsync(
            "System.Collections.Generic.List<int> data",
            "Contract.Requires(data != null && data.Count == 1 && data[0] == 23); Contract.Ensures(Contract.Result<int>() == Contract.Old(data[0])); data[0] = 31; return 23;",
            WorkerClaimOutcome.Proven
        );
        await CheckInterfaceArrayContractAsync(
            "System.Collections.Generic.List<int> data",
            "Contract.Requires(data != null && data.Count == 1); Contract.Ensures(data.Count == Contract.Old(data.Count)); data[0] = 31; return 0;",
            WorkerClaimOutcome.Proven
        );
    }

    [Test]
    public async Task ConcreteListUnknownMutationDiscardsEntryCells()
    {
        await CheckInterfaceArrayContractAsync(
            "System.Collections.Generic.List<int> data",
            "Contract.Requires(data != null && data.Count == 1 && data[0] == 23); Contract.Ensures(Contract.Result<int>() == 23); data.Reverse(); return data[0];",
            WorkerClaimOutcome.Unknown
        );
    }

    [TestCase(
        "var data = new System.Collections.Generic.List<int>(); data.Add(17); System.Collections.Generic.IReadOnlyList<int> view = data; "
            + "System.Collections.Generic.IReadOnlyCollection<int> countView = data; return countView.Count * 100 + view[0];",
        117,
        100
    )]
    [TestCase(
        "var data = new System.Collections.Generic.List<int>(); data.Add(17); System.Collections.Generic.IReadOnlyList<int> view = data; "
            + "data[0] = 31; return view[0];",
        31,
        17
    )]
    [TestCase(
        "var data = new System.Collections.Generic.List<int>(); data.Add(17); data.Add(23); "
            + "System.Collections.Generic.IReadOnlyList<int> view = data; return view[^1];",
        23,
        17
    )]
    public async Task ReadOnlyListViewsObserveTrackedListStorage(string body, int expected, int wrong)
    {
        ArgumentNullException.ThrowIfNull(body);

        await CheckInterfaceArrayContractAsync("", "Contract.Ensures(Contract.Result<int>() == " + expected + "); " + body, WorkerClaimOutcome.Proven);
        await CheckInterfaceArrayContractAsync("", "Contract.Ensures(Contract.Result<int>() == " + wrong + "); " + body, WorkerClaimOutcome.Unknown);
    }

    [Test]
    public async Task ReadOnlyListViewsFlowThroughGenericHelpers()
    {
        await CheckInterfaceArrayContractAsync(
            "",
            "Contract.Ensures(Contract.Result<int>() == 18); var data = new System.Collections.Generic.List<int>(); data.Add(17); return Read(data) + Size(data);",
            WorkerClaimOutcome.Proven,
            members: "static T Read<T>(System.Collections.Generic.IReadOnlyList<T> items) => items[0]; "
                + "static int Size<T>(System.Collections.Generic.IReadOnlyCollection<T> items) => items.Count;"
        );
    }

    [Test]
    public async Task ReadOnlyListViewsRequireTrackedListStorage()
    {
        await CheckInterfaceArrayContractAsync(
            "System.Collections.Generic.IReadOnlyCollection<int> view",
            "Contract.Requires(view != null); Contract.Ensures(Contract.Result<int>() >= 0); return view.Count;",
            WorkerClaimOutcome.Unknown
        );
        await CheckInterfaceArrayContractAsync(
            "System.Collections.Generic.IReadOnlyList<int> view",
            "Contract.Requires(view != null && view.Count == 1); Contract.Ensures(Contract.Result<int>() == 0); return view[0];",
            WorkerClaimOutcome.Unknown
        );
        await CheckInterfaceArrayContractAsync(
            "",
            "Contract.Ensures(Contract.Result<int>() == 0); System.Collections.Generic.IReadOnlyList<int> view = new Other(); return view.Count;",
            WorkerClaimOutcome.Unknown,
            members: "sealed class Other : System.Collections.Generic.List<int>, System.Collections.Generic.IReadOnlyCollection<int> "
                + "{ int System.Collections.Generic.IReadOnlyCollection<int>.Count => -1; }"
        );
        await CheckInterfaceArrayContractAsync(
            "System.Action<System.Collections.Generic.List<int>> mutate",
            "Contract.Requires(mutate != null); Contract.Ensures(Contract.Result<int>() == 17); var data = new System.Collections.Generic.List<int>(); "
                + "data.Add(17); System.Collections.Generic.IReadOnlyList<int> view = data; mutate(data); return view[0];",
            WorkerClaimOutcome.Unknown
        );
        await CheckInterfaceArrayContractAsync(
            "bool choose, System.Collections.Generic.IReadOnlyList<int> incoming",
            "Contract.Requires(incoming != null); Contract.Ensures(Contract.Result<int>() >= 0); "
                + "System.Collections.Generic.IReadOnlyList<int> view = choose ? new System.Collections.Generic.List<int>() : incoming; return view.Count;",
            WorkerClaimOutcome.Unknown
        );
        await CheckInterfaceArrayContractAsync(
            "System.Collections.Generic.IReadOnlyList<int> incoming",
            "Contract.Requires(incoming != null); Contract.Ensures(Contract.Result<int>() == 1); var data = new System.Collections.Generic.List<int>(); "
                + "data.Add(17); return Read(data, incoming);",
            WorkerClaimOutcome.Unknown,
            members: "static int Read(System.Collections.Generic.IReadOnlyList<int> items, System.Collections.Generic.IReadOnlyList<int> incoming) "
                + "{ items = incoming; return items.Count; }"
        );
    }

    [TestCase(17, WorkerClaimOutcome.Proven)]
    [TestCase(18, WorkerClaimOutcome.Refuted)]
    public async Task FromEndListHelperReadsAndWritesShareCallerState(int expected, WorkerClaimOutcome outcome)
    {
        await CheckInterfaceArrayContractAsync(
            "System.Collections.Generic.List<int> data",
            "Contract.Requires(data != null && data.Count == 2 && data[1] == 10); Contract.Ensures(Contract.Result<int>() == " + expected + "); SetLast(data, 17); return Last(data);",
            outcome,
            members: "private static void SetLast(System.Collections.Generic.List<int> data, int value) => data[^1] = value; private static int Last(System.Collections.Generic.List<int> data) => data[^1];"
        );
    }

    [TestCase("System.Collections.Generic.List<int>", WorkerClaimOutcome.Proven)]
    [TestCase("System.Collections.Generic.IList<int>", WorkerClaimOutcome.Unknown)]
    public async Task FromEndListInConstructorInitializerFollowsListAdmission(string type, WorkerClaimOutcome outcome)
    {
        await CheckInterfaceArrayContractAsync(
            type + " data",
            "Contract.Requires(data != null && data.Count == 1 && data[0] == 17); Contract.Ensures(Contract.Result<int>() == 17); return new Child(data).Value;",
            outcome,
            members: "private class Base { public int Value; public Base(int value) { Value = value; } } private sealed class Child : Base { public Child(" + type + " data) : base(data[^1]) { } }"
        );
    }

    [TestCase("Box", "public int[] Values;", 4, WorkerClaimOutcome.Proven)]
    [TestCase("Box", "public int[] Values;", 2, WorkerClaimOutcome.Refuted)]
    [TestCase("VolatileBox", "public volatile int[] Values;", 4, WorkerClaimOutcome.Unknown)]
    public async Task HelperArrayResizeProvesAndPreservesStorageBoundaries(string boxType, string field, int expected, WorkerClaimOutcome outcome)
    {
        await CheckInterfaceArrayContractAsync(
            "",
            "Contract.Ensures(Contract.Result<int>() == " + expected + "); var box = new " + boxType + "(); box.Values = new[] { 1, 2 }; Grow(box); return box.Values.Length;",
            outcome,
            members: "private static void Grow(" + boxType + " box) => System.Array.Resize(ref box.Values, 4); private sealed class " + boxType + " { " + field + " }"
        );
    }
}
