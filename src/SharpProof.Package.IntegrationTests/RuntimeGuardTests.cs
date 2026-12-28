using System.Reflection;
using Microsoft.Build.Utilities;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using SharpProof.BuildTasks;

namespace SharpProof.Package.Test;

[TestFixture]
public sealed class RuntimeGuardTests
{
    [Test]
    public void IsolatedBuildHostLoadsTheSdkCompilerOnce()
    {
        var context = new System.Runtime.Loader.AssemblyLoadContext("RuntimeGuardCompiler", isCollectible: true);
        try
        {
            var directory = Path.GetDirectoryName(typeof(CSharpCompilation).Assembly.Location)!;
            EmitRuntimeGuards.LoadCompiler(context, directory);
            EmitRuntimeGuards.LoadCompiler(context, directory);
            Assert.That(context.Assemblies.Select(assembly => assembly.GetName().Name),
                Is.EquivalentTo((string[])["Microsoft.CodeAnalysis", "Microsoft.CodeAnalysis.CSharp"]));
        }
        finally
        {
            context.Unload();
        }
    }

    [TestCase("public static async System.Threading.Tasks.Task M([Positive] int n) { await System.Threading.Tasks.Task.Yield(); }", "Unsupported guarded public method")]
    [TestCase("public static int M(int n) { Contract.Requires(System.Math.Abs(n) > 0); return n; }", "Unsupported runtime precondition")]
    [TestCase("public static int M([Positive] int n) => n;", "The SharpProof contract reference is unavailable")]
    public void UnsupportedGuardInputsFailBeforeCompilation(string method, string error)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(error);
        using var directory = new TempDirectory("sharpproof-guards-");
        var source = "using SharpProof.Attributes; public class Subject { " + method + " }";
        var input = Path.Combine(directory.FullName, "Subject.cs");
        File.WriteAllText(input, source);
        var engine = new BuildTaskTests.RecordingBuildEngine();
        var task = new EmitRuntimeGuards
        {
            BuildEngine = engine,
            CompilerDirectory = Path.GetDirectoryName(typeof(CSharpCompilation).Assembly.Location)!,
            Sources = [new TaskItem(input)],
            References = error.Contains("contract reference", StringComparison.Ordinal) ? [] :
                TestMetadataReferences.WithSharpProof.Select(static reference => new TaskItem(reference.Display!)).ToArray(),
            OutputDirectory = Path.Combine(directory.FullName, "obj")
        };
        Assert.That(task.Execute(), Is.False);
        Assert.That(engine.Errors.Single().Message, Does.Contain(error));
        Assert.That(task.GuardedSources, Is.Empty);
        Assert.That(File.ReadAllText(input), Is.EqualTo(source));
    }

    [Test]
    public void PublicEntryGuardsExecuteWithoutChangingSourceOrPrivateMethods()
    {
        using var directory = new TempDirectory("sharpproof-guards-");
        const string source = """
            using SharpProof.Attributes;
            public static class Subject
            {
                public static int Count([NonNull] string text, [InRange(1, 5)] int n)
                {
                    Contract.Requires(condition: n != 3);
                    return n;
                }
                public static int PositiveValue([Positive] int n) => n;
                public static void Check([Positive] int n) => System.GC.KeepAlive(n);
                public static int Plain([Local] int n) => n;
                private static int Internal([Positive] int n) => n;
            }
            """;
        var input = Path.Combine(directory.FullName, "Subject.cs");
        File.WriteAllText(input, source);
        var task = new EmitRuntimeGuards
        {
            BuildEngine = new BuildTaskTests.RecordingBuildEngine(),
            CompilerDirectory = Path.GetDirectoryName(typeof(CSharpCompilation).Assembly.Location)!,
            Sources = [new TaskItem(input)],
            References = TestMetadataReferences.WithSharpProof.Select(static reference => new TaskItem(reference.Display!)).ToArray(),
            OutputDirectory = Path.Combine(directory.FullName, "obj")
        };
        Assert.That(task.Execute(), Is.True);
        Assert.That(task.Execute(), Is.True);
        Assert.That(File.ReadAllText(input), Is.EqualTo(source));
        var guarded = task.GuardedSources.Single().ItemSpec;
        var plain = Path.Combine(directory.FullName, "Plain.cs");
        File.WriteAllText(plain, "internal class Plain {}");
        task.Sources = [new TaskItem(plain)];
        Assert.That(task.Execute(), Is.True);
        Assert.That(task.GuardedSources.Single().ItemSpec, Is.EqualTo(plain));
        Assert.That(guarded, Is.Not.EqualTo(input));
        var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(guarded));
        var compilation = CSharpCompilation.Create("RuntimeGuardFixture", [tree], TestMetadataReferences.WithSharpProof,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var image = new MemoryStream();
        var emitted = compilation.Emit(image);
        Assert.That(emitted.Success, Is.True, string.Join(Environment.NewLine, emitted.Diagnostics));
        var type = Assembly.Load(image.ToArray()).GetType("Subject", throwOnError: true)!;
        var count = type.GetMethod("Count")!;
        Assert.That(count.Invoke(null, ["ok", 2]), Is.EqualTo(2));
        foreach (var arguments in new object?[][] { [null, 2], ["ok", 0], ["ok", 6], ["ok", 3] })
        {
            var exception = Assert.Throws<TargetInvocationException>((Action)(() => count.Invoke(null, arguments)));
            Assert.That(exception!.InnerException, Is.TypeOf<ArgumentException>());
        }
        Assert.Throws<TargetInvocationException>((Action)(() => type.GetMethod("PositiveValue")!.Invoke(null, [0])));
        Assert.Throws<TargetInvocationException>((Action)(() => type.GetMethod("Check")!.Invoke(null, [0])));
        Assert.That(type.GetMethod("Plain")!.Invoke(null, [0]), Is.EqualTo(0));
        Assert.That(type.GetMethod("Internal", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [0]), Is.EqualTo(0));
    }
}
