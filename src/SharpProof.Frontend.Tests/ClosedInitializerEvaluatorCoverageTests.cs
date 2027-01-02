using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;

namespace SharpProof.Frontend.Test;

[TestFixture]
[Parallelizable(ParallelScope.Children)]
internal sealed class ClosedInitializerEvaluatorCoverageTests
{
    private const string Shared = """
        public struct Pair { public int A; public int B; public static Pair operator -(Pair p) { Pair q; q.A = -p.A; q.B = -p.B; return q; } public static Pair operator +(Pair p, Pair q) { Pair r; r.A = p.A + q.A; r.B = p.B + q.B; return r; } }
        public class Plain { public int V = 3; }
        public class Chained { public int V; public Chained() : this(1) { } public Chained(int v) { V = v; } }
        public class Boxed { public int V; public Boxed(int v) { V = v; } }
        public class WithEvent { public event System.Action E; }
        public struct WithOpaque { public decimal D; }
        public struct WithDate { public System.DateTime T; }
        public struct Inner { public int A; }
        public struct Outer { public Inner Inner; }
        public struct Sc { public readonly int V; public Sc(int v) { V = v; } }
        public struct Conv { public int V; public static implicit operator Conv(int v) { Conv c; c.V = v; return c; } }
        public class ChainThis { public int V; public ChainThis() : this(2) { } public ChainThis(int v) { V = v; } }
        public class WithInit { public int V = 7; public int W; public WithInit() { W = 1; } }
        public class WithInitEvent { public event System.Action E = null; }
        public struct Num { public int V; public static Num operator +(Num a, Num b) { return a; } }
        public class Vol { public volatile int V; }
        public class Ix { public int this[int i] => i; }
        public class Holder { public int P { get; set; } public int WriteOnly { set { } } }
        public class Counter { public int V; public int Bump() { V = 1; return V; } }
        public static class Second { public static readonly Counter One = new Counter(); public static readonly Arrays Held = new Arrays(); }
        public class Arrays { public readonly int[] Items = new int[2]; }
        public readonly record struct Pos(int X);
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit)]
        public class Union { [System.Runtime.InteropServices.FieldOffset(0)] public int A; [System.Runtime.InteropServices.FieldOffset(0)] public int B; }
        public class Opt { public int? V; }
        public class Prim(int x) { public int V = x; }
        public class Ev { public event System.Action E; public Ev() { } }
        public class Env { public int V = System.Environment.ProcessorCount; }
        public static class Other { public static readonly string S = null; public static int[] Table = new int[2]; public static readonly int Late = 5; }
        """;

