using System.Collections.Immutable;
using NUnit.Framework;

namespace SharpProof.Analyzer.Test;

[TestFixture]
public sealed class AdvisoryEffectDiagnosticsTests
{
    [TestCase("[ZeroAllocations]", "var box = new object(); return x;", "SP0045", "'new object()' may allocate")]
    [TestCase("[ZeroAllocations]", "dynamic value = x; return (int)value;", "SP0045", "'x' may allocate")]
    [TestCase("[DoesNotThrow]", "return 10 / x;", "SP0046", "System.DivideByZeroException")]
    [TestCase("[EnforcePure]", "State = x; return x;", "SP0002", "")]
    [TestCase("[AllowedCapabilities(SharpProofCapability.None)]", "lock (gate) { } return x;", "SP0016", "Synchronization")]
    [TestCase("[EffectContract(SharpProofEffect.None, Complete = true)]", "State = x; return x;", "SP0052", "WritesStaticState")]
    public async Task ReportsTheFirstSiteThatCouldViolateAClaim(string attribute, string body, string id, string detail)
    {
        ArgumentNullException.ThrowIfNull(attribute);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(detail);
        ArgumentNullException.ThrowIfNull(id);

        var factory = new RecordingSessionFactory();
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(Source(attribute, body), "effects", [id], new SharpProofAnalyzer(factory));

        using (Assert.EnterMultipleScope())
        {
            AnalyzerTestHost.AssertIds(diagnostics, [id]);
            AnalyzerTestHost.AssertMessageContains(diagnostics[0], detail);
            Assert.That(factory.Outcomes["Target"], Is.EqualTo(AnalyzerSemanticOutcome.Unknown));
        }
    }

    [Test]
    public async Task RuntimeFaultsUseCoreLibraryTypesEvenWhenTheSourceDefinesTheSameName()
    {
        const string shadow = " namespace System { public sealed class DivideByZeroException : Exception { } }";
        var allowed = await AnalyzerTestHost.AnalyzeAsync(
            Source("[AllowedExceptions(typeof(System.ArithmeticException))]", "return 10 / x;") + shadow,
            "effects",
            ["SP0046"]
        );
        var unrelated = await AnalyzerTestHost.AnalyzeAsync(
            Source("[AllowedExceptions(typeof(System.DivideByZeroException), typeof(System.OverflowException))]", "return 10 / x;")
                + shadow,
            "effects",
            ["SP0046"]
        );

        using (Assert.EnterMultipleScope())
        {
            AnalyzerTestHost.AssertIds(allowed, []);
            AnalyzerTestHost.AssertIds(unrelated, ["SP0046"]);
        }
    }

    [Test]
    public async Task ACompanionEffectClaimIsAdvisedOnTheTarget()
    {
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            """
            using SharpProof.Attributes;
            public static class Fixture { public static int Target(int x) => 10 / x; }
            [ContractFor(typeof(Fixture))]
            public static class FixtureContracts { [DoesNotThrow] public static int Target(int x) => 0; }
            """,
            "effects",
            ["SP0046"]
        );

