using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace SharpProof.ConsoleLoggingAnalyzer;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class DirectConsoleWriteAnalyzer : DiagnosticAnalyzer
{
    public const string DiagnosticId = "SPLOG001";

    private static readonly DiagnosticDescriptor Rule = new(
        DiagnosticId,
        "Write terminal output through a logger",
        "Use a logger instead of calling '{0}' directly",
        "Logging",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Repository code must route console lines through a logger.");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [Rule];

    public override void Initialize(AnalysisContext context)
    {
        context = RepositoryParameterGuard.NotNull(context, nameof(context));

        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(static compilationContext =>
        {
            var console = compilationContext.Compilation.GetTypeByMetadataName("System.Console");
            if (console is null)
            {
                return;
            }

            compilationContext.RegisterOperationAction(
                operationContext => AnalyzeInvocation(operationContext, console),
                OperationKind.Invocation);
        });
    }

    private static void AnalyzeInvocation(OperationAnalysisContext context, INamedTypeSymbol console)
    {
        var invocation = (IInvocationOperation)context.Operation;
        var method = invocation.TargetMethod;
        if (method.Name is not ("WriteLine" or "WriteLineAsync"))
        {
            return;
        }

        if (!SymbolEqualityComparer.Default.Equals(method.ContainingType, console) &&
            !IsConsoleWriter(invocation.Instance, console))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            Rule, invocation.Syntax.GetLocation(), method.Name));
    }

    private static bool IsConsoleWriter(IOperation? receiver, INamedTypeSymbol console)
    {
        while (receiver is IConversionOperation conversion)
        {
            receiver = conversion.Operand;
        }

        if (receiver is IConditionalAccessInstanceOperation)
        {
            for (var parent = receiver.Parent; parent != null; parent = parent.Parent)
            {
                if (parent is IConditionalAccessOperation conditional)
                {
                    return IsConsoleWriter(conditional.Operation, console);
                }
            }
        }

        return receiver is IPropertyReferenceOperation property &&
            (property.Property.Name is "Out" or "Error") &&
            SymbolEqualityComparer.Default.Equals(property.Property.ContainingType, console);
    }
}
