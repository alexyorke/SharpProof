using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// Compilation-only counterpart to TypedProgramSubject for lowering tests that never call Invoke:
// skips PE emission, collectible AssemblyLoadContext creation/unload, and caches base compilations
// for repeated additionalSource strings.
internal sealed class LoweringOnlySubject
{
    private static readonly ConcurrentDictionary<string, CSharpCompilation> BaseCompilationCache = new(StringComparer.Ordinal);

    private LoweringOnlySubject(string source, Compilation compilation, ControlFlowGraph graph, TotalLoweringContext context)
    {
        Source = source;
        Compilation = compilation;
        Graph = graph;
        Context = context;
    }

    internal string Source { get; }

    internal Compilation Compilation { get; }
    internal ControlFlowGraph Graph { get; }
    internal TotalLoweringContext Context { get; }
    internal IrFactory Factory => Context.Factory;

    internal static LoweringOnlySubject Create(
        string members,
        string additionalSource = "",
        bool admitsAsync = false,
        LanguageVersion languageVersion = LanguageVersion.CSharp12,
        bool admitsUnknownCalls = false,
        OptimizationLevel optimization = OptimizationLevel.Release,
        bool combineTrees = false
    )
    {
        ArgumentNullException.ThrowIfNull(members);
        ArgumentNullException.ThrowIfNull(additionalSource);

        var parseOptions = new CSharpParseOptions(languageVersion);
        var subjectSource = FrontendTestHelpers.WrapSubjectMembers("public static " + members);
        SyntaxTree subjectTree;
        CSharpCompilation compilation;
        if (additionalSource.Length == 0 || combineTrees)
        {
            subjectSource += additionalSource;
            subjectTree = CSharpSyntaxTree.ParseText(subjectSource, parseOptions, "typed.cs");
            compilation = CSharpCompilation.Create(
                "TypedSubject",
                [subjectTree],
                TestMetadataReferences.Platform,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: optimization)
            );
        }
        else
        {
            subjectTree = CSharpSyntaxTree.ParseText(subjectSource, parseOptions, "typed.cs");
            var baseKey = $"{(int)languageVersion}|{(int)optimization}|{additionalSource}";
            var baseCompilation = BaseCompilationCache.GetOrAdd(
                baseKey,
                static (_, state) =>
                    CSharpCompilation.Create(
                        "TypedSubject",
                        [CSharpSyntaxTree.ParseText(state.Source, state.ParseOptions, "shared.cs")],
                        TestMetadataReferences.Platform,
                        new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: state.Optimization)
                    ),
                (Source: additionalSource, ParseOptions: parseOptions, Optimization: optimization)
            );
            compilation = baseCompilation.AddSyntaxTrees(subjectTree);
        }

        CompilationAssert.NoErrors(compilation);
        var syntax = subjectTree
            .GetRoot()
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == "Target");
        var model = compilation.GetSemanticModel(subjectTree);
        var context = new TotalLoweringContext(new IrFactory(), (IMethodSymbol)model.GetDeclaredSymbol(syntax)!)
        {
            AdmitsAsync = admitsAsync,
            AdmitsUnknownInitializerCalls = admitsUnknownCalls,
        };
        return new(subjectSource, compilation, ControlFlowGraph.Create(syntax, model)!, context);
    }

    internal FrontendProgramLoweringResult LowerSourceCalls(bool arrayModels = false, bool opaqueCalls = false)
    {
        return RoslynProgramLowering.LowerCandidate(
            Graph,
            Context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            arrayModels ? ResolveArrayEmpty : null,
            opaqueCalls: opaqueCalls
        );

        TotalScalarCallModel? ResolveArrayEmpty(IMethodSymbol method)
        {
            ArgumentNullException.ThrowIfNull(method);
            return
                method.IsStatic
                && method.ContainingType.SpecialType == SpecialType.System_Array
                && method.Name == "Empty"
                && method.Arity == 1
                && method.Parameters.IsEmpty
                && CSharpOperationSemantics.IsVectorValue(method.ReturnType)
                ? new(0, _ => CSharpOperationSemantics.ArrayEmpty(Factory, new RoslynTypeMapper(Factory).GetTypeId(method.ReturnType)))
                : null;
        }
    }
}
