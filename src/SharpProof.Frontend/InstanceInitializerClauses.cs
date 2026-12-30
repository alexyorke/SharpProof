using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SharpProof.Frontend;

// Shared clause extraction for the per-site instance-initializer walks
// (TypeInitialization, ClosedInitializerEvaluator, resource bounds).
// The walks themselves stay per-site: they differ in budget accounting,
// event/const inclusion, and failure granularity, so only this pure
// syntax step is unified.
internal static class InstanceInitializerClauses
{
    internal static EqualsValueClauseSyntax? MemberInitializerClause(SyntaxNode node) => node switch
    {
        VariableDeclaratorSyntax variable => variable.Initializer,
        PropertyDeclarationSyntax property => property.Initializer,
        _ => null
    };

    internal static bool IsPartialPropertyDeclaration(SyntaxNode node)
    {
        return node is PropertyDeclarationSyntax property
            && property.Modifiers.Any(SyntaxKind.PartialKeyword);
    }
}
