using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;

namespace SharpProof.Frontend.Test;

[TestFixture]
internal sealed class TypeInitializerAdmissionTests
{
    private const string Shared = """
        public static class Other
        {
            public static int[] Table { get; } = new int[2];
        }
        public static class Settable
        {
            public static int[] Mutable { get; set; } = new int[2];
        }
        public static class Ambient
        {
            public static readonly string Name = System.Environment.MachineName;
        }
        """;

    [TestCase("private static readonly string Text = string.Empty;", InitializationEffect.None)]
    [TestCase("private static readonly string[] Texts = [string.Empty, \"a\"];", InitializationEffect.FreshValues)]
    [TestCase("private static readonly System.Type Key = typeof(C);", InitializationEffect.FreshValues)]
    [TestCase("public static System.Resources.ResourceManager Resources { get; } = new(typeof(C).FullName!, typeof(C).Assembly);", InitializationEffect.FreshValues)]
    [TestCase("public static System.Resources.ResourceManager Resources { get; } = new(typeof(C).Name!, typeof(C).Assembly);", InitializationEffect.FreshValues)]
    [TestCase("public static System.Resources.ResourceManager Resources { get; } = new(typeof(C).Name, typeof(C).Assembly);", InitializationEffect.FreshValues)]
    [TestCase("public static System.Resources.ResourceManager Resources { get; } = new(typeof(C).Namespace!, typeof(C).Assembly);", InitializationEffect.FreshValues)]
    [TestCase("public static System.Resources.ResourceManager Resources { get; } = new(typeof(C).AssemblyQualifiedName!, typeof(C).Assembly);", InitializationEffect.FreshValues)]
    [TestCase("public static System.Resources.ResourceManager Resources { get; } = new(null!, typeof(C).Assembly);", InitializationEffect.Effectful)]
    [TestCase("public static System.Resources.ResourceManager Resources { get; } = new(typeof(C).FullName!, typeof(string).Assembly);", InitializationEffect.Effectful)]
    [TestCase("public static System.Resources.ResourceManager Resources { get; } = new(typeof(C).FullName!, typeof(C).Assembly, null);", InitializationEffect.Effectful)]
    [TestCase("private static readonly object Key = typeof(int[]);", InitializationEffect.FreshValues)]
    [TestCase("private static readonly System.Type Key = typeof(System.Collections.Generic.List<C>);", InitializationEffect.FreshValues)]
    [TestCase("private static readonly System.Type[] Types = System.Type.EmptyTypes;", InitializationEffect.FreshValues)]
    [TestCase(
        "private static readonly System.Collections.Generic.IEqualityComparer<string> Comparer = System.StringComparer.Ordinal;",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.StringComparer Comparer = System.StringComparer.OrdinalIgnoreCase;",
        InitializationEffect.FreshValues
    )]
    [TestCase("private static readonly object Zero = decimal.Zero;", InitializationEffect.FreshValues)]
    [TestCase("private static readonly decimal Half = 0.5m;", InitializationEffect.FreshValues)]
    [TestCase("private static readonly int[] None = [];", InitializationEffect.FreshValues)]
    [TestCase("private static readonly System.Globalization.IdnMapping Mapping = new();", InitializationEffect.FreshValues)]
    [TestCase(
        "private static readonly System.Buffers.SearchValues<char> Chars = System.Buffers.SearchValues.Create(\"<>&\");",
        InitializationEffect.FreshValues
    )]
    [TestCase("private static readonly int[] Copy = Other.Table;", InitializationEffect.FreshValues)]
    [TestCase("public static int[] Own { get; } = new int[1]; private static readonly int[] Copy = Own;", InitializationEffect.FreshValues)]
    [TestCase("private static readonly string Separator = System.Environment.NewLine;", InitializationEffect.None)]
    [TestCase(
        "private static readonly System.Collections.Generic.IEnumerable<string[]> None = System.Linq.Enumerable.Empty<string[]>();",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.Collections.Concurrent.ConcurrentQueue<string[]> Queue = new();",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.Collections.Generic.Dictionary<System.Type, int> Codes = "
            + "new(4) { { typeof(int), 1 }, { typeof(int?), 2 }, { typeof(string[]), 3 } };",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.Collections.Generic.Dictionary<System.Type, int> Codes = new() { [typeof(int)] = 1, [typeof(int)] = 2 };",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.Collections.Generic.HashSet<System.Type> Scalars = new() { typeof(bool), typeof(bool), typeof(Other) };",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.Collections.Generic.Dictionary<System.Type, int> Codes = "
            + "new() { { typeof(System.Collections.Generic.List<>), 1 }, { typeof(System.Collections.Generic.List<int>), 2 } };",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.Collections.Generic.Dictionary<System.Type, int> Codes = "
            + "new() { { typeof(int[,]), 1 }, { typeof(int[][]), 2 }, { typeof(int[]), 3 } };",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.Collections.Generic.Dictionary<System.Type, int> Codes = "
            + "new() { { typeof(Nested), 1 }, { typeof(System.Collections.Generic.KeyValuePair<Nested, int>), 2 } }; private sealed class Nested { }",
        InitializationEffect.FreshValues
    )]
    [TestCase("private static readonly System.TimeSpan Timeout = System.TimeSpan.FromSeconds(30);", InitializationEffect.FreshValues)]
    [TestCase("private static readonly System.TimeSpan Timeout = System.TimeSpan.FromTicks(5);", InitializationEffect.FreshValues)]
    [TestCase("private static readonly System.TimeSpan Timeout = System.TimeSpan.FromMicroseconds(5);", InitializationEffect.FreshValues)]
    [TestCase(
        "private static readonly System.Text.RegularExpressions.Regex Pattern = new(\"a\", System.Text.RegularExpressions.RegexOptions.None, System.TimeSpan.FromTicks(50000));",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.Collections.Generic.HashSet<decimal> Keys = new() { 1m, 1.0m };",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.Collections.Generic.Dictionary<decimal, int> Map = new() { { 1m, 2 }, { 2m, 3 } };",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.Collections.Generic.Dictionary<decimal, int> Map = new() { [1m] = 2, [1.00m] = 3 };",
        InitializationEffect.FreshValues
    )]
    [TestCase("private static readonly System.TimeSpan Timeout = System.TimeSpan.FromMinutes(5.5);", InitializationEffect.FreshValues)]
    [TestCase(
        "private static readonly System.TimeSpan Timeout = System.TimeSpan.FromMilliseconds(-250);",
        InitializationEffect.FreshValues
    )]
    [TestCase("private static readonly System.TimeSpan Timeout = System.TimeSpan.FromHours(1000000);", InitializationEffect.FreshValues)]
    [TestCase("private static readonly System.TimeSpan Timeout = System.TimeSpan.FromDays(1L);", InitializationEffect.FreshValues)]
    [TestCase("private static readonly System.Threading.AsyncLocal<int> Current = new();", InitializationEffect.FreshValues)]
    [TestCase(
        "private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, string> Names = new();",
        InitializationEffect.FreshValues
    )]
    [TestCase("private static readonly System.Threading.SemaphoreSlim Gate = new(1);", InitializationEffect.FreshValues)]
    [TestCase("private static readonly System.Threading.SemaphoreSlim Gate = new(0, 3);", InitializationEffect.FreshValues)]
    [TestCase("private static readonly System.Threading.SemaphoreSlim Gate = new(maxCount: 2, initialCount: 1);", InitializationEffect.FreshValues)]
    [TestCase("private static readonly System.DateTime Epoch = new(day: 15, month: 1, year: 2020);", InitializationEffect.FreshValues)]
    [TestCase(
        "private static readonly System.DateTimeOffset Stamp = new(offset: System.TimeSpan.Zero, second: 0, minute: 0, hour: 0, day: 1, month: 1, year: 2015);",
        InitializationEffect.FreshValues
    )]
    [TestCase("private static readonly System.Net.Mime.ContentType Ct = new(\"text/plain; a=1; b=2\");", InitializationEffect.FreshValues)]
    [TestCase("private static readonly System.Text.UTF8Encoding Utf8 = new(false);", InitializationEffect.FreshValues)]
    [TestCase(
        "private static readonly System.Text.Encoding Utf8 = new System.Text.UTF8Encoding(false, true);",
        InitializationEffect.FreshValues
    )]
    [TestCase("private static readonly System.Lazy<int> Size = new(() => 4);", InitializationEffect.FreshValues)]
    [TestCase("private static readonly System.Lazy<int> Size = new(() => 4, true);", InitializationEffect.FreshValues)]
    [TestCase(
        "private static readonly System.Text.RegularExpressions.Regex Pattern = new(\"^\\\\d{3}-[a-z]+$\");",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.Text.RegularExpressions.Regex Pattern = new System.Text.RegularExpressions.Regex(\"(?<name>[^/]+)\", System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.Text.RegularExpressions.Regex Pattern = new(\"\\\\s+\", System.Text.RegularExpressions.RegexOptions.None, System.TimeSpan.FromSeconds(1));",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.Text.RegularExpressions.Regex Pattern = new(\"a|b\", System.Text.RegularExpressions.RegexOptions.Multiline, System.Text.RegularExpressions.Regex.InfiniteMatchTimeout);",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.Text.RegularExpressions.Regex Pattern = new(\"a\", System.Text.RegularExpressions.RegexOptions.Singleline, System.Threading.Timeout.InfiniteTimeSpan);",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.DateTime Epoch = new System.DateTime(1970, 1, 1, 0, 0, 0, 0, System.DateTimeKind.Utc);",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.DateTime Epoch = new System.DateTime(2020, 1, 1, 23, 59, 59, 999);",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.DateTimeOffset Epoch = new(2015, 1, 1, 0, 0, 0, System.TimeSpan.Zero);",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.DateTimeOffset Stamp = new(2000, 2, 29, 23, 59, 59, System.TimeSpan.Zero);",
        InitializationEffect.FreshValues
    )]
    [TestCase("private static readonly System.Version Floor = new(\"1.0\");", InitializationEffect.FreshValues)]
    [TestCase("private static readonly System.Version Floor = new(\"1.2.3\");", InitializationEffect.FreshValues)]
    [TestCase("private static readonly System.Version Floor = new(\"10.20.30.40\");", InitializationEffect.FreshValues)]
    [TestCase("private static readonly System.Version Floor = new(\"000.001\");", InitializationEffect.FreshValues)]
    [TestCase("private static readonly System.Net.Http.HttpMethod Verb = new(\"PATCH\");", InitializationEffect.FreshValues)]
    [TestCase(
        "private static readonly System.Net.Http.HttpMethod Verb = new System.Net.Http.HttpMethod(\"X-Custom_1\");",
        InitializationEffect.FreshValues
    )]
    [TestCase("private static readonly System.Net.Http.HttpMethod Verb = new(\"!#$%&'*+-.^_`|~\");", InitializationEffect.FreshValues)]
    [TestCase(
        "private static readonly System.Net.Http.HttpRequestOptionsKey<string> Key = new(\"Name\");",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.Net.Http.HttpRequestOptionsKey<int> Key = new System.Net.Http.HttpRequestOptionsKey<int>(\"\");",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.Threading.Tasks.Task<bool> True = System.Threading.Tasks.Task.FromResult(true);",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.Threading.Tasks.Task<int> Zero = System.Threading.Tasks.Task.FromResult(0);",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.Threading.Tasks.Task<string> Name = System.Threading.Tasks.Task.FromResult(\"x\");",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.Threading.Tasks.Task<System.Uri> Address = System.Threading.Tasks.Task.FromResult<System.Uri>(null);",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.Threading.Tasks.Task<E> Value = System.Threading.Tasks.Task.FromResult(E.A); public enum E { A }",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly string Ns = typeof(System.Collections.Generic.List<int>).Namespace;",
        InitializationEffect.FreshValues
    )]
    [TestCase("private static readonly string Name = typeof(int).Name;", InitializationEffect.FreshValues)]
    [TestCase("private static readonly string Name = typeof(C).Name;", InitializationEffect.FreshValues)]
    [TestCase("private static readonly string Full = typeof(int).FullName;", InitializationEffect.FreshValues)]
    [TestCase("private static readonly string Full = typeof(C).FullName;", InitializationEffect.FreshValues)]
    [TestCase("private static readonly string Qualified = typeof(C).AssemblyQualifiedName;", InitializationEffect.FreshValues)]
    [TestCase(
        "private static readonly string Full = typeof(System.Collections.Generic.List<int>).FullName;",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly string Ns = typeof(System.Collections.Generic.Dictionary<,>).Namespace;",
        InitializationEffect.FreshValues
    )]
    [TestCase("private static readonly System.Version Floor = new(1, 2);", InitializationEffect.FreshValues)]
    [TestCase("private static readonly System.Version Floor = new(1, 2, 3);", InitializationEffect.FreshValues)]
    [TestCase("private static readonly System.Version Floor = new System.Version(0, 0, 0, 0);", InitializationEffect.FreshValues)]
    [TestCase("private static readonly System.DateTime Epoch = new(2020, 2, 29);", InitializationEffect.FreshValues)]
    [TestCase("private static readonly System.DateTime Epoch = new(2021, 12, 31, 23, 59, 59);", InitializationEffect.FreshValues)]
    [TestCase("private static readonly System.DateTime Epoch = new(0L);", InitializationEffect.FreshValues)]
    [TestCase("private static readonly System.DateTime Epoch = new(3155378975999999999L);", InitializationEffect.FreshValues)]
    [TestCase(
        "private static readonly System.DateTime Epoch = new(637000000000000000L, System.DateTimeKind.Utc);",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.DateTime Epoch = new(1, 1, 1, 0, 0, 0, System.DateTimeKind.Local);",
        InitializationEffect.FreshValues
    )]
    [TestCase("private static readonly System.DateTime Epoch = new(1900, 2, 28);", InitializationEffect.FreshValues)]
    [TestCase("private static readonly System.DateTime Epoch = new(9999, 12, 31);", InitializationEffect.FreshValues)]
    [TestCase("private static readonly System.DateTime Epoch = new(2000, 2, 29);", InitializationEffect.FreshValues)]
    [TestCase(
        "private static readonly System.Lazy<int> Size = new(() => 4, System.Threading.LazyThreadSafetyMode.PublicationOnly);",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.Lazy<string> Text = new(Make); private static string Make() { return \"a\"; }",
        InitializationEffect.FreshValues
    )]
    [TestCase("private static readonly int? Limit = null;", InitializationEffect.None)]
    [TestCase("private static readonly System.DateTime? Start = null;", InitializationEffect.None)]
    [TestCase(
        "private static readonly Limited Default = new(null); private sealed class Limited { public Limited(int? limit) { } }",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.Text.RegularExpressions.Regex Pattern = new(\"a\", System.Text.RegularExpressions.RegexOptions.None, System.TimeSpan.FromHours(1));",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.Text.RegularExpressions.Regex Pattern = new(\"a\", System.Text.RegularExpressions.RegexOptions.None, System.TimeSpan.FromMinutes(2));",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.Text.RegularExpressions.Regex Pattern = new(\"a\", System.Text.RegularExpressions.RegexOptions.None, System.TimeSpan.FromDays(1));",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.Text.RegularExpressions.Regex Pattern = new(\"a\", System.Text.RegularExpressions.RegexOptions.None, new System.TimeSpan(10000));",
        InitializationEffect.Effectful
    )]
    [TestCase("private static readonly System.DateTime Start = new(5L, System.DateTimeKind.Utc);", InitializationEffect.FreshValues)]
    [TestCase(
        "private static readonly System.Globalization.CultureInfo Culture = System.Globalization.CultureInfo.InvariantCulture;",
        InitializationEffect.FreshValues
    )]
    [TestCase("private static readonly System.TimeSpan Zero = System.TimeSpan.Zero;", InitializationEffect.FreshValues)]
    [TestCase("private static readonly System.TimeSpan Min = System.TimeSpan.MinValue;", InitializationEffect.FreshValues)]
    [TestCase("private static readonly System.TimeSpan Max = System.TimeSpan.MaxValue;", InitializationEffect.FreshValues)]
    [TestCase("private static readonly System.DateTime Min = System.DateTime.MinValue;", InitializationEffect.FreshValues)]
    [TestCase("private static readonly System.DateTime Max = System.DateTime.MaxValue;", InitializationEffect.FreshValues)]
    [TestCase("private static readonly System.DateTime Epoch = System.DateTime.UnixEpoch;", InitializationEffect.FreshValues)]
    [TestCase("private static readonly System.DateTimeOffset Min = System.DateTimeOffset.MinValue;", InitializationEffect.FreshValues)]
    [TestCase("private static readonly System.DateTimeOffset Max = System.DateTimeOffset.MaxValue;", InitializationEffect.FreshValues)]
    [TestCase("private static readonly System.DateTimeOffset Epoch = System.DateTimeOffset.UnixEpoch;", InitializationEffect.FreshValues)]
    [TestCase("private static readonly System.Guid Empty = System.Guid.Empty;", InitializationEffect.FreshValues)]
    [TestCase(
        "private static readonly System.Threading.CancellationToken None = System.Threading.CancellationToken.None;",
        InitializationEffect.FreshValues
    )]
    [TestCase("private static readonly System.Collections.BitArray Bits = new(64);", InitializationEffect.FreshValues)]
    [TestCase("private static readonly System.Collections.BitArray Bits = new(64, true);", InitializationEffect.FreshValues)]
    [TestCase("private static readonly System.Threading.ThreadLocal<int> Local = new();", InitializationEffect.FreshValues)]
    [TestCase("private static readonly System.Threading.ThreadLocal<int> Local = new(true);", InitializationEffect.FreshValues)]
    [TestCase("private static readonly System.Threading.ThreadLocal<int> Local = new(() => 4);", InitializationEffect.FreshValues)]
    [TestCase("private static readonly System.Threading.ThreadLocal<int> Local = new(() => 4, false);", InitializationEffect.FreshValues)]
    [TestCase(
        "private static readonly byte[] Buffer = System.GC.AllocateUninitializedArray<byte>(0x80000);",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly int[] Buffer = System.GC.AllocateUninitializedArray<int>(16, false);",
        InitializationEffect.FreshValues
    )]
    [TestCase("private static readonly System.Collections.Generic.List<int> Empty = [];", InitializationEffect.FreshValues)]
    [TestCase("private static readonly System.Collections.Generic.Dictionary<string, int> Empty = [];", InitializationEffect.FreshValues)]
    [TestCase("private static readonly System.Collections.Generic.HashSet<string> Empty = [];", InitializationEffect.FreshValues)]
    [TestCase(
        "private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> Empty = [];",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.Collections.ObjectModel.ReadOnlyCollection<string> Empty = new(new System.Collections.Generic.List<string>());",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.Collections.ObjectModel.ReadOnlyCollection<int> Items = new(new System.Collections.Generic.List<int> { 1, 2 });",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.Collections.ObjectModel.ReadOnlyDictionary<int, string> Map = new(new System.Collections.Generic.Dictionary<int, string> { { 1, \"a\" } });",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.Collections.ObjectModel.ReadOnlyDictionary<System.Type, int> Map = new(new System.Collections.Generic.Dictionary<System.Type, int> { { typeof(int), 1 } });",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.Collections.Immutable.ImmutableArray<int> Empty = System.Collections.Immutable.ImmutableArray<int>.Empty;",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.Collections.Immutable.ImmutableSortedSet<int> Empty = System.Collections.Immutable.ImmutableSortedSet<int>.Empty;",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.Collections.Immutable.ImmutableSortedDictionary<string, int> Empty = System.Collections.Immutable.ImmutableSortedDictionary<string, int>.Empty;",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.Collections.Immutable.ImmutableList<string> Empty = System.Collections.Immutable.ImmutableList<string>.Empty;",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.Collections.Immutable.ImmutableHashSet<int> Empty = System.Collections.Immutable.ImmutableHashSet<int>.Empty;",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.Collections.Immutable.ImmutableDictionary<string, int> Empty = System.Collections.Immutable.ImmutableDictionary<string, int>.Empty;",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.Collections.Immutable.ImmutableHashSet<string> Empty = System.Collections.Immutable.ImmutableHashSet.Create<string>(System.StringComparer.Ordinal);",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.Collections.Immutable.ImmutableHashSet<string> Single = System.Collections.Immutable.ImmutableHashSet.Create(System.StringComparer.Ordinal, \"a\");",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.Collections.Immutable.ImmutableHashSet<string> Names = System.Collections.Immutable.ImmutableHashSet.Create(System.StringComparer.Ordinal, \"a\", \"b\");",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.Collections.Immutable.ImmutableHashSet<string> Names = System.Collections.Immutable.ImmutableHashSet.Create(System.StringComparer.OrdinalIgnoreCase, \"abc\", \"XYZ\");",
        InitializationEffect.FreshValues
    )]
    [TestCase("private static readonly (int, string) Pair = (1, \"a\");", InitializationEffect.FreshValues)]
    [TestCase("private static readonly (int, object) Pair = (1, new object());", InitializationEffect.FreshValues)]
    [TestCase(
        "private static readonly Box Empty = new(); private sealed class Box { private readonly int[] _t; public Box() { _t = Other.Table; } }",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly Box Empty = Box.Default; private sealed class Box { private static readonly int Seed = 1; public static readonly Box Default = new(); private readonly int _s; public Box() { _s = Seed; } }",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly Pair Default = new(1, \"a\"); private sealed record Pair(int A, string B);",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly Tag Default = new(1); private readonly record struct Tag(int Id);",
        InitializationEffect.None
    )]
    [TestCase(
        "private static readonly Primary Default = new(3); private sealed class Primary(int x) { public readonly int X = x; }",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly Derived Default = new(3); private class Base { public Base() { } } private sealed class Derived(int x) : Base { public readonly int X = x; }",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.Threading.Tasks.Task Done = System.Threading.Tasks.Task.CompletedTask;",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.Threading.Tasks.Task Done = System.Threading.Tasks.Task.Delay(0);",
        InitializationEffect.FreshValues
    )]
    [TestCase("private static readonly bool Same = typeof(int) == typeof(int);", InitializationEffect.FreshValues)]
    [TestCase("private static readonly bool Diff = typeof(int) != typeof(string);", InitializationEffect.FreshValues)]
    [TestCase(
        "private static readonly bool Assignable = typeof(object).IsAssignableFrom(typeof(string));",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly bool Subclass = typeof(object).IsSubclassOf(typeof(string));",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly bool Equivalent = typeof(object).IsEquivalentTo(typeof(object));",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly bool SameType = typeof(object).Equals(typeof(string));",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly bool IsRef = System.Runtime.CompilerServices.RuntimeHelpers.IsReferenceOrContainsReferences<string>();",
        InitializationEffect.None
    )]
    [TestCase(
        "private static readonly System.Numerics.BigInteger Unit = System.Numerics.BigInteger.One << 1074;",
        InitializationEffect.FreshValues
    )]
    [TestCase("private static readonly double MinMag = System.Math.ScaleB(1d, -200);", InitializationEffect.None)]
    [TestCase(
        "private static readonly SseLineVal Empty = SseLineVal.Empty; private readonly struct SseLineVal { private readonly string _orig; private readonly int _idx; public string? EventName { get; } internal static SseLineVal Empty { get; } = new(string.Empty, 0, false, null); internal SseLineVal(string o, int c, bool s, string? e) { _orig = o; _idx = c >= 0 ? c + (s ? 2 : 1) : -1; if (_idx >= _orig.Length) { _idx = -1; } EventName = e; } }",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly PdfNameVal Empty = PdfNameVal.Empty; private class PdfBase { } private sealed class PdfNameVal : PdfBase { private readonly string _v; public static readonly PdfNameVal Empty = new PdfNameVal(\"/\"); public PdfNameVal(string v) { if (v == null) throw new System.ArgumentNullException(nameof(v)); if (v.Length == 0 || v[0] != '/') throw new System.ArgumentException(); _v = v; } }",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly IoEmptyRec<int> Default = IoEmptyRec<int>.Default; private abstract record IoBase<A>; private abstract record InvokeBase<A> : IoBase<A>; private sealed record IoEmptyRec<A> : InvokeBase<A> { internal static readonly IoEmptyRec<A> Default = new IoEmptyRec<A>(); }",
        InitializationEffect.FreshValues
    )]
    [TestCase("private static readonly int Length = \"dieci\".Length;", InitializationEffect.None)]
    [TestCase("private static readonly System.DateTime MaxDate = System.DateTime.MaxValue.Date;", InitializationEffect.None)]
    [TestCase(
        "private static readonly System.Threading.Tasks.ValueTask Done = System.Threading.Tasks.ValueTask.CompletedTask;",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.Threading.Tasks.TaskScheduler DefaultScheduler = System.Threading.Tasks.TaskScheduler.Default;",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.TimeSpan Infinite = System.Threading.Timeout.InfiniteTimeSpan;",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.TimeSpan InfiniteRegex = System.Text.RegularExpressions.Regex.InfiniteMatchTimeout;",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.Net.Http.HttpMethod Verb = System.Net.Http.HttpMethod.Get;",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.Net.IPAddress Loopback = System.Net.IPAddress.Loopback;",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.Guid Id = new System.Guid(\"01234567-89ab-cdef-0123-456789abcdef\");",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.Guid Id = new System.Guid(1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11);",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "private static readonly System.Collections.Generic.Dictionary<char, System.Func<int, int>> Handlers = new() { { 'a', MakeHandler(x => x + 1) } }; private static System.Func<int, int> MakeHandler(System.Func<int, int> f) { return n => f(n); }",
        InitializationEffect.FreshValues
    )]
    public void AdmittedShapes(string members, InitializationEffect expected)
    {
        ArgumentNullException.ThrowIfNull(members);

        Assert.That(Classify("public static class C { " + members + " }", "C"), Is.EqualTo(expected));
    }

    [TestCase("en", InitializationEffect.FreshValues)]
    [TestCase("invalid culture!", InitializationEffect.Effectful)]
    public void ResourceManagerConstructionChecksNeutralLanguage(string language, InitializationEffect expected)
    {
        var source = $$"""
            [assembly: System.Resources.NeutralResourcesLanguage("{{language}}")]
            public static class C
            {
                public static System.Resources.ResourceManager Resources { get; } = new(typeof(C).FullName!, typeof(C).Assembly);
            }
            """;
        Assert.That(Classify(source, "C"), Is.EqualTo(expected));
    }

    [TestCase("private static readonly System.StringComparer Comparer = System.StringComparer.CurrentCulture;")]
    [TestCase("private static readonly System.StringComparer Comparer = System.StringComparer.InvariantCulture;")]
    [TestCase("private static readonly int[] Copy = Settable.Mutable;")]
    [TestCase("private static readonly string Copy = Ambient.Name;")]
    [TestCase("private static readonly System.Buffers.SearchValues<char> Chars = System.Buffers.SearchValues.Create(Ambient.Name);")]
    [TestCase("private static readonly System.Globalization.CultureInfo Culture = new(\"en-US\");")]
    [TestCase("private static readonly System.Type Key = typeof(System.Uri);")]
    [TestCase("private static readonly System.Type Key = typeof(Missing.Type);")]
    [TestCase("private static readonly string Machine = System.Environment.MachineName;")]
    [TestCase(
        "private static readonly System.Collections.Generic.Dictionary<System.Type, int> Codes = new() { { typeof(int), 1 }, { typeof(int), 2 } };"
    )]
    [TestCase(
        "private static readonly System.Collections.Generic.Dictionary<System.Type, int> Codes = new() { { typeof(nint), 1 }, { typeof(System.IntPtr), 2 } };"
    )]
    [TestCase(
        "private static readonly System.Collections.Generic.Dictionary<System.Type, int> Codes = "
            + "new() { { typeof((int A, int B)), 1 }, { typeof((int, int)), 2 } };"
    )]
    [TestCase(
        "private static readonly System.Collections.Generic.Dictionary<System.Type, int> Codes = new() { { typeof(System.Uri), 1 } };"
    )]
    [TestCase("private static readonly System.Collections.Generic.HashSet<object> Keys = new() { typeof(int) };")]
    [TestCase("private static readonly System.Collections.Concurrent.ConcurrentQueue<int> Queue = new(new[] { 1 });")]
    [TestCase("private static readonly System.TimeSpan Timeout = System.TimeSpan.FromSeconds(1e7);")]
    [TestCase("private static readonly System.TimeSpan Timeout = System.TimeSpan.FromSeconds(double.NaN);")]
    [TestCase("private static readonly System.TimeSpan Timeout = System.TimeSpan.FromSeconds(double.PositiveInfinity);")]
    [TestCase("private static readonly System.TimeSpan Timeout = System.TimeSpan.FromDays(long.MinValue);")]
    [TestCase("private static int seconds = 3; private static readonly System.TimeSpan Timeout = System.TimeSpan.FromSeconds(seconds);")]
    [TestCase("private static readonly System.TimeSpan Timeout = System.TimeSpan.FromTicks(2000000);")]
    [TestCase(
        "private static readonly System.Text.RegularExpressions.Regex Pattern = new(\"a\", System.Text.RegularExpressions.RegexOptions.None, System.TimeSpan.FromTicks(5));"
    )]
    [TestCase(
        "private static readonly System.Collections.Generic.Dictionary<decimal, int> Map = new() { { 1m, 2 }, { 1.00m, 3 } };"
    )]
    [TestCase("private static readonly System.TimeSpan Timeout = System.TimeSpan.Parse(\"00:00:05\");")]
    [TestCase("private static readonly System.Threading.SemaphoreSlim Gate = new(-1);")]
    [TestCase("private static readonly System.Threading.SemaphoreSlim Gate = new(2, 1);")]
    [TestCase("private static readonly System.Threading.SemaphoreSlim Gate = new(0, 0);")]
    [TestCase("private static readonly System.Threading.SemaphoreSlim Gate = new(maxCount: 1, initialCount: 2);")]
    [TestCase("private static readonly System.Threading.SemaphoreSlim Gate = new(maxCount: 0, initialCount: 1);")]
    [TestCase("private static int count = 1; private static readonly System.Threading.SemaphoreSlim Gate = new(count);")]
    [TestCase("private static readonly System.Lazy<int> Size = new(() => 4, (System.Threading.LazyThreadSafetyMode)7);")]
    [TestCase("private static System.Func<int> Factory = () => 4; private static readonly System.Lazy<int> Size = new(Factory);")]
    [TestCase("private static bool flag = true; private static readonly System.Lazy<int> Size = new(() => 4, flag);")]
    [TestCase("private static readonly System.Lazy<int> Size = new();")]
    [TestCase("private static readonly System.Text.UTF8Encoding Utf8 = new(Ambient.Name.Length > 0);")]
    [TestCase("private static int NotConstant = 1; private static readonly System.Version Floor = new(-1, 0);")]
    [TestCase("private static int NotConstant = 1; private static readonly System.Version Floor = new(0, -1, 0);")]
    [TestCase("private static int NotConstant = 1; private static readonly System.Version Floor = new(0, 0, 0, -5);")]
    [TestCase("private static int NotConstant = 1; private static readonly System.Version Floor = new(NotConstant, 1);")]
    [TestCase("private static long NotConstant = 1; private static readonly System.DateTime Epoch = new(2021, 2, 29);")]
    [TestCase("private static long NotConstant = 1; private static readonly System.DateTime Epoch = new(1900, 2, 29);")]
    [TestCase("private static long NotConstant = 1; private static readonly System.DateTime Epoch = new(0, 1, 1);")]
    [TestCase("private static long NotConstant = 1; private static readonly System.DateTime Epoch = new(10000, 1, 1);")]
    [TestCase("private static long NotConstant = 1; private static readonly System.DateTime Epoch = new(2020, 13, 1);")]
    [TestCase("private static long NotConstant = 1; private static readonly System.DateTime Epoch = new(2020, 0, 1);")]
    [TestCase("private static long NotConstant = 1; private static readonly System.DateTime Epoch = new(2020, 4, 31);")]
    [TestCase("private static long NotConstant = 1; private static readonly System.DateTime Epoch = new(2020, 1, 0);")]
    [TestCase("private static long NotConstant = 1; private static readonly System.DateTime Epoch = new(2020, 1, 1, 24, 0, 0);")]
    [TestCase("private static long NotConstant = 1; private static readonly System.DateTime Epoch = new(2020, 1, 1, 0, 60, 0);")]
    [TestCase("private static long NotConstant = 1; private static readonly System.DateTime Epoch = new(2020, 1, 1, 0, 0, 60);")]
    [TestCase("private static long NotConstant = 1; private static readonly System.DateTime Epoch = new(2020, 1, 1, -1, 0, 0);")]
    [TestCase("private static long NotConstant = 1; private static readonly System.DateTime Epoch = new(-1L);")]
    [TestCase("private static long NotConstant = 1; private static readonly System.DateTime Epoch = new(3155378976000000000L);")]
    [TestCase("private static long NotConstant = 1; private static readonly System.DateTime Epoch = new(1L, (System.DateTimeKind)3);")]
    [TestCase("private static long NotConstant = 1; private static readonly System.DateTime Epoch = new(NotConstant, 1, 1);")]
    [TestCase("private static long NotConstant = 1; private static readonly System.DateTime Epoch = new(NotConstant);")]
    [TestCase("private static readonly System.DateTime Epoch = new System.DateTime(2020, 1, 1, 0, 0, 0, 1000);")]
    [TestCase("private static readonly System.DateTime Epoch = new System.DateTime(2020, 1, 1, 0, 0, 0, -1);")]
    [TestCase("private static readonly System.DateTime Epoch = new System.DateTime(2020, 1, 1, 0, 0, 0, 1000, System.DateTimeKind.Utc);")]
    [TestCase("private static readonly System.DateTime Epoch = new System.DateTime(2020, 2, 30, 0, 0, 0, 5);")]
    [TestCase("private static readonly System.DateTime Epoch = new(day: 2020, month: 1, year: 1);")]
    [TestCase("private static readonly System.DateTime Epoch = new(day: 2020, month: 1, year: 1, hour: 0, minute: 0, second: 0);")]
    [TestCase("private static readonly System.DateTime Epoch = new(millisecond: 2020, second: 1, minute: 1, hour: 0, day: 0, month: 0, year: 1);")]
    [TestCase("private static readonly System.DateTimeOffset Stamp = new(1900, 2, 29, 0, 0, 0, System.TimeSpan.Zero);")]
    [TestCase("private static readonly System.DateTimeOffset Stamp = new(2015, 1, 1, 0, 0, 60, System.TimeSpan.Zero);")]
    [TestCase("private static readonly System.DateTimeOffset Stamp = new(2015, 1, 1, 0, 0, 0, System.TimeSpan.FromHours(15));")]
    [TestCase(
        "private static readonly System.DateTimeOffset Stamp = new(year: 2015, day: 1, month: 15, hour: 0, minute: 0, second: 0, offset: System.TimeSpan.Zero);"
    )]
    [TestCase("private static readonly System.Version Floor = new(\"1\");")]
    [TestCase("private static readonly System.Version Floor = new(\"1.2.3.4.5\");")]
    [TestCase("private static readonly System.Version Floor = new(\"1.-2\");")]
    [TestCase("private static readonly System.Version Floor = new(\" 1.2\");")]
    [TestCase("private static readonly System.Version Floor = new(\"a.b\");")]
    [TestCase("private static readonly System.Version Floor = new(\"1.9999999999\");")]
    [TestCase("private static readonly System.Version Floor = new(\"1..2\");")]
    [TestCase("private static readonly System.Version Floor = new(\"1.2.\");")]
    [TestCase("private static readonly System.Version Floor = new(\"\");")]
    [TestCase("private static readonly System.Net.Http.HttpMethod Verb = new(\"\");")]
    [TestCase("private static readonly System.Net.Http.HttpMethod Verb = new(\"GE T\");")]
    [TestCase("private static readonly System.Net.Http.HttpMethod Verb = new(\"a/b\");")]
    [TestCase("private static readonly System.Net.Http.HttpMethod Verb = new(\"GET\\n\");")]
    [TestCase("private static readonly System.Net.Http.HttpMethod Verb = new(\"café\");")]
    [TestCase("private static string name = \"x\"; private static readonly System.Net.Http.HttpMethod Verb = new(name);")]
    [TestCase("private static readonly System.Net.Http.HttpRequestOptionsKey<string> Key = new((string)null);")]
    [TestCase("private static readonly System.Threading.Tasks.Task<object> Boxed = System.Threading.Tasks.Task.FromResult(new object());")]
    [TestCase(
        "private static int n = 1; private static readonly System.Threading.Tasks.Task<int> Counted = System.Threading.Tasks.Task.FromResult(n);"
    )]
    [TestCase("private static readonly string Name = typeof(System.Uri).Name;")]
    [TestCase("private static readonly string Full = typeof(System.Uri).FullName;")]
    [TestCase("private static readonly string Name = typeof(int).Assembly.FullName;")]
    [TestCase("private static readonly System.Reflection.Assembly Asm = typeof(int).Assembly;")]
    [TestCase("private static readonly bool Instance = typeof(object).IsInstanceOfType(typeof(string));")]
    [TestCase("private static readonly System.Threading.AsyncLocal<int> Current = new(static args => { });")]
    [TestCase("private static readonly System.Text.RegularExpressions.Regex Pattern = new(\"(\");")]
    [TestCase("private static readonly System.Text.RegularExpressions.Regex Pattern = new(\"\\\\q\");")]
    [TestCase(
        "private static string pattern = \"a\"; private static readonly System.Text.RegularExpressions.Regex Pattern = new(pattern);"
    )]
    [TestCase(
        "private static readonly System.Text.RegularExpressions.Regex Pattern = new(\"a\", System.Text.RegularExpressions.RegexOptions.RightToLeft);"
    )]
    [TestCase(
        "private static readonly System.Text.RegularExpressions.Regex Pattern = new(\"a\", System.Text.RegularExpressions.RegexOptions.ECMAScript);"
    )]
    [TestCase(
        "private static readonly System.Text.RegularExpressions.Regex Pattern = new(\"a\", (System.Text.RegularExpressions.RegexOptions)1024);"
    )]
    [TestCase(
        "private static readonly System.Text.RegularExpressions.Regex Pattern = new(\"a\", System.Text.RegularExpressions.RegexOptions.None, System.TimeSpan.FromSeconds(0));"
    )]
    [TestCase(
        "private static readonly System.Text.RegularExpressions.Regex Pattern = new(\"a\", System.Text.RegularExpressions.RegexOptions.None, System.TimeSpan.FromSeconds(-1));"
    )]
    [TestCase(
        "private static readonly System.Text.RegularExpressions.Regex Pattern = new(\"a\", System.Text.RegularExpressions.RegexOptions.None, System.TimeSpan.FromDays(100));"
    )]
    [TestCase(
        "private static readonly System.Text.RegularExpressions.Regex Pattern = new(\"a\", System.Text.RegularExpressions.RegexOptions.None, System.TimeSpan.FromMilliseconds(0.5));"
    )]
    [TestCase(
        "private static System.TimeSpan limit = System.TimeSpan.FromSeconds(1); private static readonly System.Text.RegularExpressions.Regex Pattern = new(\"a\", System.Text.RegularExpressions.RegexOptions.None, limit);"
    )]
    [TestCase("private static readonly System.Threading.AsyncLocal<System.Uri> Current = new();")]
    [TestCase("private static readonly System.Lazy<System.Uri> Address = new(() => null);")]
    [TestCase("private static readonly System.Globalization.CultureInfo Culture = System.Globalization.CultureInfo.CurrentCulture;")]
    [TestCase("private static readonly System.DateTime Now = System.DateTime.UtcNow;")]
    [TestCase("private static readonly System.Guid Id = System.Guid.NewGuid();")]
    [TestCase("private static readonly System.Collections.BitArray Bits = new(-1);")]
    [TestCase("private static readonly System.Collections.BitArray Bits = new(65537);")]
    [TestCase("private static readonly System.Threading.ThreadLocal<int> Local = new((System.Func<int>)null);")]
    [TestCase("private static readonly System.Lazy<int> Size = new((System.Func<int>)null);")]
    [TestCase("private static readonly System.Threading.ThreadLocal<System.Uri> Local = new(() => null);")]
    [TestCase("private static readonly byte[] Buffer = System.GC.AllocateUninitializedArray<byte>(-1);")]
    [TestCase("private static readonly byte[] Buffer = System.GC.AllocateUninitializedArray<byte>(0x80001);")]
    [TestCase("private static readonly int[] Buffer = System.GC.AllocateUninitializedArray<int>(65537);")]
    [TestCase("private static readonly byte[] Buffer = System.GC.AllocateUninitializedArray<byte>(16, true);")]
    [TestCase("private static readonly System.Uri[] Buffer = System.GC.AllocateUninitializedArray<System.Uri>(4);")]
    [TestCase("private static readonly System.Collections.ObjectModel.ReadOnlyCollection<int> Items = new(null);")]
    [TestCase(
        "private static readonly System.Collections.ObjectModel.ReadOnlyCollection<int> Items = new(new System.Collections.Generic.List<int>(-1));"
    )]
    [TestCase(
        "private static readonly System.Collections.ObjectModel.ReadOnlyCollection<string> Items = new(new System.Collections.Generic.List<string> { Ambient.Name });"
    )]
    [TestCase(
        "private static readonly System.Collections.ObjectModel.ReadOnlyDictionary<int, int> Map = new((System.Collections.Generic.IDictionary<int, int>)null);"
    )]
    [TestCase(
        "private static readonly System.Collections.ObjectModel.ReadOnlyDictionary<int, int> Map = new(new System.Collections.Generic.Dictionary<int, int> { { 1, 2 }, { 1, 3 } });"
    )]
    [TestCase(
        "private static readonly System.Collections.Immutable.ImmutableArray<System.Uri> Empty = System.Collections.Immutable.ImmutableArray<System.Uri>.Empty;"
    )]
    [TestCase(
        "private static readonly System.Collections.Immutable.ImmutableHashSet<string> Names = System.Collections.Immutable.ImmutableHashSet.Create(System.StringComparer.CurrentCulture, \"a\");"
    )]
    [TestCase(
        "private static readonly System.Collections.Immutable.ImmutableHashSet<string> Names = System.Collections.Immutable.ImmutableHashSet.Create(System.StringComparer.OrdinalIgnoreCase, \"café\");"
    )]
    [TestCase(
        "private static readonly System.Collections.Immutable.ImmutableHashSet<string> Names = System.Collections.Immutable.ImmutableHashSet.Create(System.StringComparer.OrdinalIgnoreCase, \"a\", \"café\");"
    )]
    [TestCase(
        "private static readonly System.Collections.Immutable.ImmutableHashSet<string> Names = System.Collections.Immutable.ImmutableHashSet.Create(System.StringComparer.Ordinal, (string)null);"
    )]
    [TestCase(
        "private static readonly System.Collections.Immutable.ImmutableHashSet<string> Names = System.Collections.Immutable.ImmutableHashSet.Create(System.StringComparer.Ordinal, (string[])null);"
    )]
    [TestCase(
        "private static readonly System.Collections.Immutable.ImmutableHashSet<int> Numbers = System.Collections.Immutable.ImmutableHashSet.Create<int>(null, 1);"
    )]
    [TestCase(
        "private static readonly System.Collections.Immutable.ImmutableHashSet<string> Names = System.Collections.Immutable.ImmutableHashSet.Create(System.StringComparer.Ordinal, Ambient.Name);"
    )]
    [TestCase("private static readonly (int, string) Pair = (1, Ambient.Name);")]
    [TestCase(
        "private static readonly Box Bad = new(); private sealed class Box { private readonly int[] _t; public Box() { _t = Settable.Mutable; } }"
    )]
    [TestCase("private static readonly Box Cycle = new(); private sealed class Box { public static readonly Box Back = C.Cycle; }")]
    [TestCase(
        "private static readonly Sub Bad = new(null); private record Base(int X); private sealed record Sub : Base { public Sub(Base other) : base(other) { } }"
    )]
    [TestCase("private static readonly System.Guid BadId = new System.Guid(\"not-a-guid\");")]
    [TestCase("private static readonly System.Guid NullId = new System.Guid((string)null);")]
    [TestCase("private static readonly System.Net.Mime.ContentType Ct = new(\"text/plain; charset=\\\"unterminated\");")]
    [TestCase("private static readonly System.Net.Mime.ContentType Ct = new(\"text/plain; a=b/c\");")]
    [TestCase("private static readonly System.Net.Mime.ContentType Ct = new(\"text/plain; a=b c\");")]
    [TestCase("private static readonly System.Net.Mime.ContentType Ct = new(\"text/plain; a=b=c\");")]
    [TestCase("private static readonly System.Net.Mime.ContentType Ct = new(\"text/plain; a=1; A=2\");")]
    [TestCase("private static readonly int DynamicLen = Ambient.Name.Length;")]
    [TestCase(
        "private static readonly System.Func<int, int> BadHandler = MakeHandler(); private static System.Func<int, int> MakeHandler() { _ = Ambient.Name; return n => n; }"
    )]
    [TestCase("private static readonly Derived Bad = new(1); private record Base(int X); private sealed record Derived(int X) : Base(X);")]
    public void NearMissesStayEffectful(string members)
    {
        ArgumentNullException.ThrowIfNull(members);

        Assert.That(Classify("public static class C { " + members + " }", "C"), Is.EqualTo(InitializationEffect.Effectful));
    }

    [TestCase(16, InitializationEffect.FreshValues)]
    [TestCase(65537, InitializationEffect.Effectful)]
    public void AnInitializerCollectionIsBoundedInSize(int count, InitializationEffect expected)
    {
        var entries = string.Join(", ", Enumerable.Range(0, count));

        Assert.That(
            Classify(
                "public static class C { private static readonly System.Collections.Generic.List<int> Items = new() { " + entries + " }; }",
                "C"
            ),
            Is.EqualTo(expected)
        );
    }

    [TestCase("System.TimeSpan Wait = System.TimeSpan.FromSeconds(30);")]
    [TestCase("System.TimeSpan Wait = System.TimeSpan.FromTicks(30);")]
    [TestCase("System.Collections.Generic.HashSet<decimal> Keys = new() { 1m, 2m };")]
    [TestCase("System.Collections.Immutable.ImmutableSortedSet<int> Empty = System.Collections.Immutable.ImmutableSortedSet<int>.Empty;")]
    [TestCase("System.Text.ASCIIEncoding Text = new();")]
    [TestCase("System.DateTimeOffset Epoch = new(2015, 1, 1, 0, 0, 0, System.TimeSpan.Zero);")]
    [TestCase("System.Threading.AsyncLocal<int> Current = new();")]
    [TestCase("System.Lazy<int> Size = new(() => 4);")]
    [TestCase("System.Threading.SemaphoreSlim Gate = new(1, 2);")]
    public void ATypeWithFrameworkValuesIsAdmitted(string field)
    {
        var members =
            "int Target(Box b, int n) { return b.A(n); } public sealed class Box { private static readonly "
            + field
            + " public int A(int n) { return n; } }";
        using var subject = TypedProgramSubject.Create(members);
        var compilation = subject.Graph.OriginalOperation.SemanticModel!.Compilation;
        var box = compilation.GetTypeByMetadataName("Subject+Box") ?? compilation.GetTypeByMetadataName("C+Box");

        Assert.That(box, Is.Not.Null);

        var session = TotalSourceCallSession.CreatePrepared(
            compilation,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(session.HasNoTypeInitialization(box!), Is.True);
    }

    [Test]
    public void ATypeWithAConstantRegexIsAdmitted()
    {
        const string members =
            "int Target(Box b, int n) { return b.A(n); } public sealed class Box { "
            + "private static readonly System.Text.RegularExpressions.Regex Pattern = new(\"a+\"); public int A(int n) { return n; } }";
        using var subject = TypedProgramSubject.Create(members);
        var compilation = subject.Graph.OriginalOperation.SemanticModel!.Compilation;
        var box = compilation.GetTypeByMetadataName("Subject+Box") ?? compilation.GetTypeByMetadataName("C+Box");

        Assert.That(box, Is.Not.Null);

        var session = TotalSourceCallSession.CreatePrepared(
            compilation,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(session.HasNoTypeInitialization(box!), Is.True);
    }

    [TestCase("private static readonly System.Text.Encoding Utf8 = System.Text.Encoding.UTF8;")]
    [TestCase("private static readonly System.Text.Encoding Text = System.Text.Encoding.ASCII;")]
    [TestCase("private static readonly System.Text.Encoding Text = System.Text.Encoding.Unicode;")]
    [TestCase("private static readonly System.Text.Encoding Text = System.Text.Encoding.BigEndianUnicode;")]
    [TestCase("private static readonly System.Text.Encoding Text = System.Text.Encoding.UTF32;")]
    [TestCase("private static readonly System.Text.Encoding Text = System.Text.Encoding.Latin1;")]
    [TestCase("private static readonly System.Text.UTF8Encoding Utf8 = new();")]
    [TestCase("private static readonly System.Text.Encoding Utf8 = new System.Text.UTF8Encoding();")]
    [TestCase("private static readonly System.Text.ASCIIEncoding Text = new();")]
    [TestCase("private static readonly System.Text.UnicodeEncoding Text = new();")]
    [TestCase("private static readonly System.Text.UTF32Encoding Text = new();")]
    public void TheFrameworkEncodingsAreFresh(string members)
    {
        ArgumentNullException.ThrowIfNull(members);

        var source = "public static class C { " + members + " }";

        Assert.That(Classify(source, "C"), Is.EqualTo(InitializationEffect.FreshValues));
    }

    [Test]
    public void TheFrameworkLockIsFresh()
    {
        const string members = "private static readonly System.Threading.Lock Gate = new();";
        var directory = Directory
            .GetDirectories(DotnetRoot.Path + "/packs/Microsoft.NETCore.App.Ref", "9.*")
            .Order(StringComparer.Ordinal)
            .Last();
        var references = Directory
            .GetFiles(Path.Combine(directory, "ref", "net9.0"), "*.dll")
            .Select(static path => (MetadataReference)MetadataReference.CreateFromFile(path));
        var token = TestContext.CurrentContext.CancellationToken;
        var compilation = CSharpCompilation.Create(
            "LockAdmission",
            [CSharpSyntaxTree.ParseText("public static class C { " + members + " }", cancellationToken: token)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );

        Assert.That(
            TypeInitialization.Classify(compilation, compilation.GetTypeByMetadataName("C")!, token),
            Is.EqualTo(InitializationEffect.FreshValues)
        );
    }

    [TestCase("private static readonly System.Text.Encoding Text = System.Text.Encoding.Default;")]
    [TestCase("private static readonly System.Text.Encoding Text = System.Text.Encoding.GetEncoding(\"utf-8\");")]
    [TestCase("private static readonly string Text = System.Text.Encoding.UTF8.WebName;")]
    [TestCase("private static readonly byte[] Bytes = System.Text.Encoding.UTF8.GetBytes(\"a\");")]
    public void OtherEncodingValuesStayEffectful(string members)
    {
        ArgumentNullException.ThrowIfNull(members);

        Assert.That(Classify("public static class C { " + members + " }", "C"), Is.EqualTo(InitializationEffect.Effectful));
    }

    [Test]
    public void ATypeWithAFrameworkEncodingIsAdmitted()
    {
        const string members =
            "int Target(Box b, int n) { return b.A(n); } public sealed class Box { "
            + "private static readonly System.Text.Encoding Utf8 = System.Text.Encoding.UTF8; public int A(int n) { return n; } }";
        using var subject = TypedProgramSubject.Create(members);
        var compilation = subject.Graph.OriginalOperation.SemanticModel!.Compilation;
        var box = compilation.GetTypeByMetadataName("Subject+Box") ?? compilation.GetTypeByMetadataName("C+Box");

        Assert.That(box, Is.Not.Null);

        var session = TotalSourceCallSession.CreatePrepared(
            compilation,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(session.HasNoTypeInitialization(box!), Is.True);
    }

    [Test]
    public void ALargeAdmittedCalleeUnderAReferenceCalleeStillLowers()
    {
        var members =
            "int Target(int n) { Clock.Out(out var x); "
            + "Read(ref n); return x + n; } "
            + "static void Read(ref int value) { value = Helper.Deep(value); } "
            + "public static class Clock { private static readonly System.TimeSpan Wait = System.TimeSpan.FromSeconds(1); "
            + "public static void Out(out int value) { value = 1; } } "
            + "public static class Helper { public static int Deep(int n) { "
            + string.Concat(Enumerable.Repeat("n = Box.A(n); ", 60))
            + "return n; } } "
            + "public static class Box { private static readonly System.Text.RegularExpressions.Regex Pattern = new(\"a+\"); "
            + "public static int A(int n) { "
            + string.Concat(Enumerable.Repeat("n = n + 1; ", 200))
            + "return n; } }";
        using var subject = TypedProgramSubject.Create(members);

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.True);
    }

    [Test]
    public void AFrameworkObjectOfATypeParameterStaysEffectful()
    {
        Assert.That(
            Classify("public static class C<T> { private static readonly System.Threading.AsyncLocal<T> Current = new(); }", "C`1"),
            Is.EqualTo(InitializationEffect.Effectful)
        );
    }

    [TestCase("public static class C<T> { private static readonly System.Type Key = typeof(T); }", "C`1", InitializationEffect.FreshValues)]
    [TestCase(
        "public static class C<T, U> { private static readonly System.Type Key = typeof(U); }",
        "C`2",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "public class C<T> { public sealed class D { private static readonly System.Type Key = typeof(T); } }",
        "C`1+D",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "public static class C<T> { private static readonly System.Type Key = typeof(System.Collections.Generic.List<T>); }",
        "C`1",
        InitializationEffect.FreshValues
    )]
    [TestCase("public static class C<T> { private static readonly System.Type Key = typeof(T[]); }", "C`1", InitializationEffect.FreshValues)]
    [TestCase(
        "public static class C<T> { private static readonly System.Type Key = typeof(System.Collections.Generic.Dictionary<string, T[]>); }",
        "C`1",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "public static class C<T> { private static readonly System.Type Key = typeof(System.Collections.Generic.List<T>.Enumerator); }",
        "C`1",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "public static class C<T> { private static readonly bool References = System.Runtime.CompilerServices.RuntimeHelpers.IsReferenceOrContainsReferences<T[]>(); }",
        "C`1",
        InitializationEffect.None
    )]
    [TestCase(
        "public static class C<T> { private static readonly System.Type Key = typeof(System.Collections.Generic.Dictionary<T, System.Uri>); }",
        "C`1",
        InitializationEffect.Effectful
    )]
    [TestCase(
        Layouts + "public static class C<T> { private static readonly System.Type Key = typeof(System.Collections.Generic.Dictionary<T, BadLayout>); }",
        "C`1",
        InitializationEffect.Effectful
    )]
    [TestCase(
        "public static class C<T> { private static readonly System.Collections.Generic.Dictionary<System.Type, int> Keys = new() { { typeof(T[]), 1 }, { typeof(int[]), 2 } }; }",
        "C`1",
        InitializationEffect.Effectful
    )]
    [TestCase(
        "public static class C<T> { private static readonly System.Collections.Generic.HashSet<System.Type> Keys = new() { typeof(T) }; }",
        "C`1",
        InitializationEffect.Effectful
    )]
    [TestCase(
        "public static class C<T> { private static readonly System.Collections.Generic.Dictionary<System.Type, int> Keys = new() { { typeof(T), 1 }, { typeof(int), 2 } }; }",
        "C`1",
        InitializationEffect.Effectful
    )]
    [TestCase(
        "public static class C { private static readonly System.Type Key = Of<int>(); private static System.Type Of<T>() => typeof(T); }",
        "C",
        InitializationEffect.Effectful
    )]
    public void TypeOfATypeParameterIsAdmittedOnlyForTheTypeBeingInitialized(string source, string type, InitializationEffect expected)
    {
        Assert.That(Classify(source, type), Is.EqualTo(expected));
    }

    [Test]
    public void GenericCacheInitializersAreAccountedForAtTheCallSite()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int x) => Buffer<int>.Identity(x);",
            """
            public static class Buffer<T>
            {
                private static readonly System.Type Key = typeof(T[]);
                private static readonly T[][] Empty = System.Array.Empty<T[]>();
                public static int Identity(int value) => value;
            }
            """
        );
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
            Assert.That(lowered.SourceInitializationEffectsComplete, Is.True);
            Assert.That(lowered.SourceInitializationAllocates, Is.True);
        }
    }

    [Test]
    public void ArrayElementLoadabilityWithoutAnOwnerRejectsOpenTypes()
    {
        using var subject = TypedProgramSubject.Create("int Target() => 1;", "public static class Foreign<T> { }");
        var compilation = (CSharpCompilation)subject.Compilation;
        var parameter = compilation.GetTypeByMetadataName("Foreign`1")!.TypeParameters[0];
        var element = compilation.CreateArrayTypeSymbol(parameter);

        Assert.That(TypeInitialization.CanLoadArrayElement(compilation, element, TestContext.CurrentContext.CancellationToken), Is.False);
    }

    private const string Size = """
        public struct Size
        {
            public static readonly Size MinValue = FromBits(long.MinValue);
            public static readonly Size MaxValue = FromBits(long.MaxValue);
            public Size(double bytes) : this()
            {
                Bits = (long)System.Math.Ceiling(bytes * 8);
                Bytes = bytes;
                Kilobytes = -bytes / 1024;
            }
            public long Bits { get; private set; }
            public double Bytes { get; private set; }
            public double Kilobytes { get; private set; }
            public static Size FromBits(long value) { return new Size(value / (double)8); }
        }
        """;

    [Test]
    public void FloatingPointClosedComputationIsAdmitted()
    {
        Assert.That(Classify(Size, "Size"), Is.EqualTo(InitializationEffect.None));
    }

    [TestCase("(long)System.Math.Ceiling(bytes * 8)", "checked((long)System.Math.Ceiling(bytes * 8))")]
    [TestCase("Bytes = bytes;", "Bytes = (double)(decimal)bytes;")]
    [TestCase("(long)System.Math.Ceiling(bytes * 8)", "(long)System.Math.Log(bytes)")]
    [TestCase("Bytes = bytes;", "Bytes = bytes > 0 ? bytes : 0;")]
    public void FloatingPointNearMissesStayEffectful(string original, string replacement)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(replacement);

        Assert.That(
            Classify(Size.Replace(original, replacement, StringComparison.Ordinal), "Size"),
            Is.EqualTo(InitializationEffect.Effectful)
        );
    }

    [TestCase("64", "0", "long", "", "System.Environment.MachineName", InitializationEffect.Effectful)]
    [TestCase("64", "0", "long", "", "string.Empty", InitializationEffect.FreshValues)]
    [TestCase("72", "0", "long", "", "string.Empty", InitializationEffect.FreshValues)]
    [TestCase("64", "8", "long", "", "string.Empty", InitializationEffect.FreshValues)]
    [TestCase("64", "0", "int", "", "string.Empty", InitializationEffect.FreshValues)]
    [TestCase(
        "64",
        "0",
        "long",
        "[System.Runtime.InteropServices.FieldOffset(0)] public int Other;",
        "string.Empty",
        InitializationEffect.Effectful
    )]
    public void ATypeComparisonCanSelectAStringForASingleFixedBuffer(
        string size,
        string offset,
        string element,
        string extraField,
        string alternative,
        InitializationEffect expected
    )
    {
        ArgumentNullException.ThrowIfNull(size);
        ArgumentNullException.ThrowIfNull(offset);
        ArgumentNullException.ThrowIfNull(element);
        ArgumentNullException.ThrowIfNull(extraField);
        ArgumentNullException.ThrowIfNull(alternative);

        var source = $$"""
            [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit, Size = {{size}})]
            public unsafe struct Bucket
            {
                [System.Runtime.InteropServices.FieldOffset({{offset}})]
                public fixed {{element}} Entries[8];
                {{extraField}}
            }
            public sealed class Allocator<T>
            {
                private static readonly string Text = typeof(T) != typeof(Bucket) ? {{alternative}} : "Full";
            }
            """;

        Assert.That(Classify(source, "Allocator`1"), Is.EqualTo(expected));
    }

    [TestCase(
        "public unsafe struct Packet { public fixed byte Data[16]; public fixed long Stamp[2]; } "
            + "public static class C { private static readonly System.Type Key = typeof(Packet); }",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit, Size = 72)] "
            + "public unsafe struct Packet { [System.Runtime.InteropServices.FieldOffset(8)] public fixed int Data[8]; } "
            + "public static class C { private static readonly System.Type Key = typeof(Packet); }",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "public unsafe struct Packet { public fixed byte Data[16]; } "
            + "public static class C { private static readonly Packet[] Items = System.Array.Empty<Packet>(); }",
        InitializationEffect.FreshValues
    )]
    [TestCase(
        "[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit)] "
            + "public unsafe struct Packet { [System.Runtime.InteropServices.FieldOffset(0)] public fixed byte Data[16]; "
            + "[System.Runtime.InteropServices.FieldOffset(0)] public int Other; } "
            + "public static class C { private static readonly System.Type Key = typeof(Packet); }",
        InitializationEffect.Effectful
    )]
    [TestCase(
        "[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit)] "
            + "public struct Overlap { [System.Runtime.InteropServices.FieldOffset(0)] public int Number; "
            + "[System.Runtime.InteropServices.FieldOffset(0)] public long Wide; } "
            + "public unsafe struct Packet { public fixed Overlap Data[2]; } "
            + "public static class C { private static readonly System.Type Key = typeof(Packet); }",
        InitializationEffect.Effectful
    )]
    public void FixedBufferStructsAreLoadableWhenTheirElementsAre(string source, InitializationEffect expected)
    {
        Assert.That(Classify(source, "C"), Is.EqualTo(expected));
    }

    private const string Layouts = """
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit)]
        public struct BadLayout
        {
            [System.Runtime.InteropServices.FieldOffset(0)] public object Reference;
            [System.Runtime.InteropServices.FieldOffset(0)] public int Number;
        }
        public struct Holder { public BadLayout Inner; }
        public static class Outer { [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit)] public struct Nested { } public sealed class Inside { } }
        public struct Plain { public int Value; public string Name; }
        public sealed class Constrained<T> where T : struct { }
        """;

    [Test]
    public void StaticPartialPropertyCanInitializeInItsImplementation()
    {
        Assert.That(
            Classify(
                """
                public static partial class C {
                    public static partial int Value { get; set; }
                    public static partial int Value { get => field; set => field = value; } = Fail();
                    static int Fail() => throw new System.Exception();
                }
                """,
                "C"
            ),
            Is.EqualTo(InitializationEffect.Effectful)
        );
    }

    [TestCase("new T[0]")]
    [TestCase("System.Array.Empty<T>()")]
    [TestCase("[]")]
    public void ArrayOfAnAlreadyLoadedTypeParameterIsFresh(string expression)
    {
        ArgumentNullException.ThrowIfNull(expression);

        Assert.That(
            Classify("public static class C<T> { public static readonly T[] Items = " + expression + "; }", "C`1"),
            Is.EqualTo(InitializationEffect.FreshValues)
        );
    }

    [TestCase("new T[0][]")]
    [TestCase("System.Array.Empty<T[]>()")]
    [TestCase("[]")]
    public void NestedArraysOfAnAlreadyLoadedTypeParameterAreFresh(string expression)
    {
        ArgumentNullException.ThrowIfNull(expression);

        Assert.That(
            Classify("public static class C<T> { public static readonly T[][] Items = " + expression + "; }", "C`1"),
            Is.EqualTo(InitializationEffect.FreshValues)
        );
    }

    [TestCase("new BadLayout[0]")]
    [TestCase("System.Array.Empty<BadLayout>()")]
    [TestCase("[]")]
    public void EmptyArrayStillRequiresLoadableElements(string expression)
    {
        ArgumentNullException.ThrowIfNull(expression);

        Assert.That(
            Classify(Layouts + "public static class C { private static readonly BadLayout[] Items = " + expression + "; }", "C"),
            Is.EqualTo(InitializationEffect.Effectful)
        );
    }

    [TestCase("typeof(BadLayout)")]
    [TestCase("typeof(BadLayout[])")]
    [TestCase("typeof(Holder)")]
    [TestCase("typeof(System.Collections.Generic.IEnumerable<BadLayout>)")]
    [TestCase("typeof(Outer.Nested)")]
    [TestCase("typeof(Constrained<string>)")]
    public void TypeOfAnUnloadableTypeStaysEffectful(string typeOf)
    {
        ArgumentNullException.ThrowIfNull(typeOf);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                Classify(Layouts + "public static class C { private static readonly System.Type Key = " + typeOf + "; }", "C"),
                Is.EqualTo(InitializationEffect.Effectful)
            );
            Assert.That(
                Classify(
                    Layouts
                        + "public static class C { private static readonly System.Collections.Generic.HashSet<System.Type> Keys = new() { "
                        + typeOf
                        + " }; }",
                    "C"
                ),
                Is.EqualTo(InitializationEffect.Effectful)
            );
        }
    }

    [TestCase("typeof(Plain)")]
    [TestCase("typeof(Outer.Inside)")]
    [TestCase("typeof(Constrained<int>)")]
    public void TypeOfALoadableSourceTypeIsAdmitted(string typeOf)
    {
        ArgumentNullException.ThrowIfNull(typeOf);

        Assert.That(
            Classify(Layouts + "public static class C { private static readonly System.Type Key = " + typeOf + "; }", "C"),
            Is.EqualTo(InitializationEffect.FreshValues)
        );
    }

    [TestCase("System.Array.Empty<int>()")]
    [TestCase("new int[2]")]
    public void SynchronizedGetterStaysEffectful(string value)
    {
        ArgumentNullException.ThrowIfNull(value);

        var source =
            "public static class Locked { public static int[] Table { "
            + "[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.Synchronized)] get; } = "
            + value
            + "; } "
            + "public static class C { private static readonly int[] Copy = Locked.Table; }";

        Assert.That(Classify(source, "C"), Is.EqualTo(InitializationEffect.Effectful));
    }

    [TestCase(
        "public static class C { private static readonly double Scale = 2.0; private static readonly long Bits = (long)Fake::System.Math.Ceiling(Scale); }"
    )]
    [TestCase("public static class C { private static readonly string Separator = Fake::System.Environment.NewLine; }")]
    [TestCase("public static class C { private static readonly System.Type[] Types = Fake::System.Type.EmptyTypes; }")]
    public void AliasedFrameworkLookalikesStayEffectful(string source)
    {
        ArgumentNullException.ThrowIfNull(source);

        var token = TestContext.CurrentContext.CancellationToken;
        var fake = CSharpCompilation.Create(
            "Fake",
            [
                CSharpSyntaxTree.ParseText(
                    """
                    namespace System
                    {
                        public static class Math { public static double Ceiling(double value) { throw new InvalidOperationException(); } }
                        public static class Environment { public static string NewLine => throw new InvalidOperationException(); }
                        public static class Type { public static readonly object[] EmptyTypes = new object[1 << 30]; }
                    }
                    """,
                    cancellationToken: token
                ),
            ],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var reference = fake.ToMetadataReference(aliases: ["Fake"]);

        Assert.That(Classify("extern alias Fake;\n" + source, "C", reference), Is.EqualTo(InitializationEffect.Effectful));
    }

    [TestCase("delegate { }", "", "", InitializationEffect.FreshValues)]
    [TestCase("() => System.Console.WriteLine()", "", "", InitializationEffect.FreshValues)]
    [TestCase("null", "", "", InitializationEffect.Effectful)]
    [TestCase("delegate { }", "static Factory() { System.Console.WriteLine(); }", "", InitializationEffect.Effectful)]
    [TestCase("delegate { }", "", "private int count = System.Console.Read();", InitializationEffect.Effectful)]
    [TestCase("delegate { }", "", "static Wrapper() { System.Console.WriteLine(); }", InitializationEffect.Effectful)]
    public void DirectWrapperFactoryChecksForwardedDelegateAndBothTypes(
        string argument, string factoryMembers, string wrapperMembers, InitializationEffect expected
    )
    {
        var source = $$"""
            static class C
            {
                public static readonly System.IDisposable Value = Factory.Wrap({{argument}});
            }
            static class Factory
            {
                {{factoryMembers}}
                public static System.IDisposable Wrap(System.Action callback) => new Wrapper(callback);
                sealed class Wrapper(System.Action callback) : System.IDisposable
                {
                    {{wrapperMembers}}
                    private System.Action? action = callback ?? throw new System.ArgumentNullException(nameof(callback));
                    public void Dispose() => action?.Invoke();
                }
            }
            """;
        Assert.That(Classify(source, "C"), Is.EqualTo(expected));
    }

    [Test]
    public void FactoryDelegateDoesNotProveAnotherForwardedArgumentNonNull()
    {
        const string source = """
            static class C
            {
                public static readonly object Value = Make(delegate { }, null);
                static object Make(System.Action first, System.Action second) => new Wrapper(second);
                sealed class Wrapper(System.Action action)
                {
                    private System.Action value = action ?? throw new System.ArgumentNullException();
                }
            }
            """;
        Assert.That(Classify(source, "C"), Is.EqualTo(InitializationEffect.Effectful));
    }

    [Test]
    public void FactoryReturnConversionCanExecuteUserCode()
    {
        const string source = """
            static class C
            {
                public static readonly Result Value = Make();
                static Result Make() => new Wrapper();
                sealed class Wrapper { }
                sealed class Result
                {
                    public static implicit operator Result(Wrapper value) => throw new System.Exception();
                }
            }
            """;
        Assert.That(Classify(source, "C"), Is.EqualTo(InitializationEffect.Effectful));
    }

    [TestCase("static readonly object Value = Pair(1, 2); static object Pair(int a, int b) => (a, b);", InitializationEffect.FreshValues)]
    [TestCase("static readonly object Value = Make(); static object Make() => 5;", InitializationEffect.FreshValues)]
    [TestCase("static readonly int Value = Make<int>(); static int Make<T>() => 1;", InitializationEffect.None)]
    [TestCase("static readonly object Value = Outer(() => 1); static object Outer(System.Func<int> f) => Inner(f); static object Inner(System.Func<int> f) => f;", InitializationEffect.FreshValues)]
    [TestCase("static readonly object Value = Make(() => 1); static object Make(System.Func<int> f) => f ?? throw new System.Exception();", InitializationEffect.FreshValues)]
    [TestCase("static readonly object Value = Make(new int?()); static object Make(int? n) => n ?? throw new System.Exception();", InitializationEffect.Effectful)]
    [TestCase("static readonly object Value = Make(null); static object Make(object o) => o ?? System.Console.ReadLine();", InitializationEffect.Effectful)]
    [TestCase("static readonly object Value = Make(() => 1); static object Make(System.Func<int> f) => new object[] { f = null, f ?? throw new System.Exception() };", InitializationEffect.Effectful)]
    [TestCase("static readonly object Value = Even(() => 1); static object Even(System.Func<int> f) => Odd(f); static object Odd(System.Func<int> f) => Even(f);", InitializationEffect.Effectful)]
    [TestCase("static readonly object Value = Make(); static object Make() => Cell<int>.Make(); static class Cell<T> { static readonly object Next = Cell<Cell<T>[]>.Make(); internal static object Make() => new object(); }", InitializationEffect.Effectful)]
    [TestCase("static readonly object Value = Make<Loud>(); static T Make<T>() where T : new() => new T(); sealed class Loud { public Loud() => System.Console.WriteLine(); }", InitializationEffect.Effectful)]
    [TestCase("static readonly object Value = new Grow<int>(); sealed class Grow<T> { static readonly object Next = new Grow<Grow<T>>(); static Grow() { } }", InitializationEffect.Effectful)]
    [TestCase("static readonly object Value = Make(() => 1); static object Make(System.Func<int> f) => new Lower(f, null); class Upper { object f; protected Upper(System.Func<int> f) { this.f = f ?? throw new System.Exception(); } } sealed class Lower : Upper { internal Lower(System.Func<int> a, System.Func<int> b) : base(a) { } }", InitializationEffect.FreshValues)]
    [TestCase("static readonly object Value = Make(() => 1); static object Make(System.Func<int> f) => new Lower(f, null); class Upper { object f; protected Upper(System.Func<int> f) { this.f = f ?? throw new System.Exception(); } } sealed class Lower : Upper { internal Lower(System.Func<int> a, System.Func<int> b) : base(b) { } }", InitializationEffect.Effectful)]
    [TestCase("static readonly object Value = Make(1); static System.Collections.Generic.IEnumerable<int> Make(int a) { yield return a; }", InitializationEffect.Effectful)]
    [TestCase("static readonly object Value = Make(); [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.Synchronized)] static object Make() => new object();", InitializationEffect.Effectful)]
    [TestCase("static readonly Wrapped Value = Make(null); static Wrapped Make(System.Func<int> f) => new Wrapped(f); sealed class Wrapped { static readonly Wrapped Other = new Wrapped(() => 1); System.Func<int> f; internal Wrapped(System.Func<int> f) { this.f = f ?? throw new System.Exception(); } }", InitializationEffect.Effectful)]
    public void AFactoryIsClassifiedByItsReturnedValue(string members, InitializationEffect expected)
    {
        Assert.That(Classify("static class C { " + members + " }", "C"), Is.EqualTo(expected));
    }

    private static InitializationEffect Classify(string source, string typeName, MetadataReference? extra = null)
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(
            source.StartsWith("extern alias", StringComparison.Ordinal) || source.StartsWith("[assembly:", StringComparison.Ordinal)
                ? source + "\n" + Shared : Shared + "\n" + source,
            cancellationToken: token
        );
        var compilation = CSharpCompilation.Create(
            "TypeInitializerAdmission",
            [tree],
            extra == null ? TestMetadataReferences.Platform : TestMetadataReferences.Platform.Add(extra),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true)
        );
        var type = compilation.GetTypeByMetadataName(typeName);
        Assert.That(type, Is.Not.Null);
        return TypeInitialization.Classify(compilation, type!, token);
    }
}