    private static IEnumerable<(string Name, string Members)> Snippets()
    {
        const string trace =
            "static void Trace(int n) { } static readonly int R; static C() { int x = 0; Trace(++x > 0 ? 1 : 2); R = 1 / x; }";
        yield return ("conditional-call-omitted", "[System.Diagnostics.Conditional(\"NEVER\")] " + trace);
        yield return ("conditional-call-present", trace);
        const string bag =
            "sealed class Bag : System.Collections.IEnumerable { ATTR public void Add(int x) { } public System.Collections.IEnumerator GetEnumerator() => null; } static readonly int R; static C() { int x = 0; var b = new Bag { ++x > 0 ? 1 : 2 }; R = 1 / x; }";
        yield return (
            "conditional-add-omitted",
            bag.Replace("ATTR", "[System.Diagnostics.Conditional(\"NEVER\")]", StringComparison.Ordinal)
        );
        yield return (
            "conditional-add-omitted-direct",
            bag.Replace("ATTR", "[System.Diagnostics.Conditional(\"NEVER\")]", StringComparison.Ordinal)
                .Replace("++x > 0 ? 1 : 2", "++x", StringComparison.Ordinal)
        );
        yield return (
            "conditional-add-defined",
            bag.Replace("ATTR", "[System.Diagnostics.Conditional(\"LIVE\")]", StringComparison.Ordinal)
        );
        yield return ("conditional-add-present", bag.Replace("ATTR", "", StringComparison.Ordinal));
        foreach (var item in MoreSnippets())
        {
            yield return item;
        }
        foreach (var t in new[] { "sbyte", "byte", "short", "ushort", "int", "uint", "long", "ulong", "char" })
        {
            string L(int n)
            {
                return t == "char" ? $"(char){n}" : n.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            var negate = t == "ulong" ? "" : $"R3 = unchecked(({t})(-x)); ";
            yield return (
                "integral-" + t,
                $"static readonly {t} R1, R2, R3, R4, R5, R6, R7; static C() {{ {t} x = {L(5)}; x += {L(3)}; x++; --x; x ^= {L(1)}; x |= {L(2)}; x &= {L(7)}; x <<= 1; x >>= 1; unchecked {{ x = ({t})(x * 100); x = ({t})(x + x); }} R1 = x; R2 = unchecked(({t})(~x)); {negate}R4 = unchecked(({t})(+x)); R5 = unchecked(({t})(x ^ x)); R6 = unchecked(({t})(x & x)); R7 = unchecked(({t})(x | x)); }}"
            );
            yield return (
                "integral-compare-" + t,
                $"static readonly bool A, B, D, E, F, G; static C() {{ {t} x = {L(5)}; {t} y = {L(7)}; A = x != y; B = x >= y; bool c = x == y; D = x < y; E = x <= y; F = x > y; G = c; }}"
            );
            yield return (
                "integral-overflow-" + t,
                $"static readonly {t} R; static C() {{ {t} x = {t}.MaxValue; x += {L(1)}; x++; R = x; }}"
            );
            yield return (
                "integral-checked-" + t,
                $"static readonly {t} R; static C() {{ {t} x = {t}.MaxValue; checked {{ x++; }} R = x; }}"
            );
            yield return (
                "integral-checked-add-" + t,
                $"static readonly {t} R; static C() {{ {t} x = {t}.MaxValue; checked {{ x += {L(1)}; }} R = x; }}"
            );
            if (t != "ulong")
            {
                yield return (
                    "integral-checked-neg-" + t,
                    $"static readonly {t} R; static C() {{ {t} x = {t}.MinValue; checked {{ R = ({t})(-x); }} }}"
                );
            }
        }
        yield return (
            "bool",
            "static readonly bool R; static C() { bool b = true; bool c = b & false; bool d = b | c; bool e = b ^ c; bool f = b == c; bool g = b != c; bool h = !b; R = d && e || f && !g || h; }"
        );
        yield return (
            "int-shifts",
            "static readonly int R; static C() { int n = -8; int s = n >>> 1; int t = n >> 1; int u = n << 1; uint v = (uint)n >>> 3; long w = (long)n >>> 2; int z = -n; int p = +n; int q = ~n; R = s + t + u + z + p + q + (int)v + (int)w; }"
        );
        yield return (
            "biginteger",
            "static readonly System.Numerics.BigInteger R; static C() { var p = System.Numerics.BigInteger.One; var z = System.Numerics.BigInteger.Zero; var m = System.Numerics.BigInteger.MinusOne; var a = p / p; var b = p % p; var c = -p; var d = +p; bool e = p == z; bool f = p != z; bool g = p < z; bool h = p <= z; bool i = p > z; bool j = p >= z; var k = p + m; var l = p - m; var n = p * m; R = a + b + c + d + k + l + n; }"
        );
        yield return (
            "biginteger-bits",
            "static readonly System.Numerics.BigInteger R; static C() { var p = System.Numerics.BigInteger.One; var a = p ^ p; var b = p << 3; var c = p >> 1; var d = p >>> 1; var e = p & p; var f = p | p; var g = ~p; R = a + b + c + d + e + f + g; }"
        );
        yield return (
            "biginteger-conv",
            "static readonly decimal R; static C() { var p = System.Numerics.BigInteger.One; int a = (int)p; long b = (long)p; decimal c = (decimal)p; byte d = (byte)p; System.Numerics.BigInteger e = 5; var f = (System.Numerics.BigInteger)3L; R = c + a + b + d; }"
        );
        yield return (
            "biginteger-div-zero",
            "static readonly System.Numerics.BigInteger R; static C() { var z = System.Numerics.BigInteger.Zero; R = System.Numerics.BigInteger.One / z; }"
        );
        yield return (
            "biginteger-rem-zero",
            "static readonly System.Numerics.BigInteger R; static C() { var z = System.Numerics.BigInteger.Zero; R = System.Numerics.BigInteger.One % z; }"
        );
        yield return (
            "reference-equality",
            "static readonly bool R; static C() { int[] a = new int[1]; int[] b = a; bool same = a == b; bool diff = a != b; object o = null; bool isNull = o == null; bool notNull = a != null; R = same || diff || isNull || notNull || o is null; }"
        );
        yield return (
            "reference-equality-objects",
            "static readonly bool R; static C() { var a = new Plain(); var b = new Plain(); bool same = a == b; bool diff = a != b; object o = a; R = same || diff || o == (object)b; }"
        );
        yield return ("user-operators", "static readonly Pair R; static C() { Pair p = default; Pair n = -p; R = p + n; }");
        yield return ("static-order", "static readonly int a = b; static readonly int b = 5;");
        yield return ("static-order-ref", "static readonly string a = b; static readonly string b = \"x\";");
        yield return ("static-order-datetime", "static readonly System.DateTime a = b; static readonly System.DateTime b = default;");
        yield return ("static-order-decimal", "static readonly decimal a = b; static readonly decimal b = 1m;");
        yield return ("static-order-int128", "static readonly System.Int128 c = d; static readonly System.Int128 d = 1;");
        yield return ("static-order-struct", "static readonly Pair a = b; static readonly Pair b = default;");
        yield return (
            "static-order-bigint",
            "static readonly System.Numerics.BigInteger a = b; static readonly System.Numerics.BigInteger b = System.Numerics.BigInteger.One;"
        );
        yield return ("other-null", "static readonly string t = Other.S;");
        yield return ("other-late", "static readonly int u = Other.Late; static readonly int[] t = Other.Table;");
        yield return ("other-table-length", "static readonly int n = Other.Table.Length;");
        yield return (
            "array-element",
            "static readonly int X; static C() { int[] a = new int[3]; int x = a[1]; a[0] = 4; a[1]++; a[2] += 5; a[x] = 1; X = a[2]; }"
        );
        yield return ("array-bad-index", "static readonly int X; static C() { int[] a = new int[3]; X = a[3]; }");
        yield return ("array-negative-index", "static readonly int X; static C() { int[] a = new int[3]; int n = -1; X = a[n]; }");
        yield return ("array-copy", "static readonly int X; static C() { int[] a = Other.Table; X = a[0]; }");
        yield return ("array-copy-store", "static C() { int[] a = Other.Table; a[0] = 1; }");
        yield return (
            "array-string-store-object",
            "static readonly int Done; static C() { object[] a = new string[1]; a[0] = new object(); Done = 1; }"
        );
        yield return ("array-string-store-string", "static C() { object[] a = new string[1]; a[0] = \"ok\"; }");
        yield return ("array-string-store-null", "static C() { object[] a = new string[1]; a[0] = null; }");
        yield return ("array-sealed-store-exact", "sealed class Item { } static C() { object[] a = new Item[1]; a[0] = new Item(); }");
        yield return ("array-sealed-store-string", "sealed class Item { } static C() { object[] a = new Item[1]; a[0] = \"ok\"; }");
        yield return ("array-large", "static readonly int[] a = new int[1 << 20];");
        yield return ("array-negative", "static readonly int[] a; static C() { int n = -1; a = new int[n]; }");
        yield return (
            "array-initializer",
            "static readonly int[] a = new int[] { 1, 2, 3 }; static readonly int[,] b = new int[2, 2]; static readonly int[][] c = new int[2][];"
        );
        yield return ("array-struct-elements", "static readonly Pair[] a = new Pair[2]; static readonly Pair P; static C() { P = a[1]; }");
        yield return ("array-length", "static readonly int n; static C() { int[] a = new int[3]; n = a.Length; }");
        yield return ("array-length-null", "static readonly int n; static C() { int[] b = null; n = b.Length; }");
        yield return ("object-fields", "static readonly int V; static C() { var p = new Plain(); p.V = 4; p.V++; p.V += 2; V = p.V; }");
        yield return (
            "object-fields-same-run",
            "static readonly Plain P = new Plain(); static readonly int V; static C() { V = P.V; P.V = 9; }"
        );
        yield return (
            "object-fields-other-run",
            "static readonly int V; static C() { var alias = Second.One; alias.V = 9; V = 1; }"
        );
        yield return ("object-chained", "static readonly int V; static C() { var c = new Chained(); V = c.V; }");
        yield return ("object-event", "static readonly WithEvent e = new WithEvent();");
        yield return ("object-ctor-args", "static readonly int V; static C() { var b = new Boxed(4); V = b.V; }");
        yield return ("object-ctor-missing", "static readonly object V = new System.Exception();");
        yield return ("param-store", "static int F(int x) { x = 3; x++; return x; } static readonly int v = F(1);");
        yield return ("param-array-store", "static int F(int[] x) { x[0] = 3; return x[0]; } static readonly int v = F(new int[1]);");
        yield return ("param-compound", "static int F(int x) { x += 3; return x; } static readonly int v = F(1);");
        yield return (
            "loop-steps",
            "static readonly int v = Spin(); static int Spin() { var n = 0; for (var i = 0; i < 1000000; i++) { n += i; } return n; }"
        );
        yield return ("recursion-depth", "static readonly int v = Down(100); static int Down(int n) { return n == 0 ? 0 : Down(n - 1); }");
        yield return (
            "yield-method",
            "static readonly int v = First(); static int First() { foreach (var i in Gen()) { return i; } return 0; } static System.Collections.Generic.IEnumerable<int> Gen() { yield return 1; }"
        );
        yield return (
            "isnull-test",
            "static readonly bool R; static C() { object o = null; int? n = null; R = o is null || n is null || n == null || n.HasValue; }"
        );
        yield return ("property-struct", "static readonly int R; static C() { Pair p = default; p.A = 3; p.B += 1; R = p.A; }");
        yield return (
            "property-getter-static",
            "static int V { get { return 3; } } static readonly int a = V; static int W => 4; static readonly int b = W; static int Y { get; set; } static readonly int c = Y;"
        );
        yield return ("property-setter", "static int X { set { } } static C() { X = 1; }");
        yield return (
            "property-index",
            "static readonly System.Collections.Generic.List<int> L = new System.Collections.Generic.List<int>(); static readonly int c = L.Count;"
        );
        yield return ("const", "const int K = 3; static readonly int a = K; static readonly int b = K + 1;");
        yield return ("volatile", "static volatile int v = 1; static readonly int a = v;");
        yield return (
            "conversions",
            "static readonly int back; static C() { int i = 7; long l = i; byte b = unchecked((byte)i); double d = i; float f = i; decimal m = i; char c = (char)i; System.Int128 w = i; System.UInt128 u = (System.UInt128)i; back = (int)d; }"
        );
        yield return (
            "conversions-floating",
            "static readonly double R; static C() { double d = 1.5; float f = (float)d; double e = f * d + 2; R = System.Math.Sqrt(e); }"
        );
        yield return (
            "checked-uint128-negative",
            "static readonly int Done; static C() { int x = -1; var u = checked((System.UInt128)x); Done = 1; }"
        );
        yield return ("checked-uint128-zero", "static C() { long x = 0; var u = checked((System.UInt128)x); }");
        yield return ("unchecked-uint128-negative", "static C() { long x = long.MinValue; var u = unchecked((System.UInt128)x); }");
        yield return ("checked-int128-negative", "static C() { long x = long.MinValue; var i = checked((System.Int128)x); }");
        yield return ("null-deref", "static readonly int x; static C() { int[] a = null; x = a[0]; }");
        yield return ("static-field-write-other", "static C() { Other.Table = null; }");
        yield return ("local-capture", "static readonly int R; static C() { int x = 1; System.Func<int> f = () => x; R = f(); }");
        yield return ("switch-expression", "static readonly int R; static C() { int x = 2; R = x switch { 1 => 10, 2 => 20, _ => 0 }; }");
        yield return ("conditional", "static readonly int R; static C() { int x = 2; R = x > 1 ? 10 : 20; int? n = x; R += n ?? 3; }");
        yield return (
            "while-loop",
            "static readonly int R; static C() { int x = 0; while (x < 10) { x++; if (x == 5) continue; if (x == 8) break; } do { x--; } while (x > 0); R = x; }"
        );
        yield return ("try-catch", "static readonly int R; static C() { try { R = 1; } catch { R = 2; } }");
        yield return ("throw", "static readonly int R; static C() { int x = 0; if (x == 1) throw new System.Exception(); R = x; }");
        yield return ("string-concat", "static readonly string R; static C() { string a = \"x\"; R = a + \"y\"; }");
    }

    private static IEnumerable<(string Name, string Members)> MoreSnippets()
    {
        foreach (var t in new[] { "sbyte", "short", "char", "byte", "ushort" })
        {
            var ops = new[]
            {
                "x += L3;",
                "x++;",
                "--x;",
                "x ^= L1;",
                "x |= L2;",
                "x &= L7;",
                "x <<= 1;",
                "x >>= 1;",
                "unchecked { x = (T)(x * 100); }",
                "R = unchecked((T)(~x));",
                "R = unchecked((T)(-x));",
                "R = unchecked((T)(+x));",
                "R = unchecked((T)(x ^ x));",
                "R = unchecked((T)(x - 9));",
                "R = (T)(x + 1);",
                "unchecked { x = (T)(x + 250); } R = x;",
                "R = x; x = unchecked((T)(x - 250)); R = x;",
            };
            var index = 0;
            foreach (var op in ops)
            {
                yield return (
                    $"fine-{t}-{index++}",
                    $"static readonly {t} R; static C() {{ {t} x = {(t == "char" ? "(char)5" : "5")}; {op.Replace("T", t, StringComparison.Ordinal).Replace("L1", t == "char" ? "(char)1" : "1", StringComparison.Ordinal).Replace("L2", t == "char" ? "(char)2" : "2", StringComparison.Ordinal).Replace("L3", t == "char" ? "(char)3" : "3", StringComparison.Ordinal).Replace("L7", t == "char" ? "(char)7" : "7", StringComparison.Ordinal)} R = x; }}"
                );
            }
        }
        yield return (
            "isnull-coalesce",
            "static readonly string R; static readonly int Q; static C() { string s = null; R = s ?? \"x\"; int? n = 3; Q = n ?? 4; }"
        );
        yield return ("isnull-conditional", "static readonly int? R; static C() { string s = null; R = s?.Length; }");
        yield return ("isnull-conditional-value", "static readonly int? R; static C() { int? n = 3; R = n?.GetHashCode(); }");
        yield return ("isnull-object-coalesce", "static readonly object R; static C() { object o = null; R = o ?? new object(); }");
        yield return ("isnull-struct-coalesce", "static readonly Pair R; static C() { Pair? p = null; R = p ?? default; }");
        yield return (
            "api-statics",
            "public static readonly string S = null; public static readonly int Z; public static readonly System.DateTime D; public static readonly WithOpaque W = default; public static readonly Pair P = default; public static readonly bool B = true; public static readonly int[] Arr = new int[2]; public static readonly object O = new object(); public static readonly Plain Pl = new Plain(); public static readonly Pair Late = Later; public static readonly Pair Later = default;"
        );
        yield return ("struct-nonok-field", "static readonly WithDate R = default; static readonly WithDate Q; static C() { Q = R; }");
        yield return (
            "array-budget",
            "static readonly int[] A = new int[60000]; static readonly int[] B = new int[60000]; static readonly int[] C2 = new int[60000];"
        );
        yield return ("nint-constant", "static readonly nint N = 5; static readonly nuint M = 6;");
        yield return (
            "enum-values",
            "enum E { A, B } static readonly E R = E.B; static readonly int Q = (int)R; static readonly bool X; static C() { E e = E.A; X = e == E.B; e++; }"
        );
        yield return ("user-conversion", "static readonly Conv R; static C() { Conv c = 5; R = c; }");
        yield return (
            "biginteger-from-char",
            "static readonly System.Numerics.BigInteger R; static C() { char c = 'a'; R = c; byte b = 3; R += b; ulong u = 5; R += u; }"
        );
        yield return (
            "static-property-reads",
            "static int V { get { return 3; } } static readonly int a = V; static readonly int b; static C() { b = V + a; }"
        );
        yield return ("virtual-call", "static readonly int R; static C() { object o = new Plain(); R = o.GetHashCode(); }");
        yield return ("boxing", "static readonly object R; static C() { int x = 1; R = x; }");
        yield return (
            "string-switch",
            "static readonly int R; static C() { string s = \"a\"; switch (s) { case \"a\": R = 1; break; default: R = 2; break; } }"
        );
        yield return ("conditional-and", "static readonly bool R; static C() { bool a = true; bool b = false; R = a && b || a; }");
        yield return (
            "constants-misc",
            "static readonly double R = 1.5; static readonly float F = 2f; static readonly decimal M = 3m; static readonly char Ch = 'x'; static readonly string S = \"s\"; static readonly long L = 5L; static readonly bool B = true;"
        );
        yield return ("nested-struct", "static readonly Outer R; static C() { Outer o = default; o.Inner.A = 3; R = o; }");
        yield return ("struct-ctor", "static readonly Sc R = new Sc(3);");
        const string receiver =
            "readonly struct S { public readonly int X; public S(int x) { X = x; } public int Get(S ignored) { return X; } } static readonly int Done; ";
        yield return ("struct-receiver-reassigned", receiver + "static C() { S s = new S(1); Done = 1 / s.Get(s = default(S)); }");
        yield return (
            "struct-array-reassigned",
            receiver + "static C() { S[] a = new S[] { new S(1) }; Done = 1 / a[0].Get(a[0] = default(S)); }"
        );
        yield return (
            "partial-initializer-throws",
            "sealed partial class P { public partial int X { get; set; } public partial int X { get => field; set => field = value; } = Fail(); static int Fail() => throw new System.Exception(); } static readonly P R = new P(); static readonly int Done = 1;"
        );
        yield return ("struct-receiver-unchanged", receiver + "static C() { S s = new S(1); Done = 1 / s.Get(default(S)); }");
        yield return (
            "partial-setter-throws",
            "sealed partial class P { public partial int X { get; set; } public partial int X { get => field; set { field = value; throw new System.Exception(); } } public P() { X = 1; } } static readonly P R = new P(); static readonly int Done = 1;"
        );
        yield return (
            "auto-setter",
            "sealed class P { public int X { get; set; } public P() { X = 1; } } static readonly P R = new P(); static readonly int Done = 1;"
        );
        yield return ("struct-ctor-default", "static readonly Sc R = new Sc();");
        yield return ("struct-readonly-field", "static readonly int R; static C() { var s = new Sc(4); R = s.V; }");
        yield return ("object-readonly-field-read", "static readonly int R; static C() { var b = new Boxed(2); R = b.V; b.V = 3; }");
        yield return ("object-ctor-chain-this", "static readonly int R; static C() { var b = new ChainThis(); R = b.V; }");
        yield return ("object-initializers", "static readonly int R; static C() { var b = new WithInit(); R = b.V; }");
        yield return ("object-initializers-event", "static readonly object R = new WithInitEvent();");
        yield return ("object-generic", "static readonly object R = new System.Collections.Generic.List<int>();");
        yield return (
            "target-typed-new-struct",
            "public struct Step { public readonly int V; public Step(int a) { V = a + 1; } } public static readonly Step One = new(2);"
        );
    }

    private static readonly Dictionary<string, InitializationEffect> Expected = new()
    {
        ["conditional-call-omitted"] = InitializationEffect.Effectful,
        ["conditional-call-present"] = InitializationEffect.None,
        ["conditional-add-omitted"] = InitializationEffect.Effectful,
        ["conditional-add-omitted-direct"] = InitializationEffect.Effectful,
        ["conditional-add-defined"] = InitializationEffect.FreshValues,
        ["conditional-add-present"] = InitializationEffect.FreshValues,
        ["api-statics"] = InitializationEffect.FreshValues,
        ["array-bad-index"] = InitializationEffect.Effectful,
        ["array-budget"] = InitializationEffect.FreshValues,
        ["array-copy"] = InitializationEffect.Effectful,
        ["array-copy-store"] = InitializationEffect.Effectful,
        ["array-element"] = InitializationEffect.FreshValues,
        ["array-initializer"] = InitializationEffect.Effectful,
        ["array-large"] = InitializationEffect.Effectful,
        ["array-length"] = InitializationEffect.FreshValues,
        ["array-length-null"] = InitializationEffect.Effectful,
        ["array-negative"] = InitializationEffect.Effectful,
        ["array-negative-index"] = InitializationEffect.Effectful,
        ["array-sealed-store-exact"] = InitializationEffect.FreshValues,
        ["array-sealed-store-string"] = InitializationEffect.Effectful,
        ["array-string-store-null"] = InitializationEffect.FreshValues,
        ["array-string-store-object"] = InitializationEffect.Effectful,
        ["array-string-store-string"] = InitializationEffect.FreshValues,
        ["array-struct-elements"] = InitializationEffect.FreshValues,
        ["biginteger"] = InitializationEffect.FreshValues,
        ["biginteger-bits"] = InitializationEffect.Effectful,
        ["biginteger-conv"] = InitializationEffect.Effectful,
        ["biginteger-div-zero"] = InitializationEffect.Effectful,
        ["biginteger-from-char"] = InitializationEffect.Effectful,
        ["biginteger-rem-zero"] = InitializationEffect.Effectful,
        ["bool"] = InitializationEffect.None,
        ["boxing"] = InitializationEffect.Effectful,
        ["checked-int128-negative"] = InitializationEffect.None,
        ["checked-uint128-negative"] = InitializationEffect.Effectful,
        ["checked-uint128-zero"] = InitializationEffect.None,
        ["conditional"] = InitializationEffect.Effectful,
        ["conditional-and"] = InitializationEffect.None,
        ["const"] = InitializationEffect.None,
        ["constants-misc"] = InitializationEffect.FreshValues,
        ["conversions"] = InitializationEffect.None,
        ["conversions-floating"] = InitializationEffect.None,
        ["enum-values"] = InitializationEffect.None,
        ["fine-byte-0"] = InitializationEffect.None,
        ["fine-byte-1"] = InitializationEffect.None,
        ["fine-byte-10"] = InitializationEffect.None,
        ["fine-byte-11"] = InitializationEffect.None,
        ["fine-byte-12"] = InitializationEffect.None,
        ["fine-byte-13"] = InitializationEffect.None,
        ["fine-byte-14"] = InitializationEffect.None,
        ["fine-byte-15"] = InitializationEffect.None,
        ["fine-byte-16"] = InitializationEffect.None,
        ["fine-byte-2"] = InitializationEffect.None,
        ["fine-byte-3"] = InitializationEffect.None,
        ["fine-byte-4"] = InitializationEffect.None,
        ["fine-byte-5"] = InitializationEffect.None,
        ["fine-byte-6"] = InitializationEffect.None,
        ["fine-byte-7"] = InitializationEffect.None,
        ["fine-byte-8"] = InitializationEffect.None,
        ["fine-byte-9"] = InitializationEffect.None,
        ["fine-char-0"] = InitializationEffect.None,
        ["fine-char-1"] = InitializationEffect.None,
        ["fine-char-10"] = InitializationEffect.None,
        ["fine-char-11"] = InitializationEffect.None,
        ["fine-char-12"] = InitializationEffect.None,
        ["fine-char-13"] = InitializationEffect.None,
        ["fine-char-14"] = InitializationEffect.None,
        ["fine-char-15"] = InitializationEffect.None,
        ["fine-char-16"] = InitializationEffect.None,
        ["fine-char-2"] = InitializationEffect.None,
        ["fine-char-3"] = InitializationEffect.None,
        ["fine-char-4"] = InitializationEffect.None,
        ["fine-char-5"] = InitializationEffect.None,
        ["fine-char-6"] = InitializationEffect.None,
        ["fine-char-7"] = InitializationEffect.None,
        ["fine-char-8"] = InitializationEffect.None,
        ["fine-char-9"] = InitializationEffect.None,
        ["fine-sbyte-0"] = InitializationEffect.None,
        ["fine-sbyte-1"] = InitializationEffect.None,
        ["fine-sbyte-10"] = InitializationEffect.None,
        ["fine-sbyte-11"] = InitializationEffect.None,
        ["fine-sbyte-12"] = InitializationEffect.None,
        ["fine-sbyte-13"] = InitializationEffect.None,
        ["fine-sbyte-14"] = InitializationEffect.None,
        ["fine-sbyte-15"] = InitializationEffect.None,
        ["fine-sbyte-16"] = InitializationEffect.None,
        ["fine-sbyte-2"] = InitializationEffect.None,
        ["fine-sbyte-3"] = InitializationEffect.None,
        ["fine-sbyte-4"] = InitializationEffect.None,
        ["fine-sbyte-5"] = InitializationEffect.None,
        ["fine-sbyte-6"] = InitializationEffect.None,
        ["fine-sbyte-7"] = InitializationEffect.None,
        ["fine-sbyte-8"] = InitializationEffect.None,
        ["fine-sbyte-9"] = InitializationEffect.None,
        ["fine-short-0"] = InitializationEffect.None,
        ["fine-short-1"] = InitializationEffect.None,
        ["fine-short-10"] = InitializationEffect.None,
        ["fine-short-11"] = InitializationEffect.None,
        ["fine-short-12"] = InitializationEffect.None,
        ["fine-short-13"] = InitializationEffect.None,
        ["fine-short-14"] = InitializationEffect.None,
        ["fine-short-15"] = InitializationEffect.None,
        ["fine-short-16"] = InitializationEffect.None,
        ["fine-short-2"] = InitializationEffect.None,
        ["fine-short-3"] = InitializationEffect.None,
        ["fine-short-4"] = InitializationEffect.None,
        ["fine-short-5"] = InitializationEffect.None,
        ["fine-short-6"] = InitializationEffect.None,
        ["fine-short-7"] = InitializationEffect.None,
        ["fine-short-8"] = InitializationEffect.None,
        ["fine-short-9"] = InitializationEffect.None,
        ["fine-ushort-0"] = InitializationEffect.None,
        ["fine-ushort-1"] = InitializationEffect.None,
        ["fine-ushort-10"] = InitializationEffect.None,
        ["fine-ushort-11"] = InitializationEffect.None,
        ["fine-ushort-12"] = InitializationEffect.None,
        ["fine-ushort-13"] = InitializationEffect.None,
        ["fine-ushort-14"] = InitializationEffect.None,
        ["fine-ushort-15"] = InitializationEffect.None,
        ["fine-ushort-16"] = InitializationEffect.None,
        ["fine-ushort-2"] = InitializationEffect.None,
        ["fine-ushort-3"] = InitializationEffect.None,
        ["fine-ushort-4"] = InitializationEffect.None,
        ["fine-ushort-5"] = InitializationEffect.None,
        ["fine-ushort-6"] = InitializationEffect.None,
        ["fine-ushort-7"] = InitializationEffect.None,
        ["fine-ushort-8"] = InitializationEffect.None,
        ["fine-ushort-9"] = InitializationEffect.None,
        ["int-shifts"] = InitializationEffect.None,
        ["integral-byte"] = InitializationEffect.None,
        ["integral-char"] = InitializationEffect.None,
        ["integral-checked-add-byte"] = InitializationEffect.Effectful,
        ["integral-checked-add-char"] = InitializationEffect.Effectful,
        ["integral-checked-add-int"] = InitializationEffect.Effectful,
        ["integral-checked-add-long"] = InitializationEffect.Effectful,
        ["integral-checked-add-sbyte"] = InitializationEffect.Effectful,
        ["integral-checked-add-short"] = InitializationEffect.Effectful,
        ["integral-checked-add-uint"] = InitializationEffect.Effectful,
        ["integral-checked-add-ulong"] = InitializationEffect.Effectful,
        ["integral-checked-add-ushort"] = InitializationEffect.Effectful,
        ["integral-checked-byte"] = InitializationEffect.Effectful,
        ["integral-checked-char"] = InitializationEffect.Effectful,
        ["integral-checked-int"] = InitializationEffect.Effectful,
        ["integral-checked-long"] = InitializationEffect.Effectful,
        ["integral-checked-neg-byte"] = InitializationEffect.None,
        ["integral-checked-neg-char"] = InitializationEffect.None,
        ["integral-checked-neg-int"] = InitializationEffect.Effectful,
        ["integral-checked-neg-long"] = InitializationEffect.Effectful,
        ["integral-checked-neg-sbyte"] = InitializationEffect.Effectful,
        ["integral-checked-neg-short"] = InitializationEffect.Effectful,
        ["integral-checked-neg-uint"] = InitializationEffect.None,
        ["integral-checked-neg-ushort"] = InitializationEffect.None,
        ["integral-checked-sbyte"] = InitializationEffect.Effectful,
        ["integral-checked-short"] = InitializationEffect.Effectful,
        ["integral-checked-uint"] = InitializationEffect.Effectful,
        ["integral-checked-ulong"] = InitializationEffect.Effectful,
        ["integral-checked-ushort"] = InitializationEffect.Effectful,
        ["integral-compare-byte"] = InitializationEffect.None,
        ["integral-compare-char"] = InitializationEffect.None,
        ["integral-compare-int"] = InitializationEffect.None,
        ["integral-compare-long"] = InitializationEffect.None,
        ["integral-compare-sbyte"] = InitializationEffect.None,
        ["integral-compare-short"] = InitializationEffect.None,
        ["integral-compare-uint"] = InitializationEffect.None,
        ["integral-compare-ulong"] = InitializationEffect.None,
        ["integral-compare-ushort"] = InitializationEffect.None,
        ["integral-int"] = InitializationEffect.None,
        ["integral-long"] = InitializationEffect.None,
        ["integral-overflow-byte"] = InitializationEffect.None,
        ["integral-overflow-char"] = InitializationEffect.None,
        ["integral-overflow-int"] = InitializationEffect.None,
        ["integral-overflow-long"] = InitializationEffect.None,
        ["integral-overflow-sbyte"] = InitializationEffect.None,
        ["integral-overflow-short"] = InitializationEffect.None,
        ["integral-overflow-uint"] = InitializationEffect.None,
        ["integral-overflow-ulong"] = InitializationEffect.None,
        ["integral-overflow-ushort"] = InitializationEffect.None,
        ["integral-sbyte"] = InitializationEffect.None,
        ["integral-short"] = InitializationEffect.None,
        ["integral-uint"] = InitializationEffect.None,
        ["integral-ulong"] = InitializationEffect.None,
        ["integral-ushort"] = InitializationEffect.None,
        ["isnull-coalesce"] = InitializationEffect.Effectful,
        ["isnull-conditional"] = InitializationEffect.Effectful,
        ["isnull-conditional-value"] = InitializationEffect.Effectful,
        ["isnull-object-coalesce"] = InitializationEffect.FreshValues,
        ["isnull-struct-coalesce"] = InitializationEffect.Effectful,
        ["isnull-test"] = InitializationEffect.Effectful,
        ["local-capture"] = InitializationEffect.Effectful,
        ["loop-steps"] = InitializationEffect.Effectful,
        ["nested-struct"] = InitializationEffect.Effectful,
        ["nint-constant"] = InitializationEffect.Effectful,
        ["null-deref"] = InitializationEffect.Effectful,
        ["object-chained"] = InitializationEffect.FreshValues,
        ["object-ctor-args"] = InitializationEffect.FreshValues,
        ["object-ctor-chain-this"] = InitializationEffect.FreshValues,
        ["object-ctor-missing"] = InitializationEffect.Effectful,
        ["object-event"] = InitializationEffect.FreshValues,
        ["object-fields"] = InitializationEffect.FreshValues,
        ["object-fields-same-run"] = InitializationEffect.FreshValues,
        ["object-fields-other-run"] = InitializationEffect.Effectful,
        ["object-generic"] = InitializationEffect.FreshValues,
        ["object-initializers"] = InitializationEffect.FreshValues,
        ["object-initializers-event"] = InitializationEffect.Effectful,
        ["object-readonly-field-read"] = InitializationEffect.FreshValues,
        ["other-late"] = InitializationEffect.Effectful,
        ["other-null"] = InitializationEffect.FreshValues,
        ["other-table-length"] = InitializationEffect.Effectful,
        ["param-array-store"] = InitializationEffect.FreshValues,
        ["param-compound"] = InitializationEffect.None,
        ["param-store"] = InitializationEffect.None,
        ["property-getter-static"] = InitializationEffect.None,
        ["property-index"] = InitializationEffect.Effectful,
        ["property-setter"] = InitializationEffect.Effectful,
        ["property-struct"] = InitializationEffect.Effectful,
        ["recursion-depth"] = InitializationEffect.Effectful,
        ["reference-equality"] = InitializationEffect.FreshValues,
        ["reference-equality-objects"] = InitializationEffect.FreshValues,
        ["static-field-write-other"] = InitializationEffect.Effectful,
        ["static-order"] = InitializationEffect.None,
        ["static-order-bigint"] = InitializationEffect.FreshValues,
        ["static-order-datetime"] = InitializationEffect.None,
        ["static-order-decimal"] = InitializationEffect.FreshValues,
        ["static-order-int128"] = InitializationEffect.None,
        ["static-order-ref"] = InitializationEffect.None,
        ["static-order-struct"] = InitializationEffect.None,
        ["static-property-reads"] = InitializationEffect.None,
        ["string-concat"] = InitializationEffect.Effectful,
        ["string-switch"] = InitializationEffect.Effectful,
        ["struct-ctor"] = InitializationEffect.None,
        ["struct-receiver-reassigned"] = InitializationEffect.Effectful,
        ["struct-array-reassigned"] = InitializationEffect.Effectful,
        ["partial-initializer-throws"] = InitializationEffect.Effectful,
        ["struct-receiver-unchanged"] = InitializationEffect.None,
        ["partial-setter-throws"] = InitializationEffect.Effectful,
        ["auto-setter"] = InitializationEffect.FreshValues,
        ["struct-ctor-default"] = InitializationEffect.None,
        ["struct-nonok-field"] = InitializationEffect.None,
        ["struct-readonly-field"] = InitializationEffect.None,
        ["switch-expression"] = InitializationEffect.Effectful,
        ["target-typed-new-struct"] = InitializationEffect.None,
        ["throw"] = InitializationEffect.None,
        ["try-catch"] = InitializationEffect.Effectful,
        ["unchecked-uint128-negative"] = InitializationEffect.None,
        ["user-conversion"] = InitializationEffect.Effectful,
        ["user-operators"] = InitializationEffect.Effectful,
        ["virtual-call"] = InitializationEffect.Effectful,
        ["volatile"] = InitializationEffect.Effectful,
        ["while-loop"] = InitializationEffect.None,
        ["yield-method"] = InitializationEffect.Effectful,
    };

    public static IEnumerable<TestCaseData> Cases()
    {
        foreach (var (name, members) in Snippets())
        {
            yield return new TestCaseData(members, Expected[name]).SetName(name);
        }
    }

    [TestCaseSource(nameof(Cases))]
    public void InitializerClassifiesAsTheEvaluatorDecides(string members, InitializationEffect expected)
    {
        var (compilation, type) = Compile(members);

        Assert.That(
            compilation
                .GetDiagnostics(TestContext.CurrentContext.CancellationToken)
                .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error),
            Is.Empty
        );

        var token = TestContext.CurrentContext.CancellationToken;

        Assert.That(TypeInitialization.Classify(compilation, type, token), Is.EqualTo(expected));
        foreach (var field in type.GetMembers().OfType<IFieldSymbol>().Where(static field => field.IsStatic && !field.IsConst))
        {
            var finished = TypeInitialization.InitializedStatic(compilation, field, token);
            Assert.That(expected != InitializationEffect.Effectful || finished is null, Is.True, field.Name);
        }
    }

