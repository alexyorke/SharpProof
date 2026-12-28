using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

internal sealed partial class NativeSpecifiedCallTests
{
    [TestCase("return rows.Length;")]
    [TestCase("if (rows != null) return rows.Length; return 0;")]
    [TestCase("Contract.Requires(rows != null); return rows.Length;")]
    [TestCase("if (rows != null && rows.Length > 0) { var row = rows[0]; if (row != null) return row.Length; } return 0;")]
    public void JaggedArrayInputsReachTheVerifier(string body)
    {
        System.ArgumentNullException.ThrowIfNull(body);

        var prepared = Prepare("[DoesNotThrow] public static int Target(int[][] rows) { " + body + " }");
        var candidate = PassiveCallableArtifactAdapter.Enroll(prepared, effectClaim: true);

        Assert.That(candidate, Is.Not.Null, body);
        Assert.That(
            PassiveCallableVcBuilder.TryBuild(candidate!, out _, out var reason, TestContext.CurrentContext.CancellationToken),
            Is.True,
            reason.ToString()
        );
    }

    [TestCase("int[][]")]
    [TestCase("object[][]")]
    public async Task JaggedArrayInputsExposeTheOuterLength(string input)
    {
        System.ArgumentNullException.ThrowIfNull(input);

        await CheckInterfaceArrayContract(
            input + " rows",
            "Contract.Requires(rows != null); Contract.Ensures(Contract.Result<int>() == rows.Length); return rows.Length;",
            WorkerClaimOutcome.Proven
        );
        await CheckInterfaceArrayContract(
            input + " rows",
            "Contract.Requires(rows != null); Contract.Ensures(Contract.Result<int>() < 0); return rows.Length;",
            WorkerClaimOutcome.Refuted
        );
    }

    [Test]
    public async Task AliasedJaggedArrayInputsHaveEqualLengths()
    {
        await CheckInterfaceArrayContract(
            "int[][] first, int[][] second",
            "Contract.Requires(first != null && first == second); "
                + "Contract.Ensures(Contract.Result<int>() == first.Length); return second.Length;",
            WorkerClaimOutcome.Proven
        );
    }

    [Test]
    public async Task JaggedArrayInputsRetainOuterAndInnerFaults()
    {
        const string outer = "rows != null && row >= 0 && row < rows.Length";
        const string parameters = "int[][] rows, int row, int column";
        await CheckInterfaceArrayEffects(
            "[DoesNotThrow, ZeroAllocations, EnforcePure]",
            parameters,
            "if ("
                + outer
                + ") { var values = rows[row]; if (values != null && column >= 0 && column < values.Length) return values[column]; } return 0;",
            true,
            true,
            true
        );
        await CheckInterfaceArrayEffects("[DoesNotThrow]", parameters, "return rows[row][column];", false, null, null);
        await CheckInterfaceArrayEffects(
            "[DoesNotThrow]",
            parameters,
            "if (" + outer + ") return rows[row][0]; return 0;",
            false,
            null,
            null
        );
    }

    [Test]
    public async Task JaggedArrayInputsKeepWritesVisibleToAliases()
    {
        const string parameters = "int[][] rows, int row";
        const string write =
            "if (rows != null && row >= 0 && row < rows.Length) { var values = rows[row]; "
            + "if (values != null && values.Length > 0) values[0] = 1; } return 0;";
        await CheckInterfaceArrayEffects("[DoesNotThrow, EnforcePure]", parameters, write, true, null, false);
        await CheckInterfaceArrayContract(
            "int[][] left, int[][] right",
            "Contract.Requires(left != null && left == right && left.Length > 0); "
                + "Contract.Ensures(Contract.Result<bool>()); return left[0] != null && right[0] != null;",
            WorkerClaimOutcome.Unknown,
            "bool"
        );
    }
}
