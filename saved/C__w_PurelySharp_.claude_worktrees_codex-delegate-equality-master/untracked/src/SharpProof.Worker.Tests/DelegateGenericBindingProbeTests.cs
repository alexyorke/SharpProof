using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class DelegateGenericBindingProbeTests
{
    [Test]
    public void ReportCompilerBindingAndRuntimeEquality()
    {
        const string source = "using System; public static class Subject { " +
            "public static bool DelegateConstraint<T>(T first, T second) where T : Delegate => first == second; " +
            "public static bool MulticastConstraint<T>(T first, T second) where T : MulticastDelegate => first == second; " +
            "public static bool MulticastEqual(MulticastDelegate first, MulticastDelegate second) => first == second; " +
            "public static bool MulticastNotEqual(MulticastDelegate first, MulticastDelegate second) => first != second; " +
            "public static bool DelegateEqual(Delegate first, Delegate second) => first == second; " +
            "public static bool DelegateNotEqual(Delegate first, Delegate second) => first != second; " +
            "public static bool ClassConstraint<T>(T first, T second) where T : class => first == second; " +
            "public static bool Mixed(Delegate first, Action second) => first == second; " +
            "public static bool ObjectLeft(object first, Action second) => first == second; " +
            "public static bool ObjectRight(Action first, object second) => first == second; }";
        var tree = CSharpSyntaxTree.ParseText(source);
        var compilation = CSharpCompilation.Create("DelegateGenericBinding", [tree], TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Assert.That(compilation.GetDiagnostics().Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);
        var model = compilation.GetSemanticModel(tree);
        using var image = new MemoryStream();
        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("DelegateGenericBinding", isCollectible: true);
        try
        {
            var subject = runtime.LoadFromStream(image).GetType("Subject")!;
            Action first = new(Empty);
            Action second = new(Empty);
            var descriptions = new List<string>();
            foreach (var declaration in tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>())
            {
                var binary = (IBinaryOperation)model.GetOperation(declaration.ExpressionBody!.Expression)!;
                var name = declaration.Identifier.ValueText;
                var method = subject.GetMethod(name)!;
                if (method.IsGenericMethodDefinition)
                { method = method.MakeGenericMethod(typeof(Action)); }
                var actual = method.Invoke(null, [first, second]);
                descriptions.Add(name + ": left=" + binary.LeftOperand.Type!.TypeKind + "/" + binary.LeftOperand.Type.SpecialType +
                    ", right=" + binary.RightOperand.Type!.TypeKind + "/" + binary.RightOperand.Type.SpecialType +
                    ", operator=" + (binary.OperatorMethod?.ContainingType.SpecialType.ToString() ?? "null") + "/" +
                    (binary.OperatorMethod?.MetadataName ?? "null") + ", result=" + actual);
            }
            Assert.Fail(string.Join("\n", descriptions));
        }
        finally { runtime.Unload(); }
    }

    private static void Empty() { }
}
