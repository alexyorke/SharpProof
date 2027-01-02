using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

internal sealed partial class NativeSpecifiedCallTests
{
    [TestCase("var data = new System.Collections.Generic.Dictionary<int, int>(); return data.Count;", 0)]
    [TestCase("var data = new System.Collections.Generic.Dictionary<int, int>(); data.Add(17, 23); return data[17];", 23)]
    [TestCase(
        "var data = new System.Collections.Generic.Dictionary<int, int>(); data.Add(17, 23); return data.ContainsKey(17) ? 1 : 0;",
        1
    )]
    [TestCase(
        "var data = new System.Collections.Generic.Dictionary<int, int>(); data.Add(17, 23); return data.ContainsKey(18) ? 1 : 0;",
        0
    )]
    [TestCase(
        "var data = new System.Collections.Generic.Dictionary<int, int>(); data[17] = 23; data[17] = 29; return data.Count == 1 && data[17] == 29 ? 1 : 0;",
        1
    )]
    [TestCase(
        "var data = new System.Collections.Generic.Dictionary<int, int>(); var alias = data; alias.Add(17, 23); return data[17];",
        23
    )]
    public async Task DictionaryStateGapFreshDefaultIntegerState(string body, int expected)
    {
        ArgumentNullException.ThrowIfNull(body);

        await CheckInterfaceArrayContractAsync(
            "",
            "Contract.Ensures(Contract.Result<int>() == " + expected + "); " + body,
            WorkerClaimOutcome.Proven
        );
    }

    [TestCase(
        "var data = new System.Collections.Generic.Dictionary<int, int>(); System.Collections.Generic.IDictionary<int, int> edit = data; "
            + "System.Collections.Generic.IReadOnlyDictionary<int, int> view = data; edit.Add(17, 23); edit[17] = 31; "
            + "return view.ContainsKey(17) ? view[17] : -1;",
        31,
        23
    )]
    [TestCase(
        "var data = new System.Collections.Generic.Dictionary<int, int>(); System.Collections.Generic.IDictionary<int, int> edit = data; "
            + "edit.Add(value: 23, key: 17); edit[17] = 31; return data.Count * 100 + edit[17];",
        131,
        231
    )]
    [TestCase(
        "var data = new System.Collections.Generic.Dictionary<int, int>(); data[17] = 23; System.Collections.Generic.IDictionary<int, int> edit = data; "
            + "edit[17] = (edit = new System.Collections.Generic.Dictionary<int, int>())[1] = 31; return data[17];",
        31,
        23
    )]
    public async Task DictionaryViewsObserveTheSameKeyedStorage(string body, int expected, int wrong)
    {
        ArgumentNullException.ThrowIfNull(body);

        await CheckInterfaceArrayContractAsync("", "Contract.Ensures(Contract.Result<int>() == " + expected + "); " + body, WorkerClaimOutcome.Proven);
        await CheckInterfaceArrayContractAsync("", "Contract.Ensures(Contract.Result<int>() == " + wrong + "); " + body, WorkerClaimOutcome.Refuted);
    }

    [Test]
    public async Task DictionaryViewsDoNotAssumeDefaultComparerOrDispatch()
    {
        await CheckInterfaceArrayContractAsync(
            "System.Collections.Generic.IEqualityComparer<int> comparer",
            "Contract.Ensures(Contract.Result<int>() == 17); System.Collections.Generic.IDictionary<int, int> data = "
                + "new System.Collections.Generic.Dictionary<int, int>(comparer); data[1] = 17; data[2] = 23; return data[1];",
            WorkerClaimOutcome.Unknown
        );
        await CheckInterfaceArrayContractAsync(
            "",
            "Contract.Ensures(Contract.Result<int>() == 1); System.Collections.Generic.IDictionary<int, int> data = new Other(); "
                + "data.Add(1, 17); return data.ContainsKey(1) ? 1 : 0;",
            WorkerClaimOutcome.Unknown,
            members: "sealed class Other : System.Collections.Generic.Dictionary<int, int>, System.Collections.Generic.IDictionary<int, int> "
                + "{ bool System.Collections.Generic.IDictionary<int, int>.ContainsKey(int key) => false; }"
        );
    }

    [Test]
    public async Task DictionaryViewWritersInvalidateTheObservedValue()
    {
        await CheckInterfaceArrayContractAsync(
            "System.Action<System.Collections.Generic.IDictionary<int, int>> mutate",
            "Contract.Requires(mutate != null); Contract.Ensures(Contract.Result<int>() == 23); var data = new System.Collections.Generic.Dictionary<int, int>(); "
                + "System.Collections.Generic.IDictionary<int, int> edit = data; System.Collections.Generic.IReadOnlyDictionary<int, int> view = data; "
                + "edit[17] = 23; mutate(edit); return view[17];",
            WorkerClaimOutcome.Unknown
        );
    }

