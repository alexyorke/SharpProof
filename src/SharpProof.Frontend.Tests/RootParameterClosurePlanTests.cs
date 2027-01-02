using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
internal sealed class RootParameterClosurePlanTests
{
    [TestCase("bool", ResourceStorageKind.Byte)]
    [TestCase("byte", ResourceStorageKind.Byte)]
    [TestCase("sbyte", ResourceStorageKind.Byte)]
    [TestCase("short", ResourceStorageKind.Word16)]
    [TestCase("ushort", ResourceStorageKind.Word16)]
    [TestCase("char", ResourceStorageKind.Word16)]
    [TestCase("int", ResourceStorageKind.Word32)]
    [TestCase("uint", ResourceStorageKind.Word32)]
    [TestCase("long", ResourceStorageKind.Word64)]
    [TestCase("ulong", ResourceStorageKind.Word64)]
    [TestCase("object", ResourceStorageKind.Reference)]
    [TestCase("string", ResourceStorageKind.Reference)]
    public void PrimitiveCapturesHaveOwnedFieldKinds(string type, ResourceStorageKind storage)
    {
        ArgumentNullException.ThrowIfNull(type);

        var (compilation, method) = Compile("Action", type + " value", "=>()=>GC.KeepAlive(value);");
        var plan = RootParameterClosurePlan.TryCreate(method, compilation, TestContext.CurrentContext.CancellationToken);

        Assert.That(plan, Is.Not.Null);
        Assert.That(plan!.Fields.Single(), Is.EqualTo(storage));
        Assert.That(plan.Captures.Single().Name, Is.EqualTo("value"));
        Assert.That(plan.HasLocals, Is.False);
    }

    [TestCase("float")]
    [TestCase("double")]
    [TestCase("decimal")]
    public void UnmodeledValueTypesDoNotPublishPartialFields(string type)
    {
        ArgumentNullException.ThrowIfNull(type);

        var (compilation, method) = Compile("Action", type + " value", "=>()=>GC.KeepAlive(value);");

        Assert.That(RootParameterClosurePlan.TryCreate(method, compilation, TestContext.CurrentContext.CancellationToken), Is.Null);
    }

    [Test]
    public void LocalCapturesFollowParametersInTheirInitializationOrder()
    {
        var (compilation, method) = Compile(
            "Action",
            "int first,long second",
            "{var local=second; int unused=0; return()=>GC.KeepAlive(first+local);}"
        );
        var plan = RootParameterClosurePlan.TryCreate(method, compilation, TestContext.CurrentContext.CancellationToken);

        Assert.That(plan, Is.Not.Null);

        string[] names = ["first", "local"];
        ResourceStorageKind[] fields = [ResourceStorageKind.Word32, ResourceStorageKind.Word64];

        Assert.That(plan!.Captures.Select(static capture => capture.Name), Is.EqualTo(names));
        Assert.That(plan.Fields, Is.EqualTo(fields));
        Assert.That(plan.HasLocals, Is.True);
    }

    [TestCase("()=>value++")]
    [TestCase("()=>value=2")]
    [TestCase("()=>Set(ref value)")]
    [TestCase("()=>SetOut(out value)")]
    public void WritesThroughAnyAdmittedCaptureFormRejectThePlan(string callback)
    {
        ArgumentNullException.ThrowIfNull(callback);

        var (compilation, method) = Compile(
            "Action",
            "int value",
            "=>" + callback + ";",
            "static void Set(ref int value) {value=1;} static void SetOut(out int value) {value=1;}"
        );

        Assert.That(RootParameterClosurePlan.TryCreate(method, compilation, TestContext.CurrentContext.CancellationToken), Is.Null);
    }

    [TestCase("const int local=1;")]
    [TestCase("int local;")]
    public void PreludeDeclarationsNeedInitializedMutableLocals(string prelude)
    {
        ArgumentNullException.ThrowIfNull(prelude);

        var (compilation, method) = Compile("Action", "int value", "{" + prelude + "return()=>GC.KeepAlive(value);}");

        Assert.That(RootParameterClosurePlan.TryCreate(method, compilation, TestContext.CurrentContext.CancellationToken), Is.Null);
    }

    [Test]
    public void PreludeNestedFunctionCannotHideAnAdditionalRootFrameCache()
    {
        var (compilation, method) = Compile(
            "Func<int>",
            "int value",
            "{Func<Func<int>> first=()=>{static void Local(){} Local();return()=>value;};return()=>value;}"
        );

        Assert.That(RootParameterClosurePlan.TryCreate(method, compilation, TestContext.CurrentContext.CancellationToken), Is.Null);
    }

