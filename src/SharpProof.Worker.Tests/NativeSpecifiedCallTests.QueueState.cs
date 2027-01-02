using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

internal sealed partial class NativeSpecifiedCallTests
{
    [Test]
    public async Task QueueDistinctClosedGenericReceiversCannotShareLogicalCount()
    {
        await CheckInterfaceArrayContractAsync(
            "System.Collections.Generic.Queue<int> first, System.Collections.Generic.Queue<string> second",
            "Contract.Requires(first != null && second != null && first.Count == 1 && second.Count == 1); Contract.Ensures(Contract.Result<int>() == 1); first.Dequeue(); return second.Count;",
            WorkerClaimOutcome.Proven
        );
    }

    [Test]
    public async Task IncompatibleQueueFieldMutationCannotBecomeAnAuthoritativeCounterexample()
    {
        await CheckInterfaceArrayContractAsync(
            "Holder holder",
            "Contract.Requires(holder != null && holder.First != null && holder.Second != null && holder.First.Count == 1); Contract.Ensures(Contract.Result<int>() == 0); var before = holder.Second.Count; holder.First.Dequeue(); return holder.Second.Count - before;",
            WorkerClaimOutcome.Unknown,
            members: "public sealed class Holder { public System.Collections.Generic.Queue<int> First; public System.Collections.Generic.Queue<string> Second; }"
        );
    }

    [TestCase("var data = new System.Collections.Generic.Queue<int>(); return data.Count;", 0)]
    [TestCase("var data = new System.Collections.Generic.Queue<int>(0); return data.Count;", 0)]
    [TestCase(
        "var data = new System.Collections.Generic.Queue<int>(17); data.Enqueue(17); data.Enqueue(23); return data.Dequeue() * 100 + data.Dequeue() + data.Count;",
        1723
    )]
    [TestCase(
        "var data = new System.Collections.Generic.Queue<int>(); data.Enqueue(17); var alias = data; alias.Enqueue(23); var first = data.Dequeue(); data.Enqueue(29); return first * 10000 + alias.Dequeue() * 100 + data.Dequeue();",
        172329
    )]
    [TestCase(
        "var data = new System.Collections.Generic.Queue<object>(); var item = new object(); data.Enqueue(item); data.Enqueue(null); return object.ReferenceEquals(data.Dequeue(), item) && data.Dequeue() == null && data.Count == 0 ? 1 : 0;",
        1
    )]
    [TestCase(
        "var data = new System.Collections.Generic.Queue<int>(); var alias = data; data.Enqueue((data = new System.Collections.Generic.Queue<int>()).Count + 17); return alias.Dequeue() + data.Count;",
        17
    )]
    [TestCase(
        "var data = new System.Collections.Generic.Queue<int>(); var other = new System.Collections.Generic.Queue<int>(); data.Enqueue(17); other.Enqueue(29); return data.Dequeue() + other.Dequeue();",
        46
    )]
    [TestCase("var data = new System.Collections.Generic.Queue<int>(); data.Enqueue(17); return RoundTrip(data, 23) + data.Dequeue();", 40)]
    [TestCase(
        "var data = new System.Collections.Generic.Queue<int>(); data.Enqueue(17); data.Enqueue(23); return data.Count * 100 + data.Dequeue();",
        217
    )]
    [TestCase(
        "var data = new System.Collections.Generic.Queue<int>(); data.Enqueue(17); return data.Count * 100 + RoundTrip(data, 23);",
        117
    )]
    [TestCase(
        "var data = new System.Collections.Generic.Queue<int>(); data.Enqueue(17); data.Enqueue(23); return data.Peek() * 100 + data.Dequeue() + data.Dequeue() + data.Count;",
        1740
    )]
    [TestCase(
        "var data = new System.Collections.Generic.Queue<int>(); data.Enqueue(17); data.Enqueue(23); data.Clear(); data.Enqueue(29); return data.Dequeue() + data.Count;",
        29
    )]
    public async Task QueueSharedStatePreservesFifoAndAliases(string body, int expected)
    {
        ArgumentNullException.ThrowIfNull(body);

        await CheckInterfaceArrayContractAsync(
            "",
            "Contract.Ensures(Contract.Result<int>() == " + expected + "); " + body,
            WorkerClaimOutcome.Proven,
            members: "static T RoundTrip<T>(System.Collections.Generic.Queue<T> data, T value) { data.Enqueue(value); return data.Dequeue(); }"
        );
    }

    [TestCase("sbyte", "sbyte.MinValue", "sbyte.MaxValue")]
    [TestCase("byte", "byte.MinValue", "byte.MaxValue")]
    [TestCase("short", "short.MinValue", "short.MaxValue")]
    [TestCase("ushort", "ushort.MinValue", "ushort.MaxValue")]
    [TestCase("char", "char.MinValue", "char.MaxValue")]
    [TestCase("int", "int.MinValue", "int.MaxValue")]
    [TestCase("uint", "uint.MinValue", "uint.MaxValue")]
    [TestCase("long", "long.MinValue", "long.MaxValue")]
    [TestCase("ulong", "ulong.MinValue", "ulong.MaxValue")]
    [TestCase("bool", "false", "true")]
    public async Task QueueScalarBoundariesKeepFifo(string element, string first, string second)
    {
        ArgumentNullException.ThrowIfNull(element);
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);