    [TestCase("public Quota(int limit) { Limit = limit; }", "new Quota()", 0)]
    [TestCase("public Quota(int limit) { Limit = limit; }", "new Quota(5)", 5)]
    [TestCase("public Quota() { Limit++; }", "new Quota()", 13)]
    [TestCase("public Quota(int limit) : this() { }", "new Quota(5)", 12)]
    public void StructConstructionUsesTheBoundConstructor(string constructor, string creation, int expected)
    {
        var (compilation, type) = Compile($$"""
            public struct Quota
            {
                public int Limit = 12;
                {{constructor}}
            }
            static readonly int Initial = {{creation}}.Limit;
            """);
        var field = type.GetMembers("Initial").OfType<IFieldSymbol>().Single();
        var token = TestContext.CurrentContext.CancellationToken;

        Assert.That(TypeInitialization.InitializedStatic(compilation, field, token)?.Value.Scalar, Is.EqualTo(expected));
    }

    [Test]
    public void TargetTypedStructConstructionZeroesNestedFieldsAndBackingFields()
    {
        var (compilation, type) = Compile("""
            public struct Quota
            {
                public Inner Group = new Inner { A = 5 };
                public int Limit { get; } = 12;
                public Quota(int limit) { Limit = limit; }
            }
            static readonly Quota Snapshot = new();
            static readonly int Initial = Snapshot.Group.A + Snapshot.Limit;
            """);
        var field = type.GetMembers("Initial").OfType<IFieldSymbol>().Single();
        var token = TestContext.CurrentContext.CancellationToken;

        Assert.That(TypeInitialization.InitializedStatic(compilation, field, token)?.Value.Scalar, Is.Zero);
    }