    [Test]
    public void PreludeQueryCannotHideADelegateThatSharesTheRootFrame()
    {
        var (compilation, method) = Compile(
            "Func<int>",
            "int value",
            "{var query=from item in new[]{1} select value+item;return()=>value;}",
            imports: "using System.Linq;"
        );

        Assert.That(RootParameterClosurePlan.TryCreate(method, compilation, TestContext.CurrentContext.CancellationToken), Is.Null);
    }

    [Test]
    public void QueryInsideTheReturnedFunctionCannotHideNestedFrameUsers()
    {
        var (compilation, method) = Compile(
            "Action",
            "int value",
            "=>()=>GC.KeepAlive(from item in new[]{1} select value+item);",
            imports: "using System.Linq;"
        );

        Assert.That(RootParameterClosurePlan.TryCreate(method, compilation, TestContext.CurrentContext.CancellationToken), Is.Null);
    }

    [Test]
    public void PreludeDynamicRefCallCannotExposeCapturedStorage()
    {
        var (compilation, method) = Compile(
            "Action",
            "object value",
            "{dynamic receiver=null;object ignored=receiver.Call(ref value);return()=>GC.KeepAlive(value);}"
        );

        Assert.That(RootParameterClosurePlan.TryCreate(method, compilation, TestContext.CurrentContext.CancellationToken), Is.Null);
    }

    [Test]
    public void PreludeRefExtensionCannotExposeCapturedStorage()
    {
        var (compilation, method) = Compile(
            "Action",
            "int value",
            "{bool ignored=value.Touch();return()=>GC.KeepAlive(value);}",
            "static bool Touch(this ref int value) { value=7; return true; }"
        );

        Assert.That(RootParameterClosurePlan.TryCreate(method, compilation, TestContext.CurrentContext.CancellationToken), Is.Null);
    }

    [Test]
    public void PreludeRefCallCannotMutateAnOwnedCapture()
    {
        var (compilation, method) = Compile(
            "Action",
            "int value",
            "{bool unused=Change(ref value);return()=>GC.KeepAlive(value);}",
            "static bool Change(ref int value) { value=9; return true; }"
        );

        Assert.That(RootParameterClosurePlan.TryCreate(method, compilation, TestContext.CurrentContext.CancellationToken), Is.Null);
    }

    [Test]
    public void PreludeInCallCannotRetainAnAliasOfAnOwnedCapture()
    {
        var (compilation, method) = Compile(
            "Action",
            "object value",
            "{bool unused=Inspect(in value);return()=>GC.KeepAlive(value);}",
            "static bool Inspect(in object value) { return true; }"
        );

        Assert.That(RootParameterClosurePlan.TryCreate(method, compilation, TestContext.CurrentContext.CancellationToken), Is.Null);
    }

    [Test]
    public void PreludeLocalMethodGroupCannotExposeTheRootFrame()
    {
        var (compilation, method) = Compile(
            "Action",
            "int value",
            "{void Local()=>GC.KeepAlive(value);Action first=Local;return()=>GC.KeepAlive(value);}"
        );

        Assert.That(RootParameterClosurePlan.TryCreate(method, compilation, TestContext.CurrentContext.CancellationToken), Is.Null);
    }

    [Test]
    public void InitializedObjectCaptureCanRemainInAnImmediateReturnPlan()
    {
        var (compilation, method) = Compile("Action", "int value", "{object local=new object();return()=>GC.KeepAlive(local);}");
        var plan = RootParameterClosurePlan.TryCreate(method, compilation, TestContext.CurrentContext.CancellationToken);

        Assert.That(plan, Is.Not.Null);
        Assert.That(plan!.Fields.Single(), Is.EqualTo(ResourceStorageKind.Reference));
    }

