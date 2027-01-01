using System.Collections.Immutable;
using Microsoft.CodeAnalysis.Operations;
using SharpProof.Frontend;
using SharpProof.Ir;

namespace SharpProof.Compiler.Semantics.Test;

public sealed partial class DotnetApiInventoryTests
{
    private static readonly ImmutableArray<(string? Left, string? Right)> EqualityEdges =
    [
        ("same", "same"),
        ("left", "right"),
        ("", ""),
        (null, null),
        (null, "value"),
        ("value", null),
        ("a\0b", "a\0b"),
        ("\u00e9", "e"),
    ];

    private static void AssertIntrinsicBehavior(CSharpCompilation compilation, ImmutableArray<DotnetApiInventory.Row> inventory)
    {
        foreach (var row in inventory)
        {
            if (!row.Evidence.Contains("intrinsic=", StringComparison.Ordinal))
            {
                continue;
            }

            if (row.Evidence.Contains("intrinsic=guarded-exception-message-construction", StringComparison.Ordinal))
            {
                var resource = row.Evidence.Contains("intrinsic=guarded-exception-resource-synchronization", StringComparison.Ordinal);
                Assert.That(
                    CheckExceptionMessageIntrinsic(compilation, row.Id, false)
                        && (!resource || CheckExceptionMessageIntrinsic(compilation, row.Id, false, resourceOnly: true)),
                    Is.True,
                    row.Id
                );
                Assert.That(
                    CheckExceptionMessageIntrinsic(compilation, row.Id, true)
                        || resource && CheckExceptionMessageIntrinsic(compilation, row.Id, true, resourceOnly: true),
                    Is.False,
                    row.Id
                );
                continue;
            }

            if (row.Evidence.Contains("intrinsic=guarded-exception-resource-synchronization", StringComparison.Ordinal))
            {
                Assert.That(CheckExceptionMessageIntrinsic(compilation, row.Id, false, resourceOnly: true), Is.True, row.Id);
                Assert.That(CheckExceptionMessageIntrinsic(compilation, row.Id, true, resourceOnly: true), Is.False, row.Id);
                continue;
            }

            if (row.Evidence.Contains("intrinsic=typed-sz-array-clear-state", StringComparison.Ordinal))
            {
                Assert.That(CheckArrayClearIntrinsic(compilation, row.Id, false), Is.True, row.Id);
                Assert.That(CheckArrayClearIntrinsic(compilation, row.Id, true), Is.False, row.Id);
                continue;
            }

            if (row.Evidence.Contains("intrinsic=checked-integral-conversion", StringComparison.Ordinal))
            {
                Assert.That(CheckIntegralConversionIntrinsic(compilation, row.Id, false), Is.True, row.Id);
                Assert.That(CheckIntegralConversionIntrinsic(compilation, row.Id, true), Is.False, row.Id);
                continue;
            }

            if (row.Evidence.Contains("intrinsic=object-reference-identity", StringComparison.Ordinal))
            {
                Assert.That(CheckReferenceIdentityIntrinsic(compilation, false), Is.True, row.Id);
                Assert.That(CheckReferenceIdentityIntrinsic(compilation, true), Is.False, row.Id);
                continue;
            }

            if (row.Evidence.Contains("intrinsic=constrained-integer-comparable", StringComparison.Ordinal))
            {
                Assert.That(CheckConstrainedComparableIntrinsic(compilation, false), Is.True, row.Id);
                Assert.That(CheckConstrainedComparableIntrinsic(compilation, true), Is.False, row.Id);
                continue;
            }

            if (row.Evidence.Contains("intrinsic=default-comparer-cached-value", StringComparison.Ordinal))
            {
                Assert.That(CheckDefaultComparerValueIntrinsic(compilation, false), Is.True, row.Id);
                Assert.That(CheckDefaultComparerValueIntrinsic(compilation, true), Is.False, row.Id);
                continue;
            }

            if (
                row.Evidence.Contains("intrinsic=integer-comparison", StringComparison.Ordinal)
                || row.Evidence.Contains("intrinsic=default-integer-comparer-only", StringComparison.Ordinal)
            )
            {
                Assert.That(CheckIntegerComparisonIntrinsic(compilation, row.Id, false), Is.True, row.Id);
                Assert.That(CheckIntegerComparisonIntrinsic(compilation, row.Id, true), Is.False, row.Id);
                continue;
            }

            if (row.Evidence.Contains("intrinsic=fresh-default-integer-key-dictionary-state", StringComparison.Ordinal))
            {
                var genericKeys = row.Evidence.Contains("intrinsic=fresh-default-dictionary-construction-state", StringComparison.Ordinal);
                var constructorOrigin = row.Evidence.Contains("intrinsic=constructor-origin-dictionary-state", StringComparison.Ordinal);
                var opaqueStorage = row.Evidence.Contains("intrinsic=opaque-dictionary-value-storage", StringComparison.Ordinal);
                var capacity = row.Evidence.Contains("intrinsic=capacity-dictionary-construction-state", StringComparison.Ordinal);
                var opaqueState =
                    row.Id
                    is "M:System.Collections.Generic.Dictionary`2.#ctor"
                        or "M:System.Collections.Generic.Dictionary`2.#ctor(System.Int32)"
                        or "M:System.Collections.Generic.Dictionary`2.ContainsKey(`0)"
                        or "P:System.Collections.Generic.Dictionary`2.Count";
                Assert.That(
                    (
                        !capacity
                        || CheckDictionaryStateIntrinsic(compilation, false, capacity: true)
                            && CheckDictionaryStateIntrinsic(compilation, false, opaqueValues: true, capacity: true)
                            && CheckDictionaryStateIntrinsic(compilation, false, genericKeys: true, capacity: true)
                            && CheckDictionaryStateIntrinsic(compilation, false, sourceParameters: true, capacity: true)
                    )
                        && CheckDictionaryStateIntrinsic(compilation, false)
                        && CheckDictionaryStateIntrinsic(compilation, false, referenceValues: true)
                        && (!opaqueState || CheckDictionaryStateIntrinsic(compilation, false, opaqueValues: true))
                        && (!genericKeys || CheckDictionaryStateIntrinsic(compilation, false, genericKeys: true))
                        && (
                            !constructorOrigin
                            || CheckDictionaryStateIntrinsic(compilation, false, sourceParameters: true)
                                && CheckDictionaryStateIntrinsic(compilation, false, referenceValues: true, sourceParameters: true)
                        )
                        && (
                            !opaqueStorage
                            || CheckOpaqueDictionaryStorageIntrinsic(compilation, false)
                                && CheckOpaqueDictionaryStorageIntrinsic(compilation, false, direct: true)
                        ),
                    Is.True,
                    row.Id
                );
                Assert.That(
                    capacity && CheckDictionaryStateIntrinsic(compilation, true, capacity: true)
                        || CheckDictionaryStateIntrinsic(compilation, true)
                        || CheckDictionaryStateIntrinsic(compilation, true, referenceValues: true)
                        || opaqueState && CheckDictionaryStateIntrinsic(compilation, true, opaqueValues: true)
                        || genericKeys && CheckDictionaryStateIntrinsic(compilation, true, genericKeys: true)
                        || constructorOrigin
                            && (
                                CheckDictionaryStateIntrinsic(compilation, true, sourceParameters: true)
                                || CheckDictionaryStateIntrinsic(compilation, true, referenceValues: true, sourceParameters: true)
                            )
                        || opaqueStorage
                            && (
                                CheckOpaqueDictionaryStorageIntrinsic(compilation, true)
                                || CheckOpaqueDictionaryStorageIntrinsic(compilation, true, direct: true)
                            ),
                    Is.False,
                    row.Id
                );
                continue;
            }

            if (row.Evidence.Contains("intrinsic=list-insertion-range-state", StringComparison.Ordinal))
            {
                Assert.That(
                    CheckListRangeIntrinsic(compilation, row.Id, false)
                        && CheckListRangeIntrinsic(compilation, row.Id, false, referenceValues: true)
                        && CheckOpaqueListStorageIntrinsic(compilation, false, rangeMethod: row.Id),
                    Is.True,
                    row.Id
                );
                Assert.That(
                    CheckListRangeIntrinsic(compilation, row.Id, true)
                        || CheckListRangeIntrinsic(compilation, row.Id, true, referenceValues: true)
                        || CheckOpaqueListStorageIntrinsic(compilation, true, rangeMethod: row.Id),
                    Is.False,
                    row.Id
                );
                continue;
            }
            if (row.Evidence.Contains("intrinsic=concrete-stack-state", StringComparison.Ordinal))
            {
                Assert.That(
                    CheckStackStateIntrinsic(compilation, false)
                        && CheckStackStateIntrinsic(compilation, false, incoming: true)
                        && CheckStackStateIntrinsic(compilation, false, opaque: true),
                    Is.True,
                    row.Id
                );
                Assert.That(
                    CheckStackStateIntrinsic(compilation, true)
                        || CheckStackStateIntrinsic(compilation, true, incoming: true)
                        || CheckStackStateIntrinsic(compilation, true, opaque: true),
                    Is.False,
                    row.Id
                );
                continue;
            }
            if (row.Evidence.Contains("intrinsic=concrete-queue-state", StringComparison.Ordinal))
            {
                Assert.That(CheckQueueStateIntrinsic(compilation, false), Is.True, row.Id);
                Assert.That(CheckQueueStateIntrinsic(compilation, true), Is.False, row.Id);
                continue;
            }
            if (row.Evidence.Contains("intrinsic=default-primitive-hash-set-state", StringComparison.Ordinal))
            {
                Assert.That(CheckHashSetStateIntrinsic(compilation, false), Is.True, row.Id);
                Assert.That(CheckHashSetStateIntrinsic(compilation, true), Is.False, row.Id);
                continue;
            }

            if (row.Evidence.Contains("intrinsic=fresh-list-state", StringComparison.Ordinal))
            {
                var arrays = row.Evidence.Contains("intrinsic=scalar-array-backed-interface", StringComparison.Ordinal);
                var nonnegative = row.Evidence.Contains("intrinsic=concrete-count-nonnegative", StringComparison.Ordinal);
                var empty =
                    row.Id
                    is "M:System.Collections.Generic.List`1.#ctor"
                        or "P:System.Collections.Generic.List`1.Count"
                        or "P:System.Collections.Generic.ICollection`1.Count";
                var incoming = row.Evidence.Contains("intrinsic=concrete-list-state", StringComparison.Ordinal);
                var opaqueStorage = row.Evidence.Contains("intrinsic=opaque-list-value-storage", StringComparison.Ordinal);
                var hashSetInterface = row.Evidence.Contains("intrinsic=default-hash-set-interface-state", StringComparison.Ordinal);
                Assert.That(
                    (!hashSetInterface || CheckHashSetStateIntrinsic(compilation, false, throughInterface: true))
                        && CheckListStateIntrinsic(compilation, false)
                        && CheckListStateIntrinsic(compilation, false, referenceValues: true)
                        && CheckListStateIntrinsic(compilation, false, sourceParameters: true)
                        && CheckListStateIntrinsic(compilation, false, referenceValues: true, sourceParameters: true)
                        && (!empty || CheckListStateIntrinsic(compilation, false, opaqueValues: true))
                        && (!incoming || CheckListStateIntrinsic(compilation, false, incoming: true))
                        && (
                            !opaqueStorage
                            || CheckOpaqueListStorageIntrinsic(compilation, false)
                                && CheckOpaqueListStorageIntrinsic(compilation, false, direct: true)
                        )
                        && (!arrays || CheckInterfaceArrayIntrinsic(compilation, row.Id, false))
                        && (!nonnegative || CheckCountInvariant(row.Id, false)),
                    Is.True,
                    row.Id
                );
                Assert.That(
                    hashSetInterface && CheckHashSetStateIntrinsic(compilation, true, throughInterface: true)
                        || CheckListStateIntrinsic(compilation, true)
                        || CheckListStateIntrinsic(compilation, true, referenceValues: true)
                        || CheckListStateIntrinsic(compilation, true, sourceParameters: true)
                        || CheckListStateIntrinsic(compilation, true, referenceValues: true, sourceParameters: true)
                        || empty && CheckListStateIntrinsic(compilation, true, opaqueValues: true)
                        || incoming && CheckListStateIntrinsic(compilation, true, incoming: true)
                        || opaqueStorage
                            && (
                                CheckOpaqueListStorageIntrinsic(compilation, true)
                                || CheckOpaqueListStorageIntrinsic(compilation, true, direct: true)
                            )
                        || arrays && CheckInterfaceArrayIntrinsic(compilation, row.Id, true)
                        || nonnegative && CheckCountInvariant(row.Id, true),
                    Is.False,
                    row.Id
                );
                continue;
            }

            if (row.Evidence.Contains("intrinsic=default-hash-set-interface-state", StringComparison.Ordinal))
            {
                Assert.That(CheckHashSetStateIntrinsic(compilation, false, throughInterface: true), Is.True, row.Id);
                Assert.That(CheckHashSetStateIntrinsic(compilation, true, throughInterface: true), Is.False, row.Id);
                continue;
            }
            if (row.Evidence.Contains("intrinsic=concrete-count-nonnegative", StringComparison.Ordinal))
            {
                Assert.That(CheckCountInvariant(row.Id, false), Is.True, row.Id);
                Assert.That(CheckCountInvariant(row.Id, true), Is.False, row.Id);
                continue;
            }

            if (row.Evidence.Contains("intrinsic=scalar-array-backed-interface", StringComparison.Ordinal))
            {
                Assert.That(CheckInterfaceArrayIntrinsic(compilation, row.Id, false), Is.True, row.Id);
                Assert.That(CheckInterfaceArrayIntrinsic(compilation, row.Id, true), Is.False, row.Id);
                continue;
            }

            var instance = row.Id switch
            {
                "M:System.String.Equals(System.String,System.String)" => false,
                "M:System.String.Equals(System.String)" => true,
                _ => (bool?)null,
            };
            if (instance.HasValue)
            {
                Assert.That(CheckEqualityIntrinsic(compilation, instance.Value, false), Is.True, row.Id);
                Assert.That(CheckEqualityIntrinsic(compilation, instance.Value, true), Is.False, row.Id);
            }
        }
    }