    [Test]
    public async Task DictionaryStateGapIncorrectValueClaimHasAConcreteWitness()
    {
        await CheckInterfaceArrayContractAsync(
            "",
            "Contract.Ensures(Contract.Result<int>() == 24); "
                + "var data = new System.Collections.Generic.Dictionary<int, int>(); data.Add(17, 23); return data[17];",
            WorkerClaimOutcome.Refuted
        );
    }

    [Test]
    public async Task DictionaryStateGapUnknownEntryComparersCannotAcquireDefaultSemantics()
    {
        await CheckInterfaceArrayContractAsync(
            "System.Collections.Generic.Dictionary<int, int> data",
            "Contract.Ensures(Contract.Result<int>() == 23); data.Add(17, 23); return data[17];",
            WorkerClaimOutcome.Unknown
        );
    }

    [TestCase(
        "var data = new System.Collections.Generic.Dictionary<int, int>(); data.Add(17, 23); try { data.Add(17, 29); } catch (System.ArgumentException) { return data[17]; } return 0;",
        23
    )]
    [TestCase(
        "var data = new System.Collections.Generic.Dictionary<int, int>(); try { return data[17]; } catch (System.Collections.Generic.KeyNotFoundException) { return 123; }",
        123
    )]
    public async Task DictionaryStateGapResourceAndExceptionPathsRemainOpen(string body, int expected)
    {
        ArgumentNullException.ThrowIfNull(body);

        await CheckInterfaceArrayContractAsync(
            "",
            "Contract.Ensures(Contract.Result<int>() == " + expected + "); " + body,
            WorkerClaimOutcome.Unknown
        );
    }

    [TestCase("sbyte")]
    [TestCase("byte")]
    [TestCase("short")]
    [TestCase("ushort")]
    [TestCase("char")]
    [TestCase("int")]
    [TestCase("uint")]
    [TestCase("long")]
    [TestCase("ulong")]
    public async Task DictionaryStateGapPrimitiveBoundaryKeysProveAndRefute(string type)
    {
        ArgumentNullException.ThrowIfNull(type);

        var body =
            "var data = new System.Collections.Generic.Dictionary<"
            + type
            + ", bool>(); "
            + "var alias = data; alias.Add(value: true, key: "
            + type
            + ".MinValue); "
            + "data["
            + type
            + ".MaxValue] = false; "
            + "return data.Count == 2 && alias["
            + type
            + ".MinValue] && !data["
            + type
            + ".MaxValue] ? 1 : 0;";
        await CheckInterfaceArrayContractAsync("", "Contract.Ensures(Contract.Result<int>() == 1); " + body, WorkerClaimOutcome.Proven);
        await CheckInterfaceArrayContractAsync("", "Contract.Ensures(Contract.Result<int>() == 0); " + body, WorkerClaimOutcome.Refuted);
    }

    [Test]
    public async Task DictionaryStateGapUnknownWriterInvalidatesEntries()
    {
        await CheckInterfaceArrayContractAsync(
            "Mutator change",
            "Contract.Requires(change != null); Contract.Ensures(Contract.Result<int>() == 23); "
                + "var data = new System.Collections.Generic.Dictionary<int, int>(); data.Add(17, 23); change.Change(data); return data[17];",
            WorkerClaimOutcome.Unknown,
            members: "public abstract class Mutator { public abstract void Change(System.Collections.Generic.Dictionary<int, int> data); }"
        );
    }

    [Test]
    public async Task DictionaryStateGapAliasBeforeParameterResetRemainsUnknown()
    {
        await CheckInterfaceArrayContractAsync(
            "System.Collections.Generic.Dictionary<int, int> data",
            "Contract.Ensures(Contract.Result<int>() == 23); var alias = data; data = new System.Collections.Generic.Dictionary<int, int>(); "
                + "alias.Add(17, 23); return alias[17];",
            WorkerClaimOutcome.Unknown
        );
    }

    [Test]
    public async Task DictionaryStateGapCustomComparerConstructorRemainsUnknown()
    {
        await CheckInterfaceArrayContractAsync(
            "System.Collections.Generic.IEqualityComparer<int> comparer",
            "Contract.Ensures(Contract.Result<int>() == 23); var data = new System.Collections.Generic.Dictionary<int, int>(comparer); "
                + "data.Add(17, 23); return data[17];",
            WorkerClaimOutcome.Unknown
        );
    }

