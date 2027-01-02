using NUnit.Framework;
using SharpProof.CompilerCollector;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class OutParameterPostconditionTests
{
    [Test]
    public async Task FinalValueOfAnOutParameterIsProven()
    {
        var outcomes = await OutcomesAsync(
            """
            using SharpProof.Attributes;
            public static class Ticks {
                public static long Split(long ticks, out long rest) {
                    Contract.Ensures(Contract.ValueAtReturn(out rest) >= 0 && Contract.ValueAtReturn(out rest) < 8);
                    Contract.Ensures(Contract.Result<long>() * 8 + Contract.ValueAtReturn(out rest) == ticks);
                    rest = ticks & 7;
                    return ticks >> 3;
                }
            }
            """
        );

        Assert.That(outcomes, Is.EqualTo(new[] { WorkerClaimOutcome.Proven, WorkerClaimOutcome.Proven }));
    }

    [Test]
    public async Task WrongFinalValueIsRefuted()
    {
        var outcomes = await OutcomesAsync(
            """
            using SharpProof.Attributes;
            public static class Ticks {
                public static int Split(long ticks, out long rest) {
                    Contract.Ensures(Contract.ValueAtReturn(out rest) >= 0);
                    rest = ticks % 8;
                    return 0;
                }
            }
            """
        );

        Assert.That(outcomes, Is.EqualTo(new[] { WorkerClaimOutcome.Refuted }));
    }

    [TestCase("", "Value = 0; written = 1; return Value;", TestName = "WriteToAnOutParameterMayChangeAWrittenField")]
    [TestCase("Contract.Requires(Value == 0);", "written = 1; return Value;", TestName = "WriteToAnOutParameterMayChangeAReadField")]
    public async Task WriteToAnOutParameterMayChangeAField(string requires, string body)
    {
        ArgumentNullException.ThrowIfNull(requires);
        ArgumentNullException.ThrowIfNull(body);

        var outcomes = await OutcomesAsync(
            """
            using SharpProof.Attributes;
            public static class Holder {
                public static int Value;
                public static int Read(out int written) {
            """
                + requires
                + """

                        Contract.Ensures(Contract.Result<int>() == 0);
                """
                + body
                + """

                    }
                }
                """
        );

        Assert.That(outcomes, Is.EqualTo(new[] { WorkerClaimOutcome.Unknown }));
    }

    [Test]
    public async Task ContractReadOfMemoryAnOutArgumentMayAliasIsUnknown()
    {
        var outcomes = await OutcomesAsync(
            """
            using SharpProof.Attributes;
            public sealed class Box { public int Value; }
            public static class Holder {
                public static int Read([NonNull] Box box, out int written) {
                    Contract.Requires(box.Value == 0);
                    Contract.Ensures(box.Value == 0);
                    written = 1;
                    return 0;
                }
            }
            """
        );

        Assert.That(outcomes, Is.EqualTo(new[] { WorkerClaimOutcome.Unknown }));
    }

    [Test]
    public async Task PurityClaimOnAnOutParameterStoreIsRefuted()
    {
        var response = await VerifyAsync(
            """
            using SharpProof.Attributes;
            public static class Ticks {
                [EnforcePure]
                public static int Split(long ticks, out long rest) { rest = ticks & 7; return 0; }
            }
            """
        );

        Assert.That(response.ClaimResults.Select(static result => result.Outcome), Is.EqualTo(new[] { WorkerClaimOutcome.Refuted }));
    }

    [Test]
    public async Task CompanionNamesTheTargetsOutParameter()
    {
        var outcomes = await OutcomesAsync(
            """
            using SharpProof.Attributes;
            public static class Ticks {
                public static long Split(long ticks, out long rest) { rest = ticks & 7; return ticks >> 3; }
            }
            [ContractFor(typeof(Ticks))]
            public static class TicksContracts {
                public static long Split(long ticks, out long rest) {
                    Contract.Ensures(Contract.Result<long>() * 8 + Contract.ValueAtReturn(out rest) == ticks);
                    rest = 0;
                    return 0;
                }
            }
            """
        );

        Assert.That(outcomes, Is.EqualTo(new[] { WorkerClaimOutcome.Proven }));
    }

    [Test]
    public async Task OutParameterWithArrayLengthIsProven()
    {
        var outcomes = await OutcomesAsync(
            """
            using SharpProof.Attributes;
            public static class Arrays {
                public static int Length([NonNull] int[] a, out int length) {
                    Contract.Ensures(Contract.ValueAtReturn(out length) == a.Length);
                    length = a.Length;
                    return length;
                }
            }
            """
        );

        Assert.That(outcomes, Is.EqualTo(new[] { WorkerClaimOutcome.Proven }));
    }

    [Test]
    public async Task OutParameterWithArrayElementReadIsProven()
    {
        var outcomes = await OutcomesAsync(
            """
            using SharpProof.Attributes;
            public static class Arrays {
                public static int FirstRest([NonNull] int[] a, out int rest) {
                    Contract.Requires(a.Length > 0);
                    Contract.Ensures(Contract.ValueAtReturn(out rest) >= 0 && Contract.ValueAtReturn(out rest) < 8);
                    rest = a[0] & 7;
                    return a[0];
                }
            }
            """
        );

        Assert.That(outcomes, Is.EqualTo(new[] { WorkerClaimOutcome.Proven }));
    }

    [Test]
    public async Task OutParameterWithHelperCallIsProven()
    {
        var outcomes = await OutcomesAsync(
            """
            using SharpProof.Attributes;
            public static class Ticks {
                static int Mask(int value) { return value & 7; }
                public static int SplitHelper(int value, out int rest) {
                    Contract.Ensures(Contract.ValueAtReturn(out rest) == (value & 7));
                    rest = Mask(value);
                    return value;
                }
            }
            """
        );

        Assert.That(outcomes, Is.EqualTo(new[] { WorkerClaimOutcome.Proven }));
    }

    [TestCase(
        "public static int Value; public static int Read(out int written) { Contract.Requires(Value == 0); Contract.Ensures(Value == 0); written = 1; return 0; }",
        TestName = "PostconditionStaticFieldAfterOutWriteIsNotProven"
    )]
    [TestCase(
        "public static int Read([NonNull] Box box, out int written) { Contract.Requires(box.Value == 0); Contract.Ensures(Contract.Result<int>() == 0); written = 1; return box.Value; }",
        TestName = "BodyInstanceFieldAfterOutWriteIsNotProven"
    )]
    [TestCase(
        "public static int Read([NonNull] int[] a, out int written) { Contract.Requires(a.Length > 0 && a[0] == 0); Contract.Ensures(a[0] == 0); written = 1; return 0; }",
        TestName = "PostconditionArrayElementAfterOutWriteIsNotProven"
    )]
    [TestCase(
        "public static int Read([NonNull] int[] a, out int written) { Contract.Requires(a.Length > 0 && a[0] == 0); Contract.Ensures(Contract.Result<int>() == 0); written = 1; return a[0]; }",
        TestName = "BodyArrayElementAfterOutWriteIsNotProven"
    )]
    [TestCase(
        "public static int Read(in int y, out int written) { Contract.Requires(y == 0); Contract.Ensures(Contract.Result<int>() == 0); written = 1; return y; }",
        TestName = "BodyInParameterAfterOutWriteIsNotProven"
    )]
    [TestCase(
        "public static int Read(in int y, out int written) { Contract.Requires(y == 0); Contract.Ensures(y == 0); written = 1; return 0; }",
        TestName = "PostconditionInParameterAfterOutWriteIsNotProven"
    )]
    [TestCase(
        "static void Set(out int v) { v = 1; } public static int Read([NonNull] Box box, out int written) { Contract.Requires(box.Value == 0); Contract.Ensures(Contract.Result<int>() == 0); Set(out written); return box.Value; }",
        TestName = "BodyInstanceFieldAfterHelperOutWriteIsNotProven"
    )]
    public async Task AliasedMemoryOrParameterAfterOutWriteIsNotProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var outcomes = await OutcomesAsync(
            """
            using SharpProof.Attributes;
            public sealed class Box { public int Value; }
            public static class Holder {
            """
                + member
                + """

            }
            """
        );

        Assert.That(outcomes, Is.All.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    private static async Task<WorkerClaimOutcome[]> OutcomesAsync(string source)
    {
        var response = await VerifyAsync(source);
        var postconditions = response
            .Manifest.Claims.Where(static claim => claim.Kind == WorkerClaimKind.Postcondition)
            .Select(static claim => claim.ClaimId)
            .ToHashSet(StringComparer.Ordinal);
        var results = response.ClaimResults.Where(result => postconditions.Contains(result.ClaimId)).ToArray();
        await TestContext.Out.WriteLineAsync(string.Join("; ", results.Select(static result => result.Outcome + " " + result.Reason)));
        return [.. results.Select(static result => result.Outcome)];
    }

    private static async Task<WorkerVerifyResponse> VerifyAsync(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        using var project = await ShadowTestProject.CreateAsync(source, cacheEnabled: false);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete), () =>
            string.Join("; ", response.Errors.Select(static error => error.Code + ": " + error.Message))
        );
        return response;
    }
}
