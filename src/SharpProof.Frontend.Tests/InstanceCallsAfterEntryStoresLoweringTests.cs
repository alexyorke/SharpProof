using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// A nonvirtual this/base call into a base type with an implicit (beforefieldinit)
// static initializer can still take that initializer when the only preceding
// operations copy entry values into locals: an element of an entry array, a
// readonly field of this, or a further local derived from those copies. The
// read itself cannot trigger the callee type's initializer, and the call is the
// first access to the callee type on every path that reaches it.
[TestFixture]
public sealed class InstanceCallsAfterEntryStoresLoweringTests
{
    private const string Declarations = """
        public static class Resolvers
        {
            public static System.Func<int, int> Strict { get; } = Create();
            private static System.Func<int, int> Create()
            {
                int offset = System.Console.Read();
                return value => value + offset;
            }
        }
        public class BaseZone
        {
            private static readonly int Seed = System.Console.Read();
            public int Plain(int value) => Resolve(value, Resolvers.Strict);
            private int Resolve(int value, System.Func<int, int> resolver) => resolver(value);
        }
        public class DerivedZone : BaseZone
        {
            private static readonly int Seed2 = System.Console.Read();
            public readonly int Field;
            public int CallBasePlainAfterArray(int[] values) { int n = values[0]; return base.Plain(n); }
            public int CallThisPlainAfterArray(int[] values) { int n = values[0]; return this.Plain(n); }
            public int CallBasePlainAfterFieldRead() { int n = this.Field; return base.Plain(n); }
            public int CallBasePlainAfterArrayAndGuard(int[] values) { int n = values[0]; if (n < 0) return 0; return base.Plain(n); }
            public int CallBasePlainAfterTwoLocalStores(int[] values) { int n = values[0]; int m = n + 1; return base.Plain(m); }
            public int CallThisPlainAfterArrayAndStringGuard(string text, int[] values) { int n = values[0]; if (text.Length == 0) return 0; return this.Plain(n); }
        }
        """;

    [TestCase("CallBasePlainAfterArray")]
    [TestCase("CallThisPlainAfterArray")]
    [TestCase("CallBasePlainAfterFieldRead")]
    [TestCase("CallBasePlainAfterArrayAndGuard")]
    [TestCase("CallBasePlainAfterTwoLocalStores")]
    [TestCase("CallThisPlainAfterArrayAndStringGuard")]
    public async Task ABenignStoreBeforeABaseOrThisCallLowersExactly(string name)
    {
        ArgumentNullException.ThrowIfNull(name);

        using var subject = TypedProgramSubject.Create("int Target() => 0;", Declarations, admitsUnknownCalls: true);
        var method = subject.Compilation.GetTypeByMetadataName("DerivedZone")!.GetMembers(name).OfType<IMethodSymbol>().Single();
        var context = new TotalLoweringContext(subject.Factory, method) { AdmitsUnknownInitializerCalls = true };
        context.ModelReceiver();
        var token = TestContext.CurrentContext.CancellationToken;
        var declaration = await method.DeclaringSyntaxReferences.Single().GetSyntaxAsync(token);
        var model = subject.Compilation.GetSemanticModel(declaration.SyntaxTree);
        var graph = SourceBodyGraphs.CreateGraph(declaration, method, model, token)!;
        var lowering = RoslynProgramLowering.LowerCandidate(graph, context, static _ => true, null, token, opaqueCalls: true);
        var detail = string.Join("; ", lowering.Abstentions.Select(abstention =>
            abstention.Reason + "@" + (subject.Factory.GetOperationInfo(abstention.Operation).SourceSpan is { } span
                ? subject.Source.Substring(span.Start, span.Length) : "?")));
        Assert.That(lowering.IsExact, Is.True, detail);
        Assert.That(lowering.HasUncheckedStaticInitializer, Is.True);
        Assert.That(lowering.SourceInitializationEffectsComplete, Is.False);
        Assert.That(
            lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>()
                .Any(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.All),
            Is.True);
    }
}
