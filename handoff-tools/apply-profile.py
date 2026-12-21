import sys,os
root=sys.argv[1]
def edit(rel,pairs):
    p=os.path.join(root,rel); s=open(p,encoding='utf-8',newline='').read()
    for old,new in pairs:
        assert s.count(old)==1,(rel,old[:70],s.count(old)); s=s.replace(old,new)
    open(p,'w',encoding='utf-8',newline='').write(s)
open(os.path.join(root,'src/SharpProof.Frontend/LowerProfile.cs'),'w',encoding='utf-8',newline='').write('''#pragma warning disable
using System.Collections.Concurrent;
using System.Diagnostics;

namespace SharpProof.Frontend;

// Temporary measurement of the lowering ladder. Never committed. At process exit it writes one
// PROFILE line per key (calls and milliseconds) to the standard error stream.
internal static class LowerProfile
{
    private static readonly ConcurrentDictionary<string, long[]> s_stats = new();

    [ThreadStatic] internal static string? Phase;
    [ThreadStatic] internal static int Attempts;
    [ThreadStatic] internal static bool FirstExact;

    static LowerProfile()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Dump();
    }

    internal static void Add(string key, long ticks)
    {
        var entry = s_stats.GetOrAdd(key, static _ => new long[2]);
        Interlocked.Increment(ref entry[0]);
        Interlocked.Add(ref entry[1], ticks);
    }

    private static void Dump()
    {
        var text = new System.Text.StringBuilder();
        foreach (var pair in s_stats.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            text.Append("PROFILE\\t").Append(pair.Key).Append('\\t').Append(pair.Value[0]).Append('\\t')
                .Append((pair.Value[1] * 1000.0 / Stopwatch.Frequency).ToString("F0")).Append('\\n');
        }
        using var error = Console.OpenStandardError();
        var bytes = System.Text.Encoding.UTF8.GetBytes(text.ToString());
        error.Write(bytes, 0, bytes.Length);
        error.Flush();
    }
}
''')
edit('src/SharpProof.Frontend/RoslynProgramLowering.cs',[
('''    internal static FrontendProgramLoweringResult LowerCandidate(ControlFlowGraph graph, TotalLoweringContext context,
        Func<TotalLoweringContext, bool> prepareCallee, ResolveTotalIlBody? resolveIl, CancellationToken cancellationToken,''','''    internal static FrontendProgramLoweringResult LowerCandidate(ControlFlowGraph graph, TotalLoweringContext context,
        Func<TotalLoweringContext, bool> prepareCallee, ResolveTotalIlBody? resolveIl, CancellationToken cancellationToken,
        Func<IMethodSymbol, TotalScalarCallModel?>? resolveScalarModel = null,
        Func<TotalLoweringContext, TotalIlBody, bool>? prepareMetadata = null, bool opaqueCalls = false,
        Func<IMethodSymbol, IrOpaqueCallEffects?>? opaqueEffects = null, bool approximateElementReads = false,
        bool pinElementReads = false, bool stopAtFirstAbstention = false,
        Func<TotalLoweringContext, bool>? prepareMetadataCallee = null)
    {
        ArgumentNullGuard.NotNull(graph, nameof(graph));
        ArgumentNullGuard.NotNull(context, nameof(context));
        ArgumentNullGuard.NotNull(prepareCallee, nameof(prepareCallee));
        LowerProfile.Attempts = 0;
        LowerProfile.FirstExact = false;
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        var result = LowerCandidateCore(graph, context, prepareCallee, resolveIl, cancellationToken, resolveScalarModel, prepareMetadata,
            opaqueCalls, opaqueEffects, approximateElementReads, pinElementReads, stopAtFirstAbstention, prepareMetadataCallee);
        LowerProfile.Add($"method|first={LowerProfile.FirstExact}|final={result.IsExact}|attempts={LowerProfile.Attempts}",
            System.Diagnostics.Stopwatch.GetTimestamp() - start);
        return result;
    }

    internal static FrontendProgramLoweringResult LowerCandidateCore(ControlFlowGraph graph, TotalLoweringContext context,
        Func<TotalLoweringContext, bool> prepareCallee, ResolveTotalIlBody? resolveIl, CancellationToken cancellationToken,'''),
('''        var first = LowerStaged(CalleeExtension.None);
        var expanded = first;
        if (!first.IsExact)
        {
            firstOnlyRefused = true;
            var before = LowerAsBefore(CalleeExtension.None, 0);
            expanded = before.IsExact ? before : first;
        }
''','''        LowerProfile.Phase = "first";
        var first = LowerStaged(CalleeExtension.None);
        LowerProfile.FirstExact = first.IsExact;
        var expanded = first;
        if (!first.IsExact)
        {
            firstOnlyRefused = true;
            var beforeStart = System.Diagnostics.Stopwatch.GetTimestamp();
            LowerProfile.Phase = "asBefore";
            var before = LowerAsBefore(CalleeExtension.None, 0);
            LowerProfile.Add($"beforeStage|firstOnlyBound={(bound & CalleeExtension.FirstLoweringOnly) != CalleeExtension.None}|newestBound={s_newest.Any(n => (bound & n) != CalleeExtension.None)}|firstLimit={first.ConstructionLimitExceeded}|gain={before.IsExact}",
                System.Diagnostics.Stopwatch.GetTimestamp() - beforeStart);
            expanded = before.IsExact ? before : first;
        }
        LowerProfile.Phase = "tail";
'''),
('''                { return (earlier.Result, earlier.Calls); }''','''                {
                    LowerProfile.Add($"reuse|{LowerProfile.Phase}|budget={budgetScale}|refused={refused != CalleeExtension.None}", 0);
                    return (earlier.Result, earlier.Calls);
                }'''),
('''            var calls = TotalSourceCallSession.CreatePrepared(compilation, prepareCallee, resolveIl,''','''            var attemptStart = System.Diagnostics.Stopwatch.GetTimestamp();
            var calls = TotalSourceCallSession.CreatePrepared(compilation, prepareCallee, resolveIl,'''),
('''            tried.Add((effective, budgetScale, calls.BoundExtensions, lowerer.FirstAbstention, stop, recoverFallbacks, result, calls));
            return (result, calls);''','''            tried.Add((effective, budgetScale, calls.BoundExtensions, lowerer.FirstAbstention, stop, recoverFallbacks, result, calls));
            LowerProfile.Attempts++;
            LowerProfile.Add($"attempt|{LowerProfile.Phase}|budget={budgetScale}|refused={refused != CalleeExtension.None}|{(result.IsExact ? "exact" : result.ConstructionLimitExceeded ? "limit" : "abstain")}",
                System.Diagnostics.Stopwatch.GetTimestamp() - attemptStart);
            return (result, calls);'''),
])
edit('src/SharpProof.Compiler.Semantics/TotalBodyLowering.cs',[(
'''        var apiSpecs = new ApiSpecResolver(ApiSpecTable.Default).Resolve(compilation);
        var contracts = new ExternalEffectResolver(compilation, apiSpecs);
        var invocationEmission = new InvocationEmissionPolicy(compilation);
''','''        var setupStart = System.Diagnostics.Stopwatch.GetTimestamp();
        var apiSpecs = new ApiSpecResolver(ApiSpecTable.Default).Resolve(compilation);
        var contracts = new ExternalEffectResolver(compilation, apiSpecs);
        var invocationEmission = new InvocationEmissionPolicy(compilation);
        LowerProfile.Add("lowerOnce|setup", System.Diagnostics.Stopwatch.GetTimestamp() - setupStart);
''')])
edit('tests/SharpProof.Gates/Corpus/BlockerCensus.cs',[
('''        var documents = Documents.GetValue(compilation, static value => new DocumentMaps(value));
        var paths = documents.Paths;''','''        var analyzeStart = System.Diagnostics.Stopwatch.GetTimestamp();
        var documents = Documents.GetValue(compilation, static value => new DocumentMaps(value));
        var paths = documents.Paths;'''),
('''            var binding = new TotalContractBinder(compilation, context.Factory).BindTotal(context, cancellationToken: cancellationToken);
''','''            var bindStart = System.Diagnostics.Stopwatch.GetTimestamp();
            var binding = new TotalContractBinder(compilation, context.Factory).BindTotal(context, cancellationToken: cancellationToken);
            SharpProof.Frontend.LowerProfile.Add("census|bind", System.Diagnostics.Stopwatch.GetTimestamp() - bindStart);
'''),
('''            var graph = TotalSourceCallSession.CreateGraph(declaration, method, model, cancellationToken);
            lowering = graph == null
                ? null
                : TotalBodyLowering.Lower(compilation, graph, context, cancellationToken, opaqueCalls: true, stopAtFirstAbstention: false);''','''            var graphStart = System.Diagnostics.Stopwatch.GetTimestamp();
            var graph = TotalSourceCallSession.CreateGraph(declaration, method, model, cancellationToken);
            SharpProof.Frontend.LowerProfile.Add("census|graph", System.Diagnostics.Stopwatch.GetTimestamp() - graphStart);
            var lowerStart = System.Diagnostics.Stopwatch.GetTimestamp();
            lowering = graph == null
                ? null
                : TotalBodyLowering.Lower(compilation, graph, context, cancellationToken, opaqueCalls: true, stopAtFirstAbstention: false);
            SharpProof.Frontend.LowerProfile.Add("census|lower", System.Diagnostics.Stopwatch.GetTimestamp() - lowerStart);'''),
('''        var abstentions = lowering.Abstentions;
        if (lowering.ConstructionLimitExceeded)''','''        SharpProof.Frontend.LowerProfile.Add("census|total-before-describe", System.Diagnostics.Stopwatch.GetTimestamp() - analyzeStart);
        var abstentions = lowering.Abstentions;
        if (lowering.ConstructionLimitExceeded)'''),
])
print('applied')