    [TestCase("new Quota().Limit", InitializationEffect.None)]
    [TestCase("new Quota(5).Limit", InitializationEffect.Effectful)]
    [TestCase("new Quota().Read()", InitializationEffect.Effectful)]
    public void DefaultConstructionSkipsInitializersUntilAnOperationRequiresThem(string expression, InitializationEffect expected)
    {
        var (compilation, type) = Compile($$"""
            public struct Quota
            {
                public int Limit = Fail();
                public Quota(int limit) { Limit = limit; }
                static int Fail() => throw new System.InvalidOperationException();
                static Quota() { System.Console.WriteLine("started"); }
                public readonly int Read() => Limit;
            }
            static readonly int Initial = {{expression}};
            """);
        var field = type.GetMembers("Initial").OfType<IFieldSymbol>().Single();
        var token = TestContext.CurrentContext.CancellationToken;

        Assert.That(TypeInitialization.Classify(compilation, type, token), Is.EqualTo(expected));
        Assert.That(TypeInitialization.InitializedStatic(compilation, field, token)?.Value.Scalar,
            Is.EqualTo(expected == InitializationEffect.None ? 0 : (int?)null));
    }

    [Test]
    public void ObjectWriteUsesTheReceiverEvaluatedBeforeTheRightHandSide()
    {
        var (compilation, type) = Compile("""
            static readonly int Limit;
            static C()
            {
                var boxes = new[] { new Plain(), new Plain() };
                var box = boxes[0];
                int index = 0;
                boxes[index++].V += 4;
                box.V += (box = new Plain()).V;
                Limit = boxes[0].V + index;
            }
            """);
        var field = type.GetMembers("Limit").OfType<IFieldSymbol>().Single();
        var value = TypeInitialization.InitializedStatic(compilation, field, TestContext.CurrentContext.CancellationToken);

        Assert.That(value?.Value.Scalar, Is.EqualTo(11));
    }