    [TestCase("statements")]
    [TestCase("locals")]
    [TestCase("locals-at-limit")]
    [TestCase("root-walk")]
    [TestCase("captures")]
    [TestCase("cache-fields")]
    [TestCase("cache-fields-at-limit")]
    public void StorageAndTraversalLimitsDoNotPublishPartialPlans(string budget)
    {
        ArgumentNullException.ThrowIfNull(budget);

        var parameters = "int value";
        var result = "Action";
        string body;
        if (budget == "statements")
        {
            var statements = string.Concat(
                Enumerable
                    .Range(0, 4096)
                    .Select(static index => "int local" + index.ToString(System.Globalization.CultureInfo.InvariantCulture) + "=0;")
            );
            body = "{" + statements + "return()=>GC.KeepAlive(value);}";
        }
        else if (budget is "locals" or "locals-at-limit")
        {
            var count = ResourceAllocationShape.MaximumFields + (budget == "locals" ? 1 : 0);
            var locals = string.Join(
                ",",
                Enumerable
                    .Range(0, count)
                    .Select(static index => "local" + index.ToString(System.Globalization.CultureInfo.InvariantCulture) + "=0")
            );
            body = "{int " + locals + ";return()=>GC.KeepAlive(value);}";
        }
        else if (budget == "root-walk")
        {
            body = "{int[] unused=new int[]{" + string.Join(",", Enumerable.Repeat("0", 4097)) + "};return()=>GC.KeepAlive(value);}";
        }
        else
        {
            var count =
                ResourceAllocationShape.MaximumFields
                + (
                    budget == "captures" ? 1
                    : budget == "cache-fields-at-limit" ? -1
                    : 0
                );
            var names = Enumerable
                .Range(0, count)
                .Select(static index => "p" + index.ToString(System.Globalization.CultureInfo.InvariantCulture))
                .ToArray();
            parameters = string.Join(",", names.Select(static name => "int " + name));
            var values = string.Join(",", names);
            if (budget == "captures")
            {
                body = "=>()=>GC.KeepAlive(new int[]{" + values + "});";
            }
            else
            {
                result = "Func<Func<int[]>>";
                body = "=>()=>()=>new int[]{" + values + "};";
            }
        }
        var (compilation, method) = Compile(result, parameters, body);
        var plan = RootParameterClosurePlan.TryCreate(method, compilation, TestContext.CurrentContext.CancellationToken);

        Assert.That(plan != null, Is.EqualTo(budget is "locals-at-limit" or "cache-fields-at-limit"));
        if (plan != null)
        {
            Assert.That(plan.Fields.Length, Is.EqualTo(budget == "locals-at-limit" ? 1 : ResourceAllocationShape.MaximumFields));
        }
    }

    [Test]
    public void InitializerIntroducedLocalsNeedTheirOwnInitializationPlacementRule()
    {
        var (compilation, method) = Compile(
            "Action",
            "int value",
            "{bool parsed=int.TryParse(\"\",out var other);return()=>GC.KeepAlive(other);}"
        );

        Assert.That(RootParameterClosurePlan.TryCreate(method, compilation, TestContext.CurrentContext.CancellationToken), Is.Null);
    }

    [Test]
    public void DeferredQueryCapturesDoNotAcquireOrdinaryLocalStorageEvidence()
    {
        var (compilation, method) = Compile(
            "Action",
            "int value",
            "=>()=>GC.KeepAlive(from other in new[]{value} select (Action)(()=>GC.KeepAlive(other)));",
            imports: "using System.Linq;"
        );

        Assert.That(RootParameterClosurePlan.TryCreate(method, compilation, TestContext.CurrentContext.CancellationToken), Is.Null);
    }

    [TestCase(16, true)]
    [TestCase(17, false)]
    public void NestedFunctionLimitCountsDeferredFunctionsBeyondTheRoot(int nested, bool admitted)
    {
        var result = string.Concat(Enumerable.Repeat("Func<", nested)) + "Action" + new string('>', nested);
        var callback = string.Concat(Enumerable.Repeat("()=>", nested + 1)) + "GC.KeepAlive(value)";
        var (compilation, method) = Compile(result, "int value", "=>" + callback + ";");
        var plan = RootParameterClosurePlan.TryCreate(method, compilation, TestContext.CurrentContext.CancellationToken);

        Assert.That(plan != null, Is.EqualTo(admitted));
        if (admitted)
        {
            Assert.That(plan!.Fields.Length, Is.EqualTo(nested + 1));
        }
    }

    [Test]
    public void DeferredSiblingFramesShareOnlyRootStorage()
    {
        var (compilation, method) = Compile(
            "Func<Action>",
            "int value",
            "=>()=>{int later=0;Action first=()=>GC.KeepAlive(value+later);Action second=()=>GC.KeepAlive(value+later);return first;};"
        );
        var plan = RootParameterClosurePlan.TryCreate(method, compilation, TestContext.CurrentContext.CancellationToken);

        Assert.That(plan, Is.Not.Null);
        Assert.That(plan!.Captures.Select(static capture => capture.Name), Is.EqualTo(new[] { "value" }));
        Assert.That(plan.Fields, Is.EqualTo(new[] { ResourceStorageKind.Word32 }));
    }

