using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;

namespace SharpProof.Frontend.Test;

// Whether an object of one runtime type converts to a tested type, as the CLR decides it, where C# says the same.
// A pair the two could disagree on is unknown, which the encoder and replay treat as unregistered.
[TestFixture]
public sealed class RuntimeTypeRelationsTests
{
    private const string Source = """
        using System.Collections.Generic;
        public enum Color : int { Red }
        public enum Shade : int { Dark }
        public enum Small : short { One }
        public class Base { }
        public sealed class Derived : Base { }
        public sealed class Other { }
        public interface IThing { }
        public sealed class Thing : IThing { }
        public class Castable : System.Runtime.InteropServices.IDynamicInterfaceCastable
        {
            public bool IsInterfaceImplemented(System.RuntimeTypeHandle type, bool throwIfNotImplemented) => true;
            public System.RuntimeTypeHandle GetInterfaceImplementation(System.RuntimeTypeHandle type) => default;
        }
        public sealed class Fields<T>
        {
            public int I; public uint U; public long L; public short S; public ushort Us; public char C; public byte B; public bool Bo;
            public object O; public string Str; public dynamic D; public T Generic; public unsafe int* Pointer;
            public Color Co; public Shade Sh; public Small Sm;
            public Castable CastableValue; public Base BaseValue; public Derived DerivedValue; public Other OtherValue; public IThing ThingInterface; public Thing ThingValue;
            public int[] IntArray; public uint[] UIntArray; public long[] LongArray; public string[] StringArray; public object[] ObjectArray;
            public Base[] BaseArray; public Derived[] DerivedArray; public int[][] Jagged; public int[,] Multi; public Color[] ColorArray; public Shade[] ShadeArray;
            public uint[][] UIntJagged; public long[][] LongJagged; public string[][] StringJagged; public object[][] ObjectJagged;
            public int[,][] MixedJagged;
            public System.DateTime[] DateArray; public System.Guid[] GuidArray;
            public IList<string> StringList; public IList<object> ObjectList; public IEnumerable<int> IntSequence; public System.Collections.IEnumerable Sequence;
            public List<T> OpenList; public int?[] NullableArray;
        }
        """;