    [Test]
    public void IndexerArgumentsUseSourceOrderAndParameterOrdinals()
    {
        var (compilation, type) = Compile("""
            sealed class Grid
            {
                public int this[int row, int column] { get { return row * 10 + column; } }
            }
            static readonly int Position;
            static C()
            {
                var grid = new Grid();
                int next = 2;
                Position = grid[column: next++, row: next++] + 100 * next;
            }
            """);
        var field = type.GetMembers("Position").OfType<IFieldSymbol>().Single();
        var value = TypeInitialization.InitializedStatic(compilation, field, TestContext.CurrentContext.CancellationToken);

        Assert.That(value?.Value.Scalar, Is.EqualTo(432));
    }

    [TestCase("S", true, true)]
    [TestCase("Z", true, false)]
    [TestCase("D", false, false)]
    [TestCase("W", false, false)]
    [TestCase("P", true, false)]
    [TestCase("B", true, false)]
    [TestCase("Arr", false, false)]
    [TestCase("O", false, true)]
    [TestCase("Pl", false, false)]
    [TestCase("Late", true, false)]
    [TestCase("Later", true, false)]
    public void StaticsReportTheirFinishedValues(string name, bool hasValue, bool immutable)
    {
        var members = Snippets().Single(static item => item.Name == "api-statics").Members;
        var (compilation, type) = Compile(members);
        var field = type.GetMembers(name).OfType<IFieldSymbol>().Single();
        var token = TestContext.CurrentContext.CancellationToken;

        Assert.That(TypeInitialization.InitializedStatic(compilation, field, token) is not null, Is.EqualTo(hasValue));
        Assert.That(TypeInitialization.HoldsImmutableValue(compilation, field, token), Is.EqualTo(immutable));
    }

