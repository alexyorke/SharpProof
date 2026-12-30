using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalProgramLowerer
{
    private const string AsyncTaskMember = "async-task";
    private const string AsyncFaultMember = "async-fault";
    private const string AsyncResumeMember = "async-resume";
    private const string AsyncVoidStartMember = "async-void-start";
    private const string AsyncVoidCompleteMember = "async-void-complete";
    private const string BaseFinalizerMember = "base-finalizer";
    private OperationId? _asyncVoidCompletion;
    private OperationId? _baseFinalizerSite;
    private IrMemberId? _baseFinalizerMember;
    private IrBlockId _baseFinalizerNormalExit;

    private void PrepareBaseFinalizer(IOperation body)
    {
        if (!IsRootBody() || _context.Target.MethodKind != MethodKind.Destructor ||
            !CSharpOperationSemantics.HasBaseFinalizer(_context.Target, _cancellationToken))
        { return; }
        if (_preserveSourceCall != null || _calls?.OpaqueCalls != true)
        { throw new RegionIncompleteException(FrontendAbstention.UnsupportedInvocationShape, detail: "base finalizer"); }
        _baseFinalizerSite = _context.OpaqueCallSite(body, IrOpaqueCallEffects.All, BaseFinalizerMember);
        _baseFinalizerMember = _context.Factory.GetOrCreateMember(_context.Factory.CreateIdentity(),
            _context.Factory.ObjectType, IrOpaqueCallSite.MemberName(BaseFinalizerMember),
            _context.Factory.BooleanType, true);
    }

    private bool IsAsyncBody => _context.Target.IsAsync && _context.HasScalarSignature;

    private bool IsAsyncRoot => IsAsyncBody && (_context.AdmitsAsync || _context.DetachesAsync);

    private IrBlockId EmitAsyncEntry(IrBlockId entry, IOperation body)
    {
        RepositoryParameterGuard.ThrowIfInvalid(entry.IsDefault, nameof(entry));
        body = RepositoryParameterGuard.NotNull(body, nameof(body));
        if (!IsAsyncBody)
        { return entry; }
        if (IsCustomTaskLikeRoot)
        { return EmitTaskLikeEntry(entry, body); }
        if (_context.Target.ReturnsVoid)
        {
            EmitAsyncCall(entry, body, IrOpaqueCallEffects.All, AsyncVoidStartMember);
            _asyncVoidCompletion = _context.OpaqueCallSite(body, IrOpaqueCallEffects.All, AsyncVoidCompleteMember);
            return entry;
        }
        EmitAsyncCall(entry, body, IrOpaqueCallEffects.Allocates, AsyncTaskMember);
        return entry;
    }

    private void EmitAsyncCall(IrBlockId block, IOperation site, IrOpaqueCallEffects effects, string name)
    {
        EmitAsyncCall(block, _context.OpaqueCallSite(site, effects, name), name);
    }

    private void EmitAsyncCall(IrBlockId block, OperationId site, string name)
    {
        var member = _context.Factory.GetOrCreateMember(_context.Factory.CreateIdentity(), _context.Factory.ObjectType,
            IrOpaqueCallSite.MemberName(name), _context.Factory.BooleanType, true);
        _builder.Call(block, site, null, member, null);
    }

    private void EmitRootExceptionalExit(IrBlockId block, OperationId structural, IOperation body)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RepositoryParameterGuard.ThrowIfInvalid(structural.IsDefault, nameof(structural));
        body = RepositoryParameterGuard.NotNull(body, nameof(body));
        if (_baseFinalizerSite is { } finalizerSite && _baseFinalizerMember is { } finalizerMember)
        {
            _builder.Call(block, finalizerSite, null, finalizerMember, null);
            _builder.ExceptionalExit(block, structural);
            return;
        }
        if (!IsAsyncRoot)
        {
            _builder.ExceptionalExit(block, structural);
            return;
        }
        if (IsCustomTaskLikeRoot)
        {
            EmitTaskLikeExit(block, structural, _context.OpaqueCallSite(body, IrOpaqueCallEffects.All, "async-builder-fault"),
                "async-builder-fault");
            return;
        }
        EmitAsyncCall(block, body, IrOpaqueCallEffects.All, AsyncFaultMember);
        if (_context.AdmitsAsync && !_context.Target.ReturnsVoid)
        {
            _builder.ExceptionalExit(block, structural);
            return;
        }
        Return(block, structural, _context.Result is { } result
            ? CSharpOperationSemantics.DefaultValue(_context.Factory, _context.Factory.GetVariableInfo(result).Type) : null);
    }

    private void EmitAsyncResume(IrBlockId block, IOperation site)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        EmitAsyncCall(block, site, IrOpaqueCallEffects.All & ~IrOpaqueCallEffects.Throws, AsyncResumeMember);
    }

    internal static bool MaySuspend(SyntaxNode body)
    {
        body = RepositoryParameterGuard.NotNull(body, nameof(body));
        return OwnNodes(body).Any(static node => node is AwaitExpressionSyntax or
            CommonForEachStatementSyntax { AwaitKeyword.RawKind: not 0 } or
            UsingStatementSyntax { AwaitKeyword.RawKind: not 0 } or LocalDeclarationStatementSyntax { AwaitKeyword.RawKind: not 0 });
    }

    private static IEnumerable<SyntaxNode> OwnNodes(SyntaxNode body)
    {
        return body.DescendantNodes(node => node == body || node is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax));
    }

    private TotalBodyValue? InlineAwaitedSourceCall(IInvocationOperation invocation, IrBlockId block, int depth)
    {
        invocation = RepositoryParameterGuard.NotNull(invocation, nameof(invocation));
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        return _preserveSourceCall != null || _calls == null ? null
            : ExactVirtualTarget(invocation.TargetMethod, invocation.Instance, baseCall: !invocation.IsVirtual) is { } exact
                ? InlineSourceMember(invocation, exact, invocation.Instance, invocation.Arguments, block, depth, exactTarget: true, awaited: true)
                : InlineSourceMember(invocation, invocation.TargetMethod, invocation.Instance, invocation.Arguments, block, depth, awaited: true);
    }
}
