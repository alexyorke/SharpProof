using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;

namespace SharpProof.Frontend.Test;

// How a lambda uses a mutable struct it captures decides whether the capture is read-only: a store, a call of a
// member that is not readonly, a by-reference or address use, or a use the analysis does not understand may change the
// variable the owner holds, and the conversion is then not admitted as a capture.
[TestFixture]
internal sealed class AnonymousFunctionCaptureUseCoverageTests
{
    private const string Types = """
        public struct Inner { public int F; }
        public struct S
        {
            public int F;
            public Inner In;
            public int P { get => F; }
            public int Q { readonly get => F; set { F = value; } }
            public void M() { F++; }
            public readonly int R() => F;
            public static void Take(S value) { }
            public static void Edit(ref S value) { }
            public static void Look(in S value) { }
        }
        """;

    private static IEnumerable<TestCaseData> Data()
    {
        yield return new TestCaseData("() => s.F", true).SetName("field-read");
        yield return new TestCaseData("() => s.In.F", true).SetName("nested-field-read");
        yield return new TestCaseData("() => s.P", null).SetName("property-with-getter");
        yield return new TestCaseData("() => s.Q", true).SetName("property-with-readonly-getter");
        yield return new TestCaseData("() => { s.Q = 1; return 0; }", null).SetName("property-set");
        yield return new TestCaseData("() => s.R()", true).SetName("readonly-method");
        yield return new TestCaseData("() => { s.M(); return 0; }", null).SetName("mutating-method");
        yield return new TestCaseData("() => s", true).SetName("copy-returned");
        yield return new TestCaseData("() => { var t = s; return t.F; }", true).SetName("copy-to-local");
        yield return new TestCaseData("() => { S t = default; t = s; return t.F; }", true).SetName("copy-assigned");
        yield return new TestCaseData("() => s is S ? 1 : 0", true).SetName("type-test");
        yield return new TestCaseData("() => s is { F: 1 } ? 1 : 0", true).SetName("pattern-test");
        yield return new TestCaseData("() => $\"{s}\".Length", true).SetName("interpolated");
        yield return new TestCaseData("() => { S.Take(s); return 0; }", true).SetName("passed-by-value");
        yield return new TestCaseData("() => { S.Look(in s); return 0; }", true).SetName("passed-by-in");
        yield return new TestCaseData("() => { S.Edit(ref s); return 0; }", null).SetName("passed-by-ref");
        yield return new TestCaseData("() => new[] { s }.Length", null).SetName("array-element");
        yield return new TestCaseData("() => (n > 0 ? s : default).F", null).SetName("conditional");
        yield return new TestCaseData("() => new { s }.s.F", true).SetName("anonymous-type");
        yield return new TestCaseData("() => { (s, n) = (default, 1); return n; }", null).SetName("deconstructed");
        yield return new TestCaseData("() => { s.F = 3; return 0; }", null).SetName("field-write");
        yield return new TestCaseData("() => { s.F++; return 0; }", null).SetName("increment");
        yield return new TestCaseData("() => { s.F += 2; return 0; }", null).SetName("compound");
        yield return new TestCaseData("() => { ref S r = ref s; return r.F; }", null).SetName("ref-local");
        yield return new TestCaseData("() => ((System.Func<int>)(() => s.F))()", true).SetName("nested-lambda-reads");
    }

    // Null: the lambda may change the variable it captures, so the conversion is not a read-only capture.
    [TestCaseSource(nameof(Data))]
    public async Task AUseOfACapturedStructIsReadOnlyOrNot(string lambda, bool? expected)
    {
        ArgumentNullException.ThrowIfNull(lambda);

        var token = TestContext.CurrentContext.CancellationToken;
        var source = Types + "public static class C { public static void Target(int n) { S s = default; var f = " + lambda + "; f(); } }";
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp12), cancellationToken: token);
        var compilation = CSharpCompilation.Create(
            "CaptureUse",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true)
        );

        Assert.That(
            compilation.GetDiagnostics(token).Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error),
            Is.Empty
        );

        var model = compilation.GetSemanticModel(tree);
        var method = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(static item => item.Identifier.ValueText == "Target");
        var creation = model.GetOperation(method, token)!.DescendantsAndSelf().OfType<IDelegateCreationOperation>().First();

        Assert.That(AnonymousFunctionCreation.Captures(creation, compilation, token), Is.EqualTo(expected));
    }
}
