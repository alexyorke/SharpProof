using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class UnknownCollectionLoweringTests
{
    private const string Members = "static string Name(int n) => n > 0 ? \"pos\" : \"neg\";";
    private const string Types = "public sealed class Bag : System.Collections.Generic.List<int> { } public struct Cell { public int N; }";

    [TestCase("Cell[] x = [new Cell(), default]; return x.Length;")]
    [TestCase("Cell[] s = new Cell[2]; Cell[] x = [.. s]; return x.Length;")]
    [TestCase("System.Collections.Generic.IEnumerable<string> x = [Name(a), \"s\"]; return a;")]
    [TestCase("System.Collections.Generic.IReadOnlyList<int> x = [a, a++]; return x.Count;")]
    [TestCase("System.Collections.Generic.IReadOnlyCollection<object> x = [a, \"s\"]; return a;")]
    [TestCase("System.Collections.Generic.ICollection<int> x = []; return a;")]
    [TestCase("System.Collections.Generic.IList<int> x = [a]; return x.Count;")]
    [TestCase("System.Collections.Generic.List<int> x = [a, a + 1]; return x.Count;")]
    [TestCase("System.Collections.Generic.HashSet<string> x = [Name(a)]; return x.Count;")]
    [TestCase("System.Collections.Generic.SortedSet<int> x = [a]; return x.Count;")]
    [TestCase("System.Collections.ObjectModel.Collection<int> x = [a]; return x.Count;")]
    [TestCase("System.Collections.ObjectModel.ObservableCollection<int> x = [a]; return x.Count;")]
    [TestCase("System.Collections.Generic.LinkedList<int> x = []; return x.Count;")]
    [TestCase("System.Text.StringBuilder[] b = null; System.Collections.Generic.LinkedList<int> x = []; return a;")]
    [TestCase("int[] s = new int[2]; System.Collections.Generic.List<int> x = [.. s, a]; return x.Count;")]
    [TestCase("int[] s = new int[2]; System.Collections.Generic.List<int> x = [.. s, a++]; return x.Count;")]
    [TestCase("int[] s = new int[2]; int[] x = [.. s, a++, a++]; return a;")]
    [TestCase("int[] s = new int[2]; System.ReadOnlySpan<int> x = [..s, a++]; return a + x.Length;")]
    [TestCase("int[] s = new int[2]; System.Collections.Immutable.ImmutableArray<int> x = [..s, a++]; return a;")]
    [TestCase("int[] s = new int[2]; System.Collections.Generic.IReadOnlyList<int> x = [..s, a++]; return a;")]
    [TestCase("string[] x = [.. new string[1], Name(a++)]; return a;")]
    [TestCase("int[] s = new int[2]; int[] x = [.. s]; return x.Length;")]
    [TestCase("string s = Name(a); System.Collections.Generic.IEnumerable<char> x = [.. s, 'c']; return a;")]
    [TestCase("return Count([Name(a)]); } static int Count(string[] values) { return values.Length;")]
    [TestCase("return Count([a, a]); } static int Count(System.Collections.Generic.IReadOnlyList<int> values) { return values.Count;")]
    [TestCase("System.Collections.Immutable.ImmutableArray<int> x = [a]; return a;")]
    [TestCase("System.ReadOnlySpan<int> x = [a, 1]; return a;")]
    [TestCase("System.Span<byte> x = [1, 2]; return a;")]
    [TestCase("System.ReadOnlySpan<char> x = []; return a;")]
    [TestCase("System.Span<int> x = []; return a;")]
    [TestCase("System.ReadOnlySpan<int> s = [1, 2]; System.ReadOnlySpan<int> x = [.. s, a]; return a;")]
    [TestCase("int[] s = new int[2]; System.ReadOnlySpan<int> x = [.. s, a]; return a;")]
    [TestCase("System.Text.Json.Nodes.JsonArray x = [1, 2]; return a;")]
    [TestCase("System.Text.Json.Nodes.JsonArray other = [1]; System.Text.Json.Nodes.JsonArray x = [.. other, 2]; return a;")]
    [TestCase("System.Text.Json.Nodes.JsonNode[] items = new System.Text.Json.Nodes.JsonNode[1]; System.Text.Json.Nodes.JsonArray x = [.. items, 1]; return a;")]
    [TestCase("System.Text.Json.Nodes.JsonArray x = [.. new System.Text.Json.Nodes.JsonNode[1]]; return a;")]
    [TestCase("System.Collections.Specialized.StringCollection x = [.. new string[1], Name(a)]; return a;")]
    [TestCase("System.Collections.Specialized.StringCollection x = [.. new string[1]]; return a;")]
    [TestCase("object[] x = [a]; return Use([x, a]); } static int Use(object[] values) { return 1;")]
    [TestCase("string s = null; object[] o = new object[1]; object[] x = [.. o, s]; return x.Length;")]
    [TestCase("try { System.Collections.Generic.List<int> x = [a]; return x.Count; } catch (System.Exception) { return 0; }")]
    [TestCase("byte[] b = new byte[(long)a]; return b.Length;")]
    [TestCase("byte[] b = new byte[(uint)a]; return b.Length;")]
    [TestCase("byte[] b = new byte[(ulong)a]; return b.Length;")]
    [TestCase("byte[,] b = new byte[(long)a, 2L]; return a;")]
    [TestCase("double[,,] m = new double[,,] { { { 1.0, 2.0 } } }; return a;")]
    [TestCase("Cell[,] m = new Cell[,] { { new Cell(), default } }; return a;")]
    [TestCase("Cell[,] m = new Cell[a, 2]; return a;")]
    [TestCase("string[,] m = new string[,] { { Name(a), null } }; return a;")]
    [TestCase("double[] d = new double[2]; d[^1] = 1.5; return a;")]
    [TestCase("System.Collections.Generic.KeyValuePair<string, int>?[] p = new System.Collections.Generic.KeyValuePair<string, int>?[] { default, null }; return p.Length;")]
    public void TheVerifiedBodyLowers(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create("int Target(int a) { " + body + " } " + Members, Types);
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [TestCase("return UseSpan(a, 1); } static int UseSpan(params System.ReadOnlySpan<int> values) { return values.Length;")]
    [TestCase("return UseSpan(); } static int UseSpan(params System.ReadOnlySpan<int> values) { return values.Length;")]
    public void ParamsCollectionExpressionsLowerInCSharp13(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create(
            "int Target(int a) { " + body + " }",
            languageVersion: Microsoft.CodeAnalysis.CSharp.LanguageVersion.CSharp13
        );
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [TestCase("Ctx x = []; return a;")]
    [TestCase("Ctx x = []; return x.Count;")]
    [TestCase("Ctx x = [a]; return a;")]
    [TestCase("Bag x = []; return a;")]
    [TestCase("Bag x = []; return x.Count;")]
    [TestCase("Bag x = [a]; return x.Count;")]
    [TestCase("Bag x = [a, 1]; return x.Count;")]
    [TestCase("int[] s = new int[2]; Bag x = [..s, 1]; return x.Count;")]
    [TestCase("System.Text.Json.Nodes.JsonObject x = []; return a;")]
    [TestCase("System.Text.Json.Nodes.JsonArray x = []; return a;")]
    [TestCase("BuiltStruct x = [a, 1]; return a;")]
    [TestCase("BuiltStruct x = []; return a;")]
    [TestCase("PlainStruct x = []; return a;")]
    [TestCase("ExplicitStruct x = []; return a;")]
    public void AnEmptyClassCollectionLowers(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create(
            "int Target(int a) { " + body + " }",
            Types
                + " public sealed class Ctx : System.Collections.Generic.List<int> { public Ctx() { } }"
                + " [System.Runtime.CompilerServices.CollectionBuilder(typeof(BuiltStruct), nameof(BuiltStruct.Create))]"
                + " public readonly struct BuiltStruct : System.Collections.Generic.IEnumerable<int>"
                + " { public static BuiltStruct Create(System.ReadOnlySpan<int> items) => default;"
                + "   public System.Collections.Generic.IEnumerator<int> GetEnumerator() => null!;"
                + "   System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => null!; }"
                + " public struct PlainStruct : System.Collections.Generic.IEnumerable<int>"
                + " { public void Add(int item) { }"
                + "   public System.Collections.Generic.IEnumerator<int> GetEnumerator() => null!;"
                + "   System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => null!; }"
                + " public struct ExplicitStruct : System.Collections.Generic.IEnumerable<int>"
                + " { public ExplicitStruct() { } public void Add(int item) { }"
                + "   public System.Collections.Generic.IEnumerator<int> GetEnumerator() => null!;"
                + "   System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => null!; }"
        );
        var lowering = subject.LowerSourceCalls(true, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [TestCase("Stateful x = []; return a;")]
    [TestCase("StatefulImplicit x = []; return a;")]
    [TestCase("InitializerBag x = []; return a;")]
    [TestCase("StatefulBuilder x = [a]; return a;")]
    public void OtherClassCollectionsKeepTheirRefusal(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create(
            "int Target(int a) { " + body + " }",
            Types
                + " public sealed class Ctx : System.Collections.Generic.List<int> { public Ctx() { } } "
                + "public sealed class Stateful : System.Collections.Generic.List<int> { static Stateful() { System.Console.WriteLine(); } public Stateful() { } } "
                + "public sealed class StatefulImplicit : System.Collections.Generic.List<int> { static StatefulImplicit() { System.Console.WriteLine(); } } "
                + "public sealed class InitializerBag : System.Collections.Generic.List<int> { public int Tag = System.Environment.ProcessorCount; } "
                + "[System.Runtime.CompilerServices.CollectionBuilder(typeof(StatefulBuilder), nameof(StatefulBuilder.Create))] "
                + "public readonly struct StatefulBuilder : System.Collections.Generic.IEnumerable<int> "
                + "{ static StatefulBuilder() { System.Console.WriteLine(); } public static StatefulBuilder Create(System.ReadOnlySpan<int> items) => default; "
                + "  public System.Collections.Generic.IEnumerator<int> GetEnumerator() => null!; "
                + "  System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => null!; }"
        );

        Assert.That(subject.LowerSourceCalls(true, opaqueCalls: true).IsExact, Is.False);
    }

    [TestCase("System.Collections.Generic.List<int> x = [__refvalue(__makeref(a), int)]; return x.Count;")]
    public void OtherShapesKeepTheirRefusal(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create("int Target(int a) { " + body + " } " + Members, Types);

        Assert.That(Lower(subject).IsExact, Is.False);
    }

    [TestCase("int[]", "int[]", "..first, n++", 0)]
    [TestCase("int[]", "int[]", "..first, n++, ..second", 1)]
    [TestCase("int[]", "int[]", "..first, n++, 1, ..second", 0)]
    [TestCase("int[]", "System.Collections.Generic.IEnumerable<int>", "..first, n++, ..second", 0)]
    [TestCase("System.Collections.Generic.List<int>", "int[]", "..first, n++, ..second", 1)]
    [TestCase("System.Collections.Generic.HashSet<int>", "int[]", "..first, n++, ..second", 0)]
    [TestCase("System.Span<int>", "int[]", "..first, n++, ..second", 1)]
    [TestCase("System.Collections.Immutable.ImmutableArray<int>", "int[]", "..first, n++, ..second", 1)]
    [TestCase("System.Collections.Generic.IReadOnlyList<int>", "int[]", "..first, n++, ..second", 1)]
    [TestCase("System.Text.Json.Nodes.JsonArray", "int[]", "..first, n++, ..second", 0)]
    public void SpreadAndFollowingMutationMatchTheEmittedOrder(string targetType, string inputType, string elements, int writesBeforeSpread)
    {
        using var subject = TypedProgramSubject.Create(
            $"int Target({inputType} first, int[] second, int n) {{ try {{ {targetType} x = [{elements}]; }} catch (System.Exception) {{ }} return n; }}"
        );
        Assert.That(subject.Invoke([null!, new int[1], 0]), Is.EqualTo(writesBeforeSpread));
        Assert.That(subject.Invoke([new int[1], new int[1], 0]), Is.EqualTo(1));

        var lowering = Lower(subject);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var spread = Array.FindIndex(instructions, instruction => instruction is IrCallInstruction call &&
            subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name).StartsWith("collection-expression:spread:", StringComparison.Ordinal));
        Assert.That(spread, Is.GreaterThanOrEqualTo(0));
        var mutationStart = subject.Source.IndexOf("n++", StringComparison.Ordinal);
        var write = instructions.OfType<IrWriteInstruction>().Single(item =>
            subject.Factory.GetOperationInfo(item.Operation).SourceSpan?.Start == mutationStart);
        Assert.That(instructions.Take(spread).Contains(write), Is.EqualTo(writesBeforeSpread == 1));
    }

    [TestCase("System.Collections.Generic.HashSet<int>", "new System.Collections.Generic.HashSet<int> { 1 }")]
    [TestCase("System.Collections.Generic.SortedSet<int>", "new System.Collections.Generic.SortedSet<int> { 1 }")]
    [TestCase("System.Collections.Generic.LinkedList<int>", "new System.Collections.Generic.LinkedList<int>(new[] { 1 })")]
    [TestCase("System.Collections.Generic.Queue<int>", "new System.Collections.Generic.Queue<int>(new[] { 1 })")]
    [TestCase("System.Collections.Generic.Stack<int>", "new System.Collections.Generic.Stack<int>(new[] { 1 })")]
    [TestCase("System.Collections.Immutable.ImmutableList<int>", "System.Collections.Immutable.ImmutableList.Create(1)")]
    [TestCase("System.Collections.Immutable.ImmutableHashSet<int>", "System.Collections.Immutable.ImmutableHashSet.Create(1)")]
    [TestCase("System.Collections.ObjectModel.Collection<int>", "new System.Collections.ObjectModel.Collection<int> { 1 }")]
    [TestCase("System.Collections.Concurrent.ConcurrentBag<int>", "new System.Collections.Concurrent.ConcurrentBag<int> { 1 }")]
    public void CountableFrameworkCollectionSpreadMatchesTheEmittedOrder(string inputType, string nonNullExpression)
    {
        using var subject = TypedProgramSubject.Create(
            $"int Target(bool present, int[] second, int n) {{ {inputType} first = present ? {nonNullExpression} : null!; try {{ int[] x = [..first, n++, ..second]; }} catch (System.Exception) {{ }} return n; }}"
        );
        Assert.That(subject.Invoke([false, new int[1], 0]), Is.EqualTo(1));
        Assert.That(subject.Invoke([true, new int[1], 0]), Is.EqualTo(1));

        var lowering = Lower(subject);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var spread = Array.FindIndex(instructions, instruction => instruction is IrCallInstruction call &&
            subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name).StartsWith("collection-expression:spread:", StringComparison.Ordinal));
        Assert.That(spread, Is.GreaterThanOrEqualTo(0));
        var mutationStart = subject.Source.IndexOf("n++", StringComparison.Ordinal);
        var write = instructions.OfType<IrWriteInstruction>().Single(item =>
            subject.Factory.GetOperationInfo(item.Operation).SourceSpan?.Start == mutationStart);
        Assert.That(instructions.Take(spread).Contains(write), Is.True);
    }

    [Test]
    public void CountableStructSpreadEvaluatesFollowingMutationBeforeSpread()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(System.Collections.Immutable.ImmutableArray<int> first, int[] second, int n) { try { int[] x = [..first, n++, ..second]; } catch (System.Exception) { } return n; }"
        );
        Assert.That(subject.Invoke([default(System.Collections.Immutable.ImmutableArray<int>), new int[1], 0]), Is.EqualTo(1));
        Assert.That(subject.Invoke([System.Collections.Immutable.ImmutableArray.Create(1), new int[1], 0]), Is.EqualTo(1));

        var lowering = Lower(subject);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var spread = Array.FindIndex(instructions, instruction => instruction is IrCallInstruction call &&
            subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name).StartsWith("collection-expression:spread:", StringComparison.Ordinal));
        Assert.That(spread, Is.GreaterThanOrEqualTo(0));
        var mutationStart = subject.Source.IndexOf("n++", StringComparison.Ordinal);
        var write = instructions.OfType<IrWriteInstruction>().Single(item =>
            subject.Factory.GetOperationInfo(item.Operation).SourceSpan?.Start == mutationStart);
        Assert.That(instructions.Take(spread).Contains(write), Is.True);
    }

    [Test]
    public void SourceCollectionImplementingCountableInterfaceRemainsRefusedInSpread()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(Bag first, int[] second, int n) { int[] x = [..first, n++, ..second]; return x.Length + n; }",
            Types
        );

        Assert.That(Lower(subject).IsExact, Is.False);
    }

    [TestCase("int[] x = [.. first]; return x.Length;")]
    [TestCase("System.Collections.Generic.List<int> x = [.. first, a++]; return a;")]
    [TestCase("System.Collections.Generic.List<int> x = [a++, .. first]; return a;")]
    [TestCase("int[] x = [.. first, .. first]; return x.Length;")]
    [TestCase("System.Collections.Generic.List<int> x = [.. new Bag(), Name(a).Length]; return x.Count;")]
    [TestCase("System.Text.Json.Nodes.JsonArray x = [.. new Bag(), 1]; return a;")]
    public void SourceTypedSpreadsLowerInterleaved(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create(
            "int Target(Bag first, int a) { " + body + " } " + Members, Types);
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [Test]
    public void SourceSpreadRunsBeforeFollowingMutation()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(Bag first, int n) { try { int[] x = [.. first, n++]; } catch (System.Exception) { } return n; }",
            Types
        );
        Assert.That(subject.Invoke([null!, 0]), Is.Zero);

        var lowering = Lower(subject);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var spread = Array.FindIndex(instructions, instruction => instruction is IrCallInstruction call &&
            subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name).StartsWith("collection-expression:spread:", StringComparison.Ordinal));
        Assert.That(spread, Is.GreaterThanOrEqualTo(0));
        var mutationStart = subject.Source.IndexOf("n++", StringComparison.Ordinal);
        var write = instructions.OfType<IrWriteInstruction>().Single(item =>
            subject.Factory.GetOperationInfo(item.Operation).SourceSpan?.Start == mutationStart);
        Assert.That(instructions.Take(spread).Contains(write), Is.False);
    }

    [Test]
    public void LaterSpreadAssignmentDoesNotReplaceTheFirstOperand()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int[] first, int[] second) { int[] x = [..first, ..(first = second)]; return x.Length; }"
        );
        Assert.That(subject.Invoke([new int[2], new int[3]]), Is.EqualTo(5));

        var lowering = Lower(subject);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var calls = lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>()
            .Where(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name)
                .StartsWith("collection-expression:spread:", StringComparison.Ordinal))
            .ToArray();
        Assert.That(calls, Has.Length.EqualTo(2));
        Assert.That(calls[0].Arguments.Single(), Is.Not.EqualTo(calls[1].Arguments.Single()));
    }

    [Test]
    public void UnusedReadOnlySpanSpreadCanBeElidedByTheCompiler()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int n) { int[] first = new int[1]; System.ReadOnlySpan<int> x = [..first, n++]; return n; }"
        );
        Assert.That(subject.Invoke([0]), Is.Zero);
        Assert.That(Lower(subject).IsExact, Is.False);
    }

    [Test]
    public void EachElementIsOneUnknownStep()
    {
        using var subject = TypedProgramSubject.Create("int Target(int a) { System.Collections.Generic.List<int> x = [a, a]; return a; }");
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(
            lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Count(),
            Is.EqualTo(3)
        );
    }

    [Test]
    public void OnlyTheVerifiedBodyWithUnknownCallsLowers()
    {
        using var refused = TypedProgramSubject.Create("int Target(int a) { System.Collections.Generic.IList<int> x = [a]; return a; }");

        Assert.That(refused.LowerSourceCalls(true).IsExact, Is.False);

        using var callee = TypedProgramSubject.Create(
            "int Target(Box box) { return box.Run(); }",
            "public sealed class Box { public int Run() { System.Collections.Generic.IList<int> x = [1]; return 1; } }"
        );
        var lowering = callee.LowerSourceCalls(true, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(
            lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Count(),
            Is.EqualTo(1)
        );
    }

    [TestCase("ExternalBag<int> x = [.. new int[2], a++]; return a;", true)]
    [TestCase("ExternalStructBag<int> x = [.. new int[2], a++]; return a;", true)]
    [TestCase("ExternalBag<int> s = []; ExternalBag<int> x = [.. s]; return a;", true)]
    [TestCase("System.Collections.Generic.List<int[]> x = [[a, 1]]; return x.Count;", true)]
    [TestCase("System.Collections.Generic.List<System.Action> x = [() => { }]; return x.Count;", true)]
    [TestCase("ExternalBag<int> x = [.. new Bag()]; return a;", true)]
    public void ExternalMetadataCollectionsMatchTheSpreadRule(string body, bool expected)
    {
        ArgumentNullException.ThrowIfNull(body);
        using var subject = TypedProgramSubject.Create(
            "int Target(int a) { " + body + " }",
            Types,
            references: CreateExternalBagReferences()
        );
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.EqualTo(expected), lowering.Classification.Abstention.ToString());
    }

    [Test]
    public void ExternalMetadataCollectionWithModeledAddRemainsRefused()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int a) { ExternalIntBag x = [.. new int[1], a]; return a; }",
            references: CreateExternalBagReferences()
        );
        Assert.That(Lower(subject).IsExact, Is.True);
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target)
        {
            AdmitsUnknownInitializerCalls = true,
            AdmitsReferenceParameters = true,
        };
        var lowering = RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            static _ => null,
            opaqueCalls: true,
            prepareMetadataCallee: static callee =>
            {
                if (callee.Target.Name != "Add" || callee.Target.ContainingType.Name != "ExternalIntBag")
                { return false; }
                callee.SourceCallPreconditions =
                [
                    new TotalSourcePrecondition(
                        callee.Factory.Boolean(true),
                        callee.Factory.Boolean(true),
                        callee.Factory.CreateOperation("clause", new IrSourceSpan("meta.cs", 1, 1, 1, 2))
                    ),
                ];
                return true;
            }
        );

        Assert.That(lowering.IsExact, Is.False);
    }

    private static System.Collections.Immutable.ImmutableArray<MetadataReference> CreateExternalBagReferences()
    {
        var external = CSharpCompilation.Create(
            "ExternalCollections",
            [
                CSharpSyntaxTree.ParseText(
                    """
                    using System.Collections;
                    using System.Collections.Generic;
                    public sealed class ExternalBag<T> : IEnumerable<T>
                    {
                        public ExternalBag() { }
                        public void Add(T item) { }
                        public IEnumerator<T> GetEnumerator() => null!;
                        IEnumerator IEnumerable.GetEnumerator() => null!;
                    }
                    public sealed class ExternalIntBag : IEnumerable<int>
                    {
                        public ExternalIntBag() { }
                        public void Add(int item) { }
                        public IEnumerator<int> GetEnumerator() => null!;
                        IEnumerator IEnumerable.GetEnumerator() => null!;
                    }
                    public struct ExternalStructBag<T> : IEnumerable<T>
                    {
                        public void Add(T item) { }
                        public IEnumerator<T> GetEnumerator() => null!;
                        IEnumerator IEnumerable.GetEnumerator() => null!;
                    }
                    """
                ),
            ],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        using var image = new MemoryStream();
        CompilationAssert.EmitSucceeded(external.Emit(image));
        return TestMetadataReferences.Platform.Add(MetadataReference.CreateFromImage(image.ToArray()));
    }

    private static FrontendProgramLoweringResult Lower(
        TypedProgramSubject subject,
        Func<TotalLoweringContext, bool>? prepareMetadataCallee = null
    )
    {
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target)
        {
            AdmitsUnknownInitializerCalls = true,
            AdmitsReferenceParameters = true,
        };
        return RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            static _ => null,
            opaqueCalls: true,
            prepareMetadataCallee: prepareMetadataCallee
        );
    }

    [TestCase(false, true)]
    [TestCase(true, false)]
    public void NonFrameworkMetadataAddCollectionSpreadChecksAllAddOverloads(bool flagOptionalAdd, bool expectedExact)
    {
        var libraryTree = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(
            """
            public sealed class ExternalBag : System.Collections.Generic.IEnumerable<int>
            {
                public void Add(int item) { }
                public System.Collections.Generic.IEnumerator<int> GetEnumerator() => System.Linq.Enumerable.Empty<int>().GetEnumerator();
                System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
            }
            public sealed class GuardedBag : System.Collections.Generic.IEnumerable<string>
            {
                public void Add(int item) { }
                public void Add(string item, int tag = 0) { }
                public System.Collections.Generic.IEnumerator<string> GetEnumerator() => System.Linq.Enumerable.Empty<string>().GetEnumerator();
                System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
            }
            """,
            path: "external.cs"
        );
        var library = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(
            "ExternalBagLib",
            [libraryTree],
            TestMetadataReferences.Platform,
            new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary)
        );
        using var pe = new MemoryStream();
        Assert.That(library.Emit(pe).Success, Is.True);
        var metadata = Microsoft.CodeAnalysis.MetadataReference.CreateFromImage(pe.ToArray());
        var references = TestMetadataReferences.Platform.Append(metadata).ToArray();
        var body = flagOptionalAdd
            ? "string[] src = new string[1]; GuardedBag x = [.. src]; return a;"
            : "int[] src = new int[1]; ExternalBag x = [.. src, a]; return a;";
        using var subject = TypedProgramSubject.Create("int Target(int a) { " + body + " }", references: references);
        var lowering = Lower(
            subject,
            frame =>
            {
                if (!flagOptionalAdd || frame.Target.Name != "Add" || frame.Target.Parameters.Length != 2)
                { return false; }
                var holds = frame.Factory.Boolean(true);
                var site = frame.Factory.CreateOperation("clause");
                var image = new TotalMetadataImage(frame.Target, new string('0', 64), "library", string.Empty, []);
                var evidence = new TotalIlClosedAttribute(1, 0, 1, 1, 1, 1, "attribute", "constructor", "kind", [], [], 0, 0);
                frame.MetadataCallPreconditions = [new(holds, holds, site, image, evidence, new string('0', 64))];
                return true;
            }
        );

        Assert.That(lowering.IsExact, Is.EqualTo(expectedExact), lowering.Classification.Abstention.ToString());
    }

    [TestCase("Bag x = [a, 1]; return x.Count;", 3)]
    [TestCase("int[] s = new int[2]; Bag x = [..s, 1]; return x.Count;", 4)]
    [TestCase("OpenBag x = [a, 1]; return x.Count;", 3)]
    public void SourceSubclassInheritingMetadataAddLowersWithOpaqueSteps(string body, int expectedCalls)
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int a) { " + body + " }",
            Types + " public class OpenBag : System.Collections.Generic.List<int> { }"
        );
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var calls = lowering.Program.Blocks
            .SelectMany(static block => block.Instructions)
            .OfType<IrCallInstruction>()
            .Select(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name))
            .ToArray();
        Assert.That(calls, Has.Length.EqualTo(expectedCalls));
        Assert.That(calls[0], Does.StartWith("collection-expression:construct:"));
        Assert.That(calls[^1], Does.StartWith("collection-expression:add:"));
    }

    [TestCase("ShadowAddBag x = [a, 1]; return a;")]
    [TestCase("InternalAddBag x = [a, 1]; return a;")]
    [TestCase("SourceBaseBag x = [a, 1]; return a;")]
    [TestCase("OverrideAddBag x = [a, 1]; return a;")]
    [TestCase("StatefulBag x = [a, 1]; return a;")]
    public void SourceSubclassWithSourceOrUnsafeAddStaysRefused(string body)
    {
        var metadata = CSharpCompilation.Create(
            "VirtualAddLib",
            [
                CSharpSyntaxTree.ParseText(
                    """
                    using System.Collections;
                    using System.Collections.Generic;
                    public class VirtualAddBase : IEnumerable<int>
                    {
                        public virtual void Add(int item) { }
                        public IEnumerator<int> GetEnumerator() => null!;
                        IEnumerator IEnumerable.GetEnumerator() => null!;
                    }
                    """
                ),
            ],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        using var pe = new MemoryStream();
        CompilationAssert.EmitSucceeded(metadata.Emit(pe));
        var references = TestMetadataReferences.Platform.Add(MetadataReference.CreateFromImage(pe.ToArray()));
        using var subject = TypedProgramSubject.Create(
            "int Target(int a) { " + body + " }",
            "public sealed class ShadowAddBag : System.Collections.Generic.List<int> { public new void Add(int item) { throw new System.InvalidOperationException(); } } "
                + "public sealed class InternalAddBag : System.Collections.Generic.List<int> { internal void Add(int item) { throw new System.InvalidOperationException(); } } "
                + "public class SourceBase : System.Collections.Generic.IEnumerable<int> { public void Add(int item) { } public System.Collections.Generic.IEnumerator<int> GetEnumerator() => null!; System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => null!; } "
                + "public sealed class SourceBaseBag : SourceBase { } "
                + "public sealed class OverrideAddBag : VirtualAddBase { public override void Add(int item) { throw new System.InvalidOperationException(); } } "
                + "public sealed class StatefulBag : System.Collections.Generic.List<int> { static StatefulBag() { System.Console.WriteLine(); } }",
            references: references
        );

        Assert.That(Lower(subject).IsExact, Is.False);
    }
}