    [TestCase(
        "Func<int>",
        "=>()=>{int later=0;Func<int> first=()=>value;Func<int> second=()=>value+later;return first()+second();};",
        1
    )]
    [TestCase(
        "Func<int,int>",
        "=>x=>{Func<int> first=()=>value+x;Func<int> second=()=>value;return first()+second();};",
        1
    )]
    [TestCase(
        "Func<int>",
        "=>()=>{Func<int> first=()=>{int a=0;return((Func<int>)(()=>value+a))();};Func<int> second=()=>{int b=0;return((Func<int>)(()=>value+b))();};return first()+second();};",
        2
    )]
    [TestCase(
        "Func<int>",
        "=>()=>{int later=0;Func<int> outer=()=>{Func<int> inner=()=>value;return inner()+later;};return outer();};",
        1
    )]
    public void DeferredSiblingTreesCountOnlyRootOnlyCacheSlots(string result, string body, int cacheSlots)
    {
        var (compilation, method) = Compile(result, "int value", body);
        var plan = RootParameterClosurePlan.TryCreate(method, compilation, TestContext.CurrentContext.CancellationToken);

        Assert.That(plan, Is.Not.Null);
        Assert.That(plan!.Captures.Select(static capture => capture.Name), Is.EqualTo(new[] { "value" }));
        var expected = Enumerable.Repeat(ResourceStorageKind.Reference, cacheSlots).Prepend(ResourceStorageKind.Word32);
        Assert.That(plan.Fields, Is.EqualTo(expected));
    }

    [TestCase(
        "=>()=>{int later=0;Action first=()=>GC.KeepAlive(value+later);Action second=()=>later=1;return first;};"
    )]
    [TestCase(
        "=>()=>{int later=0;Action first=()=>GC.KeepAlive(value+later);Action second=()=>value=1;return first;};"
    )]
    public void DeferredSiblingMutationOfAnyCapturedVariableRejectsThePlan(string body)
    {
        var (compilation, method) = Compile("Func<Action>", "int value", body);

        Assert.That(RootParameterClosurePlan.TryCreate(method, compilation, TestContext.CurrentContext.CancellationToken), Is.Null);
    }

    [Test]
    public async Task PlanMatchingUsesTheActualLambdaAndRejectsMethodGroups()
    {
        var (compilation, method) = Compile(
            "Action",
            "int value",
            "=>()=>GC.KeepAlive(value);",
            "public static Action Other()=>Noop; static void Noop() {} "
        );
        var plan = RootParameterClosurePlan.TryCreate(method, compilation, TestContext.CurrentContext.CancellationToken)!;
        var tree = compilation.SyntaxTrees.Single();
        var model = compilation.GetSemanticModel(tree);
        var methods = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>();
        foreach (var declaration in methods.Where(static declaration => declaration.Identifier.ValueText is "Target" or "Other"))
        {
            var operation = model.GetOperation(declaration)!;
            var creation = operation.Descendants().OfType<IDelegateCreationOperation>().Single();
            Assert.That(plan.Matches(creation), Is.EqualTo(declaration.Identifier.ValueText == "Target"));
        }
    }

    [Test]
    public async Task CancellationDoesNotReturnAPartialClosurePlan()
    {
        var (compilation, method) = Compile("Action", "int value", "=>()=>GC.KeepAlive(value);");
        using var cancellation = new System.Threading.CancellationTokenSource();
        await cancellation.CancelAsync();
        System.Action check = () =>
        {
            _ = RootParameterClosurePlan.TryCreate(method, compilation, cancellation.Token);
        };

        Assert.Throws<System.OperationCanceledException>(check);
    }

    private static (CSharpCompilation Compilation, IMethodSymbol Method) Compile(
        string result,
        string parameters,
        string body,
        string extra = "",
        string imports = ""
    )
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(extra);
        ArgumentNullException.ThrowIfNull(imports);
        var tree = CSharpSyntaxTree.ParseText(
            "using System; "
                + imports
                + " public static class Subject {public static "
                + result
                + " Target("
                + parameters
                + ") "
                + body
                + extra
                + "}"
        );
        var compilation = CSharpCompilation.Create(
            "RootClosureBoundary",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);
        return (compilation, compilation.GetTypeByMetadataName("Subject")!.GetMembers("Target").OfType<IMethodSymbol>().Single());
    }
}
