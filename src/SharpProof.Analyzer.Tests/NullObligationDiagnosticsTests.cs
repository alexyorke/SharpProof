using NUnit.Framework;

namespace SharpProof.Analyzer.Test;

[TestFixture]
public sealed class NullObligationDiagnosticsTests
{
    [TestCase("return option.Value;", "FSharpOptionValueUnproved")]
    [TestCase("if (option is null) return 0; return option.Value;", null)]
    [TestCase("return result.ResultValue;", "SuccessUnproved")]
    [TestCase("return result.IsOk ? result.ResultValue : 0;", null)]
    [TestCase("return result.ErrorValue;", "ErrorUnproved")]
    [TestCase("return result.IsError ? result.ErrorValue : 0;", null)]
    public async Task FSharpMetadataExposesOptionAndResultCases(string body, string? reason)
    {
        ArgumentNullException.ThrowIfNull(body);
        var reference = Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(Path.Combine(AppContext.BaseDirectory, "FSharp.Core.dll"));
        var source = "using Microsoft.FSharp.Core; class C { int M(FSharpOption<int> option, FSharpResult<int,int> result) { " +
            body + " } }";
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(source, null, ["SP0070"], additionalReferences: [reference], profile: "strict");
        Assert.That(diagnostics.SingleOrDefault(diagnostic => diagnostic.Id == "SP0070")?.Properties["Reason"], Is.EqualTo(reason));
    }

    [TestCase("Call(ref price); return price;", 2, 100, "DecimalScaleUnproved")]
    [TestCase("Accept(1.234m); return price;", 2, 100, "DecimalScaleViolation")]
    [TestCase("return -price;", 2, 100, null)]
    [TestCase("return price % 2m;", 2, 100, "DecimalScaleUnproved")]
    [TestCase("return price + 0.01m;", 2, 101, null)]
    [TestCase("return price + 0.01m;", 2, 100, "DecimalScaleUnproved")]
    [TestCase("return price / 2m;", 3, 500, null)]
    [TestCase("return price / 3m;", 28, 1000, "DecimalScaleUnproved")]
    [TestCase("return price * 0.01m;", 4, 100, null)]
    [TestCase("return 1.255m;", 2, 200, "DecimalScaleViolation")]
    [TestCase("return 1.250m;", 2, 125, null)]
    [TestCase("return 0.0000000000000000000000000001m;", 28, 1, null)]
    [TestCase("price = 42m; return price;", 2, 100, "DecimalScaleUnproved")]
    public async Task DecimalScaleUsesExactCoefficients(string body, int scale, long maximum, string? reason)
    {
        ArgumentNullException.ThrowIfNull(body);
        var source = "using SharpProof.Attributes; class C { void Call(ref decimal price) {} " +
            "void Accept([DecimalScale(2, 100)] decimal price) {} [return: DecimalScale(" + scale + ", " + maximum +
            ")] decimal M([DecimalScale(2, 100)] decimal price) { " + body + " } }";
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(source, null, ["SP0079"], profile: "strict");
        Assert.That(diagnostics.SingleOrDefault(diagnostic => diagnostic.Id == "SP0079")?.Properties["Reason"], Is.EqualTo(reason));
    }

    [TestCase("[return: Local] object M() => field;", "LocalReturnUnproved")]
    [TestCase("void M([Local] object x) { object y = null; y = x; }", null)]
    [TestCase("void M([Local] object x) { System.GC.KeepAlive(x); }", "LocalCallEscapeUnproved")]
    [TestCase("void M([Local] object x) { System.Action a = () => x.ToString(); }", "LocalCapture")]
    [TestCase("void M([Unique] System.IDisposable x) { try { var y = x; } finally { x.Dispose(); } }", "UniqueAlias")]
    [TestCase("void M([Unique] System.IDisposable x) { try { object y = null; y = x; } finally { x.Dispose(); } }", "UniqueAlias")]
    [TestCase("void M([Local] object x) { field = x; }", "LocalEscape")]
    [TestCase("object M([Local] object x) { var y = x; return y; }", "LocalEscape")]
    [TestCase("void M([Local] object x) { var y = x; }", null)]
    [TestCase("void M([Unique] System.IDisposable x) { try { Work(); } finally { x.Dispose(); } }", null)]
    [TestCase("void M([Unique] System.IDisposable x) { Work(); x.Dispose(); }", "ExceptionalReleaseUnproved")]
    [TestCase("void M([Unique] System.IDisposable x) { Work(); try { Work(); } finally { x.Dispose(); } }", "ExceptionalReleaseUnproved")]
    [TestCase("void M([Unique] System.IDisposable x) { try { Work(); } finally { x.Dispose(); } x.Dispose(); }", "RepeatedRelease")]
    [TestCase("[Sync] void M() { field = null; }", "UnsynchronizedField")]
    [TestCase("[Sync] void M() { lock (gate) field = null; }", null)]
    [TestCase("void M() { Ui(); }", "ThreadAffinityUnproved")]
    [TestCase("[System.STAThread] void M() { Ui(); }", null)]
    [TestCase("[System.STAThread] void M() { System.Threading.Tasks.Task.Run(() => Ui()); }", "ThreadAffinityUnproved")]
    public async Task OwnershipAndAffinityAreCheckedOnTheDeclaredCallable(string method, string? reason)
    {
        ArgumentNullException.ThrowIfNull(method);
        var source = "using SharpProof.Attributes; class C { object field; readonly object gate = new object(); " +
            "void Work() {} [ThreadAffine(\"STA\")] void Ui() {} " + method + " }";
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(source, null, ["SP0078"], profile: "strict");
        Assert.That(diagnostics.SingleOrDefault(diagnostic => diagnostic.Id == "SP0078")?.Properties["Reason"], Is.EqualTo(reason));
    }

    [TestCase("System.Threading.Tasks.Task.Run(() => app.Run());", "BackgroundComAccess")]
    [TestCase("foreach (var item in app) {} ", "ComEnumeratorOwnershipUnproved")]
    [TestCase("app.Books.Add();", "UnnamedComWrapper")]
    [TestCase("var b = app.Books; b.Add();", "ReleaseUnproved")]
    [TestCase("var b = app.Books; try { b.Add(); } finally { Marshal.ReleaseComObject(b); }", null)]
    [TestCase("var b = app.Books; try { b.Add(); } finally { Marshal.ReleaseComObject(b); } b.Add();", "UseAfterRelease")]
    public async Task ComWrappersRequireNamedOwnershipAndDeterministicRelease(string body, string? reason)
    {
        ArgumentNullException.ThrowIfNull(body);
        var source = "using System.Runtime.InteropServices; " +
            "[ComImport, Guid(\"00000000-0000-0000-0000-000000000001\")] interface App : System.Collections.IEnumerable { Books Books { get; } void Run(); } " +
            "[ComImport, Guid(\"00000000-0000-0000-0000-000000000002\")] interface Books { void Add(); } " +
            "class C { void M(App app) { " + body + " } }";
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(source, null, ["SP0078"], profile: "strict");
        Assert.That(diagnostics.SingleOrDefault(diagnostic => diagnostic.Id == "SP0078")?.Properties["Reason"], Is.EqualTo(reason));
    }

