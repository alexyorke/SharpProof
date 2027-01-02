using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Frontend;

namespace SharpProof.Compiler.Semantics.Test;

[TestFixture]
public sealed class PreconditionReachabilityTests
{
    private static (CSharpCompilation Compilation, SyntaxTree Tree, CompilerSemanticSession Session) CreateSession(string source)
    {
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp12));
        var compilation = CSharpCompilation.Create(
            "PreconditionReachabilitySubject",
            [tree],
            TestMetadataReferences.WithSharpProof,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);
        var session = new CompilerSemanticSession(compilation, TestContext.CurrentContext.CancellationToken);
        return (compilation, tree, session);
    }

    private static async Task<(IMethodSymbol Symbol, MethodDeclarationSyntax Syntax)> FindMethodAsync(
        CSharpCompilation compilation,
        SyntaxTree tree,
        string name
    )
    {
        var model = compilation.GetSemanticModel(tree);
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .First(m => m.Identifier.ValueText == name);
        return ((IMethodSymbol)model.GetDeclaredSymbol(syntax)!, syntax);
    }

    [Test]
    public async Task SharedTreesUseTheRootCompilationForPreconditionsAndCalls()
    {
        var (original, tree, _) = CreateSession(
            """
            using SharpProof.Attributes;
            public static class Subject
            {
                public static int Checked([Positive] int value) => value;
                public static int Caller() => Checked(1);
                public static int Plain() => 1;
            }
            """
        );
        var reference = original.WithAssemblyName("Library").ToMetadataReference(aliases: ["other"]);
        var compilation = original.AddReferences(reference);
        var token = TestContext.CurrentContext.CancellationToken;
        var session = new CompilerSemanticSession(compilation, token);
        var (caller, call) = await FindMethodAsync(compilation, tree, "Caller");
        var (plain, body) = await FindMethodAsync(compilation, tree, "Plain");

        Assert.That(session.MayReachCallPrecondition(caller, call, token), Is.True);
        Assert.That(session.MayReachCallPrecondition(plain, body, token), Is.False);
    }

    [Test]
    public async Task MayReachCallPreconditionHandlesVirtualOverridesOperatorsCyclesAndInitializers()
    {
        const string source = """
            using SharpProof.Attributes;

            public class Base
            {
                public virtual int Compute(int a) => a;
            }

            public sealed class Derived : Base
            {
                public override int Compute(int b)
                {
                    Contract.Requires(b > 0);
                    return b;
                }
            }

            public struct Box
            {
                public int Value;
                public static Box operator +(Box a, Box b)
                {
                    Contract.Requires(a.Value >= 0);
                    return new Box { Value = a.Value + b.Value };
                }
                public static Box operator -(Box a)
                {
                    Contract.Requires(a.Value >= 0);
                    return new Box { Value = -a.Value };
                }
                public static Box operator ++(Box a)
                {
                    Contract.Requires(a.Value >= 0);
                    return new Box { Value = a.Value + 1 };
                }
                public static explicit operator int(Box a)
                {
                    Contract.Requires(a.Value >= 0);
                    return a.Value;
                }
            }

            public sealed class WithFieldInit
            {
                private readonly int _x = Helper.Checked(1);
            }

            public sealed class WithPropInit
            {
                public int this[int i] => i;
                public int Prop { get; } = Helper.Checked(2);
            }

            public static class Helper
            {
                public static int Checked(int x)
                {
                    Contract.Requires(x > 0);
                    return x;
                }
            }

            public static class Subject
            {
                public static int CallsVirtualOverride(int x) => new Derived().Compute(x);
                public static Box CallsBinaryOp(Box a, Box b) => a + b;
                public static Box CallsUnaryOp(Box a) => -a;
                public static Box CallsIncrementOp(Box a) => ++a;
                public static int CallsConversionOp(Box a) => (int)a;
                public static Box CallsCompoundOp(Box a, Box b) { a += b; return a; }
                public static WithFieldInit CallsFieldInit() => new WithFieldInit();
                public static WithPropInit CallsPropInit() => new WithPropInit();
                public static int CycleA(int n) => n <= 0 ? 0 : CycleB(n - 1);
                public static int CycleB(int n) => n <= 0 ? 0 : CycleA(n - 1);
                public static int Plain(int n) => n + 1;
                public static int UncachedForForeign(int n) => n + 2;
            }
            """;

        var (compilation, tree, session) = CreateSession(source);
        var token = TestContext.CurrentContext.CancellationToken;

        foreach (
            var name in new[]
            {
                "CallsVirtualOverride",
                "CallsBinaryOp",
                "CallsUnaryOp",
                "CallsIncrementOp",
                "CallsConversionOp",
                "CallsCompoundOp",
                "CallsFieldInit",
                "CallsPropInit",
            }
        )
        {
            var (method, syntax) = await FindMethodAsync(compilation, tree, name);
            Assert.That(session.MayReachCallPrecondition(method, syntax, token), Is.True, name);
        }

        var (cycleA, cycleASyntax) = await FindMethodAsync(compilation, tree, "CycleA");

        Assert.That(session.MayReachCallPrecondition(cycleA, cycleASyntax, token), Is.False);

        var (plain, plainSyntax) = await FindMethodAsync(compilation, tree, "Plain");

        Assert.That(session.MayReachCallPrecondition(plain, plainSyntax, token), Is.False);

        var (uncached, _) = await FindMethodAsync(compilation, tree, "UncachedForForeign");
        var foreignTree = CSharpSyntaxTree.ParseText("public static class Foreign { public static int M() => 1; }");
        var foreignSyntax = (await foreignTree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single();

        Assert.That(session.MayReachCallPrecondition(uncached, foreignSyntax, token), Is.False);
    }

    [Test]
    public async Task StaticInitializersReachPreconditions()
    {
        const string source = """
            using SharpProof.Attributes;

            public static class Helper
            {
                public static int Checked(int x)
                {
                    Contract.Requires(x > 0);
                    return x;
                }
            }

            public sealed class StaticFieldBox
            {
                public static readonly int Field = Helper.Checked(1);
            }

            public sealed class StaticCtorBox
            {
                static StaticCtorBox() { _ = Helper.Checked(2); }
            }

            public sealed class StaticPropBox
            {
                public static int Prop { get; } = Helper.Checked(3);
            }

            public static class Subject
            {
                public static StaticFieldBox CreatesStaticField() => new StaticFieldBox();
                public static int AccessesStaticField() => StaticFieldBox.Field;
                public static StaticCtorBox CreatesStaticCtor() => new StaticCtorBox();
                public static int AccessesStaticProp() => StaticPropBox.Prop;
                public static int Plain(int n) => n + 1;
            }
            """;

        var (compilation, tree, session) = CreateSession(source);
        var token = TestContext.CurrentContext.CancellationToken;

        foreach (var name in new[] { "CreatesStaticField", "AccessesStaticField", "CreatesStaticCtor", "AccessesStaticProp" })
        {
            var (method, syntax) = await FindMethodAsync(compilation, tree, name);
            Assert.That(session.MayReachCallPrecondition(method, syntax, token), Is.True, name);
        }

        var (plain, plainSyntax) = await FindMethodAsync(compilation, tree, "Plain");

        Assert.That(session.MayReachCallPrecondition(plain, plainSyntax, token), Is.False);
    }

    [Test]
    public async Task MayReachCallPreconditionCachesTransitiveTargetsInitializersAndDelegates()
    {
        const string source = """
            using System;
            using SharpProof.Attributes;

            public static class TransitiveTarget
            {
                public static int Leaf(int x)
                {
                    Contract.Requires(x > 0);
                    return x;
                }

                public static int Mid(int x) => Leaf(x);
                public static int PlainLeaf(int x) => x + 1;
                public static int MidWithPlainAndMid(int x) => PlainLeaf(x) + Mid(x);
                public static int Caller1(int x) => Mid(x);
                public static int Caller2(int x) => Mid(x);
                public static int CallerWithPlainThenLeaf(int x) => MidWithPlainAndMid(x);
                public static int CallerOfPlainOnly(int x) => PlainLeaf(x);
                public static int CallsDelegate(Func<int, int> fn, int x) => fn(x);
            }

            public sealed class IndirectInitHolder
            {
                private readonly int _a = TransitiveTarget.Mid(1);
                private readonly int _b = TransitiveTarget.PlainLeaf(2);
            }

            public static class InitCallers
            {
                public static IndirectInitHolder CreateFirst() => new IndirectInitHolder();
                public static IndirectInitHolder CreateSecond() => new IndirectInitHolder();
            }
            """;

        var (compilation, tree, session) = CreateSession(source);
        var token = TestContext.CurrentContext.CancellationToken;

        var (caller1, caller1Syntax) = await FindMethodAsync(compilation, tree, "Caller1");

        Assert.That(session.MayReachCallPrecondition(caller1, caller1Syntax, token), Is.True);

        var (caller2, caller2Syntax) = await FindMethodAsync(compilation, tree, "Caller2");

        Assert.That(session.MayReachCallPrecondition(caller2, caller2Syntax, token), Is.True);

        var (plainThenLeaf, plainThenLeafSyntax) = await FindMethodAsync(compilation, tree, "CallerWithPlainThenLeaf");

        Assert.That(session.MayReachCallPrecondition(plainThenLeaf, plainThenLeafSyntax, token), Is.True);

        var (plainOnly, plainOnlySyntax) = await FindMethodAsync(compilation, tree, "CallerOfPlainOnly");

        Assert.That(session.MayReachCallPrecondition(plainOnly, plainOnlySyntax, token), Is.False);

        var (callsDelegate, callsDelegateSyntax) = await FindMethodAsync(compilation, tree, "CallsDelegate");

        Assert.That(session.MayReachCallPrecondition(callsDelegate, callsDelegateSyntax, token), Is.False);

        var (create1, create1Syntax) = await FindMethodAsync(compilation, tree, "CreateFirst");

        Assert.That(session.MayReachCallPrecondition(create1, create1Syntax, token), Is.True);

        var (create2, create2Syntax) = await FindMethodAsync(compilation, tree, "CreateSecond");

        Assert.That(session.MayReachCallPrecondition(create2, create2Syntax, token), Is.True);

        var model = compilation.GetSemanticModel(tree);
        var methodOp = model.GetOperation(caller1Syntax, token)!;

        Assert.That(session.GetMemberInitializerContractIntrinsicViolations(methodOp), Is.Empty);
    }

    [Test]
    public async Task MayReachCallPreconditionFastPathsCoverEmptyUncalledAliasedTopLevelAndMetadataReferences()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var minimalRefs = TestMetadataReferences.ForFileNames(
            ["System.Runtime.dll", "System.Private.CoreLib.dll", "netstandard.dll"],
            sort: false
        );

        (CSharpCompilation Compilation, SyntaxTree Tree, CompilerSemanticSession Session) CreateMinimal(string source)
        {
            var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp12));
            var comp = CSharpCompilation.Create(
                "MinimalPreconditionSubject",
                [tree],
                minimalRefs,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
            );
            CompilationAssert.NoErrors(comp);
            return (comp, tree, new CompilerSemanticSession(comp, token));
        }

        var (emptyComp, emptyTree, emptySession) = CreateMinimal(
            """
            public static class NoContracts
            {
                public static int A(int x) => B(x);
                public static int B(int x) => x + 1;
            }
            """
        );
        var (emptyA, emptyASyntax) = await FindMethodAsync(emptyComp, emptyTree, "A");

        Assert.That(emptySession.MayReachCallPrecondition(emptyA, emptyASyntax, token), Is.False);

        var (uncalledComp, uncalledTree, uncalledSession) = CreateMinimal(
            """
            using SharpProof.Attributes;
            public static class UncalledSubject
            {
                public static int UnusedTrigger(int x)
                {
                    Contract.Requires(x > 0);
                    return x;
                }
                public static int Caller(int x) => Helper(x);
                public static int Helper(int x) => x + 1;
            }
            """
        );
        var (uncalledCaller, uncalledCallerSyntax) = await FindMethodAsync(uncalledComp, uncalledTree, "Caller");

        Assert.That(uncalledSession.MayReachCallPrecondition(uncalledCaller, uncalledCallerSyntax, token), Is.False);

        var (calledComp, calledTree, calledSession) = CreateMinimal(
            """
            using SharpProof.Attributes;
            public static class CalledSubject
            {
                public static int Trigger(int x)
                {
                    Contract.Requires(x > 0);
                    return x;
                }
                public static int Caller(int x) => Trigger(x);
                public static int Unrelated(int x) => x + 1;
            }
            """
        );
        var (calledCaller, calledCallerSyntax) = await FindMethodAsync(calledComp, calledTree, "Caller");
        var (calledUnrelated, calledUnrelatedSyntax) = await FindMethodAsync(calledComp, calledTree, "Unrelated");

        Assert.That(calledSession.MayReachCallPrecondition(calledCaller, calledCallerSyntax, token), Is.True);
        Assert.That(calledSession.MayReachCallPrecondition(calledUnrelated, calledUnrelatedSyntax, token), Is.False);

        var (aliasComp, aliasTree, aliasSession) = CreateMinimal(
            """
            using NN = SharpProof.Attributes.NonNullAttribute;
            using SharpProof.Attributes;
            public sealed class AliasSubject
            {
                public static int WithGlobal([global::SharpProof.Attributes.NonNull] string s) => s.Length;
                public static int WithAlias([NN] string s) => s.Length;
                public static int CallsGlobal(string s) => WithGlobal(s);
                public static int CallsAlias(string s) => WithAlias(s);
                [EnforcePure]
                public int Prop
                {
                    [DoesNotThrow]
                    get => 42;
                }
            }
            """
        );
        var (callsGlobal, callsGlobalSyntax) = await FindMethodAsync(aliasComp, aliasTree, "CallsGlobal");
        var (callsAlias, callsAliasSyntax) = await FindMethodAsync(aliasComp, aliasTree, "CallsAlias");

        Assert.That(aliasSession.MayReachCallPrecondition(callsGlobal, callsGlobalSyntax, token), Is.True);
        Assert.That(aliasSession.MayReachCallPrecondition(callsAlias, callsAliasSyntax, token), Is.True);

        var propSymbol = aliasComp.GetTypeByMetadataName("AliasSubject")!.GetMembers("Prop").OfType<IPropertySymbol>().Single();

        Assert.That(aliasSession.Attributes.Select(propSymbol.GetMethod!), Is.EqualTo(ContractSelectionFeatures.Effects));

        var topLevelTree = CSharpSyntaxTree.ParseText(
            """
            using SharpProof.Attributes;
            Contract.Requires(args.Length >= 0);
            static int Plain(int x) => x + 1;
            """,
            new CSharpParseOptions(LanguageVersion.CSharp12)
        );
        var topLevelComp = CSharpCompilation.Create(
            "TopLevelPreconditionSubject",
            [topLevelTree],
            minimalRefs,
            new CSharpCompilationOptions(OutputKind.ConsoleApplication)
        );
        var topLevelSession = new CompilerSemanticSession(topLevelComp, token);
        var topLevelLocal = (await topLevelTree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<LocalFunctionStatementSyntax>()
            .Single();
        var topLevelLocalSymbol = (IMethodSymbol)topLevelComp.GetSemanticModel(topLevelTree).GetDeclaredSymbol(topLevelLocal)!;

        Assert.That(topLevelSession.MayReachCallPrecondition(topLevelLocalSymbol, topLevelLocal, token), Is.False);

        var depTree = CSharpSyntaxTree.ParseText(
            """
            using SharpProof.Attributes;
            public static class DepLib
            {
                public static int Checked([NonNull] string s) => s.Length;
            }
            """,
            new CSharpParseOptions(LanguageVersion.CSharp12)
        );
        var depComp = CSharpCompilation.Create(
            "DepLibWithContracts",
            [depTree],
            minimalRefs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        using var peStream = new MemoryStream();

        Assert.That(depComp.Emit(peStream).Success, Is.True);
        peStream.Position = 0;
        var depRef = MetadataReference.CreateFromStream(peStream);

        var consumerTree = CSharpSyntaxTree.ParseText(
            """
            public static class Consumer
            {
                public static int CallDep(string s) => DepLib.Checked(s);
            }
            """,
            new CSharpParseOptions(LanguageVersion.CSharp12)
        );
        var consumerComp = CSharpCompilation.Create(
            "ConsumerOfDepLib",
            [consumerTree],
            [.. minimalRefs, depRef],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var consumerSession = new CompilerSemanticSession(consumerComp, token);
        var (callDep, callDepSyntax) = await FindMethodAsync(consumerComp, consumerTree, "CallDep");

        Assert.That(consumerSession.MayReachCallPrecondition(callDep, callDepSyntax, token), Is.True);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task MayReachCallPreconditionTracksGlobalUsingTypeAliasAcrossTrees(bool globalUsingFirst)
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var minimalRefs = TestMetadataReferences.ForFileNames(
            ["System.Runtime.dll", "System.Private.CoreLib.dll", "netstandard.dll"],
            sort: false
        );
        var parseOptions = new CSharpParseOptions(LanguageVersion.CSharp12);
        var globalUsingTree = CSharpSyntaxTree.ParseText(
            "global using NN = SharpProof.Attributes.NonNullAttribute;",
            parseOptions
        );
        var targetTree = CSharpSyntaxTree.ParseText(
            """
            public static class Target
            {
                public static int Checked([NN] string s) => s.Length;
                public static int Caller(string s) => Checked(s);
                public static int Unrelated(int x) => x + 1;
            }
            """,
            parseOptions
        );
        SyntaxTree[] trees = globalUsingFirst ? [globalUsingTree, targetTree] : [targetTree, globalUsingTree];
        var compilation = CSharpCompilation.Create(
            "GlobalUsingTypeAliasSubject",
            trees,
            minimalRefs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);
        var session = new CompilerSemanticSession(compilation, token);
        var (checkedMethod, _) = await FindMethodAsync(compilation, targetTree, "Checked");
        var (caller, callerSyntax) = await FindMethodAsync(compilation, targetTree, "Caller");
        var (unrelated, unrelatedSyntax) = await FindMethodAsync(compilation, targetTree, "Unrelated");

        Assert.That(session.MayReachCallPrecondition(caller, callerSyntax, token), Is.True);
        Assert.That(session.HasPotentialCallPreconditions(checkedMethod), Is.True);
        Assert.That(session.MayReachCallPrecondition(unrelated, unrelatedSyntax, token), Is.False);
        Assert.That(session.HasPotentialCallPreconditions(unrelated), Is.False);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task MayReachCallPreconditionTracksGlobalUsingNamespaceAliasAcrossTrees(bool globalUsingFirst)
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var minimalRefs = TestMetadataReferences.ForFileNames(
            ["System.Runtime.dll", "System.Private.CoreLib.dll", "netstandard.dll"],
            sort: false
        );
        var parseOptions = new CSharpParseOptions(LanguageVersion.CSharp12);
        var globalUsingTree = CSharpSyntaxTree.ParseText(
            "global using SPA = SharpProof.Attributes;",
            parseOptions
        );
        var targetTree = CSharpSyntaxTree.ParseText(
            """
            public static class Target
            {
                public static int Checked([SPA::NonNull] string s) => s.Length;
                public static int Caller(string s) => Checked(s);
            }
            """,
            parseOptions
        );
        SyntaxTree[] trees = globalUsingFirst ? [globalUsingTree, targetTree] : [targetTree, globalUsingTree];
        var compilation = CSharpCompilation.Create(
            "GlobalUsingNamespaceAliasSubject",
            trees,
            minimalRefs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);
        var session = new CompilerSemanticSession(compilation, token);
        var (checkedMethod, _) = await FindMethodAsync(compilation, targetTree, "Checked");
        var (caller, callerSyntax) = await FindMethodAsync(compilation, targetTree, "Caller");

        Assert.That(session.MayReachCallPrecondition(caller, callerSyntax, token), Is.True);
        Assert.That(session.HasPotentialCallPreconditions(checkedMethod), Is.True);
    }

    [Test]
    public async Task MayReachCallPreconditionTracksUncalledGlobalUsingAliasPrecondition()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var minimalRefs = TestMetadataReferences.ForFileNames(
            ["System.Runtime.dll", "System.Private.CoreLib.dll", "netstandard.dll"],
            sort: false
        );
        var parseOptions = new CSharpParseOptions(LanguageVersion.CSharp12);
        var globalUsingTree = CSharpSyntaxTree.ParseText(
            "global using NN = SharpProof.Attributes.NonNullAttribute;",
            parseOptions
        );
        var targetTree = CSharpSyntaxTree.ParseText(
            """
            public static class Target
            {
                public static int Checked([NN] string s) => s.Length;
                public static int Unrelated(int x) => x + 1;
            }
            """,
            parseOptions
        );
        var compilation = CSharpCompilation.Create(
            "UncalledGlobalUsingAliasSubject",
            [targetTree, globalUsingTree],
            minimalRefs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);
        var session = new CompilerSemanticSession(compilation, token);
        var (checkedMethod, _) = await FindMethodAsync(compilation, targetTree, "Checked");
        var (unrelated, unrelatedSyntax) = await FindMethodAsync(compilation, targetTree, "Unrelated");

        Assert.That(session.MayReachCallPrecondition(unrelated, unrelatedSyntax, token), Is.False);
        Assert.That(session.HasPotentialCallPreconditions(checkedMethod), Is.True);
    }

    [Test]
    public async Task MayReachCallPreconditionGlobalUsingNonContractAliasIsNegativeControl()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var minimalRefs = TestMetadataReferences.ForFileNames(
            ["System.Runtime.dll", "System.Private.CoreLib.dll", "netstandard.dll"],
            sort: false
        );
        var parseOptions = new CSharpParseOptions(LanguageVersion.CSharp12);
        var globalUsingTree = CSharpSyntaxTree.ParseText(
            "global using MyTag = CustomTags.MyTagAttribute;",
            parseOptions
        );
        var targetTree = CSharpSyntaxTree.ParseText(
            """
            namespace CustomTags
            {
                public sealed class MyTagAttribute : System.Attribute { }
            }
            public static class Target
            {
                public static int NotChecked([MyTag] string s) => s.Length;
                public static int Caller(string s) => NotChecked(s);
            }
            """,
            parseOptions
        );
        var compilation = CSharpCompilation.Create(
            "GlobalUsingNonContractAliasSubject",
            [targetTree, globalUsingTree],
            minimalRefs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);
        var session = new CompilerSemanticSession(compilation, token);
        var (notChecked, _) = await FindMethodAsync(compilation, targetTree, "NotChecked");
        var (caller, callerSyntax) = await FindMethodAsync(compilation, targetTree, "Caller");

        Assert.That(session.MayReachCallPrecondition(caller, callerSyntax, token), Is.False);
        Assert.That(session.HasPotentialCallPreconditions(notChecked), Is.False);
    }
}
