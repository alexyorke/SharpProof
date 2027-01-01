using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using SharpProof.CompilerCollector;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class UserOperatorAndConversionWorkerTests
{
    private const string Preamble = "#nullable enable\nusing System;\nusing SharpProof.Attributes;\n";

    [TestCase("n", "value.Value", true)]
    [TestCase("n", "value.Value + 1", false)]
    [TestCase("n + 1", "value.Value + 1", true)]
    public async Task SourceConversionsUseTheActualOperatorResult(string expected, string body, bool proven)
    {
        var result = await ResultAsync($$"""
            public readonly struct Meters
            {
                public readonly int Value;
                public Meters(int value) { Value = value; }
                public static explicit operator int(Meters value) => {{body}};
            }

            public static int M(int n)
            {
                Contract.Ensures(Contract.Result<int>() == {{expected}});
                return (int)new Meters(n);
            }
            """, TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), result.Reason.ToString());
    }

    [TestCase("implicit operator int[][]", "grid", "value.Height", true)]
    [TestCase("implicit operator int[][]", "grid", "value.Height + 1", false)]
    [TestCase("int[][] operator -", "-grid", "value.Height", true)]
    [TestCase("int[][] operator -", "-grid", "value.Height + 1", false)]
    public async Task SourceOperatorsPreserveJaggedArrayLength(string signature, string expression, string height, bool proven)
    {
        var result = await ResultAsync($$"""
            public readonly struct Grid
            {
                public readonly int Height;
                public Grid(int height) { Height = height; }
                public static {{signature}}(Grid value) => new int[{{height}}][];
            }

            public static int M(int height)
            {
                Contract.Requires(height == 2);
                Contract.Ensures(Contract.Result<int>() == height);
                var grid = new Grid(height);
                int[][] batch = {{expression}};
                return batch.Length;
            }
            """, TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), result.Reason.ToString());
    }

    [TestCase("implicit operator int[][]", "grid")]
    [TestCase("int[][] operator -", "-grid")]
    public async Task JaggedArrayOperatorsCannotHideStaticWrites(string signature, string expression)
    {
        var result = await ResultAsync($$"""
            public static int Calls;
            public readonly struct Grid
            {
                public static {{signature}}(Grid value)
                {
                    Calls++;
                    return new int[2][];
                }
            }

            [EnforcePure] public static int M(Grid grid)
            {
                int[][] batch = {{expression}};
                return batch.Length;
            }
            """, TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("[DoesNotThrow] public static double M(nint x) => (double)x;")]
    [TestCase("[DoesNotThrow] public static float M(nuint x) => (float)x;")]
    [TestCase("[DoesNotThrow] public static nint M(double x) => unchecked((nint)x);")]
    [TestCase("[DoesNotThrow] public static nuint M(float x) => unchecked((nuint)x);")]
    [TestCase("[DoesNotThrow] public static nint M(double x) { try { return checked((nint)x); } catch (OverflowException) { return 0; } }")]
    [TestCase("[DoesNotThrow] public static long? M(nint? x) => checked((long?)x);")]
    [TestCase("[DoesNotThrow] public static ulong? M(nuint? x) => checked((ulong?)x);")]
    [TestCase("[DoesNotThrow] public static nint? M(int? x) => checked((nint?)x);")]
    [TestCase("[DoesNotThrow] public static int? M(nint? x) => unchecked((int?)x);")]
    [TestCase("[DoesNotThrow] public static int? M(nint? x) { try { return checked((int?)x); } catch (OverflowException) { return 0; } }")]
    [TestCase("[DoesNotThrow] public static int M(nint? x) { try { return unchecked((int)x); } catch (Exception) { return 0; } }")]
    [TestCase("[DoesNotThrow] public static int M<T>(T x) { try { return (int)(object)x; } catch (InvalidCastException) { return 0; } catch (NullReferenceException) { return -1; } }")]
    [TestCase(
        "[DoesNotThrow] public static bool? M(Flag? f) { Contract.Requires(f == null); return f; } "
        + "public readonly struct Flag { public readonly int N; public static implicit operator bool(Flag f) { if (f.N == 0) throw new InvalidOperationException(); return true; } }"
    )]
    public async Task SoundConversionAndOperatorClaimsAreProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        var result = await ResultAsync(member, TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("[DoesNotThrow] public static nint M(double x) => checked((nint)x);")]
    [TestCase("[DoesNotThrow] public static nuint M(float x) => checked((nuint)x);")]
    [TestCase("[DoesNotThrow] public static int? M(nint? x) => checked((int?)x);")]
    [TestCase("[DoesNotThrow] public static nint? M(long? x) => checked((nint?)x);")]
    [TestCase("[DoesNotThrow] public static int M(nint? x) => unchecked((int)x);")]
    [TestCase("[DoesNotThrow] public static int M<T>(T x) => (int)(object)x;")]
    [TestCase("[DoesNotThrow] public static int M<T>(T x) { try { return (int)(object)x; } catch (InvalidCastException) { return 0; } }")]
    [TestCase(
        "[DoesNotThrow] public static byte M(Token t) => checked((byte)t); "
        + "public readonly struct Token { public static implicit operator int(Token t) => 300; }"
    )]
    [TestCase(
        "public static int M(int n) { Contract.Ensures(Contract.Result<int>() == n); var v = new Value(n); bool _ = v; return v.Number; } "
        + "public readonly struct Value { public readonly int Number; public Value(int n) { Number = n; } public static implicit operator bool(in Value x) => Environment.TickCount != 0; }"
    )]
    [TestCase(
        "[DoesNotThrow] public static Flag M(Flag a, Flag b) => a && b; "
        + "public readonly struct Flag { public static bool operator true(in Flag x) => Environment.TickCount != 0; public static bool operator false(in Flag x) => Environment.TickCount == 0; public static Flag operator &(in Flag x, in Flag y) => x; }"
    )]
    public async Task UnsoundConversionAndOperatorClaimsAreNotProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        var result = await ResultAsync(member, TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("public static int M(Grid a, Grid b) { Contract.Ensures(Contract.Result<int>() == 1); var _ = a + b; return 1; }", true)]
    [TestCase("public static int M(Grid a, int[][] b) { Contract.Ensures(Contract.Result<int>() == 1); a += b; return 1; }", true)]
    [TestCase("[DoesNotThrow] public static int M(Grid a, int[][] b) { try { var _ = a - b; return 0; } catch (Exception) { return 1; } }", true)]
    [TestCase("[EnforcePure] public static int M(Grid a, Grid b) { int[][] r = a + b; return r.Length; }", false)]
    [TestCase("[DoesNotThrow] public static int M(Grid a, Grid b) { int[][] r = a + b; return r.Length; }", false)]
    [TestCase("[ZeroAllocations] public static int M(Grid a, Grid b) { int[][] r = a + b; return r.Length; }", false)]
    [TestCase("[EnforcePure] public static int M(Grid a, int[][] b) { a += b; return 0; }", false)]
    [TestCase("public static int M(Grid a, int[][] b) { Contract.Requires(b != null && b.Length == 2); Contract.Ensures(Contract.Result<int>() == 2); var _ = a - b; return b.Length; }", false)]
    public async Task ExternalBinaryJaggedOperatorsPreserveSoundness(string member, bool proven)
    {
        ArgumentNullException.ThrowIfNull(member);
        var cancellationToken = TestContext.CurrentContext.CancellationToken;
        const string librarySource = """
            public readonly struct Grid
            {
                public static int Calls;
                public static int[][] operator +(Grid a, Grid b) { Calls++; return new int[2][]; }
                public static Grid operator +(Grid a, int[][] b) { Calls++; return a; }
                public static Grid operator -(Grid a, in int[][] b) { Calls++; return a; }
            }
            """;
        var library = TestCompilation.Create("ExternalBinaryGridLibrary", librarySource);
        using var directory = new TempDirectory("sharpproof-grid-");
        var path = Path.Combine(directory.FullName, "GridLibrary.dll");
        var emitted = library.Emit(path, cancellationToken: cancellationToken);
        Assert.That(emitted.Success, Is.True, string.Join(Environment.NewLine, emitted.Diagnostics));
        var empty = TestCompilation.Create("GridConsumer", "public static class Empty { }");
        var compilation = empty
            .AddReferences(MetadataReference.CreateFromFile(path))
            .AddSyntaxTrees(
                CSharpSyntaxTree.ParseText(
                    Preamble + "public static class C { " + member + " }\n",
                    (CSharpParseOptions)empty.SyntaxTrees[0].Options,
                    "Subject.cs",
                    cancellationToken: cancellationToken
                )
            );
        CompilationAssert.NoErrors(compilation);
        using var project = await ShadowTestProject.CreateAsync(
            CompilerManifestArtifactProducer.Create(
                compilation,
                "/project",
                "net10.0",
                WorkerFeatureSet.All,
                new ClaimManifestBuilder(compilation).Build(),
                WorkerBudgets.DefaultMaximumExpressionDepth,
                cancellationToken
            )
        );
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, cancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal)
            && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        var result = response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var project = await ShadowTestProject.CreateAsync(Preamble + "public static class C { " + member + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, cancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal)
            && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