    [TestCase("if (i >= 0 && i < a.Length) { Change(ref i); return a[i]; }", "ArrayBoundsUnproved")]
    [TestCase("var data = new int[2]; int x = 3; return data[x / 2];", null)]
    [TestCase("var data = new int[2]; int x = 3; return data[x - 1];", "ArrayIndexOutOfRange")]
    [TestCase("var data = new int[2]; if (i >= -1 && i <= 0) return data[i + 1];", null)]
    [TestCase("var data = new int[2]; return data[i + 1];", "ArrayBoundsUnproved")]
    [TestCase("var data = new int[2]; return data[1 / i];", "ArrayBoundsUnproved")]
    [TestCase("if (!(i < 0) && !(i >= a.Length)) return a[i];", null)]
    [TestCase("if (i > a.Length || i <= 0) return 0; return a[i];", "ArrayBoundsUnproved")]
    [TestCase("if (i == 0) return 0; return a[i];", "ArrayBoundsUnproved")]
    [TestCase("if (a != null) return a[i];", "ArrayBoundsUnproved")]
    [TestCase("for (int j = 0; j < a.Length; j++) { sum += a[j]; }", null)]
    [TestCase("if (i < 0 || i >= a.Length) return 0; return a[i];", null)]
    [TestCase("if (i < a.Length) return a[i];", "ArrayBoundsUnproved")]
    [TestCase("if (i >= 0 && i < a.Length) { a = new int[0]; return a[i]; }", "ArrayIndexOutOfRange")]
    [TestCase("int[] data = new int[3]; return data[3];", "ArrayIndexOutOfRange")]
    [TestCase("int[] data = new int[3]; return data[2];", null)]
    [TestCase("if (i >= 0 && i < a.Length) { i++; return a[i]; }", "ArrayBoundsUnproved")]
    [TestCase("if (!(i < 0) && i < a.Length) return a[i];", null)]
    [TestCase("if (!(i < 0) == true && (i < a.Length) != false) return a[i];", null)]
    [TestCase("if (!(i < 0) == false && i < a.Length) return a[i];", "ArrayIndexOutOfRange")]
    [TestCase("if (i < 0 && i >= 0) return a[i];", "ArrayBoundsUnproved")]
    [TestCase("int j = 0; while (j < i) { ++j; } return a[j + 1];", "ArrayBoundsUnproved")]
    public async Task ArrayBoundsUseIntervalsAndLengthRelations(string body, string? reason)
    {
        ArgumentNullException.ThrowIfNull(body);
        var source = "class C { void Change(ref int x) {} int M(int[] a, int i) { int sum = 0; " + body + " return sum; } }";
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(source, null, ["SP0073"], profile: "strict");
        var issue = diagnostics.SingleOrDefault(diagnostic => diagnostic.Id == "SP0073");
        Assert.That(issue?.Properties["Reason"], Is.EqualTo(reason),
            $"{issue?.Properties["Lower"]} to {issue?.Properties["Upper"]}");
    }

    [TestCase("var a = new string[1]; a[0] = \"ok\"; Reset(out a[0]); return a[0];", "Unknown")]
    [TestCase("var a = new string[1]; if (flag) a[0] = \"ok\"; else a = new string[1]; return a[0];", "Unknown")]
    [TestCase("var a = new string[1]; a[0] = \"ok\"; a[flag ? 0 : 0] = null!; return a[0];", "Unknown")]
    [TestCase("var a = new string[1]; a[0] = \"ok\"; a[flag ? 0 : 1] = \"value\"; return a[0];", "Unknown")]
    [TestCase("var a = new string[1]; return a[0];", "Refuted")]
    [TestCase("var a = new string[1]; a[0] = \"ok\"; return a[0];", null)]
    [TestCase("var a = new string[1]; if (flag) a[0] = \"ok\"; return a[0];", "Unknown")]
    [TestCase("var a = new string[1]; if (flag) a[0] = \"ok\"; else a[0] = \"other\"; return a[0];", null)]
    [TestCase("var a = new string[1]; a[0] = \"ok\"; var b = a; b[0] = null!; return a[0];", "Unknown")]
    [TestCase("var a = new string[] { \"ok\" }; return a[0];", null)]
    [TestCase("var a = new string[] { \"ok\", null }; return a[1];", "Refuted")]
    [TestCase("var a = new string?[1]; return a[0];", null)]
    [TestCase("var a = new string[2]; int i = flag ? 1 : 0; a[i] = string.Empty; return a[0];", "Unknown")]
    [TestCase("var a = new string[1]; if (flag) { var alias = a; } return a[0];", "Unknown")]
    public async Task LocalReferenceArraysTrackDefaultValuesAndWrites(string body, string? expected)
    {
        ArgumentNullException.ThrowIfNull(body);
        var source = "#nullable enable\nclass C { void Reset(out string text) { text = \"reset\"; } string? M(bool flag) { " + body + " } }";
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(source, null, ["SP0065"], profile: "strict");
        var issue = diagnostics.SingleOrDefault(diagnostic => diagnostic.Id == "SP0065" && diagnostic.Location.SourceTree!
            .GetText().ToString(diagnostic.Location.SourceSpan).StartsWith("a[", StringComparison.Ordinal));
        Assert.That(issue?.Properties["Status"], Is.EqualTo(expected));
    }

    [TestCase("field.SaveChangesAsync(); field.SaveChanges();", true)]
    [TestCase("void Run() { db.SaveChanges(); } db.SaveChanges();", false)]
    [TestCase("var alias = db; if (flag) alias = other; db.SaveChangesAsync(); alias.SaveChanges();", true)]
    [TestCase("var pending = db.SaveChangesAsync(); if (flag) pending = other.SaveChangesAsync(); await pending; db.SaveChanges();", true)]
    [TestCase("System.Action next = () => db.SaveChanges(); db.SaveChanges();", false)]
    [TestCase("((Microsoft.EntityFrameworkCore.DbContext)db).SaveChangesAsync(); db.SaveChanges();", true)]
    [TestCase("var pending = db.SaveChangesAsync(); await db.SaveChangesAsync();", true)]
    [TestCase("var alias = db; var pending = alias.SaveChangesAsync(); db.SaveChanges();", true)]
    [TestCase("var pending = db.SaveChangesAsync(); if (flag) await pending; db.SaveChanges();", true)]
    [TestCase("while (flag) { db.SaveChangesAsync(); }", true)]
    [TestCase("await db.SaveChangesAsync(); db.SaveChanges();", false)]
    [TestCase("var pending = db.SaveChangesAsync(); var copy = pending; await copy.ConfigureAwait(false); db.SaveChanges();", false)]
    [TestCase("var pending = db.SaveChangesAsync(); other.SaveChanges(); await pending;", false)]
    [TestCase("if (flag) await db.SaveChangesAsync(); else db.SaveChanges();", false)]
    [TestCase("System.Action later = () => db.SaveChangesAsync(); db.SaveChanges();", false)]
    public async Task DbContextOperationsRequireExclusiveAccess(string body, bool expected)
    {
        ArgumentNullException.ThrowIfNull(body);
        var source = "using System.Threading.Tasks; namespace Microsoft.EntityFrameworkCore { class DbContext { " +
            "public Task SaveChangesAsync() => Task.CompletedTask; public void SaveChanges() {} } } " +
            "class Context : Microsoft.EntityFrameworkCore.DbContext {} " +
            "class C { Context field; async Task M(Context db, Context other, bool flag) { " + body + " } }";
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(source, null, ["SP0077"], profile: "strict");
        Assert.That(diagnostics.Any(diagnostic => diagnostic.Id == "SP0077"), Is.EqualTo(expected));
    }

