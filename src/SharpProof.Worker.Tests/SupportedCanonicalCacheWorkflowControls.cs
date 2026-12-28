using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class SupportedCanonicalCacheWorkflowControls
{
    [TestCase("System.Array.Empty<T>()", "int", "long", false)]
    [TestCase("System.Array.Empty<T>()", "int", "int", true)]
    [TestCase("System.Array.Empty<T>()", "A", "B", false)]
    [TestCase("System.Array.Empty<T>()", "A", "A", true)]
    [TestCase("System.Collections.Generic.Comparer<T>.Default", "A", "A", true)]
    public async Task GenericHelperUsesTheConstructedRuntimeType(string getter, string first, string second, bool expected)
    {
        ArgumentNullException.ThrowIfNull(getter);
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);

        var source = $$"""
            #undef SHARPPROOF_CONTRACTS
            using SharpProof.Attributes;
            public sealed class A { }
            public sealed class B { }
            public static class Subject {
                static object Get<T>() => {{getter}};
                public static bool Target() {
                    Contract.Ensures(Contract.Result<bool>());
                    return object.ReferenceEquals(Get<{{first}}>(), Get<{{second}}>());
                }
            }
            """;
        await CheckRuntimeAndProofAsync(source, expected);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task DistinctClassComparersDoNotShareTheHelperSingleton(bool negate)
    {
        var source = $$"""
            #undef SHARPPROOF_CONTRACTS
            using SharpProof.Attributes;
            public sealed class A { }
            public sealed class B { }
            public static class Subject {
                static object Get<T>() => System.Collections.Generic.Comparer<T>.Default;
                public static bool Target() {
                    Contract.Ensures(Contract.Result<bool>());
                    return {{(negate ? "!" : "")}}object.ReferenceEquals(Get<A>(), Get<B>());
                }
            }
            """;
        // A replay cannot instantiate a user-defined comparer in the worker.
        await CheckRuntimeAndProofAsync(source, negate, symbolicComparer: true);
    }

    [TestCase("Get<int>()", "Get<long>()", false)]
    [TestCase("System.Array.Empty<int>()", "Get<int>()", true)]
    public async Task LocalFunctionsRetainEnclosingTypeArguments(string first, string second, bool expected)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);

        var source = $$"""
            #undef SHARPPROOF_CONTRACTS
            using SharpProof.Attributes;
            public static class Subject {
                static object Get<T>() {
                    static object Local() => System.Array.Empty<T>();
                    return Local();
                }
                public static bool Target() {
                    Contract.Ensures(Contract.Result<bool>());
                    return object.ReferenceEquals({{first}}, {{second}});
                }
            }
            """;
        await CheckRuntimeAndProofAsync(source, expected);
    }

    [TestCase("[]")]
    [TestCase("System.Array.Empty<Cell<T>>()")]
    public async Task TypedLocalRetainsClosedArrayIdentity(string initializer)
    {
        ArgumentNullException.ThrowIfNull(initializer);

        var source = $$"""
            #undef SHARPPROOF_CONTRACTS
            using SharpProof.Attributes;
            public sealed class Cell<T> { }
            public static class Subject {
                static object Get<T>() { Cell<T>[] values = {{initializer}}; return values; }
                public static bool Target() {
                    Contract.Ensures(Contract.Result<bool>());
                    return object.ReferenceEquals(Get<int>(), Get<long>());
                }
            }
            """;
        await CheckRuntimeAndProofAsync(source, false);
    }

    [Test]
    public async Task LocalGenericMethodHasSeparateCachesForClassArguments()
    {
        const string source = """
            #undef SHARPPROOF_CONTRACTS
            using SharpProof.Attributes;
            public sealed class A { }
            public sealed class B { }
            public static class Subject {
                public static bool Target() {
                    Contract.Ensures(Contract.Result<bool>());
                    return object.ReferenceEquals(Get<A>(), Get<B>());
                    static object Get<T>() => System.Array.Empty<T>();
                }
            }
            """;
        await CheckRuntimeAndProofAsync(source, false);
    }

    [Test]
    public async Task ForwardedTypeArgumentsKeepTheClosedOwnerIdentity()
    {
        const string source = """
            #undef SHARPPROOF_CONTRACTS
            using SharpProof.Attributes;
            public sealed class A { }
            public sealed class B { }
            public sealed class Box<T> { public static object Empty() => System.Array.Empty<Box<T>>(); }
            public static class Subject {
                static object Get<U>() => Box<U>.Empty();
                public static bool Target() {
                    Contract.Ensures(Contract.Result<bool>());
                    return object.ReferenceEquals(Get<A>(), Get<B>());
                }
            }
            """;
        await CheckRuntimeAndProofAsync(source, false);
    }

    [Test]
    public async Task OmittedParamsArraysRetainEnclosingTypeArguments()
    {
        const string source = """
            #undef SHARPPROOF_CONTRACTS
            using SharpProof.Attributes;
            public sealed class Cell<T> { }
            public static class Subject {
                static object Get<T>() {
                    static object Pack(params Cell<T>[] values) => values;
                    return Pack();
                }
                public static bool Target() {
                    Contract.Ensures(Contract.Result<bool>());
                    return object.ReferenceEquals(Get<int>(), Get<long>());
                }
            }
            """;
        await CheckRuntimeAndProofAsync(source, false);
    }

    [TestCase("static object Local() => System.Collections.Generic.Comparer<T>.Default; return Local();", "int", "long", false)]
    [TestCase("T[] local = System.Array.Empty<T>(); return local;", "A", "A", true)]
    [TestCase("T[] local = []; return local;", "A", "A", true)]
    [TestCase("static T[] Local() => System.Array.Empty<T>(); return Local();", "A", "A", true)]
    [TestCase("static T[] Local() => new T[0]; return Local();", "A", "A", false)]
    [TestCase("static object Local(T[] items) => items; return Local(System.Array.Empty<T>());", "A", "A", true)]
    [TestCase("static object Local(T[] items) => items; return Local([]);", "A", "A", true)]
    public async Task GenericHelpersKeepLocalCacheIdentities(string body, string first, string second, bool expected)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);

        var source = $$"""
            #undef SHARPPROOF_CONTRACTS
            using SharpProof.Attributes;
            public sealed class A { }
            public static class Subject {
                static object Get<T>() { {{body}} }
                public static bool Target() {
                    Contract.Ensures(Contract.Result<bool>());
                    return object.ReferenceEquals(Get<{{first}}>(), Get<{{second}}>());
                }
            }
            """;
        await CheckRuntimeAndProofAsync(source, expected);
    }

    [Test]
    public async Task GenericOwnerAlsoSpecializesTheSingletonType()
    {
        const string source = """
            #undef SHARPPROOF_CONTRACTS
            using SharpProof.Attributes;
            public sealed class A { }
            public sealed class B { }
            public static class Cache<T> { public static object Get() => System.Array.Empty<T>(); }
            public static class Subject {
                public static bool Target() {
                    Contract.Ensures(Contract.Result<bool>());
                    return object.ReferenceEquals(Cache<A>.Get(), Cache<B>.Get());
                }
            }
            """;
        await CheckRuntimeAndProofAsync(source, false);
    }

    [TestCase("System.Array.Empty<int>() == System.Array.Empty<int>()", true)]
    [TestCase("System.Array.Empty<Alias>() == System.Array.Empty<int>()", true)]
    [TestCase("System.Array.Empty<object?>() == System.Array.Empty<object>()", true)]
    [TestCase("System.Array.Empty<int>() != System.Array.Empty<int>()", false)]
    public async Task SameRuntimeElementTypeKeepsOneCacheIdentity(string expression, bool expected)
    {
        System.ArgumentNullException.ThrowIfNull(expression);

        var source =
            "#undef SHARPPROOF_CONTRACTS\n#nullable enable\nusing Alias = System.Int32; using SharpProof.Attributes; public static class Subject { "
            + "public static bool Target() { Contract.Ensures(Contract.Result<bool>()); return "
            + expression
            + "; } }";
        await CheckRuntimeAndProofAsync(source, expected);
    }

    private static async Task CheckRuntimeAndProofAsync(string source, bool expected, bool symbolicComparer = false)
    {
        ArgumentNullException.ThrowIfNull(source);
        using var image = new MemoryStream();
        Assert.That(TestCompilation.Create("SameCacheRuntime", source).Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new System.Runtime.Loader.AssemblyLoadContext("SameCacheRuntime", isCollectible: true);
        try
        {
            var target = runtime.LoadFromStream(image).GetType("Subject")!.GetMethod("Target")!.CreateDelegate<Func<bool>>();
            Assert.That(target(), Is.EqualTo(expected));
        }
        finally
        {
            runtime.Unload();
        }
        using var project = await ShadowTestProject.CreateAsync(source, cacheEnabled: false);
        using var worker = SharpProofWorker.Create(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.Errors, Is.Empty);
        var claim = response.ClaimResults.Single();
        if (symbolicComparer && !expected)
        {
            Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown));
            Assert.That(claim.Reason, Is.EqualTo(WorkerClaimReason.CounterexampleNotReplayable));
            return;
        }
        Assert.That(claim.Outcome, Is.EqualTo(expected ? WorkerClaimOutcome.Proven : WorkerClaimOutcome.Refuted), claim.Reason.ToString());
    }
}