    private static readonly Lazy<(CSharpCompilation Compilation, Dictionary<string, ITypeSymbol> Types)> Subject = new(static () =>
    {
        var compilation = CSharpCompilation.Create(
            "Relations",
            [CSharpSyntaxTree.ParseText(Source)],
            [
                MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(System.Collections.Generic.IList<>).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(System.Collections.IEnumerable).Assembly.Location),
                MetadataReference.CreateFromFile(System.Reflection.Assembly.Load("System.Runtime").Location),
            ],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true)
        );
        var fields = compilation
            .GetTypeByMetadataName("Fields`1")!
            .GetMembers()
            .OfType<IFieldSymbol>()
            .ToDictionary(static field => field.Name, static field => field.Type, StringComparer.Ordinal);
        return (compilation, fields);
    });

    // The kind: R reference test, B box test, U unbox test.
    private static bool? Converts(string runtime, bool box, string target, char kind)
    {
        var (compilation, types) = Subject.Value;
        return RuntimeTypeRelations.Converts(
            compilation,
            types[runtime],
            box,
            types[target],
            kind switch
            {
                'R' => RuntimeTypeRelations.TestKind.Reference,
                'B' => RuntimeTypeRelations.TestKind.Box,
                _ => RuntimeTypeRelations.TestKind.Unbox,
            }
        );
    }

    [TestCase("StringArray", false, "O", 'R', true)]
    [TestCase("Str", false, "O", 'R', true)]
    [TestCase("Str", false, "D", 'R', null)]
    [TestCase("Str", false, "Generic", 'R', null)]
    [TestCase("Generic", false, "O", 'R', null)]
    [TestCase("Pointer", false, "O", 'R', null)]
    [TestCase("OpenList", false, "O", 'R', null)]
    [TestCase("Str", false, "IntArray", 'R', false)]
    [TestCase("StringArray", false, "StringList", 'R', null)]
    [TestCase("IntArray", false, "IntSequence", 'R', null)]
    [TestCase("IntArray", false, "Sequence", 'R', true)]
    [TestCase("IntArray", false, "IntArray", 'R', true)]
    [TestCase("IntArray", false, "Multi", 'R', false)]
    [TestCase("IntArray", false, "UIntArray", 'R', null)]
    [TestCase("IntArray", false, "LongArray", 'R', false)]
    [TestCase("IntArray", false, "StringArray", 'R', false)]
    [TestCase("DateArray", false, "GuidArray", 'R', null)]
    [TestCase("ColorArray", false, "ShadeArray", 'R', null)]
    [TestCase("ColorArray", false, "IntArray", 'R', null)]
    [TestCase("NullableArray", false, "IntArray", 'R', null)]
    [TestCase("DerivedArray", false, "BaseArray", 'R', true)]
    [TestCase("BaseArray", false, "DerivedArray", 'R', false)]
    [TestCase("StringArray", false, "ObjectArray", 'R', true)]
    [TestCase("Jagged", false, "ObjectArray", 'R', true)]
    [TestCase("Jagged", false, "UIntJagged", 'R', null)]
    [TestCase("Jagged", false, "LongJagged", 'R', false)]
    [TestCase("Jagged", false, "MixedJagged", 'R', false)]
    [TestCase("StringJagged", false, "ObjectJagged", 'R', true)]
    [TestCase("ObjectJagged", false, "StringJagged", 'R', false)]
    [TestCase("DerivedValue", false, "BaseValue", 'R', true)]
    [TestCase("BaseValue", false, "DerivedValue", 'R', false)]
    [TestCase("ThingValue", false, "ThingInterface", 'R', true)]
    [TestCase("OtherValue", false, "ThingInterface", 'R', false)]
    // The object's own code says which other interfaces it has; the runtime ignores the interface on a box.
    [TestCase("CastableValue", false, "ThingInterface", 'R', null)]
    [TestCase("CastableValue", true, "ThingInterface", 'R', false)]
    [TestCase("CastableValue", false, "BaseValue", 'R', false)]
    [TestCase("I", true, "O", 'R', true)]
    [TestCase("I", true, "Sequence", 'R', false)]
    [TestCase("I", true, "I", 'B', true)]
    [TestCase("I", true, "U", 'B', false)]
    [TestCase("I", false, "I", 'B', false)]
    [TestCase("Str", false, "Str", 'B', false)]
    [TestCase("I", false, "I", 'U', false)]
    [TestCase("I", true, "I", 'U', true)]
    [TestCase("Co", true, "I", 'U', true)]
    [TestCase("I", true, "Co", 'U', true)]
    [TestCase("Co", true, "Sh", 'U', true)]
    [TestCase("Co", true, "Sm", 'U', false)]
    [TestCase("I", true, "U", 'U', null)]
    [TestCase("S", true, "Us", 'U', null)]
    [TestCase("C", true, "Us", 'U', null)]
    [TestCase("B", true, "Bo", 'U', null)]
    [TestCase("I", true, "L", 'U', false)]
    [TestCase("Bo", true, "I", 'U', false)]
    [TestCase("Bo", true, "S", 'U', false)]
    [TestCase("DerivedValue", true, "BaseValue", 'U', false)]
    [TestCase("I", true, "Str", 'U', false)]
    [TestCase("DateArray", true, "DateArray", 'U', true)]
    public void AnObjectConvertsToATestedTypeAsTheClrDecidesWhereCSharpAgrees(
        string runtime,
        bool box,
        string target,
        char kind,
        object? expected
    )
    {
        System.ArgumentNullException.ThrowIfNull(runtime);
        System.ArgumentNullException.ThrowIfNull(target);

        Assert.That(Converts(runtime, box, target, kind), Is.EqualTo((bool?)expected));
    }

    // Without a C# compilation a reference test cannot be classified.
    [Test]
    public void AReferenceTestWithoutACompilationIsUnknown()
    {
        var types = Subject.Value.Types;

        Assert.That(
            RuntimeTypeRelations.Converts(null, types["DerivedValue"], false, types["BaseValue"], RuntimeTypeRelations.TestKind.Reference),
            Is.Null
        );
    }
}
