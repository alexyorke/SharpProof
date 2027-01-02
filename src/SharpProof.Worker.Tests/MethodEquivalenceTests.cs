using System.Collections.Immutable;
using System.Text.Json;
using NUnit.Framework;
using SharpProof.Worker.Launcher;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class MethodEquivalenceTests
{
    [Test]
    public async Task EquivalentArithmeticRefactoringIsProven()
    {
        const string source = """
            using SharpProof.Attributes;
            public static class Subject {
                [EquivalentTo("double-unchecked")]
                public static int DoubleAdd(int x) => unchecked(x + x);

                [EquivalentTo("double-unchecked")]
                public static int DoubleMul(int x) => unchecked(x * 2);
            }
            """;

        var response = await VerifyAsync(source);
        var claim = SingleEquivalenceClaim(response);

        Assert.That(claim.Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
        Assert.That(claim.Result.Reason, Is.EqualTo(WorkerClaimReason.None));
        Assert.That(claim.Result.EquivalenceWitness, Is.Null);
    }

    [Test]
    public async Task EquivalentBranchRefactoringMaxIsProven()
    {
        const string source = """
            using SharpProof.Attributes;
            public static class Subject {
                [EquivalentTo("max")]
                public static int MaxIf(int a, int b) {
                    if (a > b) {
                        return a;
                    }
                    return b;
                }

                [EquivalentTo("max")]
                public static int MaxTernary(int a, int b) => a >= b ? a : b;
            }
            """;

        var response = await VerifyAsync(source);
        var claim = SingleEquivalenceClaim(response);

        Assert.That(claim.Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
    }

    [Test]
    public async Task EquivalentBooleanDeMorganRefactoringIsProven()
    {
        const string source = """
            using SharpProof.Attributes;
            public static class Subject {
                [EquivalentTo("demorgan")]
                public static bool Left(bool a, bool b) => !(a && b);

                [EquivalentTo("demorgan")]
                public static bool Right(bool a, bool b) => !a || !b;
            }
            """;

        var response = await VerifyAsync(source);
        var claim = SingleEquivalenceClaim(response);

        Assert.That(claim.Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
    }

    [Test]
    public async Task EquivalentDivisionWithMatchingExceptionsIsProven()
    {
        const string source = """
            using SharpProof.Attributes;
            public static class Subject {
                [EquivalentTo("div")]
                public static int DivA(int a, int b) => a / b;

                [EquivalentTo("div")]
                public static int DivB(int a, int b) => unchecked(a + 0) / b;
            }
            """;

        var response = await VerifyAsync(source);
        var claim = SingleEquivalenceClaim(response);

        Assert.That(claim.Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
    }

    [Test]
    public async Task EquivalentUnderSharedPreconditionIsProven()
    {
        const string source = """
            using SharpProof.Attributes;
            public static class Subject {
                [EquivalentTo("abs-pos")]
                public static int AbsA(int x) {
                    Contract.Requires(x > 0);
                    return x < 0 ? unchecked(-x) : x;
                }

                [EquivalentTo("abs-pos")]
                public static int AbsB(int x) {
                    Contract.Requires(x >= 1);
                    return x;
                }
            }
            """;

        var response = await VerifyAsync(source);
        var claim = SingleEquivalenceClaim(response);

        Assert.That(claim.Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
    }

    [Test]
    public async Task InstanceMethodsIgnoringReceiverAreProven()
    {
        const string source = """
            using SharpProof.Attributes;
            public class Subject {
                [EquivalentTo("instance-ignore")]
                public int IncA(int x) => unchecked(x + 1);

                [EquivalentTo("instance-ignore")]
                public int IncB(int x) => unchecked(1 + x);
            }
            """;

        var response = await VerifyAsync(source);
        var claim = SingleEquivalenceClaim(response);

        Assert.That(claim.Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
    }

    [Test]
    public async Task InstanceMethodDivergenceIgnoringReceiverIsRefuted()
    {
        const string source = """
            using SharpProof.Attributes;
            public class Subject {
                [EquivalentTo("instance-diverge")]
                public int IncA(int x) => unchecked(x + 1);

                [EquivalentTo("instance-diverge")]
                public int IncB(int x) => unchecked(x + 2);
            }
            """;

        var response = await VerifyAsync(source);
        var claim = SingleEquivalenceClaim(response);

        Assert.That(claim.Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted));
        Assert.That(claim.Result.EquivalenceWitness, Is.Not.Null);
    }

    [Test]
    public async Task UnusedObjectParameterIsProven()
    {
        const string source = """
            using SharpProof.Attributes;
            public static class Subject {
                [EquivalentTo("object-ignore")]
                public static int IncA(object o, int x) => unchecked(x + 1);

                [EquivalentTo("object-ignore")]
                public static int IncB(object o, int x) => unchecked(1 + x);
            }
            """;

        var response = await VerifyAsync(source);
        var claim = SingleEquivalenceClaim(response);

        Assert.That(claim.Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
    }

    [Test]
    public async Task ObjectNullComparisonRefactoringIsProven()
    {
        const string source = """
            using SharpProof.Attributes;
            public static class Subject {
                [EquivalentTo("object-null")]
                public static int IsNullA(object o) => o == null ? 1 : 0;

                [EquivalentTo("object-null")]
                public static int IsNullB(object o) => o != null ? 0 : 1;
            }
            """;

        var response = await VerifyAsync(source);
        var claim = SingleEquivalenceClaim(response);

        Assert.That(claim.Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
    }

    [Test]
    public async Task ObjectNullComparisonDivergenceIsRefuted()
    {
        const string source = """
            using SharpProof.Attributes;
            public static class Subject {
                [EquivalentTo("object-null-diverge")]
                public static int IsNullA(object o) => o == null ? 1 : 0;

                [EquivalentTo("object-null-diverge")]
                public static int AlwaysZero(object o) => 0;
            }
            """;

        var response = await VerifyAsync(source);
        var claim = SingleEquivalenceClaim(response);

        Assert.That(claim.Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted));
        Assert.That(claim.Result.EquivalenceWitness, Is.Not.Null);
        Assert.That(claim.Result.EquivalenceWitness!.Counterexample, Does.Contain("o = null"));
    }

    [Test]
    public async Task ObjectArrayLengthRefactoringIsProven()
    {
        const string source = """
            using SharpProof.Attributes;
            public static class Subject {
                [EquivalentTo("object-array-length")]
                public static int LenA(object[] a) => a.Length;

                [EquivalentTo("object-array-length")]
                public static int LenB(object[] a) => a.Length > 0 ? a.Length : 0;
            }
            """;

        var response = await VerifyAsync(source);
        var claim = SingleEquivalenceClaim(response);

        Assert.That(claim.Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
    }

    [Test]
    public async Task DistinctReferenceParametersAreNotConflated()
    {
        const string source = """
            using SharpProof.Attributes;
            public static class Subject {
                [EquivalentTo("ref-identity")]
                public static int SameRef(object a, object b) => a == b ? 1 : 0;

                [EquivalentTo("ref-identity")]
                public static int AlwaysOne(object a, object b) => 1;
            }
            """;

        var response = await VerifyAsync(source);
        var claim = SingleEquivalenceClaim(response);

        Assert.That(claim.Result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    [Test]
    public async Task OffByOneMismatchIsRefutedWithConcreteInputsAndOutputs()
    {
        const string source = """
            using SharpProof.Attributes;
            public static class Subject {
                [EquivalentTo("lt-vs-le")]
                public static bool LessThanTen(int x) => x < 10;

                [EquivalentTo("lt-vs-le")]
                public static bool LessThanOrEqualTen(int x) => x <= 10;
            }
            """;

        var response = await VerifyAsync(source);
        var claim = SingleEquivalenceClaim(response);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(claim.Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted));
            Assert.That(claim.Result.Reason, Is.EqualTo(WorkerClaimReason.None));
            Assert.That(claim.Result.Model, Has.Length.EqualTo(1));
            Assert.That(claim.Result.Model[0].Value, Is.EqualTo("10"));
            Assert.That(claim.Result.EquivalenceWitness, Is.Not.Null);
            Assert.That(claim.Result.EquivalenceWitness!.EquivalenceId, Is.EqualTo("lt-vs-le"));
            Assert.That(claim.Result.EquivalenceWitness.LeftOutcome, Is.EqualTo("true"));
            Assert.That(claim.Result.EquivalenceWitness.RightOutcome, Is.EqualTo("false"));
            Assert.That(claim.Result.EquivalenceWitness.Counterexample, Does.Contain("x = 10"));
            Assert.That(claim.Result.EquivalenceWitness.Counterexample, Does.Contain("Subject.LessThanOrEqualTen => true"));
            Assert.That(claim.Result.EquivalenceWitness.Counterexample, Does.Contain("Subject.LessThanTen => false"));
        }
    }

    [Test]
    public async Task ArithmeticMismatchIsRefutedWithConcreteInputsAndOutputs()
    {
        const string source = """
            using SharpProof.Attributes;
            public static class Subject {
                [EquivalentTo("inc")]
                public static int AddOne(int x) => unchecked(x + 1);

                [EquivalentTo("inc")]
                public static int AddTwo(int x) => unchecked(x + 2);
            }
            """;

        var response = await VerifyAsync(source);
        var claim = SingleEquivalenceClaim(response);

        Assert.That(claim.Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted));
        Assert.That(claim.Result.EquivalenceWitness, Is.Not.Null);

        var xValue = int.Parse(claim.Result.Model.Single().Value, System.Globalization.CultureInfo.InvariantCulture);
        var expectedOne = unchecked(xValue + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var expectedTwo = unchecked(xValue + 2).ToString(System.Globalization.CultureInfo.InvariantCulture);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(claim.Result.EquivalenceWitness!.LeftOutcome, Is.EqualTo(expectedOne));
            Assert.That(claim.Result.EquivalenceWitness.RightOutcome, Is.EqualTo(expectedTwo));
            Assert.That(claim.Result.EquivalenceWitness.Counterexample, Does.Contain("Inputs: x = " + xValue));
            Assert.That(claim.Result.EquivalenceWitness.Counterexample, Does.Contain("Subject.AddOne => " + expectedOne));
            Assert.That(claim.Result.EquivalenceWitness.Counterexample, Does.Contain("Subject.AddTwo => " + expectedTwo));
        }
    }

    [Test]
    public async Task CheckedVsUncheckedOverflowIsRefutedWithConcreteOverflowWitness()
    {
        const string source = """
            using SharpProof.Attributes;
            public static class Subject {
                [EquivalentTo("overflow")]
                public static int CheckedInc(int x) => checked(x + 1);

                [EquivalentTo("overflow")]
                public static int UncheckedInc(int x) => unchecked(x + 1);
            }
            """;

        var response = await VerifyAsync(source);
        var claim = SingleEquivalenceClaim(response);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(claim.Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted));
            Assert.That(claim.Result.Model.Single().Value, Is.EqualTo(int.MaxValue.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            Assert.That(claim.Result.EquivalenceWitness, Is.Not.Null);
            Assert.That(claim.Result.EquivalenceWitness!.LeftOutcome, Is.EqualTo("throws OverflowException"));
            Assert.That(claim.Result.EquivalenceWitness.RightOutcome, Is.EqualTo(int.MinValue.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            Assert.That(claim.Result.EquivalenceWitness.Counterexample, Does.Contain("x = 2147483647"));
            Assert.That(claim.Result.EquivalenceWitness.Counterexample, Does.Contain("throws OverflowException"));
            Assert.That(claim.Result.EquivalenceWitness.Counterexample, Does.Contain("-2147483648"));
        }
    }

    [Test]
    public async Task ExceptionVsNormalReturnIsRefutedWithConcreteExceptionWitness()
    {
        const string source = """
            using SharpProof.Attributes;
            public static class Subject {
                [EquivalentTo("safe-div")]
                public static int SafeDiv(int a, int b) => b == 0 ? 0 : a / b;

                [EquivalentTo("safe-div")]
                public static int RawDiv(int a, int b) => a / b;
            }
            """;

        var response = await VerifyAsync(source);
        var claim = SingleEquivalenceClaim(response);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(claim.Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted));
            Assert.That(claim.Result.EquivalenceWitness, Is.Not.Null);
            Assert.That(claim.Result.EquivalenceWitness!.LeftOutcome, Is.EqualTo("throws DivideByZeroException"));
            Assert.That(claim.Result.EquivalenceWitness.RightOutcome, Is.EqualTo("0"));
            Assert.That(claim.Result.EquivalenceWitness.Counterexample, Does.Contain("b = 0"));
            Assert.That(claim.Result.EquivalenceWitness.Counterexample, Does.Contain("throws DivideByZeroException"));
        }
    }

    [Test]
    public async Task PreconditionMismatchIsRefutedWithCounterexample()
    {
        const string source = """
            using SharpProof.Attributes;
            public static class Subject {
                [EquivalentTo("pre-mismatch")]
                public static int First(int x) {
                    Contract.Requires(x > 0);
                    return x;
                }

                [EquivalentTo("pre-mismatch")]
                public static int Second(int x) {
                    Contract.Requires(x > 5);
                    return x;
                }
            }
            """;

        var response = await VerifyAsync(source);
        var claim = SingleEquivalenceClaim(response);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(claim.Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted));
            Assert.That(claim.Result.EquivalenceWitness, Is.Not.Null);
            Assert.That(claim.Result.EquivalenceWitness!.LeftOutcome, Is.EqualTo("precondition satisfied"));
            Assert.That(claim.Result.EquivalenceWitness.RightOutcome, Is.EqualTo("precondition violated"));
        }

        var xValue = int.Parse(claim.Result.Model.Single().Value, System.Globalization.CultureInfo.InvariantCulture);
        Assert.That(xValue, Is.InRange(1, 5));
    }

    [Test]
    public async Task ThreeMethodGroupProvesEquivalentAndRefutesDivergentMember()
    {
        const string source = """
            using SharpProof.Attributes;
            public static class Subject {
                [EquivalentTo("triple")]
                public static int A(int x) => unchecked(x + x);

                [EquivalentTo("triple")]
                public static int B(int x) => unchecked(x * 2);

                [EquivalentTo("triple")]
                public static int C(int x) => unchecked(x * 3);
            }
            """;

        var response = await VerifyAsync(source);
        var eqClaims = response.Manifest.Claims
            .Where(static claim => claim.Kind == WorkerClaimKind.Equivalence)
            .Select(claim => (Claim: claim, Result: response.ClaimResults.Single(r => r.ClaimId == claim.ClaimId)))
            .ToImmutableArray();

        Assert.That(eqClaims, Has.Length.EqualTo(2));

        var claimB = eqClaims.Single(static pair => pair.Claim.CallableId.Contains(".B(", StringComparison.Ordinal));
        var claimC = eqClaims.Single(static pair => pair.Claim.CallableId.Contains(".C(", StringComparison.Ordinal));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(claimB.Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
            Assert.That(claimC.Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted));
            Assert.That(claimC.Result.EquivalenceWitness, Is.Not.Null);
            Assert.That(claimC.Result.EquivalenceWitness!.Counterexample, Does.Contain("Subject.A =>"));
            Assert.That(claimC.Result.EquivalenceWitness.Counterexample, Does.Contain("Subject.C =>"));
        }
    }

    [Test]
    public async Task AllowMultipleParticipatesInMultipleIndependentGroups()
    {
        const string source = """
            using SharpProof.Attributes;
            public static class Subject {
                [EquivalentTo("g1")]
                [EquivalentTo("g2")]
                public static int Shared(int x) => unchecked(x + 1);

                [EquivalentTo("g1")]
                public static int EquivalentPeer(int x) => unchecked(1 + x);

                [EquivalentTo("g2")]
                public static int DivergentPeer(int x) => unchecked(x + 2);
            }
            """;

        var response = await VerifyAsync(source);
        var eqClaims = response.Manifest.Claims
            .Where(static claim => claim.Kind == WorkerClaimKind.Equivalence)
            .Select(claim => (Claim: claim, Result: response.ClaimResults.Single(r => r.ClaimId == claim.ClaimId)))
            .ToImmutableArray();

        Assert.That(eqClaims, Has.Length.EqualTo(2));

        var g1 = eqClaims.Single(static pair => pair.Claim.Equivalence!.EquivalenceId == "g1");
        var g2 = eqClaims.Single(static pair => pair.Claim.Equivalence!.EquivalenceId == "g2");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(g1.Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
            Assert.That(g2.Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted));
        }
    }

    [Test]
    public async Task UnboundedLoopReturnsUnknownRespectingHaltingProblem()
    {
        const string source = """
            using SharpProof.Attributes;
            public static class Subject {
                [EquivalentTo("loop")]
                public static int LoopA(int n) {
                    int s = 0;
                    while (n > 0) {
                        s = unchecked(s + 1);
                        n = unchecked(n - 1);
                    }
                    return s;
                }

                [EquivalentTo("loop")]
                public static int LoopB(int n) => n > 0 ? n : 0;
            }
            """;

        var response = await VerifyAsync(source);
        var claim = SingleEquivalenceClaim(response);

        Assert.That(claim.Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown));
        Assert.That(claim.Result.EquivalenceWitness, Is.Null);
    }

    [Test]
    public async Task OpaqueExternalCallReturnsUnknown()
    {
        const string source = """
            using SharpProof.Attributes;
            public static class Subject {
                [EquivalentTo("opaque")]
                public static int WithOpaque(int x) => unchecked(x + System.Environment.TickCount);

                [EquivalentTo("opaque")]
                public static int Pure(int x) => x;
            }
            """;

        var response = await VerifyAsync(source);
        var claim = SingleEquivalenceClaim(response);

        Assert.That(claim.Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown));
        Assert.That(claim.Result.EquivalenceWitness, Is.Null);
    }

    [Test]
    public async Task SignatureMismatchReturnsUnknownAndNeverFalselyProves()
    {
        const string source = """
            using SharpProof.Attributes;
            public static class Subject {
                [EquivalentTo("mismatch")]
                public static int First(int x) => x;

                [EquivalentTo("mismatch")]
                public static int Second(int x, int y) => x;
            }
            """;

        var response = await VerifyAsync(source);
        var claim = SingleEquivalenceClaim(response);

        Assert.That(claim.Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown));
        Assert.That(claim.Result.Reason, Is.EqualTo(WorkerClaimReason.UnsupportedContract));
    }

    [Test]
    public async Task StaticConstructorWithSideEffectsOrThrowIsNotProvenEquivalent()
    {
        const string source = """
            using System;
            using SharpProof.Attributes;

            public static class ThrowingType {
                static ThrowingType() {
                    throw new InvalidOperationException("boom");
                }

                [EquivalentTo("cctor-soundness")]
                public static int AddOne(int x) => unchecked(x + 1);
            }

            public static class CleanType {
                [EquivalentTo("cctor-soundness")]
                public static int AddOne(int x) => unchecked(x + 1);
            }
            """;

        var response = await VerifyAsync(source);
        var claim = SingleEquivalenceClaim(response);

        Assert.That(claim.Result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
        Assert.That(claim.Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown));
    }

    [Test]
    public async Task StaticFieldInitializerWithSideEffectIsNotProvenEquivalent()
    {
        const string source = """
            using System;
            using SharpProof.Attributes;

            public static class SideEffectType {
                public static int Counter = Init();

                private static int Init() => throw new InvalidOperationException("init");

                [EquivalentTo("cctor-field-init")]
                public static int Identity(int x) => x;
            }

            public static class PureType {
                [EquivalentTo("cctor-field-init")]
                public static int Identity(int x) => x;
            }
            """;

        var response = await VerifyAsync(source);
        var claim = SingleEquivalenceClaim(response);

        Assert.That(claim.Result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
        Assert.That(claim.Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown));
    }

    [Test]
    public async Task StaticConstructorSideEffectOnRightTargetIsNotProvenEquivalent()
    {
        const string source = """
            using System;
            using SharpProof.Attributes;

            public static class AlphaClean {
                [EquivalentTo("cctor-right")]
                public static int Double(int x) => unchecked(x + x);
            }

            public static class ZetaThrowing {
                static ZetaThrowing() {
                    throw new InvalidOperationException("boom");
                }

                [EquivalentTo("cctor-right")]
                public static int Double(int x) => unchecked(x * 2);
            }
            """;

        var response = await VerifyAsync(source);
        var claim = SingleEquivalenceClaim(response);

        Assert.That(claim.Result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
        Assert.That(claim.Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown));
    }

    [Test]
    public async Task StaticFieldInitializerAllocatingFreshValueIsNotProvenEquivalent()
    {
        const string source = """
            using SharpProof.Attributes;

            public static class AllocatingInitType {
                public static readonly object Marker = new object();

                [EquivalentTo("cctor-alloc-init")]
                public static int Identity(int x) => x;
            }

            public static class PlainType {
                [EquivalentTo("cctor-alloc-init")]
                public static int Identity(int x) => x;
            }
            """;

        var response = await VerifyAsync(source);
        var claim = SingleEquivalenceClaim(response);

        Assert.That(claim.Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown));
        Assert.That(claim.Result.Reason, Is.EqualTo(WorkerClaimReason.UnsupportedBody));
    }

    [Test]
    public async Task EffectFreeCrossTypeEquivalenceRemainsProven()
    {
        const string source = """
            using SharpProof.Attributes;

            public static class FirstType {
                public const int Scale = 2;

                [EquivalentTo("clean-cross-type")]
                public static int DoubleAdd(int x) => unchecked(x + x);
            }

            public static class SecondType {
                public static readonly int Factor = 2;

                [EquivalentTo("clean-cross-type")]
                public static int DoubleMul(int x) => unchecked(x * 2);
            }
            """;

        var response = await VerifyAsync(source);
        var claim = SingleEquivalenceClaim(response);

        Assert.That(claim.Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
        Assert.That(claim.Result.Reason, Is.EqualTo(WorkerClaimReason.None));
    }

    [Test]
    public async Task EmptyModuleInitializerDoesNotBlockEquivalence()
    {
        const string source = """
            using SharpProof.Attributes;
            using System.Runtime.CompilerServices;
            public static class Bootstrap {
                [ModuleInitializer] internal static void Init() { }
            }
            public static class Subject {
                [EquivalentTo("dbl")]
                public static int DoubleAdd(int x) => unchecked(x + x);
                [EquivalentTo("dbl")]
                public static int DoubleMul(int x) => unchecked(x * 2);
            }
            """;

        var response = await VerifyAsync(source);
        var claim = SingleEquivalenceClaim(response);

        Assert.That(claim.Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), claim.Result.Reason.ToString());
        Assert.That(claim.Result.Reason, Is.EqualTo(WorkerClaimReason.None));
    }

    [Test]
    public async Task EffectfulModuleInitializerBlocksEquivalence()
    {
        const string source = """
            using SharpProof.Attributes;
            using System.Runtime.CompilerServices;
            public static class Bootstrap {
                public static int Counter;
                [ModuleInitializer] internal static void Init() { Counter = 1; }
            }
            public static class Subject {
                [EquivalentTo("dbl")]
                public static int DoubleAdd(int x) => unchecked(x + x);
                [EquivalentTo("dbl")]
                public static int DoubleMul(int x) => unchecked(x * 2);
            }
            """;

        var response = await VerifyAsync(source);
        var claim = SingleEquivalenceClaim(response);

        Assert.That(claim.Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), claim.Result.Reason.ToString());
        Assert.That(claim.Result.Reason, Is.EqualTo(WorkerClaimReason.UnsupportedBody));
    }

    [Test]
    public async Task RefutedEquivalenceProducesSarifAndCachesIdentically()
    {
        const string source = """
            using SharpProof.Attributes;
            public static class Subject {
                [EquivalentTo("sarif-test")]
                public static int First(int x) => unchecked(x + 1);

                [EquivalentTo("sarif-test")]
                public static int Second(int x) => unchecked(x + 2);
            }
            """;

        using var project = await ShadowTestProject.CreateAsync(source, cacheEnabled: true);
        using var worker = SharpProofWorker.Create(project.Request.Budgets);

        var first = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(first.Errors, Is.Empty);
        Assert.That(WorkerProtocolJson.Validate(first, project.Bind().InputHash, first.Manifest).IsValid, Is.True);

        var sarif = SarifProjection.Serialize(project.Request, first, project.Snapshot.CompilerManifest.Compilation.ProjectDirectory);
        using var sarifDoc = JsonDocument.Parse(sarif);
        var sarifResult = sarifDoc.RootElement.GetProperty("runs")[0].GetProperty("results")[0];
        var sarifRuleId = sarifResult.GetProperty("ruleId").GetString();
        var sarifMessage = sarifResult.GetProperty("message").GetProperty("text").GetString();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(sarifRuleId, Is.EqualTo("SharpProof.Refuted"));
            Assert.That(sarifMessage, Does.Contain("Equivalence:sarif-test"));
            Assert.That(sarifMessage, Does.Contain("Subject.First =>"));
            Assert.That(sarifMessage, Does.Contain("Subject.Second =>"));
        }

        var cached = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(cached.Summary.CacheStatus, Is.EqualTo(WorkerCacheStatus.Hit));
        Assert.That(WorkerProtocolJson.Validate(cached, project.Bind().InputHash, cached.Manifest).IsValid, Is.True);
        Assert.That(
            JsonSerializer.Serialize(cached.ClaimResults, WorkerProtocolJson.SharedOptions),
            Is.EqualTo(JsonSerializer.Serialize(first.ClaimResults, WorkerProtocolJson.SharedOptions))
        );
    }

    [Test]
    public async Task TinyRlimitReturnsUnknownResourceLimit()
    {
        const string source = """
            using SharpProof.Attributes;
            public static class Subject {
                [EquivalentTo("budget-test")]
                public static int First(int a, int b) => unchecked((a * b) + a);

                [EquivalentTo("budget-test")]
                public static int Second(int a, int b) => unchecked(a * (b + 1));
            }
            """;

        var response = await VerifyAsync(source, queryRlimit: 1);
        var claim = SingleEquivalenceClaim(response);

        Assert.That(claim.Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown));
        Assert.That(claim.Result.Reason, Is.EqualTo(WorkerClaimReason.ResourceLimit));
    }

    [Test]
    public async Task StringReturnEquivalenceProvesMatchingAndRefutesDiffering()
    {
        const string source = """
            using SharpProof.Attributes;
            public static class Subject {
                [EquivalentTo("str-eq")]
                public static string SameA(bool flag) => flag ? "yes" : "no";

                [EquivalentTo("str-eq")]
                public static string SameB(bool flag) => !flag ? "no" : "yes";

                [EquivalentTo("str-neq")]
                public static string DiffA(bool flag) => flag ? "yes" : "no";

                [EquivalentTo("str-neq")]
                public static string DiffB(bool flag) => flag ? "yes" : "maybe";
            }
            """;

        var response = await VerifyAsync(source);
        var eqClaims = response.Manifest.Claims
            .Where(static claim => claim.Kind == WorkerClaimKind.Equivalence)
            .Select(claim => (Claim: claim, Result: response.ClaimResults.Single(r => r.ClaimId == claim.ClaimId)))
            .ToImmutableArray();

        var same = eqClaims.Single(static pair => pair.Claim.Equivalence!.EquivalenceId == "str-eq");
        var diff = eqClaims.Single(static pair => pair.Claim.Equivalence!.EquivalenceId == "str-neq");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(same.Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
            Assert.That(diff.Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted));
            Assert.That(diff.Result.EquivalenceWitness, Is.Not.Null);
            Assert.That(diff.Result.EquivalenceWitness!.Counterexample, Does.Contain("flag = false"));
            Assert.That(diff.Result.EquivalenceWitness.Counterexample, Does.Contain("\"no\""));
            Assert.That(diff.Result.EquivalenceWitness.Counterexample, Does.Contain("\"maybe\""));
        }
    }

    [Test]
    public async Task LauncherReportsSP0051WithCounterexampleForRefutedEquivalence()
    {
        const string source = """
            using SharpProof.Attributes;
            public static class Subject {
                [EquivalentTo("diag-test")]
                public static int Old(int x) => unchecked(x + 1);

                [EquivalentTo("diag-test")]
                public static int New(int x) => unchecked(x + 2);
            }
            """;

        using var project = await ShadowTestProject.CreateAsync(source, cacheEnabled: false);
        var request = project.Request;
        var expectedInputHash = project.Bind().InputHash;
        var expectedVersions = project.Snapshot.Identity.Versions();
        using var worker = SharpProofWorker.Create(request.Budgets);
        var response = await worker.VerifyAsync(request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        var resultPath = Path.Combine(project.Snapshot.CompilerManifest.Compilation.ProjectDirectory, "result.json");
        await File.WriteAllTextAsync(
            resultPath,
            WorkerProtocolJson.SerializeCanonicalResponse(response),
            TestContext.CurrentContext.CancellationToken
        );

        var previousOut = Console.Out;
        var previousErr = Console.Error;
        using var outWriter = new StringWriter();
        using var errWriter = new StringWriter();
        Console.SetOut(outWriter);
        Console.SetError(errWriter);
        int exitCode;
        bool valid;
        try
        {
            (exitCode, valid, _) = await Program.ValidateAndReportAsync(
                resultPath,
                request,
                expectedInputHash,
                response.Manifest,
                expectedVersions,
                TestContext.CurrentContext.CancellationToken
            );
        }
        finally
        {
            Console.SetOut(previousOut);
            Console.SetError(previousErr);
        }

        var errorOutput = errWriter.ToString();
        var infoOutput = outWriter.ToString();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(valid, Is.True);
            Assert.That(exitCode, Is.EqualTo(5));
            Assert.That(errorOutput, Does.Contain("SP0051"));
            Assert.That(infoOutput, Does.Contain("SP0051"));
            Assert.That(infoOutput, Does.Contain("diag-test"));
            Assert.That(infoOutput, Does.Contain("Subject.Old =>"));
            Assert.That(infoOutput, Does.Contain("Subject.New =>"));
        }
    }

    private static async Task<WorkerVerifyResponse> VerifyAsync(string source, uint? queryRlimit = null)
    {
        using var project = await ShadowTestProject.CreateAsync(source, cacheEnabled: false);
        var request = queryRlimit.HasValue
            ? project.Request with
            {
                Budgets = new WorkerBudgets
                {
                    QueryRlimit = queryRlimit.Value,
                    MethodRlimit = Math.Max(project.Request.Budgets.MethodRlimit, queryRlimit.Value),
                    MethodWallTimeMilliseconds = project.Request.Budgets.MethodWallTimeMilliseconds,
                    ProjectWallTimeMilliseconds = project.Request.Budgets.ProjectWallTimeMilliseconds,
                    MaximumExpressionDepth = project.Request.Budgets.MaximumExpressionDepth
                }
            }
            : project.Request;
        using var worker = SharpProofWorker.Create(request.Budgets);
        var boundSnapshot = queryRlimit.HasValue
            ? ArtifactValidator.Bind(
                request,
                new ValidatedArtifact(
                    project.Snapshot.CompilerManifest,
                    project.Snapshot.Callables,
                    project.Snapshot.ArtifactDigest),
                project.Snapshot.Identity)
            : project.Bind();
        var response = await worker.VerifyAsync(request, boundSnapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.Errors, Is.Empty);
        Assert.That(WorkerProtocolJson.Validate(response, boundSnapshot.InputHash, response.Manifest).IsValid, Is.True);
        return response;
    }

    private static (WorkerClaimManifestEntry Claim, WorkerClaimResult Result) SingleEquivalenceClaim(WorkerVerifyResponse response)
    {
        var claim = response.Manifest.Claims.Single(static item => item.Kind == WorkerClaimKind.Equivalence);
        var result = response.ClaimResults.Single(item => item.ClaimId == claim.ClaimId);
        return (claim, result);
    }
}
