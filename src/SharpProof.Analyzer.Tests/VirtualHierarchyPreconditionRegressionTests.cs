using NUnit.Framework;

namespace SharpProof.Analyzer.Test;

[TestFixture]
public sealed class VirtualHierarchyPreconditionRegressionTests
{
    [TestCase("(E)x", "int", 1)]
    [TestCase("(byte?)x", "int", 1)]
    [TestCase("(int?)x", "int", 0)]
    [TestCase("(long?)x", "int", 0)]
    [TestCase("(char?)x", "ushort", 0)]
    [TestCase("(float?)x", "double", 0)]
    [TestCase("(E)x", "object", 0)]
    public async Task ConversionPreservesTheOverflowContext(string cast, string type, int expected)
    {
        ArgumentNullException.ThrowIfNull(cast);
        ArgumentNullException.ThrowIfNull(type);

        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            $$"""
            using SharpProof.Attributes;
            public enum E : byte { Zero }
            public class Target {
                public virtual void Read({{type}} x) { Contract.Requires(unchecked({{cast}}) == 0); }
            }
            public class Derived : Target {
                public override void Read({{type}} x) { Contract.Requires(checked({{cast}}) == 0); }
            }
            """,
            "contracts",
            ["SP0024"]
        );

        AnalyzerTestHost.AssertIds(diagnostics, "SP0024", expected);
    }

    [TestCase("++v", "v++")]
    [TestCase("unchecked(v <<= 1)", "checked(v <<= 1)", "byte")]
    [TestCase("unchecked(v >>>= 1)", "checked(v >>>= 1)", "sbyte")]
    [TestCase("(v += 1)", "(v -= 1)")]
    public async Task LambdaMutationOperatorsAreDistinct(string inherited, string local, string type = "int")
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(inherited);
        ArgumentNullException.ThrowIfNull(local);

        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            $$"""
            using SharpProof.Attributes;
            public class Target {
                public virtual void Read({{type}}[] xs) { Contract.Requires(System.Array.TrueForAll(xs, v => {{inherited}} > 0)); }
            }
            public class Derived : Target {
                public override void Read({{type}}[] xs) { Contract.Requires(System.Array.TrueForAll(xs, v => {{local}} > 0)); }
            }
            """,
            "contracts",
            ["SP0024"]
        );

        AnalyzerTestHost.AssertIds(diagnostics, "SP0024", 1);
    }

    [Test]
    public async Task EventAddAndRemoveAreDifferentPreconditions()
    {
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            """
            using SharpProof.Attributes;
            public class Bag {
                public event System.Action E;
                public bool Active => E != null;
            }
            public class Base {
                public virtual void Read() {
                    Contract.Requires(((System.Func<bool>)(() => { var b = new Bag(); b.E += () => {}; return b.Active; }))());
                }
            }
            public class Derived : Base {
                public override void Read() {
                    Contract.Requires(((System.Func<bool>)(() => { var b = new Bag(); b.E -= () => {}; return b.Active; }))());
                }
            }
            """,
            "contracts",
            ["SP0024"]
        );

        AnalyzerTestHost.AssertIds(diagnostics, "SP0024", 1);
    }

    [Test]
    public async Task SealedEventReferenceIsNotAProperty()
    {
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            """
            using SharpProof.Attributes;
            public abstract class Target {
                public abstract event System.Action Changed;
                public virtual void Read() {}
            }
            public class Derived : Target {
                public sealed override event System.Action Changed;
                public override void Read() { Contract.Requires(Changed != null); }
            }
            """,
            "contracts",
            ["SP0024"]
        );

        AnalyzerTestHost.AssertIds(diagnostics, "SP0024", 1);
    }

    [Test]
    public async Task SealedOverridesHaveNoFurtherDispatch()
    {
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            """
            using SharpProof.Attributes;
            public class Initial { public virtual bool Ok => false; }
            public class Target : Initial {
                public sealed override bool Ok => true;
                public virtual void Read() { Contract.Requires(Ok); }
            }
            public class Derived : Target {
                public override void Read() { Contract.Requires(base.Ok); }
            }
            """,
            "contracts",
            ["SP0024"]
        );

        AnalyzerTestHost.AssertIds(diagnostics, "SP0024", 0);
    }

    [Test]
    public async Task CovariantReturnsCanChangeComparisonSemantics()
    {
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            """
            using SharpProof.Attributes;
            public class Target {
                public virtual object Name() => "";
                public virtual void Read() { Contract.Requires(Name() != Name()); }
            }
            public class Derived : Target {
                public override string Name() => new string('a', 1);
                public override void Read() { Contract.Requires(Name() != Name()); }
            }
            """,
            "contracts",
            ["SP0024"]
        );

        AnalyzerTestHost.AssertIds(diagnostics, "SP0024", 1);
    }

    [Test]
    public async Task ConstructedDefaultHasTheSameKeyAsItsSubstitutedType()
    {
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            """
            using SharpProof.Attributes;
            public class Target<T> {
                public virtual void Read() { Contract.Requires(default(T) is null); }
            }
            public class Derived : Target<string> {
                public override void Read() { Contract.Requires(default(string) is null); }
            }
            """,
            "contracts",
            ["SP0024"]
        );

        AnalyzerTestHost.AssertIds(diagnostics, "SP0024", 0);
    }

    [TestCase("Ok(x)", "base.Ok(x)", 1)]
    [TestCase("Ok(x)", "Ok(x)", 0)]
    [TestCase("Enabled", "Enabled", 0)]
    [TestCase("Enabled", "base.Enabled", 1)]
    [TestCase("Fixed(x)", "base.Fixed(x)", 0)]
    [TestCase("Ready", "base.Ready", 0)]
    public async Task BaseAccessCannotBypassVirtualPreconditionDispatch(string inherited, string local, int expected)
    {
        ArgumentNullException.ThrowIfNull(inherited);
        ArgumentNullException.ThrowIfNull(local);

        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            $$"""
            using SharpProof.Attributes;
            public class Target {
                public virtual bool Ok(int x) => x > 0;
                public virtual bool Enabled => false;
                public bool Fixed(int x) => x > 0;
                public bool Ready => true;
                public virtual void Read(int x) { Contract.Requires({{inherited}}); }
            }
            public class Derived : Target {
                public override bool Ok(int x) => true;
                public override bool Enabled => true;
                public override void Read(int x) { Contract.Requires({{local}}); }
            }
            """,
            "contracts",
            ["SP0024"]
        );

        AnalyzerTestHost.AssertIds(diagnostics, "SP0024", expected);
    }

    [TestCase("V", 0)]
    [TestCase("W", 1)]
    public async Task GenericDefaultValuePreservesItsType(string local, int expected)
    {
        ArgumentNullException.ThrowIfNull(local);

        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            $$"""
            using SharpProof.Attributes;
            public class Target {
                public virtual void Read<T,U>() { Contract.Requires(default(T) is null); }
            }
            public class Derived : Target {
                public override void Read<V,W>() { Contract.Requires(default({{local}}) is null); }
            }
            """,
            "contracts",
            ["SP0024"]
        );

        AnalyzerTestHost.AssertIds(diagnostics, "SP0024", expected);
    }

    [TestCase("other", 0)]
    [TestCase("x", 1)]
    public async Task LambdaParametersAreDistinctFromCapturedMethodParameters(string right, int expected)
    {
        ArgumentNullException.ThrowIfNull(right);

        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            $$"""
            using SharpProof.Attributes;
            public class Target {
                public virtual void Read(int x, int[] xs) { Contract.Requires(System.Array.TrueForAll(xs, item => item > 0)); }
            }
            public class Derived : Target {
                public override void Read(int x, int[] xs) { Contract.Requires(System.Array.TrueForAll(xs, other => {{right}} > 0)); }
            }
            """,
            "contracts",
            ["SP0024"]
        );

        AnalyzerTestHost.AssertIds(diagnostics, "SP0024", expected);
    }

    [TestCase("Match.Is<T>(x)", "Match.Is<string>(x)", 0)]
    [TestCase("Match.Is<T>(x)", "Match.Is<int>(x)", 1)]
    [TestCase("Match.Is<object>(x)", "Match.Is<dynamic>(x)", 0)]
    [TestCase("Match.Is<object[]>(x)", "Match.Is<dynamic[]>(x)", 0)]
    [TestCase("Match.Is<(int a, int b)>(x)", "Match.Is<(int, int)>(x)", 0)]
    [TestCase("Match.Test(new Check<T>(x))", "Match.Test(new Check<int>(x))", 1)]
    [TestCase("Match.Test(new Check<T>(x))", "Match.Test(new Check<string>(x))", 0)]
    [TestCase("Match<T>.Enabled", "Match<string>.Enabled", 0)]
    [TestCase("Match<T>.Enabled", "Match<int>.Enabled", 1)]
    [TestCase("Match<T>.Is(x)", "Match<string>.Is(x)", 0)]
    [TestCase("Match<T>.Is(x)", "Match<int>.Is(x)", 1)]
    [TestCase("Match.Less(x, y)", "Match.Less(a: x, b: y)", 0)]
    [TestCase("Match.Less(x, y)", "Match.Less(b: x, a: y)", 1)]
    public async Task OverridePreservesConstructedMembersAndArgumentTargets(string inherited, string local, int expected)
    {
        ArgumentNullException.ThrowIfNull(inherited);
        ArgumentNullException.ThrowIfNull(local);

        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            $$"""
            using SharpProof.Attributes;
            public interface ICheck { bool Valid { get; } }
            public sealed class Check<V>(object value) : ICheck { public bool Valid => value is V; }
            public static class Match {
                public static bool Test(ICheck check) => check.Valid;
                public static bool Is<V>(object value) => value is V;
                public static bool Less(int a, int b) => a < b;
            }
            public static class Match<V> {
                public static bool Enabled => typeof(V) == typeof(string);
                public static bool Is(object value) => value is V;
            }
            public class Target<T> {
                public virtual void Read(int x, int y) { Contract.Requires({{inherited}}); }
            }
            public class Derived : Target<string> {
                public override void Read(int x, int y) { Contract.Requires({{local}}); }
            }
            """,
            "contracts",
            ["SP0024"]
        );

        AnalyzerTestHost.AssertIds(diagnostics, "SP0024", expected);
    }

    [TestCase("> 0", "< 0", 1)]
    [TestCase("(> 0 and < 10) or (> 5 and < 15)", "(> 0 and < 10) and (> 5 and < 15)", 1)]
    [TestCase("> 0 and < 10", "> 0 and < 10", 0)]
    [TestCase("System.Collections.IEnumerable", "string", 1)]
    [TestCase("string", "System.String", 0)]
    [TestCase("System.Collections.Generic.List<int>", "System.Collections.Generic.List<string>", 1)]
    [TestCase("System.Collections.IEnumerable _", "string _", 1)]
    [TestCase("System.Collections.IEnumerable { }", "string { }", 1)]
    [TestCase("System.Collections.IEnumerable or int", "string or int", 1)]
    public async Task OverrideCannotChangePreconditionPatterns(string inherited, string local, int expected)
    {
        ArgumentNullException.ThrowIfNull(inherited);
        ArgumentNullException.ThrowIfNull(local);

        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            $$"""
            using SharpProof.Attributes;
            public class Target {
                public virtual void Read(object value) {
                    Contract.Requires(value is {{inherited}});
                }
            }
            public class Derived : Target {
                public override void Read(object number) {
                    Contract.Requires(number is {{local}});
                }
            }
            """,
            "contracts",
            ["SP0024"]
        );

        AnalyzerTestHost.AssertIds(diagnostics, "SP0024", expected);
    }

    [TestCase("U", 0)]
    [TestCase("V", 1)]
    public async Task OverridePreservesOpenContainingTypeArguments(string local, int expected)
    {
        ArgumentNullException.ThrowIfNull(local);

        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            $$"""
            using SharpProof.Attributes;
            public class Target<T> {
                public virtual void Read(object value) { Contract.Requires(value is T); }
            }
            public class Derived<V, U> : Target<U> {
                public override void Read(object value) { Contract.Requires(value is {{local}}); }
            }
            """,
            "contracts",
            ["SP0024"]
        );

        AnalyzerTestHost.AssertIds(diagnostics, "SP0024", expected);
    }

    [TestCase("T", "string", 0)]
    [TestCase("T", "int", 1)]
    [TestCase("System.Collections.Generic.List<T>", "System.Collections.Generic.List<string>", 0)]
    [TestCase("T[]", "string[]", 0)]
    public async Task OverrideUsesTheConstructedBaseType(string inherited, string local, int expected)
    {
        ArgumentNullException.ThrowIfNull(inherited);
        ArgumentNullException.ThrowIfNull(local);

        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            $$"""
            using SharpProof.Attributes;
            public class Target<T> {
                public virtual void Read(object value) { Contract.Requires(value is {{inherited}}); }
            }
            public class Derived : Target<string> {
                public override void Read(object value) { Contract.Requires(value is {{local}}); }
            }
            """,
            "contracts",
            ["SP0024"]
        );

        AnalyzerTestHost.AssertIds(diagnostics, "SP0024", expected);
    }

    [TestCase("value is T", "value is U", 0)]
    [TestCase("value is T", "value is string", 1)]
    [TestCase("value is System.Collections.Generic.List<T>", "value is System.Collections.Generic.List<U>", 0)]
    [TestCase("value == typeof(string)", "value == typeof(int)", 1)]
    [TestCase("value == typeof(T)", "value == typeof(U)", 0)]
    [TestCase("value == typeof(T)", "value == typeof(string)", 1)]
    [TestCase("(value as string) == null", "(string)value == null", 1)]
    [TestCase("(value as string) == null", "(value as string) == null", 0)]
    [TestCase("(value as System.Collections.Generic.List<T>) == null", "(value as System.Collections.Generic.List<U>) == null", 0)]
    [TestCase("(value as System.Collections.Generic.List<T>) == null", "(value as System.Collections.Generic.List<string>) == null", 1)]
    [TestCase("value is string { } a && a == null", "value is string { } b && b == null", 0)]
    [TestCase("value is int[] a && a is [..] b && b == null", "value is int[] x && x is [..] y && y == null", 0)]
    [TestCase(
        "((System.Func<bool>)(() => { int n = 0; return n > 0; }))()",
        "((System.Func<bool>)(() => { int n = 0; return n > 0; }))()",
        0
    )]
    public async Task OverrideTypeOperandsUseGenericParameterPositions(string inherited, string local, int expected)
    {
        ArgumentNullException.ThrowIfNull(inherited);
        ArgumentNullException.ThrowIfNull(local);

        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            $$"""
            using SharpProof.Attributes;
            public class Target {
                public virtual void Read<T>(object value) { Contract.Requires({{inherited}}); }
            }
            public class Derived : Target {
                public override void Read<U>(object value) { Contract.Requires({{local}}); }
            }
            """,
            "contracts",
            ["SP0024"]
        );

        AnalyzerTestHost.AssertIds(diagnostics, "SP0024", expected);
    }

    [TestCase("value is (var b, var a) && a > b", 1)]
    [TestCase("value is (var left, var right) && left > right", 0)]
    [TestCase("value is ({ }, { } a) && a > 0", 1, "value is ({ } a, { }) && a > 0")]
    [TestCase("value is ({ } b, { }) && b > 0", 0, "value is ({ } a, { }) && a > 0")]
    public async Task PositionalPatternUsesTheBoundLocal(string local, int expected, string inherited = "value is (var a, var b) && a > b")
    {
        ArgumentNullException.ThrowIfNull(inherited);
        ArgumentNullException.ThrowIfNull(local);

        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            $$"""
            using SharpProof.Attributes;
            public class Target {
                public virtual void Read((int, int) value) { Contract.Requires({{inherited}}); }
            }
            public class Derived : Target {
                public override void Read((int, int) value) { Contract.Requires({{local}}); }
            }
            """,
            "contracts",
            ["SP0024"]
        );

        AnalyzerTestHost.AssertIds(diagnostics, "SP0024", expected);
    }

    [TestCase("x", 0)]
    [TestCase("y", 1)]
    public async Task InterfaceCompanionRequiresUseTheTargetParameterPositions(string operand, int expected)
    {
        ArgumentNullException.ThrowIfNull(operand);

        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            $$"""
            using SharpProof.Attributes;
            public interface IService { void Run(int first, int second); }
            [ContractFor(typeof(IService))]
            public static class ServiceContracts {
                public static void Run(IService receiver, int first, int second) {
                    Contract.Requires(first > 0);
                }
            }
            public class Service : IService {
                public void Run(int x, int y) {
                    Contract.Requires({{operand}} > 0);
                }
            }
            """,
            "contracts",
            ["SP0024"]
        );

        AnalyzerTestHost.AssertIds(diagnostics, "SP0024", expected);
        if (expected != 0)
        {
            AnalyzerTestHost.AssertMessageContains(diagnostics.Single(), "not visible through base or interface dispatch");
        }
    }

    [TestCase(false, false, 1)]
    [TestCase(true, false, 1)]
    [TestCase(false, true, 0)]
    [TestCase(true, true, 0)]
    public async Task EveryDispatchContractMustPermitLocalRequires(bool useBase, bool allMatching, int expected)
    {
        var open = allMatching ? "[Positive] " : "";
        var ancestor = useBase
            ? "public class Open { public virtual void Run(" + open + "int value) {} }"
            : "public interface Open { void Run(" + open + "int value); }";
        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            "using SharpProof.Attributes; "
                + ancestor
                + """
                public interface Strict { void Run([Positive] int value); }
                public class Service : Open, Strict {
                    public
                """
                + (useBase ? " override " : " ")
                + "void Run([Positive] int value) {} }",
            "contracts",
            []
        );

        Assert.That(diagnostics.Count(diagnostic => diagnostic.Id == "SP0024"), Is.EqualTo(expected));
        Assert.That(diagnostics.Any(diagnostic => diagnostic.Id == "AD0001"), Is.False);
    }

    [TestCase("v99999999999999999999", "v99999999999999999999", 0)]
    [TestCase("v3", "v6", 1)]
    [TestCase("same", "same", 0)]
    public async Task RequiresNormalizationPreservesStringLiterals(string inherited, string local, int expected)
    {
        ArgumentNullException.ThrowIfNull(inherited);
        ArgumentNullException.ThrowIfNull(local);

        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            "using SharpProof.Attributes; public class Base { public virtual void Run(string original) { "
                + "Contract.Requires(original != \""
                + inherited
                + "\"); } } "
                + "public class Derived : Base { public override void Run(string renamed) { "
                + "Contract.Requires(renamed != \""
                + local
                + "\"); } }",
            "contracts",
            []
        );

        Assert.That(diagnostics.Any(diagnostic => diagnostic.Id == "AD0001"), Is.False);
        Assert.That(diagnostics.Count(diagnostic => diagnostic.Id == "SP0024"), Is.EqualTo(expected));
    }

    [TestCase("(a, b) != (0, 0)", "(a, b) == (0, 0)", 1)]
    [TestCase("(a, b) != (0, 0)", "(a, b) != (0, 0)", 0)]
    [TestCase("x.GetType() == new int[0].GetType()", "x.GetType() == new string[0].GetType()", 1)]
    [TestCase("x.GetType() == new int[0].GetType()", "x.GetType() == new int[0].GetType()", 0)]
    [TestCase("Equals(x, new System.Func<int, bool>(Check))", "Equals(x, new System.Predicate<int>(Check))", 1)]
    [TestCase("Equals(x, new System.Func<int, bool>(Check))", "Equals(x, new System.Func<int, bool>(Check))", 0)]
    [TestCase("s[..a] == \"ab\"", "s[a..] == \"ab\"", 1)]
    [TestCase("s[..a] == \"ab\"", "s[..a] == \"ab\"", 0)]
    public async Task OverrideRequiresRejectsCollidingDistinctOperations(string inherited, string local, int expected)
    {
        ArgumentNullException.ThrowIfNull(inherited);
        ArgumentNullException.ThrowIfNull(local);

        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            $$"""
            using SharpProof.Attributes;
            public class Base {
                public static bool Check(int value) => value > 0;
                public virtual void Run(int a, int b, object x, string s) {
                    Contract.Requires({{inherited}});
                }
            }
            public class Derived : Base {
                public override void Run(int a, int b, object x, string s) {
                    Contract.Requires({{local}});
                }
            }
            """,
            "contracts",
            ["SP0024"]
        );

        Assert.That(diagnostics.Any(diagnostic => diagnostic.Id == "AD0001"), Is.False);
        AnalyzerTestHost.AssertIds(diagnostics, "SP0024", expected);
        if (expected != 0)
        {
            AnalyzerTestHost.AssertMessageContains(diagnostics.Single(), "not visible through base or interface dispatch");
        }
    }

    [TestCase("Equals(x, new T())", "Equals(x, new U())", 1)]
    [TestCase("Equals(x, new T())", "Equals(x, new T())", 0)]
    public async Task OverrideRequiresRejectsCollidingTypeParameterObjectCreations(string inherited, string local, int expected)
    {
        ArgumentNullException.ThrowIfNull(inherited);
        ArgumentNullException.ThrowIfNull(local);

        var diagnostics = await AnalyzerTestHost.AnalyzeAsync(
            $$"""
            using SharpProof.Attributes;
            public class Base {
                public virtual void Run<T, U>(object x) where T : new() where U : new() {
                    Contract.Requires({{inherited}});
                }
            }
            public class Derived : Base {
                public override void Run<T, U>(object x) {
                    Contract.Requires({{local}});
                }
            }
            """,
            "contracts",
            ["SP0024"]
        );

        Assert.That(diagnostics.Any(diagnostic => diagnostic.Id == "AD0001"), Is.False);
        AnalyzerTestHost.AssertIds(diagnostics, "SP0024", expected);
        if (expected != 0)
        {
            AnalyzerTestHost.AssertMessageContains(diagnostics.Single(), "not visible through base or interface dispatch");
        }
    }
}