        var body =
            "var data = new System.Collections.Generic.Queue<"
            + element
            + ">(); data.Enqueue("
            + first
            + "); data.Enqueue("
            + second
            + "); return data.Dequeue() == "
            + first
            + " && data.Dequeue() == "
            + second
            + " && data.Count == 0 ? 1 : 0;";
        await CheckInterfaceArrayContractAsync("", "Contract.Ensures(Contract.Result<int>() == 1); " + body, WorkerClaimOutcome.Proven);
        await CheckInterfaceArrayContractAsync("", "Contract.Ensures(Contract.Result<int>() == 0); " + body, WorkerClaimOutcome.Unknown);
    }

    [TestCase("decimal")]
    [TestCase("double")]
    [TestCase("System.Guid")]
    public async Task QueueOpaqueValuesDoNotRequireEqualityCallbacks(string element)
    {
        ArgumentNullException.ThrowIfNull(element);

        await CheckInterfaceArrayContractAsync(
            "System.Collections.Generic.Queue<" + element + "> data, " + element + " value",
            "Contract.Requires(data != null && data.Count == 0); Contract.Ensures(Contract.Result<int>() == 0); data.Enqueue(value); data.Dequeue(); return data.Count;",
            WorkerClaimOutcome.Proven
        );
    }

    [Test]
    public async Task QueueIncomingStateAndOldCountShareStorage()
    {
        await CheckInterfaceArrayContractAsync(
            "System.Collections.Generic.Queue<int> data",
            "Contract.Requires(data != null && data.Count > 0); Contract.Ensures(Contract.Result<int>() == Contract.Old(data.Count) - 1); data.Dequeue(); return data.Count;",
            WorkerClaimOutcome.Proven
        );
    }

    [Test]
    public async Task QueueUnknownWritersInvalidateStorage()
    {
        await CheckInterfaceArrayContractAsync(
            "System.Action<System.Collections.Generic.Queue<int>> mutate",
            "Contract.Requires(mutate != null); Contract.Ensures(Contract.Result<int>() == 17); var data = new System.Collections.Generic.Queue<int>(); data.Enqueue(17); mutate(data); return data.Dequeue();",
            WorkerClaimOutcome.Unknown
        );
    }

    [Test]
    public async Task QueuePeekReadsWithoutConsuming()
    {
        await CheckInterfaceArrayContractAsync(
            "",
            "Contract.Ensures(Contract.Result<int>() == 0); var data = new System.Collections.Generic.Queue<int>(); data.Enqueue(17); data.Enqueue(23); data.Peek(); return data.Count - 2;",
            WorkerClaimOutcome.Proven
        );
        await CheckInterfaceArrayContractAsync(
            "",
            "Contract.Ensures(Contract.Result<int>() == -1); var data = new System.Collections.Generic.Queue<int>(); data.Enqueue(17); data.Enqueue(23); data.Peek(); return data.Count - 2;",
            WorkerClaimOutcome.Unknown
        );
    }

    [Test]
    public async Task QueueClearDiscardsPreviousContents()
    {
        await CheckInterfaceArrayContractAsync(
            "System.Collections.Generic.Queue<int> data",
            "Contract.Requires(data != null); Contract.Ensures(Contract.Result<int>() == 17); data.Clear(); data.Enqueue(17); return data.Dequeue();",
            WorkerClaimOutcome.Proven
        );
        await CheckInterfaceArrayContractAsync(
            "",
            "Contract.Ensures(Contract.Result<int>() == 17); var data = new System.Collections.Generic.Queue<int>(); data.Enqueue(17); data.Clear(); data.Enqueue(23); return data.Dequeue();",
            WorkerClaimOutcome.Unknown
        );
    }

    [Test]
    public async Task QueueUnknownWritersInvalidatePeek()
    {
        await CheckInterfaceArrayContractAsync(
            "System.Action<System.Collections.Generic.Queue<int>> mutate",
            "Contract.Requires(mutate != null); Contract.Ensures(Contract.Result<int>() == 17); var data = new System.Collections.Generic.Queue<int>(); data.Enqueue(17); mutate(data); return data.Peek();",
            WorkerClaimOutcome.Unknown
        );
    }

    [TestCase(int.MinValue)]
    [TestCase(int.MaxValue)]
    public async Task QueueIncomingEmptyReceiverRelatesContentsToArbitraryHead(int item)
    {
        await CheckInterfaceArrayContractAsync(
            "System.Collections.Generic.Queue<int> data",
            "Contract.Requires(data != null && data.Count == 0); Contract.Ensures(Contract.Result<int>() == "
                + item
                + "); data.Enqueue("
                + item
                + "); return data.Dequeue();",
            WorkerClaimOutcome.Proven
        );
    }

    [Test]
    public async Task QueueIncomingEnqueueRelatesOldCountWithoutOwningReceiver()
    {
        await CheckInterfaceArrayContractAsync(
            "System.Collections.Generic.Queue<int> data",
            "Contract.Requires(data != null && data.Count < int.MaxValue); Contract.Ensures(Contract.Result<int>() == Contract.Old(data.Count) + 1); data.Enqueue(17); return data.Count;",
            WorkerClaimOutcome.Proven
        );
    }

    [TestCase("", WorkerClaimOutcome.Unknown)]
    [TestCase("where T : struct", WorkerClaimOutcome.Proven)]
    [TestCase("where T : class", WorkerClaimOutcome.Unknown)]
    [TestCase("where T : System.Exception", WorkerClaimOutcome.Proven)]
    public async Task QueueOpenGenericSourceHelpersPreserveStorage(string constraint, WorkerClaimOutcome expected)
    {
        ArgumentNullException.ThrowIfNull(constraint);

        using var project = await WorkerTests.TestProject.CreateAsync(
            "using SharpProof.Attributes; public static class C { public static int Target<T>(T first, T second) "
                + constraint
                + " { Contract.Ensures(Contract.Result<int>() == 0); var data = new System.Collections.Generic.Queue<T>(); Move<T>(data, first); Move<T>(data, second); return data.Count; } static U Move<U>(System.Collections.Generic.Queue<U> data, U item) { data.Enqueue(item); return data.Dequeue(); } }"
        );
        project.UseNetCoreReferencePack();
        var request = await project.CreateRequestAsync(cacheEnabled: false, targetFramework: "net9.0");
        using var worker = SharpProofWorker.Create(request.Budgets);
        var response = await worker.VerifyAsync(request, cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(response.Errors, Is.Empty);
        Assert.That(response.ClaimResults.Single().Outcome, Is.EqualTo(expected), response.ClaimResults.Single().Reason.ToString());
    }

    [Test]
    public async Task QueueDequeueOnNonemptyReceiverDoesNotInvokeElementCode()
    {
        await CheckInterfaceArrayEffectsAsync(
            "[DoesNotThrow, ZeroAllocations]",
            "System.Collections.Generic.Queue<object> data",
            "Contract.Requires(data != null && data.Count > 0); return data.Dequeue();",
            noThrow: true,
            noAllocation: true,
            pure: null,
            result: "object"
        );
    }

    [TestCase("var data = new System.Collections.Generic.Queue<int>(); return data.Dequeue();")]
    [TestCase("var data = new System.Collections.Generic.Queue<int>(-1); return data.Count;")]
    [TestCase("System.Collections.Generic.Queue<int> data = null; return data.Count;")]
    public async Task QueueInvalidPathsDoNotInventNormalResults(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        await CheckInterfaceArrayEffectsAsync("[DoesNotThrow]", "", body, noThrow: false, noAllocation: null, pure: null);
    }

    [Test]
    public async Task QueueGrowthInitializationAndEmptyRetainEffects()
    {
        await CheckInterfaceArrayEffectsAsync(
            "[DoesNotThrow, ZeroAllocations, EnforcePure]",
            "",
            "var data = new System.Collections.Generic.Queue<int>(17); data.Enqueue(23); return data.Dequeue();",
            false,
            false,
            false
        );
        await CheckInterfaceArrayEffectsAsync(
            "[DoesNotThrow, ZeroAllocations, EnforcePure]",
            "System.Collections.Generic.Queue<int> data",
            "return data.Dequeue();",
            false,
            false,
            false
        );
    }

    [Test]
    public async Task QueueAdmitsJaggedArrayElementsWithoutSnappingContents()
    {
        await CheckInterfaceArrayContractAsync(
            "int[][] row",
            "Contract.Ensures(Contract.Result<int>() == 1); var data = new System.Collections.Generic.Queue<int[][]>(); data.Enqueue(row); return data.Count == 1 && object.ReferenceEquals(data.Dequeue(), row) && data.Count == 0 ? 1 : 0;",
            WorkerClaimOutcome.Proven
        );
        await CheckInterfaceArrayContractAsync(
            "int[][] row",
            "Contract.Requires(row != null && row.Length > 0 && row[0] != null && row[0].Length > 0); Contract.Ensures(Contract.Result<int>() == 17); var data = new System.Collections.Generic.Queue<int[][]>(); row[0][0] = 17; data.Enqueue(row); row[0][0] = 99; return data.Dequeue()[0][0];",
            WorkerClaimOutcome.Unknown
        );
        await CheckInterfaceArrayContractAsync(
            "int[][] row, System.Action<System.Collections.Generic.Queue<int[][]>> mutate",
            "Contract.Requires(mutate != null); Contract.Ensures(Contract.Result<int>() == 1); var data = new System.Collections.Generic.Queue<int[][]>(); data.Enqueue(row); mutate(data); return object.ReferenceEquals(data.Dequeue(), row) ? 1 : 0;",
            WorkerClaimOutcome.Unknown
        );
    }
}
