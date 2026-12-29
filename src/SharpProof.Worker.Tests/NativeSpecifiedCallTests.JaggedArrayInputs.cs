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
        ArgumentNullException.ThrowIfNull(body);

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
    [TestCase("int[][][]")]
    [TestCase("double[][][][]")]
    public async Task JaggedArrayInputsExposeTheOuterLength(string input)
    {
        ArgumentNullException.ThrowIfNull(input);

        await CheckInterfaceArrayContractAsync(
            input + " rows",
            "Contract.Requires(rows != null); Contract.Ensures(Contract.Result<int>() == rows.Length); return rows.Length;",
            WorkerClaimOutcome.Proven
        );
        await CheckInterfaceArrayContractAsync(
            input + " rows",
            "Contract.Requires(rows != null); Contract.Ensures(Contract.Result<int>() < 0); return rows.Length;",
            WorkerClaimOutcome.Refuted
        );
    }

    [Test]
    public async Task AliasedJaggedArrayInputsHaveEqualLengths()
    {
        await CheckInterfaceArrayContractAsync(
            "int[][] first, int[][] second",
            "Contract.Requires(first != null && first == second); "
                + "Contract.Ensures(Contract.Result<int>() == first.Length); return second.Length;",
            WorkerClaimOutcome.Proven
        );
    }

    [TestCase("var local = rows; return local.Length;", "rows.Length")]
    [TestCase("var local = new int[3][]; return local.Length;", "3")]
    [TestCase("var local = flag ? rows : null; return local == null ? 0 : local.Length;", "flag ? rows.Length : 0")]
    [TestCase("var local = rows; local = new int[2][]; return local.Length;", "2")]
    public async Task JaggedArrayLocalsTrackAliasesAndAssignments(string body, string expected)
    {
        const string parameters = "int[][] rows, bool flag";
        const string requires = "Contract.Requires(rows != null); ";
        await CheckInterfaceArrayContractAsync(
            parameters,
            requires + "Contract.Ensures(Contract.Result<int>() == (" + expected + ")); " + body,
            WorkerClaimOutcome.Proven
        );
        await CheckInterfaceArrayContractAsync(
            parameters,
            requires + "Contract.Ensures(Contract.Result<int>() != (" + expected + ")); " + body,
            WorkerClaimOutcome.Refuted
        );
    }

    [Test]
    public async Task JaggedArrayLocalsKeepFaultsAndEffectsVisible()
    {
        await CheckInterfaceArrayEffectsAsync(
            "[DoesNotThrow]",
            "int[][] rows",
            "var local = rows; return local.Length;",
            false,
            null,
            null
        );
        await CheckInterfaceArrayEffectsAsync(
            "[DoesNotThrow, ZeroAllocations, EnforcePure]",
            "int[][] rows",
            "Contract.Requires(rows != null); var local = rows; return local.Length;",
            true,
            true,
            true
        );
        await CheckInterfaceArrayEffectsAsync(
            "[DoesNotThrow, ZeroAllocations, EnforcePure]",
            "int[][] rows",
            "var local = new int[2][]; return local.Length;",
            true,
            false,
            true
        );
    }

    [Test]
    public async Task JaggedArrayInputsRetainOuterAndInnerFaults()
    {
        const string outer = "rows != null && row >= 0 && row < rows.Length";
        const string parameters = "int[][] rows, int row, int column";
        await CheckInterfaceArrayEffectsAsync(
            "[DoesNotThrow, ZeroAllocations, EnforcePure]",
            parameters,
            "if ("
                + outer
                + ") { var values = rows[row]; if (values != null && column >= 0 && column < values.Length) return values[column]; } return 0;",
            true,
            true,
            true
        );
        await CheckInterfaceArrayEffectsAsync("[DoesNotThrow]", parameters, "return rows[row][column];", false, null, null);
        await CheckInterfaceArrayEffectsAsync(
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
        await CheckInterfaceArrayEffectsAsync("[DoesNotThrow, EnforcePure]", parameters, write, true, null, false);
        await CheckInterfaceArrayContractAsync(
            "int[][] left, int[][] right",
            "Contract.Requires(left != null && left == right && left.Length > 0); "
                + "Contract.Ensures(Contract.Result<bool>()); return left[0] != null && right[0] != null;",
            WorkerClaimOutcome.Unknown,
            "bool"
        );
    }
}
