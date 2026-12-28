using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace SharpProof.BuildTasks;

// The original sources are never edited. The opt-in target substitutes
// intermediate copies only for files containing public entry conditions.
[SuppressMessage("Performance", "CA1819", Justification = "MSBuild item lists use ITaskItem arrays.")]
public sealed class EmitRuntimeGuards : CancelableBuildTask
{
    [Required]
    public ITaskItem[] Sources { get; set; } = [];

    [Required]
    public ITaskItem[] References { get; set; } = [];

    [Required]
    public string OutputDirectory { get; set; } = string.Empty;

    [Required]
    public string CompilerDirectory { get; set; } = string.Empty;

    public string Constants { get; set; } = string.Empty;

    [Output]
    public ITaskItem[] GuardedSources { get; private set; } = [];

    protected override bool ExecuteCore(CancellationToken cancellationToken)
    {
        try
        {
            // Use the same compiler assemblies as the SDK. Loading happens
            // only in the opt-in task, independently of the verifier worker.
            var context = AssemblyLoadContext.GetLoadContext(typeof(EmitRuntimeGuards).Assembly)!;
            LoadCompiler(context, CompilerDirectory);
            return Rewrite(cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or
            InvalidOperationException or BadImageFormatException)
        {
            Log.LogError("SharpProof runtime guard generation failed. " + exception.Message);
            return false;
        }
    }

    internal static void LoadCompiler(AssemblyLoadContext context, string directory)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(directory);
        foreach (var name in new[] { "Microsoft.CodeAnalysis", "Microsoft.CodeAnalysis.CSharp" })
        {
            if (!context.Assemblies.Any(assembly => assembly.GetName().Name == name))
            { context.LoadFromAssemblyPath(Path.GetFullPath(Path.Combine(directory, name + ".dll"))); }
        }
    }

    private bool Rewrite(CancellationToken cancellationToken)
    {
        var options = new CSharpParseOptions(LanguageVersion.Preview, preprocessorSymbols:
            Constants.Split([';', ','], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        var trees = Sources.Select(item =>
        {
            var path = item.GetMetadata("FullPath");
            return CSharpSyntaxTree.ParseText(File.ReadAllText(path), options, path, Encoding.UTF8, cancellationToken);
        }).ToArray();
        var metadata = References.Select(item => MetadataReference.CreateFromFile(item.GetMetadata("FullPath")));
        var compilation = CSharpCompilation.Create("SharpProofRuntimeGuards", trees, metadata,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var contract = compilation.GetTypeByMetadataName("SharpProof.Attributes.Contract");
        if (contract is null || contract.ContainingAssembly.Name != "SharpProof.Attributes" ||
            !contract.DeclaringSyntaxReferences.IsEmpty)
        { throw new InvalidOperationException("The SharpProof contract reference is unavailable."); }
        var rewritten = new List<ITaskItem>(Sources.Length);
        for (var i = 0; i < trees.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var tree = trees[i];
            var model = SharpProof.Frontend.Host.CompilationModelProvider.GetRootSemanticModel(compilation, tree);
            var root = tree.GetRoot(cancellationToken);
            var guarded = new BoundaryRewriter(model, contract, cancellationToken).Visit(root);
            if (ReferenceEquals(guarded, root))
            { rewritten.Add(Sources[i]); continue; }
            var name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(tree.FilePath))) + ".cs";
            var path = Path.Combine(OutputDirectory, name);
            Directory.CreateDirectory(OutputDirectory);
            var content = "#line 1 " + SymbolDisplay.FormatLiteral(tree.FilePath, true) + "\n" + guarded!.ToFullString();
            if (!File.Exists(path) || File.ReadAllText(path) != content)
            {
                var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllText(temporary, content, new UTF8Encoding(false));
                    File.Move(temporary, path, true);
                }
                finally
                {
                    File.Delete(temporary);
                }
            }
            var item = new TaskItem(Sources[i]) { ItemSpec = path };
            rewritten.Add(item);
        }
        GuardedSources = rewritten.ToArray();
        return true;
    }

