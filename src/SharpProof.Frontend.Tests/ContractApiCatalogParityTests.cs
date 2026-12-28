using System.Collections.Immutable;
using System.Diagnostics;
using System.Reflection;
using NUnit.Framework;
using SharpProof.Attributes;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class ContractApiCatalogParityTests
{
    [Test]
    public void CatalogExactlyMatchesTheExportedContractApi()
    {
        var methods = typeof(Contract).GetMethods(
            BindingFlags.Public |
            BindingFlags.Static |
            BindingFlags.DeclaredOnly).ToImmutableArray();
        var attributes = typeof(Contract).Assembly.GetExportedTypes()
            .Where(static type =>
                !type.IsAbstract &&
                typeof(Attribute).IsAssignableFrom(type))
            .Select(static type => type.FullName)
            .OrderBy(static name => name, StringComparer.Ordinal);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                methods.Select(static method => method.Name)
                    .OrderBy(static name => name, StringComparer.Ordinal),
                Is.EqualTo(ContractApiMetadata.ContractMethodCandidateNames
                    .OrderBy(static name => name, StringComparer.Ordinal)));
            Assert.That(
                attributes,
                Is.EqualTo(ContractApiMetadata.AttributeMetadataNames
                    .OrderBy(static name => name, StringComparer.Ordinal)));
        }

        foreach (var descriptor in ContractApiMetadata.Methods)
        {
            var method = methods.Single(candidate =>
                candidate.Name == descriptor.Name);
            AssertMethodShape(method, descriptor);
            Assert.That(
                ContractApiClauseProjection.GetClauseRole(method.Name),
                Is.EqualTo(descriptor.ClauseRole),
                method.Name);
        }
    }

    [Test]
    public void CatalogAttributeMetadataMatchesDeclarations()
    {
        foreach (var descriptor in ContractApiMetadata.Attributes)
        {
            var attributeType = typeof(Contract).Assembly.GetType(
                descriptor.MetadataName,
                throwOnError: true)!;
            var usage = attributeType.GetCustomAttribute<AttributeUsageAttribute>();
            Assert.That(usage, Is.Not.Null, descriptor.TypeName);
            switch (descriptor.Category)
            {
                case ContractApiAttributeCategory.Companion:
                    Assert.That(
                        usage!.ValidOn,
                        Is.EqualTo(AttributeTargets.Class));
                    Assert.That(
                        descriptor.Selection,
                        Is.EqualTo(ContractApiSelectionFeature.None));
                    break;
                case ContractApiAttributeCategory.InputModel:
                    var isParameterModel = descriptor.MetadataName == ContractApiCatalog.ResourceBooleanInput;
                    var isDeploymentModel = descriptor.MetadataName == ContractApiCatalog.ResourceTaskDeployment;
                    var isQuantityModel = descriptor.MetadataName == ContractApiCatalog.ResourceTaskRuntimeUpperBound;
                    Assert.That(isParameterModel || isDeploymentModel || isQuantityModel, Is.True, descriptor.MetadataName);
                    Assert.That(usage!.ValidOn, Is.EqualTo(isParameterModel ? AttributeTargets.Parameter : AttributeTargets.Method));
                    Assert.That(usage.AllowMultiple, Is.EqualTo(isQuantityModel));
                    Assert.That(descriptor.Selection, Is.EqualTo(ContractApiSelectionFeature.None));
                    break;
                case ContractApiAttributeCategory.Ownership:
                    var targets = descriptor.MetadataName switch
                    {
                        ContractApiCatalog.Local or ContractApiCatalog.Unique => AttributeTargets.Parameter | AttributeTargets.ReturnValue,
                        ContractApiCatalog.Sync => AttributeTargets.Method,
                        ContractApiCatalog.ThreadAffine => AttributeTargets.Method | AttributeTargets.Class | AttributeTargets.Interface,
                        _ => throw new InvalidOperationException(descriptor.MetadataName)
                    };
                    Assert.That(usage!.ValidOn, Is.EqualTo(targets));
                    Assert.That(descriptor.Selection, Is.EqualTo(ContractApiSelectionFeature.All));
                    break;
                case ContractApiAttributeCategory.DecimalScale:
                    Assert.That(usage!.ValidOn, Is.EqualTo(AttributeTargets.Parameter | AttributeTargets.ReturnValue));
                    Assert.That(descriptor.Selection, Is.EqualTo(ContractApiSelectionFeature.All));
                    break;
                case ContractApiAttributeCategory.Closed:
                    Assert.That(
                        usage!.ValidOn,
                        Is.EqualTo(AttributeTargets.Parameter |
                            AttributeTargets.ReturnValue));
                    Assert.That(
                        descriptor.Selection,
                        Is.EqualTo(ContractApiSelectionFeature.Contracts));
                    break;
                case ContractApiAttributeCategory.Effect:
                    Assert.That(
                        usage!.ValidOn,
                        Is.EqualTo(descriptor.MetadataName == ContractApiCatalog.ResourceUpperBound
                            ? AttributeTargets.Method
                            : AttributeTargets.Method | AttributeTargets.Constructor | AttributeTargets.Property));
                    Assert.That(
                        descriptor.Selection,
                        Is.EqualTo(ContractApiSelectionFeature.Effects));
                    break;
                case ContractApiAttributeCategory.Control:
                    Assert.That(
                        usage!.ValidOn.HasFlag(AttributeTargets.Assembly),
                        Is.True);
                    Assert.That(
                        usage.ValidOn.HasFlag(AttributeTargets.Method),
                        Is.True);
                    Assert.That(
                        descriptor.Selection,
                        Is.EqualTo(ContractApiSelectionFeature.All));
                    break;
                default:
                    Assert.Fail("The catalog contains an unknown attribute category.");
                    break;
            }
        }
    }

    private static void AssertMethodShape(
        MethodInfo method,
        ContractApiMethodDescriptor descriptor)
    {
        if (descriptor.Name is null)
        { throw new System.ArgumentException("Value must be initialized.", nameof(descriptor)); }

        System.ArgumentNullException.ThrowIfNull(method);
        var parameters = method.GetParameters().ToImmutableArray();
        switch (descriptor.Shape)
        {
            case ContractApiMethodShape.Clause:
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(method.ReturnType, Is.EqualTo(typeof(void)));
                    Assert.That(parameters, Has.Length.EqualTo(1));
                    Assert.That(parameters[0].ParameterType, Is.EqualTo(typeof(bool)));
                    Assert.That(method.IsGenericMethodDefinition, Is.False);
                    Assert.That(
                        method.GetCustomAttributes<ConditionalAttribute>()
                            .Select(static attribute => attribute.ConditionString),
                        Is.EqualTo([Contract.ConditionalSymbol]));
                }
                break;
            case ContractApiMethodShape.Old:
                AssertGenericIntrinsic(method, parameters, parameterCount: 1);
                break;
            case ContractApiMethodShape.Result:
                AssertGenericIntrinsic(method, parameters, parameterCount: 0);
                break;
            case ContractApiMethodShape.ValueAtReturn:
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(method.IsGenericMethodDefinition, Is.True);
                    Assert.That(parameters, Has.Length.EqualTo(1));
                    Assert.That(parameters[0].IsOut, Is.True);
                    Assert.That(parameters[0].ParameterType, Is.EqualTo(method.GetGenericArguments()[0].MakeByRefType()));
                    Assert.That(method.ReturnType, Is.EqualTo(method.GetGenericArguments()[0]));
                }
                break;
            default:
                Assert.Fail("The catalog contains an unknown method shape.");
                break;
        }
    }

    private static void AssertGenericIntrinsic(
        MethodInfo method,
        ImmutableArray<ParameterInfo> parameters,
        int parameterCount)
    {
        if (parameters.IsDefault)
        { throw new System.ArgumentNullException(nameof(parameters)); }
        System.ArgumentNullException.ThrowIfNull(method);
        var generic = method.GetGenericArguments().ToImmutableArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(method.IsGenericMethodDefinition, Is.True);
            Assert.That(generic, Has.Length.EqualTo(1));
            Assert.That(parameters, Has.Length.EqualTo(parameterCount));
            Assert.That(method.ReturnType, Is.EqualTo(generic[0]));
            if (parameterCount == 1)
            {
                Assert.That(parameters[0].ParameterType, Is.EqualTo(generic[0]));
            }
        }
    }

}
