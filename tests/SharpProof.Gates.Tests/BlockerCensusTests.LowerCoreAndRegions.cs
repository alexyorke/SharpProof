using NUnit.Framework;
using SharpProof.Gates.Corpus;

namespace SharpProof.Gates.Test;

public sealed partial class BlockerCensusTests
{
    [TestCase(
        "public static class C { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.Synchronized)] public static int M(int x) => x + 1; }"
    )]
    [TestCase(
        "public sealed class C { private int _n; [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.Synchronized)] public int M() => _n; }"
    )]
    [TestCase(
        "public static class C { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.Synchronized)] public static int M(int x) { try { return 10 / x; } catch (System.DivideByZeroException) { return 0; } } }"
    )]
    [TestCase(
        "public static class C { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.Synchronized)] public static int M(int x) { try { return x + 1; } finally { x = 0; } } }"
    )]
    [TestCase(
        "public static class C { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.Synchronized)] public static System.Collections.Generic.IEnumerable<int> M() { yield return 1; } }"
    )]
    [TestCase(
        "public static class C { public static int M<T>(int x) where T : System.Exception { try { return 10 / x; } catch (T) { return 0; } } }"
    )]
    [TestCase(
        "public static class C { public static string M<T>(int x) where T : System.Exception { try { return (10 / x).ToString(); } catch (T ex) { return ex.Message; } } }"
    )]
    [TestCase(
        "public static class C { public static int M<T>(int x, bool flag) where T : System.Exception { try { return 10 / x; } catch (T ex) when (flag && ex != null) { return 0; } } }"
    )]
    [TestCase(
        "public static class C { public static int M<T>(int x) where T : System.Exception { try { return 10 / x; } catch (T) { throw; } } }"
    )]
    [TestCase(
        "public static class C { public static int M<TBase, TDerived>(int x) where TBase : System.IO.IOException where TDerived : TBase { try { return 10 / x; } catch (TDerived) { return 0; } } }"
    )]
    [TestCase(
        "public sealed class Runner<TException> where TException : System.Exception { public int M(int x) { try { return 10 / x; } catch (TException) { return 0; } } }"
    )]
    [TestCase(
        "public static class C { public static int M(int x) { try { return 10 / x; } catch (System.Exception ex) when (ex is System.DivideByZeroException dz && dz.HResult != 0) { return 1; } } }"
    )]
    public void SynchronizedEntriesAndGenericCatchesLowerExactlyInCensus(string source)
    {
        ArgumentNullException.ThrowIfNull(source);

        var (compilation, declaration) = Compile(source);
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }

    [TestCase("public int M() => 1;")]
    [TestCase("public static int M() => 1;")]
    public void SynchronizedValueTypeMembersReportTypeLoadFailure(string method)
    {
        var source = "using System.Runtime.CompilerServices; public struct S { [MethodImpl(MethodImplOptions.Synchronized)] " + method + " }";
        var (compilation, declaration) = Compile(source);
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(new[] { "ContractBinding: UnsupportedTarget: synchronized member on a value type" }));
    }

    [Test]
    public void SynchronizedMethodReportsLockEffectSiteInCensus()
    {
        var source =
            "public static class C { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.Synchronized)] public static int M(int x) => x + 1; }";
        var (compilation, declaration) = Compile(source);
        var sites = BlockerCensus.EffectSites(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(sites, Does.Contain("lock"));
    }
}
