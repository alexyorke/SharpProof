using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CodeRefactorings;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using NUnit.Framework;
using SharpProof.Analyzer;

namespace SharpProof.CodeFixes.Test;

[TestFixture]
public sealed class ContractAuthoringCodeFixTests
{
    [Test]
    public async Task MovingAClauseCannotCrossAConditionalDirective()
    {
        const string source = """
            using SharpProof.Attributes;
            public static class Sample {
                public static int Step(int x) {
            #if !DEBUG
                    x++;
                    Contract.Requires(x > 0);
            #endif
                    return x;
                }
            }
            """;
        using var workspace = new AdhocWorkspace();
        var document = CreateDocument(workspace, source);
        var late = (await AnalyzeAsync(document)).Single(static d => d.Id == "SP0024");
        var fixes = new List<CodeAction>();
        await new MoveContractClauseToPrologueCodeFixProvider().RegisterCodeFixesAsync(
            new CodeFixContext(document, late, (action, _) => fixes.Add(action), TestContext.CurrentContext.CancellationToken));
        Assert.That(fixes, Is.Empty);
    }

    [Test]
    public async Task MoveContractClauseToPrologueFixesLateClauseAndClearsDiagnostic()
    {
        const string source = """
            using SharpProof.Attributes;
            public static class Sample
            {
                public static int Step(int x)
                {
                    Contract.Requires(x >= 0);
                    var y = x + 1;
                    Contract.Ensures(Contract.Result<int>() > x);
                    return y;
                }
            }
            """;
        using var workspace = new AdhocWorkspace();
        var document = CreateDocument(workspace, source);
        var diagnostics = await AnalyzeAsync(document);
        var late = diagnostics.Single(static d => d.Id == "SP0024");
        Assert.That(late.Properties["SharpProof.FixKind"], Is.EqualTo("MoveClauseToPrologue"));

        var provider = new MoveContractClauseToPrologueCodeFixProvider();
        Assert.That(provider.FixableDiagnosticIds, Is.EquivalentTo(["SP0024"]));
        Assert.That(provider.GetFixAllProvider(), Is.EqualTo(WellKnownFixAllProviders.BatchFixer));

        var fixes = new List<CodeAction>();
        await provider.RegisterCodeFixesAsync(new CodeFixContext(document, late, (action, _) => fixes.Add(action), TestContext.CurrentContext.CancellationToken));
        Assert.That(fixes, Has.Count.EqualTo(1));

        var operations = await fixes[0].GetOperationsAsync(TestContext.CurrentContext.CancellationToken);
        var changed = operations.OfType<ApplyChangesOperation>().Single().ChangedSolution.GetDocument(document.Id)!;
        var updatedText = (await changed.GetTextAsync(TestContext.CurrentContext.CancellationToken)).ToString();
        Assert.That(updatedText.IndexOf("Contract.Ensures", StringComparison.Ordinal), Is.LessThan(updatedText.IndexOf("var y = x + 1;", StringComparison.Ordinal)));
        Assert.That(await AnalyzeAsync(changed), Is.Empty);
    }

    [Test]
    public async Task MoveContractClauseToPrologueDeclinesClauseReferencingLocalVariable()
    {
        const string source = """
            using SharpProof.Attributes;
            public static class Sample
            {
                public static int Step(int x)
                {
                    var y = x + 1;
                    Contract.Ensures(Contract.Result<int>() == y);
                    return y;
                }
            }
            """;
        using var workspace = new AdhocWorkspace();
        var document = CreateDocument(workspace, source);
        var late = (await AnalyzeAsync(document)).Single(static d => d.Id == "SP0024");
        var fixes = new List<CodeAction>();
        await new MoveContractClauseToPrologueCodeFixProvider().RegisterCodeFixesAsync(
            new CodeFixContext(document, late, (action, _) => fixes.Add(action), TestContext.CurrentContext.CancellationToken));
        Assert.That(fixes, Is.Empty);
    }

