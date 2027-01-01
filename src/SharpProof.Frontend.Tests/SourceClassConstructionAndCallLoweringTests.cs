using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class SourceClassConstructionAndCallLoweringTests
{
    private const string SharedTypes = """
        public sealed class Box
        {
            public int Value;
            public int Tag { get; set; }
            public int InitTag { get; init; }
            public int Computed => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);
            public ref int RefValue => ref Value;
            public ref readonly int ReadOnlyRefValue => ref Value;
            public ref int GetRef() => ref Value;
            public ref readonly int GetReadOnlyRef() => ref Value;
            public Box() { }
            public Box(string[] names) { }
            public Box(ref int x) { x = System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this); }
        }

        public class VirtualRefHost
        {
            private int _slot;
            public virtual ref int RefSlot => ref _slot;
            public virtual ref readonly int ReadOnlyRefSlot => ref _slot;
            public virtual ref int GetRefSlot() => ref _slot;
        }

        public class ExplicitInitRefCtor
        {
            static ExplicitInitRefCtor() { System.Console.WriteLine(); }
            public ExplicitInitRefCtor(ref int x) { x++; }
            public ExplicitInitRefCtor(out int x, bool init) { x = init ? 1 : 0; }
        }

        public class LeadingBeforeInitRefCtor
        {
            public static readonly int Seed = System.Environment.ProcessorCount;
            public LeadingBeforeInitRefCtor(ref int x) { x = Seed; }
        }

        public sealed class ImmutableOptions
        {
            public static readonly ImmutableOptions Default = new(1);
            public int Limit { get; }
            private ImmutableOptions(int limit) { Limit = limit; }
            public ImmutableOptions WithLimit(int limit) => limit == Limit ? this : new ImmutableOptions(limit);
        }

        public class BaseWithVirtual
        {
            public virtual int Root { get; set; }
            public BaseWithVirtual() { Root = 0; }
        }

        public class GenericBaseWithInit<T>
        {
            private readonly System.Collections.Generic.List<T> _items = new();
            public GenericBaseWithInit(T seed) { _items.Add(seed); }
        }

        public class ImplicitMidOverMetadata : System.EventArgs { }
        """;

    [TestCase("int Target(Box b) { var x = b.GetRef(); return x; }", true)]
    [TestCase("int Target(Box b) { var x = b.GetReadOnlyRef(); return x; }", true)]
    [TestCase("int Target(Box b) => b.GetReadOnlyRef() + 1;", true)]
    [TestCase("int Target(Box b) { var snapshot = new[] { b.GetReadOnlyRef() }; return snapshot.Length; }", true)]
    [TestCase("int Target(Box b) { int total = 0; total += b.GetReadOnlyRef(); return total; }", true)]
    [TestCase("int Target(Box b) => b.RefValue + b.ReadOnlyRefValue;", true)]
    [TestCase("int Target(VirtualRefHost h) => h.RefSlot + h.ReadOnlyRefSlot + h.GetRefSlot();", true)]
    [TestCase("int Target(Box b) => b.GetReadOnlyRef();", true)]
    [TestCase("void Target(Box b) { b.RefValue = 1; }", false)]
    [TestCase("void Target(Box b) { b.GetRef() = 1; }", false)]
    [TestCase("void Target(Box b) { b.GetRef(); }", false)]
    [TestCase("ref int Target(Box b) => ref b.GetRef();", false)]
    [TestCase("ref readonly int Target(Box b) => ref b.GetReadOnlyRef();", false)]
    [TestCase("Box Target(string a, string b) => new Box(new[] { a, b });", true)]
    [TestCase("Box Target(int x) => new Box(ref x);", true)]
    [TestCase("ExplicitInitRefCtor Target(int x) => new ExplicitInitRefCtor(ref x);", true)]
    [TestCase("ExplicitInitRefCtor Target() => new ExplicitInitRefCtor(out var x, true);", true)]
    [TestCase("LeadingBeforeInitRefCtor Target(int x) => new LeadingBeforeInitRefCtor(ref x);", true)]
    [TestCase("LeadingBeforeInitRefCtor Target(int x) { System.Console.WriteLine(); return new LeadingBeforeInitRefCtor(ref x); }", false)]
    [TestCase("ImmutableOptions Target(ImmutableOptions o, int n) => o.WithLimit(n);", true)]
    public void SourceClassMethodsPropertiesAndConstructionsLowerSoundly(string member, bool expected)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, SharedTypes, languageVersion: LanguageVersion.CSharp13);
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target)
        {
            AdmitsUnknownInitializerCalls = true,
            AdmitsReferenceParameters = true,
        };
        var result = RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(result.IsExact, Is.EqualTo(expected), result.Classification.Abstention.ToString());
    }

    private const string HeaderType = """
        public sealed class Header
        {
            public int Size;
            public int Code { get; init; }
            public int Width { set { Size = value; } }
            public Header(int seed) { Size = seed; }
        }
        """;

    [TestCase("Code = 4", 24)]
    [TestCase("Size = 3, Code = 4", 34)]
    [TestCase("Size = 3, Width = 7, Code = 4", 74)]
    [TestCase("Width = 7, Size = 3, Code = 4", 34)]
    public void NestedObjectAssignmentsUseTheirConstructedReceiverInOrder(string assignments, int expected)
    {
        ArgumentNullException.ThrowIfNull(assignments);
        using var subject = TypedProgramSubject.Create(
            "int Target() { var packet = new Packet(); return packet.H.Size * 10 + packet.H.Code; }",
            HeaderType + " public sealed class Packet { public readonly Header H = new Header(2) { " + assignments + " }; }"
        );
        Assert.That(subject.Invoke([]), Is.EqualTo(expected));
        var lowered = subject.LowerSourceCalls();
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var replay = subject.Execute(lowered, []);
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), replay.Unsupported?.Detail);
        Assert.That(replay.ConsumedApproximation, Is.False);
        Assert.That(replay.ReturnValue!.Integer, Is.EqualTo(expected));
    }

    [Test]
    public void ASecondInitializerRestoresTheReceiverBeforeTheSetterMutatesItsChild()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target() => Read(new Packet().Data); static int Read(Pair p) => p.Child.Value;",
            """
            public sealed class Node { public int Value { get; set; } }
            public sealed class Pair
            {
                public Node Child { get; init; }
                public int Replace { set { Child.Value = value; } }
            }
            public sealed class Packet
            {
                public readonly Pair Data = new Pair { Child = new Node { Value = 1 }, Replace = 2 };
            }
            """
        );
        Assert.That(subject.Invoke([]), Is.EqualTo(2));
        var lowered = subject.LowerSourceCalls();
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var replay = subject.Execute(lowered, []);
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), replay.Unsupported?.Detail);
        Assert.That(replay.ConsumedApproximation, Is.False);
        Assert.That(replay.ReturnValue!.Integer, Is.EqualTo(2));
    }

    [Test]
    public void AThrowingNestedObjectAssignmentStopsTheInitializer()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target() => new Packet().H.Size;",
            HeaderType + """
                public sealed class Packet
                {
                    static int Zero() => 0;
                    public readonly Header H = new Header(2) { Code = 10 / Zero(), Width = 7 };
                }
                """
        );
        Assert.That(subject.Invoke([]), Is.TypeOf<DivideByZeroException>());
        var lowered = subject.LowerSourceCalls();
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var replay = subject.Execute(lowered, []);
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Exception));
        Assert.That(replay.Exception!.Kind, Is.EqualTo(IrExceptionKind.DivideByZero));
        Assert.That(replay.ConsumedApproximation, Is.False);
    }

    [Test]
    public void NonLeadingConstructorReadsAReadOnlyListCacheBeforeItsObjectInitializer()
    {
        const string types = """
            public sealed class Extension
            {
                private static readonly System.Collections.ObjectModel.ReadOnlyCollection<Extension> Empty =
                    new(new System.Collections.Generic.List<Extension>());
                public System.Collections.Generic.IReadOnlyList<Extension> Options { get; }
                public int Id { get; set; }
                public Extension(int id)
                {
                    if (id < 0) throw new System.ArgumentOutOfRangeException();
                    Options = Empty;
                    Id = id;
                }
            }
            """;
        using var subject = TypedProgramSubject.Create(
            "int Target(int n) { var id = n + 1; return new Extension(id) { Id = 2 }.Id; }",
            types,
            admitsUnknownCalls: true
        );
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.SourceInitializationEffectsComplete, Is.True);
        Assert.That(lowered.SourceInitializationAllocates, Is.True);
        Assert.That(lowered.HasUncheckedStaticInitializer, Is.False);
    }

    [TestCase("public sealed class GenericThis<T> { private readonly System.Collections.Generic.List<T> _items = new(); public GenericThis() : this(default!) { } public GenericThis(T value) { _items.Add(value); } }")]
    [TestCase("public sealed class DerivedFromVirtual : BaseWithVirtual { public DerivedFromVirtual() : base() { } }")]
    [TestCase("public sealed class DerivedFromGenericInit : GenericBaseWithInit<string> { public DerivedFromGenericInit() : base(\"a\") { } }")]
    [TestCase("public sealed class DerivedOverImplicitMid : ImplicitMidOverMetadata { public DerivedOverImplicitMid() : base() { } }")]
    [TestCase("public class BeforeInitBase { public static readonly int Seed = System.Environment.ProcessorCount; public int Id { get; } protected BeforeInitBase(int id) { Id = id; } } public sealed class Child : BeforeInitBase { public Child(int id) : base(id) { } }")]
    public void ChainedClassConstructorsLowerExactly(string declaration)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(SharedTypes + "\n" + declaration, new CSharpParseOptions(LanguageVersion.CSharp13), cancellationToken: token);
        var compilation = CSharpCompilation.Create(
            "ChainedCtorTests",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)
        );
        Assert.That(compilation.GetDiagnostics(token).Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);

        var model = compilation.GetSemanticModel(tree);
        var constructorSyntax = tree.GetRoot(token).DescendantNodes().OfType<ConstructorDeclarationSyntax>().Last();
        var constructor = (IMethodSymbol)model.GetDeclaredSymbol(constructorSyntax, token)!;
        var graph = SourceBodyGraphs.CreateGraph(constructorSyntax, constructor, model, token);
        Assert.That(graph, Is.Not.Null);

        var context = new TotalLoweringContext(new IrFactory(), constructor) { AdmitsUnknownInitializerCalls = true };
        context.ModelReceiver();
        var result = RoslynProgramLowering.LowerCandidate(graph!, context, static _ => true, null, token, opaqueCalls: true);

        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
    }

    [Test]
    public void ChainedConstructorWithUncheckedPreconditionStaysRefused()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        const string source = """
            public class BaseWithVirtual
            {
                public virtual int Root { get; set; }
                public BaseWithVirtual(int seed) { Root = seed; }
            }
            public sealed class Derived : BaseWithVirtual
            {
                public Derived(int seed) : base(seed) { }
            }
            """;
        var tree = CSharpSyntaxTree.ParseText(source, cancellationToken: token);
        var compilation = CSharpCompilation.Create(
            "ChainedCtorPreconditionTests",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var model = compilation.GetSemanticModel(tree);
        var constructorSyntax = tree.GetRoot(token).DescendantNodes().OfType<ConstructorDeclarationSyntax>().Last();
        var constructor = (IMethodSymbol)model.GetDeclaredSymbol(constructorSyntax, token)!;
        var graph = SourceBodyGraphs.CreateGraph(constructorSyntax, constructor, model, token)!;
        var context = new TotalLoweringContext(new IrFactory(), constructor) { AdmitsUnknownInitializerCalls = true };
        context.ModelReceiver();

        var result = RoslynProgramLowering.LowerCandidate(
            graph,
            context,
            static callee =>
            {
                if (callee.Target.ContainingType.Name == "BaseWithVirtual")
                {
                    callee.SourceCallPreconditions =
                    [
                        new(callee.Factory.Boolean(true), callee.Factory.Boolean(true), callee.Factory.CreateOperation("requires")),
                    ];
                }
                return true;
            },
            null,
            token,
            opaqueCalls: true
        );

        Assert.That(result.IsExact, Is.False);
    }

    [TestCase("day.Calendar.Days(day.Year)", true)]
    [TestCase("day.Calendar.Days(day.Year)", false, true)]
    [TestCase("day.Calendar.Guarded(day.Year)", false)]
    [TestCase("Calendar.Read(day.Year)", true)]
    [TestCase("Calendar.Read(day.Year)", false, true)]
    [TestCase("Calendar.Current", true)]
    [TestCase("Calendar.Current", false, true)]
    [TestCase("day.Calendar.DayCount", true)]
    [TestCase("day.Calendar.DayCount", false, true)]
    [TestCase("day.Calendar.Days(day.Year)", false, false, false)]
    public void LambdaConstructorArgumentsCanUseExplicitlyInitializedReceivers(
        string expression,
        bool admitted,
        bool implicitInitializer = false,
        bool opaqueCalls = true)
    {
        ArgumentNullException.ThrowIfNull(expression);
        var token = TestContext.CurrentContext.CancellationToken;
        var initializer = implicitInitializer
            ? "private static readonly int Start = System.Console.Read();"
            : "private static readonly int Start; static Calendar() { Start = System.Console.Read(); }";
        var source = $$"""
            public sealed class Calendar
            {
                {{initializer}}
                public static Calendar Find(int year) => new Calendar();
                public static int Read(int year) => Start + year;
                public static int Current => Start;
                public int DayCount => Start;
                public int Days(int year) => Start + year;
                public int Guarded(int year) => Start + year;
            }
            public readonly struct Day
            {
                public int Year { get; }
                public Calendar Calendar => Calendar.Find(Year);
                public Day(int year, int days, Calendar calendar) { Year = year; }
            }
            public static class Host
            {
                public static System.Func<Day, Day> Adjust = day => new Day(day.Year, {{expression}}, day.Calendar);
            }
            """;
        var tree = CSharpSyntaxTree.ParseText(source, cancellationToken: token);
        var compilation = CSharpCompilation.Create(
            "CalendarLambda",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);
        var model = compilation.GetSemanticModel(tree);
        var lambda = tree.GetRoot(token).DescendantNodes().OfType<SimpleLambdaExpressionSyntax>().Single();
        var method = (IMethodSymbol)model.GetSymbolInfo(lambda, token).Symbol!;
        var context = new TotalLoweringContext(new IrFactory(), method) { AdmitsAnonymousFunction = true };
        var graph = SourceBodyGraphs.CreateGraph(lambda, method, model, token, standaloneContext: context)!;
        var lowered = RoslynProgramLowering.LowerCandidate(
            graph, context, static callee =>
            {
                if (callee.Target.Name == "Guarded")
                {
                    callee.SourceCallPreconditions =
                    [
                        new(callee.Factory.Boolean(true), callee.Factory.Boolean(true), callee.Factory.CreateOperation("requires")),
                    ];
                }
                return true;
            }, null, token, opaqueCalls: opaqueCalls
        );
        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (admitted)
        {
            Assert.That(lowered.SourceInitializationEffectsComplete, Is.False);
            var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions)
                .OfType<IrCallInstruction>()
                .Single(instruction => context.Factory.GetOperationInfo(instruction.Operation).SourceSpan is { } span &&
                    source.Substring(span.Start, span.Length) == expression);
            Assert.That(IrOpaqueCallSite.Effects(context.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
            Assert.That(IrOpaqueCallSite.IsInductiveRootCall(context.Factory, call.Operation), Is.False);
        }
    }

    [TestCase("Calendar.Ids", "Calendar.ForId(id)", true)]
    [TestCase("Calendar.Ids", "Calendar.ForId(id)", false, true)]
    [TestCase("Calendar.Ids", "Other.ForId(id)", true)]
    [TestCase("Calendar.Ids", "Calendar.Guarded(id)", false)]
    [TestCase("values", "Calendar.ForId(id)", true)]
    public void LambdaForeachKeepsExplicitInitializationOnTheCollectionAndItsCalls(
        string collection, string lookup, bool admitted, bool implicitInitializer = false)
    {
        var initializer = implicitInitializer
            ? "private static readonly int Seed = System.Console.Read();"
            : "private static readonly int Seed; static Calendar() { Seed = System.Console.Read(); }";
        var source = $$"""
            public sealed class Calendar
            {
                {{initializer}}
                public static System.Collections.Generic.IEnumerable<string> Ids => new[] { "one" };
                public static int ForId(string id)
                {
                    if (id == null) throw new System.ArgumentNullException(nameof(id));
                    return Seed;
                }
                public static int Guarded(string id) => Seed;
            }
            public static class Other
            {
                static Other() { System.Console.WriteLine(); }
                public static int ForId(string id) => 1;
            }
            public static class Host
            {
                public static System.Func<System.Collections.Generic.IEnumerable<string>, int> Lookup = values =>
                {
                    foreach (var id in {{collection}})
                    {
                        if (id != null) return {{lookup}};
                    }
                    return 0;
                };
            }
            """;
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(source, cancellationToken: token);
        var compilation = CSharpCompilation.Create("CalendarLoop", [tree], TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        CompilationAssert.NoErrors(compilation);
        var model = compilation.GetSemanticModel(tree);
        var lambda = tree.GetRoot(token).DescendantNodes().OfType<SimpleLambdaExpressionSyntax>().Single();
        var method = (IMethodSymbol)model.GetSymbolInfo(lambda, token).Symbol!;
        var context = new TotalLoweringContext(new IrFactory(), method) { AdmitsAnonymousFunction = true };
        var graph = SourceBodyGraphs.CreateGraph(lambda, method, model, token, standaloneContext: context)!;
        var lowered = RoslynProgramLowering.LowerCandidate(graph, context, static callee =>
        {
            if (callee.Target.Name == "Guarded")
            {
                callee.SourceCallPreconditions =
                [
                    new(callee.Factory.Boolean(true), callee.Factory.Boolean(true), callee.Factory.CreateOperation("requires")),
                ];
            }
            return true;
        }, null, token, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (admitted)
        {
            Assert.That(lowered.SourceInitializationEffectsComplete, Is.False);
            var calls = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>();
            foreach (var expression in new[] { collection, lookup }.Where(value => value != "values"))
            {
                var call = calls.Single(instruction => context.Factory.GetOperationInfo(instruction.Operation).SourceSpan is { } span &&
                    source.Substring(span.Start, span.Length) == expression &&
                    context.Factory.GetString(context.Factory.GetMemberInfo(instruction.Member).Name).Contains(
                        expression.Split('.')[0] + ".", StringComparison.Ordinal));
                Assert.That(IrOpaqueCallSite.Effects(context.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
            }
        }
    }

    [TestCase("{ var n = id.Length; return new Calendar(id); }", true, "explicit")]
    [TestCase("{ var n = id.Length; return new Calendar(id); }", false, "implicit")]
    [TestCase("{ foreach (var item in Calendar.Ids) { if (item != null) return new Calendar(id); } return new Calendar(id); }", true, "explicit")]
    // A by-reference construction argument keeps the opaque-constructor
    // boundary refused (references must be null there), so this stays refused
    // even though the plain construction above is admitted.
    [TestCase("{ var n = id.Length; return new Calendar(ref id); }", false, "explicit")]
    [TestCase("{ var n = id.Length; return new Calendar(id); }", false, "explicit", true)]
    public void LambdaConstructionsKeepExplicitInitializationAtTheConstructionSite(
        string body, bool admitted, string initializerKind, bool guarded = false)
    {
        ArgumentNullException.ThrowIfNull(body);
        var initializer = initializerKind == "implicit"
            ? "private static readonly int Seed = System.Console.Read();"
            : "private static readonly int Seed; static Calendar() { Seed = System.Console.Read(); }";
        var source = $$"""
            public sealed class Calendar
            {
                {{initializer}}
                public static System.Collections.Generic.IEnumerable<string> Ids => new[] { "one" };
                public string Id { get; }
                public Calendar(string id) { Id = id; }
                public Calendar(ref string id) { Id = id; }
                public static int Read(ref string id) => id.Length + Seed;
            }
            public static class Host
            {
                public static System.Func<string, Calendar> Make = id => {{body}};
            }
            """;
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(source, cancellationToken: token);
        var compilation = CSharpCompilation.Create("CalendarLambdaConstruction", [tree], TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        CompilationAssert.NoErrors(compilation);
        var model = compilation.GetSemanticModel(tree);
        var lambda = tree.GetRoot(token).DescendantNodes().OfType<SimpleLambdaExpressionSyntax>().Single();
        var method = (IMethodSymbol)model.GetSymbolInfo(lambda, token).Symbol!;
        var context = new TotalLoweringContext(new IrFactory(), method) { AdmitsAnonymousFunction = true };
        var graph = SourceBodyGraphs.CreateGraph(lambda, method, model, token, standaloneContext: context)!;
        var lowered = RoslynProgramLowering.LowerCandidate(graph, context, callee =>
        {
            if (guarded && callee.Target.MethodKind == MethodKind.Constructor &&
                callee.Target.ContainingType.Name == "Calendar")
            {
                callee.SourceCallPreconditions =
                [
                    new(callee.Factory.Boolean(true), callee.Factory.Boolean(true), callee.Factory.CreateOperation("requires")),
                ];
            }
            return true;
        }, null, token, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (admitted)
        {
            Assert.That(lowered.SourceInitializationEffectsComplete, Is.False);
        }
    }

    [TestCase("id => Calendar.Read(ref id)", false)]
    public void LambdaStaticRefOutCallStaysRefused(string expression, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(expression);
        var token = TestContext.CurrentContext.CancellationToken;
        var source = $$"""
            public sealed class Calendar
            {
                private static readonly int Seed; static Calendar() { Seed = System.Console.Read(); }
                public static int Read(ref string id) => id.Length + Seed;
            }
            public static class Host
            {
                public static System.Func<string, int> Measure = {{expression}};
            }
            """;
        var tree = CSharpSyntaxTree.ParseText(source, cancellationToken: token);
        var compilation = CSharpCompilation.Create("CalendarLambdaRefOut", [tree], TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        CompilationAssert.NoErrors(compilation);
        var model = compilation.GetSemanticModel(tree);
        var lambda = tree.GetRoot(token).DescendantNodes().OfType<SimpleLambdaExpressionSyntax>().Single();
        var method = (IMethodSymbol)model.GetSymbolInfo(lambda, token).Symbol!;
        var context = new TotalLoweringContext(new IrFactory(), method) { AdmitsAnonymousFunction = true };
        var graph = SourceBodyGraphs.CreateGraph(lambda, method, model, token, standaloneContext: context)!;
        var lowered = RoslynProgramLowering.LowerCandidate(graph, context, static _ => true, null, token, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
    }

    [Test]
    public void LambdaStructConstructionWithExplicitInitializerStaysRefused()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        const string source = """
            public struct StructBox
            {
                static StructBox() { System.Console.WriteLine(); }
                public string Id { get; }
                public StructBox(string id) { Id = id; }
            }
            public static class Host
            {
                public static System.Func<string, StructBox> Make = id => { var n = id.Length; return new StructBox(id); };
            }
            """;
        var tree = CSharpSyntaxTree.ParseText(source, cancellationToken: token);
        var compilation = CSharpCompilation.Create("StructBoxLambdaConstruction", [tree], TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        CompilationAssert.NoErrors(compilation);
        var model = compilation.GetSemanticModel(tree);
        var lambda = tree.GetRoot(token).DescendantNodes().OfType<SimpleLambdaExpressionSyntax>().Single();
        var method = (IMethodSymbol)model.GetSymbolInfo(lambda, token).Symbol!;
        var context = new TotalLoweringContext(new IrFactory(), method) { AdmitsAnonymousFunction = true };
        var graph = SourceBodyGraphs.CreateGraph(lambda, method, model, token, standaloneContext: context)!;
        var lowered = RoslynProgramLowering.LowerCandidate(graph, context, static _ => true, null, token, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.False, lowered.Classification.Abstention.ToString());
    }

    [Test]
    public void NonLeadingConstructionInOrdinaryMethodStaysRefusedWithoutUnknownInitializerAdmission()
    {
        const string types = """
            public sealed class Calendar
            {
                private static readonly int Seed; static Calendar() { Seed = System.Console.Read(); }
                public string Id { get; }
                public Calendar(string id) { Id = id; }
            }
            """;
        using var subject = TypedProgramSubject.Create(
            "Calendar Target(string id) { var n = id.Length; return new Calendar(id); }",
            types, languageVersion: LanguageVersion.CSharp13);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.False, lowered.Classification.Abstention.ToString());
    }

    [TestCase("public static readonly int Seed = System.Console.Read();", false)]
    [TestCase("public static readonly int Seed; static Base() { Seed = System.Console.Read(); }", true)]
    public void LambdaConstructionChecksTheBaseInitializerAtTheAllocation(string initializer, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(initializer);
        var token = TestContext.CurrentContext.CancellationToken;
        var source = $$"""
            public class Base
            {
                {{initializer}}
                public string Id { get; }
                protected Base(string id) { Id = id; }
            }
            public sealed class Derived : Base
            {
                static Derived() { System.Console.WriteLine(); }
                public Derived(string id) : base(id) { }
            }
            public static class Host
            {
                public static System.Func<string, Derived> Make = id => { var n = id.Length; return new Derived(id); };
            }
            """;
        var tree = CSharpSyntaxTree.ParseText(source, cancellationToken: token);
        var compilation = CSharpCompilation.Create("DerivedLambdaConstruction", [tree], TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        CompilationAssert.NoErrors(compilation);
        var model = compilation.GetSemanticModel(tree);
        var lambda = tree.GetRoot(token).DescendantNodes().OfType<SimpleLambdaExpressionSyntax>().Single();
        var method = (IMethodSymbol)model.GetSymbolInfo(lambda, token).Symbol!;
        var context = new TotalLoweringContext(new IrFactory(), method) { AdmitsAnonymousFunction = true };
        var graph = SourceBodyGraphs.CreateGraph(lambda, method, model, token, standaloneContext: context)!;
        var lowered = RoslynProgramLowering.LowerCandidate(graph, context, static _ => true, null, token, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (admitted)
        {
            Assert.That(lowered.SourceInitializationEffectsComplete, Is.False);
            var allocation = lowered.Program.Blocks.SelectMany(static block => block.Instructions)
                .OfType<IrCallInstruction>()
                .Single(call => context.Factory.GetOperationInfo(call.Operation).SourceSpan is { } span &&
                    source.Substring(span.Start, span.Length) == "new Derived(id)");
            Assert.That(IrOpaqueCallSite.Effects(context.Factory, allocation.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
            Assert.That(IrOpaqueCallSite.IsInductiveRootCall(context.Factory, allocation.Operation), Is.False);
        }
    }

    [Test]
    public void LambdaUnexpandedSourceClassPropertyLowersExactly()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        const string source = """
            using System;
            using System.Runtime.CompilerServices;
            public sealed class Holder
            {
                public int Computed => RuntimeHelpers.GetHashCode(this);
                public static Func<Holder, int> Read() => h => h.Computed;
            }
            """;
        var tree = CSharpSyntaxTree.ParseText(source, cancellationToken: token);
        var compilation = CSharpCompilation.Create(
            "LambdaPropertyTests",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var model = compilation.GetSemanticModel(tree);
        var lambda = tree.GetRoot(token).DescendantNodes().OfType<SimpleLambdaExpressionSyntax>().Single();
        var method = (IMethodSymbol)model.GetSymbolInfo(lambda, token).Symbol!;
        var context = new TotalLoweringContext(new IrFactory(), method) { AdmitsAnonymousFunction = true };
        var graph = SourceBodyGraphs.CreateGraph(lambda, method, model, token, standaloneContext: context)!;
        var result = RoslynProgramLowering.LowerCandidate(graph, context, static _ => true, null, token, opaqueCalls: true);

        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
    }
}