    private static bool CheckReferenceIdentityIntrinsic(CSharpCompilation references, bool wrongClaim)
    {
        ArgumentNullException.ThrowIfNull(references);
        var tree = CSharpSyntaxTree.ParseText(
            "public static class Probe { public static bool Check(object a, object b) => object.ReferenceEquals(objB: b, objA: a); }"
        );
        var compilation = references.AddSyntaxTrees(tree);
        if (compilation.GetDiagnostics().Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
        {
            return false;
        }
        var syntax = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Single();
        var model = compilation.GetSemanticModel(tree);
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, model.GetDeclaredSymbol(syntax)!);
        var lowered = new RoslynTotalExpressionLowerer(context).LowerClause(
            (IInvocationOperation)model.GetOperation(syntax.ExpressionBody!.Expression)!
        );
        if (!lowered.Classification.IsExact)
        {
            return false;
        }
        object first = new object(),
            second = new object();
        foreach (
            var (left, right) in ImmutableArray.Create<(object? Left, object? Right)>(
                (null, null),
                (null, first),
                (first, null),
                (first, first),
                (first, second)
            )
        )
        {
            var inputBuilder = ImmutableDictionary.CreateBuilder<ScopedIrId<IrVariableTag>, IrValue>();
            inputBuilder[context.Parameters[0].Current] =
                left == null ? factory.CreateNullValue(factory.ObjectType) : factory.CreateReferenceValue(factory.ObjectType, left);
            inputBuilder[context.Parameters[1].Current] =
                right == null ? factory.CreateNullValue(factory.ObjectType) : factory.CreateReferenceValue(factory.ObjectType, right);
            var inputs = inputBuilder.ToImmutable();
            var interpreter = new IrInterpreter(factory);
            if (
                interpreter.Evaluate(lowered.SafeCondition, inputs).Value?.Boolean != true
                || interpreter.Evaluate(lowered.Value, inputs).Value?.Boolean != (object.ReferenceEquals(left, right) ^ wrongClaim)
            )
            {
                return false;
            }
        }
        return true;
    }

