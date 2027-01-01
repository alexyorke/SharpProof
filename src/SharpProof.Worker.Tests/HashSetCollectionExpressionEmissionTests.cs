using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using NUnit.Framework;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class HashSetCollectionExpressionEmissionTests
{
    private static readonly Dictionary<short, OpCode> Codes = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(static field => field.FieldType == typeof(OpCode))
        .Select(static field => (OpCode)field.GetValue(null)!)
        .GroupBy(static code => code.Value)
        .ToDictionary(static group => group.Key, static group => group.First());

    [TestCase(false, typeof(string), "[\"a\", \"b\", \"a\"]", "a", "b")]
    [TestCase(true, typeof(string), "[\"a\", \"b\", \"a\"]", "a", "b")]
    [TestCase(false, typeof(int), "[17, 23, 17]", 17, 23)]
    [TestCase(true, typeof(int), "[17, 23, 17]", 17, 23)]
    [TestCase(false, typeof(DayOfWeek), "[System.DayOfWeek.Monday, System.DayOfWeek.Friday, System.DayOfWeek.Monday]", DayOfWeek.Monday, DayOfWeek.Friday)]
    [TestCase(true, typeof(DayOfWeek), "[System.DayOfWeek.Monday, System.DayOfWeek.Friday, System.DayOfWeek.Monday]", DayOfWeek.Monday, DayOfWeek.Friday)]
    [TestCase(false, typeof(Type), "[typeof(int), typeof(string), typeof(int)]", typeof(int), typeof(string))]
    [TestCase(true, typeof(Type), "[typeof(int), typeof(string), typeof(int)]", typeof(int), typeof(string))]
    public void FrameworkSetExpressionsUseOnlyReviewedOperations(bool release, Type element, string expression, object first, object second)
    {
        ArgumentNullException.ThrowIfNull(element);
        ArgumentNullException.ThrowIfNull(expression);

        var type = typeof(HashSet<>).MakeGenericType(element);
        var source = $$"""
            public static class Extensions
            {
                public static int EnsureCapacity(this System.Collections.Generic.HashSet<{{element.FullName}}> value, int count) => throw new System.Exception();
                public static void Add(this System.Collections.Generic.HashSet<{{element.FullName}}> value, {{element.FullName}} item) => throw new System.Exception();
            }
            public static class Subject { public static System.Collections.Generic.HashSet<{{element.FullName}}> Make() => {{expression}}; }
            """;
        var compilation = TestCompilation.CreateExact("HashSetCollectionEmission", [("Subject.cs", source)]);
        compilation = compilation.WithOptions(
            compilation.Options.WithOptimizationLevel(release ? OptimizationLevel.Release : OptimizationLevel.Debug)
        );
        using var image = new MemoryStream();

        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("HashSetCollectionEmission", isCollectible: true);
        try
        {
            var method = runtime.LoadFromStream(image).GetType("Subject")!.GetMethod("Make")!;
            var calls = CalledMethods(method);
            Assert.That(calls.Count(static call => call.Name == ".ctor"), Is.EqualTo(1));
            Assert.That(calls.Count(static call => call.Name == "Add"), Is.EqualTo(3));
            Assert.That(
                calls.All(call =>
                    call.DeclaringType == type
                    && (
                        call.Name == ".ctor"
                            && (
                                call.GetParameters().Length == 0
                                || call.GetParameters().Length == 1 && call.GetParameters()[0].ParameterType == typeof(int)
                            )
                        || call.Name == "Add" && call.GetParameters().Length == 1 && call.GetParameters()[0].ParameterType == element
                    )
                    || element == typeof(Type) && call.DeclaringType == typeof(Type)
                        && call.Name == nameof(Type.GetTypeFromHandle) && call.GetParameters().Length == 1
                        && call.GetParameters()[0].ParameterType == typeof(RuntimeTypeHandle)
                ),
                Is.True,
                string.Join("; ", calls.Select(static call => call.ToString()))
            );
            var set = (System.Collections.IEnumerable)method.Invoke(null, null)!;
            Assert.That(set, Is.EquivalentTo(new[] { first, second }));
        }
        finally
        {
            runtime.Unload();
        }
    }

    private static List<MethodBase> CalledMethods(MethodInfo method)
    {
        var bytes = method.GetMethodBody()!.GetILAsByteArray()!;
        var calls = new List<MethodBase>();
        for (var offset = 0; offset < bytes.Length; )
        {
            var first = bytes[offset++];
            var value = first == 0xfe ? unchecked((short)(0xfe00 | bytes[offset++])) : first;
            var code = Codes[value];
            if (code.OperandType == OperandType.InlineMethod)
            {
                calls.Add(method.Module.ResolveMethod(BitConverter.ToInt32(bytes, offset))!);
            }
            offset += code.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI
                or OperandType.InlineBrTarget
                or OperandType.InlineField
                or OperandType.InlineMethod
                or OperandType.InlineSig
                or OperandType.InlineString
                or OperandType.InlineTok
                or OperandType.InlineType
                or OperandType.ShortInlineR => 4,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(bytes, offset),
                _ => throw new InvalidOperationException("Unexpected IL operand type."),
            };
        }
        return calls;
    }
}