    private sealed class BoundaryRewriter(SemanticModel model, INamedTypeSymbol contract, CancellationToken cancellationToken)
        : CSharpSyntaxRewriter
    {
        private readonly SemanticModel _model = model ?? throw new ArgumentNullException(nameof(model));
        private readonly INamedTypeSymbol _contract = contract ?? throw new ArgumentNullException(nameof(contract));

        public override SyntaxNode? VisitMethodDeclaration(MethodDeclarationSyntax node)
        {
            ArgumentNullException.ThrowIfNull(node);
            cancellationToken.ThrowIfCancellationRequested();
            if (_model.GetDeclaredSymbol(node, cancellationToken) is not { DeclaredAccessibility: Accessibility.Public } method ||
                method.ContainingType.DeclaredAccessibility != Accessibility.Public)
            { return node; }
            var guards = new List<StatementSyntax>();
            foreach (var parameter in method.Parameters)
            {
                foreach (var attribute in parameter.GetAttributes())
                {
                    if (!SymbolEqualityComparer.Default.Equals(attribute.AttributeClass?.ContainingAssembly, _contract.ContainingAssembly))
                    { continue; }
                    var name = SyntaxFactory.IdentifierName("@" + parameter.Name);
                    ExpressionSyntax? condition = attribute.AttributeClass?.Name switch
                    {
                        "NonNullAttribute" => SyntaxFactory.IsPatternExpression(name, SyntaxFactory.ConstantPattern(
                            SyntaxFactory.LiteralExpression(SyntaxKind.NullLiteralExpression))),
                        "PositiveAttribute" => SyntaxFactory.BinaryExpression(SyntaxKind.LessThanOrEqualExpression, name,
                            SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal(0))),
                        "InRangeAttribute" when attribute.ConstructorArguments.Length == 2 &&
                            attribute.ConstructorArguments[0].Value is long minimum &&
                            attribute.ConstructorArguments[1].Value is long maximum =>
                            OutsideRange(name, minimum, maximum),
                        _ => null
                    };
                    if (condition != null)
                    { guards.Add(Guard(condition, parameter.Name)); }
                }
            }
            var body = node.Body;
            var position = 0;
            if (body != null)
            {
                foreach (var statement in body.Statements)
                {
                    if (statement is not ExpressionStatementSyntax { Expression: InvocationExpressionSyntax invocation } ||
                        _model.GetOperation(invocation, cancellationToken) is not IInvocationOperation call ||
                        !SymbolEqualityComparer.Default.Equals(call.TargetMethod.ContainingType, _contract))
                    { break; }
                    position++;
                    if (call.TargetMethod.Name != "Requires")
                    { continue; }
                    var predicate = call.Arguments.Single().Value;
                    if (!predicate.DescendantsAndSelf().All(static operation => operation is
                        IParameterReferenceOperation { Parameter.RefKind: not RefKind.Out } or ILiteralOperation or
                        IBinaryOperation { OperatorMethod: null } or IUnaryOperation { OperatorMethod: null } or
                        IConversionOperation { OperatorMethod: null } or IIsPatternOperation or IConstantPatternOperation or
                        INegatedPatternOperation or IParenthesizedOperation))
                    { throw new InvalidOperationException("Unsupported runtime precondition on " + method.Name); }
                    var condition = invocation.ArgumentList.Arguments.Single().Expression;
                    guards.Add(Guard(SyntaxFactory.PrefixUnaryExpression(SyntaxKind.LogicalNotExpression,
                        SyntaxFactory.ParenthesizedExpression(condition.WithoutTrivia())), method.Name));
                }
            }
            if (guards.Count == 0)
            { return node; }
            if (body == null && node.ExpressionBody is { } expressionBody)
            {
                var statement = method.ReturnsVoid ? (StatementSyntax)SyntaxFactory.ExpressionStatement(expressionBody.Expression) :
                    SyntaxFactory.ReturnStatement(expressionBody.Expression).NormalizeWhitespace();
                body = SyntaxFactory.Block(statement);
                node = node.WithExpressionBody(null).WithSemicolonToken(default);
            }
            if (body == null || method.IsAsync || method.ReturnsByRef || method.ReturnsByRefReadonly ||
                body.DescendantNodes().OfType<YieldStatementSyntax>().Any())
            { throw new InvalidOperationException("Unsupported guarded public method " + method.Name); }
            return node.WithBody(body.WithStatements(body.Statements.InsertRange(position, guards)));
        }

        private static BinaryExpressionSyntax OutsideRange(IdentifierNameSyntax name, long minimum, long maximum)
        {
            ArgumentNullException.ThrowIfNull(name);
            var operand = SyntaxFactory.CastExpression(SyntaxFactory.PredefinedType(SyntaxFactory.Token(SyntaxKind.DecimalKeyword)), name);
            var lower = SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal((decimal)minimum));
            var upper = SyntaxFactory.LiteralExpression(SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal((decimal)maximum));
            return SyntaxFactory.BinaryExpression(SyntaxKind.LogicalOrExpression,
                SyntaxFactory.BinaryExpression(SyntaxKind.LessThanExpression, operand, lower),
                SyntaxFactory.BinaryExpression(SyntaxKind.GreaterThanExpression, operand, upper));
        }

        private static IfStatementSyntax Guard(ExpressionSyntax condition, string name)
        {
            ArgumentNullException.ThrowIfNull(condition);
            ArgumentNullException.ThrowIfNull(name);
            var message = SyntaxFactory.LiteralExpression(SyntaxKind.StringLiteralExpression, SyntaxFactory.Literal(name));
            var type = SyntaxFactory.QualifiedName(
                SyntaxFactory.AliasQualifiedName(SyntaxFactory.IdentifierName(SyntaxFactory.Token(SyntaxKind.GlobalKeyword)),
                    SyntaxFactory.IdentifierName("System")), SyntaxFactory.IdentifierName("ArgumentException"));
            var exception = SyntaxFactory.ObjectCreationExpression(type)
                .WithArgumentList(SyntaxFactory.ArgumentList(SyntaxFactory.SingletonSeparatedList(SyntaxFactory.Argument(message))));
            return SyntaxFactory.IfStatement(condition, SyntaxFactory.ThrowStatement(exception))
                .NormalizeWhitespace().WithTrailingTrivia(SyntaxFactory.Space);
        }
    }
}