    [TestCase("public static int Add(int x) { return x + 1; }", "Contract.Ensures(Contract.Result<int>() == Contract.Result<int>());")]
    [TestCase("public static string Name(int x) { return x.ToString(); }", "Contract.Ensures(true);")]
    [TestCase("public static void Run(int x) { }", "Contract.Requires(true);")]
    [TestCase("public static void Run(int x) { }", "Contract.Requires(true);", "#define LOCAL\n#undef OLD\n")]
    public async Task ContractPrologueRefactoringScaffoldsPrologueAndAddsUsing(string methodDeclaration, string expectedSnippet, string header = "")
    {
        ArgumentNullException.ThrowIfNull(methodDeclaration);
        ArgumentNullException.ThrowIfNull(expectedSnippet);
        ArgumentNullException.ThrowIfNull(header);
        var source = header + "public static class Sample { " + methodDeclaration + " }";
        using var workspace = new AdhocWorkspace();
        var document = CreateDocument(workspace, source);
        var root = (await document.GetSyntaxRootAsync(TestContext.CurrentContext.CancellationToken))!;
        var method = root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>().Single();

        var actions = new List<CodeAction>();
        await new ContractPrologueRefactoringProvider().ComputeRefactoringsAsync(
            new CodeRefactoringContext(document, method.Identifier.Span, actions.Add, TestContext.CurrentContext.CancellationToken));
        Assert.That(actions, Has.Count.EqualTo(1));

        var operations = await actions[0].GetOperationsAsync(TestContext.CurrentContext.CancellationToken);
        var changed = operations.OfType<ApplyChangesOperation>().Single().ChangedSolution.GetDocument(document.Id)!;
        var updatedText = (await changed.GetTextAsync(TestContext.CurrentContext.CancellationToken)).ToString();
        Assert.That(updatedText, Does.Contain("using SharpProof.Attributes;").And.Contain(expectedSnippet));
        Assert.That(CSharpSyntaxTree.ParseText(updatedText).GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);
        var compilation = await changed.Project.GetCompilationAsync(TestContext.CurrentContext.CancellationToken);
        Assert.That(compilation!.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);
    }

