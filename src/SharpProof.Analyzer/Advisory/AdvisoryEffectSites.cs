namespace SharpProof.Analyzer;

internal enum AdvisoryEffectSiteKind
{
    Allocation,
    Write,
    Read,
    Lock,
    Call,
    Throw
}

// One effect site of a lowered body. A throw escapes when the exceptional
// exit is reachable from it; a caught one still constructs its exception.
internal sealed record AdvisoryEffectSite(AdvisoryEffectSiteKind Kind, Location Location)
{
    internal IrWriteRegion Region { get; init; }
    internal IrOpaqueCallEffects Effects { get; init; }
    internal IrExceptionKind Exception { get; init; }
    internal bool Escapes { get; init; }
    // A static field read reads ambient state.
    internal bool Static { get; init; }
    // An explicit throw's static type and its bases.
    internal ImmutableArray<string> ThrownTypes { get; init; } = [];
    public Location Location { get; init; } = Location ?? throw new System.ArgumentNullException(nameof(Location));
}

internal sealed record AdvisoryEffectAnalysis(ImmutableArray<AdvisoryEffectSite> Sites, string? Gap)
{
    // False when a callee's type initialization writes mutable static state
    // the body does not model; the worker then has no complete effect
    // summary at entry.
    internal bool SourceInitializationEffectsComplete { get; init; } = true;
    internal bool SourceInitializationAllocates { get; init; }
    public ImmutableArray<AdvisoryEffectSite> Sites { get; init; } = Sites.IsDefault ? throw new System.ArgumentException("Array must be initialized.", nameof(Sites)) : Sites;
}

// The effect sites of the same Total IR body the worker verifies, found by
// graph reachability alone. A site this pass does not report cannot be
// reached, but a reported site may be infeasible: only Z3 proves an effect
// claim.
internal static class AdvisoryEffectSites
{
    internal static AdvisoryEffectAnalysis Analyze(CSharpCompilation compilation, IMethodSymbol method,
        SyntaxNode declaration, CancellationToken cancellationToken)
    {
        compilation = RepositoryParameterGuard.NotNull(compilation, nameof(compilation));
        declaration = RepositoryParameterGuard.NotNull(declaration, nameof(declaration));
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        var (body, gap) = AdvisoryLowering.Lower(compilation, method, declaration, cancellationToken);
        if (body == null)
        { return Gap(gap ?? throw new System.InvalidOperationException("Lowering returned no body and no gap reason.")); }
        return Analyze(body.Program, body.Locate, method.Locations.FirstOrDefault() ?? Location.None, cancellationToken) with
        {
            SourceInitializationEffectsComplete = body.Lowering.SourceInitializationEffectsComplete,
            SourceInitializationAllocates = body.Lowering.SourceInitializationAllocates
        };
    }

    internal static AdvisoryEffectAnalysis Analyze(IrProgram program, Func<OperationId, Location?> locate,
        Location fallback, CancellationToken cancellationToken)
    {
        fallback = RepositoryParameterGuard.NotNull(fallback, nameof(fallback));
        locate = RepositoryParameterGuard.NotNull(locate, nameof(locate));
        program = RepositoryParameterGuard.NotNull(program, nameof(program));
        var reachable = Reachable(program, [program.Entry]);
        var escapes = Escaping(program);
        var factory = program.Factory;
        var sequenceReaders = IrSequenceReads.Readers(program, cancellationToken);
        var sites = ImmutableArray.CreateBuilder<AdvisoryEffectSite>();
        foreach (var block in program.Blocks.Where(block => reachable.Contains(block.Id)))
        {
            foreach (var instruction in block.Instructions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var location = locate(instruction.Operation) ?? fallback;
                if (sequenceReaders.Contains(instruction.Id))
                { sites.Add(new(AdvisoryEffectSiteKind.Read, location)); }
                switch (instruction)
                {
                    case IrAllocationInstruction:
                        sites.Add(new(AdvisoryEffectSiteKind.Allocation, location));
                        break;
                    case IrWriteInstruction write:
                        sites.Add(new(AdvisoryEffectSiteKind.Write, location)
                        { Region = IrWriteSites.IsObservable(factory, write) ? write.Region : IrWriteRegion.Local });
                        break;
                    case IrLockInstruction:
                        sites.Add(new(AdvisoryEffectSiteKind.Lock, location));
                        break;
                    case IrCallInstruction { Receiver: null, Target: null } call:
                        sites.Add(new(AdvisoryEffectSiteKind.Call, location) { Effects = IrOpaqueCallSite.Effects(factory, call.Operation) });
                        break;
                    case IrHavocInstruction { Origin: IrHavocOrigin.Approximation } havoc when IrOperationSites.ReadsState(factory, havoc.Operation):
                        sites.Add(new(AdvisoryEffectSiteKind.Read, location)
                        { Static = IrOperationSites.ReadsStaticField(factory, havoc.Operation) });
                        break;
                    case IrThrowInstruction thrown:
                        sites.Add(new(AdvisoryEffectSiteKind.Throw, location)
                        {
                            Exception = thrown.ExceptionKind,
                            Escapes = escapes.Contains(thrown.Target),
                            ThrownTypes = IrOperationSites.ThrownTypes(factory, thrown.Operation)
                        });
                        break;
                }
            }
        }
        return new(sites.ToImmutable(), null);
    }

    private static AdvisoryEffectAnalysis Gap(string reason)
    { return new([], reason); }

    private static HashSet<IrBlockId> Reachable(IrProgram program, IEnumerable<IrBlockId> roots)
    {
        var reachable = new HashSet<IrBlockId>();
        var pending = new Stack<IrBlockId>();
        foreach (var root in roots)
        { pending.Push(root); }
        while (pending.Count != 0)
        {
            var current = pending.Pop();
            if (!reachable.Add(current))
            { continue; }
            foreach (var successor in Successors(program.GetBlock(current)))
            { pending.Push(successor); }
        }
        return reachable;
    }

    private static HashSet<IrBlockId> Escaping(IrProgram program)
    {
        // A new throw replaces the pending exception. Its own target is
        // checked independently, including when the handler rethrows.
        var predecessors = new Dictionary<IrBlockId, List<IrBlockId>>();
        var pending = new Stack<IrBlockId>();
        foreach (var block in program.Blocks)
        {
            var terminator = block.Instructions.LastOrDefault();
            if (terminator is IrExceptionalExitInstruction)
            { pending.Push(block.Id); }
            if (terminator is IrThrowInstruction)
            { continue; }
            foreach (var successor in Successors(block))
            {
                var target = successor.IsDefault ? throw new ArgumentOutOfRangeException(nameof(program)) : successor;
                if (!predecessors.TryGetValue(target, out var list))
                { predecessors.Add(target, list = []); }
                list.Add(block.Id);
            }
        }
        var escaping = new HashSet<IrBlockId>();
        while (pending.Count != 0)
        {
            var current = pending.Pop();
            if (!escaping.Add(current))
            { continue; }
            if (predecessors.TryGetValue(current, out var list))
            {
                foreach (var predecessor in list)
                { pending.Push(predecessor); }
            }
        }
        return escaping;
    }

    private static IEnumerable<IrBlockId> Successors(IrBasicBlock block)
    {
        return block.Instructions.LastOrDefault() switch
        {
            IrGotoInstruction go => [go.Target],
            IrBranchInstruction branch => [branch.WhenTrue, branch.WhenFalse],
            IrThrowInstruction thrown => [thrown.Target],
            _ => []
        };
    }
}
