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
[Parallelizable(ParallelScope.Children)]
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
            new CodeFixContext(document, late, (action, _) => fixes.Add(action), TestContext.CurrentContext.CancellationToken)
        );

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
        await provider.RegisterCodeFixesAsync(
            new CodeFixContext(document, late, (action, _) => fixes.Add(action), TestContext.CurrentContext.CancellationToken)
        );

        Assert.That(fixes, Has.Count.EqualTo(1));

        var operations = await fixes[0].GetOperationsAsync(TestContext.CurrentContext.CancellationToken);
        var changed = operations.OfType<ApplyChangesOperation>().Single().ChangedSolution.GetDocument(document.Id)!;
        var updatedText = (await changed.GetTextAsync(TestContext.CurrentContext.CancellationToken)).ToString();

        Assert.That(
            updatedText.IndexOf("Contract.Ensures", StringComparison.Ordinal),
            Is.LessThan(updatedText.IndexOf("var y = x + 1;", StringComparison.Ordinal))
        );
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
            new CodeFixContext(document, late, (action, _) => fixes.Add(action), TestContext.CurrentContext.CancellationToken)
        );

        Assert.That(fixes, Is.Empty);
    }

    [TestCase("x = x < 0 ? 0 : x;", "Contract.Requires(x >= 0);")]
    [TestCase("x++;", "Contract.Requires(x > 0);")]
    [TestCase("State = 1;", "Contract.Requires(State > 0);")]
    [TestCase("State++;", "Contract.Requires(State > 0);")]
    [TestCase("Mutate();", "Contract.Requires(State > 0);")]
    [TestCase("if (x < 0) return -1;", "Contract.Requires(x >= 0);")]
    [TestCase("var y = x == 0 ? throw new System.ArgumentException() : x;", "Contract.Requires(x != 0);")]
    [TestCase("var y = SideEffectProp;", "Contract.Requires(State > 0);")]
    [TestCase("var y = Box[x];", "Contract.Requires(State > 0);")]
    [TestCase("var y = Box + Box;", "Contract.Requires(State > 0);")]
    [TestCase("int y = Box;", "Contract.Requires(State > 0);")]
    [TestCase("var y = 10 / x;", "Contract.Requires(x >= 0);")]
    [TestCase("var y = 10 % x;", "Contract.Requires(x >= 0);")]
    [TestCase("var y = checked(x + 1);", "Contract.Requires(x >= 0);")]
    [TestCase("var y = (byte)x;", "Contract.Requires(x >= 0);")]
    [TestCase("var y = new int[x];", "Contract.Requires(x >= 0);")]
    [TestCase("int[] y = [x];", "Contract.Requires(x >= 0);")]
    [TestCase("System.Span<int> y = stackalloc int[x];", "Contract.Requires(x >= 0);")]
    public async Task MoveContractClauseToPrologueDeclinesUnsafeReorderAcrossMutationOrControlFlow(
        string precedingStatement,
        string clauseStatement
    )
    {
        ArgumentNullException.ThrowIfNull(precedingStatement);
        ArgumentNullException.ThrowIfNull(clauseStatement);

        var source = $$"""
            using SharpProof.Attributes;
            public sealed class SideEffectBox
            {
                public int this[int index] { get { Sample.State = index; return index; } }
                public static int operator +(SideEffectBox a, SideEffectBox b) { Sample.State = 1; return 1; }
                public static implicit operator int(SideEffectBox a) { Sample.State = 1; return 1; }
            }
            public static class Sample
            {
                public static int State;
                public static SideEffectBox Box = new SideEffectBox();
                public static int SideEffectProp { get { State = 1; return 1; } }
                private static void Mutate() { State = 1; }
                public static int Step(int x)
                {
                    {{precedingStatement}}
                    {{clauseStatement}}
                    return x;
                }
            }
            """;
        using var workspace = new AdhocWorkspace();
        var document = CreateDocument(workspace, source);
        var late = (await AnalyzeAsync(document)).Single(static d => d.Id == "SP0024");
        var fixes = new List<CodeAction>();
        await new MoveContractClauseToPrologueCodeFixProvider().RegisterCodeFixesAsync(
            new CodeFixContext(document, late, (action, _) => fixes.Add(action), TestContext.CurrentContext.CancellationToken)
        );

        Assert.That(fixes, Is.Empty);
    }

    [Test]
    public async Task MoveContractClauseToPrologueAllowsReorderAcrossUnrelatedLocalComputation()
    {
        const string source = """
            using SharpProof.Attributes;
            public static class Sample
            {
                public static int Step(int x)
                {
                    Contract.Requires(x >= 0);
                    var y = x + 1;
                    y++;
                    Contract.Ensures(Contract.Result<int>() > x);
                    return y;
                }
            }
            """;
        using var workspace = new AdhocWorkspace();
        var document = CreateDocument(workspace, source);
        var late = (await AnalyzeAsync(document)).Single(static d => d.Id == "SP0024");
        var fixes = new List<CodeAction>();
        await new MoveContractClauseToPrologueCodeFixProvider().RegisterCodeFixesAsync(
            new CodeFixContext(document, late, (action, _) => fixes.Add(action), TestContext.CurrentContext.CancellationToken)
        );

        Assert.That(fixes, Has.Count.EqualTo(1));
        var operations = await fixes[0].GetOperationsAsync(TestContext.CurrentContext.CancellationToken);
        var changed = operations.OfType<ApplyChangesOperation>().Single().ChangedSolution.GetDocument(document.Id)!;
        var updatedText = (await changed.GetTextAsync(TestContext.CurrentContext.CancellationToken)).ToString();

        Assert.That(
            updatedText.IndexOf("Contract.Ensures", StringComparison.Ordinal),
            Is.LessThan(updatedText.IndexOf("var y = x + 1;", StringComparison.Ordinal))
        );
        Assert.That(await AnalyzeAsync(changed), Is.Empty);
    }

    [Test]
    public async Task MoveContractClauseToPrologueAllowsReorderAcrossUncheckedLocalDeclaration()
    {
        const string source = """
            using SharpProof.Attributes;
            public static class Sample
            {
                public static long Step(int x)
                {
                    Contract.Requires(x >= 0);
                    int local = x + 1;
                    long wide = local;
                    Contract.Ensures(Contract.Result<long>() > x);
                    return wide;
                }
            }
            """;
        using var workspace = new AdhocWorkspace();
        var document = CreateDocument(workspace, source);
        var late = (await AnalyzeAsync(document)).Single(static d => d.Id == "SP0024");
        var fixes = new List<CodeAction>();
        await new MoveContractClauseToPrologueCodeFixProvider().RegisterCodeFixesAsync(
            new CodeFixContext(document, late, (action, _) => fixes.Add(action), TestContext.CurrentContext.CancellationToken)
        );

        Assert.That(fixes, Has.Count.EqualTo(1));
    }

    [TestCase("public static int Add(int x) { return x + 1; }", "Contract.Ensures(Contract.Result<int>() == Contract.Result<int>());")]
    [TestCase("public static string Name(int x) { return x.ToString(); }", "Contract.Ensures(true);")]
    [TestCase("public static void Run(int x) { }", "Contract.Requires(true);")]
    [TestCase("public static void Run(int x) { }", "Contract.Requires(true);", "#define LOCAL\n#undef OLD\n")]
    public async Task ContractPrologueRefactoringScaffoldsPrologueAndAddsUsing(
        string methodDeclaration,
        string expectedSnippet,
        string header = ""
    )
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
            new CodeRefactoringContext(document, method.Identifier.Span, actions.Add, TestContext.CurrentContext.CancellationToken)
        );

        Assert.That(actions, Has.Count.EqualTo(1));

        var operations = await actions[0].GetOperationsAsync(TestContext.CurrentContext.CancellationToken);
        var changed = operations.OfType<ApplyChangesOperation>().Single().ChangedSolution.GetDocument(document.Id)!;
        var updatedText = (await changed.GetTextAsync(TestContext.CurrentContext.CancellationToken)).ToString();

        Assert.That(updatedText, Does.Contain("using SharpProof.Attributes;").And.Contain(expectedSnippet));
        Assert.That(
            CSharpSyntaxTree.ParseText(updatedText).GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error),
            Is.Empty
        );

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
    [TestCase(
        "ArgumentOutOfRangeException.ThrowIfNegativeOrZero(paramName: nameof(count), value: count);",
        "Contract.Requires(count > 0);"
    )]
    [TestCase("ArgumentOutOfRangeException.ThrowIfZero(count);", "Contract.Requires(count != 0);")]
    [TestCase("ArgumentOutOfRangeException.ThrowIfZero(cost);", "Contract.Requires(cost != 0);")]
    [TestCase("ArgumentOutOfRangeException.ThrowIfLessThan(count, 5);", "Contract.Requires(count >= 5);")]
    [TestCase("ArgumentOutOfRangeException.ThrowIfLessThan(cost, 0m);", "Contract.Requires(cost >= 0m);")]
    [TestCase("ArgumentOutOfRangeException.ThrowIfLessThan(cost, decimal.Zero);", "Contract.Requires(cost >= decimal.Zero);")]
    [TestCase("ArgumentOutOfRangeException.ThrowIfLessThan<long>(count, 16777217);", "Contract.Requires(count >= 16777217);")]
    [TestCase("ArgumentOutOfRangeException.ThrowIfLessThan(count, count + 1);", "Contract.Requires(count >= (count + 1));")]
    [TestCase("ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(count, 5);", "Contract.Requires(count > 5);")]
    [TestCase("ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(cost, 0m);", "Contract.Requires(cost > 0m);")]
    [TestCase("ArgumentOutOfRangeException.ThrowIfGreaterThan(count, 10);", "Contract.Requires(count <= 10);")]
    [TestCase("ArgumentOutOfRangeException.ThrowIfGreaterThan(cost, 10m);", "Contract.Requires(cost <= 10m);")]
    [TestCase("ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(count, 10);", "Contract.Requires(count < 10);")]
    [TestCase("ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(cost, 10m);", "Contract.Requires(cost < 10m);")]
    [TestCase("ArgumentOutOfRangeException.ThrowIfEqual(count, 0);", "Contract.Requires(count != 0);")]
    [TestCase("ArgumentOutOfRangeException.ThrowIfEqual(cost, 0m);", "Contract.Requires(cost != 0m);")]
    [TestCase("ArgumentOutOfRangeException.ThrowIfNotEqual(count, 1);", "Contract.Requires(count == 1);")]
    [TestCase("ArgumentOutOfRangeException.ThrowIfNotEqual(cost, 1m);", "Contract.Requires(cost == 1m);")]
    [TestCase("ArgumentOutOfRangeException.ThrowIfEqual(flag, true);", "Contract.Requires(flag != true);")]
    [TestCase("ArgumentOutOfRangeException.ThrowIfEqual(flag, false || true);", "Contract.Requires(flag != (false || true));")]
    [TestCase("ArgumentOutOfRangeException.ThrowIfLessThan(count, 1 | 2);", "Contract.Requires(count >= (1 | 2));")]
    [TestCase("ArgumentOutOfRangeException.ThrowIfNotEqual(count, true ? 2 : 3);", "Contract.Requires(count == (true ? 2 : 3));")]
    [TestCase("ArgumentOutOfRangeException.ThrowIfNotEqual(flag, false);", "Contract.Requires(flag == false);")]
    [TestCase("ArgumentException.ThrowIfNullOrEmpty(text);", "Contract.Requires(text != null && text.Length > 0);")]
    [TestCase("ObjectDisposedException.ThrowIf(flag, typeof(Sample));", "Contract.Requires(!flag);")]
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
    [TestCase(
        "if (count < 0 || count > 10) throw new ArgumentOutOfRangeException(nameof(count));",
        "Contract.Requires(!(count < 0 || count > 10));"
    )]
    public async Task MirrorGuardAsRequiresPreservesGuardAndAddsPrologueClause(
        string guardStatement,
        string expectedRequires,
        LanguageVersion languageVersion = LanguageVersion.CSharp13
    )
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
                    decimal cost, Int128 wide, UInt128 unsignedWide, bool flag)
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
            new CodeRefactoringContext(document, guard.Span, actions.Add, TestContext.CurrentContext.CancellationToken)
        );

        Assert.That(actions, Has.Count.EqualTo(1));

        var operations = await actions[0].GetOperationsAsync(TestContext.CurrentContext.CancellationToken);
        var changed = operations.OfType<ApplyChangesOperation>().Single().ChangedSolution.GetDocument(document.Id)!;
        var updatedText = (await changed.GetTextAsync(TestContext.CurrentContext.CancellationToken)).ToString();

        Assert.That(updatedText, Does.Contain("using SharpProof.Attributes;").And.Contain(expectedRequires).And.Contain(guardStatement));

        var reopened = document.WithText(Microsoft.CodeAnalysis.Text.SourceText.From(updatedText));
        var compilation = await reopened.Project.GetCompilationAsync(TestContext.CurrentContext.CancellationToken);

        Assert.That(compilation!.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);
    }

    [TestCase("x = 4;", "ArgumentOutOfRangeException.ThrowIfNegative(x);", 0)]
    [TestCase("", "ArgumentOutOfRangeException.ThrowIfLessThan<float>(x, 16777217);", 0)]
    [TestCase("", "ArgumentOutOfRangeException.ThrowIfEqual<float>(x, 16777217);", 0)]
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
    [TestCase("", "ArgumentOutOfRangeException.ThrowIfNegative<decimal>(x);", 0)]
    [TestCase("", "ArgumentOutOfRangeException.ThrowIfLessThan(amount, 0.0);", 0)]
    [TestCase("", "ArgumentOutOfRangeException.ThrowIfEqual(amount, 0.0);", 0)]
    [TestCase("", "ArgumentOutOfRangeException.ThrowIfLessThan(half, Half.Zero);", 0)]
    [TestCase("", "ArgumentOutOfRangeException.ThrowIfEqual(half, Half.Zero);", 0)]
    [TestCase("", "ArgumentOutOfRangeException.ThrowIfEqual<object>(x, 0);", 0)]
    [TestCase("", "ArgumentOutOfRangeException.ThrowIfLessThan(x, a[0]);", 1)]
    [TestCase("", "ArgumentOutOfRangeException.ThrowIfLessThan(x, g.Length);", 0)]
    [TestCase("", "ArgumentOutOfRangeException.ThrowIfLessThan(x, Reset(a) ? 1 : 0);", 0)]
    [TestCase("", "ArgumentOutOfRangeException.ThrowIfLessThan(x, (x = 1));", 0)]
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
                public static int Run(int x, string name, double amount, float ratio, decimal cost, Half half, int[] a, Gate g, ref int z, object item) {
                    {{before}}
                    {{guard}}
                    return x;
                }
            }
            """;
        var document = CreateDocument(workspace, source);
        var token = TestContext.CurrentContext.CancellationToken;
        var root = (await document.GetSyntaxRootAsync(token))!;
        var method = root.DescendantNodes()
            .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>()
            .Single(static declaration => declaration.Identifier.ValueText == "Run");
        var actions = new List<CodeAction>();
        await new MirrorGuardAsRequiresRefactoringProvider().ComputeRefactoringsAsync(
            new CodeRefactoringContext(document, method.Body!.Statements[^2].Span, actions.Add, token)
        );

        Assert.That(actions, Has.Count.EqualTo(expected));
    }

    [TestCase("using System;")]
    [TestCase("using SharpProof.Attributes;")]
    public async Task RefactoringsDeclineConditionalContractImports(string import)
    {
        ArgumentNullException.ThrowIfNull(import);

        using var workspace = new AdhocWorkspace();
        var document = CreateDocument(
            workspace,
            $$"""
            #if !DEBUG
            {{import}}
            #endif
            public static class C {
                public static void Run(int x) { if (x < 0) throw new System.Exception(); }
            }
            """
        );
        var token = TestContext.CurrentContext.CancellationToken;
        var root = (await document.GetSyntaxRootAsync(token))!;
        var method = root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>().Single();
        var actions = new List<CodeAction>();
        await new ContractPrologueRefactoringProvider().ComputeRefactoringsAsync(
            new CodeRefactoringContext(document, method.Identifier.Span, actions.Add, token)
        );
        await new MirrorGuardAsRequiresRefactoringProvider().ComputeRefactoringsAsync(
            new CodeRefactoringContext(document, method.Body!.Statements[0].Span, actions.Add, token)
        );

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
        var method = root.DescendantNodes()
            .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>()
            .Single(static declaration => declaration.Identifier.ValueText == "Run");
        var actions = new List<CodeAction>();
        await new ContractPrologueRefactoringProvider().ComputeRefactoringsAsync(
            new CodeRefactoringContext(document, method.Identifier.Span, actions.Add, token)
        );
        await new MirrorGuardAsRequiresRefactoringProvider().ComputeRefactoringsAsync(
            new CodeRefactoringContext(document, method.Body!.Statements[0].Span, actions.Add, token)
        );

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

        var actions = new List<CodeAction>();
        await prologueProvider.ComputeRefactoringsAsync(
            new CodeRefactoringContext(doc, method.Body!.Span, actions.Add, TestContext.CurrentContext.CancellationToken)
        );

        Assert.That(actions, Is.Empty);

        await prologueProvider.ComputeRefactoringsAsync(
            new CodeRefactoringContext(doc, method.Identifier.Span, actions.Add, TestContext.CurrentContext.CancellationToken)
        );

        Assert.That(actions, Is.Empty);

        await guardProvider.ComputeRefactoringsAsync(
            new CodeRefactoringContext(doc, method.Body.Statements[1].Span, actions.Add, TestContext.CurrentContext.CancellationToken)
        );

        Assert.That(actions, Has.Count.EqualTo(1));
        actions.Clear();

        var typeDecl = root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.TypeDeclarationSyntax>().Single();
        await guardProvider.ComputeRefactoringsAsync(
            new CodeRefactoringContext(doc, typeDecl.Identifier.Span, actions.Add, TestContext.CurrentContext.CancellationToken)
        );

        Assert.That(actions, Is.Empty);

        for (var i = 2; i < method.Body.Statements.Count - 1; i++)
        {
            await guardProvider.ComputeRefactoringsAsync(
                new CodeRefactoringContext(doc, method.Body.Statements[i].Span, actions.Add, TestContext.CurrentContext.CancellationToken)
            );
            Assert.That(actions, Is.Empty);
        }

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
        await prologueProvider.ComputeRefactoringsAsync(
            new CodeRefactoringContext(
                shadowedDoc,
                shadowedMethod.Identifier.Span,
                actions.Add,
                TestContext.CurrentContext.CancellationToken
            )
        );
        await guardProvider.ComputeRefactoringsAsync(
            new CodeRefactoringContext(
                shadowedDoc,
                shadowedMethod.Body!.Statements[0].Span,
                actions.Add,
                TestContext.CurrentContext.CancellationToken
            )
        );

        Assert.That(actions, Is.Empty);

        var bareProject = workspace.AddProject(
            ProjectInfo.Create(ProjectId.CreateNewId(), VersionStamp.Create(), "Bare", "Bare", LanguageNames.CSharp)
        );
        var bareDoc = workspace.AddDocument(
            bareProject.Id,
            "Bare.cs",
            SourceText.From("public class C { public void M(int x) { if (x < 0) throw new System.Exception(); } }")
        );
        var bareRoot = (await bareDoc.GetSyntaxRootAsync(TestContext.CurrentContext.CancellationToken))!;
        var bareMethod = bareRoot.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>().Single();
        await prologueProvider.ComputeRefactoringsAsync(
            new CodeRefactoringContext(bareDoc, bareMethod.Identifier.Span, actions.Add, TestContext.CurrentContext.CancellationToken)
        );
        await guardProvider.ComputeRefactoringsAsync(
            new CodeRefactoringContext(
                bareDoc,
                bareMethod.Body!.Statements[0].Span,
                actions.Add,
                TestContext.CurrentContext.CancellationToken
            )
        );

        Assert.That(actions, Is.Empty);
    }

    [TestCase(
        "static class Contract { public static void Requires(bool value) => throw new System.Exception(); }",
        "int x",
        "return F(x);",
        null
    )]
    [TestCase("", "int x", "int Local(int x) { return F(x); } return Local(-1);", null)]
    [TestCase("", "int x", "x = 0; return F(x);", null)]
    [TestCase("", "\n#if !DEBUG\nint x\n#endif\n", "\n#if !DEBUG\nreturn F(x);\n#else\nreturn 0;\n#endif\n", null)]
    [TestCase("", "int @class", "return F(@class);", "Contract.Requires(@class > 0);")]
    [TestCase(
        "static int Requires(int n) => n;",
        "int x",
        "return F(x);",
        "Contract.Requires(x > 0);",
        "bool trace = false",
        "Requires(n)"
    )]
    [TestCase("static int Helper(int n) => n;", "int x", "return F(x);", "Contract.Requires(x > 0);", "bool trace = false", "Helper(n)")]
    [TestCase("", "int x", "return F(x);", "Contract.Requires(x > 0);", "[ResourceBooleanInput(1, 1)] bool trace = false", "n")]
    public async Task PropagationRequiresAnUnchangedParameterAndTheRealContract(
        string members,
        string parameter,
        string body,
        string? expected,
        string optional = "bool trace = false",
        string expression = "n"
    )
    {
        ArgumentNullException.ThrowIfNull(members);
        ArgumentNullException.ThrowIfNull(parameter);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(optional);
        ArgumentNullException.ThrowIfNull(expression);

        using var workspace = new AdhocWorkspace();
        var document = CreateDocument(
            workspace,
            $$"""
            using SharpProof.Attributes;
            static class C {
                {{members}}
                static int F([Positive] int n, {{optional}}) => {{expression}};
                static int M({{parameter}}) { {{body}} }
            }
            """
        );
        var token = TestContext.CurrentContext.CancellationToken;
        var root = (await document.GetSyntaxRootAsync(token))!;
        var call = root.DescendantNodes()
            .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax>()
            .Single(static invocation => invocation.Expression.ToString() == "F");
        var descriptor = new DiagnosticDescriptor("SP0027", "Precondition", "Violated", "Contracts", DiagnosticSeverity.Warning, true);
        var fixes = new List<CodeAction>();
        await new PropagateCalleePreconditionCodeFixProvider().RegisterCodeFixesAsync(
            new CodeFixContext(document, Diagnostic.Create(descriptor, call.GetLocation()), (action, _) => fixes.Add(action), token)
        );

        Assert.That(fixes, Has.Count.EqualTo(expected == null ? 0 : 1));
        if (expected == null)
        {
            return;
        }
        var operations = await fixes[0].GetOperationsAsync(token);
        var changed = operations.OfType<ApplyChangesOperation>().Single().ChangedSolution.GetDocument(document.Id)!;
        var text = (await changed.GetTextAsync(token)).ToString();

        Assert.That(text, Does.Contain(expected));

        var reopened = document.WithText(Microsoft.CodeAnalysis.Text.SourceText.From(text));
        var compilation = await reopened.Project.GetCompilationAsync(token);

        Assert.That(compilation!.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);
    }

    [Test]
    public async Task PropagationRequiresNullIdentityWithOverloadedOperatorsOnCSharp8()
    {
        using var workspace = new AdhocWorkspace();
        var document = CreateDocument(
            workspace,
            """
            using SharpProof.Attributes;
            sealed class Token {
                public static bool operator ==(Token a, Token b) => true;
                public static bool operator !=(Token a, Token b) => false;
                static int F([NonNull] Token value) => 1;
                static int M(Token t) { return F(t); }
            }
            """,
            LanguageVersion.CSharp8
        );
        var token = TestContext.CurrentContext.CancellationToken;
        var root = (await document.GetSyntaxRootAsync(token))!;
        var call = root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax>().Single();
        var descriptor = new DiagnosticDescriptor("SP0027", "Precondition", "Violated", "Contracts", DiagnosticSeverity.Warning, true);
        var fixes = new List<CodeAction>();
        await new PropagateCalleePreconditionCodeFixProvider().RegisterCodeFixesAsync(
            new CodeFixContext(document, Diagnostic.Create(descriptor, call.GetLocation()), (action, _) => fixes.Add(action), token)
        );
        var operations = await fixes.Single().GetOperationsAsync(token);
        var changed = operations.OfType<ApplyChangesOperation>().Single().ChangedSolution.GetDocument(document.Id)!;

        Assert.That((await changed.GetTextAsync(token)).ToString(), Does.Contain("Contract.Requires((object)t != null);"));
    }

    [Test]
    public async Task PartialImplementationRequirementsPrecludeUnrelatedAttributePropagation()
    {
        using var workspace = new AdhocWorkspace();
        var document = CreateDocument(
            workspace,
            """
            using SharpProof.Attributes;
            public static partial class C {
                private static partial int F([Positive] int n);
                private static partial int F(int n) { Contract.Requires(false); return n; }
                public static int M(int x) { return F(x); }
            }
            """
        );
        var token = TestContext.CurrentContext.CancellationToken;
        var root = (await document.GetSyntaxRootAsync(token))!;
        var call = root.DescendantNodes()
            .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax>()
            .Single(static invocation => invocation.Expression.ToString() == "F");
        var descriptor = new DiagnosticDescriptor("SP0051", "Precondition", "Violated", "Contracts", DiagnosticSeverity.Error, true);
        var fixes = new List<CodeAction>();
        await new PropagateCalleePreconditionCodeFixProvider().RegisterCodeFixesAsync(
            new CodeFixContext(document, Diagnostic.Create(descriptor, call.GetLocation()), (action, _) => fixes.Add(action), token)
        );

        Assert.That(fixes, Is.Empty);
    }

    [TestCase("static int F([Positive] int a, [Positive] int b) => a;", "F(-1, x)")]
    [TestCase("static int F([Positive] int a, int b) { Contract.Requires(b > 0); return a; }", "F(x, -1)")]
    [TestCase("static int F([Positive] int a) { Contract.Requires(false); return a; }", "F(x)")]
    public async Task PropagationRequiresTheViolatedArgumentToBeForwarded(string callee, string call)
    {
        ArgumentNullException.ThrowIfNull(callee);
        ArgumentNullException.ThrowIfNull(call);

        using var workspace = new AdhocWorkspace();
        var document = CreateDocument(
            workspace,
            $$"""
            using SharpProof.Attributes;
            public static class C {
                {{callee}}
                public static int M(int x) { return {{call}}; }
            }
            """
        );
        var diagnostic = (await AnalyzeAsync(document)).Single(static item => item.Id == "SP0027");
        var fixes = new List<CodeAction>();
        await new PropagateCalleePreconditionCodeFixProvider().RegisterCodeFixesAsync(
            new CodeFixContext(document, diagnostic, (action, _) => fixes.Add(action), TestContext.CurrentContext.CancellationToken)
        );

        Assert.That(fixes, Is.Empty);
    }

    [Test]
    public async Task PropagateCalleePreconditionCodeFixAddsCallerRequiresAndHandlesEdgeCases()
    {
        const string source = """
            using System;
            using SharpProof.Attributes;

            public static class Sample
            {
                public static int Callee(
                    [NonNull] string text,
                    [NonNull] object obj,
                    [Positive] int count,
                    [InRange(-5, 100)] int bounded,
                    [InRange(long.MinValue, 5000000000L)] long wide,
                    [ResourceBooleanInput] bool nonContractAttr,
                    [Obsolete] int ignored)
                    => text.Length + count + bounded + (int)wide + ignored + obj.GetHashCode() + (nonContractAttr ? 1 : 0);

                public static int Caller(string text, object obj, int count, int bounded, long wide, bool nonContractAttr, int ignored)
                {
                    Contract.Requires(count > 0);
                    return Callee(text, obj, count, bounded, wide, nonContractAttr, ignored);
                }

                public static int CallerWithConstant()
                {
                    return Callee("ok", new object(), 1, 0, 1L, true, 0);
                }
            }
            """;
        using var workspace = new AdhocWorkspace();
        var document = CreateDocument(workspace, source);
        var root = (await document.GetSyntaxRootAsync(TestContext.CurrentContext.CancellationToken))!;
        var calls = root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax>().ToArray();
        var callerCall = calls.Single(static c => c.ToString().StartsWith("Callee(text", StringComparison.Ordinal));
        var constCall = calls.Single(static c => c.ToString().StartsWith("Callee(\"ok\"", StringComparison.Ordinal));

        var provider = new PropagateCalleePreconditionCodeFixProvider();

        Assert.That(provider.FixableDiagnosticIds, Is.EquivalentTo(["SP0027", "SP0051"]));
        Assert.That(provider.GetFixAllProvider(), Is.EqualTo(WellKnownFixAllProviders.BatchFixer));

        var descriptor = new DiagnosticDescriptor("SP0027", "Precondition", "Violated", "Contracts", DiagnosticSeverity.Warning, true);
        var diagnostic = Diagnostic.Create(descriptor, callerCall.GetLocation());
        var fixes = new List<CodeAction>();
        await provider.RegisterCodeFixesAsync(
            new CodeFixContext(document, diagnostic, (action, _) => fixes.Add(action), TestContext.CurrentContext.CancellationToken)
        );

        Assert.That(fixes, Has.Count.EqualTo(1));

        var operations = await fixes[0].GetOperationsAsync(TestContext.CurrentContext.CancellationToken);
        var changed = operations.OfType<ApplyChangesOperation>().Single().ChangedSolution.GetDocument(document.Id)!;
        var updatedText = (await changed.GetTextAsync(TestContext.CurrentContext.CancellationToken)).ToString();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(updatedText, Does.Contain("Contract.Requires(text != null);"));
            Assert.That(updatedText, Does.Contain("Contract.Requires(obj is not null);"));
            Assert.That(updatedText, Does.Contain("Contract.Requires(bounded >= -5 && bounded <= 100);"));
            Assert.That(updatedText, Does.Contain("Contract.Requires(wide >= long.MinValue && wide <= 5000000000L);"));
        }

        var constFixes = new List<CodeAction>();
        await provider.RegisterCodeFixesAsync(
            new CodeFixContext(
                document,
                Diagnostic.Create(descriptor, constCall.GetLocation()),
                (action, _) => constFixes.Add(action),
                TestContext.CurrentContext.CancellationToken
            )
        );

        Assert.That(constFixes, Is.Empty);

        var classDecl = root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.ClassDeclarationSyntax>().Single();
        await provider.RegisterCodeFixesAsync(
            new CodeFixContext(
                document,
                Diagnostic.Create(descriptor, classDecl.Identifier.GetLocation()),
                (action, _) => constFixes.Add(action),
                TestContext.CurrentContext.CancellationToken
            )
        );

        Assert.That(constFixes, Is.Empty);

        var cs8Doc = CreateDocument(workspace, source, LanguageVersion.CSharp8);
        var cs8Root = (await cs8Doc.GetSyntaxRootAsync(TestContext.CurrentContext.CancellationToken))!;
        var cs8Call = cs8Root
            .DescendantNodes()
            .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax>()
            .Single(static c => c.ToString().StartsWith("Callee(text", StringComparison.Ordinal));
        var cs8Fixes = new List<CodeAction>();
        await provider.RegisterCodeFixesAsync(
            new CodeFixContext(
                cs8Doc,
                Diagnostic.Create(descriptor, cs8Call.GetLocation()),
                (action, _) => cs8Fixes.Add(action),
                TestContext.CurrentContext.CancellationToken
            )
        );

        Assert.That(cs8Fixes, Has.Count.EqualTo(1));

        var cs8Changed = (await cs8Fixes[0].GetOperationsAsync(TestContext.CurrentContext.CancellationToken))
            .OfType<ApplyChangesOperation>()
            .Single()
            .ChangedSolution.GetDocument(cs8Doc.Id)!;
        var cs8Text = (await cs8Changed.GetTextAsync(TestContext.CurrentContext.CancellationToken)).ToString();

        Assert.That(cs8Text, Does.Contain("Contract.Requires(obj != null);"));

        const string shadowedSource = """
            using SharpProof.Attributes;
            public static class Shadowed
            {
                private sealed class Contract { }
                public static int Callee([Positive] int x) => x;
                public static int Caller(int x) { return Callee(x); }
            }
            """;
        var shadowedDoc = CreateDocument(workspace, shadowedSource);
        var shadowedRoot = (await shadowedDoc.GetSyntaxRootAsync(TestContext.CurrentContext.CancellationToken))!;
        var shadowedCall = shadowedRoot
            .DescendantNodes()
            .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax>()
            .Single();
        var shadowedFixes = new List<CodeAction>();
        await provider.RegisterCodeFixesAsync(
            new CodeFixContext(
                shadowedDoc,
                Diagnostic.Create(descriptor, shadowedCall.GetLocation()),
                (action, _) => shadowedFixes.Add(action),
                TestContext.CurrentContext.CancellationToken
            )
        );

        Assert.That(shadowedFixes, Is.Empty);

        var bareProject = workspace.AddProject(
            ProjectInfo.Create(ProjectId.CreateNewId(), VersionStamp.Create(), "BareProp", "BareProp", LanguageNames.CSharp)
        );
        var bareDoc = workspace.AddDocument(bareProject.Id, "Bare.cs", SourceText.From("public class C { public void M() { M(); } }"));
        var bareRoot = (await bareDoc.GetSyntaxRootAsync(TestContext.CurrentContext.CancellationToken))!;
        var bareCall = bareRoot.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax>().Single();
        await provider.RegisterCodeFixesAsync(
            new CodeFixContext(
                bareDoc,
                Diagnostic.Create(descriptor, bareCall.GetLocation()),
                (action, _) => shadowedFixes.Add(action),
                TestContext.CurrentContext.CancellationToken
            )
        );

        Assert.That(shadowedFixes, Is.Empty);

        const string localOperandSource = """
            using System;
            public static class LocalOperand
            {
                public static int F(int count)
                {
                    var local = 1;
                    ArgumentOutOfRangeException.ThrowIfLessThan(count, local);
                    return count;
                }
            }
            """;
        var localDoc = CreateDocument(workspace, localOperandSource);
        var localRoot = (await localDoc.GetSyntaxRootAsync(TestContext.CurrentContext.CancellationToken))!;
        var localMethod = localRoot.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>().Single();
        var localActions = new List<CodeAction>();
        await new MirrorGuardAsRequiresRefactoringProvider().ComputeRefactoringsAsync(
            new CodeRefactoringContext(
                localDoc,
                localMethod.Body!.Statements[1].Span,
                localActions.Add,
                TestContext.CurrentContext.CancellationToken
            )
        );

        Assert.That(localActions, Is.Empty);
    }

    private static Document CreateDocument(
        AdhocWorkspace workspace,
        string source,
        LanguageVersion languageVersion = LanguageVersion.CSharp13
    )
    {
        var project = workspace.AddProject(
            ProjectInfo.Create(
                ProjectId.CreateNewId(),
                VersionStamp.Create(),
                "Sample",
                "Sample",
                LanguageNames.CSharp,
                compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
                parseOptions: CSharpParseOptions.Default.WithLanguageVersion(languageVersion),
                metadataReferences: TestMetadataReferences.WithSharpProof
            )
        );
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
