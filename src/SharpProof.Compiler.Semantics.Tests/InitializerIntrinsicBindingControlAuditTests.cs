using NUnit.Framework;
using SharpProof.Frontend;
using SharpProof.Ir;
using SharpProof.Testing;

namespace SharpProof.Compiler.Semantics.Test;

[TestFixture]
public sealed class InitializerIntrinsicBindingControlAuditTests
{
    [TestCase(false)]
    [TestCase(true)]
    public void ValidConstructorPrologueStillBinds(bool thisInitializer)
    {
        var initializer = thisInitializer ? "this(value, true)" : "base(value)";
        var compilation = TestCompilation.Create(
            "InitializerIntrinsicBindingControlAudit",
            $$"""
            using SharpProof.Attributes;
            public class Parent { public Parent(int value) { } }
            public sealed class Subject : Parent {
                public Subject(int value, bool ignored) : base(value) { }
                public Subject(int value) : {{initializer}} {
                    Contract.Requires(value >= 0);
                    Contract.Ensures(Contract.Old(value) == value);
                }
            }
            """
        );
        CompilationAssert.NoErrors(compilation);
        var constructor = compilation
            .GetTypeByMetadataName("Subject")!
            .InstanceConstructors.Single(method => method.Parameters.Length == 1);
        var inventory = new ContractClauseInventoryBuilder(compilation).Create(constructor);
        var factory = new IrFactory();
        var binder = new ContractBinder(compilation);
        var totalBinder = new TotalContractBinder(binder, factory);
        var legacy = binder.Bind(constructor);
        var total = totalBinder.BindTotal(new TotalLoweringContext(factory, constructor));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(inventory.HasPlacementErrors, Is.False);
            Assert.That(inventory.Clauses, Has.Length.EqualTo(2));
            Assert.That(inventory.Clauses.All(clause => clause.IsValid), Is.True);
            Assert.That(legacy.IsSuccess, Is.True, legacy.Failure.ToString());
            Assert.That(legacy.Contracts!.Clauses, Has.Length.EqualTo(2));
            Assert.That(total.IsSuccess, Is.True, total.Failure.ToString());
            Assert.That(total.Clauses, Has.Length.EqualTo(2));
        }
    }

    [TestCase(false, "Contract.Old(value)")]
    [TestCase(true, "Contract.Old(value)")]
    [TestCase(false, "Contract.Result<int>()")]
    [TestCase(true, "Contract.Result<int>()")]
    public void ConstructorInitializerIntrinsicViolationFailsBinding(
        bool thisInitializer,
        string initializerArgument)
    {
        var expectedFailure = initializerArgument == "Contract.Old(value)"
            ? ContractBindingFailure.OldOutsideEnsures
            : ContractBindingFailure.ResultOutsideEnsures;
        var initializer = thisInitializer ? $"this({initializerArgument}, true)" : $"base({initializerArgument})";
        var compilation = TestCompilation.Create(
            "InitializerIntrinsicBindingControlAudit",
            $$"""
            using SharpProof.Attributes;
            public class Parent { public Parent(int value) { } }
            public sealed class Subject : Parent {
                public Subject(int value, bool ignored) : base(value) { }
                public Subject(int value) : {{initializer}} {
                    Contract.Requires(value >= 0);
                    Contract.Ensures(Contract.Old(value) == value);
                }
            }
            """
        );
        CompilationAssert.NoErrors(compilation);
        var constructor = compilation
            .GetTypeByMetadataName("Subject")!
            .InstanceConstructors.Single(method => method.Parameters.Length == 1);
        var factory = new IrFactory();
        var binder = new ContractBinder(compilation);
        var totalBinder = new TotalContractBinder(binder, factory);
        var legacy = binder.Bind(constructor);
        var total = totalBinder.BindTotal(new TotalLoweringContext(factory, constructor));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(legacy.IsSuccess, Is.False);
            Assert.That(legacy.Failure, Is.EqualTo(expectedFailure));
            Assert.That(total.IsSuccess, Is.False);
            Assert.That(total.Failure, Is.EqualTo(expectedFailure));
        }
    }
}
