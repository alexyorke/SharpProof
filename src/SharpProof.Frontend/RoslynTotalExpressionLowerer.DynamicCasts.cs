using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using SharpProof.Ir;

namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private const string InterfaceCastMember = "interface-cast";

    private bool AsksObject(IOperation? value, ITypeSymbol? source, ITypeSymbol? target)
    {
        if (source == null || target == null || !CSharpOperationSemantics.MayBeInterface(_context.SpecializeSourceType(target)!))
        { return false; }
        var held = _context.SpecializeSourceType(source)!;
        return (value == null ? CSharpOperationSemantics.MayCastDynamically(held) : CSharpOperationSemantics.MayCastDynamically(value, held)) &&
            !(_context.Compilation is Microsoft.CodeAnalysis.CSharp.CSharpCompilation csharp &&
                Microsoft.CodeAnalysis.CSharp.CSharpExtensions.ClassifyConversion(csharp, source, target).IsImplicit);
    }

    private bool StoreAsksObject(ITypeSymbol element, IOperation value, bool exactArray)
    {
        element = _context.SpecializeSourceType(element)!;
        return (CSharpOperationSemantics.MayBeInterface(element) || !exactArray && element.SpecialType == SpecialType.System_Object) &&
            value.Type is { } type && CSharpOperationSemantics.MayCastDynamically(value, _context.SpecializeSourceType(type));
    }

    private bool CollectionStoreAsksObject(IMethodSymbol method, IOperation? assigned, ImmutableArray<IArgumentOperation> arguments)
    {
        return method.Name is "Add" or "Insert" or "Push" or "Enqueue" or "set_Item" &&
            StoreAsksObject(method.ContainingType.TypeArguments[0],
                assigned ?? arguments.Single(argument => argument.Parameter!.Ordinal == method.Parameters.Length - 1).Value, exactArray: true);
    }

    private IrBlockId AskObject(IOperation operation, IrTerm value, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var site = _context.Site(operation);
        IrTerm may = Unknown(operation, block);
        if (_factory.GetTypeInfo(value.Type).Kind is IrTypeKind.Reference or IrTypeKind.String or IrTypeKind.Sequence)
        { may = And(_factory.Binary(IrBinaryOperator.NotEqual, value, _factory.Null(value.Type)), may); }
        var ask = _builder!.CreateBlock("interface-cast:ask");
        var join = _builder.CreateBlock("interface-cast:continued");
        _builder.Branch(block, site, may, ask, join);
        _builder.Goto(EmitUnknownRuntimeCall(operation, value, null, ask, InterfaceCastMember).Continuation, site, join);
        return join;
    }

    private IrTerm AskedTest(IOperation operation, IrTerm value, ref IrBlockId block)
    {
        block = AskObject(operation, value, block);
        return And(_factory.Binary(IrBinaryOperator.NotEqual, value, _factory.Null(value.Type)), Unknown(operation, block));
    }
}
