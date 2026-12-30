using NUnit.Framework;
using SharpProof.Gates.Corpus;

namespace SharpProof.Gates.Test;

public sealed partial class BlockerCensusTests
{
    private const string BranchCoveredStaticDeclarations = """
        public static class D
        {
            static readonly int Seed = System.Console.Read();
            public static int Read(int x) => Seed + x;
            public static int ReadSeed() => Seed;
            public static int ReadOther() => Seed + 1;
        }
        public static class U
        {
            static readonly int Seed = System.Console.Read();
            public static int Read(int x) => Seed + x;
        }
        """;

    [TestCase("public static int M(bool c, int x) { int s; if (c) { s = D.ReadSeed(); } else { s = D.ReadSeed(); } return D.Read(x) + s; }")]
    [TestCase("public static int M(bool c, bool d, int x) { int s; if (c) { s = D.ReadSeed(); } else if (d) { s = D.ReadSeed(); } else { s = D.ReadSeed(); } return D.Read(x) + s; }")]
    [TestCase("public static int M(bool c, bool d, int x) { int s; if (c) { if (d) { s = D.ReadSeed(); } else { s = D.ReadSeed(); } } else { s = D.ReadSeed(); } return D.Read(x) + s; }")]
    [TestCase("public static int M(bool c, int x) { int s; if (c) { s = D.ReadSeed(); } else { s = D.ReadOther(); } return D.Read(x) + s; }")]
    [TestCase("public static int M(bool c, int x) { int s; if (c) { s = D.Read(x); } else { s = D.Read(x); } return D.Read(s); }")]
    [TestCase("public static int M(bool c, int x) { int s; if (c) { s = D.ReadSeed(); s++; } else { s = D.ReadSeed(); s--; } return D.Read(x) + s; }")]
    [TestCase("public static int M(bool c, bool d, int x) { int s; if (c) { s = D.ReadSeed(); } else { s = D.ReadSeed(); } if (d) { return D.Read(x) + s; } return s; }")]
    [TestCase("public static int M(bool c, int x) { if (c) { _ = D.ReadSeed(); } else { _ = D.ReadSeed(); } return D.Read(x); }")]
    public void StaticCallsAfterCoveringConditionalArmsLowerExactly(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var (compilation, declaration) = Compile(
            BranchCoveredStaticDeclarations + "public static class C { " + member + " }");
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }

    [TestCase("public static int M(bool c, int x) { int s = 0; if (c) { s = D.ReadSeed(); } return D.Read(x) + s; }")]
    [TestCase("public static int M(bool c, int x) { int s; if (c) { s = D.ReadSeed(); } else { s = U.Read(x); } return D.Read(x) + s; }")]
    [TestCase("public static int M(bool c, int x) { int s = 0; while (c) { s = D.ReadSeed(); } return D.Read(x) + s; }")]
    [TestCase("public static int M(bool c, int x) { if (c) { return x; } int s = D.ReadSeed(); return D.Read(x) + s; }")]
    public void StaticCallsAfterNonCoveringBranchesKeepTheTypeInitializerLabel(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var (compilation, declaration) = Compile(
            BranchCoveredStaticDeclarations + "public static class C { " + member + " }");
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Does.Contain("UnsupportedOperationKind: call source class static [type-initializer]"), string.Join(" ; ", labels));
    }
}
