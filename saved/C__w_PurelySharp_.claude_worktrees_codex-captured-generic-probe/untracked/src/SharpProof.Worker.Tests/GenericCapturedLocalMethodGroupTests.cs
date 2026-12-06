using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class GenericCapturedLocalMethodGroupTests
{
    [TestCase("[DoesNotThrow] public static System.Func<int> M(System.Func<int> value) { int Local() => value(); return Local; }")]
    [TestCase("[EnforcePure] public static System.Func<T, T> M<T>(System.Func<T, T> value) where T : class { T Local(T item) => value(item); return Local; }")]
    public async Task ConversionDoesNotInvokeCapturedDelegate(string member)
    {
        var result = await ResultAsync(member);
        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("[DoesNotThrow] public static int M(System.Func<int> value) { int Local() => value(); System.Func<int> callback = Local; return callback(); }")]
    [TestCase("[EnforcePure] public static T M<T>(System.Func<T, T> value, T item) where T : class { T Local(T input) => value(input); System.Func<T, T> callback = Local; return callback(item); }")]
    [TestCase("[ZeroAllocations] public static System.Func<T> M<T>(System.Func<T> value) where T : class { T Local() => value(); return Local; }")]
    [TestCase("[ZeroAllocations] public static bool M(System.Func<int> value, bool take) { Contract.Requires(!take); if (take) { int Local() => value(); System.Func<int> callback = Local; System.GC.KeepAlive(callback); } return take; }")]
    public async Task InvocationAndFrameAllocationCannotBeProvenSafe(string member)
    {
        var result = await ResultAsync(member);
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("public static bool M(System.Func<int> value) { Contract.Requires(value != null); Contract.Ensures(Contract.Result<bool>()); int Local() => value(); System.Func<int> callback = Local; Tamper(callback); return value != null; }")]
    [TestCase("public static bool M<T>(System.Func<T> value) where T : class { Contract.Requires(value != null); Contract.Ensures(Contract.Result<bool>()); T Local() => value(); System.Func<T> callback = Local; Tamper(callback); return value != null; }")]
    [TestCase("public static bool M(System.Func<int> value, System.Action<System.Func<int>> hook) { Contract.Requires(value != null && hook != null); Contract.Ensures(Contract.Result<bool>()); int Local() => value(); System.Func<int> callback = Local; hook(callback); return value != null; }")]
    [TestCase("public static bool M<T>(System.Func<T> value, System.Action<System.Func<T>> hook) where T : class { Contract.Requires(value != null && hook != null); Contract.Ensures(Contract.Result<bool>()); T Local() => value(); System.Func<T> callback = Local; hook(callback); return value != null; }")]
    [TestCase("public static bool M(System.Func<int> value) { Contract.Requires(value != null); Contract.Ensures(Contract.Result<bool>()); return Source(value); } static bool Source(System.Func<int> value) { int Local() => value(); System.Func<int> callback = Local; Tamper(callback); return value != null; }")]
    [TestCase("public static System.Func<int> M(System.Func<int> value) { Contract.Ensures(object.ReferenceEquals(Contract.Result<System.Func<int>>(), value)); return Source(value); } static System.Func<int> Source(System.Func<int> value) { int Local() => value(); System.Func<int> callback = Local; Tamper(callback); return value; }")]
    [TestCase("public static bool M(System.Action<string> value, System.Action<object> replacement) { Contract.Requires(value != null && replacement != null); Contract.Ensures(Contract.Result<bool>()); System.Action<string> before = value; void Local(string item) => value(item); System.Action<string> callback = Local; Replace(callback, replacement); return object.ReferenceEquals(value, before); }")]
    [TestCase("[DoesNotThrow] public static int M(System.Func<int> value) { Contract.Requires(value != null); return Source(value); } static int Source(System.Func<int> value) { int Local() => value(); System.Func<int> callback = Local; Tamper(callback); return value(); }")]
    public async Task UnknownCallsCanReplaceCapturedDelegateCells(string member)
    {
        var result = await ResultAsync(member);
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("public static string M(string value) { Contract.Requires(value != null); Contract.Ensures(Contract.Result<string>() == Contract.Old(value)); int Local() => value.Length; System.Func<int> callback = Local; string saved = value; TamperString(callback); return saved; }")]
    [TestCase("public static string M(string value) { Contract.Ensures(Contract.Result<string>() == \"after\"); int Local() => value.Length; System.Func<int> callback = Local; TamperString(callback); value = \"after\"; return value; }")]
    public async Task CapturedStringEntryAndOwnerWritesRemainUnsupported(string member)
    {
        var result = await ResultAsync(member);
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task UnknownHookCanMutateACopiedCapturedString()
    {
        const string member = "public static bool M(string value, System.Action<System.Action> hook) { " +
            "Contract.Requires(value == \"aaaa\" && hook != null); Contract.Ensures(Contract.Result<bool>()); " +
            "string copy = value; void Local() => System.GC.KeepAlive(value); System.Action callback = Local; " +
            "hook(callback); return copy == \"aaaa\"; }";
        var result = await ResultAsync(member);
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task UnknownHookCanMutateAnUnrelatedAliasedString()
    {
        const string member = "public static bool M(System.Func<int> value, string text, System.Action<System.Func<int>> hook) { " +
            "Contract.Requires(value != null && text == \"aaaa\" && hook != null); Contract.Ensures(Contract.Result<bool>()); " +
            "string copy = text; int Local() => value(); System.Func<int> callback = Local; " +
            "hook(callback); return copy == \"aaaa\"; }";
        var result = await ResultAsync(member);
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task UnknownHookCanMutateAnInternedStringLiteral()
    {
        const string member = "public static bool M(System.Func<int> value, System.Action<System.Func<int>> hook) { " +
            "Contract.Requires(hook != null); Contract.Ensures(Contract.Result<bool>()); " +
            "string text = \"SharpProof_intern_probe_851c4d24\"; int Local() => value(); System.Func<int> callback = Local; " +
            "hook(callback); return text[0] == 'S'; }";
        var result = await ResultAsync(member);
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task EntryLengthSnapshotRemainsKnownAfterUnknownHook()
    {
        const string member = "public static int M(System.Func<int> value, string text, System.Action<System.Func<int>> hook) { " +
            "Contract.Requires(text != null && text.Length == 4 && hook != null); Contract.Ensures(Contract.Old(text.Length) == 4); " +
            "int Local() => value(); System.Func<int> callback = Local; hook(callback); return 0; }";
        var result = await ResultAsync(member);
        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("public static bool M(System.Func<int> value) { Contract.Requires(value != null); Contract.Ensures(Contract.Result<bool>()); int Local() => value(); System.Func<int> callback = Local; return value != null; }")]
    [TestCase("public static bool M(System.Func<int> value) { Contract.Requires(value != null); Contract.Ensures(Contract.Result<bool>()); return Source(value); } static bool Source(System.Func<int> value) { int Local() => value(); System.Func<int> callback = Local; return value != null; }")]
    public async Task CapturedDelegateRemainsKnownWithoutAWrite(string member)
    {
        var result = await ResultAsync(member);
        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("public static bool M<T, U>(System.Func<T> first, System.Func<U> second) where T : class where U : class { Contract.Requires(first != null && second != null); Contract.Ensures(Contract.Result<bool>()); T Local() => first(); System.Func<T> callback = Local; return !object.ReferenceEquals(first, second); }")]
    [TestCase("public static bool M(System.Func<string> first, System.Func<object> second) { Contract.Requires(first != null && second != null); Contract.Ensures(Contract.Result<bool>()); string Local() => first(); System.Func<string> callback = Local; return !object.ReferenceEquals(first, second); }")]
    public async Task OpenAndVariantDelegateReferencesCanAlias(string member)
    {
        var result = await ResultAsync(member);
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task DelegateArrayStoreKeepsRuntimeVarianceCheck()
    {
        const string member = "[DoesNotThrow] public static void M(System.Func<object>[] values, System.Func<object> value) { " +
            "Contract.Requires(values != null && values.Length > 0 && value != null); object Local() => value(); " +
            "System.Func<object> callback = Local; values[0] = value; }";
        var result = await ResultAsync(member);
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task DelegateEqualityCannotBeTreatedAsReferenceEquality()
    {
        const string member = "public static bool M(System.Func<int> value) { Contract.Ensures(!Contract.Result<bool>()); " +
            "int Local() => value(); System.Func<int> callback = Local; System.Action first = new System.Action(Empty); " +
            "System.Action second = new System.Action(Empty); return first == second; }";
        var result = await ResultAsync(member);
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public void DistinctDelegatesCanHaveEqualInvocationLists()
    {
        Action first = new(Empty);
        Action second = new(Empty);
        Assert.That(ReferenceEquals(first, second), Is.False);
        Assert.That(first == second, Is.True);
    }

    private static void Empty() { }

    [TestCase(false)]
    [TestCase(true)]
    public void EmittedUnknownHookCanMutateAnInternedStringLiteral(bool release)
    {
        const string source = "public static class Subject { " +
            "public static string Literal => \"SharpProof_intern_probe_851c4d24\"; " +
            "public static bool M(System.Func<int> value, System.Action<System.Func<int>> hook) { " +
            "string text = \"SharpProof_intern_probe_851c4d24\"; int Local() => value(); System.Func<int> callback = Local; " +
            "hook(callback); return text[0] == 'S'; } }";
        var compilation = TestCompilation.CreateExact("GenericCapturedInternedStringOracle", [("Subject.cs", source)]);
        compilation = compilation.WithOptions(compilation.Options.WithOptimizationLevel(
            release ? OptimizationLevel.Release : OptimizationLevel.Debug));
        using var image = new MemoryStream();
        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("GenericCapturedInternedStringOracle", isCollectible: true);
        try
        {
            var subject = runtime.LoadFromStream(image).GetType("Subject")!;
            var method = subject.GetMethod("M")!.CreateDelegate<Func<Func<int>, Action<Func<int>>, bool>>();
            var text = (string)subject.GetProperty("Literal")!.GetValue(null)!;
            var character = typeof(string).GetField("_firstChar", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert.That(character, Is.Not.Null);
            try
            {
                Assert.That(text[0], Is.EqualTo('S'));
                Action<Func<int>> mutate = _ => character!.SetValue(text, 'X');
                Assert.That(method(static () => 1, mutate), Is.False);
            }
            finally { character!.SetValue(text, 'S'); }
        }
        finally { runtime.Unload(); }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void EmittedUnknownHookCanMutateAnUnrelatedAliasedString(bool release)
    {
        const string source = "public static class Subject { " +
            "public static bool M(System.Func<int> value, string text, System.Action<System.Func<int>> hook) { " +
            "string copy = text; int Local() => value(); System.Func<int> callback = Local; " +
            "hook(callback); return copy == \"aaaa\"; } }";
        var compilation = TestCompilation.CreateExact("GenericCapturedStringAliasOracle", [("Subject.cs", source)]);
        compilation = compilation.WithOptions(compilation.Options.WithOptimizationLevel(
            release ? OptimizationLevel.Release : OptimizationLevel.Debug));
        using var image = new MemoryStream();
        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("GenericCapturedStringAliasOracle", isCollectible: true);
        try
        {
            var subject = runtime.LoadFromStream(image).GetType("Subject")!;
            var method = subject.GetMethod("M")!.CreateDelegate<Func<Func<int>, string, Action<Func<int>>, bool>>();
            var text = new string('a', 4);
            var character = typeof(string).GetField("_firstChar", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert.That(character, Is.Not.Null);
            Action<Func<int>> mutate = _ => character!.SetValue(text, 'b');
            Assert.That(method(static () => 1, text, mutate), Is.False);
        }
        finally { runtime.Unload(); }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void EmittedCaptureAllowsNullAndReflectionChangesTheSharedSlot(bool release)
    {
        const string source = "public static class Subject { public static System.Func<int> Wrap(System.Func<int> value) { int Local() => value(); return Local; } " +
            "public static bool Change(System.Func<int> value) { int Local() => value(); System.Func<int> callback = Local; " +
            "foreach (var field in callback.Target!.GetType().GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)) " +
            "{ if (typeof(System.Delegate).IsAssignableFrom(field.FieldType)) field.SetValue(callback.Target, null); } return value == null; } " +
            "public static bool ChangeVariant(System.Action<string> value, System.Action<object> replacement) { void Local(string item) => value(item); System.Action<string> callback = Local; " +
            "foreach (var field in callback.Target!.GetType().GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)) " +
            "{ if (field.FieldType.IsInstanceOfType(replacement)) field.SetValue(callback.Target, replacement); } return object.ReferenceEquals(value, replacement); } }";
        var compilation = TestCompilation.CreateExact("GenericCapturedLocalOracle", [("Subject.cs", source)]);
        compilation = compilation.WithOptions(compilation.Options.WithOptimizationLevel(
            release ? OptimizationLevel.Release : OptimizationLevel.Debug));
        using var image = new MemoryStream();
        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("GenericCapturedLocalOracle", isCollectible: true);
        try
        {
            var subject = runtime.LoadFromStream(image).GetType("Subject")!;
            var wrap = subject.GetMethod("Wrap")!.CreateDelegate<Func<Func<int>?, Func<int>>>();
            var change = subject.GetMethod("Change")!.CreateDelegate<Func<Func<int>, bool>>();
            var changeVariant = subject.GetMethod("ChangeVariant")!.CreateDelegate<Func<Action<string>, Action<object>, bool>>();
            var callback = wrap(null);
            Assert.That((object)callback, Is.Not.Null);
            Assert.Throws<NullReferenceException>((Action)(() => { _ = callback(); }));
            Assert.That(change(static () => 1), Is.True);
            Assert.That(changeVariant(static _ => { }, static _ => { }), Is.True);
        }
        finally { runtime.Unload(); }
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);
        const string prefix = "using SharpProof.Attributes; public static class C { static void Empty() { } " +
            "static void Tamper(System.Delegate callback) { foreach (var field in callback.Target!.GetType().GetFields(" +
            "System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)) " +
            "{ if (typeof(System.Delegate).IsAssignableFrom(field.FieldType)) field.SetValue(callback.Target, null); } } " +
            "static void TamperString(System.Delegate callback) { foreach (var field in callback.Target!.GetType().GetFields(" +
            "System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)) " +
            "{ if (field.FieldType == typeof(string)) field.SetValue(callback.Target, null); } } " +
            "static void Replace(System.Delegate callback, System.Delegate replacement) { foreach (var field in callback.Target!.GetType().GetFields(" +
            "System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)) " +
            "{ if (field.FieldType.IsInstanceOfType(replacement)) field.SetValue(callback.Target, replacement); } } ";
        using var project = new ShadowTestProject(prefix + member + " }");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static claim => claim.CallableId.Contains("C.M", StringComparison.Ordinal) &&
            claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect);
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
