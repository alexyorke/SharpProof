using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class DelegateEqualityRuntimeTests
{
    [TestCase("static", "implicit")]
    [TestCase("static", "explicit-left")]
    [TestCase("static", "explicit-right")]
    [TestCase("static", "explicit")]
    [TestCase("instance", "implicit")]
    [TestCase("instance", "explicit-left")]
    [TestCase("instance", "explicit-right")]
    [TestCase("instance", "explicit")]
    [TestCase("virtual", "implicit")]
    [TestCase("virtual", "explicit-left")]
    [TestCase("virtual", "explicit-right")]
    [TestCase("virtual", "explicit")]
    public async Task EqualDelegatesMustNotProveInequality(string kind, string pair)
    {
        var source = "using SharpProof.Attributes; " + Subject(kind, pair, includeContract: true);
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));

        var claim = response.Manifest.Claims.Single(static item =>
            item.CallableId.Contains("C.M", StringComparison.Ordinal) && item.Kind == WorkerClaimKind.Postcondition
        );
        var result = response.ClaimResults.Single(item => item.ClaimId == claim.ClaimId);
        await TestContext.Progress.WriteLineAsync($"Group={kind}, pair={pair}, outcome={result.Outcome}, reason={result.Reason}");

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("static", "explicit")]
    [TestCase("instance", "explicit")]
    [TestCase("static", "explicit-right")]
    public async Task EqualDelegatesMustNotProveNotEqual(string kind, string pair)
    {
        var source = "using SharpProof.Attributes; " + Subject(kind, pair, includeContract: true, notEqual: true);
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));

        var claim = response.Manifest.Claims.Single(static item =>
            item.CallableId.Contains("C.M", StringComparison.Ordinal) && item.Kind == WorkerClaimKind.Postcondition
        );
        var result = response.ClaimResults.Single(item => item.ClaimId == claim.ClaimId);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("static", "implicit", false)]
    [TestCase("static", "implicit", true)]
    [TestCase("static", "explicit-left", false)]
    [TestCase("static", "explicit-left", true)]
    [TestCase("static", "explicit-right", false)]
    [TestCase("static", "explicit-right", true)]
    [TestCase("static", "explicit", false)]
    [TestCase("static", "explicit", true)]
    [TestCase("instance", "implicit", false)]
    [TestCase("instance", "implicit", true)]
    [TestCase("instance", "explicit-left", false)]
    [TestCase("instance", "explicit-left", true)]
    [TestCase("instance", "explicit-right", false)]
    [TestCase("instance", "explicit-right", true)]
    [TestCase("instance", "explicit", false)]
    [TestCase("instance", "explicit", true)]
    [TestCase("virtual", "implicit", false)]
    [TestCase("virtual", "implicit", true)]
    [TestCase("virtual", "explicit-left", false)]
    [TestCase("virtual", "explicit-left", true)]
    [TestCase("virtual", "explicit-right", false)]
    [TestCase("virtual", "explicit-right", true)]
    [TestCase("virtual", "explicit", false)]
    [TestCase("virtual", "explicit", true)]
    public void SameTargetDelegatesCompareEqual(string kind, string pair, bool release)
    {
        var source =
            Subject(kind, pair, includeContract: false) + " public static class Driver { public static bool Run() => C.M(new R()); }";
        var compilation = TestCompilation.CreateExact("MethodGroupEqualityOracle", [("Subject.cs", source)]);
        compilation = compilation.WithOptions(
            compilation.Options.WithOptimizationLevel(release ? OptimizationLevel.Release : OptimizationLevel.Debug)
        );
        using var image = new MemoryStream();

        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("MethodGroupEqualityOracle", isCollectible: true);
        try
        {
            var run = runtime.LoadFromStream(image).GetType("Driver")!.GetMethod("Run")!;
            Assert.That(run.Invoke(null, null), Is.EqualTo(true));
        }
        finally
        {
            runtime.Unload();
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void BoundGenericAndMixedComparisonsMatchRuntime(bool release)
    {
        const string source =
            "using System; public static class Subject { "
            + "public static bool DelegateConstraint<T>(T a, T b) where T : Delegate => a == b; "
            + "public static bool MulticastConstraint<T>(T a, T b) where T : MulticastDelegate => a == b; "
            + "public static bool ClassConstraint<T>(T a, T b) where T : class => a == b; "
            + "public static bool Base(Delegate a, Delegate b) => a == b; "
            + "public static bool Multicast(MulticastDelegate a, MulticastDelegate b) => a == b; "
            + "public static bool Mixed(Delegate a, Action b) => a == b; "
            + "public static bool ObjectLeft(object a, Action b) => a == b; "
            + "public static bool ObjectRight(Action a, object b) => a == b; "
            + "public static bool NullLeft(Action a) => null == a; public static bool NullRight(Action a) => a != null; }";
        var compilation = TestCompilation.CreateExact("DelegateGenericEqualityOracle", [("Subject.cs", source)]);
        compilation = compilation.WithOptions(
            compilation.Options.WithOptimizationLevel(release ? OptimizationLevel.Release : OptimizationLevel.Debug)
        );
        using var image = new MemoryStream();

        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("DelegateGenericEqualityOracle", isCollectible: true);
        try
        {
            var subject = runtime.LoadFromStream(image).GetType("Subject")!;
            Action first = new(Empty);
            Action second = new(Empty);
            Assert.That(object.ReferenceEquals(first, second), Is.False);
            foreach (
                var name in new[]
                {
                    "DelegateConstraint",
                    "MulticastConstraint",
                    "ClassConstraint",
                    "Base",
                    "Multicast",
                    "Mixed",
                    "ObjectLeft",
                    "ObjectRight",
                }
            )
            {
                var method = subject.GetMethod(name)!;
                if (method.IsGenericMethodDefinition)
                {
                    method = method.MakeGenericMethod(typeof(Action));
                }
                Assert.That(
                    method.Invoke(null, [first, second]),
                    Is.EqualTo(name is "DelegateConstraint" or "MulticastConstraint" or "Base"),
                    name
                );
            }
            Assert.That(subject.GetMethod("NullLeft")!.Invoke(null, [null]), Is.EqualTo(true));
            Assert.That(subject.GetMethod("NullRight")!.Invoke(null, [first]), Is.EqualTo(true));
        }
        finally
        {
            runtime.Unload();
        }
    }

    private static void Empty() { }

    private static string Subject(string kind, string pair, bool includeContract, bool notEqual = false)
    {
        var target = kind switch
        {
            "static" => "StaticTarget",
            "instance" => "receiver.Plain",
            "virtual" => "receiver.Virtual",
            _ => throw new System.ArgumentOutOfRangeException(nameof(kind)),
        };
        var left = pair is "explicit" or "explicit-left" ? "new System.Action(" + target + ")" : target;
        var right = pair is "explicit" or "explicit-right" ? "new System.Action(" + target + ")" : target;
        return "public class R { public void Plain() { } public virtual void Virtual() { } } "
            + "public static class C { static void StaticTarget() { } public static bool M(R receiver) { "
            + (includeContract ? "Contract.Ensures(" + (notEqual ? "" : "!") + "Contract.Result<bool>()); " : "")
            + "System.Action a = "
            + left
            + "; System.Action b = "
            + right
            + "; return a "
            + (notEqual ? "!=" : "==")
            + " b; } }";
    }
}