    [TestCase("var bits = System.Numerics.BigInteger.One << 70; Done = (int)((bits | 9) & 15);", 9)]
    [TestCase("var bits = System.Numerics.BigInteger.MinusOne; Done = (int)((bits ^ 3) & 15);", 12)]
    [TestCase("var bits = System.Numerics.BigInteger.One << 70; Done = (int)((bits | 9) >> 70);", 1)]
    [TestCase("var bits = System.Numerics.BigInteger.MinusOne; Done = (int)(bits >> 65);", -1)]
    [TestCase("var bits = System.Numerics.BigInteger.One; Done = (int)(bits >> -3);", 8)]
    [TestCase("var bits = System.Numerics.BigInteger.One; Done = (int)(bits << -3);", 0)]
    [TestCase("var bits = System.Numerics.BigInteger.One << 8184; Done = (int)(bits & 1);", 0)]
    [TestCase("var bits = System.Numerics.BigInteger.MinusOne << 63; Done = (int)((bits / -1) >> 63);", 1)]
    [TestCase("var bits = System.Numerics.BigInteger.One << 70; Done = (bits | 9) > long.MaxValue ? 1 : 0;", 1)]
    [TestCase("int n = 1; int shift = -1; Done = n << shift;", int.MinValue)]
    [TestCase("int n = -16; int shift = 33; Done = n >>> shift;", 2147483640)]
    [TestCase("int n = int.MaxValue; Done = unchecked(n + 1);", int.MinValue)]
    [TestCase("int n = -7; Done = n / 3;", -2)]
    public void ClosedIntegerAlgebraPreservesTheResultDomain(string body, int expected)
    {
        var (compilation, type) = Compile("static readonly int Done; static C() { " + body + " }");
        var field = type.GetMembers("Done").OfType<IFieldSymbol>().Single();
        var token = TestContext.CurrentContext.CancellationToken;

        Assert.That(TypeInitialization.InitializedStatic(compilation, field, token)?.Value.Scalar, Is.EqualTo(expected));
    }

    [TestCase("var n = System.Numerics.BigInteger.One; var shifted = n << 8192; Done = 1;")]
    [TestCase("var n = System.Numerics.BigInteger.One; var shifted = n >> -8192; Done = 1;")]
    [TestCase("var n = System.Numerics.BigInteger.One; var shifted = n << int.MinValue; Done = 1;")]
    [TestCase("var n = System.Numerics.BigInteger.One << 4096; var masked = (n * n) & 1; Done = 1;")]
    [TestCase("var n = System.Numerics.BigInteger.One << 70; Done = unchecked((int)(n | 9));")]
    [TestCase("var n = System.Numerics.BigInteger.One | 9; Done = (int)(n / System.Numerics.BigInteger.Zero);")]
    [TestCase("var n = System.Numerics.BigInteger.One & 15; Done = (int)(n % System.Numerics.BigInteger.Zero);")]
    [TestCase("int n = int.MaxValue; Done = checked(n + 1);")]
    [TestCase("int n = int.MinValue; Done = n / -1;")]
    [TestCase("int n = int.MinValue; Done = n % -1;")]
    public void ClosedIntegerAlgebraRejectsFaultsAndExcessiveShifts(string body)
    {
        Assert.That(Finishes("static readonly int Done; static C() { " + body + " }"), Is.False);
    }

