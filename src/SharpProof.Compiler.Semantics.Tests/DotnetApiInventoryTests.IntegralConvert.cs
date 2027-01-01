using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using System.Reflection;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
using SharpProof.Frontend;
using SharpProof.Ir;

namespace SharpProof.Compiler.Semantics.Test;

public sealed partial class DotnetApiInventoryTests
{
    private static bool CheckIntegralConversionIntrinsic(CSharpCompilation references, string api, bool wrongClaim)
    {
        ArgumentNullException.ThrowIfNull(references);
        ArgumentNullException.ThrowIfNull(api);
        const string prefix = "M:System.Convert.";
        var separator = api.IndexOf('(', StringComparison.Ordinal);
        var name = api.Substring(prefix.Length, separator - prefix.Length);
        var source = Type.GetType(api.Substring(separator + 1).TrimEnd(')'), throwOnError: true)!;
        var method = typeof(Convert).GetMethod(name, [source])!;
        var target = method.ReturnType;
        var tree = CSharpSyntaxTree.ParseText(
            "public static class Probe { public static " + target.FullName + " Check(" + source.FullName
                + " input) { return System.Convert." + name + "(value: input); } }"
        );
        var compilation = references.AddSyntaxTrees(tree);
        if (compilation.GetDiagnostics().Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
        {
            return false;
        }
        var syntax = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Single();
        var model = compilation.GetSemanticModel(tree);
        var invocation = (IInvocationOperation)
            model.GetOperation(syntax.Body!.Statements.OfType<ReturnStatementSyntax>().Single().Expression!)!;
        if (invocation.TargetMethod.GetDocumentationCommentId() != api)
        {
            return false;
        }
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, model.GetDeclaredSymbol(syntax)!);
        var lowered = RoslynProgramLowering.LowerCandidate(
            ControlFlowGraph.Create(syntax, model)!,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );
        if (!lowered.IsExact)
        {
            return false;
        }

        var parameter = context.Parameters.Single().Entry;
        var sourceType = factory.GetVariableInfo(parameter).Type;
        var primitive = invocation.TargetMethod.Parameters[0].Type.SpecialType.ToString();
        var (sourceMin, sourceMax) = IntegralBounds(source);
        var (targetMin, targetMax) = IntegralBounds(target);
        var signed = targetMin.Sign < 0;
        var width = targetMax.GetBitLength() + (signed ? 1 : 0);
        var edges = new[] { sourceMin, BigInteger.Zero, sourceMax, targetMin - 1, targetMin, targetMax, targetMax + 1 };
        if (source == typeof(char))
        {
            edges = [.. edges, 55296];
        }
        foreach (var number in edges.Where(value => value >= sourceMin && value <= sourceMax).Distinct())
        {
            var input = source == typeof(bool) ? factory.CreateBooleanValue(!number.IsZero)
                : number > long.MaxValue ? factory.CreateIntegerValue(sourceType, (ulong)number)
                : factory.CreateIntegerValue(sourceType, (long)number);
            var options = new IrProgramReplayOptions(request =>
            {
                ArgumentNullException.ThrowIfNull(request);
                if (request.Origin != IrHavocOrigin.Approximation || factory.GetVariableInfo(request.Variable).Type != factory.BooleanType)
                {
                    return null;
                }
                var description = factory.GetOperationInfo(request.Site).Description is { } id ? factory.GetString(id) : "";
                if (description == "framework-integral-convert-overflow-ancillary" && (number < targetMin || number > targetMax))
                {
                    return factory.CreateBooleanValue(false);
                }
                if (description != "framework-integral-convert-ready:" + primitive)
                {
                    return null;
                }
                System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(Convert).TypeHandle);
                return RuntimeIntegralConvert(method, source, BigInteger.Zero).IsZero ? factory.CreateBooleanValue(false) : null;
            });
            var inputs = ImmutableDictionary<IrVarId, IrValue>.Empty.Add(parameter, input);
            var result = new IrProgramInterpreter(factory).Execute(lowered.Program, inputs, 5000, options);
            if (!result.ConsumedApproximation)
            {
                return false;
            }
            try
            {
                var expected = RuntimeIntegralConvert(method, source, number);
                if (
                    result.Status != IrProgramExecutionStatus.Returned
                    || result.ReturnValue!.IntegerNumericValue != expected + (wrongClaim ? 1 : 0)
                    || factory.GetTypeInfo(result.ReturnValue.Type).Width != width
                    || factory.GetTypeInfo(result.ReturnValue.Type).Signed != signed
                )
                {
                    return false;
                }
            }
            catch (TargetInvocationException exception) when (exception.InnerException is OverflowException)
            {
                if (result.Exception?.Kind != IrExceptionKind.Overflow)
                {
                    return false;
                }
            }
        }
        return true;
    }

    private static (BigInteger Minimum, BigInteger Maximum) IntegralBounds(Type type)
    {
        ArgumentNullException.ThrowIfNull(type);
        return type == typeof(bool) ? (BigInteger.Zero, BigInteger.One)
            : (IntegralNumber(type.GetField(nameof(int.MinValue))!.GetValue(null)!),
                IntegralNumber(type.GetField(nameof(int.MaxValue))!.GetValue(null)!));
    }

    private static BigInteger RuntimeIntegralConvert(MethodInfo method, Type source, BigInteger value)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(source);
        object argument = source == typeof(bool) ? !value.IsZero
            : source == typeof(char) ? (char)(ushort)value
            : Convert.ChangeType(value.ToString(CultureInfo.InvariantCulture), source, CultureInfo.InvariantCulture);
        return IntegralNumber(method.Invoke(null, [argument])!);
    }

    private static BigInteger IntegralNumber(object value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return value is ulong unsigned ? new BigInteger(unsigned) : new BigInteger(Convert.ToInt64(value, CultureInfo.InvariantCulture));
    }
}