    [Test]
    public async Task DictionaryStateGapSnapshotsKeyBeforeRightHandSideMutation()
    {
        await CheckInterfaceArrayContractAsync(
            "",
            "Contract.Ensures(Contract.Result<int>() == 1); "
                + "var data = new System.Collections.Generic.Dictionary<int, int>(); data[data.Count] = (data[17] = 23); "
                + "return data.Count == 2 && data.ContainsKey(0) && data[0] == 23 ? 1 : 0;",
            WorkerClaimOutcome.Proven
        );
    }

    [Test]
    public async Task DictionaryStateGapFrameworkInitializationRetainsFaultUncertainty()
    {
        await CheckInterfaceArrayEffectsAsync(
            "[DoesNotThrow]",
            "",
            "var data = new System.Collections.Generic.Dictionary<int, int>(); " + "data.Add(17, 23); return data[17];",
            noThrow: false,
            noAllocation: null,
            pure: null
        );
    }

    [TestCase("int")]
    [TestCase("long")]
    [TestCase("ulong")]
    public async Task DictionaryStateGapSymbolicKeysUseTypedEquality(string type)
    {
        ArgumentNullException.ThrowIfNull(type);

        await CheckInterfaceArrayContractAsync(
            type + " key, " + type + " other",
            "Contract.Ensures(Contract.Result<int>() == 1); var data = new System.Collections.Generic.Dictionary<"
                + type
                + ", int>(); "
                + "data.Add(key, 23); if (key != other) data.Add(other, 29); "
                + "return data[key] == 23 && data.Count == (key == other ? 1 : 2) && data.ContainsKey(key) ? 1 : 0;",
            WorkerClaimOutcome.Proven
        );
    }

    [Test]
    public async Task DictionaryStateGapMixedReceiverJoinRemainsUnknown()
    {
        await CheckInterfaceArrayContractAsync(
            "bool choose, System.Collections.Generic.Dictionary<int, int> incoming",
            "Contract.Ensures(Contract.Result<int>() == 23); var data = choose ? new System.Collections.Generic.Dictionary<int, int>() : incoming; "
                + "data.Add(17, 23); return data[17];",
            WorkerClaimOutcome.Unknown
        );
    }

    [Test]
    public async Task DictionaryStateGapFreshReceiverJoinsKeepEmptyState()
    {
        await CheckInterfaceArrayContractAsync(
            "bool choose",
            "Contract.Ensures(Contract.Result<int>() == 0); "
                + "var data = choose ? new System.Collections.Generic.Dictionary<int, int>() : new System.Collections.Generic.Dictionary<int, int>(); return data.Count;",
            WorkerClaimOutcome.Proven
        );
    }

    [Test]
    public async Task DictionaryStateGapRefEscapeCannotRetainDefaultComparerProvenance()
    {
        await CheckInterfaceArrayContractAsync(
            "System.Collections.Generic.IEqualityComparer<int> comparer",
            "Contract.Ensures(Contract.Result<int>() == 23); var data = new System.Collections.Generic.Dictionary<int, int>(); "
                + "Reset(ref data, comparer); data.Add(17, 23); return data[17];",
            WorkerClaimOutcome.Unknown,
            members: "private static void Reset(ref System.Collections.Generic.Dictionary<int, int> data, System.Collections.Generic.IEqualityComparer<int> comparer) { data = new System.Collections.Generic.Dictionary<int, int>(comparer); }"
        );
    }

    [Test]
    public async Task DictionaryStateGapCapturedMutableReceiverRemainsUnknown()
    {
        await CheckInterfaceArrayContractAsync(
            "System.Collections.Generic.IEqualityComparer<int> comparer",
            "Contract.Ensures(Contract.Result<int>() == 23); var data = new System.Collections.Generic.Dictionary<int, int>(); "
                + "System.Action reset = () => data = new System.Collections.Generic.Dictionary<int, int>(comparer); "
                + "reset(); data.Add(17, 23); return data[17];",
            WorkerClaimOutcome.Unknown
        );
    }

