using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Frontend;

namespace SharpProof.Compiler.Semantics.Test;

[TestFixture]
public sealed class PreconditionReachabilityTests
{
    private static (CSharpCompilation Compilation, SyntaxTree Tree, CompilerSemanticSession Session) CreateSession(string source)
    {
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp12));
        var compilation = CSharpCompilation.Create(
            "PreconditionReachabilitySubject",
            [tree],
            TestMetadataReferences.WithSharpProof,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Assert.That(compilation.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);
        var session = new CompilerSemanticSession(compilation, TestContext.CurrentContext.CancellationToken);
        return (compilation, tree, session);
    }

    private static (IMethodSymbol Symbol, MethodDeclarationSyntax Syntax) FindMethod(
        CSharpCompilation compilation, SyntaxTree tree, string name)
    {
        var model = compilation.GetSemanticModel(tree);
        var syntax = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
            .First(m => m.Identifier.ValueText == name);
        return ((IMethodSymbol)model.GetDeclaredSymbol(syntax)!, syntax);
    }

    [Test]
    public void MayReachCallPreconditionHandlesVirtualOverridesOperatorsCyclesAndInitializers()
    {
        const string source = """
            using SharpProof.Attributes;

            public class Base
            {
                public virtual int Compute(int a) => a;
            }

            public sealed class Derived : Base
            {
                public override int Compute(int b)
                {
                    Contract.Requires(b > 0);
                    return b;
                }
            }

            public struct Box
            {
                public int Value;
                public static Box operator +(Box a, Box b)
                {
                    Contract.Requires(a.Value >= 0);
                    return new Box { Value = a.Value + b.Value };
                }
                public static Box operator -(Box a)
                {
                    Contract.Requires(a.Value >= 0);
                    return new Box { Value = -a.Value };
                }
                public static Box operator ++(Box a)
                {
                    Contract.Requires(a.Value >= 0);
                    return new Box { Value = a.Value + 1 };
                }
                public static explicit operator int(Box a)
                {
                    Contract.Requires(a.Value >= 0);
                    return a.Value;
                }
            }

            public sealed class WithFieldInit
            {
                private readonly int _x = Helper.Checked(1);
            }

            public sealed class WithPropInit
            {
                public int this[int i] => i;
                public int Prop { get; } = Helper.Checked(2);
            }

            public static class Helper
            {
                public static int Checked(int x)
                {
                    Contract.Requires(x > 0);
                    return x;
                }
            }

            public static class Subject
            {
                public static int CallsVirtualOverride(int x) => new Derived().Compute(x);
                public static Box CallsBinaryOp(Box a, Box b) => a + b;
                public static Box CallsUnaryOp(Box a) => -a;
                public static Box CallsIncrementOp(Box a) => ++a;
                public static int CallsConversionOp(Box a) => (int)a;
                public static Box CallsCompoundOp(Box a, Box b) { a += b; return a; }
                public static WithFieldInit CallsFieldInit() => new WithFieldInit();
                public static WithPropInit CallsPropInit() => new WithPropInit();
                public static int CycleA(int n) => n <= 0 ? 0 : CycleB(n - 1);
                public static int CycleB(int n) => n <= 0 ? 0 : CycleA(n - 1);
                public static int Plain(int n) => n + 1;
                public static int UncachedForForeign(int n) => n + 2;
            }
            """;

        var (compilation, tree, session) = CreateSession(source);
        var token = TestContext.CurrentContext.CancellationToken;

        foreach (var name in new[] { "CallsVirtualOverride", "CallsBinaryOp", "CallsUnaryOp", "CallsIncrementOp", "CallsConversionOp", "CallsCompoundOp", "CallsFieldInit", "CallsPropInit" })
        {
            var (method, syntax) = FindMethod(compilation, tree, name);
            Assert.That(session.MayReachCallPrecondition(method, syntax, token), Is.True, name);
        }

        var (cycleA, cycleASyntax) = FindMethod(compilation, tree, "CycleA");
        Assert.That(session.MayReachCallPrecondition(cycleA, cycleASyntax, token), Is.False);

        var (plain, plainSyntax) = FindMethod(compilation, tree, "Plain");
        Assert.That(session.MayReachCallPrecondition(plain, plainSyntax, token), Is.False);

        // A syntax node from another syntax tree outside the compilation returns false.
        var (uncached, _) = FindMethod(compilation, tree, "UncachedForForeign");
        var foreignTree = CSharpSyntaxTree.ParseText("public static class Foreign { public static int M() => 1; }");
        var foreignSyntax = foreignTree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Single();
        Assert.That(session.MayReachCallPrecondition(uncached, foreignSyntax, token), Is.False);
    }
}
