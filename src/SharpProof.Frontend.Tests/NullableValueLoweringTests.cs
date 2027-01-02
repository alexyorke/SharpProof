using NUnit.Framework;
using SharpProof.Compiler.Semantics;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class NullableValueLoweringTests
{
    [TestCase("string Target(bool present) => (present ? new Request() : null)?.Host;")]
    [TestCase("string Target(bool present) { Header? h = present ? new Header() : null; return h; }")]
    [TestCase("string Target(bool present) { Header? h = present ? new Header() : null; return (string)h; }")]
    [TestCase("string Target(bool present) => (present ? new Request() : null)?[\"Host\"];")]
    public void NullableConversionToAReferenceSkipsTheOperatorWhenAbsent(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(
            member,
            "public readonly struct Header { public static implicit operator string(Header h) => \"host\"; } "
                + "public sealed class Request { public Header Host => default; public Header this[string key] => default; }"
        );

        Assert.That(subject.Invoke([false]), Is.Null);
        Assert.That(subject.Invoke([true]), Is.EqualTo("host"));

        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [Test]
    public void ExplicitNullableConversionToAReference()
    {
        using var subject = TypedProgramSubject.Create(
            "string Target(bool present) { Header? h = present ? new Header() : null; return (string)h; }",
            "public readonly struct Header { public static explicit operator string(Header h) => \"host\"; }"
        );

        Assert.That(subject.Invoke([false]), Is.Null);
        Assert.That(subject.Invoke([true]), Is.EqualTo("host"));
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.True);
    }

    [Test]
    public void NullableReferenceConversionRequiresALowerableOperand()
    {
        using var subject = TypedProgramSubject.Create(
            "string Target(Header? value) => __refvalue(__makeref(value), Header?);",
            "public readonly struct Header { public static implicit operator string(Header h) => \"host\"; }"
        );

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }

    [TestCase(
        "public readonly struct Header { public static implicit operator string(Header value) { SharpProof.Attributes.Contract.Requires(false); return \"ok\"; } }"
    )]
    [TestCase(
        "public readonly struct Header { static Header() { throw new System.Exception(); } public static implicit operator string(Header value) => \"ok\"; }"
    )]
    public void NullableConversionRetainsOperatorAdmissionChecks(string declaration)
    {
        ArgumentNullException.ThrowIfNull(declaration);

        using var subject = TypedProgramSubject.Create("string Target(Header? value) => value;", declaration);
        var lowered = RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            subject.Context,
            frame =>
            {
                var binding = new TotalContractBinder(subject.Compilation, frame.Factory).BindTotalRequires(frame);
                frame.SourceCallPreconditions =
                [
                    .. binding.Clauses.Select(static clause => new TotalSourcePrecondition(
                        clause.Value,
                        clause.SafeCondition,
                        clause.SourceOperation
                    )),
                ];
                return binding.IsSuccess;
            },
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(lowered.IsExact, Is.False);
    }

    private const string Maybe = "int? n = x < 0 ? null : x; ";
    private const string Bools = "bool? p = x < 0 ? null : x > 1; bool? q = y < 0 ? null : y > 1; ";
    private const string Pair = "int? a = x < 0 ? null : x; int? b = y < 0 ? null : y; ";

    [TestCase("int Target(int x) { " + Maybe + "return n ?? -7; }")]
    [TestCase("int Target(int x) => new int?() ?? x;")]
    [TestCase("int Target(int x) { int? n = new int?(x) { }; return n ?? 9; }")]
    [TestCase("int Target(int x) => new int?(x).GetValueOrDefault();")]
    [TestCase("int Target(int x) => new System.Nullable<int>(value: x).Value;")]
    [TestCase("int Target(int x) { int? n = new(); return n ?? x; }")]
    [TestCase("int Target(int x) { int? n = new int?(x++); return n.Value * 10 + x; }")]
    [TestCase("int Target(int x) => new bool?(x > 0).GetValueOrDefault() ? 1 : 0;")]
    [TestCase("int Target(int x) => (int)new System.DayOfWeek?((System.DayOfWeek)x).GetValueOrDefault();")]
    [TestCase("int Target(int x) { short s = (short)x; return new int?(s).Value; }")]
    [TestCase("int Target(int x) { int? n = new int?(10 / x); return n.Value; }")]
    [TestCase("int Target(int x) { int? n = new int?(checked((byte)(x * 100))); return n.Value; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n.HasValue ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n.GetValueOrDefault(); }")]
    [TestCase("int Target(int x) { " + Maybe + "return n.GetValueOrDefault(9); }")]
    [TestCase("int Target(int x) { " + Maybe + "return n == null ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n != null ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n >= 3 ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n == 3 ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n != 3 ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n is 3 ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n is > 2 ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n is null ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n is not null ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n is > 0 and < 10 ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n is int v ? v + 1 : -1; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n switch { null => -1, 0 => 0, > 5 => 2, _ => 1 }; }")]
    [TestCase("int Target(int x) { " + Maybe + "return (-n) ?? 5; }")]
    [TestCase("int Target(int x) { " + Maybe + "return (~n) ?? 5; }")]
    [TestCase("long Target(int x) { " + Maybe + "long? w = n; return w ?? -1L; }")]
    [TestCase("long Target(int x) { " + Maybe + "return (n + 1L) ?? -1L; }")]
    [TestCase("int Target(int x) { bool? b = x < 0 ? null : x > 5; return b == true ? 1 : b == false ? 0 : -1; }")]
    [TestCase("int Target(int x) { bool? b = x < 0 ? null : x > 5; return (!b) == true ? 1 : 0; }")]
    [TestCase(
        "int Target(int x) { System.DayOfWeek? d = x < 0 ? null : (System.DayOfWeek)x; return d == System.DayOfWeek.Monday ? 1 : d < System.DayOfWeek.Friday ? 2 : 0; }"
    )]
    [TestCase("int Target(int x) { " + Maybe + "var m = n; n = null; return (m ?? -1) * 10 + (n ?? -1); }")]
    [TestCase("int Target(int x) { " + Maybe + "n++; return n ?? -1; }")]
    [TestCase("int Target(int x) { " + Maybe + "var a = n++; return (a ?? -1) * 1000 + (n ?? -1); }")]
    [TestCase("int Target(int x) { " + Maybe + "var a = --n; return (a ?? -1) * 1000 + (n ?? -1); }")]
    [TestCase("int Target(int x) { " + Maybe + "n += 2; n *= 3; return n ?? -1; }")]
    [TestCase("int Target(int x) { " + Maybe + "byte? b = (byte?)(n * 100); return b ?? -1; }")]
    [TestCase("int Target(int x) { " + Maybe + "long? w = n; int? back = (int?)(w * 1000000); return back ?? -1; }")]
    [TestCase("long Target(int x) { " + Maybe + "return x < 0 ? -1L : (long)n; }")]
    [TestCase("int Target(int x) { " + Maybe + "return x < 0 ? -1 : (byte)(n * 100); }")]
    [TestCase("int Target(int x) { " + Maybe + "object o = n; return o == null ? 0 : 1; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n.Equals(3) ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n.Equals(null) ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "int? m = 3; return n.Equals(m) ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "int? m = null; return n.Equals(m) ? 1 : 0; }")]
    [TestCase("bool Target(int x) { int? n = x; return n.Equals(3L); }")]
    [TestCase("int Target(int x) { " + Maybe + "return n.Equals((object)(long)x) ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n.Equals((short)x) ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n.Equals((long)x++) ? -1 : x; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n.Equals((long?)(n = null)) ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n.GetHashCode(); }")]
    [TestCase("int Target(int x) { uint? u = x < 0 ? null : (uint)x * 1000000000u; return u.GetHashCode(); }")]
    [TestCase("int Target(int x) { bool? b = x < 0 ? null : x > 5; return b.GetHashCode(); }")]
    [TestCase("int Target(int x) { System.DayOfWeek? d = x < 0 ? null : (System.DayOfWeek)x; return d.GetHashCode(); }")]
    [TestCase(
        "int Target(int x) { bool? b = x < 0 ? null : x > 5; var t = b.ToString(); return t == \"True\" ? 1 : t == \"False\" ? 0 : t == \"\" ? -1 : -2; }"
    )]
    [TestCase(
        "int Target(int x) { System.DayOfWeek? d = x < 0 ? null : (System.DayOfWeek)x; return (int)((d + 1) ?? System.DayOfWeek.Sunday); }"
    )]
    [TestCase(
        "int Target(int x) { System.DayOfWeek? d = x < 0 ? null : (System.DayOfWeek)x; return (d - System.DayOfWeek.Monday) ?? -9; }"
    )]
    [TestCase(
        "int Target(int x) { System.DayOfWeek? d = x < 0 ? null : (System.DayOfWeek)x; d++; return (int)(d ?? System.DayOfWeek.Sunday); }"
    )]
    [TestCase(
        "int Target(int x) { System.DayOfWeek? d = x < 0 ? null : (System.DayOfWeek)x; return (int)((d | System.DayOfWeek.Monday) ?? System.DayOfWeek.Sunday); }"
    )]
    [TestCase("int Target(int x) { var d = (System.DayOfWeek)x; return (int)(d + 2) * 10 + (d - System.DayOfWeek.Tuesday); }")]
    [TestCase("int Target(int x) { var d = (System.DayOfWeek)x; d++; return (int)d; }")]
    [TestCase("int Target(int x) { " + Maybe + "int? r = n + null; return r ?? -1; }")]
    [TestCase("int Target(int x) { " + Maybe + "return (n + null) ?? 7; }")]
    [TestCase("int Target(int x) { return ((int?)x).Value; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n is int or < 0 ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n is not int ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n switch { int => 1, _ => 0 }; }")]
    [TestCase("int Target(int x) { " + Maybe + "object o = x > 1 ? (object)3 : null; return n.Equals(o) ? 1 : 0; }")]
    [TestCase(
        "int Target(int x) { " + Maybe + "return n.Equals((object)Get(x)) ? 1 : 0; } static int? Get(int x) => x % 2 == 0 ? null : x;"
    )]
    [TestCase("int Target(int x) { char? c = x < 0 ? null : 'a'; int? r = -c; return r ?? 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "n += Get(x); return n ?? 0; } static int? Get(int x) => x % 2 == 0 ? null : x;")]
    [TestCase("int Target(int x) { " + Maybe + "return (Get(x) + n) ?? 0; } static int? Get(int x) => x % 2 == 0 ? null : x;")]
    [TestCase("int Target(int x) { " + Maybe + "return -Get(x) ?? 0; } static int? Get(int x) => x % 2 == 0 ? null : x;")]
    [TestCase("int Target(int x) { " + Maybe + "return (n + null) ?? 5; }")]
    [TestCase("int Target(int x) { " + Maybe + "return (null + n) ?? 5; }")]
    [TestCase("int Target(int x) { " + Maybe + "int? m = n + null; return m.HasValue ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return (n < null) ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return (-(int?)null) ?? 5; }")]
    [TestCase("int Target(int x) { " + Maybe + "int? m = 5; return m.Value + x; }")]
    [TestCase("int Target(int x) { " + Maybe + "return ((int?)3) ?? 5; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n is int or null ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n is int and > 1 ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n is not (> 1 and < 5) ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n is (< 1 or > 5) and not 3 ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n is { } ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n is not { } ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n is { } v ? v + 1 : -1; }")]
    [TestCase(
        "int Target(int x) { Cell c = default; c.Number = x; Cell? n = x == 0 ? null : c; return n is { Number: > 0 } v ? v.Number : -1; } public struct Cell { public int Number; }"
    )]
    [TestCase(
        "int Target(int x) { Cell c = default; c.Number = x; Cell? n = x == 0 ? null : c; return n is not { Number: > 0 } ? 1 : 0; } public struct Cell { public int Number; }"
    )]
    [TestCase("int Target(int x) { " + Maybe + "return n is { } and > 1 ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n is { } v and > 2 ? v : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n is int v and > 0 ? v : -1; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n is > 0 and { } v ? v : -1; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n switch { > 0 and var v => v, _ => 0 }; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n switch { { } v and >= 3 => v, _ => -1 }; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n is { } or null ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n is not { } or < 3 ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n is int { } ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "if (n is { } v) { int F() => v; return F(); } return -1; }")]
    [TestCase("int Target(int x) { " + Maybe + "int total = 0; if (n is { } v) { total += v; } return total; }")]
    [TestCase("int Target(int x) { " + Maybe + "n += n; return n ?? -1; }")]
    [TestCase("int Target(int x) { " + Maybe + "n -= null; return n ?? -1; }")]
    [TestCase("int Target(int x) { " + Maybe + "object o = x; return n.Equals(o) ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n.Equals(new object()) ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "int? m = x > 1 ? null : 1; return n.Equals((object)m) ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return (n & null) == null ? 1 : 0; }")]
    [TestCase("int Target(int x) { bool? p = x < 0 ? null : x > 1; return (p & null) == null ? 1 : 0; }")]
    [TestCase("int Target(int x) { bool? p = x < 0 ? null : x > 1; return (!p) == null ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return (int?)(long?)n ?? -1; }")]
    [TestCase("int Target(int x) { " + Maybe + "return (int?)(long?)null ?? -1; }")]
    [TestCase("int Target(int x) { " + Maybe + "return checked((int?)(long?)n) ?? -1; }")]
    [TestCase("int Target(int x) { int? n = x; System.DayOfWeek? d = (System.DayOfWeek?)n; return (int)(d ?? 0); }")]
    [TestCase("int Target(int x) { int? n = x == 0 ? null : x * 256; return (int?)checked((Port?)n) ?? -1; } enum Port : byte { First = 1 }")]
    [TestCase("int Target(int x) { int? n = x == 0 ? null : x * 256; return (int?)unchecked((Port?)n) ?? -1; } enum Port : byte { First = 1 }")]
    [TestCase("int Target(int x) { int? n = x < 0 ? null : x; return (int)(checked((Port?)n) ?? Port.First); } enum Port : byte { First = 1 }")]
    [TestCase("int Target(int x) { " + Maybe + "return (n ?? null) ?? -1; }")]
    [TestCase("int Target(int x) { " + Maybe + "int? m = default; return (m ?? n) ?? -1; }")]
    [TestCase("int Target(int x) { " + Maybe + "int? m = default(int?); return m.HasValue ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return (n ?? 0) + (n.HasValue ? n.Value : 0); }")]
    [TestCase("int Target(int x) { " + Maybe + "return n switch { int v when v > 2 => 1, int => 2, null => 3 }; }")]
    [TestCase("int Target(int x) { " + Maybe + "if (n is int v) { int F() => v; return F(); } return -1; }")]
    [TestCase("int Target(int x) { Small? m = (Small)x; m |= Small.B; return (int)(m ?? Small.A); } enum Small : byte { A, B }")]
    [TestCase("int Target(int x) { Small? s = (Small)x; s++; return (int)(s ?? 0); } enum Small : byte { A }")]
    [TestCase("int Target(int x) { var s = (Small)x; return (int)(s + 1); } enum Small : byte { A }")]
    [TestCase("int Target(int x) { var n = x; var values = new int?[] { n++, null, n++ }; return values.Length * 10 + n; }")]
    [TestCase("int Target(int x) { var n = x; int?[] values = [n++, null, n++]; return values.Length * 10 + n; }")]
    [TestCase("int Target(int x) { var values = new int?[] { 10 / x, null }; return values.Length; }")]
    public void UnaryNullablesReplayLikeTheRuntime(string members)
    {
        using var subject = TypedProgramSubject.Create(members);
        var lowered = subject.LowerSourceCalls();
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        foreach (var input in new[] { -3, 0, 1, 3, 6, 12 })
        {
            AssertAgrees(subject, lowered, members, [input]);
        }
    }

    [TestCase("int Target(int x, int y) { " + Pair + "return (a + b) ?? -1; }")]
    [TestCase("int Target(int x, int y) { " + Pair + "return (a - b) ?? -1; }")]
    [TestCase("int Target(int x, int y) { " + Pair + "return (a * b) ?? -1; }")]
    [TestCase("int Target(int x, int y) { " + Pair + "return (a & b) ?? -1; }")]
    [TestCase("int Target(int x, int y) { " + Pair + "return (a | b) ?? -1; }")]
    [TestCase("int Target(int x, int y) { " + Pair + "return (a << b) ?? -1; }")]
    [TestCase("int Target(int x, int y) { " + Pair + "return (a / b) ?? -1; }")]
    [TestCase("int Target(int x, int y) { " + Pair + "return (a % b) ?? -1; }")]
    [TestCase("int Target(int x, int y) { " + Pair + "return checked(a * b * 1000000) ?? -1; }")]
    [TestCase("int Target(int x, int y) { " + Pair + "return a < b ? 1 : 0; }")]
    [TestCase("int Target(int x, int y) { " + Pair + "return a <= b ? 1 : 0; }")]
    [TestCase("int Target(int x, int y) { " + Pair + "return a == b ? 1 : 0; }")]
    [TestCase("int Target(int x, int y) { " + Pair + "return a != b ? 1 : 0; }")]
    [TestCase("int Target(int x, int y) { " + Pair + "return (a ?? b) ?? -1; }")]
    [TestCase("int Target(int x, int y) { " + Pair + "a += b; return a ?? -1; }")]
    [TestCase("int Target(int x, int y) { " + Pair + "return a.Equals((object)b) ? 1 : 0; }")]
    [TestCase("int Target(int x, int y) { " + Maybe + "long? other = y < 0 ? null : y; return n.Equals(other) ? 1 : 0; }")]
    [TestCase("int Target(int x, int y) { " + Bools + "var r = p & q; return r == true ? 1 : r == false ? 0 : -1; }")]
    [TestCase("int Target(int x, int y) { " + Bools + "var r = p | q; return r == true ? 1 : r == false ? 0 : -1; }")]
    [TestCase("int Target(int x, int y) { " + Bools + "var r = p ^ q; return r == true ? 1 : r == false ? 0 : -1; }")]
    [TestCase("int Target(int x, int y) { " + Bools + "p &= q; return p == true ? 1 : p == false ? 0 : -1; }")]
    public void BinaryNullablesReplayLikeTheRuntime(string members)
    {
        using var subject = TypedProgramSubject.Create(members);
        var lowered = subject.LowerSourceCalls();
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        foreach (var x in new[] { -1, 0, 3, 50000 })
        {
            foreach (var y in new[] { -1, 0, 2, 50000 })
            {
                AssertAgrees(subject, lowered, members, [x, y]);
            }
        }
    }

    [TestCase("int Target(int x) { int? n = x < 0 ? null : int.MaxValue - x; checked { n++; } return n ?? -1; }")]
    [TestCase("int Target(int x) { int? n = x < 0 ? null : x * 100; byte? b = checked((byte?)n); return b ?? -1; }")]
    [TestCase("int Target(int x) { int? n = x < 0 ? null : x * 100; return x < 0 ? -1 : checked((byte)n); }")]
    [TestCase("int Target(int x) { var d = (System.DayOfWeek)(int.MaxValue - x); return (int)checked(d + 1); }")]
    [TestCase("int Target(int x) { Port? p = x < 0 ? null : (Port)(255 - x); checked { p++; } return (int)(p ?? 0); } enum Port : byte { First = 1 }")]
    [TestCase("int Target(int x) { Port? p = x < 0 ? null : (Port)(255 - x); return (int)(checked(p + 1) ?? 0); } enum Port : byte { First = 1 }")]
    public void CheckedNullablesFaultLikeTheRuntime(string members)
    {
        using var subject = TypedProgramSubject.Create(members);
        var lowered = subject.LowerSourceCalls();
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        foreach (var input in new[] { -1, 0, 1, 2, 3 })
        {
            AssertAgrees(subject, lowered, members, [input]);
        }
    }

    [TestCase("int Target(int x) { " + Maybe + "return n.ToString().Length; }")]
    [TestCase("int Target(int x) { System.DayOfWeek? d = x < 0 ? null : (System.DayOfWeek)x; return d.ToString().Length; }")]
    [TestCase("int Target(int x) { Flag? d = x < 0 ? null : (Flag)x; return d.ToString().Length; } enum Flag : byte { A, B }")]
    public void FormattingAPresentValueIsAnUnknownCall(string members)
    {
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members);
        var lowered = subject.LowerSourceCalls();
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        AssertAgrees(subject, lowered, members, [-1]);
        var replay = subject.Execute(lowered, [5]);

        Assert.That(replay.Status != IrProgramExecutionStatus.Returned || replay.ConsumedApproximation, Is.True);
    }

    [TestCase("int Target(int x) { " + Maybe + "return n.Value; }")]
    [TestCase("int Target(int x) { " + Maybe + "return (int)n; }")]
    [TestCase("int Target(int x) { System.DayOfWeek? d = x < 0 ? null : (System.DayOfWeek)x; return (int)(System.DayOfWeek)d; }")]
    [TestCase("int Target(int x) { System.DayOfWeek? d = x < 0 ? null : (System.DayOfWeek)x; return checked((int)d); }")]
    public void ReadingAnEmptyValueDoesNotReturn(string members)
    {
        using var subject = TypedProgramSubject.Create(members);
        var lowered = subject.LowerSourceCalls();

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(subject.Invoke([-1]), Is.InstanceOf<System.InvalidOperationException>());
        Assert.That(subject.Execute(lowered, [-1]).Status, Is.Not.EqualTo(IrProgramExecutionStatus.Returned));
        AssertAgrees(subject, lowered, members, [4]);
    }

    [TestCase("System.Guid? Target() => new System.Guid?();")]
    [TestCase("System.Guid? Target(System.Guid value) => new System.Guid?(value);")]
    public void OpaqueNullableConstructionDoesNotCallAConstructor(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var instructions = lowered.Program.Blocks.SelectMany(block => block.Instructions).ToArray();

        Assert.That(instructions.OfType<IrHavocInstruction>(), Is.Not.Empty);
        Assert.That(instructions.OfType<IrCallInstruction>(), Is.Empty);
        Assert.That(instructions.OfType<IrAllocationInstruction>(), Is.Empty);
    }

    [TestCase("bool Target(System.DateTimeOffset? d) => d is { Year: > 1 };")]
    [TestCase("bool Target(System.DateTimeOffset? d) => d is System.DateTimeOffset x and { Year: > 1 };")]
    [TestCase("bool Target(System.DateTimeOffset? d) => d is null or { Year: > 1 };")]
    [TestCase("bool Target(System.DateTimeOffset? d) => d is not (System.DateTimeOffset x and { Year: > 1 });")]
    [TestCase("bool Target(System.DateTime? d) => d is not { Month: 1, Day: 1 };")]
    [TestCase("int Target(System.DateTime? d) => d is { Year: 2020 } value ? value.Day : 0;")]
    [TestCase("bool Target(Cell? c) => c is { Visible: true } value && value.Visible; public struct Cell { public bool Visible; }")]
    public void NullablePropertyPatternsBranchBeforeReadingMembers(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(
            lowered.Program.Blocks.Select(block => block.Terminator).OfType<IrBranchInstruction>().Count(),
            Is.GreaterThanOrEqualTo(2)
        );
    }

    [TestCase("bool Target(bool present, int year) { Cell? c = present ? new Cell { Year = year } : null; return c is Cell x and { Year: > 1 }; } public struct Cell { public int Year; }")]
    [TestCase("bool Target(bool present, int year) { Cell? c = present ? new Cell { Year = year } : null; return c is Cell x and { Year: > 1 } && x.Year > 1; } public struct Cell { public int Year; }")]
    [TestCase("bool Target(bool present, int year) { Cell? c = present ? new Cell { Year = year } : null; return c is null or { Year: > 1 }; } public struct Cell { public int Year; }")]
    [TestCase("bool Target(bool present, int year) { Cell? c = present ? new Cell { Year = year } : null; return c is not (Cell x and { Year: > 1 }); } public struct Cell { public int Year; }")]
    public void NullableComposedRecursivePatternsReplayLikeTheRuntime(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        foreach (var present in new[] { false, true })
        {
            foreach (var year in new[] { 0, 1, 2025 })
            {
                AssertAgrees(subject, lowered, member, [present, year]);
            }
        }
    }

    [TestCase("int? Target(H h) => h.N++; public sealed class H { public int? N; }")]
    [TestCase("int? Target(H h) => --h.N; public sealed class H { public int? N { get; set; } }")]
    [TestCase("int? Target(H h) => checked(h.N++); public sealed class H { public int? N { get; set; } }")]
    [TestCase(
        "int? Target(Model m) => m.H.N++; public sealed class Model { public H H { get; set; } } public sealed class H { public int? N { get; set; } }"
    )]
    public void LiftedMemberUpdatesReadOnceAndRecordTheReceiverWrite(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var instructions = lowered.Program.Blocks.SelectMany(block => block.Instructions).ToArray();

        Assert.That(instructions.OfType<IrHavocInstruction>(), Is.Empty);
        var type = subject.Context.Type(subject.Context.Target.ReturnType);
        var write = instructions.OfType<IrWriteInstruction>().Single(item => item.IsFieldStore && item.Value!.Type == type);
        Assert.That(write.Region, Is.EqualTo(IrWriteRegion.Field).Or.EqualTo(IrWriteRegion.Parameter));
        Assert.That(subject.Factory.GetMemberInfo(write.Field!.Value).ReturnType, Is.EqualTo(type));
        Assert.That(write.Target, Is.Not.Null);

        var reads = new HashSet<IrId>();
        foreach (var term in instructions.SelectMany(IrInstructionFacts.ReadTerms))
        {
            IrTraversal.Any(term, child =>
            {
                if (child is IrOpaqueTerm read && read.Member == write.Field)
                {
                    Assert.That(read.Receiver, Is.EqualTo(write.Target));
                    reads.Add(read.Id);
                }
                return false;
            });
        }
        Assert.That(reads, Has.Count.EqualTo(1));
        Assert.That(
            lowered.Program.Blocks.Select(block => block.Terminator).OfType<IrBranchInstruction>().Count(),
            Is.GreaterThanOrEqualTo(2)
        );
    }

    [TestCase("int Target(int x) { long? n = x; return n.GetHashCode(); }")]
    [TestCase("int Target(int x) { decimal? n = x; return n > 1 ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n is System.ValueType { } ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n.Equals((object)(int)(double?)x) ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "n += (int?)(int)(double?)x; return n ?? 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return -(int?)(int)(double?)x ?? 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return (n + (int?)(int)(double?)x) ?? 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return ((int?)(int)(double?)x + n) ?? 0; }")]
    [TestCase("int Target(int x) { int?[] a = new int?[2]; a[0] = x; a[0]++; return a[0] ?? 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n is int ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n is int v ? ((System.Func<int>)(() => v))() : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "n += System.Environment.TickCount * 0; return n ?? -1; }")]
    [TestCase("int Target(int x) { " + Maybe + "long? w = n; double? d = n; return d > 1 ? 1 : 0; }")]
    [TestCase("System.Guid? Target() => new System.Guid?();")]
    [TestCase("System.Guid? Target(System.Guid value) => new System.Guid?(value);")]
    [TestCase("int? Target(int x) => new int?(System.Environment.TickCount);")]
    public void OtherNullableShapesStayClosed(string members)
    {
        using var subject = TypedProgramSubject.Create(members);

        Assert.That(subject.LowerSourceCalls().IsExact, Is.False);
    }

    private static void AssertAgrees(
        TypedProgramSubject subject,
        FrontendProgramLoweringResult lowered,
        string members,
        System.Collections.Immutable.ImmutableArray<object> inputs
    )
    {
        var expected = subject.Invoke(inputs);
        var replay = subject.Execute(lowered, inputs);
        var context = members + " with " + string.Join(", ", inputs);
        Assert.That(replay.ConsumedApproximation, Is.False, context);
        if (expected is System.Exception thrown)
        {
            Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Exception), context + " threw " + thrown.GetType().Name);
            return;
        }
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), context);
        var value = replay.ReturnValue!;
        Assert.That(
            value.Kind == IrValueKind.Boolean ? (object)value.Boolean : value.IntegerNumericValue,
            Is.EqualTo(
                expected is bool flag
                    ? flag
                    : new System.Numerics.BigInteger(System.Convert.ToInt64(expected, System.Globalization.CultureInfo.InvariantCulture))
            ),
            context
        );
    }
}
