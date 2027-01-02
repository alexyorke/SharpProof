using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class CapturedStorageLoweringTests
{
    [Test]
    public async Task CallbacksSharingACompletionObjectAndStringKeysForgetTheWholeFrame()
    {
        var (lowered, forgotten) = await LowerAsync(
            "var done = new System.Threading.Tasks.TaskCompletionSource<int>(); " +
            "string key = n.ToString(); string copy = key; " +
            "sink(() => { done.SetException(new System.Exception()); return 0; }); " +
            "sink(() => { done.SetResult(key.Length + name.Length); return 0; }); " +
            "System.GC.KeepAlive(name + key); return copy.Length;",
            ", string name"
        );
        Assert.That(lowered, Is.True);
        Assert.That(forgotten, Is.EquivalentTo(new[] { "done", "key", "name", "copy" }));
    }

    [TestCase("int x = n; x = 1; System.Func<int> f = () => x; x = 2; return x;")]
    [TestCase("int x = n; System.Func<int> f = () => x; System.Func<int> g = () => x + 1; return x;")]
    [TestCase("int y = n; for (int i = 0; i < 2; i++) { int x = y; System.Func<int> f = () => x; y = x; } return y;")]
    [TestCase("int x = n; { int z = x; System.Func<int> f = () => x + z; x = z; } return x;")]
    public async Task OwnerUseWithoutACallForgetsNothing(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        var (lowered, forgotten) = await LowerAsync(body);

        Assert.That(lowered, Is.True);
        Assert.That(forgotten, Is.Empty);
    }

    [TestCase("int x = n; System.Func<int> f = () => x; sink(f); return x;", "x")]
    [TestCase("int x = n; System.Func<int> f = () => x; System.Func<int> g = () => x + 1; sink(g); return x;", "x")]
    [TestCase("int y = n; for (int i = 0; i < 2; i++) { int x = y; System.Func<int> f = () => x; sink(f); y = x; } return y;", "x")]
    [TestCase("int x = n; { int z = x; System.Func<int> f = () => x + z; sink(f); x = z; } return x;", "x,z")]
    public async Task AnEscapedDelegateForgetsEveryCapturedValue(string body, string expected)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(expected);

        var (lowered, forgotten) = await LowerAsync(body);

        Assert.That(lowered, Is.True);
        Assert.That(forgotten, Is.EquivalentTo(expected.Split(',')));
    }

    [TestCase("int x = n; System.Func<int> f = () => x++; return x;", "")]
    [TestCase(
        "int x = n; System.Func<System.Threading.Tasks.Task<int>> f = async () => { await System.Threading.Tasks.Task.Yield(); return x++; }; return x;", ""
    )]
    [TestCase("int x = n; System.Func<int> f = () => x++; sink(f); return x;", "x")]
    [TestCase("int x = n; System.Func<int> f = () => x = 1; sink(f); return x;", "x")]
    [TestCase("int x = n; System.Func<int> f = () => x += 2; sink(f); return x;", "x")]
    [TestCase("int x = n; int y = 0; System.Func<int> f = () => { (x, (y, _)) = (1, (2, 3)); return y; }; sink(f); return x;", "x,y")]
    [TestCase("int x = n; System.Func<int> f = () => { int.TryParse(\"1\", out x); return 0; }; sink(f); return x;", "x")]
    [TestCase("System.Func<int> f = () => --n; sink(f); return n;", "n")]
    [TestCase("int x = n; int[] a = { 1 }; System.Func<int> f = () => x++ + a[0]; return x;", "")]
    public async Task ALambdaMayWriteACapturedScalar(string body, string expected)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(expected);

        var (lowered, forgotten) = await LowerAsync(body);

        Assert.That(lowered, Is.True);
        Assert.That(forgotten, Is.EquivalentTo(expected.Split(',', StringSplitOptions.RemoveEmptyEntries)));
    }

    [TestCase("() => text = \"changed\"")]
    [TestCase("(System.Action)(() => text = \"changed\")")]
    [TestCase("new System.Action(() => text = \"changed\")")]
    public async Task ADelegateLocalAllowsAReadBeforeItsFirstUse(string initializer)
    {
        var (lowered, forgotten) = await LowerAsync(
            "string text = \"ready\"; System.Action change = " + initializer
                + "; int length = text.Length; change(); return length;"
        );
        Assert.That(lowered, Is.True);
        Assert.That(forgotten, Is.EquivalentTo(new[] { "text" }));
    }

    [TestCase("change(); return text.Length;")]
    [TestCase("var copy = change; int length = text.Length; copy(); return length;")]
    [TestCase("int length = 0; for (int i = 0; i < 2; i++) { length = text.Length; change(); } return length;")]
    [TestCase("System.Action show = () => System.GC.KeepAlive(text); show(); int length = text.Length; change(); return length;")]
    public async Task ADelegateLocalDoesNotHideAnEarlierExposure(string body)
    {
        var (lowered, _) = await LowerAsync("string text = \"ready\"; System.Action change = () => text = \"changed\"; " + body);
        Assert.That(lowered, Is.False);
    }

    [TestCase("int x = n; System.Func<int> f = () => x; System.Action g = () => { void Bump() { x++; } Bump(); }; return x;")]
    [TestCase("int x = n; var f = ref int (ref int r) => { x++; return ref r; }; return x;")]
    [TestCase("int x = n; System.Func<int> f = () => { ref int r = ref x; return r; }; return x;")]
    [TestCase("int x = n; object d = 1; System.Action f = () => ((dynamic)d).Bump(ref x); return x;")]
    public void UnusedDelegatesLeaveTheirCapturedScalarsAlone(string body)
    {
        using var subject = TypedProgramSubject.Create("int Target(int n) { " + body + " }", optimization: OptimizationLevel.Debug);
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var calls = lowered.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrCallInstruction>();
        Assert.That(calls.All(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.Allocates), Is.True);
        var entry = subject.Context.Parameters.Single().Entry;
        var inputs = System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.Add(entry, subject.Value(entry, 5));
        var replay = new IrProgramInterpreter(subject.Factory).Execute(
            lowered.Program, inputs, 1000, new IrProgramReplayOptions(static _ => null), TestContext.CurrentContext.CancellationToken);
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), replay.Unsupported?.Detail);
        Assert.That(replay.ConsumedApproximation, Is.False);
        Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger(5)));
        Assert.That(subject.Invoke([5]), Is.EqualTo(5));
    }

    [Test]
    public async Task AnUnusedDelegateKeepsItsCapturedTupleUnexposed()
    {
        const string body = "var p = (n, n); System.Func<int> f = () => p.Item1++; return p.Item2;";
        var (lowered, forgotten) = await LowerAsync(body);
        Assert.That(lowered, Is.True);
        Assert.That(forgotten, Is.Empty);
        using var subject = TypedProgramSubject.Create("int Target(int n) { " + body + " }", optimization: OptimizationLevel.Debug);
        Assert.That(subject.Invoke([5]), Is.EqualTo(5));
    }

    [TestCase("int x = n; void Bump() { x++; } System.Func<int> f = () => x; Bump(); return x;")]
    [TestCase("int x = n; System.Func<int> f = () => x; System.Action g = () => { void Bump() { x++; } Bump(); }; g(); return x;")]
    [TestCase("int x = n; var f = ref int (ref int r) => { x++; return ref r; }; int arg = 0; f(ref arg); return x;")]
    [TestCase("int x = n; System.Func<int> f = () => { ref int r = ref x; return r; }; f(); return x;")]
    [TestCase("int x = n; object d = 1; System.Action f = () => ((dynamic)d).Bump(ref x); f(); return x;")]
    public async Task OtherWritesAreRefused(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        Assert.That((await LowerAsync(body)).Lowered, Is.False);
    }

    [TestCase("var a = new int[1]; System.Func<int> f = () => a[0]; sink(f); return a.Length;", "a")]
    [TestCase("var a = new int[1]; int Read() => a[0]; sink(Read); return a.Length;", "a")]
    [TestCase("var a = new int[1]; int Read() => a[0] + n; sink(Read); return a.Length + n;", "a,n")]
    [TestCase("var a = new int[1]; int Read() => a[0]; if (n > 0) sink(Read); else return Read(); return a.Length;", "a")]
    [TestCase("object o = n; System.Func<int> f = () => o.GetHashCode(); sink(f); return o.GetHashCode();", "o")]
    [TestCase("int x = n; object o = n; System.Func<int> f = () => x++ + o.GetHashCode(); sink(f); return x + o.GetHashCode();", "o,x")]
    [TestCase(
        "System.Threading.CancellationToken t = default; System.Func<int> f = () => t.GetHashCode(); sink(f); return t.GetHashCode();",
        "t"
    )]
    [TestCase("var o = new object(); for (var i = 0; i < 2; i++) { sink(() => o.GetHashCode()); } return o.GetHashCode();", "o")]
    [TestCase("int? x = n; System.Func<int> f = () => x ?? 0; sink(f); return x ?? 0;", "x")]
    [TestCase("System.DateTime? d = default; System.Func<int> f = () => d.HasValue ? 1 : 0; sink(f); return d.HasValue ? 1 : 0;", "d")]
    [TestCase(
        "var o = new object(); System.Func<int> f = () => { int local = 0; void Inner() { local++; } Inner(); return o.GetHashCode() + local; }; sink(f); return o.GetHashCode();",
        "o"
    )]
    [TestCase(
        "var o = new object(); var s = n.ToString(); System.Func<int> f = () => o.GetHashCode() + s.Length; sink(f); return o.GetHashCode();",
        "o,s"
    )]
    [TestCase("int x = n; string s = n.ToString(); System.Func<int> f = () => x++ + s.Length; sink(f); return x + s.Length;", "s,x")]
    [TestCase("var s = n.ToString(); System.Func<int> f = () => s.Length; sink(f); return s.Length;", "s")]
    [TestCase(
        "for (string label = n.ToString(); label != null;) { string copy = label; sink(() => label.Length); return copy == null ? 0 : copy.Length; } return 0;",
        "label,copy"
    )]
    [TestCase("var s = n.ToString(); int Read() => s.Length; sink(Read); return s.Length;", "s")]
    [TestCase("var s = n.ToString(); System.Func<int> f = () => s.Length; sink(f); if (s.Length > 0) { return 1; } else { return 0; }", "s")]
    [TestCase("var s = n.ToString(); for (var i = 0; i < 2; i++) { if (s.Length > 0) { sink(() => s.Length); } } return 0;", "s")]
    [TestCase("var a = new int[1]; System.Func<int> f = () => { a = null; return 0; }; sink(f); return a.Length;", "a")]
    [TestCase("ulong? start = null; sink(() => { start ??= 7UL; return 0; }); return start.HasValue ? 1 : 0;", "start")]
    [TestCase("object result = null; sink(() => { result ??= new object(); return 0; }); return result == null ? 0 : 1;", "result")]
    [TestCase("object o = n; int One() => 1; System.Func<int> f = () => o.GetHashCode(); sink(f); return o.GetHashCode() + One();", "o")]
    [TestCase("object o = n; int Local(int y) => o == null ? y : 0; System.Func<int, int> f = Local; sink(() => f(1)); return o.GetHashCode();", "o,f")]
    [TestCase("var a = new int[1]; int Read() { a = null; return 0; } sink(Read); return a.Length;", "a")]
    public async Task AnEscapedDelegateForgetsCapturedReferences(string body, string expected)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(expected);

        var (lowered, forgotten) = await LowerAsync(body);

        Assert.That(lowered, Is.True);
        Assert.That(forgotten, Is.EquivalentTo(expected.Split(',')));
    }

    [TestCase("Counter c = default; System.Func<int> f = () => c.Value++; return c.Value;", "")]
    [TestCase(
        "Counter c = default; System.Func<System.Threading.Tasks.Task<int>> f = async () => { await System.Threading.Tasks.Task.Yield(); return c.Value++; }; return c.Value;", ""
    )]
    [TestCase("Counter c = default; sink(() => c.Value++); return c.Value;", "c")]
    [TestCase("Counter c = default; sink(() => c.Count += n); return c.Count;", "c,n")]
    [TestCase("Counter c = default; sink(() => { c = default; return 0; }); return c.Value;", "c")]
    [TestCase("Counter c = default; var copy = c; sink(() => c.Value = 1); return copy.Value + c.Value;", "c")]
    [TestCase("Counter c = default; sink(() => c.Value); return c.Value;", "c")]
    [TestCase("Counter c = default; sink(() => c.Bump()); return c.Value;", "c")]
    [TestCase("Pair p = default; sink(() => ++p.Inner.Value); return p.Inner.Value;", "p")]
    [TestCase("var p = (n, n); System.Func<int> f = () => p.Item1; sink(f); return p.Item2;", "p")]
    [TestCase("var p = (n, n); System.Func<int> f = () => p.Item1++; sink(f); return p.Item2;", "p")]
    public async Task CapturedStructCellsAreForgottenAtCallbackBoundaries(string body, string expected)
    {
        var (lowered, forgotten) = await LowerAsync(body);
        Assert.That(lowered, Is.True);
        Assert.That(forgotten, Is.EquivalentTo(expected.Split(',', StringSplitOptions.RemoveEmptyEntries)));
    }

    [TestCase("var a = new int[1]; int Read() => a[0]; sink(Read); System.Array.Resize(ref a, 2); return a.Length;")]
    [TestCase("var a = new int[1]; System.Func<int> f = () => a[0]; sink(f); System.Array.Resize(ref a, 2); return a.Length;")]
    [TestCase("object o = n; int Bump() { o = null; return 1; } System.Func<int> f = () => o.GetHashCode(); sink(f); return o.GetHashCode() + Bump();")]
    [TestCase("Counter c = default; sink(() => { ref int r = ref c.Value; return ++r; }); return c.Value;")]
    [TestCase("Counter c = default; sink(() => { int.TryParse(\"1\", out c.Value); return 0; }); return c.Value;")]
    [TestCase("Counter c = default; sink(() => c.Value++); int.TryParse(\"1\", out c.Value); return c.Value;")]
    [TestCase("Counter c = default; sink(() => c.Value++); ref int r = ref c.Value; return r;")]
    [TestCase("string s = n.ToString(); System.Func<int> f = () => s.Length; sink(f); s = \"changed\"; return s.Length;")]
    [TestCase("for (string label = n.ToString(); label != null; label = null) { sink(() => label.Length); if (label.Length == 0) return 0; } return 1;")]
    [TestCase("string s = n.ToString(); System.Func<int> f = () => (s = \"changed\").Length; sink(f); return s.Length;")]
    public async Task OtherReferenceCapturesReadAfterExposureAreRefused(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        Assert.That((await LowerAsync(body)).Lowered, Is.False);
    }

    [TestCase("var a = new int[1]; System.Func<int> f = () => a[0]; sink(f); return a.Length;", ", ref int r", "a")]
    [TestCase("var a = new int[1]; System.Func<int> f = () => a[0]; sink(f); r = 1; return a.Length;", ", ref int r", "a")]
    [TestCase("var a = new int[1]; System.Func<int> f = () => a[0]; sink(f); r = a.Length; return 0;", ", out int r", "a")]
    [TestCase("var a = new int[1]; System.Func<int> f = () => a[0]; sink(f); return a.Length + r;", ", in int r", "a")]
    public async Task AnOwnerWithAByReferenceParameterForgetsCapturedReferences(string body, string parameters, string expected)
    {
        ArgumentNullException.ThrowIfNull(expected);

        var (lowered, forgotten) = await LowerAsync(body, parameters);

        Assert.That(lowered, Is.True);
        Assert.That(forgotten, Does.Contain(expected));
    }

    [TestCase("var s = n.ToString(); var before = s.Length; System.Func<int> f = () => s.Length; sink(f); r = before; return 0;", ", out int r", "")]
    [TestCase("var s = n.ToString(); System.Func<int> f = () => s.Length; sink(f); r = s.Length; return 0;", ", out int r", "s")]
    [TestCase("var s = n.ToString(); System.Func<int> f = () => s.Length; sink(f); alias = \"other\"; return s.Length;", ", ref string alias", "s,alias")]
    [TestCase("var s = n.ToString(); System.Func<int> f = () => s.Length; sink(f); return s.Length + r;", ", in int r", "s")]
    public async Task AnOwnerWithAByReferenceParameterForgetsCapturedStrings(string body, string parameters, string expected)
    {
        ArgumentNullException.ThrowIfNull(expected);

        var (lowered, forgotten) = await LowerAsync(body, parameters);

        Assert.That(lowered, Is.True);
        if (expected.Length != 0)
        {
            Assert.That(forgotten, Is.SupersetOf(expected.Split(',')));
        }
    }

    [TestCase("public static int P { get { var a = new int[1]; System.Func<int> f = () => a[0]; Keep(f); return a.Length; } }")]
    [TestCase("public static int this[int[] a] => Keep(() => a[0]) + a.Length;")]
    [TestCase("public static int P { get { string s = 1.ToString(); System.Func<int> f = () => s.Length; Keep(f); return s.Length; } }")]
    [TestCase("public static int this[string s] => Keep(() => s.Length) + s.Length;")]
    public async Task AnAccessorForgetsCapturedReferences(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(
            "public sealed class C { static int Keep(System.Func<int> f) => 0; "
                + member.Replace("public static int this", "public int this", StringComparison.Ordinal)
                + " }",
            new CSharpParseOptions(LanguageVersion.CSharp12),
            cancellationToken: token
        );
        var compilation = CSharpCompilation.Create(
            "CapturedStorage",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var model = compilation.GetSemanticModel(tree);
        SyntaxNode body = (await tree.GetRootAsync(token)).DescendantNodes().OfType<AccessorDeclarationSyntax>().SingleOrDefault()
            is { } accessor
            ? accessor
            : (await tree.GetRootAsync(token)).DescendantNodes().OfType<ArrowExpressionClauseSyntax>().Last();
        var owner = (IMethodSymbol)(
            body is AccessorDeclarationSyntax declared
                ? model.GetDeclaredSymbol(declared, token)!
                : ((IPropertySymbol)model.GetDeclaredSymbol(body.Parent!, token)!).GetMethod!
        );
        var context = new TotalLoweringContext(new IrFactory(), owner) { Compilation = compilation };
        context.ModelReceiver();
        var lowered = RoslynProgramLowering.LowerCandidate(
            ControlFlowGraph.Create(body, model, token)!,
            context,
            static _ => true,
            null,
            token,
            opaqueCalls: true
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [Test]
    public async Task AnExpressionTreeOverAStringCanBeCreatedBeforeAnotherRead()
    {
        var (lowered, _) = await LowerAsync(
            "var s = n.ToString(); System.Linq.Expressions.Expression<System.Func<int>> e = () => s.Length; return s.Length;"
        );

        Assert.That(lowered, Is.True);
    }

    [TestCase(
        "using var stream = new System.IO.MemoryStream(); var s = n.ToString(); System.Func<int> f = () => s.Length; sink(f); return 0;"
    )]
    [TestCase(
        "using (var stream = new System.IO.MemoryStream()) { var s = n.ToString(); System.Func<int> f = () => s.Length; sink(f); } return 0;"
    )]
    [TestCase("using (new System.IO.MemoryStream()) { var s = n.ToString(); System.Func<int> f = () => s.Length; sink(f); } return 0;")]
    [TestCase("var s = n.ToString(); sink(() => 1); var before = s.Length; sink(() => s.Length); return before;")]
    [TestCase("for (var i = 0; i < 2; i++) { var s = n.ToString(); sink(() => s.Length); } return 0;")]
    [TestCase(
        "int x = n; int before = x; System.Func<System.Threading.Tasks.Task<int>> f = async () => { await System.Threading.Tasks.Task.Yield(); return x++; }; System.GC.KeepAlive(f); return before;"
    )]
    [TestCase("object o = null; System.Func<int> f = () => { o = new object(); return 0; }; sink(f); return 0;")]
    [TestCase(
        "System.DateTimeOffset t = default; System.Func<int> f = () => { t = System.DateTimeOffset.UtcNow; return 0; }; sink(f); return 0;"
    )]
    [TestCase(
        "int x = 0; object o = new object(); System.Func<System.Threading.Tasks.Task> f = async () => { using var m = new System.IO.MemoryStream(); await System.Threading.Tasks.Task.Yield(); x++; System.GC.KeepAlive(o); }; System.GC.KeepAlive(f); return o.GetHashCode();"
    )]
    [TestCase(
        "System.Func<System.Threading.Tasks.Task<int>> f = static async () => { int local = 0; async System.Threading.Tasks.Task Bump() { await System.Threading.Tasks.Task.Yield(); local++; } await Bump(); return local; }; System.GC.KeepAlive(f); return 0;"
    )]
    [TestCase(
        "int x = 0; for (var i = 0; i < 2; i++) { if (x > 0) { System.GC.KeepAlive((System.Func<System.Threading.Tasks.Task>)(async () => { await System.Threading.Tasks.Task.Yield(); x++; })); } } return 0;"
    )]
    public async Task UnreadLambdaWritesAndNonExposingConstructsLower(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        Assert.That((await LowerAsync(body)).Lowered, Is.True);
    }

    [TestCase("ulong?", "start")]
    [TestCase("double?", "start / (double)timescale")]
    public void AStoredCallbackCanInitializeACapturedNullableWhenParsing(string resultType, string result)
    {
        using var subject = TypedProgramSubject.Create(
            resultType + " Target(byte[] data, uint timescale) { if (timescale == 0) return null; ulong? start = null; "
                + "new Parser().FullBox(value => { start ??= value; }).Parse(data); return " + result + "; }",
            "public sealed class Parser { System.Action<ulong> callback; "
                + "public Parser FullBox(System.Action<ulong> action) { callback = action; return this; } "
                + "public void Parse(byte[] data) => callback(data[0]); }"
        );
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var start = subject.Context.Variables.Single(static binding => binding.Symbol.Name == "start").Variable;
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var writes = instructions.OfType<IrAssignInstruction>().Where(assign =>
            assign.Target == start && assign.Value is IrVariableTerm source &&
            subject.Factory.GetString(subject.Factory.GetVariableInfo(source.Variable).Name)
                .StartsWith("reference-alias:", StringComparison.Ordinal));
        var calls = instructions.OfType<IrCallInstruction>().Where(call =>
            (IrOpaqueCallSite.Effects(subject.Factory, call.Operation) & IrOpaqueCallEffects.Writes) != 0);
        Assert.That(calls, Is.Not.Empty);
        Assert.That(writes.Select(static write => write.Operation), Is.SupersetOf(calls.Select(static call => call.Operation)));
    }

    [TestCase(
        "var i = keys.FindIndex(other => value.CompareTo(other) == 0); if (i >= 0) return i; "
            + "i = keys.FindLastIndex(other => value.CompareTo(other) > 0); return keys.IndexOf(value, i + 1);"
    )]
    [TestCase(
        "var i = keys.FindLastIndex(delegate(T other) { return value.CompareTo(other) > 0; }); "
            + "keys.Insert(i + 1, value); return i;"
    )]
    public void AConstrainedReceiverIsForgottenAtCallbackBoundaries(string body)
    {
        using var subject = TypedProgramSubject.Create(
            "int Target<T>(T value, System.Collections.Generic.List<T> keys) where T : System.IComparable<T> { " + body + " }"
        );
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var current = subject.Context.Parameters[0].Current;
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var calls = instructions.OfType<IrCallInstruction>().Where(call =>
            subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name).Contains("Find", StringComparison.Ordinal));
        var writes = instructions.OfType<IrAssignInstruction>()
            .Where(assign => assign.Target == current && assign.Value is IrVariableTerm source
                && subject.Factory.GetString(subject.Factory.GetVariableInfo(source.Variable).Name)
                    .StartsWith("reference-alias:", StringComparison.Ordinal));
        Assert.That(calls, Is.Not.Empty);
        Assert.That(writes.Select(static assign => assign.Operation), Is.SupersetOf(calls.Select(static call => call.Operation)));
    }

    [TestCase("source.Process(1); return last == null ? 0 : 1;")]
    [TestCase("try { source.Process(1); } catch { return last == null ? 0 : 1; } return 0;")]
    public void AStoredCallbackCanPassDistinctCapturedCellsByReference(string body)
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(Source source) { System.Collections.Generic.Dictionary<ulong, long> last = null; ulong key = 0; "
                + "source.Register(value => { if (value != key) Update(value, ref last, ref key); }); "
                + body + " } "
                + "static void Update(ulong value, ref System.Collections.Generic.Dictionary<ulong, long> cache, ref ulong previous) "
                + "{ cache = new System.Collections.Generic.Dictionary<ulong, long>(); previous = value; }",
            "public sealed class Source { System.Action<ulong> callback; "
                + "public void Register(System.Action<ulong> f) => callback = f; public void Process(ulong value) => callback(value); }"
        );
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var calls = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>()
            .Where(call => (IrOpaqueCallSite.Effects(subject.Factory, call.Operation) & IrOpaqueCallEffects.Writes) != 0).ToArray();
        Assert.That(calls, Is.Not.Empty);
        var targets = subject.Context.Variables.Where(binding => binding.Symbol.Name is "last" or "key")
            .Select(static binding => binding.Variable).ToArray();
        Assert.That(targets, Has.Length.EqualTo(2));
        var invalidations = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrAssignInstruction>()
            .Where(assign => assign.Value is IrVariableTerm source &&
                subject.Factory.GetString(subject.Factory.GetVariableInfo(source.Variable).Name)
                    .StartsWith("reference-alias:", StringComparison.Ordinal)).ToArray();
        foreach (var call in calls)
        {
            Assert.That(invalidations.Where(assign => assign.Operation == call.Operation).Select(static assign => assign.Target),
                Is.SupersetOf(targets));
        }
    }

    [TestCase("Update(ref first, ref first)")]
    [TestCase("Update(ref first, ref values[0])")]
    public void ACallbackCannotPassAmbiguousReferencesToASourceHelper(string invocation)
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(System.Action<System.Action> register, object[] values) { object first = null; "
                + "register(() => " + invocation + "); return first == null ? 0 : 1; } "
                + "static void Update(ref object left, ref object right) { left = right; }"
        );
        Assert.That(subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true).IsExact, Is.False);
    }

    [Test]
    public async Task CoalescingCapturedTypeParameterInExpressionTreeLowers()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(
            "public static class C { public static System.Linq.Expressions.Expression<System.Func<T, T>> Target<T>(T def) => v => v ?? def; }",
            new CSharpParseOptions(LanguageVersion.CSharp12),
            cancellationToken: token
        );
        var compilation = CSharpCompilation.Create(
            "CoalesceCapture",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var method = (await tree.GetRootAsync(token)).DescendantNodes().OfType<MethodDeclarationSyntax>().Single();
        var model = compilation.GetSemanticModel(tree);
        var context = new TotalLoweringContext(new IrFactory(), (IMethodSymbol)model.GetDeclaredSymbol(method, token)!)
        {
            Compilation = compilation,
        };
        var lowered = RoslynProgramLowering.LowerCandidate(
            ControlFlowGraph.Create(method, model, token)!,
            context,
            static _ => true,
            null,
            token,
            opaqueCalls: true
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    private static async Task<(bool Lowered, string[] Forgotten)> LowerAsync(string body, string parameters = "")
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(
            "public struct Counter { public int Value; public int Count { get; set; } public int Bump() => ++Value; } "
                + "public struct Pair { public Counter Inner; } "
                + "public static class C { public static int Target(int n, System.Action<System.Func<int>> sink"
                + parameters
                + ") { "
                + body
                + " } }",
            new CSharpParseOptions(LanguageVersion.CSharp12),
            cancellationToken: token
        );
        var compilation = CSharpCompilation.Create(
            "CapturedStorage",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var method = (await tree.GetRootAsync(token))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(static item => item.Identifier.ValueText == "Target");
        var model = compilation.GetSemanticModel(tree);
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, (IMethodSymbol)model.GetDeclaredSymbol(method, token)!)
        {
            Compilation = compilation,
            AdmitsOutParameters = true,
            AdmitsReferenceParameters = true,
        };
        var lowered = RoslynProgramLowering.LowerCandidate(
            ControlFlowGraph.Create(method, model, token)!,
            context,
            static _ => true,
            null,
            token,
            opaqueCalls: true
        );
        if (!lowered.Classification.IsExact)
        {
            return (false, []);
        }
        var names = context.Variables.ToDictionary(static binding => binding.Variable, static binding => binding.Symbol.Name);
        var forgotten = lowered
            .Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrAssignInstruction>()
            .Where(assign =>
                assign.Value is IrVariableTerm { Variable: var source }
                && factory.GetString(factory.GetVariableInfo(source).Name).StartsWith("reference-alias:", StringComparison.Ordinal)
            )
            .Select(assign => names[assign.Target])
            .Distinct()
            .ToArray();
        return (true, forgotten);
    }

    [TestCase("sink(() => cell.TryGet(out var v) ? v : 0); return cell.Count;", "cell")]
    [TestCase("int k = 3; sink(() => cell.Compare(in k)); return cell.Count;", "cell")]
    [TestCase("int value = 0; sink(() => cell.TryGet(out value) ? 1 : 0); return value + cell.Count;", "cell,value")]
    [TestCase("sink(() => cell.GetHashCode()); return cell.GetHashCode();", "cell")]
    [TestCase("int Read() => cell.TryGet(out var v) ? v : 0; System.Func<int> f = Read; sink(f); return cell.Count;", "cell")]
    [TestCase("sink(() => { System.Span<int> buf = stackalloc int[1]; cell.WriteTo(buf); return buf[0]; }); return cell.Count;", "cell")]
    public void UnifiedReceiverWriteRuleUnlocksSafeConstrainedCallsAndForgetsTheCell(string body, string expectedForgotten)
    {
        using var subject = TypedProgramSubject.Create(
            "int Target<T>(T cell, System.Action<System.Func<int>> sink) where T : IProbe { " + body + " }",
            "public interface IProbe { int Count { get; } bool TryGet(out int value); int Compare(in int key); "
                + "void WriteTo(System.Span<int> dst); bool TryText(out string text); "
                + "int TakeManaged(ref Managed m); int TakeSelf<U>(ref U self); "
                + "ref int GetRef(); System.Span<int> AsSpan(); ref int RefTick { get; } } "
                + "public struct Managed { public int Value; public string Text; }"
        );
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var calls = instructions.OfType<IrCallInstruction>()
            .Where(call => (IrOpaqueCallSite.Effects(subject.Factory, call.Operation) & IrOpaqueCallEffects.Writes) != 0)
            .ToArray();
        Assert.That(calls, Is.Not.Empty);
        var targets = expectedForgotten.Split(',')
            .Select(name => subject.Context.Parameters.Where(binding => binding.Parameter.Name == name)
                .Select(static binding => binding.Current)
                .Concat(subject.Context.Variables.Where(binding => binding.Symbol.Name == name)
                    .Select(static binding => binding.Variable))
                .First())
            .ToArray();
        foreach (var call in calls)
        {
            var forgotten = instructions.OfType<IrAssignInstruction>()
                .Where(assign => assign.Operation == call.Operation && assign.Value is IrVariableTerm source &&
                    subject.Factory.GetString(subject.Factory.GetVariableInfo(source.Variable).Name)
                        .StartsWith("reference-alias:", StringComparison.Ordinal))
                .Select(static assign => assign.Target);
            Assert.That(forgotten, Is.SupersetOf(targets));
        }
    }

    [TestCase("sink(() => ++cell.GetRef()); return cell.Count;", "ref-returning method")]
    [TestCase("sink(() => cell.AsSpan()[0]); return cell.Count;", "ref-like-returning method")]
    [TestCase("sink(() => ++cell.RefTick); return cell.Count;", "ref-returning getter")]
    [TestCase("string s = \"a\"; sink(() => cell.TryText(out s) ? s.Length : 0); return s.Length;", "captured string out arg")]
    [TestCase("Managed m = default; sink(() => cell.TakeManaged(ref m)); return m.Value;", "captured struct ref arg")]
    [TestCase("sink(() => cell.TakeSelf(ref cell)); return cell.Count;", "self ref arg")]
    public void UnifiedReceiverWriteRuleKeepsUnsafeConstrainedCallsRefused(string body, string shape)
    {
        using var subject = TypedProgramSubject.Create(
            "int Target<T>(T cell, System.Action<System.Func<int>> sink) where T : IProbe { " + body + " }",
            "public interface IProbe { int Count { get; } bool TryGet(out int value); int Compare(in int key); "
                + "void WriteTo(System.Span<int> dst); bool TryText(out string text); "
                + "int TakeManaged(ref Managed m); int TakeSelf<U>(ref U self); "
                + "ref int GetRef(); System.Span<int> AsSpan(); ref int RefTick { get; } } "
                + "public struct Managed { public int Value; public string Text; }"
        );

        Assert.That(subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true).IsExact, Is.False, shape);
    }

    [Test]
    public async Task NestedFieldNonReadOnlyGetterOnCapturedStructForgetsTheCell()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(
            "public struct TickCounter { public int Value; public int Tick => ++Value; } "
                + "public struct TickPair { public TickCounter Inner; } "
                + "public static class C { public static int Target(System.Action<System.Func<int>> sink) { "
                + "TickPair p = default; sink(() => p.Inner.Tick); return p.Inner.Value; } }",
            new CSharpParseOptions(LanguageVersion.CSharp12),
            cancellationToken: token
        );
        var compilation = CSharpCompilation.Create(
            "NestedFieldGetter",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);
        var method = (await tree.GetRootAsync(token)).DescendantNodes().OfType<MethodDeclarationSyntax>().Single();
        var model = compilation.GetSemanticModel(tree);
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, (IMethodSymbol)model.GetDeclaredSymbol(method, token)!)
        {
            Compilation = compilation,
        };
        var lowered = RoslynProgramLowering.LowerCandidate(
            ControlFlowGraph.Create(method, model, token)!,
            context,
            static _ => true,
            null,
            token,
            opaqueCalls: true
        );
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var target = context.Variables.Single(static binding => binding.Symbol.Name == "p").Variable;
        var forgotten = lowered.Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrAssignInstruction>()
            .Any(assign => assign.Target == target && assign.Value is IrVariableTerm source &&
                factory.GetString(factory.GetVariableInfo(source.Variable).Name)
                    .StartsWith("reference-alias:", StringComparison.Ordinal));
        Assert.That(forgotten, Is.True);
    }

    [TestCase("int Target(int x) { System.Func<string> name = () => nameof(x); ref int r = ref x; r = 42; return x; }", 42)]
    [TestCase("int Target(int x) { int local = x; System.Func<string> name = () => nameof(local); ref int r = ref local; r = 42; return local; }", 42)]
    [TestCase("int Target(int x) { int local = x; string Name() => nameof(local); ref int r = ref local; r = 42; return local; }", 42)]
    public void RefLocalAllowsStorageOnlyMentionedByNameOfInLambdaOrLocalFunction(string member, int expected)
    {
        using var subject = TypedProgramSubject.Create(member);
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var entry = subject.Context.Parameters.Single().Entry;
        var inputs = System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.Add(entry, subject.Value(entry, 7));
        var replay = new IrProgramInterpreter(subject.Factory).Execute(
            lowered.Program, inputs, 1000,
            new IrProgramReplayOptions(request => subject.Factory.CreateNullValue(subject.Factory.GetVariableInfo(request.Variable).Type)),
            TestContext.CurrentContext.CancellationToken);
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), replay.Unsupported?.Detail);
        Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger(expected)));
        Assert.That(subject.Invoke([7]), Is.EqualTo(expected));
    }

    [TestCase("int Target(int x) { System.Func<int> read = () => x; ref int r = ref x; r = 42; return x + read(); }")]
    [TestCase("int Target(int x) { int local = x; System.Func<int> read = () => local; ref int r = ref local; r = 42; return local + read(); }")]
    [TestCase("int Target(int x) { int local = x; int Read() => local; ref int r = ref local; r = 42; return local + Read(); }")]
    public void RefLocalRejectsStorageCapturedByLambdaOrLocalFunction(string member)
    {
        using var subject = TypedProgramSubject.Create(member);
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.False);
    }
}