    private static bool CheckEqualityIntrinsic(CSharpCompilation referenceCompilation, bool instance, bool wrongClaim)
    {
        foreach (var (left, right) in EqualityEdges)
        {
            var expectedSafe = !instance || left != null;
            var expectedValue =
                expectedSafe
                && (instance ? left!.Equals(right, StringComparison.Ordinal) : string.Equals(left, right, StringComparison.Ordinal));
            var leftLiteral = System.Text.Json.JsonSerializer.Serialize(left);
            var rightLiteral = System.Text.Json.JsonSerializer.Serialize(right);
            var expression = instance
                ? "((string?)" + leftLiteral + ").Equals((string?)" + rightLiteral + ")"
                : "string.Equals((string?)" + leftLiteral + ", (string?)" + rightLiteral + ")";
            var tree = CSharpSyntaxTree.ParseText(
                "#nullable enable\npublic static class Probe { public static bool Check() => " + expression + "; }"
            );
            var compilation = referenceCompilation.AddSyntaxTrees(tree);
            if (compilation.GetDiagnostics().Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
            {
                return false;
            }

            var syntax = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Single();
            var model = compilation.GetSemanticModel(tree);
            var target = model.GetDeclaredSymbol(syntax)!;
            var operation = model.GetOperation(syntax.ExpressionBody!.Expression) as IInvocationOperation;
            if (operation == null)
            {
                return false;
            }

            var factory = new IrFactory();
            var lowered = new RoslynTotalExpressionLowerer(new TotalLoweringContext(factory, target)).LowerClause(operation);
            if (!lowered.Classification.IsExact)
            {
                return false;
            }

            var interpreter = new IrInterpreter(factory);
            var safe = interpreter.Evaluate(lowered.SafeCondition).Value;
            if (safe == null || safe.Boolean != expectedSafe)
            {
                return false;
            }

            if (expectedSafe)
            {
                var value = interpreter.Evaluate(lowered.Value).Value;
                if (value == null || value.Boolean != (expectedValue ^ wrongClaim))
                {
                    return false;
                }
            }
        }

        return true;
    }
}
