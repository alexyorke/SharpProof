using System.Collections.Immutable;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class PatternChildAdmissionCoverageTests
{
    [TestCase("[]")]
    [TestCase("[..]")]
    [TestCase("[1, 3]")]
    [TestCase("[1, .., 3]")]
    [TestCase("[_, .., 2, 3]")]
    [TestCase("[.., 3]")]
    [TestCase("[1, ..]")]
    [TestCase("not [1, .., 3]")]
    [TestCase("[1, .., 3] or [> 0 and < 4]")]
    public void IntegerListPatternsReplayAgainstCompiledCode(string pattern)
    {
        ArgumentNullException.ThrowIfNull(pattern);

        using var subject = TypedProgramSubject.Create($"bool Target(int[] a) => a is {pattern};");
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var entry = subject.Context.Parameters.Single().Entry;
        var type = subject.Factory.GetVariableInfo(entry).Type;
        var inputs = new int[]?[] { null, [], [1], [3], [1, 3], [1, 2, 3], [0, 1, 2, 3], [1, 2, 3, 4] };
        foreach (var input in inputs)
        {
            var value =
                input == null
                    ? subject.Factory.CreateNullValue(type)
                    : subject.Factory.CreateSequenceValue(type, input.Select(n => subject.Factory.CreateIntegerValue(n)));
            var replay = new IrProgramInterpreter(subject.Factory).Execute(
                lowering.Program,
                ImmutableDictionary<IrVarId, IrValue>.Empty.Add(entry, value)
            );
            Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
            Assert.That(replay.ConsumedApproximation, Is.False);
            Assert.That(replay.ReturnValue!.Boolean, Is.EqualTo(subject.Invoke([input!])));
        }
    }

    [TestCase("byte", "[0xCA, 0xFE, ..]", new byte[] { 0xCA, 0xFE, 2 })]
    [TestCase("long", "[> 0L, .., -1L]", new long[] { long.MaxValue, 5, -1 })]
    [TestCase("ushort", "[var first, .., 0] && first != 0", new ushort[] { ushort.MaxValue, 3, 0 })]
    [TestCase("uint", "[uint.MaxValue, .., 0]", new uint[] { uint.MaxValue, 0 })]
    public void ScalarVectorListPatternsReplayTheDeclaredElementType(string elementType, string pattern, Array sample)
    {
        using var subject = TypedProgramSubject.Create($"bool Target({elementType}[] a) => a is {pattern};");
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var entry = subject.Context.Parameters.Single().Entry;
        var type = subject.Factory.GetVariableInfo(entry).Type;
        var element = subject.Factory.GetTypeInfo(type).ElementType!.Value;
        var reversed = (Array)sample.Clone();
        Array.Reverse(reversed);
        var inputs = new Array?[] { null, Array.CreateInstance(sample.GetType().GetElementType()!, 0), sample, reversed };
        foreach (var input in inputs)
        {
            var value = input == null
                ? subject.Factory.CreateNullValue(type)
                : subject.Factory.CreateSequenceValue(type,
                    input.Cast<object>().Select(item => subject.Factory.CreateIntegerValue(element, Convert.ToInt64(item))));
            var replay = new IrProgramInterpreter(subject.Factory).Execute(
                lowered.Program,
                ImmutableDictionary<IrVarId, IrValue>.Empty.Add(entry, value)
            );
            Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
            Assert.That(replay.ConsumedApproximation, Is.False);
            Assert.That(replay.ReturnValue!.Boolean, Is.EqualTo(subject.Invoke([input!])));
        }
    }

    [TestCase("bool Target(int[] a) => a is [1 and var first, ..] && first == 1;")]
    [TestCase("bool Target(int[] a) => a is [var first, ..] and [1, ..] && first == 1;")]
    [TestCase("bool Target(string s) => s is [var first, ..] and ['a', ..] && first == 'a';")]
    [TestCase("bool Target(string s) => s is [> 'a' and var first, ..] && first == 'z';")]
    [TestCase("bool Target(char[] s) => s is ['a' and var first, ..] && first == 'a';")]
    public void ElementDeclarationsComposeWithListPredicates(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [TestCase("bool Target(int[] a) => a is [1, .. var rest] && rest.Length == 1;")]
    [TestCase("bool Target(int[] a) => a is [1, .. var rest] matched && matched.Length > 0 && rest.Length == 1;")]
    public void IntegerListBindingsKeepTheirRefusal(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }

    [TestCase("[var first, ..]")]
    [TestCase("[1, ..]")]
    [TestCase("[1, .., 3]")]
    [TestCase("[1, 3]")]
    [TestCase("[]")]
    public void IntegerListDesignationReturnsOriginalArrayOnlyOnMatch(string pattern)
    {
        ArgumentNullException.ThrowIfNull(pattern);

        using var subject = TypedProgramSubject.Create($"int[] Target(int[] a) => a is {pattern} matched ? matched : null;");
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var entry = subject.Context.Parameters.Single().Entry;
        var type = subject.Factory.GetVariableInfo(entry).Type;
        var inputs = new int[]?[] { null, [], [1], [3], [1, 3], [1, 2, 3], [0, 1, 2, 3], [1, 2, 3, 4] };
        foreach (var input in inputs)
        {
            var value =
                input == null
                    ? subject.Factory.CreateNullValue(type)
                    : subject.Factory.CreateSequenceValue(type, input.Select(n => subject.Factory.CreateIntegerValue(n)));
            var replay = new IrProgramInterpreter(subject.Factory).Execute(
                lowering.Program,
                ImmutableDictionary<IrVarId, IrValue>.Empty.Add(entry, value)
            );
            Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
            Assert.That(replay.ConsumedApproximation, Is.False);
            var expected = subject.Invoke([input!]);
            if (expected == null)
            {
                Assert.That(replay.ReturnValue!.Kind, Is.EqualTo(IrValueKind.Null));
            }
            else
            {
                Assert.That(expected, Is.SameAs(input));
                Assert.That(replay.ReturnValue, Is.SameAs(value));
            }
        }
    }

    [TestCase("[var first, ..]", "first")]
    [TestCase("[.., int last]", "last")]
    [TestCase("[var first, 3]", "first")]
    [TestCase("[var first, .., var last]", "first - last")]
    [TestCase("[1, .., var last]", "last")]
    [TestCase("[1 and var first, ..]", "first")]
    [TestCase("[> 0 and int first, ..]", "first")]
    [TestCase("[var first, ..] and [1, ..]", "first")]
    [TestCase("[var first, ..] and [.., var last]", "first - last")]
    [TestCase("[.., int last and > 1]", "last")]
    public void IntegerListElementDeclarationsReplayAgainstCompiledCode(string pattern, string result)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        ArgumentNullException.ThrowIfNull(result);

        using var subject = TypedProgramSubject.Create($"int Target(int[] a) => a is {pattern} ? {result} : -1;");
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var entry = subject.Context.Parameters.Single().Entry;
        var type = subject.Factory.GetVariableInfo(entry).Type;
        var inputs = new int[]?[] { null, [], [1], [3], [1, 3], [1, 2, 3], [0, 1, 2, 3], [1, 2, 3, 4] };
        foreach (var input in inputs)
        {
            var value =
                input == null
                    ? subject.Factory.CreateNullValue(type)
                    : subject.Factory.CreateSequenceValue(type, input.Select(n => subject.Factory.CreateIntegerValue(n)));
            var replay = new IrProgramInterpreter(subject.Factory).Execute(
                lowering.Program,
                ImmutableDictionary<IrVarId, IrValue>.Empty.Add(entry, value)
            );
            Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
            Assert.That(replay.ConsumedApproximation, Is.False);
            Assert.That(replay.ReturnValue!.Integer, Is.EqualTo(subject.Invoke([input!])));
        }
    }

    [TestCase("[1, .., 3]")]
    [TestCase("[var first, .., var last]")]
    public void IntegerListPatternsRespectApproximateElementReads(string pattern)
    {
        ArgumentNullException.ThrowIfNull(pattern);

        using var subject = TypedProgramSubject.Create($"bool Target(int[] a) => a is {pattern};");
        var lowering = RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            subject.Context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true,
            approximateElementReads: true
        );

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions);

        Assert.That(instructions.OfType<IrHavocInstruction>().Count(), Is.EqualTo(2));
    }

    [TestCase("[]", false)]
    [TestCase("[..]", false)]
    [TestCase("[_, _]", false)]
    [TestCase("[_, .., _]", false)]
    [TestCase("['a', 'b']", true)]
    [TestCase("['a', .., 'b']", true)]
    [TestCase("['a', _, ..]", true)]
    [TestCase("[> 'a', ..]", true)]
    [TestCase("['a' or > 'b', ..]", true)]
    [TestCase("[>= '0' and <= '9', ..]", true)]
    [TestCase("[.., not (< 'A' or > 'Z')]", true)]
    [TestCase("not ['a', ..]", true)]
    [TestCase("['a'] or ['b', ..]", true)]
    [TestCase("['z', '/' or '.' or ',']", true)]
    [TestCase("\"B\" or ['x', ..] or ['X', ..]", true)]
    public void StringListPatternsCheckLengthAndLeaveCharacterContentUnknown(string pattern, bool testsCharacters)
    {
        using var subject = TypedProgramSubject.Create($"bool Target(string s) => s is {pattern};");
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var instructions = lowered.Program.Blocks.SelectMany(block => block.Instructions).ToArray();

        Assert.That(instructions.OfType<IrAllocationInstruction>(), Is.Empty);
        Assert.That(instructions.OfType<IrCallInstruction>(), Is.Empty);
        Assert.That(instructions.OfType<IrHavocInstruction>().Any(), Is.EqualTo(testsCharacters));
    }

    [TestCase("[]", null, false)]
    [TestCase("[]", "", true)]
    [TestCase("['a', .., 'b']", "a", false)]
    [TestCase("['a', .., 'b']", "ab", true)]
    [TestCase("['a', .., 'b']", "axb", true)]
    [TestCase("[_, _]", "\uD83D\uDE03", true)]
    [TestCase("not ['a', ..]", null, true)]
    public void StringListPatternsUseUtf16UnitsAndDoNotThrowForNullOrShortStrings(string pattern, string? text, bool expected)
    {
        using var subject = TypedProgramSubject.Create($"bool Target(string s) => s is {pattern};");

        Assert.That(subject.Invoke([text!]), Is.EqualTo(expected));
    }

    [TestCase("['a', .. var rest]")]
    [TestCase("[_, _, .. var rest]")]
    public void AStringSuffixIsBoundOnlyAfterThePrefixMatches(string pattern)
    {
        ArgumentNullException.ThrowIfNull(pattern);

        using var subject = TypedProgramSubject.Create($"bool Target(string s) => s is {pattern} && rest.Length > 0;");
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var entry = subject.Context.Parameters.Single().Entry;
        foreach (var text in new string?[] { null, "" })
        {
            var input =
                text == null ? subject.Factory.CreateNullValue(subject.Factory.StringType) : subject.Factory.CreateStringValue(text);
            var replay = new IrProgramInterpreter(subject.Factory).Execute(
                lowering.Program,
                ImmutableDictionary<IrVarId, IrValue>.Empty.Add(entry, input)
            );
            Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
            Assert.That(replay.ReturnValue!.Boolean, Is.EqualTo(subject.Invoke([text!])));
        }
        var calls = lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>();

        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, calls.Single().Operation), Is.EqualTo(IrOpaqueCallEffects.Allocates));
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: false).IsExact, Is.False);
    }

    [TestCase("bool Target(string s) => s is [var first, .. var rest] && first == 'a' && rest.Length > 0;")]
    [TestCase("bool Target(string s) => s is [.. var rest, 'a'] && rest.Length == 1;")]
    [TestCase("bool Target(string s) => s is [.. var rest] && rest.Length == 1;")]
    [TestCase("bool Target(string s) => s is ['a', .. var rest] matched && matched.Length > 0 && rest.Length > 0;")]
    [TestCase("bool Target(string s) => s is [var first, .. var rest, var last] matched && first != last && rest != null && matched == s;")]
    public void StringSliceBindingsComposeWithOtherListBindings(string member)
    {
        using var subject = TypedProgramSubject.Create(member);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: false).IsExact, Is.False);
    }

    [TestCase(null, 0, false)]
    [TestCase("", 0, false)]
    [TestCase("a", 0, false)]
    [TestCase("ab", 2, false)]
    [TestCase("az", 2, true)]
    [TestCase("bz", 2, true)]
    [TestCase("a\uD83D\uDE03z", 2, true)]
    public void StringSliceEffectsFollowTheShapeAndCharacterTests(string? text, int expectedReads, bool expectSlice)
    {
        using var subject = TypedProgramSubject.Create(
            "bool Target(string s) => s is [var first, .. var rest, 'z'] matched && first == 'a' && matched == s && rest.Length == s.Length - 2;"
        );
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var factory = subject.Factory;
        var entry = subject.Context.Parameters.Single().Entry;
        var input = text == null ? factory.CreateNullValue(factory.StringType) : factory.CreateStringValue(text);
        IrCallInstruction? allocation = null;
        var reads = 0;
        var options = new IrProgramReplayOptions(request =>
        {
            var type = factory.GetVariableInfo(request.Variable).Type;
            if (type == factory.StringType)
            {
                Assert.That(allocation, Is.Not.Null);
                return factory.CreateStringValue(text![1..^1]);
            }
            Assert.That(allocation, Is.Null);
            return factory.CreateIntegerValue(type, (long)(reads++ == 0 ? text![0] : text![^1]));
        })
        {
            CompletedInstructionObserver = (instruction, _, _) =>
            {
                if (instruction is IrCallInstruction call)
                {
                    Assert.That(reads, Is.EqualTo(2));
                    Assert.That(allocation, Is.Null);
                    Assert.That(IrOpaqueCallSite.Effects(factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.Allocates));
                    allocation = call;
                }
            },
        };
        var replay = new IrProgramInterpreter(factory).Execute(
            lowering.Program,
            ImmutableDictionary<IrVarId, IrValue>.Empty.Add(entry, input),
            10000,
            options,
            TestContext.CurrentContext.CancellationToken
        );
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ReturnValue!.Boolean, Is.EqualTo(subject.Invoke([text!])));
        Assert.That(reads, Is.EqualTo(expectedReads));
        Assert.That(allocation != null, Is.EqualTo(expectSlice));
        if (allocation != null)
        {
            var terms = new IrInterpreter(factory);
            Assert.That(terms.Evaluate(allocation.Arguments[1], replay.Values).Value!.Integer, Is.EqualTo(1));
            Assert.That(terms.Evaluate(allocation.Arguments[2], replay.Values).Value!.Integer, Is.EqualTo(text!.Length - 1));
        }
    }

    [TestCase("bool Target(string s) => s is [.. var rest] and [_, ..] && rest.Length == 1;")]
    [TestCase("bool Target(char[] s) => s is [var first, .. var rest] && first == 'a' && rest.Length > 0;")]
    public void StringListPatternAdmissionExcludesBindingsAndOtherReceivers(string member)
    {
        using var subject = TypedProgramSubject.Create(member);

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }

    [TestCase("[var first, ..]", 1)]
    [TestCase("[.., char last]", 1)]
    [TestCase("[var first, .., var last]", 2)]
    [TestCase("[var first, 'z']", 2)]
    public void StringListElementDeclarationsUseTypedCharacterReads(string pattern, int expectedReads)
    {
        ArgumentNullException.ThrowIfNull(pattern);

        using var subject = TypedProgramSubject.Create($"bool Target(string s) => s is {pattern};");
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var instructions = lowering.Program.Blocks.SelectMany(block => block.Instructions).ToArray();

        Assert.That(instructions.OfType<IrAllocationInstruction>(), Is.Empty);
        Assert.That(instructions.OfType<IrCallInstruction>(), Is.Empty);

        var reads = instructions
            .OfType<IrHavocInstruction>()
            .SelectMany(havoc => havoc.Variables)
            .Select(variable => subject.Factory.GetVariableInfo(variable).Type)
            .Where(type => subject.Factory.GetTypeInfo(type) is { Width: 16, Signed: false });

        Assert.That(reads.Count(), Is.EqualTo(expectedReads));

        var entry = subject.Context.Parameters.Single().Entry;
        var options = new IrProgramReplayOptions(request =>
        {
            var type = subject.Factory.GetVariableInfo(request.Variable).Type;
            return type == subject.Factory.BooleanType
                ? subject.Factory.CreateBooleanValue(true)
                : subject.Factory.CreateIntegerValue(type, 0L);
        });
        foreach (var text in new string?[] { null, "" })
        {
            var input =
                text == null ? subject.Factory.CreateNullValue(subject.Factory.StringType) : subject.Factory.CreateStringValue(text);
            var replay = new IrProgramInterpreter(subject.Factory).Execute(
                lowering.Program,
                ImmutableDictionary<IrVarId, IrValue>.Empty.Add(entry, input),
                10000,
                options,
                TestContext.CurrentContext.CancellationToken
            );
            Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
            Assert.That(replay.ReturnValue!.Boolean, Is.EqualTo(subject.Invoke([text!])));
        }
    }

    [TestCase("[]", "")]
    [TestCase("[_, ..]", "abc")]
    [TestCase("[_, ..]", "")]
    [TestCase("[..]", null)]
    public void StringListDesignationPreservesTheMatchedReference(string pattern, string? text)
    {
        ArgumentNullException.ThrowIfNull(pattern);

        using var subject = TypedProgramSubject.Create($"string Target(string s) => s is {pattern} matched ? matched : null;");
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var entry = subject.Context.Parameters.Single().Entry;
        var input = text == null ? subject.Factory.CreateNullValue(subject.Factory.StringType) : subject.Factory.CreateStringValue(text);
        var replay = new IrProgramInterpreter(subject.Factory).Execute(
            lowering.Program,
            ImmutableDictionary<IrVarId, IrValue>.Empty.Add(entry, input)
        );

        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ConsumedApproximation, Is.False);
        Assert.That(replay.ReturnValue!.Payload, Is.SameAs(subject.Invoke([text!])));
    }

    [TestCase("['a', ..]")]
    [TestCase("['a', ..] matched && matched.Length > 0")]
    [TestCase("['a', .., 'z']")]
    [TestCase("['a', _, 'z']")]
    [TestCase("[>= 'a' and <= 'z', ..]")]
    [TestCase("[.., char.MaxValue]")]
    [TestCase("[.., (char)0xd800]")]
    [TestCase("[var first, ..] && first == 'a'")]
    [TestCase("[.., char last] && last == char.MaxValue")]
    [TestCase("[var first, .., var last] && first < last")]
    [TestCase("[var first, 'z'] && first == 'a'")]
    [TestCase("[.., var last] && last == (char)0xd800")]
    public void CharacterArrayPatternsReplayUtf16CodeUnits(string pattern)
    {
        ArgumentNullException.ThrowIfNull(pattern);

        using var subject = TypedProgramSubject.Create($"bool Target(char[] a) => a is {pattern};");
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var entry = subject.Context.Parameters.Single().Entry;
        var type = subject.Factory.GetVariableInfo(entry).Type;
        var element = subject.Factory.GetTypeInfo(type).ElementType!.Value;
        var inputs = new char[]?[] { null, [], ['a'], ['z'], ['a', 'z'], ['a', 'b', 'z'], ['b', 'z'], [char.MaxValue], ['\ud800'] };
        foreach (var input in inputs)
        {
            var value =
                input == null
                    ? subject.Factory.CreateNullValue(type)
                    : subject.Factory.CreateSequenceValue(type, input.Select(c => subject.Factory.CreateIntegerValue(element, (long)c)));
            var replay = new IrProgramInterpreter(subject.Factory).Execute(
                lowering.Program,
                ImmutableDictionary<IrVarId, IrValue>.Empty.Add(entry, value)
            );
            Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
            Assert.That(replay.ConsumedApproximation, Is.False);
            Assert.That(replay.ReturnValue!.Boolean, Is.EqualTo(subject.Invoke([input!])));
        }
    }

    [TestCase("[]")]
    [TestCase("[true, .., false]")]
    [TestCase("[true, ..] matched && matched.Length > 0")]
    [TestCase("[false, _]")]
    [TestCase("[not true, ..]")]
    [TestCase("[true, ..] or [false, true]")]
    public void BooleanArrayPatternsReplayAgainstCompiledCode(string pattern)
    {
        ArgumentNullException.ThrowIfNull(pattern);

        using var subject = TypedProgramSubject.Create($"bool Target(bool[] a) => a is {pattern};");
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var entry = subject.Context.Parameters.Single().Entry;
        var type = subject.Factory.GetVariableInfo(entry).Type;
        var inputs = new bool[]?[] { null, [], [true], [false], [true, false], [false, true], [true, true, false], [false, false] };
        foreach (var input in inputs)
        {
            var value =
                input == null
                    ? subject.Factory.CreateNullValue(type)
                    : subject.Factory.CreateSequenceValue(type, input.Select(subject.Factory.CreateBooleanValue));
            var replay = new IrProgramInterpreter(subject.Factory).Execute(
                lowering.Program,
                ImmutableDictionary<IrVarId, IrValue>.Empty.Add(entry, value)
            );
            Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
            Assert.That(replay.ConsumedApproximation, Is.False);
            Assert.That(replay.ReturnValue!.Boolean, Is.EqualTo(subject.Invoke([input!])));
        }
    }

    [Test]
    public async Task ActualPatternInputKeepsUnboxingClosureAndIntegerReplayControl()
    {
        using var rejected = TypedProgramSubject.Create("bool Target(object value) => (int)(decimal)value is >= 0;");

        Assert.That(rejected.Invoke([0m]), Is.True);

        var tree = rejected.Compilation.SyntaxTrees.Single();
        var pattern = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<IsPatternExpressionSyntax>()
            .Single();
        var operation = rejected.Compilation.GetSemanticModel(tree).GetOperation(pattern)!;
        var builder = new IrProgramBuilder(rejected.Factory);
        var entry = builder.CreateBlock("entry");
        builder.SetEntry(entry);
        var child = new RoslynTotalExpressionLowerer(rejected.Context, builder).LowerBodyValue(operation, entry);

        Assert.That(child.Classification.IsExact, Is.False);
        Assert.That(child.Classification.Abstention, Is.EqualTo(FrontendAbstention.UnsupportedType));

        var rejectedProgram = rejected.Lower();

        Assert.That(rejectedProgram.IsExact, Is.False);
        Assert.That(rejectedProgram.ConstructionLimitExceeded, Is.False);

        using var supported = TypedProgramSubject.Create("bool Target(int value) => value is >= 0;");

        Assert.That(supported.Invoke([0]), Is.True);

        var lowering = supported.Lower();

        Assert.That(lowering.IsExact, Is.True);

        var execution = supported.Execute(lowering, [0]);

        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(execution.ReturnValue!.Boolean, Is.True);
    }
}
