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

    // Initializer expressions of a member declaration for the static-free
    // construction walk: non-static-keyword fields (variables in order,
    // null initializers skipped) and properties. Event fields are omitted
    // and const-keyword fields are included, exactly as that walk has
    // always spelled it; other walks filter differently and stay separate.
    internal static IEnumerable<ExpressionSyntax> InstanceInitializerExpressions(MemberDeclarationSyntax member) => member switch
    {
        FieldDeclarationSyntax field when !field.Modifiers.Any(SyntaxKind.StaticKeyword) =>
            field.Declaration.Variables.Select(static variable => variable.Initializer?.Value).OfType<ExpressionSyntax>(),
        PropertyDeclarationSyntax property when !property.Modifiers.Any(SyntaxKind.StaticKeyword) =>
            property.Initializer != null ? [property.Initializer.Value] : [],
        _ => []
    };

    internal static bool IsPartialPropertyDeclaration(SyntaxNode node)
    {
        return node is PropertyDeclarationSyntax property
            && property.Modifiers.Any(SyntaxKind.PartialKeyword);
    }
}
