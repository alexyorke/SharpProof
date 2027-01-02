using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class StaticFieldLoweringTests
{
    private const string ExtraTypes =
        "public static class ExplicitInit { public static readonly int Value; static ExplicitInit() { Value = System.Environment.ProcessorCount; System.Console.WriteLine(); } } "
        + "public static class BeforeFieldInit { public static readonly int Value = Create(); private static int Create() { System.Console.WriteLine(); return 1; } } "
        + "public static class EventHolder { public static event System.Action? OnTick; static EventHolder() { System.Console.WriteLine(); } } "
        + "public static class PlainStatic { public static string? Text; public static System.DateTime Stamp; }"
        + """
          public static class Selector
          {
              public static readonly int First = System.Environment.TickCount;
              public static readonly int Last = System.Environment.ProcessorCount;
              public static int Get() => First;
              public static int Property => First;
              public static int Choose(bool flag) { return !flag ? Last : First; }
              public static int Sometimes(bool flag) => flag ? First : 0;
              public static int AfterWrite() { System.Console.WriteLine(); return First; }
          }
          public static class Consume
          {
              public static int Id(int x) => x;
              public static int Combine(int input, int first, int second) => input + first + second;
              public static int Observed { get { System.Console.WriteLine(); return 1; } }
              public static void Ignore(int x) { }
          }
          public static class Cache<T>
          {
              public static int Direct = System.Environment.TickCount;
              public static int Value { get; set; }
              public static int Repeated => Direct;
              [System.Obsolete] public static int Attributed { get; set; }
              public static int Computed { get { System.Console.WriteLine(); return Direct; } }
              public static int Guarded { get { SharpProof.Attributes.Contract.Requires(Direct >= 0); return Direct; } }
              public static volatile int VolatileFlag;
              public static string? Text;
              private static int _custom;
              public static int Custom { get => _custom + Direct; set => _custom = value + Direct; }
          }
          public struct PlainStaticStruct
          {
              public static int Counter;
              public static string? Text;
              public static int AutoProp { get; set; }
          }
          public struct ExplicitInitStaticStruct
          {
              static ExplicitInitStaticStruct() { System.Console.WriteLine(); }
              public static int Counter;
              public static int AutoProp { get; set; }
              public static readonly int Seed;
          }
          public struct StructCache<T>
          {
              private static int seed = System.Environment.TickCount;
              public static int Value { get; } = System.Environment.ProcessorCount;
              public static int Mutable { get; set; }
              public static int Seed => seed;
              public static int Computed { get { System.Console.WriteLine(); return seed; } }
              [System.Obsolete] public static int Attributed { get; set; }
          }
          public struct BeforeInitStaticStruct
          {
              public static int Seed = System.Environment.ProcessorCount;
              public static int Other = 2;
              public static volatile int VolatileFlag;
              public static int AutoProp { get; set; }
              public static int Computed { get { System.Console.WriteLine(); return Seed; } }
              public static string? Text;
              public int InstanceValue;
              public static int operator -(BeforeInitStaticStruct left, BeforeInitStaticStruct right) => left.InstanceValue - right.InstanceValue;
              public int SubtractSeed() => InstanceValue - Seed;
              public int ReadSeed() => Seed;
          }
          public sealed class BoxArg
          {
              public int Number;
              public BoxArg() { }
              public BoxArg(int a, int b) { Number = a + b; }
          }
          """;

    [TestCase("public class Holder { private static readonly object Value; static Holder() { Value = new object(); } }")]
    [TestCase("public class Holder { public static readonly System.IDisposable Value; static Holder() { Value = null; } }")]
    [TestCase("public class Holder { internal static readonly int[] Value; static Holder() { Value = new int[2]; } }")]
    [TestCase(
        "public class Holder { internal static readonly System.Func<int,int> Value; static Holder() { Value = number => number + 1; } }"
    )]
    [TestCase(
        "public class Holder { private static readonly string Value; private static bool Flag; static Holder() { Value = Flag ? \"yes\" : \"no\"; } }"
    )]
    [TestCase(
        """
        public class Holder<T>
        {
            internal static readonly System.Collections.Generic.IEnumerable<T> Value;
            static Holder() { Value = Lookup.Get(typeof(T)) as System.Collections.Generic.IEnumerable<T>; }
        }
        public static class Lookup { public static object Get(System.Type type) => null; }
        """
    )]
    public async Task StaticConstructorStoresAreStaticEffects(string source)
    {
        ArgumentNullException.ThrowIfNull(source);

        var lowering = await LowerStaticConstructorAsync(source);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var writes = lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrWriteInstruction>();

        Assert.That(writes.Single().Region, Is.EqualTo(IrWriteRegion.Static));
    }

    [Test]
    public async Task StaticConstructorRejectsADelegateThatCapturesMutableStorage()
    {
        var lowering = await LowerStaticConstructorAsync(
            "public class Holder { internal static readonly System.Func<int> Value; "
                + "static Holder() { int count = 0; Value = () => ++count; } }"
        );
        Assert.That(lowering.IsExact, Is.False);
    }

    [Test]
    public async Task StaticConstructorEvaluatesCallsBeforePublishingTheReference()
    {
        var lowering = await LowerStaticConstructorAsync(
            "public class Holder { private static readonly string Value; "
                + "static Holder() { Value = System.Environment.GetEnvironmentVariable(\"KEY\"); } }"
        );

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var effects = lowering
            .Program.Blocks.SelectMany(static block => block.Instructions)
            .Where(static instruction => instruction is IrCallInstruction or IrWriteInstruction)
            .ToArray();

        Assert.That(effects, Has.Length.EqualTo(2));
        Assert.That(effects[0], Is.TypeOf<IrCallInstruction>());
        Assert.That(effects[1], Is.TypeOf<IrWriteInstruction>());
    }

    [Test]
    public async Task StaticMemberInitializersRunInOrderBeforeTheConstructorBody()
    {
        var lowering = await LowerStaticConstructorAsync(
            """
            public class Holder
            {
                private static readonly int First = 1, Second = 2;
                private static string Label { get; } = System.Environment.GetEnvironmentVariable("KEY");
                private string Ignored = "instance";
                private const int Skipped = 5;
                private static int Result;
                static Holder() { Result = Skipped; }
            }
            """
        );
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var effects = lowering.Program.Blocks.SelectMany(static block => block.Instructions)
            .Where(static instruction => instruction is IrCallInstruction or IrWriteInstruction)
            .OrderBy(static instruction => instruction.Id.Value).ToArray();
        Assert.That(effects, Has.Length.EqualTo(5));
        Assert.That(effects[2], Is.TypeOf<IrCallInstruction>());
        Assert.That(effects.OfType<IrWriteInstruction>().Select(static write => write.Region), Is.All.EqualTo(IrWriteRegion.Static));
    }

    [Test]
    public void CallbackBeforeReadingFactoryAllocatedStaticFieldKeepsInitializationComplete()
    {
        const string member = """
            System.IDisposable Target(System.IObserver<int> observer, bool completed)
            {
                if (completed)
                {
                    observer.OnCompleted();
                    return Holder.Empty;
                }
                return null!;
            }
            """;
        const string types = """
            static class Holder
            {
                public static readonly System.IDisposable Empty = Factory.Wrap(delegate { });
            }
            static class Factory
            {
                public static System.IDisposable Wrap(System.Action callback) => new Wrapper(callback);
                sealed class Wrapper(System.Action callback) : System.IDisposable
                {
                    private System.Action? action = callback ?? throw new System.ArgumentNullException(nameof(callback));
                    public void Dispose() => action?.Invoke();
                }
            }
            """;
        using var subject = TypedProgramSubject.Create(member, types, admitsUnknownCalls: true);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(lowering.SourceInitializationAllocates, Is.True);
            Assert.That(lowering.SourceInitializationEffectsComplete, Is.True);
            Assert.That(lowering.HasUncheckedStaticInitializer, Is.False);
            Assert.That(instructions.OfType<IrCallInstruction>(), Has.Exactly(1).Items);
            Assert.That(instructions.OfType<IrHavocInstruction>()
                .Count(read => IrOperationSites.ReadsStaticField(subject.Factory, read.Operation)), Is.EqualTo(1));
        }
    }

    [TestCase("int Target() => Slots.Value + Slots.Value;", "[System.ThreadStatic] public static int Value = 1;", 2, 0, false)]
    [TestCase("int Target() => Slots.Value;", "[System.ThreadStatic] public static readonly int Value = 1;", 1, 0, false)]
    [TestCase("int Target() => Slots.Value;", "[System.ThreadStatic] public static int Value = System.Console.Read();", 1, 1, true)]
    [TestCase("int Target() => Slots.Value;", "[System.ThreadStatic] public static int Value; static Slots() { System.Console.WriteLine(); }", 1, 1, false)]
    [TestCase("object Target() => Slots.Value;", "[System.ThreadStatic] public static readonly object Value = new object();", 1, 1, true)]
    [TestCase("int[] Target() => Slots.Value;", "[System.ThreadStatic] public static int[] Value = new int[1];", 1, 1, true)]
    [TestCase("dynamic Target() => Slots.Value;", "[System.ThreadStatic] public static dynamic Value = new object();", 1, 1, true)]
    public void ThreadStaticReadsKeepPerThreadValuesAndInitializerEffects(
        string member, string fields, int reads, int calls, bool uncheckedInitializer
    )
    {
        using var subject = TypedProgramSubject.Create(member, "public static class Slots { " + fields + " }");
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target) { AdmitsUnknownInitializerCalls = true };
        var lowering = RoslynProgramLowering.LowerCandidate(
            subject.Graph, context, static _ => true, null, TestContext.CurrentContext.CancellationToken, opaqueCalls: true
        );

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var staticReads = instructions.OfType<IrHavocInstruction>()
            .Where(read => IrOperationSites.ReadsStaticField(subject.Factory, read.Operation)).ToArray();
        var initializers = instructions.OfType<IrCallInstruction>().ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(lowering.SourceInitializationEffectsComplete, Is.False);
            Assert.That(lowering.HasUncheckedStaticInitializer, Is.EqualTo(uncheckedInitializer));
            Assert.That(staticReads, Has.Length.EqualTo(reads));
            Assert.That(staticReads.SelectMany(static read => read.Variables).Distinct().Count(), Is.EqualTo(reads));
            Assert.That(initializers, Has.Length.EqualTo(calls));
            Assert.That(initializers.All(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.All), Is.True);
            Assert.That(initializers.All(call => staticReads.All(read => read.Id.Value > call.Id.Value)), Is.True);
        }
    }

    [TestCase("int Target() { System.Console.WriteLine(); return Slots.Value; }")]
    [TestCase("int Target(bool flag) => flag ? Slots.Value : 0;")]
    [TestCase("void Target() { Slots.Value = 1; }")]
    [TestCase("int Target() => ++Slots.Value;")]
    [TestCase("int Target() => System.Threading.Interlocked.Increment(ref Slots.Value);")]
    public void ThreadStaticReadsDoNotBypassInitializerOrderingOrAdmitAliases(string member)
    {
        const string fields = "public static class Slots { [System.ThreadStatic] public static int Value = System.Console.Read(); }";
        using var subject = TypedProgramSubject.Create(member, fields);
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target) { AdmitsUnknownInitializerCalls = true };
        var lowering = RoslynProgramLowering.LowerCandidate(
            subject.Graph, context, static _ => true, null, TestContext.CurrentContext.CancellationToken, opaqueCalls: true
        );

        Assert.That(lowering.IsExact, Is.False);
    }

    [TestCase("void Target() { Slots.Value = 1; }", false)]
    [TestCase("int Target() => ++Slots.Value;", false)]
    [TestCase("void Target() { Slots.Items = new int[1]; }", false)]
    [TestCase("void Target() { StructSlots.Value = 1; }", false)]
    [TestCase("int Target() => Slots.Value;", true)]
    [TestCase("void Target() { Plain.Value = 1; }", true)]
    [TestCase("int Target() => Plain.Value;", true)]
    public void ThreadStaticWithoutStaticConstructorIsNotAdmittedAsSharedWritableStorage(string member, bool admitted)
    {
        const string fields =
            "public static class Slots { [System.ThreadStatic] public static int Value; [System.ThreadStatic] public static int[] Items; } "
            + "public struct StructSlots { [System.ThreadStatic] public static int Value; } "
            + "public static class Plain { public static int Value; }";
        using var subject = TypedProgramSubject.Create(member, fields);
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target) { AdmitsUnknownInitializerCalls = true };
        var lowering = RoslynProgramLowering.LowerCandidate(
            subject.Graph, context, static _ => true, null, TestContext.CurrentContext.CancellationToken, opaqueCalls: true
        );

        Assert.That(lowering.IsExact, Is.EqualTo(admitted), lowering.Classification.Abstention.ToString());
    }

    [TestCase(
        "int Target() => Slots.Prop;",
        "[field: System.ThreadStatic] public static int Prop { get; } = 1;",
        1, 0, false
    )]
    [TestCase(
        "int Target() => Slots.Prop;",
        "[field: System.ThreadStatic] public static int Prop { get; set; } = 1;",
        1, 0, false
    )]
    [TestCase(
        "int Target() => Slots.Prop;",
        "[System.ThreadStatic] public static int Value = 1; public static int Prop => Value;",
        1, 0, false
    )]
    [TestCase(
        "int Target() => Slots.Prop;",
        "[System.ThreadStatic] public static int Value = 1; public static int Prop { get { return Value; } }",
        1, 0, false
    )]
    [TestCase(
        "int Target() => Slots.Prop;",
        "[System.ThreadStatic] public static int Value = System.Console.Read(); public static int Prop => Value;",
        1, 1, true
    )]
    public void ThreadStaticBackedStaticPropertyReadsKeepPerThreadValuesAndInitializerEffects(
        string member, string fields, int reads, int calls, bool uncheckedInitializer
    )
    {
        using var subject = TypedProgramSubject.Create(member, "public static class Slots { " + fields + " }");
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target) { AdmitsUnknownInitializerCalls = true };
        var lowering = RoslynProgramLowering.LowerCandidate(
            subject.Graph, context, static _ => true, null, TestContext.CurrentContext.CancellationToken, opaqueCalls: true
        );

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var staticReads = instructions.OfType<IrHavocInstruction>()
            .Where(read => IrOperationSites.ReadsStaticField(subject.Factory, read.Operation)).ToArray();
        var initializers = instructions.OfType<IrCallInstruction>().ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(lowering.SourceInitializationEffectsComplete, Is.False);
            Assert.That(lowering.HasUncheckedStaticInitializer, Is.EqualTo(uncheckedInitializer));
            Assert.That(staticReads, Has.Length.EqualTo(reads));
            Assert.That(staticReads.SelectMany(static read => read.Variables).Distinct().Count(), Is.EqualTo(reads));
            Assert.That(initializers, Has.Length.EqualTo(calls));
            Assert.That(initializers.All(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.All), Is.True);
            Assert.That(initializers.All(call => staticReads.All(read => read.Id.Value > call.Id.Value)), Is.True);
        }
    }

    [TestCase("int Target() => ++Slots.Prop;")]
    [TestCase("void Target() { System.Console.WriteLine(); Slots.Prop = 1; }")]
    public void ThreadStaticBackedStaticPropertyWritesStayRefused(string member)
    {
        const string fields =
            "public static class Slots { [field: System.ThreadStatic] public static int Prop { get; set; } = System.Console.Read(); }";
        using var subject = TypedProgramSubject.Create(member, fields);
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target) { AdmitsUnknownInitializerCalls = true };
        var lowering = RoslynProgramLowering.LowerCandidate(
            subject.Graph, context, static _ => true, null, TestContext.CurrentContext.CancellationToken, opaqueCalls: true
        );

        Assert.That(lowering.IsExact, Is.False);
    }

    // The enclosing type has an effectful explicit constructor, but the
    // nested declaring type's own initializer is pure and never accesses
    // the enclosing type, so nested field and property reads share the
    // same initialization-free boundary.
    [TestCase("int Target() => Outer.Inner.Value;","public static class Inner { public static readonly int Value = 7; }")]
    [TestCase("int Target() => Outer.Inner.Prop;","public static class Inner { public static readonly int Value = 7; public static int Prop => Value; }")]
    [TestCase("int Target() => Outer.Inner.Prop;","public static class Inner { public static readonly int Value = 7; public static int Prop { get { return Value; } } }")]
    [TestCase("int Target() => Outer.Inner.Prop;","public static class Inner { public static int Prop { get; } = 7; }")]
    [TestCase("int Target() => Outer.Inner.Prop;","public static class Inner { public static int Prop { get; set; } = 7; }")]
    [TestCase("int Target() => Outer.Inner.Value;","public static class Inner { public static int Value = 7; }")]
    [TestCase("int Target() => Outer.Inner.Value;","public static class Inner { [System.ThreadStatic] public static int Value = 1; }")]
    [TestCase("int Target() => Outer.Inner.Prop;","public static class Inner { [field: System.ThreadStatic] public static int Prop { get; } = 7; }")]
    [TestCase("int Target() => Outer.Inner.Flag;","public static class Inner { public static volatile int Flag = 7; }")]
    [TestCase("int Target() => Outer.Inner.Prop;","public static class Inner { public static volatile int Flag = 7; public static int Prop => Flag; }")]
    public void NestedStaticFieldAndPropertyReadsShareTheDeclaringTypeBoundary(string member, string inner)
    {
        const string outer = "public static class Outer { static Outer() { System.Console.WriteLine(); } ";
        using var subject = TypedProgramSubject.Create(member, outer + inner + " }");
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(
            lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrHavocInstruction>()
                .Count(read => IrOperationSites.ReadsStaticField(subject.Factory, read.Operation)),
            Is.EqualTo(1));
    }

    [TestCase(
        "int Target() => Outer.Inner.Prop;",
        "public static class Outer { public static class Inner { static Inner() { System.Console.WriteLine(); } public static readonly int Value = 7; public static int Prop => Value; } }"
    )]
    [TestCase(
        "int Target() => Outer.Inner.Value;",
        "public static class Outer { public static class Inner { static Inner() { System.Console.WriteLine(); } public static readonly int Value = 7; } }"
    )]
    [TestCase(
        "int Target() => Outer.Inner.Prop;",
        "public static class Outer { public static int Counter; static Outer() { Counter = 1; System.Console.WriteLine(); } public static class Inner { public static readonly int Value = Outer.Counter; public static int Prop => Value; } }"
    )]
    public void NestedStaticReadsThroughEffectfulInitializersStayRefused(string member, string types)
    {
        using var subject = TypedProgramSubject.Create(member, types);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.False);
    }

    // A mutation triggers only the declaring type's initializer, like the
    // corresponding read, so it shares the declaring-type boundary.
    [TestCase(
        "int Target() => ++Outer.Inner.Prop;",
        "public static class Outer { static Outer() { System.Console.WriteLine(); } public static class Inner { public static int Prop { get; set; } = 7; } }"
    )]
    [TestCase(
        "int Target() => ++Outer.Inner.Value;",
        "public static class Outer { static Outer() { System.Console.WriteLine(); } public static class Inner { public static int Value = 7; } }"
    )]
    public void NestedStaticMutationsShareTheDeclaringTypeBoundary(string member, string types)
    {
        using var subject = TypedProgramSubject.Create(member, types);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [TestCase("private static volatile int Slot = 5;")]
    [TestCase("[System.ThreadStatic] private static int Slot = 5;")]
    public async Task UnsupportedStaticStorageIsNeverSkipped(string member)
    {
        var lowering = await LowerStaticConstructorAsync("public class Holder { " + member + " static Holder() { } }");
        Assert.That(lowering.IsExact, Is.False);
    }

    [Test]
    public async Task StaticEventPartialClassAndPartialPropertyInitializersLowerViaSourceBodyGraphs()
    {
        const string source = """
            public partial class Holder
            {
                private static readonly int First = 1;
                public static event System.Action? Tick = delegate { };
                public static partial int Value { get; }
                static Holder() { Result = First; }
            }
            public partial class Holder
            {
                public static partial int Value { get => field; } = 2;
                private static int Result;
            }
            """;
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview), cancellationToken: token);
        var compilation = CSharpCompilation.Create(
            "PartialStaticHolder",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);

        var syntax = (await tree.GetRootAsync(token)).DescendantNodes().OfType<ConstructorDeclarationSyntax>().Single();
        var model = compilation.GetSemanticModel(tree);
        var method = (IMethodSymbol)model.GetDeclaredSymbol(syntax, token)!;
        var graph = SourceBodyGraphs.CreateGraph(syntax, method, model, token);
        Assert.That(graph, Is.Not.Null);

        var context = new TotalLoweringContext(new IrFactory(), method);
        var lowering = RoslynProgramLowering.LowerCandidate(graph!, context, static _ => true, null, token, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var writes = lowering.Program.Blocks
            .SelectMany(static block => block.Instructions)
            .OfType<IrWriteInstruction>()
            .ToArray();
        Assert.That(writes, Has.Length.EqualTo(4));
        Assert.That(writes.Select(static write => write.Region), Is.All.EqualTo(IrWriteRegion.Static));
    }

    [Test]
    public void OnlyTheDeclaringStaticConstructorMayStoreAnOrdinaryReadonlyReference()
    {
        const string source = """
            public class Holder
            {
                public static readonly object Value;
                [System.ThreadStatic] public static readonly object PerThread;
                public static readonly int Number;
                static Holder() { }
                public static void Other() { }
            }
            public class Foreign { public static readonly object Value; }
            public class Cache<T> { public static readonly object Value; static Cache() { } }
            """;
        var compilation = CSharpCompilation.Create(
            "Holder",
            [CSharpSyntaxTree.ParseText(source)],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var owner = compilation.GetTypeByMetadataName("Holder")!;
        var value = owner.GetMembers("Value").OfType<IFieldSymbol>().Single();
        var constructor = new RoslynTotalExpressionLowerer(new TotalLoweringContext(new IrFactory(), owner.StaticConstructors.Single()));
        var other = new RoslynTotalExpressionLowerer(
            new TotalLoweringContext(new IrFactory(), owner.GetMembers("Other").OfType<IMethodSymbol>().Single())
        );

        Assert.That(constructor.IsInitializedStaticWrite(value), Is.True);
        Assert.That(other.IsInitializedStaticWrite(value), Is.False);
        Assert.That(
            constructor.IsInitializedStaticWrite(owner.GetMembers("PerThread").OfType<IFieldSymbol>().Single()),
            Is.False
        );
        Assert.That(
            constructor.IsInitializedStaticWrite(owner.GetMembers("Number").OfType<IFieldSymbol>().Single()),
            Is.False
        );

        var foreign = compilation.GetTypeByMetadataName("Foreign")!.GetMembers("Value").OfType<IFieldSymbol>().Single();

        Assert.That(constructor.IsInitializedStaticWrite(foreign), Is.False);

        var cache = compilation.GetTypeByMetadataName("Cache`1")!;
        var generic = new RoslynTotalExpressionLowerer(new TotalLoweringContext(new IrFactory(), cache.StaticConstructors.Single()));
        var closed = cache
            .Construct(compilation.GetSpecialType(SpecialType.System_Int32))
            .GetMembers("Value")
            .OfType<IFieldSymbol>()
            .Single();

        Assert.That(generic.IsInitializedStaticWrite(closed), Is.False);
    }

    private static async Task<FrontendProgramLoweringResult> LowerStaticConstructorAsync(string source)
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(source, cancellationToken: token);
        var compilation = CSharpCompilation.Create(
            "Holder",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        Assert.That(
            compilation.GetDiagnostics(token).Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error),
            Is.Empty
        );
        var syntax = (await tree.GetRootAsync(token)).DescendantNodes().OfType<ConstructorDeclarationSyntax>().Single();
        var model = compilation.GetSemanticModel(tree);
        var context = new TotalLoweringContext(new IrFactory(), (IMethodSymbol)model.GetDeclaredSymbol(syntax, token)!);
        var graph = ControlFlowGraph.Create(syntax, model, token)!;
        return RoslynProgramLowering.LowerCandidate(graph, context, static _ => true, null, token, opaqueCalls: true);
    }

    [TestCase(
        "int Target() { return S; } private static readonly int S = Init(); private static int Init() { System.Console.WriteLine(); return 1; }"
    )]
    [TestCase(
        "string Target() { return Name; } private static readonly string Name; static Subject() { Name = \"ok\"; System.Console.WriteLine(); }"
    )]
    public void OwnTypeStaticFieldReadLowersEvenWithEffectfulInitializer(string members)
    {
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members, ExtraTypes);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var staticReads = lowering
            .Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrHavocInstruction>()
            .Where(havoc => IrOperationSites.ReadsStaticField(subject.Factory, havoc.Operation))
            .ToImmutableArray();

        Assert.That(staticReads, Is.Not.Empty);
    }

    [Test]
    public async Task OwnTypeInstanceMethodStaticFieldReadLowersEvenWithEffectfulInitializer()
    {
        const string source =
            "public class OwnInstance { private static readonly int S = Init(); private static int Init() { System.Console.WriteLine(); return 1; } public int Target() { return S; } }";
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp12), "own.cs", cancellationToken: token);
        var compilation = CSharpCompilation.Create(
            "OwnInstanceSubject",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );

        Assert.That(compilation.GetDiagnostics(token).Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);

        var syntax = (await tree.GetRootAsync(token))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(static m => m.Identifier.ValueText == "Target");
        var model = compilation.GetSemanticModel(tree);
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, (IMethodSymbol)model.GetDeclaredSymbol(syntax, token)!);
        var graph = ControlFlowGraph.Create(syntax, model, token)!;
        var lowering = RoslynProgramLowering.LowerCandidate(graph, context, static _ => true, null, token, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var staticReads = lowering
            .Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrHavocInstruction>()
            .Where(havoc => IrOperationSites.ReadsStaticField(factory, havoc.Operation))
            .ToImmutableArray();

        Assert.That(staticReads, Is.Not.Empty);
    }

    [TestCase("void Target(int x) { Counter = x; } private static int Counter; static Subject() { System.Console.WriteLine(); }")]
    [TestCase("int Target() { return ++Counter; } private static int Counter; static Subject() { System.Console.WriteLine(); }")]
    [TestCase("void Target() { Counter++; } private static int Counter; static Subject() { System.Console.WriteLine(); }")]
    [TestCase(
        "int Target(int x) { Counter += x; return Counter; } private static int Counter; static Subject() { System.Console.WriteLine(); }"
    )]
    [TestCase(
        "void Target(System.DateTime d) { Stamp = d; } private static System.DateTime Stamp; static Subject() { System.Console.WriteLine(); }"
    )]
    [TestCase(
        "void Target(System.DateTime d) { Stamp = d; } private static System.DateTime Stamp { get; set; } static Subject() { System.Console.WriteLine(); }"
    )]
    [TestCase(
        "string Target(string fallback) { return Cached ??= fallback; } private static string? Cached; static Subject() { System.Console.WriteLine(); }"
    )]
    [TestCase(
        "void Target(bool flag, string a, string b) { Cached = flag ? a : b; } private static string? Cached; static Subject() { System.Console.WriteLine(); }"
    )]
    [TestCase("void Target(bool flag, string a, string b) { PlainStatic.Text = flag ? a : b; }")]
    [TestCase("string Target(string fallback) { return PlainStatic.Text ??= fallback; }")]
    public void StaticFieldWriteAndCapturedStoreEmitStaticWrite(string members)
    {
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members, ExtraTypes);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var staticWrites = lowering
            .Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrWriteInstruction>()
            .Where(static write => write.Region == IrWriteRegion.Static)
            .ToImmutableArray();

        Assert.That(staticWrites, Is.Not.Empty);
    }

    [Test]
    public void OwnTypeStaticValueCaptureIsNotTreatedAsStoreTarget()
    {
        const string members =
            "string Target(bool flag) { return flag ? A : B; } "
            + "private static readonly string A = Init(); private static readonly string B = Init(); "
            + "private static string Init() { System.Console.WriteLine(); return \"x\"; }";
        using var subject = TypedProgramSubject.Create(members, ExtraTypes);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [Test]
    public void OwnTypeVolatileStaticReadLowersWithSynchronization()
    {
        const string members =
            "int Target() { return Flag; } private static volatile int Flag; static Subject() { System.Console.WriteLine(); }";
        using var subject = TypedProgramSubject.Create(members, ExtraTypes);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var calls = lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().ToImmutableArray();
        var staticReads = lowering
            .Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrHavocInstruction>()
            .Where(havoc => IrOperationSites.ReadsStaticField(subject.Factory, havoc.Operation))
            .ToImmutableArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(calls, Has.Length.EqualTo(1));
            Assert.That(IrOpaqueCallSite.Effects(subject.Factory, calls[0].Operation), Is.EqualTo(IrOpaqueCallEffects.Synchronizes));
            Assert.That(staticReads, Has.Length.EqualTo(1));
        }
    }

    // A property whose getter returns only a volatile field shares the
    // volatile field read path, including on owners whose explicit static
    // constructor the source-getter path refuses to inline through.
    [TestCase("int Target(C c) => c.Prop;", "public class C { public volatile int Flag = 7; static C() { System.Console.WriteLine(); } public int Prop => Flag; }")]
    [TestCase("int Target(C c) => c.Prop;", "public class C { public volatile int Flag = 7; static C() { System.Console.WriteLine(); } public int Prop { get { return Flag; } } }")]
    [TestCase("int Target(Outer.Inner i) => i.Prop;", "public static class Outer { public class Inner { static Inner() { System.Console.WriteLine(); } public volatile int Flag = 7; public int Prop => Flag; } }")]
    [TestCase("int Target(C<int> c) => c.Prop;", "public class C<T> { public volatile int Flag = 7; static C() { System.Console.WriteLine(); } public int Prop => Flag; }")]
    [TestCase("int Target(C c) => c.Prop;", "public class C { public volatile int Flag; public int Prop => Flag; }")]
    [TestCase("int Target(C c) { System.Console.WriteLine(); return c.Prop; }", "public class C { public volatile int Flag; public int Prop => Flag; }")]
    public void InstanceVolatilePropertyReadsShareTheVolatileFieldPath(string member, string types)
    {
        using var subject = TypedProgramSubject.Create(member, types);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var calls = lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().ToImmutableArray();
        Assert.That(calls.Count(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.Synchronizes), Is.EqualTo(1));
    }

    [TestCase("int Target(S s) => s.Flag;", "public struct S { public volatile int Flag; }")]
    [TestCase("int Target(S s) => s.Prop;", "public struct S { public volatile int Flag; public int Prop => Flag; }")]
    [TestCase("void Target() { Slots.Flag = 1; }", "public static class Slots { static Slots() { System.Console.WriteLine(); } public static volatile int Flag; }")]
    [TestCase("void Target() { Slots.Prop = 1; }", "public static class Slots { static Slots() { System.Console.WriteLine(); } public static volatile int Flag; public static int Prop { get => Flag; set => Flag = value; } }")]
    public void VolatileReadsAndWritesThroughEffectfulInitializersStayRefused(string member, string types)
    {
        using var subject = TypedProgramSubject.Create(member, types);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.False);
    }

    [Test]
    public void OwnTypeStaticFieldLikeEventLowersWhileCrossTypeEffectfulStaysRefused()
    {
        const string ownMembers =
            "System.Action? Target(System.Action h) { Tick += h; return Tick; } "
            + "private static event System.Action? Tick; static Subject() { System.Console.WriteLine(); }";
        using (var own = TypedProgramSubject.Create(ownMembers, ExtraTypes))
        {
            var lowering = own.LowerSourceCalls(false, opaqueCalls: true);
            Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        }

        const string crossMembers = "void Target(System.Action h) { EventHolder.OnTick += h; }";
        using (var cross = TypedProgramSubject.Create(crossMembers, ExtraTypes))
        {
            var lowering = cross.LowerSourceCalls(false, opaqueCalls: true);
            Assert.That(lowering.IsExact, Is.False);
        }
    }

    [TestCase("int Target(Box box, int value) { box.Value = value; return box.Value; }")]
    [TestCase("int Target(Box box) { return ++box.Value; }")]
    [TestCase("int Target(Box box, int value) { return box.Value += value; }")]
    [TestCase("object Target(Box box, object value) { box.Reference = value; return box.Reference; }")]
    [TestCase("int Target(Box box, bool flag) { box.Value = flag ? 1 : 2; return box.Value; }")]
    public void InstanceStoresDoNotTriggerAnExplicitStaticConstructor(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(
            member,
            "public sealed class Box { public int Value; public object Reference; static Box() { System.Console.WriteLine(); } }"
        );
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var instructions = lowered.Program.Blocks.SelectMany(block => block.Instructions).ToArray();

        Assert.That(instructions.OfType<IrCallInstruction>(), Is.Empty);
        Assert.That(instructions.OfType<IrWriteInstruction>().Single(write => write.IsStore).Region, Is.EqualTo(IrWriteRegion.Parameter));
        Assert.That(lowered.SourceInitializationEffectsComplete, Is.True);
    }

    [Test]
    public void NestedFieldReadAfterAnObservationDoesNotScheduleAnOpaqueInitializer()
    {
        const string source = """
            static class Outer
            {
                static Outer() { System.Console.WriteLine(); }
                public static class Inner
                {
                    public static readonly object Value = new object();
                }
            }
            """;
        using var subject = TypedProgramSubject.Create(
            "object Target(int[] items) { int n = items[0]; return Outer.Inner.Value; }",
            source, admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(lowered.SourceInitializationAllocates, Is.True);
            Assert.That(lowered.SourceInitializationEffectsComplete, Is.True);
            Assert.That(lowered.HasUncheckedStaticInitializer, Is.False);
            Assert.That(lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>(), Is.Empty);
        }
    }

    [TestCase("", true)]
    [TestCase("private static readonly int Dependency = Outer.Counter;", false)]
    [TestCase("private static readonly int Dependency = System.Console.Read();", false)]
    public void NestedSentinelReadChecksItsOwnInitializationAndAnyOuterDependencies(string initializer, bool admitted)
    {
        var types = $$"""
            static class State { public static int Initializations; }
            static class Outer
            {
                static Outer() { Counter = ++State.Initializations; }
                public static readonly int Counter;
                public sealed class Row
                {
                    private readonly object[] items = new object[1];
                    private sealed class Sentinel
                    {
                        public static readonly Sentinel Empty = new Sentinel();
                        private Sentinel() { }
                        {{initializer}}
                    }
                    public bool Remove(int index)
                    {
                        if (index < 0 || index >= items.Length || items[index] is Sentinel) return false;
                        items[index] = Sentinel.Empty;
                        return true;
                    }
                }
            }
            """;
        using var subject = TypedProgramSubject.Create(
            "int Target() { new Outer.Row().Remove(0); return State.Initializations; }", types);
        if (admitted)
        { Assert.That(subject.Invoke([]), Is.EqualTo(0)); }

        var tree = subject.Compilation.SyntaxTrees.Single();
        var model = subject.Compilation.GetSemanticModel(tree);
        var method = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Single(static declaration => declaration.Identifier.ValueText == "Remove");
        var context = new TotalLoweringContext(subject.Factory, model.GetDeclaredSymbol(method)!)
            { AdmitsUnknownInitializerCalls = true };
        var lowering = RoslynProgramLowering.LowerCandidate(
            ControlFlowGraph.Create(method, model)!, context, static _ => true, null,
            TestContext.CurrentContext.CancellationToken, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.EqualTo(admitted), lowering.Classification.Abstention.ToString());
        if (!admitted)
        { return; }
        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(lowering.SourceInitializationAllocates, Is.True);
            Assert.That(lowering.SourceInitializationEffectsComplete, Is.True);
            Assert.That(lowering.HasUncheckedStaticInitializer, Is.False);
            var initializerCalls = instructions.OfType<IrCallInstruction>()
                .Where(call => subject.Factory.GetOperationInfo(call.Operation).SourceSpan is { } span &&
                    subject.Source.Substring(span.Start, span.Length) == "Sentinel.Empty");
            Assert.That(initializerCalls, Is.Empty);
            Assert.That(instructions.OfType<IrHavocInstruction>()
                .Count(read => IrOperationSites.ReadsStaticField(subject.Factory, read.Operation)), Is.EqualTo(1));
        }
    }

    [TestCase("int Target() { return ExplicitInit.Value; }")]
    [TestCase("int Target() { try { return ExplicitInit.Value; } catch { return -1; } }")]
    public void CrossTypeExplicitStaticConstructorFieldReadEmitsAllEffectsOpaqueCallAndMarksIncomplete(string members)
    {
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members, ExtraTypes);
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target) { AdmitsUnknownInitializerCalls = true };
        var lowering = RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var calls = lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().ToImmutableArray();
        var throws = lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrThrowInstruction>().ToImmutableArray();
        var staticReads = lowering
            .Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrHavocInstruction>()
            .Where(havoc => IrOperationSites.ReadsStaticField(subject.Factory, havoc.Operation))
            .ToImmutableArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(lowering.SourceInitializationEffectsComplete, Is.False);
            Assert.That(calls, Has.Length.EqualTo(1));
            Assert.That(IrOpaqueCallSite.Effects(subject.Factory, calls[0].Operation), Is.EqualTo(IrOpaqueCallEffects.All));
            Assert.That(throws, Has.Length.EqualTo(1));
            Assert.That(throws[0].ExceptionKind, Is.EqualTo(IrExceptionKind.Unknown));
            Assert.That(staticReads, Has.Length.EqualTo(1));
        }
    }

    [TestCase("int Target() => BeforeFieldInit.Value;", 1)]
    [TestCase("int Target() => Selector.Get();", 1)]
    [TestCase("int Target() => Consume.Id(Selector.Get());", 1)]
    [TestCase("void Target() { Consume.Ignore(Selector.Get()); }", 1)]
    [TestCase("int Target(bool flag) => Selector.Choose(flag);", 2)]
    [TestCase("int Target(bool flag) => flag ? Selector.Get() : Selector.Choose(flag);", 3)]
    [TestCase("int Target() => BeforeFieldInit.Value + BeforeFieldInit.Value;", 2)]
    [TestCase("int Target() { var first = BeforeFieldInit.Value; return first + BeforeFieldInit.Value; }", 2)]
    [TestCase("int Target() => Cache<int>.Value + Cache<int>.Repeated;", 2)]
    [TestCase("int Target() => Cache<int>.Repeated + Cache<int>.Value;", 2)]
    [TestCase("int Target() => Cache<int>.Direct + Cache<int>.Repeated;", 2)]
    [TestCase("int Target() => Cache<int>.Repeated + Cache<int>.Direct;", 2)]
    [TestCase("int Target() => BeforeInitStaticStruct.Seed;", 1)]
    [TestCase("int Target() => BeforeInitStaticStruct.Seed + BeforeInitStaticStruct.Other;", 2)]
    [TestCase("int Target() => BeforeInitStaticStruct.AutoProp + BeforeInitStaticStruct.Seed;", 2)]
    [TestCase("int Target(int x) { int a = x; return a + BeforeFieldInit.Value; }", 1)]
    [TestCase("BoxArg Target(int x) => new BoxArg(x, BeforeFieldInit.Value);", 1)]
    [TestCase("int Target(int x) { if (x < BeforeFieldInit.Value) { throw new System.InvalidOperationException(); } return x; }", 1)]
    public void LeadingReadOfImplicitlyInitializedTypeHasAnUnknownInitializer(string members, int count)
    {
        using var subject = TypedProgramSubject.Create(members, ExtraTypes);
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target) { AdmitsUnknownInitializerCalls = true };
        var lowering = RoslynProgramLowering.LowerCandidate(
            subject.Graph, context, static _ => true, null, TestContext.CurrentContext.CancellationToken, opaqueCalls: true
        );
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var call = instructions.OfType<IrCallInstruction>().First();
        var reads = instructions.OfType<IrHavocInstruction>()
            .Where(havoc => IrOperationSites.ReadsStaticField(subject.Factory, havoc.Operation)).ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(lowering.SourceInitializationEffectsComplete, Is.False);
            Assert.That(lowering.HasUncheckedStaticInitializer, Is.True);
            Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
            Assert.That(instructions.OfType<IrThrowInstruction>().Any(static thrown => thrown.ExceptionKind == IrExceptionKind.Unknown), Is.True);
            Assert.That(reads, Has.Length.EqualTo(count));
            Assert.That(reads.All(read => read.Id.Value > call.Id.Value), Is.True);
        }
    }

    [TestCase("int Target() => Cache<int>.Attributed;")]
    [TestCase("int Target() => Cache<int>.Computed;")]
    [TestCase("int Target() => Cache<int>.Custom;")]
    [TestCase("void Target(int x) { Cache<int>.Custom = x; }")]
    [TestCase("int Target() => BeforeInitStaticStruct.Computed;")]
    [TestCase("int Target() => Cache<int>.VolatileFlag;")]
    [TestCase("int Target() => BeforeInitStaticStruct.VolatileFlag;")]
    [TestCase("void Target(int x) { Cache<int>.Direct = x; }")]
    [TestCase("void Target(int x) { BeforeInitStaticStruct.Seed = x; }")]
    [TestCase("int Target() => BeforeInitStaticStruct.Seed++;")]
    [TestCase("int Target(int x) { BeforeInitStaticStruct.Seed += x; return BeforeInitStaticStruct.Other; }")]
    [TestCase("string Target(string fallback) => Cache<int>.Text ??= fallback;")]
    [TestCase("string Target(string fallback) => BeforeInitStaticStruct.Text ??= fallback;")]
    [TestCase("void Target(int x) { BeforeInitStaticStruct.AutoProp = x; }")]
    [TestCase("int Target() => BeforeInitStaticStruct.AutoProp++;")]
    public void LeadingComputedStaticPropertiesAndWritesEmitUncheckedAllEffectsInitializer(string members)
    {
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members, ExtraTypes);
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target) { AdmitsUnknownInitializerCalls = true };
        var lowering = RoslynProgramLowering.LowerCandidate(
            subject.Graph, context, static _ => true, null, TestContext.CurrentContext.CancellationToken, opaqueCalls: true
        );
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var calls = instructions.OfType<IrCallInstruction>().ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(lowering.SourceInitializationEffectsComplete, Is.False);
            Assert.That(lowering.HasUncheckedStaticInitializer, Is.True);
            Assert.That(calls.Any(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.All), Is.True);
            Assert.That(instructions.OfType<IrThrowInstruction>().Any(static thrown => thrown.ExceptionKind == IrExceptionKind.Unknown), Is.True);
        }
    }

    [TestCase("void Target(int x) { PlainStaticStruct.Counter = x; }")]
    [TestCase("int Target() => PlainStaticStruct.Counter++;")]
    [TestCase("int Target(int x) { PlainStaticStruct.Counter += x; return PlainStaticStruct.Counter; }")]
    [TestCase("void Target(int x) { PlainStaticStruct.AutoProp = x; }")]
    [TestCase("int Target() => PlainStaticStruct.AutoProp++;")]
    [TestCase("string Target(string fallback) => PlainStaticStruct.Text ??= fallback;")]
    [TestCase("void Target(bool flag, int a, int b) { PlainStaticStruct.AutoProp = flag ? a : b; }")]
    public void SourceStructStaticFieldAndPropertyWritesEmitStaticWrite(string members)
    {
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members, ExtraTypes);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var staticWrites = lowering.Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrWriteInstruction>()
            .Where(static write => write.Region == IrWriteRegion.Static)
            .ToArray();
        Assert.That(staticWrites, Is.Not.Empty);
    }

    [TestCase("int Target() => ExplicitInitStaticStruct.Seed;")]
    [TestCase("void Target(int x) { ExplicitInitStaticStruct.Counter = x; }")]
    [TestCase("int Target() => ExplicitInitStaticStruct.Counter++;")]
    [TestCase("void Target(int x) { ExplicitInitStaticStruct.AutoProp = x; }")]
    [TestCase("int Target() => ExplicitInitStaticStruct.AutoProp++;")]
    [TestCase("int Target(int x) { ExplicitInitStaticStruct.AutoProp += x; return ExplicitInitStaticStruct.AutoProp; }")]
    [TestCase("void Target(bool flag, int a, int b) { ExplicitInitStaticStruct.AutoProp = flag ? a : b; }")]
    public void ExplicitStaticConstructorStructStaticFieldAndPropertyAccessesLower(string members)
    {
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members, ExtraTypes);
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target) { AdmitsUnknownInitializerCalls = true };
        var lowering = RoslynProgramLowering.LowerCandidate(
            subject.Graph, context, static _ => true, null, TestContext.CurrentContext.CancellationToken, opaqueCalls: true
        );

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(lowering.SourceInitializationEffectsComplete, Is.False);
    }

    [TestCase("public class Holder { public static System.DayOfWeek Day { get; } static Holder() { Day = System.DayOfWeek.Monday; } }")]
    [TestCase("public class Holder { public static System.DayOfWeek Day { get; } static Holder() { Day = System.Environment.ProcessorCount > 0 ? System.DayOfWeek.Monday : System.DayOfWeek.Sunday; } }")]
    [TestCase("public class Holder { public static object Value { get; } static Holder() { Value = new object(); } }")]
    [TestCase("public struct Holder { public static int Number { get; } static Holder() { Number = 7; } }")]
    public async Task StaticConstructorGetOnlyAutoPropertyStoresAreStaticEffects(string source)
    {
        ArgumentNullException.ThrowIfNull(source);

        var lowering = await LowerStaticConstructorAsync(source);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var writes = lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrWriteInstruction>().ToArray();
        Assert.That(writes, Is.Not.Empty);
        Assert.That(writes.Select(static write => write.Region), Is.All.EqualTo(IrWriteRegion.Static));
    }

    [TestCase("System.Collections.Generic.IList<Token> Target() => Token.None;")]
    [TestCase("System.Collections.Generic.IList<Token> Target(string sql) { if (string.IsNullOrEmpty(sql)) return Token.None; return new System.Collections.Generic.List<Token>(); }")]
    [TestCase("System.Collections.Generic.IList<Token> Target(string sql) { System.Console.WriteLine(sql); return Token.None; }")]
    [TestCase("System.Collections.Generic.IList<Token> Target(string sql) { if (string.IsNullOrEmpty(sql)) return Token.None; if (!System.Text.RegularExpressions.Regex.IsMatch(sql, \"x\")) return Token.None; return new System.Collections.Generic.List<Token>(); }")]
    public void AComputedStaticStructGetterReturnsAnEmptyCollection(string member)
    {
        const string nested = """
            static Subject() { System.Console.WriteLine(); }
            public readonly struct Token
            {
                public string Value { get; }
                public Token(string value) { Value = value; }
                public static System.Collections.Generic.IList<Token> None => System.Array.Empty<Token>();
            }
            """;
        using var subject = TypedProgramSubject.Create(member + nested, admitsUnknownCalls: true);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
            Assert.That(lowering.HasUncheckedStaticInitializer, Is.False);
            Assert.That(lowering.SourceInitializationEffectsComplete, Is.True);
        }
    }

    [TestCase("static Token() { System.Console.WriteLine(); }")]
    [TestCase("private static readonly int Seed = System.Console.Read();")]
    public void AComputedGetterStillChecksItsOwnStructInitializer(string initializer)
    {
        using var subject = TypedProgramSubject.Create($$"""
            System.Collections.Generic.IList<Token> Target() => Token.None;
            static Subject() { System.Console.WriteLine(); }
            public readonly struct Token
            {
                {{initializer}}
                public static System.Collections.Generic.IList<Token> None => System.Array.Empty<Token>();
            }
            """);
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }

    [Test]
    public void LeadingStaticPropertyGetterWithPreconditionStaysRefused()
    {
        using var subject = TypedProgramSubject.Create("int Target() => Cache<int>.Guarded;", ExtraTypes);
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target) { AdmitsUnknownInitializerCalls = true };
        var lowering = RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            context,
            static callee =>
            {
                if (callee.Target.AssociatedSymbol is IPropertySymbol { Name: "Guarded" })
                {
                    callee.SourceCallPreconditions =
                    [
                        new(callee.Factory.Boolean(true), callee.Factory.Boolean(true), callee.Factory.CreateOperation("requires")),
                    ];
                }
                return true;
            },
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(lowering.IsExact, Is.False);
    }

    [TestCase("readonly bool flag;", true)]
    [TestCase("bool flag;", false)]
    [TestCase("bool flag => System.Environment.UserInteractive;", false)]
    public async Task OnlyStableReceiverInputsCanPrecedeStaticSelection(string member, bool admitted)
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(
            ExtraTypes + "public class Holder { " + member + " public int Target() => flag ? Selector.Get() : Selector.Choose(flag); }",
            cancellationToken: token
        );
        var compilation = CSharpCompilation.Create(
            "StableInput", [tree], TestMetadataReferences.Platform, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);
        var model = compilation.GetSemanticModel(tree);
        var syntax = (await tree.GetRootAsync(token)).DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Single(static method => method.Identifier.ValueText == "Target");
        var context = new TotalLoweringContext(new IrFactory(), model.GetDeclaredSymbol(syntax)!) { AdmitsUnknownInitializerCalls = true };
        var lowering = RoslynProgramLowering.LowerCandidate(
            ControlFlowGraph.Create(syntax, model, token)!, context, static _ => true, null, token, opaqueCalls: true
        );
        Assert.That(lowering.IsExact, Is.EqualTo(admitted), lowering.Classification.Abstention.ToString());
        Assert.That(lowering.SourceInitializationEffectsComplete, Is.EqualTo(!admitted));
    }

    [TestCase("int Target(object arg) { if (arg == null) throw new System.ArgumentNullException(nameof(arg)); return Cache<int>.Value; }")]
    [TestCase("int Target(object arg) { if (arg is null) throw new System.ArgumentNullException(nameof(arg)); return Cache<int>.Computed; }")]
    [TestCase("int Target(object arg) => arg is not null ? Cache<int>.Value : 0;")]
    [TestCase("int Target(bool flag) => flag ? Cache<int>.Value : Cache<int>.Repeated;")]
    [TestCase("int Target(bool flag) => flag ? Cache<int>.Computed : 0;")]
    [TestCase("int Target(bool flag, object arg) { if (flag && arg != null) return Consume.Id(Cache<int>.Value); return 0; }")]
    [TestCase("int Target(string text) { if (text.Length == 0) throw new System.ArgumentException(); if (text.Length == 1) return text[0] switch { 'a' => Cache<int>.Value, 'b' => Cache<int>.Repeated, _ => 0 }; return 0; }")]
    [TestCase("int Target(string text) { switch (text[0]) { case 'a': return Cache<int>.Computed; default: return 0; } }")]
    [TestCase("int Target(string text) => text.Length != 1 ? 0 : Cache<int>.Value;")]
    [TestCase("int Target(string text, int index) => text[index] == 'a' ? Cache<int>.Value : 0;")]
    public void EntryGuardsKeepImplicitInitializerEffectsOnThePropertyPath(string member)
    {
        using var subject = TypedProgramSubject.Create(member, ExtraTypes, admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.HasUncheckedStaticInitializer, Is.True);
        Assert.That(lowered.SourceInitializationEffectsComplete, Is.False);
        var blocks = lowered.Program.Blocks;
        var calls = blocks.SelectMany(block => block.Instructions).OfType<IrCallInstruction>().ToArray();
        Assert.That(calls, Is.Not.Empty);
        Assert.That(calls.All(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.All), Is.True);
        Assert.That(blocks.SelectMany(block => block.Instructions).OfType<IrThrowInstruction>()
            .Any(thrown => thrown.ExceptionKind == IrExceptionKind.Unknown), Is.True);
    }

    [Test]
    public void CharacterSelectionPreservesTheIndexChecksAndTheSelectedInitializer()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(string text) { switch (text[0]) { case 'a': return Cache<int>.Value; default: return 0; } }",
            ExtraTypes, admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var instructions = lowered.Program.Blocks.SelectMany(block => block.Instructions).ToArray();
        var exceptions = instructions.OfType<IrThrowInstruction>().Select(thrown => thrown.ExceptionKind).ToArray();
        var calls = instructions.OfType<IrCallInstruction>()
            .Where(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.All)
            .ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exceptions, Does.Contain(IrExceptionKind.NullReference));
            Assert.That(exceptions, Does.Contain(IrExceptionKind.IndexOutOfRange));
            Assert.That(exceptions, Does.Contain(IrExceptionKind.Unknown));
            Assert.That(calls, Has.Length.EqualTo(1));
            Assert.That(calls.All(call => subject.Factory.GetOperationInfo(call.Operation).SourceSpan is { } span &&
                subject.Source.Substring(span.Start, span.Length) == "Cache<int>.Value"), Is.True);
        }
    }

    [TestCase("int Target(object arg) { Guard.Check(arg); return Cache<int>.Value; }")]
    [TestCase("int Target(object arg) { System.ArgumentNullException.ThrowIfNull(arg); return Cache<int>.Computed; }")]
    public void NullGuardsBeforeStaticReadsLeaveTheSuccessfulPathObservationFree(string member)
    {
        const string guard = """
            public static class Guard
            {
                public static T Check<T>(T argument) where T : class
                {
                    if (argument is null) throw new System.ArgumentNullException(nameof(argument));
                    return argument;
                }
            }
            """;
        using var subject = TypedProgramSubject.Create(member, ExtraTypes + guard, admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.HasUncheckedStaticInitializer, Is.True);
        Assert.That(lowered.SourceInitializationEffectsComplete, Is.False);
    }

    [TestCase("if (arg is null) throw new System.ArgumentNullException(nameof(arg)); return arg;", true)]
    [TestCase("if (arg is null) throw new System.ArgumentNullException(nameof(arg)); System.Console.WriteLine(); return arg;", false)]
    [TestCase("if (arg is null) throw new System.ArgumentNullException(nameof(arg)); return arg;", false, true)]
    public async Task ExplicitImplementationChecksTheActualNullGuardBody(string body, bool admitted, bool synchronized = false)
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var source = ExtraTypes + $$"""
            public interface IReader { int Read(object arg); }
            public sealed class Reader : IReader
            {
                {{(synchronized ? "[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.Synchronized)]" : "")}}
                private static T Check<T>(T arg, string name) where T : class { {{body}} }
                int IReader.Read(object arg) { Check(arg, nameof(arg)); return Cache<int>.Value; }
            }
            """;
        var tree = CSharpSyntaxTree.ParseText(source, cancellationToken: token);
        var compilation = CSharpCompilation.Create(
            "Reader", [tree], TestMetadataReferences.Platform, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);
        var model = compilation.GetSemanticModel(tree);
        var syntax = (await tree.GetRootAsync(token)).DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Single(static method => method.ExplicitInterfaceSpecifier != null);
        var context = new TotalLoweringContext(new IrFactory(), model.GetDeclaredSymbol(syntax)!) { AdmitsUnknownInitializerCalls = true };
        var lowered = RoslynProgramLowering.LowerCandidate(
            ControlFlowGraph.Create(syntax, model, token)!, context, static _ => true, null, token, opaqueCalls: true
        );
        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        Assert.That(lowered.HasUncheckedStaticInitializer, Is.EqualTo(admitted));
        Assert.That(lowered.SourceInitializationEffectsComplete, Is.EqualTo(!admitted));
    }

    [TestCase("Result Target(int n) => new Result(new Pair(new Part(n), new Part(n)), Cache<int>.Value);", true)]
    [TestCase("Result Target(int n) { var pair = new Pair(new Part(n), new Part(n)); return new Result(pair, Cache<int>.Value); }", true)]
    [TestCase("Result Target(Part part) => new Result(new Pair(part, new Part(part.Value)), Cache<int>.Value);", true)]
    [TestCase("Result Target(int n) => new Result(new Pair(new Part(n), new Computed(n).Part), Cache<int>.Value);", false)]
    [TestCase("Result Target(int n) => new Result(new Pair(new Part(n), new Part(n, true)), Cache<int>.Value);", false)]
    [TestCase("Result Target(int n) => new Result(new Pair(new Part(n), new Part(n, 1)), Cache<int>.Value);", true, true)]
    [TestCase("Result Target(int n) => new Result(new Pair(new Part(n), new Part(n, 1, 2)), Cache<int>.Value);", false)]
    [TestCase("Result Target(int n) { try { return new Result(new Pair(new Part(n), new Part(n)), Cache<int>.Value); } catch { return default; } }", false)]
    public void ReadonlyValueConstructionsBeforeAnInitializedPropertyArgument(string member, bool admitted, bool expectOpaqueHelper = false)
    {
        const string types = """
            public readonly struct Part
            {
                private const int Marker = 1;
                private readonly int value;
                public int Value => value;
                public Part(int value) { this.value = value; }
                public Part(int value, bool observe) { System.Console.WriteLine(value); this.value = value; }
                public Part(int value, int extra) { this.value = FromValues(value, extra); }
                public Part(int value, int a, int b) { this.value = FromValues(value, a) + FromValues(value, b); }
                private static int FromValues(int a, int b) => a + b;
            }
            public readonly struct Computed
            {
                public Part Part { get; }
                public Computed(int n) { Part = new Part(n); }
            }
            public readonly struct Pair
            {
                private readonly Part first;
                private readonly Part second;
                public Pair(Part first, Part second) { this.first = first; this.second = second; }
            }
            public readonly struct Result
            {
                private readonly Pair pair;
                private readonly int count;
                public Result(Pair pair, int count) { this.pair = pair; this.count = count; }
            }
            """;
        using var subject = TypedProgramSubject.Create(member, ExtraTypes + types, admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (admitted)
        {
            Assert.That(lowered.HasUncheckedStaticInitializer, Is.True);
            Assert.That(lowered.SourceInitializationEffectsComplete, Is.False);
            var calls = lowered.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrCallInstruction>()
                .Where(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.All)
                .ToArray();
            Assert.That(calls.Any(call => subject.Factory.GetOperationInfo(call.Operation).SourceSpan is { } span &&
                subject.Source.Substring(span.Start, span.Length) == "Cache<int>.Value"), Is.True);
            Assert.That(calls.Any(call => subject.Factory.GetOperationInfo(call.Operation).SourceSpan is { } span &&
                subject.Source.Substring(span.Start, span.Length) == "FromValues(value, extra)"), Is.EqualTo(expectOpaqueHelper));
        }
    }

    [TestCase("int Target() { System.Console.WriteLine(); return BeforeFieldInit.Value; }")]
    [TestCase("int Target() => System.Environment.ProcessorCount + BeforeFieldInit.Value;")]
    [TestCase("int Target(int[] a) { int n = a[0]; return n + BeforeFieldInit.Value; }")]
    [TestCase("int Target(BoxArg box) => box.Number + BeforeFieldInit.Value;")]
    [TestCase("int Target(int n) { System.Console.WriteLine(n); return Cache<int>.Direct + Cache<int>.Direct; }")]
    [TestCase("int Target(int[] a) { int first = a[0]; int second = a[0]; return first + second + BeforeFieldInit.Value; }", 2)]
    [TestCase("int Target() { System.Console.WriteLine(); return System.Environment.ProcessorCount + BeforeFieldInit.Value; }", 2)]
    [TestCase("int Target(int[] a) => a[0] + StructCache<int>.Value;")]
    [TestCase("int Target() { System.Console.WriteLine(); return StructCache<int>.Mutable; }")]
    [TestCase("int Target(int[] a) { int n = a[0]; return n + StructCache<int>.Seed; }")]
    [TestCase("int Target(int[] a) { int first = a[0]; int second = a[1]; return first + second + StructCache<int>.Value; }", 2)]
    [TestCase("int Target() => System.Environment.ProcessorCount + StructCache<int>.Seed + StructCache<int>.Mutable;")]
    [TestCase("int Target(BeforeInitStaticStruct s, int[] a) => a[0] + s.ReadSeed();")]
    [TestCase("int Target(BeforeInitStaticStruct s, int[] a) { int n = a[0]; int m = a[1]; return n + m + s.ReadSeed(); }", 2)]
    [TestCase("int Target(int n) => Consume.Combine(n, Cache<int>.Value, Cache<bool>.Value);")]
    [TestCase("int Target(int n) => Consume.Combine(n, Cache<int>.Computed, Cache<bool>.Value);")]
    public void AReadAfterAnObservationCanInitializeBeforeOrAfterIt(string members, int observations = 1)
    {
        using var subject = TypedProgramSubject.Create(members, ExtraTypes, admitsUnknownCalls: true);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var calls = instructions.OfType<IrCallInstruction>()
            .Where(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.All)
            .Where(call => subject.Factory.GetOperationInfo(call.Operation).SourceSpan is { } span &&
                subject.Source.Substring(span.Start, span.Length) is "BeforeFieldInit.Value" or "Cache<int>.Direct"
                    or "StructCache<int>.Value" or "StructCache<int>.Seed" or "StructCache<int>.Mutable" or "s.ReadSeed()" or "Cache<bool>.Value")
            .ToArray();
        var reads = instructions.OfType<IrHavocInstruction>()
            .Where(read => IrOperationSites.ReadsStaticField(subject.Factory, read.Operation)).ToArray();
        var guards = instructions.OfType<IrBranchInstruction>()
            .Where(branch => calls.Any(call => lowering.Program.Blocks[branch.WhenTrue.Value].Instructions.Contains(call)))
            .OrderBy(static branch => branch.Id.Value).ToArray();
        Assert.That(guards, Has.Length.EqualTo(observations + 1));
        Assert.That(guards[^1].Condition, Is.InstanceOf<IrUnaryTerm>());
        var pending = (IrUnaryTerm)guards[^1].Condition;
        Assert.That(pending.Operator, Is.EqualTo(IrUnaryOperator.Not));
        var ready = ((IrVariableTerm)pending.Operand).Variable;
        var updates = instructions.OfType<IrAssignInstruction>().Where(write => write.Target == ready).ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(lowering.SourceInitializationEffectsComplete, Is.False);
            Assert.That(lowering.HasUncheckedStaticInitializer, Is.True);
            Assert.That(calls, Has.Length.EqualTo(observations + 1));
            Assert.That(updates, Has.Length.EqualTo(observations + 1));
            Assert.That(updates[0].Value, Is.EqualTo(subject.Factory.Boolean(false)));
            Assert.That(updates.Skip(1).All(write => write.Value == subject.Factory.Boolean(true)), Is.True);
            Assert.That(guards.Take(observations).All(branch =>
                branch.Condition is IrBinaryTerm { Operator: IrBinaryOperator.AndAlso } choice && choice.Left == pending), Is.True);
            Assert.That(reads, Is.Not.Empty);
            Assert.That(instructions.OfType<IrThrowInstruction>().Count(static thrown => thrown.ExceptionKind == IrExceptionKind.Unknown),
                Is.GreaterThanOrEqualTo(2));
        }
    }

    // An indexer access evaluates its receiver and arguments before invoking
    // the getter, so an argument that is itself a single observation (as in
    // the invocation arm) makes the whole access a single observation that a
    // later beforefieldinit read is planned after. A user-defined conversion
    // around the argument, or a non-entry receiver, stays refused.
    [TestCase("int Target(IndexerBox box, int[] a) => box[a[0]] + BeforeFieldInit.Value;", true)]
    [TestCase("int Target(IndexerBox box, int[] a) => box[(long)a[0]] + BeforeFieldInit.Value;", true)]
    [TestCase("int Target(IndexerBox box, Holder h) => box[h.Stored] + BeforeFieldInit.Value;", true)]
    [TestCase("int Target(IndexerBox box, int n) => box[n] + BeforeFieldInit.Value;", true)]
    [TestCase("int Target(int[] a) => new IndexerBox()[a[0]] + BeforeFieldInit.Value;", false)]
    [TestCase("int Target(IndexerBox box, Wrap[] a) => box[(int)a[0]] + BeforeFieldInit.Value;", false)]
    public void InstancePropertyObservationArgumentsMayBeObservations(string member, bool admitted)
    {
        const string types = """
            public sealed class IndexerBox
            {
                public int Number;
                public int this[int i] { get { System.Console.WriteLine(i); return Number + i; } }
                public int this[long i] { get { System.Console.WriteLine(i); return Number + (int)i; } }
            }
            public sealed class Holder
            {
                public readonly int Stored;
                public Holder(int v) { Stored = v; }
            }
            public readonly struct Wrap
            {
                private readonly int value;
                public Wrap(int v) { value = v; }
                public static implicit operator int(Wrap w) => w.value;
            }
            """;
        using var subject = TypedProgramSubject.Create(member, ExtraTypes + types, admitsUnknownCalls: true);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.EqualTo(admitted), lowering.Classification.Abstention.ToString());
    }

    [TestCase(true)]
    [TestCase(false)]
    public void NativeInitializationCanChangeTheValueObservedBeforeTheFieldRead(bool initializeEarly)
    {
        const string types = """
            public static class State
            {
                public static readonly int[] Values;
                public static int Count;
                static State() { Values = new[] { 1 }; }
            }
            public static class Effect
            {
                public static readonly int Seed = Initialize();
                private static int Initialize()
                {
                    State.Count++;
                    State.Values[0] = 5;
                    return 4;
                }
            }
            """;
        using var subject = TypedProgramSubject.Create(
            """
            int Target(bool early)
            {
                if (early) System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(Effect).TypeHandle);
                int result = Probe(State.Values);
                return State.Count == 1 && State.Values[0] == 5 ? result : -1;
            }
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            private static int Probe(int[] values)
            {
                int before = values[0];
                return before + Effect.Seed;
            }
            """, types);
        var native = subject.Invoke([initializeEarly]);
        if (initializeEarly)
        { Assert.That(native, Is.EqualTo(9)); }
        else
        {
            // The runtime may still eagerly initialize a beforefieldinit type.
            Assert.That(native, Is.AnyOf(5, 9));
        }

        var tree = subject.Compilation.SyntaxTrees.Single();
        var model = subject.Compilation.GetSemanticModel(tree);
        var probe = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Single(static method => method.Identifier.ValueText == "Probe");
        var context = new TotalLoweringContext(new IrFactory(), model.GetDeclaredSymbol(probe)!) { AdmitsUnknownInitializerCalls = true };
        var lowering = RoslynProgramLowering.LowerCandidate(
            ControlFlowGraph.Create(probe, model)!, context, static _ => true, null,
            TestContext.CurrentContext.CancellationToken, opaqueCalls: true
        );
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(lowering.SourceInitializationEffectsComplete, Is.False);
        Assert.That(lowering.HasUncheckedStaticInitializer, Is.True);
    }

    [Test]
    public void UnknownInitializerTimingIsNotAConcreteExecution()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target() { System.Console.WriteLine(); return BeforeFieldInit.Value; }", ExtraTypes, admitsUnknownCalls: true);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(subject.Execute(lowering, []).Status, Is.EqualTo(IrProgramExecutionStatus.Unsupported));
    }

    [TestCase("int Target(bool flag) => flag ? Cache<int>.Value : 0;", false)]
    [TestCase("int Target(bool flag) => flag ? Cache<int>.Computed : 0;", false)]
    [TestCase("int Target(bool flag) { if (flag) System.Console.WriteLine(); return Cache<int>.Value; }", true, true, false)]
    [TestCase("int Target(bool flag) { if (flag) return Cache<int>.Value; System.Console.WriteLine(); return Cache<int>.Repeated; }", true, true, false)]
    [TestCase("int Target(bool flag) { if (flag) return Selector.Property; return Selector.Get(); }", true, false, false)]
    [TestCase("int Target(bool flag) { if (flag) _ = Selector.Property; return Selector.Get(); }", true, false, false)]
    [TestCase("int Target() => System.Environment.UserInteractive ? Cache<int>.Value : 0;", true, true, false)]
    [TestCase("int Target(string text) => text[System.Environment.TickCount] switch { 'a' => Cache<int>.Value, _ => 0 };", true)]
    [TestCase("int Target(string[] text) => text[0].Length == 1 ? Cache<int>.Value : 0;", true)]
    [TestCase("int Target(char[] text) => text[0] switch { 'a' => Cache<int>.Value, _ => 0 };", true)]
    [TestCase("int Target(string text) { if (text.Length == 1) _ = Cache<int>.Value; return Cache<int>.Repeated; }", true, false, false)]
    [TestCase("int Target(string text) { try { return text[0] == 'a' ? Cache<int>.Value : 0; } catch { return 0; } }", true)]
    [TestCase("int Target(bool flag) { try { return flag ? Cache<int>.Value : 0; } catch { return 0; } }", true)]
    [TestCase("int Target(bool flag) { while (flag) { flag = Cache<int>.Value == 0; } return 1; }", true)]
    [TestCase("int Target() { System.Console.WriteLine(); return BeforeFieldInit.Value; }", false)]
    [TestCase("int Target() { int n = Selector.Get(); return n + Selector.Last; }", true, false, false)]
    [TestCase("int Target() { int n = Consume.Id(Selector.Get()); return n + Selector.Last; }", true, false, false)]
    [TestCase("int Target() { return BeforeFieldInit.Value; }", false)]
    [TestCase("int Target() => System.Math.Max(System.Environment.TickCount, Selector.Get());", true)]
    [TestCase("void Target() { System.Console.WriteLine(); System.Console.WriteLine(Selector.Get()); }", true, true, false)]
    [TestCase("int Target(bool flag) => Selector.Choose(flag);", false)]
    [TestCase("bool flag; public static int Target() => Selector.Choose(flag);", true)]
    [TestCase("int Target() => Selector.Choose(System.Environment.UserInteractive);", true)]
    [TestCase("int Target(bool flag) => flag ? Selector.Get() : 0;", true)]
    [TestCase("int Target() => Cache<int>.Value + Cache<bool>.Repeated;", true, false, false)]
    [TestCase("int Target() => Consume.Combine(0, Consume.Observed, Cache<bool>.Value);", true)]
    [TestCase("int Target() => Consume.Combine(0, Cache<int>.Value, Cache<bool>.Computed);", true, true, false)]
    [TestCase("int Target() => Consume.Combine(0, Cache<int>.Value, Cache<bool>.Attributed);", true, false, false)]
    [TestCase("int Target() => Consume.Combine(System.Environment.TickCount, Cache<int>.Value, Cache<bool>.Value);", true)]
    [TestCase("int Target() { try { return Consume.Combine(0, Cache<int>.Value, Cache<bool>.Value); } catch { return 0; } }", true)]
    [TestCase("int Target() => Cache<int>.Value + Cache<int>.Attributed;", true, false, false)]
    [TestCase("int Target() { System.Console.WriteLine(); return Cache<int>.Computed; }", true, true, false)]
    [TestCase("int Target() { System.Console.WriteLine(); return Cache<int>.Attributed; }", true)]
    [TestCase("int Target() { try { return Cache<int>.Computed; } catch { return -1; } }", true)]
    [TestCase("int Target(bool flag) { System.Console.WriteLine(); return flag ? StructCache<int>.Value : 0; }", true, true, false)]
    [TestCase("int Target() { try { System.Console.WriteLine(); return StructCache<int>.Value; } catch { return 0; } }", true)]
    [TestCase("int Target() { System.Console.WriteLine(); return StructCache<int>.Computed; }", true, true, false)]
    [TestCase("int Target() { System.Console.WriteLine(); return StructCache<int>.Attributed; }", true)]
    [TestCase("int Target() { System.Console.WriteLine(); return StructCache<int>.Value + StructCache<string>.Value; }", true, false, false)]
    [TestCase("int Target() { System.Console.WriteLine(); return StructCache<int>.Mutable++; }", true)]
    [TestCase("int Target() { System.Console.WriteLine(); return BeforeInitStaticStruct.Seed; }", true)]
    [TestCase("int Target() { try { return BeforeInitStaticStruct.Seed; } catch { return -1; } }", true)]
    [TestCase("void Target() { Cache<int>.Direct = System.Environment.ProcessorCount; }", true)]
    [TestCase("void Target() { Cache<int>.Custom = System.Environment.ProcessorCount; }", true)]
    [TestCase("BoxArg Target() => new BoxArg { Number = BeforeFieldInit.Value };", true)]
    [TestCase("int Target() => System.Environment.TickCount + Cache<int>.Value;", true, true, false)]
    [TestCase("int Target() { return ExplicitInit.Value; }", false)]
    [TestCase("int Target() { try { return BeforeFieldInit.Value; } catch { return -1; } }", true)]
    public void BeforeFieldInitAndDisallowedUnknownInitializerCrossTypeReadsStayRefused(string members, bool admitUnknownInitializers, bool admitted = false, bool effectsComplete = true)
    {
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members, ExtraTypes);
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target)
        {
            AdmitsUnknownInitializerCalls = admitUnknownInitializers,
        };
        var lowering = RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(lowering.IsExact, Is.EqualTo(admitted), lowering.Classification.Abstention.ToString());
        Assert.That(lowering.SourceInitializationEffectsComplete, Is.EqualTo(effectsComplete));
    }

    [TestCase("public string Text { get; } = null!;", "Text", true)]
    [TestCase("public string Text { get; } = null!;", "other.Text", true)]
    [TestCase("public string Text { get; set; } = null!;", "Text", false)]
    [TestCase("public virtual string Text { get; } = null!;", "Text", false)]
    [TestCase("public string Text => throw new System.Exception();", "Text", false)]
    public void StaticCallAfterAnInstancePropertyArgumentRequiresStableReceiverStorage(
        string declaration, string argument, bool admitted)
    {
        var source = ExtraTypes + $$"""
            public class Reader
            {
                {{declaration}}
                private static int ConsumeText(string text, int value) => value;
                public int Target(Reader other) => ConsumeText({{argument}}, Selector.Get());
            }
            """;
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(source, cancellationToken: token);
        var compilation = CSharpCompilation.Create(
            "Reader", [tree], TestMetadataReferences.Platform, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        CompilationAssert.NoErrors(compilation);
        var model = compilation.GetSemanticModel(tree);
        var syntax = tree.GetRoot(token).DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Single(static method => method.Identifier.ValueText == "Target");
        var context = new TotalLoweringContext(new IrFactory(), model.GetDeclaredSymbol(syntax)!) { AdmitsUnknownInitializerCalls = true };
        context.ModelReceiver();
        var lowering = RoslynProgramLowering.LowerCandidate(
            ControlFlowGraph.Create(syntax, model, token)!, context, static _ => true, null, token, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.EqualTo(admitted), lowering.Classification.Abstention.ToString());
        if (!admitted)
        { return; }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(lowering.SourceInitializationEffectsComplete, Is.False);
            Assert.That(lowering.HasUncheckedStaticInitializer, Is.True);
            var calls = lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>();
            Assert.That(calls.Any(call => IrOpaqueCallSite.Effects(context.Factory, call.Operation) == IrOpaqueCallEffects.All), Is.True);
        }
    }

    [TestCase("Sink sink;", true, true)]
    [TestCase("readonly Sink sink;", true, false)]
    [TestCase("volatile Sink sink;", false, false)]
    [TestCase("Sink sink => new Sink();", false, false)]
    [TestCase("static Sink sink;", false, false)]
    public async Task ASelectorArgumentCannotAssumeAReceiverReadAfterInitialization(string receiver, bool admitted, bool approximate)
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var source = ExtraTypes + "public sealed class Sink { public int Accept(int value) => value; } "
            + "public class Holder { " + receiver + " public int Target() => sink.Accept(Selector.Get()); }";
        var tree = CSharpSyntaxTree.ParseText(source, path: "Holder.cs", cancellationToken: token);
        var compilation = CSharpCompilation.Create(
            "Receiver", [tree], TestMetadataReferences.Platform, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);
        var model = compilation.GetSemanticModel(tree);
        var syntax = (await tree.GetRootAsync(token)).DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Single(static method => method.Identifier.ValueText == "Target");
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, model.GetDeclaredSymbol(syntax)!) { AdmitsUnknownInitializerCalls = true };
        context.ModelReceiver();
        var lowering = RoslynProgramLowering.LowerCandidate(
            ControlFlowGraph.Create(syntax, model, token)!, context, static _ => true, null, token, opaqueCalls: true
        );
        Assert.That(lowering.IsExact, Is.EqualTo(admitted), lowering.Classification.Abstention.ToString());
        if (!admitted)
        { return; }
        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var call = instructions.OfType<IrCallInstruction>().Single();
        Assert.That(IrOpaqueCallSite.Effects(factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        var start = source.IndexOf("sink.Accept", StringComparison.Ordinal);
        Assert.That(instructions.OfType<IrHavocInstruction>().Any(read =>
            factory.GetOperationInfo(read.Operation).SourceSpan is { Length: 4 } span && span.Start == start), Is.EqualTo(approximate));
        Assert.That(lowering.SourceInitializationEffectsComplete, Is.False);
        Assert.That(lowering.HasUncheckedStaticInitializer, Is.True);
    }
}
