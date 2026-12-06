using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class DelegateEqualityInvestigationTests
{
    [TestCase("==")]
    [TestCase("!=")]
    public void CompilerBindsDelegateAndObjectComparisonsWithDifferentOperandTypes(string comparison)
    {
        var source = "using System; public static class Subject { " +
            "public static bool Delegates(Action first, Action second) => first " + comparison + " second; " +
            "public static bool Base(Delegate first, Delegate second) => first " + comparison + " second; " +
            "public static bool Null(Action first) => first " + comparison + " null; " +
            "public static bool Objects(Action first, Action second) => (object)first " + comparison + " (object)second; }";
        var tree = CSharpSyntaxTree.ParseText(source);
        var compilation = CSharpCompilation.Create("DelegateEqualityShape", [tree], TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Assert.That(compilation.GetDiagnostics().Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);
        var model = compilation.GetSemanticModel(tree);
        IBinaryOperation Binary(string name)
        {
            var declaration = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Single(method => method.Identifier.ValueText == name);
            return (IBinaryOperation)model.GetOperation(declaration.ExpressionBody!.Expression)!;
        }
        var delegates = Binary("Delegates");
        Assert.That(delegates.OperatorMethod, Is.Null);
        Assert.That(delegates.LeftOperand.Type!.TypeKind, Is.EqualTo(TypeKind.Delegate));
        Assert.That(delegates.RightOperand.Type!.TypeKind, Is.EqualTo(TypeKind.Delegate));
        var baseDelegate = Binary("Base");
        Assert.That(baseDelegate.LeftOperand.Type!.SpecialType, Is.EqualTo(SpecialType.System_Delegate));
        Assert.That(baseDelegate.RightOperand.Type!.SpecialType, Is.EqualTo(SpecialType.System_Delegate));
        var withNull = Binary("Null");
        Assert.That(withNull.RightOperand.ConstantValue.HasValue, Is.True);
        Assert.That(withNull.RightOperand.ConstantValue.Value, Is.Null);
        var objects = Binary("Objects");
        Assert.That(objects.LeftOperand.Type!.SpecialType, Is.EqualTo(SpecialType.System_Object));
        Assert.That(objects.RightOperand.Type!.SpecialType, Is.EqualTo(SpecialType.System_Object));
    }

    [TestCase("System.Action first = new System.Action(Empty); System.Action second = new System.Action(Empty);", "")]
    [TestCase("System.Action first = Empty; System.Action second = Empty;", "")]
    [TestCase("System.Action first = new System.Action(value.Run); System.Action second = new System.Action(value.Run);", "Handler value")]
    [TestCase("System.Action first = value.Run; System.Action second = value.Run;", "Handler value")]
    [TestCase("System.Action first = null; System.Action second = null; for (int i = 0; i < 2; i++) { System.Action item = () => System.GC.KeepAlive(n); if (i == 0) first = item; else second = item; }", "int n")]
    public async Task EqualInvocationListsCannotProveInequality(string setup, string parameters)
    {
        System.ArgumentNullException.ThrowIfNull(setup);
        System.ArgumentNullException.ThrowIfNull(parameters);
        var requires = parameters == "Handler value" ? "Contract.Requires(value != null); " : "";
        var source = "using SharpProof.Attributes; public sealed class Handler { public void Run() { } } " +
            "public static class C { static void Empty() { } public static bool M(" + parameters + ") { " +
            requires + "Contract.Ensures(!Contract.Result<bool>()); " + setup + " return first == second; } }";
        using var project = new ShadowTestProject(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static claim => claim.CallableId.Contains("C.M", StringComparison.Ordinal) &&
            claim.Kind == WorkerClaimKind.Postcondition);
        var result = response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(false)]
    [TestCase(true)]
    public void RuntimeComparesInvocationListsAcrossCreationForms(bool release)
    {
        const string source = "public sealed class Handler { public void Run() { } } public static class Subject { static void Empty() { } " +
            "public static bool ExplicitStatic() { System.Action first = new System.Action(Empty); System.Action second = new System.Action(Empty); return first == second; } " +
            "public static bool ImplicitStatic() { System.Action first = Empty; System.Action second = Empty; return first == second; } " +
            "public static bool ExplicitInstance() { var value = new Handler(); System.Action first = new System.Action(value.Run); System.Action second = new System.Action(value.Run); return first == second; } " +
            "public static bool ImplicitInstance() { var value = new Handler(); System.Action first = value.Run; System.Action second = value.Run; return first == second; } " +
            "public static bool CapturingLambda(int n) { System.Action first = null; System.Action second = null; for (int i = 0; i < 2; i++) { System.Action item = () => System.GC.KeepAlive(n); if (i == 0) first = item; else second = item; } return first == second; } }";
        var compilation = TestCompilation.CreateExact("DelegateEqualityOracle", [("Subject.cs", source)]);
        compilation = compilation.WithOptions(compilation.Options.WithOptimizationLevel(
            release ? OptimizationLevel.Release : OptimizationLevel.Debug));
        using var image = new MemoryStream();
        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("DelegateEqualityOracle", isCollectible: true);
        try
        {
            var subject = runtime.LoadFromStream(image).GetType("Subject")!;
            foreach (var name in new[] { "ExplicitStatic", "ImplicitStatic", "ExplicitInstance", "ImplicitInstance" })
            { Assert.That(subject.GetMethod(name)!.Invoke(null, null), Is.EqualTo(true), name); }
            Assert.That(subject.GetMethod("CapturingLambda")!.Invoke(null, [1]), Is.EqualTo(true));
        }
        finally { runtime.Unload(); }
    }
}