    [TestCase("default(U).Value switch { int n => n }", "EmptyUnion")]
    [TestCase("(new U[1])[0].Value switch { int n => n }", "EmptyUnion")]
    [TestCase("new U(1).Value switch { int n => n }", null)]
    [TestCase("u.Value switch { int n => n }", "UnionInitializationUnproved")]
    [TestCase("u.Value switch { null => 0, int n => n }", null)]
    [TestCase("u.Value switch { null when flag => 0, int n => n }", "UnionInitializationUnproved")]
    [TestCase("new U(1, 2).Value switch { int n => n }", "UnionInitializationUnproved")]
    [TestCase("new U(false).Value switch { int n => n }", "UnionInitializationUnproved")]
    [TestCase("default(Plain).Value switch { int n => n }", null)]
    public async Task UnionMetadataRequiresAnEmptyCase(string expression, string? reason)
    {
        ArgumentNullException.ThrowIfNull(expression);
        var source = "namespace System.Runtime.CompilerServices { class UnionAttribute : System.Attribute {} } " +
            "struct Plain { public object Value { get; } } " +
            "[System.Runtime.CompilerServices.Union] struct U { public object Value { get; } public U(int n) { Value = n; } " +
            "public U(bool flag) : this() {} public U(int a, int b) { Value = a; } } " +
            "class C { int M(U u, bool flag) => " + expression + "; }";
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(source, null, ["SP0076"], profile: "strict");
        Assert.That(diagnostics.SingleOrDefault(diagnostic => diagnostic.Id == "SP0076")?.Properties["Reason"], Is.EqualTo(reason));
    }

    [Test]
    public async Task UnionSwitchStatementRequiresAnUnconditionalNullClause()
    {
        var source = "namespace System.Runtime.CompilerServices { class UnionAttribute : System.Attribute {} } " +
            "[System.Runtime.CompilerServices.Union] struct U { public object Value { get; } } " +
            "class C { void M(U u) { switch (u.Value) { case null: return; } switch (u.Value) { case int i: return; } } }";
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(source, null, ["SP0076"], profile: "strict");
        Assert.That(diagnostics.Single(diagnostic => diagnostic.Id == "SP0076").Properties["Reason"], Is.EqualTo("UnionInitializationUnproved"));
    }