    [TestCase("ArgumentNullException.ThrowIfNull(text);", "Contract.Requires(text != null);")]
    [TestCase("ArgumentNullException.ThrowIfNull(paramName: name, argument: text);", "Contract.Requires(text != null);")]
    [TestCase("ArgumentNullException.ThrowIfNull(token);", "Contract.Requires(token is not null);")]
    [TestCase("ArgumentNullException.ThrowIfNull(token);", "Contract.Requires((object)token != null);", LanguageVersion.CSharp8)]
    [TestCase("ArgumentOutOfRangeException.ThrowIfNegative(count);", "Contract.Requires(count >= 0);")]
    [TestCase("ArgumentOutOfRangeException.ThrowIfNegative(paramName: name, value: count);", "Contract.Requires(count >= 0);")]
    [TestCase("ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);", "Contract.Requires(count > 0);")]
    [TestCase("ArgumentOutOfRangeException.ThrowIfNegativeOrZero(cost);", "Contract.Requires(cost > 0);")]
    [TestCase("ArgumentOutOfRangeException.ThrowIfNegative(wide);", "Contract.Requires(wide >= 0);")]
    [TestCase("ArgumentOutOfRangeException.ThrowIfNegativeOrZero(unsignedWide);", "Contract.Requires(unsignedWide > 0);")]
    [TestCase("ArgumentOutOfRangeException.ThrowIfNegativeOrZero(paramName: nameof(count), value: count);", "Contract.Requires(count > 0);")]
    [TestCase("if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));", "Contract.Requires(count >= 0);")]
    [TestCase("if (count <= 0) { throw new ArgumentOutOfRangeException(nameof(count)); }", "Contract.Requires(count > 0);")]
    [TestCase("if (count > 10) throw new ArgumentOutOfRangeException(nameof(count));", "Contract.Requires(count <= 10);")]
    [TestCase("if (count >= 10) throw new ArgumentOutOfRangeException(nameof(count));", "Contract.Requires(count < 10);")]
    [TestCase("if (count == 0) throw new ArgumentOutOfRangeException(nameof(count));", "Contract.Requires(count != 0);")]
    [TestCase("if (count != 0) throw new ArgumentOutOfRangeException(nameof(count));", "Contract.Requires(count == 0);")]
    [TestCase("if (optional < 0) throw new ArgumentException();", "Contract.Requires(!(optional < 0));")]
    [TestCase("if (optional == 0) throw new ArgumentException();", "Contract.Requires(optional != 0);")]
    [TestCase("if (amount >= 1) throw new ArgumentException();", "Contract.Requires(!(amount >= 1));")]
    [TestCase("if (amount != 0) throw new ArgumentException();", "Contract.Requires(amount == 0);")]
    [TestCase("if (count > ratio) throw new ArgumentException();", "Contract.Requires(!(count > ratio));")]
    [TestCase("if (half <= Half.Zero) throw new ArgumentException();", "Contract.Requires(!(half <= Half.Zero));")]
    [TestCase("if (count < 0 || count > 10) throw new ArgumentOutOfRangeException(nameof(count));", "Contract.Requires(!(count < 0 || count > 10));")]
    public async Task MirrorGuardAsRequiresPreservesGuardAndAddsPrologueClause(string guardStatement, string expectedRequires,
        LanguageVersion languageVersion = LanguageVersion.CSharp13)
    {
        ArgumentNullException.ThrowIfNull(guardStatement);
        ArgumentNullException.ThrowIfNull(expectedRequires);
        var source = $$"""
            using System;
            public static class Sample
            {
                public sealed class Token
                {
                    public static bool operator ==(Token left, Token right) => true;
                    public static bool operator !=(Token left, Token right) => false;
                }

                public static int Run(string text, int count, string name, int? optional, double amount, float ratio, Half half, Token token,
                    decimal cost, Int128 wide, UInt128 unsignedWide)
                {
                    {{guardStatement}}
                    return count;
                }
            }
            """;
        using var workspace = new AdhocWorkspace();
        var document = CreateDocument(workspace, source, languageVersion);
        var root = (await document.GetSyntaxRootAsync(TestContext.CurrentContext.CancellationToken))!;
        var method = root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>().Single();
        var guard = method.Body!.Statements[0];

        var actions = new List<CodeAction>();
        await new MirrorGuardAsRequiresRefactoringProvider().ComputeRefactoringsAsync(
            new CodeRefactoringContext(document, guard.Span, actions.Add, TestContext.CurrentContext.CancellationToken));
        Assert.That(actions, Has.Count.EqualTo(1));

        var operations = await actions[0].GetOperationsAsync(TestContext.CurrentContext.CancellationToken);
        var changed = operations.OfType<ApplyChangesOperation>().Single().ChangedSolution.GetDocument(document.Id)!;
        var updatedText = (await changed.GetTextAsync(TestContext.CurrentContext.CancellationToken)).ToString();
        Assert.That(updatedText, Does.Contain("using SharpProof.Attributes;").And.Contain(expectedRequires).And.Contain(guardStatement));
        var compilation = await changed.Project.GetCompilationAsync(TestContext.CurrentContext.CancellationToken);
        Assert.That(compilation!.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);
    }