        AnalyzerTestHost.AssertIds(diagnostics, ["SP0046"]);
    }

    [Test]
    public async Task ACompanionAllowanceDoesNotWidenTheTargetsAllowance()
    {
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            """
            using SharpProof.Attributes;
            public static class Fixture {
                [AllowedCapabilities(SharpProofCapability.None)]
                public static int Target(object gate) { lock (gate) { } return 0; }
            }
            [ContractFor(typeof(Fixture))]
            public static class FixtureContracts {
                [AllowedCapabilities(SharpProofCapability.Synchronization)]
                public static int Target(object gate) => 0;
            }
            """,
            "effects",
            ["SP0016"]
        );

        AnalyzerTestHost.AssertIds(diagnostics, ["SP0016"]);
    }

    [Test]
    public async Task ABodyWithoutViolatingSitesIsStillNotProven()
    {
        var factory = new RecordingSessionFactory();
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            Source("[ZeroAllocations, EnforcePure, DoesNotThrow]", "return x + 1;"),
            "effects",
            ["SP0002", "SP0045", "SP0046", "SP0047"],
            new SharpProofAnalyzer(factory)
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(diagnostics, Is.Empty);
            Assert.That(factory.Outcomes["Target"], Is.EqualTo(AnalyzerSemanticOutcome.Unknown));
        }
    }

    [TestCase("public static ref readonly int Target() => ref F;", true)]
    [TestCase("public static ref readonly int Target() { F++; return ref F; }", true)]
    [TestCase("public static ref int Target() => ref F;", true)]
    [TestCase("public static ref readonly int Target(in int x) => ref x;", true)]
    [TestCase("public static ref int Target(int[] a, int i) => ref a[i];", false)]
    public async Task ReferenceReturnZeroAllocationsSummaryReflectsAddressEffects(string method, bool clean)
    {
        ArgumentNullException.ThrowIfNull(method);

        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            "using SharpProof.Attributes; public static class C { static int F; [ZeroAllocations] " + method + " }",
            "effects",
            ["SP0045", "SP0047"]
        );

        AnalyzerTestHost.AssertIds(diagnostics, clean ? [] : ["SP0045"]);
    }

    [TestCase("[EnforcePure] public static int Target(ref int x) => x;", new string[0], "")]
    [TestCase("[ZeroAllocations] public static int Target(ref int x, int y) => x + y;", new string[0], "")]
    [TestCase("[EnforcePure] public static int Target(in Cell cell) => cell.Value;", new string[0], "")]
    [TestCase("[EnforcePure] public static int Target(ref int x) { int Read(ref int v) => v; return Read(ref x); }", new string[0], "")]
    [TestCase("[EffectContract(SharpProofEffect.WritesArgumentState | SharpProofEffect.ReadsArgumentState, Complete = true)] public static void Target(ref int x) { x = x + 1; }", new string[0], "")]
    [TestCase("[EnforcePure] public static void Target(ref int x) { x = 1; }", new[] { "SP0002" }, "")]
    [TestCase("[EnforcePure] public static void Target(out int x) { x = 1; }", new[] { "SP0002" }, "")]
    [TestCase("[EnforcePure] public static void Target(ref Cell cell, Cell next) { cell = next; }", new[] { "SP0002" }, "")]
    [TestCase("[EnforcePure] public static void Target(ref Cell cell) { cell.Value = 1; }", new[] { "SP0047" }, "Advisory:Lowering:UnsupportedOperationKind", true)]
    [TestCase("[EnforcePure] public static void Target(ref int a, ref int b) { a = b; }", new[] { "SP0002" }, "")]
    [TestCase("[EnforcePure] public static void Target(ISink sink, ref int x) { sink.Write(ref x); }", new[] { "SP0047" }, "Advisory:Lowering:UnsupportedOperationKind", true)]
    [TestCase("[EnforcePure] public static void Target(ref int x) { void Set(ref int v) { v = 1; } Set(ref x); }", new[] { "SP0002" }, "")]
    [TestCase("[EffectContract(SharpProofEffect.None, Complete = true)] public static void Target(ref int x) { x = 1; }", new[] { "SP0052" }, "WritesArgumentState")]
    [TestCase("[DoesNotThrow] public static void Target(out int x) { x = 1; throw new System.InvalidOperationException(); }", new[] { "SP0046" }, "")]
    public async Task ByReferenceParametersAreAnalyzedWithoutReturningByReference(string method, string[] expectedIds, string detail, bool abstains = false)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(expectedIds);
        ArgumentNullException.ThrowIfNull(detail);

        var factory = new RecordingSessionFactory();
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            "using SharpProof.Attributes; public struct Cell { public int Value; } "
                + "public interface ISink { void Write(ref int value); } "
                + "public static class C { "
                + method
                + " }",
            "effects",
            ["SP0002", "SP0045", "SP0046", "SP0047", "SP0052"],
            new SharpProofAnalyzer(factory)
        );

        using (Assert.EnterMultipleScope())
        {
            AnalyzerTestHost.AssertIds(diagnostics, [.. expectedIds]);
            if (detail.Length > 0)
            {
                AnalyzerTestHost.AssertMessageContains(diagnostics[0], detail);
            }
            Assert.That(factory.Outcomes["Target"], Is.EqualTo(abstains ? AnalyzerSemanticOutcome.Abstained : AnalyzerSemanticOutcome.Unknown));
        }
    }

    [TestCase("x = 0; return Need(x);", true)]
    [TestCase("x = 1; return Need(x);", false)]
    public async Task CallPreconditionAdvisoryAnalyzesMethodsWithByReferenceParameters(string body, bool warns)
    {
        ArgumentNullException.ThrowIfNull(body);

        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            "using SharpProof.Attributes; public static class C { "
                + "static int Need(int v) { Contract.Requires(v > 0); return v; } "
                + "public static int Target(ref int x) { "
                + body
                + " } }",
            "contracts",
            ["SP0027", "SP0047"]
        );

        AnalyzerTestHost.AssertIds(diagnostics, warns ? ["SP0027"] : []);
    }

    [TestCase("public static ref readonly int Target() => ref F;", true)]
    [TestCase("public static ref int Target() => ref F;", true)]
    [TestCase("public static ref readonly int Target(in int x) => ref x;", true)]
    [TestCase("public static ref readonly int Target() { F++; return ref F; }", false)]
    public async Task ReferenceReturnPuritySummaryDetectsWritesBeforeReturn(string method, bool clean)
    {
        ArgumentNullException.ThrowIfNull(method);

        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            "using SharpProof.Attributes; public static class C { static int F; [EnforcePure] " + method + " }",
            "effects",
            ["SP0002", "SP0047"]
        );

        AnalyzerTestHost.AssertIds(diagnostics, clean ? [] : ["SP0002"]);
    }

    [TestCase("public struct C { static int F; [ZeroAllocations] public static ref readonly int Target() => ref F; }", true)]
    [TestCase("public sealed class C<T> { T F; [ZeroAllocations] public ref readonly T Target() => ref F; }", true)]
    [TestCase(
        "public struct C { static int F; static C() { System.Console.WriteLine(); } [ZeroAllocations] public static ref readonly int Target() => ref F; }",
        false
    )]
    [TestCase(
        "public sealed class C<T> { static T F; static C() { System.Console.WriteLine(); } [ZeroAllocations] public static ref readonly T Target() => ref F; }",
        false
    )]
    public async Task StructStaticAndGenericTypeFieldAddressesKeepEntryInitialization(string type, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(type);

        var diagnostics = await AnalyzerTestHost.AnalyzeAsync("using SharpProof.Attributes; " + type, "effects", ["SP0045", "SP0047"]);

        AnalyzerTestHost.AssertIds(diagnostics, admitted ? [] : ["SP0047"]);
    }

    [Test]
    public async Task ABodyTheIrCannotLowerIsReportedIncomplete()
    {
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            Source("[ZeroAllocations]", "var reference = __makeref(x); return __refvalue(reference, int);"),
            "effects",
            ["SP0047"]
        );

        AnalyzerTestHost.AssertIds(diagnostics, ["SP0047"]);
    }

    [TestCase("System.Exception", "System.InvalidOperationException", false)]
    [TestCase("System.ArgumentException", "System.InvalidOperationException", true)]
    [TestCase("System.InvalidOperationException", "System.InvalidOperationException", true)]
    [TestCase("System.InvalidOperationException", "System.InvalidOperationException", false, true)]
    public async Task ExplicitThrowsRespectAllowedExceptionTypes(string allowed, string thrown, bool warns, bool explicitMessage = false)
    {
        ArgumentNullException.ThrowIfNull(allowed);
        ArgumentNullException.ThrowIfNull(thrown);

        var factory = new RecordingSessionFactory();
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            Source($"[AllowedExceptions(typeof({allowed}))]", $"throw new {thrown}(" + (explicitMessage ? "\"message\"" : "") + ");"),
            "effects",
            ["SP0046"],
            new SharpProofAnalyzer(factory)
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(diagnostics.Select(static diagnostic => diagnostic.Id), warns ? Is.EqualTo(["SP0046"]) : Is.Empty);
            Assert.That(factory.Outcomes["Target"], Is.EqualTo(AnalyzerSemanticOutcome.Unknown));
        }
    }

    [TestCase("System.ArgumentException", "return 10 / x;", true)]
    [TestCase("System.ArithmeticException", "return 10 / x;", false)]
    [TestCase("System.Exception", "return 10 / x;", false)]
    [TestCase("System.OverflowException", "try { _ = 10 / x; } catch (System.Exception) { } return checked(x + 1);", false)]
    [TestCase(
        "System.InvalidOperationException",
        "try { return 10 / x; } catch (System.Exception) { throw new System.InvalidOperationException(\"message\"); }",
        false
    )]
    [TestCase("System.OverflowException", "try { return 10 / x; } catch (System.Exception) { throw; }", true)]
    [TestCase("System.ArgumentException", "throw new System.InvalidOperationException(\"message\");", true)]
    [TestCase("System.InvalidOperationException", "throw new System.InvalidOperationException(\"message\");", false)]
    public async Task EffectContractChecksExceptionTypesAfterPermittingThrows(string allowed, string body, bool warns)
    {
        ArgumentNullException.ThrowIfNull(allowed);
        ArgumentNullException.ThrowIfNull(body);

        var factory = new RecordingSessionFactory();
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            Source(
                "[EffectContract(SharpProofEffect.Throws | SharpProofEffect.Allocates, "
                    + $"ThrownExceptions = new[] {{ typeof({allowed}) }}, Complete = true)]",
                body
            ),
            "effects",
            ["SP0052", "SP0047", "SP0024"],
            new SharpProofAnalyzer(factory)
        );

        AnalyzerTestHost.AssertIds(diagnostics, warns ? ["SP0052"] : []);
        if (warns)
        {
            AnalyzerTestHost.AssertMessageContains(diagnostics[0], "undeclared effects: Throws");
        }

        Assert.That(factory.Outcomes["Target"], Is.EqualTo(AnalyzerSemanticOutcome.Unknown));
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task EffectContractAccountsForCaughtAndEscapingFaultAllocations(bool declaresAllocation, bool catchesException)
    {
        var effects = "SharpProofEffect.Throws" + (declaresAllocation ? " | SharpProofEffect.Allocates" : "");
        var body = catchesException ? "try { return 10 / x; } catch (System.Exception) { return 0; }" : "return 10 / x;";
        var factory = new RecordingSessionFactory();
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            Source("[EffectContract(" + effects + ", ThrownExceptions = new[] { typeof(System.Exception) }, Complete = true)]", body),
            "effects",
            ["SP0052", "SP0047", "SP0024"],
            new SharpProofAnalyzer(factory)
        );

        AnalyzerTestHost.AssertIds(diagnostics, declaresAllocation ? [] : ["SP0052"]);
        if (!declaresAllocation)
        {
            AnalyzerTestHost.AssertMessageContains(diagnostics[0], "undeclared effects: Allocates");
        }

        Assert.That(factory.Outcomes["Target"], Is.EqualTo(AnalyzerSemanticOutcome.Unknown));
    }

    [Test]
    public async Task CaughtFaultNeedsAllocationPermissionWithoutAnEscapingThrowPermission()
    {
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            Source(
                "[EffectContract(SharpProofEffect.Allocates, Complete = true)]",
                "try { return 10 / x; } catch (System.Exception) { return 0; }"
            ),
            "effects",
            ["SP0052", "SP0047", "SP0024"]
        );

        Assert.That(diagnostics, Is.Empty);
    }

    [TestCase("SharpProofEffect.None", true)]
    [TestCase("SharpProofEffect.Throws, ThrownExceptions = new[] { typeof(System.InvalidOperationException) }", false)]
    public async Task ATrustedBoundaryDecidesTheClaimsItsContractSatisfies(string effects, bool proven)
    {
        ArgumentNullException.ThrowIfNull(effects);

        var factory = new RecordingSessionFactory();
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            "using SharpProof.Attributes; public static class Fixture { [SharpProofTrusted(\"Reviewed.\")] "
                + "[EffectContract("
                + effects
                + ", Complete = true)] [DoesNotThrow] public static extern int Target(); }",
            "effects",
            ["SP0046"],
            new SharpProofAnalyzer(factory)
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(diagnostics.Select(static diagnostic => diagnostic.Id), proven ? Is.Empty : Is.EqualTo(["SP0046"]));
            Assert.That(factory.Outcomes["Target"], Is.EqualTo(proven ? AnalyzerSemanticOutcome.Proven : AnalyzerSemanticOutcome.Unknown));
        }
    }

    private static string Source(string attribute, string body)
    {
        ArgumentNullException.ThrowIfNull(attribute);
        ArgumentNullException.ThrowIfNull(body);
        return "using SharpProof.Attributes; public static class Fixture { public static int State; "
            + attribute
            + " public static int Target(int x, object gate) { "
            + body
            + " } }";
    }
}