    [Test]
    public void AForeignBigIntegerOperatorCannotUseFrameworkArithmetic()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary);
        var library = CSharpCompilation.Create(
            "OtherNumbers",
            [CSharpSyntaxTree.ParseText("""
                namespace System.Numerics
                {
                    public struct BigInteger
                    {
                        public static BigInteger One => default;
                        public static BigInteger operator &(BigInteger left, BigInteger right) => throw new System.Exception();
                        public static explicit operator int(BigInteger value) => 7;
                    }
                }
                """, cancellationToken: token)],
            TestMetadataReferences.CoreLibraryOnly,
            options
        );
        using var image = new MemoryStream();
        Assert.That(library.Emit(image, cancellationToken: token).Success, Is.True);
        var compilation = CSharpCompilation.Create(
            "Consumer",
            [CSharpSyntaxTree.ParseText("""
                using System.Numerics;
                public static class C { public static readonly int Done = (int)(BigInteger.One & BigInteger.One); }
                """, cancellationToken: token)],
            TestMetadataReferences.CoreLibraryOnly.Add(MetadataReference.CreateFromImage(image.ToArray())),
            options
        );
        Assert.That(compilation.GetDiagnostics(token).Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);
        var field = compilation.GetTypeByMetadataName("C")!.GetMembers("Done").OfType<IFieldSymbol>().Single();

        Assert.That(TypeInitialization.InitializedStatic(compilation, field, token), Is.Null);
    }

    [TestCase("int? x = 1; var y = x ?? 2;")]
    [TestCase("string s = null; System.Xml.Linq.XName name = s;")]
    [TestCase("double d = 1.5; var m = (decimal)d;")]
    [TestCase("var p = System.Numerics.BigInteger.One << 100; var m = (decimal)p;")]
    [TestCase("var p = -System.Numerics.BigInteger.One; var u = (System.UInt128)p;")]
    [TestCase("var t = default(System.TimeSpan); var u = -t;")]
    [TestCase("var last = ^1;")]
    [TestCase("var p = -System.Environment.ProcessorCount;")]
    [TestCase("var v = new Vol().V;")]
    [TestCase("var t = (1, 2); var first = t.Item1;")]
    [TestCase("var v = ((Holder)System.Activator.CreateInstance(typeof(Holder))).P;")]
    [TestCase("int[] a = Other.Table; a[0] += 1;")]
    [TestCase("var v = Second.One.Bump();")]
    [TestCase("var u = new Union();")]
    [TestCase("var o = new Opt();")]
    [TestCase("var a = new int?[1];")]
    [TestCase("var p = new Prim(1);")]
    [TestCase("var e = new Ev();")]
    [TestCase("var e = new Env();")]
    [TestCase("var n = 2; var a = new int[n] { 1 };")]
    [TestCase("var h = new Holder(); var v = h.WriteOnly;")]
    [TestCase("var h = new Holder(); h.WriteOnly += 1;")]
    [TestCase("var y = System.Environment.MachineName ?? \"x\";")]
    [TestCase("var p = default(Pos); var x = p.X;")]
    [TestCase("object o = 1.5m; var y = o ?? new object();")]
    [TestCase("System.Xml.Linq.XNamespace ns = \"x\";")]
    [TestCase("var p = System.Numerics.BigInteger.One * ulong.MaxValue; var m = (decimal)(p * p);")]
    [TestCase("System.Int128 w = 1; var n = -w;")]
    [TestCase("Plain p = null; var v = p.V;")]
    [TestCase("Second.Held.Items[0] += 1;")]
    public void TheEvaluatorGivesUp(string body)
    {
        Assert.That(Finishes("static readonly int Done; static C() { " + body + " Done = 1; }"), Is.False);
    }

    [TestCase("Num a = default; var b = a + a;")]
    [TestCase("var v = new Ix()[1];")]
    [TestCase("var day = new System.DayOfWeek();")]
    public void TheEvaluatorFinishes(string body)
    {
        Assert.That(Finishes("static readonly int Done; static C() { " + body + " Done = 1; }"), Is.True);
    }

    [TestCase("byte n = 250; n += 10; Done = n;", 4)]
    [TestCase("sbyte n = -128; n >>>= 1; Done = n;", -64)]
    [TestCase("byte n = 128; n >>= 9; Done = n;", 0)]
    [TestCase("short n = 1; n <<= 17; Done = n;", 0)]
    [TestCase("ushort n = 255; n <<= 33; Done = n;", 510)]
    [TestCase("char n = 'A'; n += (char)2; Done = n;", 67)]
    [TestCase("sbyte n = sbyte.MinValue; n /= -1; Done = n;", -128)]
    [TestCase("sbyte n = sbyte.MinValue; n %= -1; Done = n;", 0)]
    [TestCase("byte n = 64; checked { n <<= 26; } Done = n;", 0)]
    [TestCase("sbyte n = -1; checked { n >>>= 0; } Done = n;", -1)]
    [TestCase("int n = int.MaxValue; checked { n <<= 1; } Done = n;", -2)]
    [TestCase("long n = 1; n <<= 32; Done = (int)(n >> 32);", 1)]
    [TestCase("byte n = 254; byte before = n++; n += 2; Done = before * 100 + n;", 25401)]
    [TestCase("byte n = 250; checked { unchecked { n += 10; } } Done = n;", 4)]
    [TestCase(
        "byte[] data = { 250, 1 }; var alias = data; int i = 0; int stored = data[i++] += (data = new byte[] { 10 })[0]; "
            + "Done = i * 1000 + alias[0] * 100 + data[0] * 10 + stored;",
        1504
    )]
    public void ClosedIntegerUpdatesUsePromotedArithmeticAndTheOriginalSlot(string body, int expected)
    {
        var (compilation, type) = Compile("static readonly int Done; static C() { " + body + " }");
        var token = TestContext.CurrentContext.CancellationToken;
        Assert.That(compilation.GetDiagnostics(token).Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);
        var field = type.GetMembers("Done").OfType<IFieldSymbol>().Single();

        Assert.That(TypeInitialization.InitializedStatic(compilation, field, token)?.Value.Scalar, Is.EqualTo(expected));
    }

    [TestCase("byte n = 250; checked { n += 10; } Done = n;")]
    [TestCase("byte n = 128; checked { n <<= 1; } Done = n;")]
    [TestCase("sbyte n = -1; checked { n >>>= 1; } Done = n;")]
    [TestCase("sbyte n = sbyte.MinValue; checked { n /= -1; } Done = n;")]
    [TestCase("byte n = byte.MaxValue; checked { n++; } Done = n;")]
    [TestCase("int n = int.MinValue; n /= -1; Done = n;")]
    [TestCase("short n = 10, divisor = 0; n %= divisor; Done = n;")]
    [TestCase("Num n = default; n += default(Num); Done = 1;")]
    [TestCase("int n = 1; n += System.Environment.ProcessorCount; Done = n;")]
    public void ClosedIntegerUpdatesRejectFaultsAndUnknownOperations(string body)
    {
        var (compilation, type) = Compile("static readonly int Done; static C() { " + body + " }");
        var token = TestContext.CurrentContext.CancellationToken;
        Assert.That(compilation.GetDiagnostics(token).Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);
        var field = type.GetMembers("Done").OfType<IFieldSymbol>().Single();

        Assert.That(TypeInitialization.Classify(compilation, type, token), Is.EqualTo(InitializationEffect.Effectful));
        Assert.That(TypeInitialization.InitializedStatic(compilation, field, token), Is.Null);
    }

    [TestCase("s = default(S)")]
    [TestCase("reset ? (s = default(S)) : s")]
    public void IndexerCannotReadAReassignedStructReceiver(string argument)
    {
        Assert.That(Finishes($$"""
            public readonly struct S
            {
                public readonly int X;
                public S(int x) { X = x; }
                public int this[S other] { get { return X; } }
            }
            static readonly int Done;
            static C()
            {
                S s = new S(1);
                bool reset = true;
                Done = 1 / s[{{argument}}];
            }
            """), Is.False);
    }

    [TestCase("static readonly int Done = 1; static extern C();")]
    [TestCase(
        "static readonly int Done = 1; static readonly object R = Gen(); static System.Collections.Generic.IEnumerable<int> Gen() { yield return 1; }"
    )]
    [TestCase(
        "static readonly System.Net.Mime.ContentType Ct = new(\"not a media type\"); static readonly int Done = 1;"
    )]
    [TestCase("static readonly System.Threading.AsyncLocal<System.Uri> Current = new(); static readonly int Done = 1;")]
    [TestCase(
        "public class SetterProp { int p; public int P { get => p; set { p = value; } } public SetterProp() { } } static readonly SetterProp X = new SetterProp { P = 1 }; static readonly int Done = 1;"
    )]
    [TestCase(
        "static T Make<T>(string s) => default; static readonly object F = Make<int>(\"x\"); static readonly int Done = 1;"
    )]
    [TestCase(
        "public class Gen<T> { } static readonly Gen<int> G = new(); static readonly int Done = 1;"
    )]
    [TestCase("static readonly System.Lazy<System.Uri> L = new System.Lazy<System.Uri>(() => null); static readonly int Done = 1;")]
    [TestCase("static readonly System.Collections.Generic.List<int> L = new System.Collections.Generic.List<int> { 1, 2 }; static readonly int Done = 1;")]
    [TestCase("static readonly System.Collections.Generic.Dictionary<string, int> D = new System.Collections.Generic.Dictionary<string, int> { [\"a\"] = 1 }; static readonly int Done = 1;")]
    [TestCase("static readonly System.Collections.Generic.List<int> L = new System.Collections.Generic.List<int>(); static readonly int Done = L.Count;")]
    [TestCase("static readonly System.Collections.Generic.List<System.Uri> Items = new(); static readonly int Done = 1;")]
    [TestCase("static readonly System.Collections.Generic.List<int> Items = new(-1); static readonly int Done = 1;")]
    [TestCase("static readonly System.Collections.Concurrent.ConcurrentDictionary<int, int> Items = new(0, 4); static readonly int Done = 1;")]
    [TestCase("static readonly System.Collections.Generic.Dictionary<string, int> Map = new(System.StringComparer.CurrentCulture); static readonly int Done = 1;")]
    [TestCase("static System.Func<int> Factory() { System.Console.WriteLine(); return () => 1; } static readonly System.Lazy<int> Cache = new(Factory()); static readonly int Done = 1;")]
    public void TheEvaluatorGivesUpOnDeclarations(string members)
    {
        Assert.That(Finishes(members), Is.False);
    }

    [TestCase("static readonly System.Version V = new(1, 2); static readonly int Done = 1;")]
    [TestCase("static readonly System.Guid G = new(\"00000000-0000-0000-0000-000000000000\"); static readonly int Done = 1;")]
    [TestCase("static readonly System.Net.Mime.ContentType Ct = new(\"text/plain\"); static readonly int Done = 1;")]
    [TestCase(
        "static readonly System.Net.Mime.ContentType Ct = new(\"text/plain; charset=utf-8\"); static readonly int Done = 1;"
    )]
    [TestCase(
        "static readonly System.Net.Mime.ContentType Ct = new(\"text/plain\"); public static System.Net.Mime.ContentType P => Ct; static readonly int Done = 1;"
    )]
    [TestCase("static readonly System.Lazy<int> L = new System.Lazy<int>(() => 42); static readonly int Done = 1;")]
    [TestCase("static readonly System.Lazy<string> L = new System.Lazy<string>(() => \"x\"); static readonly int Done = 1;")]
    [TestCase("static readonly System.Threading.AsyncLocal<int> A = new(); static readonly int Done = 1;")]
    [TestCase("static readonly System.Threading.ThreadLocal<int> T = new System.Threading.ThreadLocal<int>(() => 42); static readonly int Done = 1;")]
    [TestCase("static readonly System.Collections.Generic.List<int> L = new System.Collections.Generic.List<int>(); static readonly int Done = 1;")]
    [TestCase("static readonly System.Collections.Generic.List<int> L = new System.Collections.Generic.List<int>(4); static readonly int Done = 1;")]
    [TestCase("static readonly System.Collections.Generic.Dictionary<string, int> D = new System.Collections.Generic.Dictionary<string, int>(); static readonly int Done = 1;")]
    [TestCase("static readonly System.Collections.Generic.Dictionary<string, int> D = new System.Collections.Generic.Dictionary<string, int>(System.StringComparer.Ordinal); static readonly int Done = 1;")]
    public void FrameworkValueCreationsInInitializersAreModelled(string members)
    {
        Assert.That(Finishes(members), Is.True);
    }

    [TestCase(
        "public class Holder2 { public int V; public Holder2() { } } static readonly Holder2 H = new Holder2 { V = 3 }; static readonly int Done = 1;"
    )]
    [TestCase(
        "public class Props2 { public int P { get; set; } public int Q { get; init; } public Props2() { } } static readonly Props2 X = new Props2 { P = 1, Q = 2 }; public static int ReadQ => X.Q; static readonly int Done = 1;"
    )]
    [TestCase(
        "public class Inner2 { public int V; public Inner2() { } } public class Outer2 { public Inner2 Inner; public Outer2() { } } static readonly Outer2 O = new Outer2 { Inner = new Inner2 { V = 3 } }; public static int ReadV => O.Inner.V; static readonly int Done = 1;"
    )]
    [TestCase(
        "public struct S2 { public int A; } static readonly S2 S = new S2 { A = 3 }; public static int ReadA => S.A; static readonly int Done = 1;"
    )]
    public void ObjectInitializerCreationsInInitializersAreModelled(string members)
    {
        Assert.That(Finishes(members), Is.True);
    }

    [TestCase("new[] { new System.DateTime(2024, 1, 1), new System.DateTime(2024, 4, 1) }", 2)]
    [TestCase("new[] { new System.Guid(\"00000000-0000-0000-0000-000000000001\") }", 1)]
    [TestCase("new System.DateTime[0]", 0)]
    public void ClosedVectorLengthUsesTheSuppliedElements(string expression, int expected)
    {
        var (compilation, type) = Compile("static readonly int Done = (" + expression + ").Length;");
        var field = type.GetMembers("Done").OfType<IFieldSymbol>().Single();
        var token = TestContext.CurrentContext.CancellationToken;

        Assert.That(TypeInitialization.Classify(compilation, type, token), Is.EqualTo(InitializationEffect.FreshValues));
        Assert.That(TypeInitialization.InitializedStatic(compilation, field, token)?.Value.Scalar, Is.EqualTo(expected));
    }

    [TestCase("new System.DateTime[2]")]
    [TestCase("new System.DateTime[] { default }")]
    [TestCase("new[] { new System.DateTime(2024, 1, 1), new System.DateTime(2023, 2, 29) }")]
    [TestCase("new[] { new System.DateTime(2024, 1, 1), Fail() }")]
    [TestCase("new[] { new System.DateTime(2024, 1, 1), ReadClock() }")]
    public void ClosedVectorLengthRequiresEveryElementToBeEvaluated(string expression)
    {
        var (compilation, type) = Compile($$"""
            static System.DateTime Fail() => throw new System.InvalidOperationException();
            static System.DateTime ReadClock() => System.DateTime.Now;
            static readonly int Done = ({{expression}}).Length;
            """);
        var field = type.GetMembers("Done").OfType<IFieldSymbol>().Single();
        var token = TestContext.CurrentContext.CancellationToken;

        Assert.That(TypeInitialization.Classify(compilation, type, token), Is.EqualTo(InitializationEffect.Effectful));
        Assert.That(TypeInitialization.InitializedStatic(compilation, field, token), Is.Null);
    }

    [Test]
    public void ClosedVectorInitializerPreservesOrderAndArrayAliases()
    {
        var (compilation, type) = Compile("""
            static readonly int Done;
            static C()
            {
                int count = 0;
                var starts = new[]
                {
                    ++count == 1 ? new System.DateTime(2024, 1, 1) : new System.DateTime(2024, 4, 31),
                    ++count == 2 ? new System.DateTime(2024, 4, 1) : new System.DateTime(2024, 4, 31)
                };
                var alias = starts;
                starts = new[] { new System.DateTime(2024, 7, 1) };
                Done = count * 100 + alias.Length * 10 + starts.Length;
            }
            """);
        var field = type.GetMembers("Done").OfType<IFieldSymbol>().Single();
        var token = TestContext.CurrentContext.CancellationToken;

        Assert.That(TypeInitialization.InitializedStatic(compilation, field, token)?.Value.Scalar, Is.EqualTo(221));
    }

    [TestCase("var item = new Plain(); var next = new Plain(); var values = new[] { item, item = next }; "
        + "var alias = values; values = new[] { new Plain() }; alias[0].V = 5; next.V = 9; Done = alias[0].V * 10 + alias[1].V;", 59)]
    [TestCase("var item = new Pair { A = 3 }; var values = new[] { item, item = default(Pair) }; "
        + "Done = values[0].A * 10 + values[1].A;", 30)]
    public void ClosedVectorInitializerPreservesReferenceAndValueSemantics(string body, int expected)
    {
        var (compilation, type) = Compile("static readonly int Done; static C() { " + body + " }");
        var field = type.GetMembers("Done").OfType<IFieldSymbol>().Single();

        Assert.That(TypeInitialization.InitializedStatic(compilation, field, TestContext.CurrentContext.CancellationToken)?.Value.Scalar,
            Is.EqualTo(expected));
    }

    [TestCase(
        "public static partial class C { static readonly int Done = 1; }",
        "public static partial class C { static readonly int b = 2; }"
    )]
    [TestCase(
        "public partial class Split { public int A = 1; } public static class C { static readonly int Done; static C() { var s = new Split(); Done = 1; } }",
        "public partial class Split { public int B = 2; }"
    )]
    public void InitializersSplitAcrossFilesHaveNoDefinedOrder(string first, string second)
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var parse = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "Split",
            [
                CSharpSyntaxTree.ParseText(first, parse, cancellationToken: token),
                CSharpSyntaxTree.ParseText(second, parse, cancellationToken: token),
            ],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var done = compilation.GetTypeByMetadataName("C")!.GetMembers("Done").OfType<IFieldSymbol>().Single();

        Assert.That(TypeInitialization.InitializedStatic(compilation, done, token), Is.Null);
    }

    [Test]
    public void ATypeWithMoreMembersThanTheStepLimitIsNotEvaluated()
    {
        var members = string.Concat(Enumerable.Range(0, (1 << 17) + 1).Select(static index => $"static int f{index};"));

        Assert.That(Finishes("static readonly int Done = 1; " + members), Is.False);
    }

    [TestCase(5, true)]
    [TestCase(70, false)]
    public void InstanceInitializersRespectConstructorDepth(int count, bool expected)
    {
        var nested = string.Concat(
            Enumerable.Range(0, count).Select(static i => $"class N{i} {{ public N{i + 1} Next = new N{i + 1}(); }}")
        );

        Assert.That(
            Finishes(nested + $"class N{count} {{ }} static readonly int Done; static C() {{ var n = new N0(); Done = 1; }}"),
            Is.EqualTo(expected)
        );
    }

    [Test]
    public void OwnMutableStaticFieldAndAutoPropertyAreEvaluatedDuringInitialization()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var (compilation, type) = Compile(
            "static int Counter; static readonly int A = Next(); static readonly int B = Next(); static int Next() => ++Counter;"
        );
        Assert.That(TypeInitialization.Classify(compilation, type, token), Is.EqualTo(InitializationEffect.None));
        Assert.That(TypeInitialization.InitializedStatic(compilation, Field(type, "A"), token)?.Value.Scalar, Is.EqualTo(1));
        Assert.That(TypeInitialization.InitializedStatic(compilation, Field(type, "B"), token)?.Value.Scalar, Is.EqualTo(2));
        Assert.That(TypeInitialization.InitializedStatic(compilation, Field(type, "Counter"), token), Is.Null);

        var (propCompilation, propType) = Compile(
            "public static int Value { get; set; } = Compute(); public static readonly int Doubled; static int Compute() => 3; static C() { Value += 2; Doubled = Value * 2; }"
        );
        Assert.That(TypeInitialization.Classify(propCompilation, propType, token), Is.EqualTo(InitializationEffect.None));
        Assert.That(TypeInitialization.InitializedStatic(propCompilation, Field(propType, "Doubled"), token)?.Value.Scalar, Is.EqualTo(10));
    }

    [TestCase("static class D { public static int Count = 1; } static readonly int Done = D.Count;")]
    [TestCase("static class D { public static int Count; } static readonly int Done; static C() { D.Count = 1; Done = 1; }")]
    [TestCase("[System.ThreadStatic] static int Local; static readonly int Done; static C() { Local = 1; Done = Local; }")]
    [TestCase("static volatile int Flag; static readonly int Done; static C() { Flag = 1; Done = Flag; }")]
    [TestCase("static int Divisor = 1; static readonly int Done; static C() { Divisor = 0; Done = 1 / Divisor; }")]
    public void MutableStaticTrackingPreservesCrossTypeThreadVolatileAndFaultSoundness(string members)
    {
        Assert.That(Finishes(members), Is.False);
    }

    private static IFieldSymbol Field(INamedTypeSymbol type, string name) =>
        type.GetMembers(name).OfType<IFieldSymbol>().Single();

    private static bool Finishes(string members)
    {
        var (compilation, type) = Compile(members);
        var done = type.GetMembers("Done").OfType<IFieldSymbol>().Single();
        return TypeInitialization.InitializedStatic(compilation, done, TestContext.CurrentContext.CancellationToken) is not null;
    }

    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Preview, preprocessorSymbols: ["LIVE"]);
    private static readonly CSharpCompilation BaseCompilation = CSharpCompilation.Create(
        "ClosedInitializer",
        [CSharpSyntaxTree.ParseText(Shared, ParseOptions, path: "shared.cs")],
        TestMetadataReferences.Platform,
        new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
    );

    private static (CSharpCompilation Compilation, INamedTypeSymbol Type) Compile(string members)
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(
            "public static class C { " + members + " }",
            ParseOptions,
            cancellationToken: token
        );
        var compilation = BaseCompilation.AddSyntaxTrees(tree);
        return (compilation, compilation.GetTypeByMetadataName("C")!);
    }
}
