using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class RefStructArrayMiscLoweringTests
{
    [TestCase("var dates = new[] { start, start.AddMinutes(1) };")]
    [TestCase("System.DateTime[] dates = [start, start.ToLocalTime()];")]
    public void DateTimeArrayEvaluatesMembersAndStoresIntoTheFreshArray(string initializer)
    {
        ArgumentNullException.ThrowIfNull(initializer);

        using var subject = TypedProgramSubject.Create(
            "int Target(System.DateTime start) { " + initializer + " return dates.Length; }",
            admitsUnknownCalls: true
        );
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var stores = instructions.OfType<IrWriteInstruction>().Where(static store => store.Region == IrWriteRegion.Element).ToArray();

        Assert.That(stores, Has.Length.EqualTo(2));
        Assert.That(stores[0].Target, Is.Not.Null);
        Assert.That(stores[1].Target, Is.SameAs(stores[0].Target));
        Assert.That(stores[0].Value, Is.Null);
        Assert.That(stores[1].Value, Is.Null);
        Assert.That(instructions.OfType<IrCallInstruction>(), Is.Not.Empty);
    }

    [Test]
    public void DateTimeArrayInitializerPreservesBoundsFault()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int i) { var dates = new System.DateTime[] { default, default }; return dates[i].Year; }",
            admitsUnknownCalls: true
        );
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(subject.Invoke([2]), Is.TypeOf<IndexOutOfRangeException>());

        var replay = ExecuteWithHavoc(subject, lowering, [2], boolHavoc: false);

        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Exception));
        Assert.That(replay.Exception!.Kind, Is.EqualTo(IrExceptionKind.IndexOutOfRange));
        Assert.That(replay.ConsumedApproximation, Is.False);
    }

    [TestCase("string Target(System.Text.StringBuilder sb, string a, int b) { sb.Append($\"hello {a} = {b}\"); return sb.ToString(); }")]
    [TestCase("string Target(System.Text.StringBuilder sb, string a, int b) { sb.AppendLine($\"{a}: {b:X}\"); return sb.ToString(); }")]
    [TestCase(
        "string Target(System.Text.StringBuilder sb, string a, int b) { sb.Append(System.Globalization.CultureInfo.InvariantCulture, $\"{a}={b}\"); return sb.ToString(); }"
    )]
    [TestCase(
        "string Target(System.Text.StringBuilder sb, string a, int b) { sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $\"{a}={b}\"); return sb.ToString(); }"
    )]
    [TestCase(
        "string Target(System.Text.StringBuilder sb, string? a, string? b) { sb.AppendLine($\"[{a?.ToString() ?? \"-\"}: {(b ?? \"?\").PadRight(3)}]\"); return sb.ToString(); }"
    )]
    [TestCase("string Target(System.Text.StringBuilder sb, int x) { return sb.Append($\"{x}\").AppendLine($\"!\").ToString(); }")]
    [TestCase("string Target(System.Text.StringBuilder sb) { return sb.Append($\"\").ToString(); }")]
    [TestCase(
        "string Target(System.Text.StringBuilder sb, object x) { var h = new System.Text.StringBuilder.AppendInterpolatedStringHandler(0, ((int[][])x)[0][0], sb); return sb.ToString(); }"
    )]
    [TestCase("string Target(System.Text.StringBuilder sb, object x) { sb.Append($\"{((int[][])x)[0][0]}\"); return sb.ToString(); }")]
    [TestCase(
        "string Target(System.Text.StringBuilder sb, object p) { sb.Append(((System.IFormatProvider[][])p)[0][0], $\"a\"); return sb.ToString(); }"
    )]
    [TestCase("string Target(object sb) { (((System.Text.StringBuilder[][])sb)[0][0]).Append($\"a\"); return \"\"; }")]
    public void StringBuilderInterpolatedHandlerCallsLower(string members)
    {
        using var subject = TypedProgramSubject.Create(members, admitsUnknownCalls: true);
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>(), Is.Not.Empty);
    }

    [Test]
    public void StringBuilderInterpolationNullReceiverThrowsNullReference()
    {
        using var subject = TypedProgramSubject.Create(
            "string Target(int x) { System.Text.StringBuilder sb = x == 0 ? null : new System.Text.StringBuilder(); sb.Append($\"\"); return sb.ToString(); }",
            admitsUnknownCalls: true
        );
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var replay = subject.Execute(lowering, [0]);

        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Exception));
    }

    [TestCase(
        "string Target(System.Text.StringBuilder sb, int x) { var h = new System.Text.StringBuilder.AppendInterpolatedStringHandler(0, __refvalue(__makeref(x), int), sb); return sb.ToString(); }"
    )]
    [TestCase("string Target(System.Text.StringBuilder sb, int x) { sb.Append($\"{__refvalue(__makeref(x), int)}\"); return sb.ToString(); }")]
    [TestCase(
        "string Target(System.Text.StringBuilder sb, object p, int n) { sb.Append(((System.IFormatProvider[])p)[__refvalue(__makeref(n), int)], $\"a\"); return sb.ToString(); }"
    )]
    [TestCase("string Target(object sb, int n) { (((System.Text.StringBuilder[])sb)[__refvalue(__makeref(n), int)]).Append($\"a\"); return \"\"; }")]
    public void StringBuilderInterpolationInvalidOrRejectedShapesKeepRefusal(string members)
    {
        using var subject = TypedProgramSubject.Create(members, admitsUnknownCalls: true);

        Assert.That(Lower(subject).IsExact, Is.False);
    }

    [Test]
    public void StringBuilderAcceptsAnExplicitHandlerByReference()
    {
        using var subject = TypedProgramSubject.Create(
            "string Target(System.Text.StringBuilder sb, int x) { var h = new System.Text.StringBuilder.AppendInterpolatedStringHandler(0, 1, sb); sb.Append(ref h); return sb.ToString(); }",
            admitsUnknownCalls: true
        );

        Assert.That(Lower(subject).IsExact, Is.True);
    }

    [Test]
    public void StringBuilderInterpolationRefusedWithoutOpaqueCallsAndInCallee()
    {
        using var direct = TypedProgramSubject.Create(
            "string Target(System.Text.StringBuilder sb, int x) { sb.Append($\"{x}\"); return sb.ToString(); }",
            admitsUnknownCalls: true
        );

        Assert.That(Lower(direct, opaqueCalls: false).IsExact, Is.False);

        using var caller = TypedProgramSubject.Create(
            "string Target(System.Text.StringBuilder sb, int x) => Helper(sb, x); static string Helper(System.Text.StringBuilder sb, int x) { sb.Append($\"{x}\"); return sb.ToString(); }",
            admitsUnknownCalls: true
        );

        Assert.That(Lower(caller).IsExact, Is.True);
    }

    [Test]
    public void StringBuilderThreeArgHandlerCreationEmitsOpaqueCallSnapshot()
    {
        using var subject = TypedProgramSubject.Create(
            "string Target() { var h = new System.Text.StringBuilder.AppendInterpolatedStringHandler(0, 1, null); return \"\"; }",
            admitsUnknownCalls: true
        );
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var call = lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
    }

    [Test]
    public void StringBuilderHandlerCreationPreservesNamedArgumentSourceOrder()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(System.Text.StringBuilder sb, string a, string b) { var h = new System.Text.StringBuilder.AppendInterpolatedStringHandler(stringBuilder: sb, formattedCount: a.GetHashCode(), literalLength: b.Trim().Length); return 0; }",
            admitsUnknownCalls: true
        );
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var calls = lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().ToArray();
        var names = calls.Select(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name)).ToArray();
        Assert.That(names.Last(), Does.Contain("#ctor"));
        var first = Array.FindIndex(names, static name => name.Contains("GetHashCode", StringComparison.Ordinal));
        var second = Array.FindIndex(names, static name => name.Contains("Trim", StringComparison.Ordinal));
        Assert.That(first, Is.GreaterThanOrEqualTo(0));
        Assert.That(second, Is.GreaterThan(first));
        Assert.That(calls.Last().Arguments, Has.Length.EqualTo(3));
    }

    [TestCase("int Target(System.ReadOnlySpan<char> s, int i) { var part = s[..i]; return part.Length; }")]
    [TestCase("int Target(System.ReadOnlySpan<char> s, int i) { var part = s[i..]; return part.Length; }")]
    [TestCase("int Target(System.ReadOnlySpan<char> s, int a, int b) { var part = s[a..b]; return part.Length; }")]
    [TestCase("int Target(System.Span<byte> s, int n) { var part = s[..^n]; return part.Length; }")]
    [TestCase("char Target(System.ReadOnlySpan<char> s) { return s[^1]; }")]
    [TestCase("byte Target(System.Span<byte> s, System.Index idx) { return s[idx]; }")]
    [TestCase("int Target(System.ReadOnlyMemory<byte> m, System.Range r) { return m[r].Length; }")]
    [TestCase("int Target(System.Memory<byte> m, int a) { return m[a..].Length; }")]
    [TestCase("int Target(System.Collections.Generic.List<(int A, int B)> list) { return list[^1].A; }")]
    [TestCase("string Target(System.Collections.Generic.IReadOnlyList<string> list, int n) { return list[^n]; }")]
    [TestCase("System.DateTime Target(System.DateTime[] items) { return items[^1]; }")]
    [TestCase("System.DateTime Target(System.DateTime[] items, System.Index idx) { return items[idx]; }")]
    [TestCase("System.DateTime Target(System.DateTime[] items, int n) { System.Index i = n; return items[i]; }")]
    [TestCase("System.DateTime Target(System.DateTime[] items, int n) { return items[(System.Index)n]; }")]
    [TestCase("int Target(System.Span<System.DateTime> s) { return s[^1].Year; }")]
    [TestCase("int Target(System.ReadOnlySpan<System.DateTime> s) { return s[^1].Year; }")]
    [TestCase("System.DateTime Target(System.Span<System.DateTime> s) { var d = s[^1]; return d; }")]
    [TestCase("int Target(System.DateTime[] items) { return items[^1].Year; }")]
    [TestCase("int Target(System.DateTime[] items) { var d = items[^1]; return d.Year; }")]
    [TestCase("int Target(System.DateTime[][] a, int i) { return a[i..].Length; }")]
    [TestCase("int Target(byte[][][] batches) => batches[1..^1].Length;")]
    [TestCase("long Target(int[][][,] frames) => frames[..^1].LongLength;")]
    [TestCase("int Target(System.ArraySegment<int> seg, int a) { return seg[a..].Count; }")]
    [TestCase(
        "int Target(System.ReadOnlySpan<char> s, int i) { return TakeSpan(s[..i]); } static int TakeSpan(System.ReadOnlySpan<char> x) => x.Length;"
    )]
    [TestCase("int Target(System.ReadOnlySpan<char> s, object x) { return s[..((int[][])x)[0][0]].Length; }")]
    [TestCase("int Target(object x) { return (((System.Collections.Generic.IReadOnlyList<int>[][])x)[0][0])[^1]; }")]
    [TestCase("int Target(System.DateTime[] items, object x) { var d = items[^((int[][])x)[0][0]]; return d.Year; }")]
    [TestCase("int Target(System.DateTime[] items, object x) { var d = items[((System.Index[][])x)[0][0]]; return d.Year; }")]
    [TestCase("int Target(object x) { var d = (((System.DateTime[][][])x)[0][0])[^1]; return d.Year; }")]
    [TestCase("int Target(object x) { return (((System.Collections.Generic.List<int>[][])x)[0][0])[^1]; }")]
    public void ImplicitIndexerReadsLower(string members)
    {
        using var subject = TypedProgramSubject.Create(members, admitsUnknownCalls: true);
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [Test]
    public void StringBuilderStoreReadsLengthBeforeTheValueAndWritesAfterIt()
    {
        using var subject = TypedProgramSubject.Create(
            "char Target(System.Text.StringBuilder s, System.Text.StringBuilder other) => s[^2] = (s = other)[0];",
            admitsUnknownCalls: true
        );
        var lowered = Lower(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var calls = lowered
            .Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrCallInstruction>()
            .Select(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation))
            .ToArray();

        Assert.That(calls, Is.EqualTo(new[] { IrOpaqueCallEffects.Reads, IrOpaqueCallEffects.All, IrOpaqueCallEffects.All }));
    }

    [TestCase("void Target(System.Text.StringBuilder s, char c) { s[^1] = c; }")]
    [TestCase("void Target(System.Text.StringBuilder s, char c) { s[^2] = c; }")]
    [TestCase("void Target(System.Text.StringBuilder s, char c) { s[^1] = c; }", false)]
    [TestCase("void Target(System.Text.StringBuilder s, char c) { s[^2] = c; }", false)]
    [TestCase("void Target(System.Text.StringBuilder s, nint n) { s[^1] = (char)n; }")]
    [TestCase("void Target(System.Text.StringBuilder s, nint n) { s[^1] = (char)(n + 1); }")]
    [TestCase("void Target(System.Text.StringBuilder s, char c) { ((System.Text.StringBuilder)((dynamic)s).GetBuilder(ref s))[^1] = c; }")]
    public void StringBuilderStoreRequiresOpaqueCalls(string member, bool opaqueCalls = true)
    {
        using var subject = TypedProgramSubject.Create(member, admitsUnknownCalls: true);

        Assert.That(Lower(subject, opaqueCalls).IsExact, Is.EqualTo(opaqueCalls));
    }

    [TestCase("void Target(System.Text.StringBuilder s, int n, char c) { s[^n] = c; }")]
    [TestCase("void Target(System.Text.StringBuilder s, char c) { s[^-1] = c; }")]
    [TestCase(
        "void Target(Custom s, char c) { s[^1] = c; } public sealed class Custom { public int Length => 1; public char this[int i] { get => 'a'; set { } } }"
    )]
    [TestCase(
        "void Target(Custom s, int n, int v) { s[^n] = v; } public sealed class Custom { public int Count => 1; public int this[int i] { get => i; set { } } }"
    )]
    public void ImplicitIndexerStoreLowersGeneralReceiversAndOffsets(string member)
    {
        using var subject = TypedProgramSubject.Create(member, admitsUnknownCalls: true);

        Assert.That(Lower(subject).IsExact, Is.True);
    }

    [Test]
    public void CustomImplicitIndexerStoreModelsLengthAndSetterWithAllEffects()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(Custom s, int n, int v) => s[^n] = v; public sealed class Custom { public int Count => 1; public int this[int i] { get => i; set { } } }",
            admitsUnknownCalls: true
        );
        var lowered = Lower(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var calls = lowered
            .Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrCallInstruction>()
            .Select(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation))
            .ToArray();

        Assert.That(calls, Is.EqualTo(new[] { IrOpaqueCallEffects.All, IrOpaqueCallEffects.All }));
    }

    [TestCase("void Target(System.Text.StringBuilder s, nint? n) { s[^1] = (char)(n + 1); }")]
    [TestCase(
        "void Target(MutableBox b, int v) { b[^1] = v; } public struct MutableBox { public int X; public int Count => X; public int this[int i] { get => i; set { X = value; } } }"
    )]
    public void StringBuilderStoreRefusesUnsupportedForms(string member)
    {
        using var subject = TypedProgramSubject.Create(member, admitsUnknownCalls: true);

        Assert.That(Lower(subject).IsExact, Is.False);
    }

    [TestCase("string", "(1 / zero).ToString()")]
    [TestCase("int", "1 / zero")]
    public void LastArrayAdditionChecksTheLocationBeforeTheValue(string element, string value)
    {
        using var subject = TypedProgramSubject.Create(
            "void Target(int n, int zero) { " + element + "[] items = n < 0 ? null : new " + element + "[n]; items[^1] += " + value + "; }",
            admitsUnknownCalls: true
        );
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(ExecuteWithHavoc(subject, lowering, [-1, 0], false).Exception!.Kind, Is.EqualTo(IrExceptionKind.NullReference));
        Assert.That(ExecuteWithHavoc(subject, lowering, [0, 0], false).Exception!.Kind, Is.EqualTo(IrExceptionKind.IndexOutOfRange));
        Assert.That(ExecuteWithHavoc(subject, lowering, [1, 0], false).Exception!.Kind, Is.EqualTo(IrExceptionKind.DivideByZero));
    }

    [Test]
    public void LastArrayAdditionKeepsTheOriginalReceiverAndValue()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int n) { int[] a = new int[2]; a[0] = 2; a[1] = 3; var saved = a; a[^1] += (a = new int[n]).Length; return saved[1] * 10 + saved[0]; }",
            admitsUnknownCalls: true
        );
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(ExecuteWithHavoc(subject, lowering, [4], false).ReturnValue!.Integer, Is.EqualTo(72));
    }

    [Test]
    public void LastArrayAdditionChecksForOverflow()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int n) { int[] a = new int[1]; a[0] = n; return checked(a[^1] += 1); }",
            admitsUnknownCalls: true
        );
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(ExecuteWithHavoc(subject, lowering, [int.MaxValue], false).Exception!.Kind, Is.EqualTo(IrExceptionKind.Overflow));
        Assert.That(ExecuteWithHavoc(subject, lowering, [4], false).ReturnValue!.Integer, Is.EqualTo(5));
    }

    [TestCase("void Target(int[] a) { a[^2] += 1; }")]
    [TestCase("void Target(int[] a) { a[^1] -= 1; }")]
    [TestCase("void Target(int[] a, int n) { a[^n] += 1; }")]
    public void FromEndArrayUpdatesLower(string members)
    {
        using var subject = TypedProgramSubject.Create(members, admitsUnknownCalls: true);
        var lowering = Lower(subject);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [Test]
    public void FromEndLocationsRetainTheOldValueAcrossReceiverReplacement()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int n) { var a = new[] { 5, 7 }; var saved = a; a[^(n++)] *= (a = new int[3]).Length; return saved[0] * 10 + n; }",
            admitsUnknownCalls: true
        );
        Assert.That(subject.Invoke([2]), Is.EqualTo(153));
        var lowering = Lower(subject);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var result = subject.Execute(lowering, [2]);
        Assert.That(result.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(result.ReturnValue!.Integer, Is.EqualTo(153));
    }

    [TestCase("a[^2] += 1; return a[0] * 10 + a[1];", false, 67)]
    [TestCase("a[^1] -= 2; return a[0] * 10 + a[1];", false, 55)]
    [TestCase("a[^n]++; return a[^n];", false, 6)]
    [TestCase("int old = a[^n]--; return old * 100 + a[0] * 10 + n;", false, 542)]
    [TestCase("a[^(n++)] ^= flag ? (a[0] = 9) : 1; return a[0] * 10 + n;", true, 123)]
    [TestCase("a[^(n++)] ^= flag ? (a[0] = 9) : 1; return a[0] * 10 + n;", false, 43)]
    public void FromEndUpdatesUseTheEvaluatedLocation(string body, bool flag, int expected)
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(bool flag, int n) { var a = new[] { 5, 7 }; " + body + " }",
            admitsUnknownCalls: true
        );
        Assert.That(subject.Invoke([flag, 2]), Is.EqualTo(expected));
        var lowering = Lower(subject);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var result = subject.Execute(lowering, [flag, 2]);
        Assert.That(result.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(result.ConsumedApproximation, Is.False);
        Assert.That(result.ReturnValue!.Integer, Is.EqualTo(expected));
    }

    [TestCase("values[^(offset++)] += ++effects;", true, 1)]
    [TestCase("values[^(offset++)] = ++effects;", true, 1)]
    [TestCase("values[^(offset++)] += ++effects;", false, 0)]
    [TestCase("values[^(offset++)] = ++effects;", false, 0)]
    [TestCase("values[^(offset++)] ^= missing ? 1 : (effects = 2);", false, 2)]
    [TestCase("values[^(offset++)] = missing ? 1 : (effects = 2);", false, 2)]
    public void FromEndLocationFaultsRespectOperandOrder(string statement, bool missing, int offset)
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(bool missing, int offset) { int effects = 0; int[] values = missing ? null : new[] { 4 }; " +
            "try { " + statement + " } catch (System.NullReferenceException) { return 100 + 10 * effects + offset; } " +
            "catch (System.IndexOutOfRangeException) { return 200 + 10 * effects + offset; } return -1; }",
            admitsUnknownCalls: true
        );
        var runtime = (int)subject.Invoke([missing, offset])!;
        var lowering = Lower(subject);
        Assert.That(lowering.IsExact, Is.True, $"CLR returned {runtime} with {lowering.Classification.Abstention}");
        var result = subject.Execute(lowering, [missing, offset]);
        Assert.That(result.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(result.ReturnValue!.Integer, Is.EqualTo(runtime));
    }

    [TestCase("^offset", -1)]
    [TestCase("^offset", 0)]
    [TestCase("^offset", 3)]
    [TestCase("^offset", int.MinValue)]
    [TestCase("^offset", int.MaxValue)]
    [TestCase("(System.Index)offset", -1)]
    [TestCase("(System.Index)offset", 2)]
    public void InvalidArrayOffsetsPreserveTheRuntimeFault(string index, int offset)
    {
        using var subject = TypedProgramSubject.Create(
            "void Target(int offset) { var values = new[] { 5, 7 }; values[" + index + "]--; }",
            admitsUnknownCalls: true
        );
        var runtime = (Exception)subject.Invoke([offset])!;
        var lowering = Lower(subject);
        Assert.That(lowering.IsExact, Is.True, $"CLR threw {runtime.GetType().Name} with {lowering.Classification.Abstention}");
        var result = subject.Execute(lowering, [offset]);
        Assert.That(result.Status, Is.EqualTo(IrProgramExecutionStatus.Exception));
        Assert.That(IrExceptionKindFacts.MetadataName(result.Exception!.Kind), Is.EqualTo(runtime.GetType().FullName));
    }

    [Test]
    public void ImplicitArrayIndexFromEndThrowsNullAndBoundsFaults()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int x, int n) { System.DateTime[] items = x == 0 ? null : new System.DateTime[1]; var d = items[^n]; return 1; }",
            admitsUnknownCalls: true
        );
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(subject.Execute(lowering, [0, 1]).Status, Is.EqualTo(IrProgramExecutionStatus.Exception));
        Assert.That(subject.Execute(lowering, [1, 0]).Status, Is.EqualTo(IrProgramExecutionStatus.Exception));
        Assert.That(subject.Execute(lowering, [1, 2]).Status, Is.EqualTo(IrProgramExecutionStatus.Exception));
    }

    [TestCase("void Target(System.Span<byte> s) { Take(ref s[^1]); } static void Take(ref byte b) { }")]
    [TestCase("void Target(System.Span<Counter> s) { s[^1].N = 1; } public struct Counter { public int N; }")]
    [TestCase("void Target(System.Span<Counter> s) { s[^1].Bump(); } public struct Counter { public int N; public void Bump() { N++; } }")]
    [TestCase("int Target(System.Span<Counter> s) { ref int r = ref s[^1].N; return r; } public struct Counter { public int N; }")]
    [TestCase("int Target(System.DateTime[] items) { ref var d = ref items[^1]; return d.Year; }")]
    [TestCase("int Target(System.ReadOnlySpan<char> s, int x) { return s[..__refvalue(__makeref(x), int)].Length; }")]
    [TestCase("int Target(object x, int n) { return (((System.Collections.Generic.List<int>[])x)[__refvalue(__makeref(n), int)])[^1]; }")]
    [TestCase("int Target(object x, int n) { return (((System.Collections.Generic.IReadOnlyList<int>[])x)[__refvalue(__makeref(n), int)])[^1]; }")]
    [TestCase("int Target(System.DateTime[] items, int x) { var d = items[^__refvalue(__makeref(x), int)]; return d.Year; }")]
    [TestCase("int Target(System.DateTime[] items, object x, int n) { var d = items[((System.Index[])x)[__refvalue(__makeref(n), int)]]; return d.Year; }")]
    [TestCase("int Target(object x, int n) { var d = (((System.DateTime[][])x)[__refvalue(__makeref(n), int)])[^1]; return d.Year; }")]
    [TestCase(
        "int Target(MutableBox b) { return b[^1]; } public struct MutableBox { public int X; public int Count => X; public int this[int i] => i; }"
    )]
    [TestCase(
        "int Target(ReadOnlyLengthBox b) { return b[^1]; } public struct ReadOnlyLengthBox { public int X; public readonly int Count => 1; public int this[int i] => X + i; }"
    )]
    public void ImplicitIndexerRefusedShapesStayClosed(string members)
    {
        using var subject = TypedProgramSubject.Create(members, admitsUnknownCalls: true);

        Assert.That(Lower(subject).IsExact, Is.False);
    }

    [TestCase("System.DateTime Target(object o) { return (System.DateTime)o; }")]
    [TestCase("System.DateTime Target(object o) { return (System.DateTime)(object)((int[][])o)[0][0]; }")]
    [TestCase("System.DateTime? Target(object o) { return (System.DateTime?)o; }")]
    [TestCase("double Target(object o) { return (double)o; }")]
    [TestCase("double? Target(object o) { return (double?)o; }")]
    [TestCase("decimal Target(object o) { return (decimal)o; }")]
    [TestCase("System.Guid Target(object o) { return (System.Guid)o; }")]
    [TestCase(
        "System.Collections.Generic.KeyValuePair<TKey, TValue> Target<TKey, TValue>(object o) { return (System.Collections.Generic.KeyValuePair<TKey, TValue>)o; }"
    )]
    [TestCase("int Target(System.DateTime[] dates) { int c = 0; foreach (var d in dates) { c += d.Year; } return c; }")]
    [TestCase("int Target(double[] values) { int c = 0; foreach (var v in values) { if (v > 0) c++; } return c; }")]
    [TestCase("int Target((int A, string B)[] pairs) { int c = 0; foreach (var p in pairs) { c += p.A; } return c; }")]
    [TestCase("double?[] Target(double? t1, double? t2, double? t3, double? t4) => new[] { t1, t2, t3, t4 };")]
    [TestCase("System.DateTime?[] Target(System.DateTime? a, System.DateTime? b) => new[] { a, b };")]
    [TestCase("int?[] Target(int? a, int? b, int? c) => new[] { a, b, c };")]
    [TestCase("int Target<T>(T? item) where T : unmanaged => new[] { item }.Length;")]
    [TestCase("int Target<T>(T? item) where T : struct => new[] { item }.Length;")]
    [TestCase("int Target(Cell? item) => new[] { item }.Length; public struct Cell { public object Value; }")]
    [TestCase("int Target(int? item) => new int?[,] { { item } }.Length;")]
    public void UnmodeledStructUnboxingAndForEachLower(string members)
    {
        using var subject = TypedProgramSubject.Create(members, admitsUnknownCalls: true);
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [TestCase("int Target(int?[] items) { int?[] values = [.. items]; return values.Length; }", false)]
    public void NullableArrayInitializersPreserveStorageBoundaries(string members, bool opaqueCalls = true)
    {
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members, admitsUnknownCalls: true);

        Assert.That(Lower(subject, opaqueCalls).IsExact, Is.False);
    }

    [Test]
    public void OpaqueStructUnboxingModelsNullAndInvalidCastFaults()
    {
        using var nonNullable = TypedProgramSubject.Create(
            "System.DateTime Target(int x) { object o = x == 0 ? null : x > 0 ? new object() : (object)x; return (System.DateTime)o; }",
            admitsUnknownCalls: true
        );
        var lowering = Lower(nonNullable);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(nonNullable.Execute(lowering, [0]).Status, Is.EqualTo(IrProgramExecutionStatus.Exception));
        Assert.That(nonNullable.Execute(lowering, [1]).Status, Is.EqualTo(IrProgramExecutionStatus.Exception));
        Assert.That(nonNullable.Execute(lowering, [-1]).Status, Is.EqualTo(IrProgramExecutionStatus.Exception));

        using var nullable = TypedProgramSubject.Create(
            "System.DateTime? Target(int x) { object o = x == 0 ? null : new object(); return (System.DateTime?)o; }",
            admitsUnknownCalls: true
        );
        var nullableLowering = Lower(nullable);

        Assert.That(nullableLowering.IsExact, Is.True, nullableLowering.Classification.Abstention.ToString());
        Assert.That(ExecuteWithHavoc(nullable, nullableLowering, [0], false).Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(ExecuteWithHavoc(nullable, nullableLowering, [1], false).Status, Is.EqualTo(IrProgramExecutionStatus.Exception));
    }

    [Test]
    public void OpaqueStructUnboxingRefusesWithoutOpaqueCallsAndRejectedOperand()
    {
        using var subject = TypedProgramSubject.Create(
            "System.DateTime Target(object o) { return (System.DateTime)o; }",
            admitsUnknownCalls: true
        );

        Assert.That(Lower(subject, opaqueCalls: false).IsExact, Is.False);

        using var rejected = TypedProgramSubject.Create(
            "System.DateTime Target(int x) { return (System.DateTime)(object)__refvalue(__makeref(x), int); }",
            admitsUnknownCalls: true
        );

        Assert.That(Lower(rejected).IsExact, Is.False);
    }

    [TestCase(
        "byte[] Target() { var buf = new byte[4]; System.Security.Cryptography.CryptographicOperations.ZeroMemory(buf); return buf; }"
    )]
    [TestCase("int Target(byte[] buf) { System.ReadOnlySpan<byte> ro = buf; return ro.Length; }")]
    [TestCase("int Target(byte[] buf) { System.Span<byte> s = buf; System.ReadOnlySpan<byte> ro = s; return ro.Length; }")]
    [TestCase("System.ReadOnlySpan<string> Target(int n) { var a = new string[n]; return a; }")]
    [TestCase("int Target(object[] a) { System.Span<object> s = a; return s.Length; }")]
    [TestCase("int Target(byte[] buf) { return Consume(buf); } static int Consume(System.Span<byte> s) => s.Length;")]
    [TestCase("int Target(byte[] buf) { return Consume(buf); } static int Consume(System.ReadOnlySpan<byte> s) => s.Length;")]
    [TestCase("int Target(System.Span<byte> s) { return Consume(s); } static int Consume(System.ReadOnlySpan<byte> ro) => ro.Length;")]
    [TestCase(
        "int Target(byte[] buf) { return Holder.Consume(buf); } struct Holder { public static int Consume(System.ReadOnlySpan<byte> s) => s.Length; }"
    )]
    public void ArrayAndSpanImplicitConversionsLower(string members)
    {
        using var subject = TypedProgramSubject.Create(members, admitsUnknownCalls: true);
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [Test]
    public void ArrayAndSpanConversionsLowerInCSharp14Preview()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(byte[] buf) { System.Span<byte> s = buf; System.ReadOnlySpan<byte> ro = s; System.ReadOnlySpan<byte> ro2 = buf; return ro.Length + ro2.Length; }",
            languageVersion: Microsoft.CodeAnalysis.CSharp.LanguageVersion.Preview,
            admitsUnknownCalls: true
        );
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [Test]
    public void CovariantArrayToMutableSpanEmitsPossibleFaultAndNullDoesNotThrow()
    {
        using var subject = TypedProgramSubject.Create(
            "void Target(int x) { object[] a = x == 0 ? null : new object[1]; System.Span<object> s = a; }",
            admitsUnknownCalls: true
        );
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(ExecuteWithHavoc(subject, lowering, [0], true).Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(ExecuteWithHavoc(subject, lowering, [1], true).Status, Is.EqualTo(IrProgramExecutionStatus.Exception));
    }

    private static IrProgramExecutionResult ExecuteWithHavoc(
        TypedProgramSubject subject,
        FrontendProgramLoweringResult lowering,
        int[] inputs,
        bool boolHavoc
    )
    {
        var bindings = ImmutableDictionaryCapture.Create(
            subject.Context.Parameters,
            binding => binding.Entry,
            binding => subject.Factory.CreateIntegerValue(inputs[binding.Parameter.Ordinal])
        );
        var options = new IrProgramReplayOptions(request =>
        {
            var type = subject.Factory.GetVariableInfo(request.Variable).Type;
            var info = subject.Factory.GetTypeInfo(type);
            return info.Kind == IrTypeKind.Boolean
                ? subject.Factory.CreateBooleanValue(boolHavoc)
                : info.CreateDefaultValue(subject.Factory);
        });
        return new IrProgramInterpreter(subject.Factory).Execute(
            lowering.Program,
            bindings,
            1000,
            options,
            TestContext.CurrentContext.CancellationToken
        );
    }

    [TestCase("int Target(byte[] buf) { System.ReadOnlySpan<byte> ro = buf; return ro.Length; }", false)]
    [TestCase("int Target(object o, int n) { System.Span<byte> s = ((byte[][])o)[__refvalue(__makeref(n), int)]; return s.Length; }", true)]
    public void ArraySpanConversionRefusedShapes(string members, bool opaqueCalls)
    {
        using var subject = TypedProgramSubject.Create(members, admitsUnknownCalls: true);

        Assert.That(Lower(subject, opaqueCalls: opaqueCalls).IsExact, Is.False);
    }

    [TestCase("int Target(Box b) => b.GetCounter().N; public struct Counter { public int N; } public sealed class Box { Counter _c; public ref Counter GetCounter() => ref _c; }")]
    [TestCase("int Target(Box b) => b.GetCounter().Read(); public struct Counter { public int N; public readonly int Read() => N; } public sealed class Box { Counter _c; public ref Counter GetCounter() => ref _c; }")]
    [TestCase("int Target(Box b) => b.GetReadOnlyCounter().N; public struct Counter { public int N; } public sealed class Box { Counter _c; public ref readonly Counter GetReadOnlyCounter() => ref _c; }")]
    public void RefReturnStructValueCopyUsesLower(string members)
    {
        using var subject = TypedProgramSubject.Create(members, admitsUnknownCalls: true);
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [TestCase("void Target(Box b) { b.GetCounter().Bump(); } public struct Counter { public int N; public void Bump() { N++; } } public sealed class Box { Counter _c; public ref Counter GetCounter() => ref _c; }")]
    [TestCase("void Target(Box b) { b.GetCounter().N = 1; } public struct Counter { public int N; } public sealed class Box { Counter _c; public ref Counter GetCounter() => ref _c; }")]
    public void RefReturnStructMutatingUsesStayRejected(string members)
    {
        using var subject = TypedProgramSubject.Create(members, admitsUnknownCalls: true);

        Assert.That(Lower(subject).IsExact, Is.False);
    }

    private static FrontendProgramLoweringResult Lower(TypedProgramSubject subject, bool opaqueCalls = true)
    {
        subject.Context.AdmitsReferenceParameters = true;
        return subject.LowerSourceCalls(false, opaqueCalls: opaqueCalls);
    }
}
