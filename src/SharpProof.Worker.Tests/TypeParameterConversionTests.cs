using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class TypeParameterConversionTests
{
    private const string Types = "using System;\nusing SharpProof.Attributes;\n";
    private const string ReferenceCast = "static T Cast<T>(object value) where T : class => (T)value; public sealed class Widget { }";

    [TestCase("object")]
    [TestCase("string")]
    [TestCase("Widget")]
    public async Task BoundReferenceCastsPreserveTheInputOnNormalReturn(string type)
    {
        var result = await ResultAsync(
            "public static " + type + " M(object value) { Contract.Ensures(object.ReferenceEquals(Contract.Result<" + type
                + ">(), value)); return Cast<" + type + ">(value); } " + ReferenceCast
        );

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(
        "public static object M(object value, object other) { Contract.Requires(!object.ReferenceEquals(value, other)); "
            + "Contract.Ensures(object.ReferenceEquals(Contract.Result<object>(), value)); return Cast<object>(other); } "
            + ReferenceCast
    )]
    [TestCase("[DoesNotThrow] public static Widget M(object value) => Cast<Widget>(value); " + ReferenceCast)]
    [TestCase(
        "[DoesNotThrow] public static object M(Second other) { object value = new Widget(); "
            + "Cast<Widget>(value); return Cast<Second>(value); } public sealed class Second { } "
            + ReferenceCast
    )]
    [TestCase("[ZeroAllocations] public static object M(int value) => Box(value); static object Box<T>(T value) => value;")]
    public async Task BoundConversionsRetainIdentityFaultAndAllocationObligations(string member)
    {
        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(
        "public static bool M<T>(T x) where T : class { Contract.Ensures(Contract.Result<bool>() == (x == null)); object o = x; return o == null; }"
    )]
    [TestCase(
        "public static bool M<T>() where T : class { Contract.Ensures(Contract.Result<bool>()); object o = null; return (T)o == null; }"
    )]
    [TestCase(
        "public static int M<T>() where T : struct { Contract.Ensures(Contract.Result<int>() == 0); object o = null; try { var v = (T)o; return 1; } catch (NullReferenceException) { return 0; } }"
    )]
    [TestCase(
        "public static int M<T>() where T : struct { Contract.Ensures(Contract.Result<int>() == 1); object o = null; try { var v = (T?)o; return 1; } catch (Exception) { return 0; } }"
    )]
    [TestCase(
        "public static int M<T>(object o) where T : struct { Contract.Ensures(Contract.Result<int>() == 1); try { var v = o as T?; return 1; } catch (InvalidCastException) { return 0; } }"
    )]
    [TestCase("[ZeroAllocations] public static int M<T>(T x) where T : class { object o = x; return 1; }")]
    [TestCase(
        "public static bool M<T>(T x, T y) where T : class { Contract.Ensures(Contract.Result<bool>()); var v = x ?? y; return x == null ? v == y : v == x; }"
    )]
    [TestCase(
        "public static int M<T>(T x) where T : class { Contract.Requires(x == null); Contract.Ensures(Contract.Result<int>() == 0); var v = x?.ToString(); return v == null ? 0 : 1; }"
    )]
    public async Task WhatHoldsForEveryTypeArgumentIsProven(string member)
    {
        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(
        "public static int M<T>(T x, bool probe) { Contract.Ensures(Contract.Result<int>() == 1); if (probe) { return 0; } object o = x; var y = (T)o; return 1; }"
    )]
    public async Task AnEarlyReturnIsRefuted(string member)
    {
        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), result.Reason.ToString());
    }

    [TestCase(
        "public static int M<T>(T x) { Contract.Ensures(Contract.Result<int>() == 0); try { var v = x ?? throw new ArgumentNullException(); return 0; } catch (ArgumentNullException) { return 1; } }"
    )]
    [TestCase(
        "public static int M<T>(T x) { Contract.Ensures(Contract.Result<int>() == 1); try { var v = x ?? throw new ArgumentNullException(); return 0; } catch (ArgumentNullException) { return 1; } }"
    )]
    [TestCase("[DoesNotThrow] public static int M<T>(object o) { var v = (T)o; return 1; }")]
    [TestCase("[DoesNotThrow] public static int M<T>(object o) where T : class { var v = (T)o; return 1; }")]
    [TestCase("[ZeroAllocations] public static int M<T>(T x) { object o = x; return 1; }")]
    [TestCase("public static bool M<T>(T x) { Contract.Ensures(Contract.Result<bool>()); object a = x; object b = x; return a == b; }")]
    [TestCase("public static bool M<T>(T x) { Contract.Ensures(!Contract.Result<bool>()); object a = x; object b = x; return a == b; }")]
    [TestCase(
        "public static bool M<T>(T x) { Contract.Ensures(Contract.Result<bool>()); object a = x; return (a == null) == (x == null) && a == (object)x; }"
    )]
    [TestCase(
        "public static bool M<T>(object o) { Contract.Ensures(Contract.Result<bool>()); var v = (T)o; object again = v; return again == o; }"
    )]
    [TestCase(
        "public static bool M<T>(T x) where T : class { Contract.Ensures(Contract.Result<bool>()); return (x as IDisposable) == null; }"
    )]
    [TestCase(
        "public static int M<T>(object o) where T : struct { Contract.Ensures(Contract.Result<int>() == 1); try { var v = (T?)o; return 1; } catch (InvalidCastException) { return 0; } }"
    )]
    [TestCase(
        "public static bool M(object o) { Contract.Ensures(Contract.Result<bool>()); return Pick<string>(o) != null; } static T Pick<T>(object o) { if (o != null) { return (T)o; } return default; }"
    )]
    [TestCase(
        "public static bool M(object o) { Contract.Ensures(!Contract.Result<bool>()); return Pick<string>(o) != null; } static T Pick<T>(object o) { if (o != null) { return (T)o; } return default; }"
    )]
    public async Task NothingElseIsProven(string member)
    {
        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var project = await ShadowTestProject.CreateAsync(Types + "public static class C { " + member + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete), string.Join("; ", response.Errors));
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal)
            && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
