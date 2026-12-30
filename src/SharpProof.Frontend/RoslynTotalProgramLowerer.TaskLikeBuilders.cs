namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalProgramLowerer
{
    private OperationId? _taskLikeCompletion;

    private bool IsCustomTaskLikeRoot => IsAsyncRoot && _context.AdmitsAsync &&
        TotalLoweringContext.IsCustomTaskLikeClass(_context.Target);

    private IrBlockId EmitTaskLikeEntry(IrBlockId entry, IOperation body)
    {
        _taskLikeCompletion = _context.OpaqueCallSite(body, IrOpaqueCallEffects.All, "async-builder-result");
        var start = _context.OpaqueCallSite(body, IrOpaqueCallEffects.All, "async-builder-start");
        return EmitTaskLikeCall(entry, start, "async-builder-start");
    }

    private void EmitTaskLikeExit(IrBlockId block, OperationId structural, OperationId site, string name)
    {
        var completed = EmitTaskLikeCall(block, site, name);
        // SetResult, SetException and the Task getter can publish an unrelated
        // completion. The return expression has already been evaluated.
        if (_context.Result is { } result)
        {
            var published = _context.Temporary(_context.Factory.GetVariableInfo(result).Type);
            _builder.Havoc(completed, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, published);
            _builder.Assign(completed, site, result, _context.Factory.Variable(published));
            _builder.Return(completed, structural, _context.Factory.Variable(result));
        }
        else
        { _builder.Return(completed, structural, null); }
    }

    private IrBlockId EmitTaskLikeCall(IrBlockId block, OperationId site, string name)
    {
        // Builder failures can bypass the state machine's own catch handlers.
        EmitAsyncCall(block, site, name);
        var thrown = RegionBlock(name + ":throw");
        var failed = RegionBlock(name + ":exceptional-exit");
        var continued = RegionBlock(name + ":continue");
        var flag = _context.Temporary(_context.Factory.BooleanType);
        _builder.Havoc(block, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, flag);
        _builder.Branch(block, site, _context.Factory.Variable(flag), thrown, continued);
        _builder.Throw(thrown, site, IrExceptionKind.Unknown, failed);
        _builder.ExceptionalExit(failed, site);
        return continued;
    }
}