    [Test]
    public async Task FlagsAllowCombinationsOutsideNamedMembers()
    {
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            "[System.Flags] enum F { A = 1, B = 2 } class C { int M(F f) => f switch { F.A => 1, _ => 0 }; }",
            null, ["SP0075"], profile: "strict");
        Assert.That(diagnostics, Is.Empty);
    }

    [TestCase("new U(x)", "UnionCaseBoxingUnproved")]
    [TestCase("(U)x", "UnionCaseBoxingUnproved")]
    [TestCase("new U()", null)]
    public async Task UnionValueCasesRequireAllocationEvidence(string expression, string? reason)
    {
        ArgumentNullException.ThrowIfNull(expression);
        var source = "namespace System.Runtime.CompilerServices { class UnionAttribute : System.Attribute {} } " +
            "[System.Runtime.CompilerServices.Union] struct U { public object Value { get; } public U(int n) { Value = n; } " +
            "public static explicit operator U(int n) => new U(n); } " +
            "class C { [SharpProof.Attributes.ZeroAllocations] U M(int x) => " + expression + "; }";
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(source, null, ["SP0076"], profile: "strict");
        Assert.That(diagnostics.SingleOrDefault(diagnostic => diagnostic.Id == "SP0076")?.Properties["Reason"], Is.EqualTo(reason));
    }

    [Test]
    public async Task UnionConstructorThatDropsTheCaseDoesNotEstablishInitialization()
    {
        const string source = "namespace System.Runtime.CompilerServices { class UnionAttribute : System.Attribute {} } " +
            "[System.Runtime.CompilerServices.Union] struct U { public object Value { get; } public U(int n) { Value = null; } } " +
            "class C { int M() => new U(1).Value switch { int n => n }; }";
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(source, null, ["SP0076"], profile: "strict");
        Assert.That(diagnostics.Single(diagnostic => diagnostic.Id == "SP0076").Properties["Reason"], Is.EqualTo("UnionInitializationUnproved"));
    }

    [Test]
    public async Task ExcessivelyDeepDecimalArithmeticIsConservative()
    {
        await DecimalScaleUsesExactCoefficients("return price" + string.Concat(Enumerable.Repeat(" + 0m", 66)) + ";", 2, 100, "DecimalScaleUnproved");
    }

    [TestCase("readonly int[] items = new int[2]; int M() => items.Length;", false)]
    [TestCase("readonly int[] items = new int[2]; C() { items = null; } int M() => items.Length;", true)]
    [TestCase("string text; int Count => text.Length;", true)]
    public async Task LengthChecksAccountForFieldWritesAndPropertyGetters(string member, bool expected)
    {
        ArgumentNullException.ThrowIfNull(member);
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync("class C { " + member + " }", null, ["SP0066"], profile: "strict");
        Assert.That(diagnostics.Any(static diagnostic => diagnostic.Id == "SP0066"), Is.EqualTo(expected));
    }

    [TestCase("return state switch { State.Open => 1, State.Done => 2 };", null)]
    [TestCase("return state switch { State.Open or State.Done => 1 };", null)]
    [TestCase("return state switch { State.Open => 1, _ => 2 };", "WildcardEnumCase")]
    [TestCase("return state switch { State.Open when flag => 1, State.Done => 2 };", "EnumCoverageUnproved")]
    [TestCase("switch (state) { case State.Open or State.Done: return 1; } return 0;", null)]
    [TestCase("switch (state) { case State.Open: return 1; default: return 2; }", "WildcardEnumCase")]
    [TestCase("switch (state) { case State.Open: return 1; case State.Done: return 2; } return 0;", null)]
    public async Task EnumCasesMustCoverEveryDeclaredValueWithoutWildcards(string body, string? reason)
    {
        ArgumentNullException.ThrowIfNull(body);
        var source = "enum State { Open, Pending = Open, Done } class C { int M(State state, bool flag) { " + body + " } }";
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(source, null, ["SP0075"], profile: "strict");
        Assert.That(diagnostics.SingleOrDefault(diagnostic => diagnostic.Id == "SP0075")?.Properties["Reason"], Is.EqualTo(reason));
    }

    [TestCase("Task.Run(() => System.Console.WriteLine(counter)); counter++;", true)]
    [TestCase("Task.Run(() => counter++); await Task.Delay(1); counter++;", true)]
    [TestCase("Task.Run(() => counter++); counter++;", true)]
    [TestCase("Task.Run(() => { lock (gate) counter++; }); lock (gate) counter++;", false)]
    [TestCase("await Task.Run(() => counter++); counter++;", false)]
    [TestCase("Parallel.For(0, 10, i => counter++);", true)]
    [TestCase("Task.Run(() => Update()); Update();", true)]
    [TestCase("Task.Run(Update); counter++;", true)]
    [TestCase("Task.Run(() => { lock (gate) Update(); }); lock (gate) Update();", false)]
    public async Task SharedAccessChecksConflictingWritesAndLocks(string body, bool expected)
    {
        ArgumentNullException.ThrowIfNull(body);
        var source = "using System.Threading.Tasks; class C { static int counter; static readonly object gate = new object(); " +
            "static void Update() { Step(); } static void Step() { counter++; } async Task M() { " + body + " } }";
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(source, null, ["SP0074"], profile: "strict");
        Assert.That(diagnostics.Any(diagnostic => diagnostic.Id == "SP0074"), Is.EqualTo(expected));
    }

    [TestCase("return x == x ? x > 1.0 : false;", false)]
    [TestCase("return double.IsNaN(x) ? false : x < 1.0;", false)]
    [TestCase("if (x != x) return false; return x < 1.0;", false)]
    [TestCase("if (double.IsInfinity(x)) return x > 0; return false;", false)]
    [TestCase("if (x == x) { x = double.NaN; return x > 0; } return false;", true)]
    [TestCase("System.Array.Sort(new[] { 1.0, double.NaN }); return true;", true)]
    [TestCase("System.Array.Sort(new[] { 1.0, 2.0 }); return true;", false)]
    [TestCase("System.Array.Sort(new double[2]); return true;", false)]
    [TestCase("var items = new double[1]; System.Array.Sort(items); return true;", true)]
    [TestCase("return System.Math.Max(1, 2) == 0;", false)]
    [TestCase("if (!double.IsNaN(x)) return x > 0; return false;", false)]
    [TestCase("return x > 1.0;", true)]
    [TestCase("if (double.IsNaN(x)) return false; return x > 1.0;", false)]
    [TestCase("if (double.IsFinite(x)) return x <= 1.0; return false;", false)]
    [TestCase("if (double.IsNaN(x)) return x > 1.0; return false;", true)]
    [TestCase("return System.Math.Max(x, 0.0) == 0.0;", true)]
    [TestCase("return double.NaN < 1.0;", true)]
    [TestCase("return 1.0 < 2.0;", false)]
    [TestCase("int count = 42; return (double)count < 1.0;", false)]
    public async Task FloatingPointOrderingRequiresNonNaNEvidence(string body, bool expected)
    {
        ArgumentNullException.ThrowIfNull(body);
        var source = "class C { bool M(double x) { " + body + " } }";
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(source, null, ["SP0072"], profile: "strict");
        Assert.That(diagnostics.Any(diagnostic => diagnostic.Id == "SP0072"), Is.EqualTo(expected));
    }

    [TestCase("System.Text.Json.JsonSerializer.Deserialize<string>(\"null\").ToString();", "DeserializationNullUnproved")]
    [TestCase("Changed();", "SubscriberUnproved")]
    [TestCase("Changed?.Invoke();", null)]
    [TestCase("Read(null);", "NullParamsArray")]
    [TestCase("Read(1, 2);", null)]
    [TestCase("if (weak.Target != null) weak.Target.ToString();", "WeakReferenceTargetUnproved")]
    [TestCase("weak.Target?.ToString();", null)]
    public async Task HiddenReceiversRequireAnIndependentNonNullCheck(string body, string? expected)
    {
        ArgumentNullException.ThrowIfNull(body);
        var source = "class C { event System.Action Changed; void Read(params int[] values) {} " +
            "void M(System.WeakReference weak) { " + body + " } }";
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(source, null, ["SP0065"], profile: "strict");
        Assert.That(diagnostics.SingleOrDefault(diagnostic => diagnostic.Id == "SP0065")?.Properties["Reason"], Is.EqualTo(expected));
    }

    [TestCase("async void Run() { await Task.Delay(1); }", "AsyncVoidUnobserved")]
    [TestCase("async void Run() { await Task.Delay(1); } void Attach() { Changed += Run; }", null)]
    [TestCase("void Attach() { Changed += async () => await Task.Delay(1); }", null)]
    [TestCase("void Run() { System.Action callback = async () => await Task.Delay(1); }", "AsyncVoidUnobserved")]
    [TestCase("void Run() { System.Action callback = () => {}; }", null)]
    [TestCase("async Task Run() { await Task.Run(() => Inner()); }", "RedundantTaskRun")]
    [TestCase("async Task Run() { await Task.Run(() => 1); }", null)]
    [TestCase("void Run() { lock (gate) Inner().Wait(); }", "BlockingUnderLock")]
    [TestCase("void Run() { lock (gate) System.Threading.Thread.Sleep(1); }", "BlockingUnderLock")]
    [TestCase("void Run() { Inner().Wait(); }", null)]
    public async Task AsyncSchedulingChecksRequireAnObservedCompletion(string method, string? reason)
    {
        ArgumentNullException.ThrowIfNull(method);
        var source = "using System.Threading.Tasks; class C { event System.Action Changed; readonly object gate = new object(); " +
            "static async Task Inner() { await Task.Delay(1); } " + method + " }";
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(source, null, ["SP0071"], profile: "strict");
        Assert.That(diagnostics.SingleOrDefault(diagnostic => diagnostic.Id == "SP0071")?.Properties["Reason"], Is.EqualTo(reason));
    }

    [TestCase("static async Task Wait() { await Task.Delay(1); }", "Refuted")]
    [TestCase("static async Task Wait() { await Task.Delay(1); await Task.Delay(1); }", null)]
    [TestCase("static Task Wait() => Inner();", null)]
    public async Task DirectWaitWitnessRequiresAnUnconditionalCapture(string method, string? status)
    {
        ArgumentNullException.ThrowIfNull(method);
        var source = "using System.Threading.Tasks; class C { static async Task Inner() { await Task.Delay(1); } " +
            method + " [System.STAThread] static void M() { Wait().Wait(); } }";
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(source, null, ["SP0071"], profile: "strict");
        var issue = diagnostics.Single(diagnostic => diagnostic.Id == "SP0071");
        Assert.That(issue.Properties.TryGetValue("Status", out var actual) ? actual : null, Is.EqualTo(status));
    }

    [TestCase("return Task.CompletedTask;", "Proven", "Unknown")]
    [TestCase("lock (gate) { count++; } return null;", "Unknown", "Proven")]
    [TestCase("return Task.Run(() => count++);", "Unknown", "Unknown")]
    public void LocalProofRequiresEvidenceBeyondDiagnosticSilence(string body, string wait, string access)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(wait);
        ArgumentNullException.ThrowIfNull(access);
        var compilation = AnalyzerTestHost.CreateCompilation("using System.Threading.Tasks; class C { static int count; " +
            "static readonly object gate = new object(); object M() { " + body + " } }", ["SP0071", "SP0074"]);
        var tree = compilation.SyntaxTrees.Single();
        var cancellation = TestContext.CurrentContext.CancellationToken;
        var method = tree.GetRoot(cancellation).DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>().Single();
        var block = (Microsoft.CodeAnalysis.Operations.IBlockOperation)compilation.GetSemanticModel(tree).GetOperation(method.Body!, cancellation)!;
        Assert.That(ContinuationDiagnostics.ClassifyLocalWaits(block), Is.EqualTo(wait));
        Assert.That(SharedAccessDiagnostics.ClassifyLocalAccesses(block), Is.EqualTo(access));
    }

    [TestCase("await Task.Delay(1);", "Wait()", true)]
    [TestCase("await Task.Delay(1).ConfigureAwait(false);", "Wait()", false)]
    [TestCase("await Task.Delay(1);", "GetAwaiter().GetResult()", true)]
    public async Task StaWaitChecksTransitiveContinuationCapture(string body, string wait, bool expected)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(wait);
        var source = "using System.Threading.Tasks; class C { static async Task Inner() { " + body +
            " } static async Task Outer() { await Inner().ConfigureAwait(false); } " +
            "[System.STAThread] static void Run() { Outer()." + wait + "; } }";
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(source, null, ["SP0071"], profile: "strict");
        Assert.That(diagnostics.Any(diagnostic => diagnostic.Id == "SP0071"), Is.EqualTo(expected));
    }

    [TestCase("var ignored = Create(); return 0;", "DiscardedResult")]
    [TestCase("var ignored = Create(); var copy = ignored; return 0;", "DiscardedResult")]
    [TestCase("var original = Create(); var copy = original; return copy.Match(x => x, e => 0);", null)]
    [TestCase("var original = Create(); return original.IsOk ? original.Value : 0;", null)]
    [TestCase("return r.Error.Length;", "ErrorUnproved")]
    [TestCase("return r.IsOk ? r.Value : r.Error.Length;", null)]
    [TestCase("return Create().Value;", "SuccessUnproved")]
    [TestCase("var local = r; return local.IsOk ? local.Value : 0;", null)]
    [TestCase("if (r.IsOk) { r = default; return r.Value; } return 0;", "SuccessUnproved")]
    [TestCase("Create(); return 0;", "DiscardedResult")]
    [TestCase("_ = Create(); return 0;", "DiscardedResult")]
    [TestCase("return r.Value;", "SuccessUnproved")]
    [TestCase("return r.IsOk ? r.Value : 0;", null)]
    [TestCase("if (!r.IsOk) return 0; return r.Value;", null)]
    [TestCase("if (r.IsOk) return 0; return r.Value;", "SuccessUnproved")]
    public async Task ResultConsumptionRequiresSuccessOnTheReadingPath(string body, string? reason)
    {
        ArgumentNullException.ThrowIfNull(body);
        var source = "struct Result<T,E> { public bool IsOk => true; public T Value => default(T); public E Error => default(E); " +
            "public int Match(System.Func<T,int> ok, System.Func<E,int> error) => IsOk ? ok(Value) : error(Error); } " +
            "class C { Result<int,string> Create() => default; int M(Result<int,string> r) { " + body + " } }";
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(source, null, ["SP0070"], profile: "strict");
        Assert.That(diagnostics.SingleOrDefault(diagnostic => diagnostic.Id == "SP0070")?.Properties["Reason"], Is.EqualTo(reason));
    }

    [TestCase("using var lease = MemoryPool<int>.Shared.Rent(1); lease.Dispose();", "RepeatedRelease")]
    [TestCase("using var lease = MemoryPool<int>.Shared.Rent(1);", null)]
    [TestCase("var lease = MemoryPool<int>.Shared.Rent(1);", "DisposalUnproved")]
    [TestCase("var lease = MemoryPool<int>.Shared.Rent(1); lease.Dispose();", null)]
    [TestCase("var lease = MemoryPool<int>.Shared.Rent(1); var view = lease.Memory; lease.Dispose(); var n = view.Length;", "UseAfterRelease")]
    [TestCase("var b = ArrayPool<int>.Shared.Rent(1); var work = ReadAsync(b); ArrayPool<int>.Shared.Return(b);", "PendingResourceUse")]
    [TestCase("var b = ArrayPool<int>.Shared.Rent(1); try { ReadAsync(b); } finally { ArrayPool<int>.Shared.Return(b); }", "PendingResourceUse")]
    [TestCase("var d = new D(); field = d;", "OwnershipTransferUnproved")]
    [TestCase("var d = new D(); int i = 0; d.Dispose();", null)]
    [TestCase("var d = new D(); UnsafeRelease(d);", "DisposalUnproved")]
    [TestCase("var d = new D(); ConditionalRelease(d);", "DisposalUnproved")]
    [TestCase("var d = new D(); MultipleStatements(d);", "DisposalUnproved")]
    [TestCase("var d = new D(); IncorrectRelease(d);", "DisposalUnproved")]
    [TestCase("var b = ArrayPool<int>.Shared.Rent(1); ReturnBuffer(b);", null)]
    [TestCase("var b = ArrayPool<int>.Shared.Rent(1); Work();", "PoolReturnUnproved")]
    [TestCase("var d = new D(); var a = d; a = null; d.Dispose();", null)]
    [TestCase("var d = new D(); D a = null; a = d; a.Dispose();", null)]
    [TestCase("var d = new D(); d.Dispose(); try {} finally { d.Dispose(); }", "RepeatedRelease")]
    [TestCase("var d = new D();", "DisposalUnproved")]
    [TestCase("using var d = new D();", null)]
    [TestCase("var d = new D(); d.Dispose();", null)]
    [TestCase("var d = new D(); Release(d);", null)]
    [TestCase("var d = new D(); Forward(d);", null)]
    [TestCase("var d = new D(); Cleanup(d);", null)]
    [TestCase("var d = new D(); Recursive(d);", "DisposalUnproved")]
    [TestCase("var d = new D(); MaybeRelease(d);", "DisposalUnproved")]
    [TestCase("var d = new D(); Work(); d.Dispose();", "ExceptionalCleanupUnproved")]
    [TestCase("var d = new D(); try { Work(); } finally { d.Dispose(); }", null)]
    [TestCase("var b = ArrayPool<int>.Shared.Rent(1);", "PoolReturnUnproved")]
    [TestCase("var b = ArrayPool<int>.Shared.Rent(1); ArrayPool<int>.Create().Return(b);", "PoolReturnUnproved")]
    [TestCase("var b = ArrayPool<int>.Shared.Rent(1); var a = b; ArrayPool<int>.Shared.Return(b); a[0] = 1;", "UseAfterRelease")]
    [TestCase("var b = ArrayPool<int>.Shared.Rent(1); ArrayPool<int>.Shared.Return(b); ArrayPool<int>.Shared.Return(b);", "RepeatedRelease")]
    [TestCase("var d = new D(); DelegateRelease(d);", "DisposalUnproved")]
    [TestCase("var d = new D(); Redirect(d);", "DisposalUnproved")]
    [TestCase("var d = new D(); External(d);", "DisposalUnproved")]
    public async Task LocalResourceLifetimeChecksNormalAndExceptionalCleanup(string body, string? reason)
    {
        ArgumentNullException.ThrowIfNull(body);
        var source = "using System.Buffers; class D : System.IDisposable { public void Dispose() {} public void Pass(D d) {} } " +
            "class C { D field; static System.Threading.Tasks.Task ReadAsync(int[] b) => System.Threading.Tasks.Task.CompletedTask; " +
            "static void Work() {} static void Release(D d) { d.Dispose(); } " +
            "static void UnsafeRelease(D d) { try { d.ToString(); } finally { d.Dispose(); } } " +
            "static void ConditionalRelease(D d) { if (d != null) d.Dispose(); } " +
            "static void MultipleStatements(D d) { Work(); d.Dispose(); } " +
            "static void IncorrectRelease(D d) { Work(); } " +
            "static void DelegateRelease(D d) { Sink(d, 1); } static void Sink(D d, int n) {} " +
            "static void External(D d) { System.GC.SuppressFinalize(d); } " +
            "static void Redirect(D d) { d.Pass(d); } " +
            "static void ReturnBuffer(int[] b) { ArrayPool<int>.Shared.Return(b); } " +
            "static void Forward(D d) { Release(d); } static void Cleanup(D d) { try { Work(); } finally { Release(d); } } " +
            "static void Recursive(D d) { Recursive(d); } " +
            "static void MaybeRelease(D d) { if (d != null) d.Dispose(); } void M() { " + body + " } }";
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(source, null, ["SP0069"], profile: "strict");
        Assert.That(diagnostics.SingleOrDefault(diagnostic => diagnostic.Id == "SP0069")?.Properties["Reason"], Is.EqualTo(reason));
    }

    [TestCase("var d = Open();", "DisposalUnproved")]
    [TestCase("using var d = Forward();", null)]
    [TestCase("Forward();", "DisposalUnproved")]
    [TestCase("_ = Forward();", "DisposalUnproved")]
    [TestCase("System.IDisposable d = Open(); d.Dispose();", null)]
    [TestCase("var d = Forward(); d.Dispose(); d.Dispose();", "RepeatedRelease")]
    [TestCase("using var d = Open(); var work = ReadAsync(d);", "PendingResourceUse")]
    [TestCase("using var d = Open(); var work = ReadAsync(d); await work;", null)]
    [TestCase("var d = Recursive();", null)]
    [TestCase("static D NewLocal() => new D(); var d = NewLocal();", "DisposalUnproved")]
    [TestCase("static D NewLocal() => new D(); using var d = NewLocal();", null)]
    [TestCase("var d = ExternalFactory();", null)]
    [TestCase("var d = Cached();", null)]
    public async Task FactoriesTransferFreshResourcesToTheCaller(string body, string? reason)
    {
        ArgumentNullException.ThrowIfNull(body);
        var source = "using System.Threading.Tasks; class D : System.IDisposable { public void Dispose() {} } " +
            "class C { static D Open() { var d = new D(); return d; } static D Forward() => Open(); " +
            "static extern D ExternalFactory(); static D Recursive() => Recursive(); static D cached; " +
            "static D Cached() { if (cached == null) cached = new D(); return cached; } " +
            "static Task ReadAsync(D d) => Task.CompletedTask; async Task M() { " + body + " } }";
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(source, null, ["SP0069"], profile: "strict");
        Assert.That(diagnostics.SingleOrDefault(diagnostic => diagnostic.Id == "SP0069")?.Properties["Reason"], Is.EqualTo(reason));
    }

    [TestCase("using var d = new D(); return d;", "UseAfterRelease")]
    [TestCase("var d = new D(); Work(); return d;", "OwnershipTransferUnproved")]
    [TestCase("var d = new D(); return d;", null)]
    public async Task ReturnedOwnerMustSurviveTheFactory(string body, string? reason)
    {
        ArgumentNullException.ThrowIfNull(body);
        var source = "class D : System.IDisposable { public void Dispose() {} static void Work() {} static D Open() { " + body + " } }";
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(source, null, ["SP0069"], profile: "strict");
        Assert.That(diagnostics.SingleOrDefault(diagnostic => diagnostic.Id == "SP0069")?.Properties["Reason"], Is.EqualTo(reason));
    }

    [TestCase("var item = pool.Get(); pool.Return(item);", null)]
    [TestCase("var item = pool.Get(); other.Return(item);", "PoolReturnUnproved")]
    [TestCase("var item = pool.Get(); pool = other; pool.Return(item);", "PoolReturnUnproved")]
    [TestCase("var item = pool.Get(); pool.Return(item); item.ToString();", "UseAfterRelease")]
    [TestCase("var item = pool.Get();", "PoolReturnUnproved")]
    public async Task ObjectPoolReturnsRequireTheOriginalUnchangedReceiver(string body, string? reason)
    {
        ArgumentNullException.ThrowIfNull(body);
        var source = "using Microsoft.Extensions.ObjectPool; namespace Microsoft.Extensions.ObjectPool { " +
            "abstract class ObjectPool<T> { public abstract T Get(); public abstract void Return(T value); } } " +
            "class C { void M(ObjectPool<object> pool, ObjectPool<object> other) { " + body + " } }";
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(source, null, ["SP0069"], profile: "strict");
        Assert.That(diagnostics.SingleOrDefault(diagnostic => diagnostic.Id == "SP0069")?.Properties["Reason"], Is.EqualTo(reason));
    }

    [TestCase("await task; task = new ValueTask<int>(3); await task;", null)]
    [TestCase("await task; task = new ValueTask<int>(3); var result = task.Result;", null)]
    [TestCase("var old = task; await task; task = new ValueTask<int>(3); await old;", "ValueTaskRepeatedConsumption")]
    [TestCase("var old = task; task = new ValueTask<int>(3); await old; await task;", null)]
    [TestCase("if (choose) task = new ValueTask<int>(1); await task; await task;", "ValueTaskRepeatedConsumption")]
    [TestCase("await Task.WhenAll(task.AsTask(), task.AsTask());", "ValueTaskRepeatedConsumption")]
    [TestCase("await task; await task;", "ValueTaskRepeatedConsumption")]
    [TestCase("var alias = task; await alias; await task;", "ValueTaskRepeatedConsumption")]
    [TestCase("if (choose) await task; else await task;", null)]
    [TestCase("if (choose) await task; await task;", "ValueTaskRepeatedConsumption")]
    [TestCase("while (choose) { await task; }", "ValueTaskRepeatedConsumption")]
    [TestCase("await task.ConfigureAwait(false); await task;", "ValueTaskRepeatedConsumption")]
    [TestCase("var pending = task.ConfigureAwait(false); await pending; await task;", "ValueTaskRepeatedConsumption")]
    [TestCase("var pending = task.ConfigureAwait(false); var copy = pending; await copy; await pending;", "ValueTaskRepeatedConsumption")]
    [TestCase("var pending = task.ConfigureAwait(false); task = new ValueTask<int>(3); await pending; await task;", null)]
    [TestCase("task = new ValueTask<int>(); var result = task.Result;", null)]
    [TestCase("task.AsTask(); await task;", "ValueTaskRepeatedConsumption")]
    [TestCase("var result = task.Result;", "ValueTaskCompletionUnproved")]
    [TestCase("if (task.IsCompleted) { var result = task.Result; }", null)]
    public async Task ValueTaskCopiesShareConsumptionAcrossBranches(string body, string? reason)
    {
        ArgumentNullException.ThrowIfNull(body);
        var source = "using System.Threading.Tasks; class C { async Task M(ValueTask<int> task, bool choose) { " + body + " } }";
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(source, null, ["SP0068"], profile: "strict");
        Assert.That(diagnostics.SingleOrDefault(diagnostic => diagnostic.Id == "SP0068")?.Properties["Reason"], Is.EqualTo(reason));
    }

    [Test]
    public async Task UsingChecksTheSelectedExternalDisposer()
    {
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync("""
            using System;
            using System.Threading.Tasks;
            sealed class Local : IDisposable { public void Dispose() {} }
            class C
            {
                async Task M(IDisposable first, IAsyncDisposable second)
                {
                    using (first) {}
                    await using var handle = second;
                    using var local = new Local();
                    using ((IDisposable)null) {}
                }
            }
            """, null, ["SP0066"], profile: "strict");
        var calls = diagnostics.Where(static d => d.Id == "SP0066").Select(static d => d.Properties["Member"]).ToArray();
        Assert.That(calls, Is.EquivalentTo(new List<string> { "M:System.IDisposable.Dispose", "M:System.IAsyncDisposable.DisposeAsync" }));
    }

    [Test]
    public async Task PatternCallsRequireEachExternalMember()
    {
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync("""
            using System.Collections.Generic;
            using System.Threading.Tasks;
            class C
            {
                async Task M(IEnumerable<int> items, Task work, int[] array)
                {
                    foreach (int item in items) { }
                    foreach (int item in array) { }
                    await work;
                }
            }
            """, null, ["SP0066"], profile: "strict");
        var calls = diagnostics.Where(static d => d.Id == "SP0066").Select(static d => d.Properties["Member"]).ToArray();
        Assert.That(calls, Has.Length.EqualTo(7), string.Join(", ", calls));
        foreach (var member in new[] { "GetEnumerator", "MoveNext", "get_Current", "Dispose", "GetAwaiter", "get_IsCompleted", "GetResult" })
        { Assert.That(calls, Has.Some.Contains(member)); }
    }

    [TestCase("items[0]++", 2)]
    [TestCase("items[0] += items[1]", 3)]
    [TestCase("items[0] = 1", 1)]
    [TestCase("_ = nameof(System.Environment.TickCount)", 0)]
    public async Task AssignmentsChargeTheAccessorsThatActuallyRun(string statement, int expected)
    {
        ArgumentNullException.ThrowIfNull(statement);
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            "class C { void M(System.Collections.Generic.IList<int> items) { " + statement + "; } }",
            null, ["SP0066"], profile: "strict");
        var calls = diagnostics.Where(static d => d.Id == "SP0066").Select(static d => d.Properties["Member"]).ToArray();
        Assert.That(calls, Has.Length.EqualTo(expected), string.Join(", ", calls));
    }

    [Test]
    public async Task LateBoundCallsCannotBypassTheExternalSummaryRequirement()
    {
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            "class C { object M(dynamic value) { value.Run(); value.Name = 1; return value[0]; } }",
            null, ["SP0066"], profile: "strict");
        var calls = diagnostics.Where(diagnostic => diagnostic.Id == "SP0066").ToArray();
        Assert.That(calls, Has.Length.EqualTo(3));
        Assert.That(calls.Select(diagnostic => diagnostic.Properties["Member"]), Is.All.EqualTo("dynamic"));
        Assert.That(calls.Select(diagnostic => diagnostic.Properties["Status"]), Is.All.EqualTo("Unknown"));
    }

    [Test]
    public async Task ExternalCallsRequireTerminationAndEventAccessors()
    {
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            "class C { void M(System.ConsoleCancelEventHandler handler) { System.Array.Empty<int>(); " +
            "System.Console.CancelKeyPress += handler; System.Console.CancelKeyPress -= handler; } }",
            null, ["SP0066"], profile: "strict");
        var reasons = diagnostics.Where(diagnostic => diagnostic.Id == "SP0066").Select(diagnostic => diagnostic.Properties["Reason"]);
        Assert.That(reasons, Is.EquivalentTo((string[])["ExternalTerminationUnproved", "MissingExternalSummary", "MissingExternalSummary"]));
    }

    [Test]
    public async Task NullableParameterIsACounterexampleAtAnUnconditionalReturn()
    {
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            "#nullable enable\nclass C { object M(object? value) { return value!; } }", null, ["SP0065"], profile: "strict");
        Assert.That(diagnostics.Single(diagnostic => diagnostic.Id == "SP0065").Properties["Status"], Is.EqualTo("Refuted"));
    }

    [Test]
    public async Task CatalogEntryWithUnknownCompletionStillRequiresEvidence()
    {
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync("class C { int M(int x) => System.Math.Abs(x); }", null,
            ["SP0066"], profile: "strict");
        Assert.That(diagnostics.Single(diagnostic => diagnostic.Id == "SP0066").Properties["Reason"], Is.EqualTo("ExternalCompletionUnproved"));
    }

    [TestCase("double.IsNaN(1.0)", false)]
    [TestCase("float.IsFinite(1f)", false)]
    [TestCase("System.Math.Max(1.0, 2.0)", false)]
    [TestCase("System.MathF.Min(1f, 2f)", false)]
    [TestCase("new string('x', 2)", false)]
    [TestCase("new string('x', -1)", true)]
    [TestCase("new string('x', int.MaxValue)", true)]
    [TestCase("System.Guid.NewGuid()", true)]
    [TestCase("System.Math.Max(1, 2)", false)]
    [TestCase("new System.Text.StringBuilder()", true)]
    [TestCase("System.Environment.TickCount", true)]
    public async Task StrictExternalCallsRequireCatalogCoverage(string call, bool missing)
    {
        ArgumentNullException.ThrowIfNull(call);
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync("class C { object M() => " + call + "; }", null,
            ["SP0066"], profile: "strict");
        var issue = diagnostics.SingleOrDefault(diagnostic => diagnostic.Id == "SP0066");
        Assert.That(issue?.Properties["Reason"], Is.EqualTo(missing ? "MissingExternalSummary" : null));
    }

    [TestCase("return n.HasValue ? n.Value : 0;", false)]
    [TestCase("if (!n.HasValue) return 0; return n.Value;", false)]
    [TestCase("return n.GetValueOrDefault();", false)]
    [TestCase("return n.Value;", true)]
    [TestCase("if (n.HasValue) { n = null; return n.Value; } return 0;", true)]
    public async Task NullableAccessorsRequireEvidenceForValueReads(string body, bool unproved)
    {
        ArgumentNullException.ThrowIfNull(body);
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync("class C { int M(int? n) { " + body + " } }", null,
            ["SP0066"], profile: "strict");
        Assert.That(diagnostics.SingleOrDefault(diagnostic => diagnostic.Id == "SP0066")?.Properties["Reason"],
            Is.EqualTo(unproved ? "ExternalCompletionUnproved" : null));
    }

    [TestCase("string text", "return text.Length;", true)]
    [TestCase("string text", "return \"ok\".Length;", false)]
    [TestCase("string text", "return new int[2].Length;", false)]
    [TestCase("string text", "return text?.Length ?? 0;", false)]
    [TestCase("string text", "if (text is null) return 0; return text.Length;", false)]
    [TestCase("[SharpProof.Attributes.NonNull] string text", "return text.Length;", false)]
    [TestCase("[SharpProof.Attributes.NonNull] string text", "text = null; return text.Length;", true)]
    [TestCase("int[] a", "return a.Length;", true)]
    [TestCase("int[] a", "var values = new int[1]; return values.Length;", false)]
    [TestCase("int[] a", "var values = new int[1]; values = a; return values.Length;", true)]
    public async Task IntrinsicLengthRequiresNonNullReceiver(string parameters, string body, bool unproved)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(body);
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync("class C { int M(" + parameters + ") { " + body + " } }", null,
            ["SP0066"], profile: "strict");
        Assert.That(diagnostics.SingleOrDefault(diagnostic => diagnostic.Id == "SP0066")?.Properties["Reason"],
            Is.EqualTo(unproved ? "ExternalReceiverUnproved" : null));
    }

    [TestCase(false, true, 3, false)]
    [TestCase(true, false, 3, false)]
    [TestCase(true, true, 0, false)]
    [TestCase(true, true, 0, true)]
    [TestCase(false, true, 7, true)]
    public async Task ForkJoinNeedsASelectedResourceClaimAndWorker(bool verify, bool claim, int missing, bool configured)
    {
        var source = "using SharpProof.Attributes; using System.Threading.Tasks; class C { static void Child() {} " +
            (claim ? "[ResourceUpperBound(ResourceMetric.LoopBodyEntries, 1)] " : "") +
            (configured ? "static async Task M() => await " : "static Task M() => ") +
            "Task.WhenAll(Task.Run(() => Child()), Task.Run(() => Child()))" + (configured ? ".ConfigureAwait(false)" : "") + "; }";
        var compilation = AnalyzerTestHost.CreateCompilation(source, ["SP0066"]);
        var options = System.Collections.Immutable.ImmutableDictionary<string, string>.Empty
            .Add("build_property.SharpProofProfile", "strict")
            .Add("build_property._SharpProofCompilerManifestPath", "manifest.json")
            .Add("build_property.SharpProofVerifyPolicy", verify ? "require-proven" : "advisory");
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(compilation, options);
        Assert.That(diagnostics.Count(diagnostic => diagnostic.Id == "SP0066"), Is.EqualTo(missing));
    }

    [TestCase("throw null;", "Refuted")]
    [TestCase("return value ?? throw null;", "Refuted")]
    [TestCase("return default(S).Field;", "Refuted")]
    [TestCase("return (new string[] { value.ToString() })[0];", null)]
    [TestCase("if (value == null) return null; return value!;", null)]
    [TestCase("if (null != value) return value!; return null;", null)]
    [TestCase("if (!(value is null)) return value!; return null;", null)]
    [TestCase("if (value is object) return value!; return null;", "Unknown")]
    [TestCase("if (!(value == null)) return value!; return null;", null)]
    [TestCase("if (!(value == null) != false) return value!; return null;", null)]
    [TestCase("if (!(value == null) == false) return value!; return null;", "Unknown")]
    [TestCase("return (new string[1])[0]!;", "Unknown")]
    [TestCase("return (new string[1])[2];", null)]
    [TestCase("return value!;", "Unknown")]
    [TestCase("if (value is string) return value!; return null;", "Unknown")]
    [TestCase("if (value is string s) return value!; return null;", "Unknown")]
    [TestCase("if (false) return value!; return null;", "Unknown")]
    [TestCase("return default(string)!;", "Refuted")]
    [TestCase("if (value is null) return null; return value!;", null)]
    [TestCase("if (value is not null) return value!; return null;", null)]
    [TestCase("if (value is null) return null; value = null; return value!;", "Unknown")]
    [TestCase("if (value is null) return value!; return null;", "Unknown")]
    [TestCase("return new object()!;", null)]
    [TestCase("return (new string[1])[0];", "Refuted")]
    [TestCase("return new string[] { \"ok\" }[0];", null)]
    [TestCase("return (int)value;", "Unknown")]
    [TestCase("foreach (var item in (value as string)?.ToCharArray()) {} return null;", "Unknown")]
    public async Task StrictBuildRequiresEvidenceAtImplicitNullChecks(string body, string? expected)
    {
        ArgumentNullException.ThrowIfNull(body);
        var source = "#nullable enable\npublic struct S { public string Field; } public class C { public object? Target(object value) { " + body + " } }";
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(source, null, ["SP0065"], profile: "strict");
        var issue = diagnostics.SingleOrDefault(diagnostic => diagnostic.Id == "SP0065");
        Assert.That(issue?.Properties["Status"], Is.EqualTo(expected));
    }

    [Test]
    public async Task UnboundNullSuppressionDoesNotCrashDuringEditing()
    {
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync("class C { string M() => missing!; }", null, ["SP0065"],
            profile: "strict", allowCompilationErrors: true);
        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task GeneratedSchedulingAndOrderingExpressionsRespectTheProjectPolicy()
    {
        const string source = """
            // <auto-generated/>
            using System;
            using System.Threading.Tasks;
            class Generated {
                [STAThread] void M(double x, double[] values, Task work) {
                    work.Wait();
                    if (x < 0.0) Array.Sort(values);
                }
            }
            """;
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(source, null, ["SP0071", "SP0072"], profile: "strict");
        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task FieldInitializerDoesNotBorrowAccessesFromOtherMethods()
    {
        const string source = "using System.Threading.Tasks; class C { static int x; static Task pending = Task.Run(() => x++); void M() { x++; } }";
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(source, null, ["SP0074"], profile: "strict");
        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public async Task AdvisoryProfileDoesNotEnforceStrictNullObligations()
    {
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync("class C { object M(object p) => p!; }", null, ["SP0065"], profile: "advisory");
        Assert.That(diagnostics, Is.Empty);
    }
}