    [TestCase("x = 4;", "ArgumentOutOfRangeException.ThrowIfNegative(x);", 0)]
    [TestCase("if (x < 0) return 0;", "if (x < 0) throw new ArgumentException();", 0)]
    [TestCase("", "if (x++ < 0) throw new ArgumentException();", 0)]
    [TestCase("", "if (g) throw new ArgumentException();", 0)]
    [TestCase("", "if (Reset(a)) throw new ArgumentException();", 0)]
    [TestCase("", "if (g[0]) throw new ArgumentException();", 0)]
    [TestCase("", "if (a[0] < 0) throw new ArgumentException();", 1)]
    [TestCase("if (item is IDisposable) throw new ArgumentException();", "if (a[0] < 0) throw new ArgumentException();", 0)]
    [TestCase("", "if (item is not IDisposable) throw new ArgumentException();", 0)]
    [TestCase("", "if ((item as IDisposable) is null) throw new ArgumentException();", 0)]
    [TestCase("", "if (item is string) throw new ArgumentException();", 1)]
    [TestCase("", "ArgumentOutOfRangeException.ThrowIfNegative(paramName: Reset(a).ToString(), value: z);", 0)]
    [TestCase("", "ArgumentOutOfRangeException.ThrowIfNegative(paramName: nameof(z), value: z);", 1)]
    [TestCase("", "ArgumentOutOfRangeException.ThrowIfNegative(paramName: (x = 1).ToString(), value: x);", 0)]
    [TestCase("", "ArgumentNullException.ThrowIfNull(name);", 0)]
    [TestCase("", "ArgumentOutOfRangeException.ThrowIfNegative(amount);", 0)]
    [TestCase("", "ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ratio);", 0)]
    [TestCase("", "ArgumentOutOfRangeException.ThrowIfNegative(cost);", 0)]
    [TestCase("", "#if !DEBUG\nif (x < 0) throw new ArgumentException();\n#endif", 0)]
    [TestCase("#if !DEBUG\nif (x > 50) throw new ArgumentException();", "if (x < 0) throw new ArgumentException();\n#endif", 0)]
    [TestCase("if (Reset(a)) throw new ArgumentException();", "if (a[0] < 0) throw new ArgumentException();", 0)]
    [TestCase("if (g) throw new ArgumentException();", "if (a[0] < 0) throw new ArgumentException();", 0)]
    [TestCase("if (g[^1]) throw new ArgumentException();", "if (a[0] < 0) throw new ArgumentException();", 0)]
    [TestCase("if (\"prefix\" + (object)g is \"bad\") throw new ArgumentException();", "if (a[0] < 0) throw new ArgumentException();", 0)]
    [TestCase("if (((dynamic)g)[0] is true) throw new ArgumentException();", "if (a[0] < 0) throw new ArgumentException();", 0)]
    [TestCase("if (a is null) throw new ArgumentException();", "if (a[0] < 0) throw new ArgumentException();", 1)]
    [TestCase("if (a is (0, 0)) throw new ArgumentException();", "if (a[0] < 0) throw new ArgumentException();", 0)]
    [TestCase("if ((a[0] = 1) < 0) throw new ArgumentException();", "if (a[0] < 0) throw new ArgumentException();", 0)]
    [TestCase("if (++a[0] < 0) throw new ArgumentException();", "if (a[0] < 0) throw new ArgumentException();", 0)]
    [TestCase("ArgumentOutOfRangeException.ThrowIfNegative(x, Reset(a).ToString());", "if (a[0] < 0) throw new ArgumentException();", 0)]
    [TestCase("ArgumentOutOfRangeException.ThrowIfNegative(x);", "if (a[0] < 0) throw new ArgumentException();", 1)]
    [TestCase("if (x > 50) throw new ArgumentException();", "ArgumentOutOfRangeException.ThrowIfNegative(x);", 1)]
    public async Task MirrorOnlyGuardsOnUnchangedEntryValues(string before, string guard, int expected)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(guard);
        using var workspace = new AdhocWorkspace();
        var source = $$"""
            using System;
            namespace System {
                public static class ArgumentNullException { public static void ThrowIfNull(string value) { } }
            }
            public static class Sample {
                private static bool Reset(int[] a) { a[0] = 0; return false; }
                public static void Deconstruct(this int[] a, out int p, out int q) { a[0] = 0; p = q = 1; }
                public sealed class Gate {
                    public int[] A;
                    public int Length => 1;
                    public override string ToString() { A[0] = 0; return "ok"; }
                    public bool this[int i] { get { A[0] = 0; return false; } }
                    public static implicit operator bool(Gate g) { g.A[0] = 0; return false; }
                    public static bool operator !(Gate g) => false;
                }
                public static int Run(int x, string name, double amount, float ratio, decimal cost, int[] a, Gate g, ref int z, object item) {
                    {{before}}
                    {{guard}}
                    return x;
                }
            }
            """;
        var document = CreateDocument(workspace, source);
        var token = TestContext.CurrentContext.CancellationToken;
        var root = (await document.GetSyntaxRootAsync(token))!;
        var method = root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>()
            .Single(static declaration => declaration.Identifier.ValueText == "Run");
        var actions = new List<CodeAction>();
        await new MirrorGuardAsRequiresRefactoringProvider().ComputeRefactoringsAsync(
            new CodeRefactoringContext(document, method.Body!.Statements[^2].Span, actions.Add, token));
        Assert.That(actions, Has.Count.EqualTo(expected));
    }

    [TestCase("using System;")]
    [TestCase("using SharpProof.Attributes;")]
    public async Task RefactoringsDeclineConditionalContractImports(string import)
    {
        ArgumentNullException.ThrowIfNull(import);
        using var workspace = new AdhocWorkspace();
        var document = CreateDocument(workspace, $$"""
            #if !DEBUG
            {{import}}
            #endif
            public static class C {
                public static void Run(int x) { if (x < 0) throw new System.Exception(); }
            }
            """);
        var token = TestContext.CurrentContext.CancellationToken;
        var root = (await document.GetSyntaxRootAsync(token))!;
        var method = root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>().Single();
        var actions = new List<CodeAction>();
        await new ContractPrologueRefactoringProvider().ComputeRefactoringsAsync(
            new CodeRefactoringContext(document, method.Identifier.Span, actions.Add, token));
        await new MirrorGuardAsRequiresRefactoringProvider().ComputeRefactoringsAsync(
            new CodeRefactoringContext(document, method.Body!.Statements[0].Span, actions.Add, token));
        Assert.That(actions, Is.Empty);
    }

    [Test]
    public async Task RefactoringsDeclineCompilingCallsToAnUnrelatedContract()
    {
        const string source = """
            public static class Sample
            {
                private static class Contract
                {
                    public static void Requires(bool condition) => throw new System.Exception();
                }
                public static void Run(int x)
                {
                    if (x < 0) throw new System.ArgumentException();
                }
            }
            """;
        using var workspace = new AdhocWorkspace();
        var document = CreateDocument(workspace, source);
        var token = TestContext.CurrentContext.CancellationToken;
        var root = (await document.GetSyntaxRootAsync(token))!;
        var method = root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>()
            .Single(static declaration => declaration.Identifier.ValueText == "Run");
        var actions = new List<CodeAction>();
        await new ContractPrologueRefactoringProvider().ComputeRefactoringsAsync(
            new CodeRefactoringContext(document, method.Identifier.Span, actions.Add, token));
        await new MirrorGuardAsRequiresRefactoringProvider().ComputeRefactoringsAsync(
            new CodeRefactoringContext(document, method.Body!.Statements[0].Span, actions.Add, token));
        Assert.That(actions, Is.Empty);
    }

    [Test]
    public async Task RefactoringsDeclineIneligibleContextsAndRespectExistingUsingsOrPrologues()
    {
        using var workspace = new AdhocWorkspace();
        var alreadyHasPrologue = """
            using System;
            using SharpProof.Attributes;
            public static class Sample
            {
                public static int Already(string text, int x)
                {
                    Contract.Requires(x >= 0);
                    ArgumentOutOfRangeException.ThrowIfNegative(x);
                    var local = x;
                    ArgumentNullException.ThrowIfNull(local);
                    ArgumentException.ThrowIfNullOrEmpty(text);
                    if (local < 0) throw new InvalidOperationException();
                    if (x < 0) return 0;
                    ArgumentNullException.ThrowIfNull(paramName: text, argument: local);
                    return x;
                }
            }
            """;
        var doc = CreateDocument(workspace, alreadyHasPrologue);
        var root = (await doc.GetSyntaxRootAsync(TestContext.CurrentContext.CancellationToken))!;
        var method = root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>().Single();

        var prologueProvider = new ContractPrologueRefactoringProvider();
        var guardProvider = new MirrorGuardAsRequiresRefactoringProvider();

        // Cursor outside method identifier -> declined
        var actions = new List<CodeAction>();
        await prologueProvider.ComputeRefactoringsAsync(new CodeRefactoringContext(doc, method.Body!.Span, actions.Add, TestContext.CurrentContext.CancellationToken));
        Assert.That(actions, Is.Empty);

        // Method already has prologue -> declined
        await prologueProvider.ComputeRefactoringsAsync(new CodeRefactoringContext(doc, method.Identifier.Span, actions.Add, TestContext.CurrentContext.CancellationToken));
        Assert.That(actions, Is.Empty);

        // Guard after existing prologue -> inserts after existing prologue and preserves existing using
        await guardProvider.ComputeRefactoringsAsync(new CodeRefactoringContext(doc, method.Body.Statements[1].Span, actions.Add, TestContext.CurrentContext.CancellationToken));
        Assert.That(actions, Has.Count.EqualTo(1));
        actions.Clear();

        // Non-statement (type declaration) -> declined
        var typeDecl = root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.TypeDeclarationSyntax>().Single();
        await guardProvider.ComputeRefactoringsAsync(new CodeRefactoringContext(doc, typeDecl.Identifier.Span, actions.Add, TestContext.CurrentContext.CancellationToken));
        Assert.That(actions, Is.Empty);

        // Local values, unsupported helpers and non-throwing branches are ineligible.
        for (var i = 2; i < method.Body.Statements.Count - 1; i++)
        {
            await guardProvider.ComputeRefactoringsAsync(new CodeRefactoringContext(doc, method.Body.Statements[i].Span, actions.Add, TestContext.CurrentContext.CancellationToken));
            Assert.That(actions, Is.Empty);
        }

        // Shadowed Contract type causes compile error -> declined by both providers
        var shadowed = """
            using System;
            public static class Shadow
            {
                private sealed class Contract { }
                public static int F(int x)
                {
                    if (x < 0) throw new ArgumentOutOfRangeException(nameof(x));
                    return x;
                }
            }
            """;
        var shadowedDoc = CreateDocument(workspace, shadowed);
        var shadowedRoot = (await shadowedDoc.GetSyntaxRootAsync(TestContext.CurrentContext.CancellationToken))!;
        var shadowedMethod = shadowedRoot.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>().Single();
        await prologueProvider.ComputeRefactoringsAsync(new CodeRefactoringContext(shadowedDoc, shadowedMethod.Identifier.Span, actions.Add, TestContext.CurrentContext.CancellationToken));
        await guardProvider.ComputeRefactoringsAsync(new CodeRefactoringContext(shadowedDoc, shadowedMethod.Body!.Statements[0].Span, actions.Add, TestContext.CurrentContext.CancellationToken));
        Assert.That(actions, Is.Empty);

        // Project without SharpProof.Attributes -> declined by both providers
        var bareProject = workspace.AddProject(ProjectInfo.Create(ProjectId.CreateNewId(), VersionStamp.Create(), "Bare", "Bare", LanguageNames.CSharp));
        var bareDoc = workspace.AddDocument(bareProject.Id, "Bare.cs", SourceText.From("public class C { public void M(int x) { if (x < 0) throw new System.Exception(); } }"));
        var bareRoot = (await bareDoc.GetSyntaxRootAsync(TestContext.CurrentContext.CancellationToken))!;
        var bareMethod = bareRoot.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>().Single();
        await prologueProvider.ComputeRefactoringsAsync(new CodeRefactoringContext(bareDoc, bareMethod.Identifier.Span, actions.Add, TestContext.CurrentContext.CancellationToken));
        await guardProvider.ComputeRefactoringsAsync(new CodeRefactoringContext(bareDoc, bareMethod.Body!.Statements[0].Span, actions.Add, TestContext.CurrentContext.CancellationToken));
        Assert.That(actions, Is.Empty);
    }

    private static Document CreateDocument(AdhocWorkspace workspace, string source, LanguageVersion languageVersion = LanguageVersion.CSharp13)
    {
        var trustedAssemblies = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(static path => MetadataReference.CreateFromFile(path))
            .Cast<MetadataReference>()
            .ToList();
        trustedAssemblies.Add(MetadataReference.CreateFromFile(typeof(SharpProof.Attributes.Contract).Assembly.Location));

        var project = workspace.AddProject(ProjectInfo.Create(
            ProjectId.CreateNewId(),
            VersionStamp.Create(),
            "Sample",
            "Sample",
            LanguageNames.CSharp,
            compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
            parseOptions: CSharpParseOptions.Default.WithLanguageVersion(languageVersion),
            metadataReferences: trustedAssemblies));
        return workspace.AddDocument(project.Id, "Sample.cs", SourceText.From(source));
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(Document document)
    {
        var compilation = (await document.Project.GetCompilationAsync(TestContext.CurrentContext.CancellationToken))!;
        var analyzer = new SharpProofAnalyzer();
        var withAnalyzers = compilation.WithAnalyzers([analyzer]);
        return await withAnalyzers.GetAnalyzerDiagnosticsAsync(TestContext.CurrentContext.CancellationToken);
    }
}
