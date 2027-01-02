using System.Runtime.InteropServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class InterpolationAndStringStaticLoweringTests
{
    private static readonly Lazy<MetadataReference[]> Net10References = new(LoadNet10References);

    private static MetadataReference[] LoadNet10References()
    {
        var packRoot = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "packs", "Microsoft.NETCore.App.Ref")
            : DotnetRoot.Path + "/packs/Microsoft.NETCore.App.Ref";
        var directory = Directory
            .GetDirectories(packRoot, "10.*")
            .Order(StringComparer.Ordinal)
            .Last();
        return
        [
            .. Directory
                .GetFiles(Path.Combine(directory, "ref", "net10.0"), "*.dll")
                .Select(static path => MetadataReference.CreateFromFile(path)),
        ];
    }

    [TestCase("string.Join(\",\", a, b)", 3, ArgumentKind.ParamCollection)]
    [TestCase("string.Join(',', a, b)", 3, ArgumentKind.ParamCollection)]
    [TestCase("string.Join(\",\", a, b, c)", 4, ArgumentKind.ParamCollection)]
    [TestCase("string.Join(\",\", x, y)", 3, ArgumentKind.ParamCollection)]
    [TestCase("string.Join(',', x, y)", 3, ArgumentKind.ParamCollection)]
    [TestCase("string.Join(\",\", g, x)", 3, ArgumentKind.ParamCollection)]
    [TestCase("string.Join(\",\", [a, b])", 3, ArgumentKind.Explicit)]
    [TestCase("string.Format(\"{0}\", [])", 1, ArgumentKind.Explicit)]
    [TestCase("string.Join(value: [a, b], separator: \",\")", 3, ArgumentKind.Explicit)]
    [TestCase("string.Join(separator: \",\", a, b)", 3, ArgumentKind.ParamCollection)]
    [TestCase("string.Concat(a, b, c, d, a)", 5, ArgumentKind.ParamCollection)]
    [TestCase("string.Concat(x, y, g, a, b)", 5, ArgumentKind.ParamCollection)]
    [TestCase("string.Concat([a, b])", 2, ArgumentKind.Explicit)]
    [TestCase("string.Format(\"{0}{1}{2}{3}\", x, y, g, a)", 5, ArgumentKind.ParamCollection)]
    [TestCase("string.Format(System.Globalization.CultureInfo.InvariantCulture, \"{0}{1}{2}{3}\", x, y, g, a)", 6, ArgumentKind.ParamCollection)]
    [TestCase("string.Format(null, format, x, y, g, a)", 6, ArgumentKind.ParamCollection)]
    [TestCase("string.Format(\"{0}{1}\", [x, y])", 3, ArgumentKind.Explicit)]
    [TestCase("string.Format(\"{0}\")", 1, ArgumentKind.ParamCollection)]
    public async Task StaticStringSpanCollectionCallsLowerAgainstNet10(string expression, int callArguments, ArgumentKind expectedKind)
    {
        ArgumentNullException.ThrowIfNull(expression);

        var (invocation, compilation, lowered, factory) = await LowerNet10Async(expression);
        var expanded = CSharpOperationSemantics.ExpandedStringStaticSpanArgument(invocation, compilation);

        Assert.That(expanded, Is.Not.Null);
        Assert.That(expanded!.Value.Argument.ArgumentKind, Is.EqualTo(expectedKind));
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var calls = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().ToArray();
        var stringCall = calls.Last();
        Assert.That(stringCall.Arguments.Length, Is.EqualTo(callArguments));
        Assert.That(IrOpaqueCallSite.Effects(factory, stringCall.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
    }

    [TestCase("string.Join(\",\", System.ReadOnlySpan<string>.Empty)")]
    [TestCase("string.Join(\",\", new[] { a, b })")]
    [TestCase("string.Join(\",\", [.. arr, a])")]
    [TestCase("string.Concat(a, b)")]
    [TestCase("string.Intern(a)")]
    public async Task NonSpanCollectionOverloadsStayOutsideTheExpandedStaticRule(string expression)
    {
        ArgumentNullException.ThrowIfNull(expression);

        var (invocation, compilation, _, _) = await LowerNet10Async(expression);

        Assert.That(CSharpOperationSemantics.ExpandedStringStaticSpanArgument(invocation, compilation), Is.Null);
    }

    [TestCase("string.Join(((string)((dynamic)a).GetSep(ref a)), a, b)")]
    [TestCase("string.Join(\",\", a, (string)((dynamic)a).GetItem(ref a))")]
    public async Task StaticStringSpanCollectionCallsPreserveReferenceArgumentEffects(string expression)
    {
        ArgumentNullException.ThrowIfNull(expression);

        var (invocation, compilation, lowered, factory) = await LowerNet10Async(expression);

        Assert.That(CSharpOperationSemantics.ExpandedStringStaticSpanArgument(invocation, compilation), Is.Not.Null);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var calls = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().ToArray();
        Assert.That(calls.Take(2).Select(call => factory.GetString(factory.GetMemberInfo(call.Member).Name)),
            Is.EqualTo(new[] { "opaque-call:dynamic-dispatch", "opaque-call:dynamic-conversion" }));
        Assert.That(calls.Last().Arguments, Has.Length.EqualTo(3));
    }

    [Test]
    public async Task StaticStringSpanCollectionCallsRequireOpaqueCalls()
    {
        var (_, _, lowered, _) = await LowerNet10Async("string.Join(\",\", a, b)", opaqueCalls: false);

        Assert.That(lowered.IsExact, Is.False);
    }

    [TestCase("""string Target(string a, string b, bool f) => $"{a}:{(f ? a : b)}:{a + b}";""", 1)]
    [TestCase("""string Target(string a, string b, bool f) => $"{a}:{(f ? a : b)}:{$"{a}{b}"}";""", 1)]
    [TestCase("""string Target(string a, string b, string c, bool f) => $"{a}:{b}:{(f ? a : b) + c}";""", 2)]
    [TestCase("""string Target(string a, string b, bool f) => $"{a}:{(f ? a : b)}:{(string)(a + b)}";""", 1)]
    [TestCase("""string Target(string a, string b, bool f) => $"prefix {a} " + $"middle {b} {(f ? a : b)} end {a}";""", 2)]
    [TestCase("""string Target(string a, string b, bool f) => (a + b) + $"middle {b} {(f ? a : b)} end {a}";""", 1)]
    [TestCase("""string Target(string a, string b, bool f) => a + ($"b {b} " + $"c {a} {(f ? a : b)} d {b}");""", 2)]
    [TestCase("""string Target(string a, string b, bool f) => a + $"{a}:{(f ? a : b)}:{b}";""", 1)]
    [TestCase("""string Target(string a, string b, bool f, bool g) => (a + b) + $"{b}:{(f ? a : b)}:{(g ? b : a)}";""", 3)]
    [TestCase("""string Target(string a, string b, bool f) => $"a {a} b " + $"c {b} d " + $"e {a} {(f ? a : b)} f {b}";""", 2)]
    [TestCase("""string Target(string a, string b, bool f) => $"a {a} b {b} c " + $"d {a} {(f ? a : b)} e " + $"f {b} g";""", 2)]
    [TestCase("""string Target(string a, string b, bool f) => $"prefix {a} {(f ? a : b)} mid {b} " + $"end {a}";""", 1)]
    [TestCase("""string Target(string a, string b, bool f) => $"{a}:{(f ? a : b)}:{b}" + "!";""", 1)]
    [TestCase("""string Target(string a, string b, bool f, bool g) => $"{a}:{(f ? a : b)}:{b}" + (g ? a : b);""", 1)]
    [TestCase("""string Target(string a, string b, bool g) => $"a {a} b {b} c" + (g ? a : b);""", 0)]
    [TestCase("""string Target(string s, string a, string b, bool f) { s += $"{a}:{(f ? a : b)}:{b}"; return s; }""", 1)]
    [TestCase("""string Target(string s, string a, string b, string c, bool f) { s += $"prefix {a} " + $"middle {b} {(f ? a : b)} end {c}"; return s; }""", 2)]
    [TestCase("""string Target(string s, string a, string b, bool f) { s += $"a {a} b " + $"c {b} d " + $"e {a} {(f ? a : b)} f {b}"; return s; }""", 2)]
    [TestCase("""string Target(Box box, string a, string b, string c, bool f) { box.Text += $"prefix {a} " + $"middle {b} {(f ? a : b)} end {c}"; return box.Text; }""", 2)]
    [TestCase("""string Target(string s, string a, string b, string c, bool f) { s += a + ($"b {b} " + $"c {a} {(f ? a : c)} d {b}"); return s; }""", 2)]
    [TestCase("""string Target(Box box, string a, string b) { box.Text += $"{a}:{b}:{a}"; return box.Text; }""", 0)]
    public void SplicedAndJoinedBranchingInterpolationsLowerWithExactPrefixChecks(string member, int expectedPrefixes)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, "public sealed class Box { public string Text = \"\"; }");
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var prefixes = lowered.Program.Blocks.Count(block =>
            block.Name is { } name && subject.Factory.GetString(name) == "interpolation:prefix"
        );
        Assert.That(prefixes, Is.EqualTo(expectedPrefixes));
    }

    [TestCase("string Target(System.Span<char> s) => $\"{s}\";")]
    [TestCase("string Target(System.Span<char> s, bool f) => $\"{s}:{(f ? 1 : 2)}\";")]
    [TestCase("string Target(System.Span<char> s) => $\"{s,4}\";")]
    public void MutableCharSpanHolesLowerExactly(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [Test]
    public void NestedBranchingInterpolationKeepsItsRefusal()
    {
        using var subject = TypedProgramSubject.Create(
            """string Target(string a, string b, bool f) => $"{$"{a}:{(f ? a : b)}:{b}"}:{b}";"""
        );
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.Classification.Abstention, Is.EqualTo(FrontendAbstention.UnsupportedControlFlow));
    }

    [Test]
    public void CompoundAppendPropagatesUnlowerableHandlerInterpolation()
    {
        using var subject = TypedProgramSubject.Create(
            """string Target(string s, string a, string b, bool f) { s += $"{a}:{(f ? a : b)}:{b}"; return s; }""",
            """
            namespace System.Runtime.CompilerServices {
                [InterpolatedStringHandler]
                public ref struct DefaultInterpolatedStringHandler {
                    public DefaultInterpolatedStringHandler(int literalLength, int formattedCount) { }
                    public void AppendLiteral(string value) { }
                    public void AppendFormatted(string value) { }
                    public string ToStringAndClear() => "";
                }
            }
            """
        );
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.False);
    }

    [Test]
    public void CompoundAppendPropagatesUnlowerableJoinedHandlerInterpolation()
    {
        using var subject = TypedProgramSubject.Create(
            """string Target(string s, string a, string b, string c, bool f) { s += $"prefix {a} " + $"middle {b} {(f ? a : b)} end {c}"; return s; }""",
            """
            namespace System.Runtime.CompilerServices {
                [InterpolatedStringHandler]
                public ref struct DefaultInterpolatedStringHandler {
                    public DefaultInterpolatedStringHandler(int literalLength, int formattedCount) { }
                    public void AppendLiteral(string value) { }
                    public void AppendFormatted(string value) { }
                    public string ToStringAndClear() => "";
                }
            }
            """
        );
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.False);
    }

    [Test]
    public void CompoundAppendHandlerPrefixChecksExcludeExistingValue()
    {
        using var subject = TypedProgramSubject.Create(
            """string Target(string s, string a, string b, string c, bool f) { s += $"prefix {a} " + $"middle {b} {(f ? a : b)} end {c}"; return s; }"""
        );
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: false);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var parameter = subject.Context.Target.Parameters[0];
        var existingVariable = subject.Context.Variable(parameter);
        var blocks = lowered.Program.Blocks;
        var checks = blocks.SelectMany(static block => block.Instructions).OfType<IrBranchInstruction>()
            .Where(branch => blocks.Single(block => block.Id == branch.WhenTrue).Name is { } name &&
                subject.Factory.GetString(name) == "interpolation:prefix")
            .ToArray();
        Assert.That(checks, Has.Length.EqualTo(2));
        foreach (var check in checks)
        {
            Assert.That(IrTermAnalysis.CollectVariables(check.Condition), Does.Not.Contain(existingVariable));
        }
        Assert.That(
            blocks.Any(block => block.Name is { } name && subject.Factory.GetString(name) == "concat:beyond-maximum-length"),
            Is.True
        );
    }

    private static async Task<(
        IInvocationOperation Invocation,
        Compilation Compilation,
        FrontendProgramLoweringResult Lowered,
        IrFactory Factory
    )> LowerNet10Async(string expression, bool opaqueCalls = true)
    {
        var source =
            "public static class Subject { public static string Target(string a, string b, string c, string d, string[] arr, int x, int y, System.Guid g, System.Text.CompositeFormat format) => "
            + expression
            + "; }";
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp13), "string-static-span.cs");
        var compilation = CSharpCompilation.Create(
            "StringStaticSpanSubject",
            [tree],
            Net10References.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);
        var method = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single();
        var model = compilation.GetSemanticModel(tree);
        var invocation = (IInvocationOperation)model.GetOperation(method.ExpressionBody!.Expression)!;
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, (IMethodSymbol)model.GetDeclaredSymbol(method)!);
        var graph = ControlFlowGraph.Create(method, model)!;
        var lowered = RoslynProgramLowering.LowerCandidate(
            graph,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: opaqueCalls
        );
        return (invocation, compilation, lowered, factory);
    }
}
