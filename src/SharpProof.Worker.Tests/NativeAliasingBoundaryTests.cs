using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Ir;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
internal sealed class NativeAliasingBoundaryTests
{
    internal const string DistinctSealedFieldSource =
        "using SharpProof.Attributes; public sealed class A { } public sealed class B { } "
        + "public sealed class Holder { public A First; public B Second; } public static class C { public static bool Target(Holder holder) { "
        + "Contract.Requires(holder != null && holder.First != null && holder.Second != null); Contract.Ensures(Contract.Result<bool>()); "
        + "object left = holder.First; object right = holder.Second; return left != right; } }";

    [Test]
    public async Task DistinctSealedFieldsCannotProduceAnImpossibleAliasRefutation()
    {
        using var project = await ShadowTestProject.CreateAsync(DistinctSealedFieldSource);
        using var worker = SharpProofWorker.Create(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.Errors, Is.Empty);
        Assert.That(response.ClaimResults.Single().Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown));
    }

    [TestCase("public sealed class A { }", "A", "A", false, WorkerClaimOutcome.Refuted)]
    [TestCase("public sealed class A { }", "A", "object", false, WorkerClaimOutcome.Refuted)]
    [TestCase("public class A { } public sealed class B : A { }", "A", "B", false, WorkerClaimOutcome.Refuted)]
    [TestCase("public interface A { } public sealed class B : A { }", "A", "B", false, WorkerClaimOutcome.Refuted)]
    [TestCase("public sealed class A { } public sealed class B { }", "A", "B", true, WorkerClaimOutcome.Proven)]
    public async Task FieldIdentityPreservesCompatibleAliases(
        string declarations,
        string firstType,
        string secondType,
        bool nullInputs,
        WorkerClaimOutcome expected
    )
    {
        System.ArgumentNullException.ThrowIfNull(declarations);
        System.ArgumentNullException.ThrowIfNull(firstType);
        System.ArgumentNullException.ThrowIfNull(secondType);

        var source =
            "using SharpProof.Attributes; "
            + declarations
            + " public sealed class Holder { public "
            + firstType
            + " First; public "
            + secondType
            + " Second; } public static class C { public static bool Target(Holder holder) { "
            + "Contract.Requires(holder != null && holder.First "
            + (nullInputs ? "==" : "!=")
            + " null && holder.Second "
            + (nullInputs ? "==" : "!=")
            + " null); Contract.Ensures(Contract.Result<bool>()); object left = holder.First; "
            + "object right = holder.Second; return left "
            + (nullInputs ? "==" : "!=")
            + " right; } }";

        Assert.That(await Verify(source), Is.EqualTo(expected));
    }

    [Test]
    public async Task DistinctSealedRootAndFieldCannotProduceAnImpossibleAliasRefutation()
    {
        const string source =
            "using SharpProof.Attributes; public sealed class A { } public sealed class B { } "
            + "public sealed class Holder { public B Value; } public static class C { public static bool Target(A first, Holder holder) { "
            + "Contract.Requires(first != null && holder != null && holder.Value != null); Contract.Ensures(Contract.Result<bool>()); "
            + "object left = first; object right = holder.Value; return left != right; } }";

        Assert.That(await Verify(source), Is.EqualTo(WorkerClaimOutcome.Unknown));
    }

    [Test]
    public async Task CertifiedSameTypeCyclesRetainValidRefutations()
    {
        const string source =
            "using SharpProof.Attributes; public sealed class Node { public Node Next; public int Value; } "
            + "public static class C { public static int Target(Node node) { Contract.Requires(node != null && node.Next == node && node.Value == 1); "
            + "Contract.Ensures(Contract.Result<int>() == 2); return node.Next.Value; } }";

        Assert.That(await Verify(source), Is.EqualTo(WorkerClaimOutcome.Refuted));
    }

    internal const string DistinctSealedSource =
        "using SharpProof.Attributes; public sealed class A { } public sealed class B { } "
        + "public static class C { public static bool Target(A a, B b) { Contract.Requires(a != null && b != null); "
        + "Contract.Ensures(Contract.Result<bool>()); object left = a; object right = b; return left != right; } }";

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task EntryIdentityIsValidatedBeforeEffectReplay(bool alias, bool nullInputs)
    {
        const string source =
            "using SharpProof.Attributes; public sealed class A { } public sealed class B { } public static class C { "
            + "public static int Target(A a, B b) { Contract.Ensures(Contract.Result<int>() == 1); var allocated = new object(); return 1; } }";
        using var project = await ShadowTestProject.CreateAsync(source);
        var candidate = PassiveCallableArtifactAdapter.Enroll(project.Snapshot.Callables.Single())!;

        Assert.That(
            PassiveCallableVcBuilder.TryBuild(
                candidate,
                out var plan,
                out var reason,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            Is.True,
            reason.ToString()
        );

        var identity = new object();
        var inputs = candidate
            .Parameters.Select(
                (parameter, ordinal) =>
                {
                    if (parameter.Entry.IsDefault || parameter.Current.IsDefault || parameter.Old.IsDefault)
                    {
                        throw new System.ArgumentException("Value must be initialized.", nameof(parameter));
                    }

                    var type = candidate.Factory.GetVariableInfo(parameter.Entry).Type;
                    return (
                        parameter.Entry,
                        Value: nullInputs
                            ? candidate.Factory.CreateNullValue(type)
                            : candidate.Factory.CreateReferenceValue(type, alias || ordinal == 0 ? identity : new object())
                    );
                }
            )
            .ToImmutableDictionary(pair => pair.Entry, pair => pair.Value);
        var observed = 0;
        var execution = plan!.ReplayEffects(inputs, TestContext.CurrentContext.CancellationToken, allocationObserver: _ => observed++);

        Assert.That(
            execution.Status,
            Is.EqualTo(alias && !nullInputs ? IrProgramExecutionStatus.Unsupported : IrProgramExecutionStatus.Returned)
        );
        Assert.That(observed, Is.EqualTo(alias && !nullInputs ? 0 : 1));
        if (alias && !nullInputs)
        {
            Assert.That(execution.Steps, Is.Zero);
        }
    }

    [Test]
    public async Task DisjointEntryIdentityDoesNotForbidLaterNullAssignments()
    {
        const string source =
            "using SharpProof.Attributes; public sealed class A { } public sealed class B { } public static class C { "
            + "public static bool Target(A a, B b) { Contract.Requires(a != null && b != null); Contract.Ensures(Contract.Result<bool>()); "
            + "a = null; b = null; object left = a; object right = b; return left == right; } }";

        Assert.That(await Verify(source), Is.EqualTo(WorkerClaimOutcome.Proven));
    }

    [TestCase("public sealed class A { } public sealed class B { }", "A", "B", false, WorkerClaimOutcome.Proven)]
    [TestCase("public sealed class A { } public sealed class B { }", "A", "B", true, WorkerClaimOutcome.Proven)]
    [TestCase("public sealed class A { }", "A", "object", false, WorkerClaimOutcome.Refuted)]
    [TestCase("public class A { } public sealed class B : A { }", "A", "B", false, WorkerClaimOutcome.Refuted)]
    [TestCase("public interface A { } public sealed class B : A { }", "A", "B", false, WorkerClaimOutcome.Refuted)]
    [TestCase(
        "public interface A { } public interface B { } public sealed class Both : A, B { }",
        "A",
        "B",
        false,
        WorkerClaimOutcome.Refuted
    )]
    [TestCase("public sealed class A { }", "A", "A", false, WorkerClaimOutcome.Refuted)]
    public async Task EntryIdentityPreservesCompatibleAliases(
        string declarations,
        string firstType,
        string secondType,
        bool nullInputs,
        WorkerClaimOutcome expected
    )
    {
        System.ArgumentNullException.ThrowIfNull(declarations);
        System.ArgumentNullException.ThrowIfNull(firstType);
        System.ArgumentNullException.ThrowIfNull(secondType);

        var source =
            "using SharpProof.Attributes; "
            + declarations
            + " public static class C { public static bool Target("
            + firstType
            + " a, "
            + secondType
            + " b) { Contract.Requires(a "
            + (nullInputs ? "==" : "!=")
            + " null && b "
            + (nullInputs ? "==" : "!=")
            + " null); Contract.Ensures(Contract.Result<bool>()); "
            + "object left = a; object right = b; return left "
            + (nullInputs ? "==" : "!=")
            + " right; } }";

        Assert.That(await Verify(source), Is.EqualTo(expected));
    }

    [Test]
    public async Task DistinctSealedInputsCannotProduceAnImpossibleAliasRefutation()
    {
        using var project = await ShadowTestProject.CreateAsync(DistinctSealedSource);
        using var worker = SharpProofWorker.Create(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.Errors, Is.Empty);

        var claim = response.ClaimResults.Single();

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    [TestCase(7, WorkerClaimOutcome.Proven)]
    [TestCase(3, WorkerClaimOutcome.Refuted)]
    public async Task GenericReceiverContractsShareFieldIdentity(int expected, WorkerClaimOutcome outcome)
    {
        var source =
            "using SharpProof.Attributes; public class Outer<T> { public class Cell<U> { public int Value; "
            + "public void Set() { Contract.Requires(Value == 3); Value = 7; } } } public static class C { "
            + "public static int Target(Outer<int>.Cell<string> cell) { Contract.Requires(cell != null && cell.Value == 3); "
            + "Contract.Ensures(cell.Value == "
            + expected
            + " && Contract.Old(cell).Value == 3); cell.Set(); return cell.Value; } }";

        Assert.That(await Verify(source), Is.EqualTo(outcome));
    }

    [TestCase(73, WorkerClaimOutcome.Proven)]
    [TestCase(77, WorkerClaimOutcome.Refuted)]
    public async Task GenericFieldIdentityPreservesDistinctReceivers(int expected, WorkerClaimOutcome outcome)
    {
        var source =
            "using SharpProof.Attributes; public class Cell<T> { public int Value; "
            + "public void Set() { Value = 7; } } public static class C { public static int Target(Cell<int> a, Cell<int> b) { "
            + "Contract.Requires(a != null && b != null && a != b && a.Value == 1 && b.Value == 3); "
            + "Contract.Ensures(Contract.Result<int>() == "
            + expected
            + "); a.Set(); return a.Value * 10 + b.Value; } }";

        Assert.That(await Verify(source), Is.EqualTo(outcome));
    }

    [TestCase("Cell<T>", "Cell<U>", "first.Next = null; second.Next = second; return first.Next == null;")]
    [TestCase("Cell<T>", "Cell<int>", "first.Next = null; second.Next = second; return first.Next == null;")]
    [TestCase("Pair<T,int>", "Pair<U,int>", "first.Value = 3; second.Value = 7; return first.Value == 3;")]
    public async Task TwoOpenOwnersCanDenoteTheSameObject(string left, string right, string body)
    {
        System.ArgumentNullException.ThrowIfNull(left);
        System.ArgumentNullException.ThrowIfNull(right);
        System.ArgumentNullException.ThrowIfNull(body);

        var source = $$"""
            using SharpProof.Attributes;
            public sealed class Cell<V> { public Cell<V> Next; }
            public sealed class Pair<K,V> { public V Value; }
            public static class C {
                public static bool Target<T,U>({{left}} first, {{right}} second) {
                    Contract.Requires(first != null && second != null);
                    Contract.Ensures(Contract.Result<bool>());
                    {{body}}
                }
            }
            """;

        // Target<int,int>(shared, shared) observes the second assignment.
        Assert.That(await Verify(source), Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task GenericFieldReplayRespectsTheRequiredOwnerRelationship(bool shared)
    {
        var source = $$"""
            using SharpProof.Attributes;
            public sealed class Cell<V> { public Cell<V> Next; }
            public static class C {
                public static bool Target<T,U>(Cell<T> first, Cell<U> second) {
                    Contract.Requires(first != null && second != null);
                    Contract.Requires({{(shared ? "" : "!")}}object.ReferenceEquals(first, second));
                    Contract.Ensures(Contract.Result<bool>());
                    first.Next = null;
                    second.Next = second;
                    return first.Next {{(shared ? "!=" : "==")}} null;
                }
            }
            """;
        var actual = await Verify(source);
        if (shared)
        {
            Assert.That(actual, Is.Not.EqualTo(WorkerClaimOutcome.Refuted));
        }
        else
        {
            Assert.That(actual, Is.EqualTo(WorkerClaimOutcome.Proven));
        }
    }

    [TestCase("object", "dynamic", "!= null", WorkerClaimOutcome.Proven)]
    [TestCase("object", "dynamic", "== null", WorkerClaimOutcome.Refuted)]
    [TestCase("(int x, int y)", "(int a, int b)", "!= null", WorkerClaimOutcome.Proven)]
    [TestCase("(int x, int y)", "(int a, int b)", "== null", WorkerClaimOutcome.Refuted)]
    public async Task AlternateSpellingsOfTheSameConstructedOwnerShareFields(
        string type,
        string alias,
        string comparison,
        WorkerClaimOutcome expected
    )
    {
        System.ArgumentNullException.ThrowIfNull(type);
        System.ArgumentNullException.ThrowIfNull(alias);
        System.ArgumentNullException.ThrowIfNull(comparison);

        var source = $$"""
            using SharpProof.Attributes;
            public sealed class Cell<T> { public Cell<T> Next; }
            public static class C {
                public static bool Target(Cell<{{type}}> cell) {
                    Contract.Requires(cell != null);
                    Contract.Ensures(Contract.Result<bool>());
                    cell.Next = null;
                    Cell<{{alias}}> via = cell;
                    via.Next = via;
                    return cell.Next {{comparison}};
                }
            }
            """;

        Assert.That(await Verify(source, true), Is.EqualTo(expected));
    }

    [TestCase("Set<A>(cell);", 7, WorkerClaimOutcome.Proven)]
    [TestCase("Set<A>(cell);", 3, WorkerClaimOutcome.Refuted)]
    [TestCase("cell.Set(7);", 7, WorkerClaimOutcome.Proven)]
    [TestCase("cell.Set(7);", 3, WorkerClaimOutcome.Refuted)]
    public async Task ScalarFieldKeepsTheOtherTypeArgumentOfItsOwner(string mutation, int expected, WorkerClaimOutcome outcome)
    {
        System.ArgumentNullException.ThrowIfNull(mutation);

        var source = $$"""
            using SharpProof.Attributes;
            public sealed class A {}
            public sealed class Cell<T, U> { public U Value; public void Set(U value) { Value = value; } }
            public static class C {
                static void Set<T>(Cell<T, int> cell) { cell.Value = 7; }
                public static int Target(Cell<A, int> cell) {
                    Contract.Requires(cell != null);
                    Contract.Ensures(Contract.Result<int>() == {{expected}});
                    cell.Value = 3;
                    {{mutation}}
                    return cell.Value;
                }
            }
            """;

        Assert.That(await Verify(source, true), Is.EqualTo(outcome));
    }

    [TestCase("T[]", "A", "null", "System.Array.Empty<T>()", "!= null", WorkerClaimOutcome.Proven)]
    [TestCase("T[]", "A", "null", "System.Array.Empty<T>()", "== null", WorkerClaimOutcome.Refuted)]
    [TestCase("Comparer<T>", "int", "Comparer<int>.Default", "null", "== null", WorkerClaimOutcome.Proven)]
    [TestCase("Comparer<T>", "int", "Comparer<int>.Default", "null", "!= null", WorkerClaimOutcome.Refuted)]
    [TestCase("Cell<T>", "int", "cell", "null", "== null", WorkerClaimOutcome.Proven)]
    [TestCase("Cell<T>", "int", "cell", "null", "!= null", WorkerClaimOutcome.Refuted)]
    public async Task ConstructedReferenceFieldsUseTheCallersSlot(
        string field,
        string type,
        string before,
        string after,
        string comparison,
        WorkerClaimOutcome expected
    )
    {
        System.ArgumentNullException.ThrowIfNull(field);
        System.ArgumentNullException.ThrowIfNull(type);
        System.ArgumentNullException.ThrowIfNull(before);
        System.ArgumentNullException.ThrowIfNull(after);
        System.ArgumentNullException.ThrowIfNull(comparison);

        var source = $$"""
            using SharpProof.Attributes;
            using System.Collections.Generic;
            public sealed class A {}
            public sealed class Cell<T> {
                public {{field}} Items;
                public void Reset() { Items = {{after}}; }
            }
            public static class C {
                public static bool Target(Cell<{{type}}> cell) {
                    Contract.Requires(cell != null);
                    Contract.Ensures(Contract.Result<bool>());
                    cell.Items = {{before}};
                    cell.Reset();
                    return cell.Items {{comparison}};
                }
            }
            """;

        Assert.That(await Verify(source, true), Is.EqualTo(expected));
    }

    [TestCase("int", "3", "7", "7", WorkerClaimOutcome.Proven)]
    [TestCase("int", "3", "7", "3", WorkerClaimOutcome.Refuted)]
    [TestCase("string", "\"before\"", "\"after\"", "\"after\"", WorkerClaimOutcome.Unknown)]
    public async Task GenericDependentFieldsFollowTheirSpecializedValueDomain(
        string type,
        string before,
        string after,
        string expected,
        WorkerClaimOutcome outcome
    )
    {
        System.ArgumentNullException.ThrowIfNull(expected);
        System.ArgumentNullException.ThrowIfNull(after);
        System.ArgumentNullException.ThrowIfNull(before);
        System.ArgumentNullException.ThrowIfNull(type);

        var source =
            "using SharpProof.Attributes; public class Cell<T> { public T Value; "
            + "public void Set(T value) { Value = value; } } public static class C { public static "
            + type
            + " Target() { "
            + "Contract.Ensures(Contract.Result<"
            + type
            + ">() == "
            + expected
            + "); var cell = new Cell<"
            + type
            + ">(); cell.Value = "
            + before
            + "; cell.Set("
            + after
            + "); return cell.Value; } }";

        Assert.That(await Verify(source), Is.EqualTo(outcome));
    }

    [TestCase("bool", "false", "true", "cell.Value ? 7 : 3", 7, WorkerClaimOutcome.Proven)]
    [TestCase("bool", "false", "true", "cell.Value ? 7 : 3", 3, WorkerClaimOutcome.Refuted)]
    [TestCase("string", "\"before\"", "\"after\"", "cell.Value == \"after\" ? 7 : 3", 7, WorkerClaimOutcome.Proven)]
    [TestCase("string", "\"before\"", "\"after\"", "cell.Value == \"after\" ? 7 : 3", 3, WorkerClaimOutcome.Refuted)]
    [TestCase("Node", "first", "second", "cell.Value.Score", 7, WorkerClaimOutcome.Proven)]
    [TestCase("Node", "first", "second", "cell.Value.Score", 3, WorkerClaimOutcome.Refuted)]
    [TestCase("int[]", "new int[3]", "new int[7]", "cell.Value.Length", 7, WorkerClaimOutcome.Proven)]
    [TestCase("int[]", "new int[3]", "new int[7]", "cell.Value.Length", 3, WorkerClaimOutcome.Refuted)]
    public async Task NestedGenericReceiverWritesTheSameFieldSlot(
        string type,
        string before,
        string after,
        string result,
        int expected,
        WorkerClaimOutcome outcome
    )
    {
        System.ArgumentNullException.ThrowIfNull(after);
        System.ArgumentNullException.ThrowIfNull(before);
        System.ArgumentNullException.ThrowIfNull(result);
        System.ArgumentNullException.ThrowIfNull(type);

        var source =
            "using SharpProof.Attributes; public class Node { public int Score; } "
            + "public class Outer<T> { public class Cell<U> { public "
            + type
            + " Value; public void Set("
            + type
            + " value) { Value = value; } } } public static class C { public static int Target() { "
            + "Contract.Ensures(Contract.Result<int>() == "
            + expected
            + "); var first = new Node(); first.Score = 3; "
            + "var second = new Node(); second.Score = 7; var cell = new Outer<int>.Cell<string>(); "
            + "cell.Value = "
            + before
            + "; cell.Set("
            + after
            + "); return "
            + result
            + "; } }";

        Assert.That(await Verify(source), Is.EqualTo(outcome));
    }

    [TestCase("cell.Set();", 7, WorkerClaimOutcome.Proven)]
    [TestCase("cell.Set();", 3, WorkerClaimOutcome.Refuted)]
    [TestCase("cell.Property = 7;", 7, WorkerClaimOutcome.Proven)]
    [TestCase("cell.Property = 7;", 3, WorkerClaimOutcome.Refuted)]
    public async Task GenericReceiverWritesTheSameFieldSlot(string mutation, int expected, WorkerClaimOutcome outcome)
    {
        System.ArgumentNullException.ThrowIfNull(mutation);

        var source =
            "using SharpProof.Attributes; public class Cell<T> { public int Value; "
            + "public void Set() { Value = 7; } public int Property { get { return Value; } set { Value = value; } } } "
            + "public static class C { public static int Target() { Contract.Ensures(Contract.Result<int>() == "
            + expected
            + "); var cell = new Cell<int>(); cell.Value = 3; "
            + mutation
            + " return cell.Value; } }";

        Assert.That(await Verify(source), Is.EqualTo(outcome));
    }

    [TestCase(false, 7, WorkerClaimOutcome.Proven)]
    [TestCase(false, 2, WorkerClaimOutcome.Refuted)]
    [TestCase(true, 1, WorkerClaimOutcome.Proven)]
    [TestCase(true, 7, WorkerClaimOutcome.Refuted)]
    public async Task ConditionalOldOwnerUsesSelectedHeap(bool chooseOld, int expected, WorkerClaimOutcome outcome)
    {
        var source = $$"""
            using SharpProof.Attributes;
            public sealed class Node { public int Value; }
            public static class C {
                public static int Target(Node a, Node b, bool choose) {
                    Contract.Requires(a != null && b != null && a != b);
                    Contract.Requires(a.Value == 1 && b.Value == 2 && choose == {{(chooseOld ? "true" : "false")}});
                    Contract.Ensures((choose ? Contract.Old(a) : b).Value == {{expected}});
                    b.Value = 7;
                    a.Value = 9;
                    return 0;
                }
            }
            """;

        Assert.That(await Verify(source), Is.EqualTo(outcome));
    }

    [TestCase("ref", "cell.Value = 5;")]
    [TestCase("in", "cell.Value = 5;")]
    [TestCase("ref", "Change(cell);")]
    [TestCase("in", "Change(cell);")]
    [TestCase("ref", "try { cell.Mutate(); } catch (System.Exception) { }")]
    [TestCase("in", "try { cell.Mutate(); } catch (System.Exception) { }")]
    public async Task ReadonlyReferenceMayAliasWrittenField(string modifier, string body)
    {
        System.ArgumentNullException.ThrowIfNull(body);
        System.ArgumentNullException.ThrowIfNull(modifier);

        var source =
            "using SharpProof.Attributes; public class Cell { public int Value; "
            + "public virtual void Mutate() { Value = 5; throw new System.InvalidOperationException(); } } public static class C { "
            + "public static int Target("
            + modifier
            + " int value, Cell cell) { Contract.Requires(cell != null); "
            + "Contract.Ensures(Contract.Result<int>() == Contract.Old(value)); "
            + body
            + " return value; } "
            + "private static void Change(Cell cell) { cell.Value = 5; } }";

        Assert.That(await Verify(source), Is.EqualTo(WorkerClaimOutcome.Unknown));
    }

    [TestCase("ref")]
    [TestCase("in")]
    public async Task ReadonlyReferenceMayAliasWrittenElement(string modifier)
    {
        System.ArgumentNullException.ThrowIfNull(modifier);

        var source =
            "using SharpProof.Attributes; public static class C { public static int Target("
            + modifier
            + " int value, int[] values) { Contract.Requires(values != null && values.Length > 0); "
            + "Contract.Ensures(Contract.Result<int>() == Contract.Old(value)); values[0] = 5; return value; } }";

        Assert.That(await Verify(source), Is.EqualTo(WorkerClaimOutcome.Unknown));
    }

    [TestCase("ref")]
    [TestCase("in")]
    public async Task MultipleReadonlyReferencesMayAliasReferenceCell(string modifier)
    {
        System.ArgumentNullException.ThrowIfNull(modifier);

        var source =
            "using SharpProof.Attributes; public sealed class Item { } public sealed class Cell { public Item Value; } "
            + "public static class C { public static Item Target("
            + modifier
            + " Item first, "
            + modifier
            + " Item second, Cell cell, Item replacement) { Contract.Requires(cell != null); "
            + "Contract.Ensures(Contract.Result<Item>() == Contract.Old(second)); cell.Value = replacement; return second; } }";

        Assert.That(await Verify(source), Is.EqualTo(WorkerClaimOutcome.Unknown));
    }

    [TestCase("ref")]
    [TestCase("in")]
    public async Task ReadonlyReferenceWithoutWritesRemainsExact(string modifier)
    {
        System.ArgumentNullException.ThrowIfNull(modifier);

        var source =
            "using SharpProof.Attributes; public static class C { public static int Target("
            + modifier
            + " int value) { Contract.Ensures(Contract.Result<int>() == Contract.Old(value)); int local = value; return local; } }";

        Assert.That(await Verify(source), Is.EqualTo(WorkerClaimOutcome.Proven));
    }

    private static async Task<WorkerClaimOutcome> Verify(string source, bool requireDecision = false)
    {
        System.ArgumentNullException.ThrowIfNull(source);
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.Create(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.Errors, Is.Empty);
        var claim = response.DeclaredClaims().Single();
        if (requireDecision)
        {
            Assert.That(claim.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Unknown), claim.Reason.ToString());
        }
        return claim.Outcome;
    }
}