    [Test]
    public async Task NullableListAndDictionaryJoinsPreserveNullFaultsAndCoalescingFallbacks()
    {
        await CheckInterfaceArrayContractAsync(
            "bool choose",
            "Contract.Ensures(Contract.Result<int>() == 17); "
                + "System.Collections.Generic.IList<int> data = choose ? new System.Collections.Generic.List<int>() : null; "
                + "data ??= new System.Collections.Generic.List<int>(); data.Add(17); return data[0];",
            WorkerClaimOutcome.Proven
        );
        await CheckInterfaceArrayContractAsync(
            "bool choose, System.Collections.Generic.IList<int> incoming",
            "Contract.Ensures(Contract.Result<int>() == 0); "
                + "System.Collections.Generic.IList<int> data = choose ? new System.Collections.Generic.List<int>() : null; "
                + "data ??= incoming; return data.Count;",
            WorkerClaimOutcome.Unknown
        );
        await CheckInterfaceArrayContractAsync(
            "bool missing",
            "Contract.Ensures(Contract.Result<int>() == 0 || Contract.Result<int>() == 7); "
                + "System.Collections.Generic.IList<int> data = missing ? null : new System.Collections.Generic.List<int>(); "
                + "try { return data.Count; } catch (System.NullReferenceException) { return 7; }",
            WorkerClaimOutcome.Proven
        );
        await CheckInterfaceArrayContractAsync(
            "bool missing",
            "Contract.Ensures(Contract.Result<int>() == 0); "
                + "System.Collections.Generic.IList<int> data = missing ? null : new System.Collections.Generic.List<int>(); "
                + "try { return data.Count; } catch (System.NullReferenceException) { return 7; }",
            WorkerClaimOutcome.Refuted
        );
        await CheckInterfaceArrayContractAsync(
            "bool choose",
            "Contract.Ensures(Contract.Result<int>() == 23); "
                + "System.Collections.Generic.IDictionary<int, int> data = choose ? new System.Collections.Generic.Dictionary<int, int>() : null; "
                + "data ??= new System.Collections.Generic.Dictionary<int, int>(); data[17] = 23; return data[17];",
            WorkerClaimOutcome.Proven
        );
        await CheckInterfaceArrayContractAsync(
            "bool choose, System.Collections.Generic.IDictionary<int, int> incoming",
            "Contract.Ensures(Contract.Result<int>() == 23); "
                + "System.Collections.Generic.IDictionary<int, int> data = choose ? new System.Collections.Generic.Dictionary<int, int>() : null; "
                + "data ??= incoming; data[17] = 23; return data[17];",
            WorkerClaimOutcome.Unknown
        );
        await CheckInterfaceArrayContractAsync(
            "bool missing",
            "Contract.Ensures(Contract.Result<int>() == 0 || Contract.Result<int>() == 7); "
                + "System.Collections.Generic.Dictionary<int, int> data = missing ? null : new System.Collections.Generic.Dictionary<int, int>(); "
                + "try { return data.Count; } catch (System.NullReferenceException) { return 7; }",
            WorkerClaimOutcome.Proven
        );
        await CheckInterfaceArrayContractAsync(
            "bool missing",
            "Contract.Ensures(Contract.Result<int>() == 0); "
                + "System.Collections.Generic.Dictionary<int, int> data = missing ? null : new System.Collections.Generic.Dictionary<int, int>(); "
                + "try { return data.Count; } catch (System.NullReferenceException) { return 7; }",
            WorkerClaimOutcome.Refuted
        );
    }

    [Test]
    public async Task AssignedConditionalAndCoalesceOriginsVerifyOnlyWhenAllBranchesAreFresh()
    {
        await CheckInterfaceArrayContractAsync(
            "bool choose",
            "Contract.Ensures(Contract.Result<int>() == 23); "
                + "System.Collections.Generic.IDictionary<int, int> data = null; "
                + "data = choose ? new System.Collections.Generic.Dictionary<int, int>() : new System.Collections.Generic.Dictionary<int, int>(); "
                + "data[17] = 23; return data[17];",
            WorkerClaimOutcome.Proven
        );
        await CheckInterfaceArrayContractAsync(
            "bool choose, System.Collections.Generic.IDictionary<int, int> incoming",
            "Contract.Ensures(Contract.Result<int>() == 23); "
                + "System.Collections.Generic.IDictionary<int, int> data = null; "
                + "data = choose ? new System.Collections.Generic.Dictionary<int, int>() : incoming; "
                + "data[17] = 23; return data[17];",
            WorkerClaimOutcome.Unknown
        );
        await CheckInterfaceArrayContractAsync(
            "bool choose",
            "Contract.Ensures(Contract.Result<int>() == 17); "
                + "System.Collections.Generic.IList<int> data = null; "
                + "data = (choose ? new System.Collections.Generic.List<int>() : null) ?? new System.Collections.Generic.List<int>(); "
                + "data.Add(17); return data[0];",
            WorkerClaimOutcome.Proven
        );
        await CheckInterfaceArrayContractAsync(
            "bool choose, System.Collections.Generic.IList<int> incoming",
            "Contract.Ensures(Contract.Result<int>() == 17); "
                + "System.Collections.Generic.IList<int> data = null; "
                + "data = (choose ? new System.Collections.Generic.List<int>() : null) ?? incoming; "
                + "data.Add(17); return data[0];",
            WorkerClaimOutcome.Unknown
        );
    }
}
