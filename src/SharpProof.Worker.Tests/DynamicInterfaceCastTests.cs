using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// An object whose class implements IDynamicInterfaceCastable runs its own code
// when a cast, a type test or an array store asks it for an interface. That
// code may write anything, throw, and answer differently each time.
[TestFixture]
public sealed class DynamicInterfaceCastTests
{
    private const string Types = """
        using System;
        using System.Collections.Generic;
        using System.Runtime.InteropServices;
        using SharpProof.Attributes;
        public interface IFoo { }
        public class Base { }
        public sealed class Sealed { }
        public class Plain : IFoo { }
        public sealed class Castable : Base, IDynamicInterfaceCastable
        {
            public static int Calls;
            public bool IsInterfaceImplemented(RuntimeTypeHandle type, bool throwIfNotImplemented)
            {
                Calls++;
                return (Calls & 1) == 1 ? true : throw new ApplicationException();
            }
            public RuntimeTypeHandle GetInterfaceImplementation(RuntimeTypeHandle type) => default;
        }
        """;

    [TestCase("[DoesNotThrow] public static bool M(object o) => o is IFoo;")]
    [TestCase("[EnforcePure] public static bool M(object o) => o is IFoo;")]
    [TestCase("[ZeroAllocations] public static bool M(object o) => o is IFoo;")]
    [TestCase(
        "public static bool M(object o) { Contract.Ensures(Contract.Result<bool>()); var a = o is IFoo; var b = o is IFoo; return a == b; }"
    )]
    [TestCase("[DoesNotThrow] public static bool M(Base o) => o is IFoo;")]
    [TestCase("[DoesNotThrow] public static object M(object o) => o as IFoo;")]
    [TestCase("[EnforcePure] public static object M(object o) => o as IFoo;")]
    [TestCase("[EnforcePure] public static void M(object o) { var f = (IFoo)o; }")]
    [TestCase("[DoesNotThrow] public static void M(object o) { if (o is IFoo) { var f = (IFoo)o; } }")]
    [TestCase("[DoesNotThrow] public static bool M(object o) => o is IFoo f;")]
    [TestCase("[DoesNotThrow] public static bool M(object o) => o is not IFoo;")]
    [TestCase("[DoesNotThrow] public static bool M(object o) => o is IFoo or string;")]
    [TestCase("[DoesNotThrow] public static bool M(object o) => o is IFoo { };")]
    [TestCase("[DoesNotThrow] public static int M(object o) { switch (o) { case IFoo: return 1; default: return 0; } }")]
    [TestCase("[DoesNotThrow] public static int M(object o) => o switch { IFoo => 1, _ => 0 };")]
    [TestCase("[DoesNotThrow] public static bool M<T>(T o) => o is IFoo;")]
    [TestCase("static bool H(object o) => o is IFoo; [DoesNotThrow] public static bool M(object o) => H(o);")]
    // The program's own object: the answer is its code's, not the C# conversion's.
    [TestCase("public static bool M() { Contract.Ensures(!Contract.Result<bool>()); object o = new Castable(); return o is IFoo; }")]
    [TestCase(
        "public static bool M() { Contract.Ensures(Contract.Result<bool>()); object o = new Castable(); return (o as IFoo) == null; }"
    )]
    [TestCase("[DoesNotThrow] public static bool M() { object o = new Castable(); return o is IFoo; }")]
    // And a cast that succeeds is not refuted.
    [TestCase("[DoesNotThrow] public static void M() { object o = new Castable(); var f = (IFoo)o; }")]
    // A store into an array of an interface asks the stored object again.
    [TestCase("[DoesNotThrow] public static void M(IFoo f) { var a = new IFoo[1]; a[0] = f; }")]
    [TestCase("[DoesNotThrow] public static void M(IFoo f) { var a = new IFoo[] { f }; }")]
    [TestCase("[DoesNotThrow] public static void M(IFoo f) { IFoo[] a = [f]; }")]
    [TestCase("static void P(params IFoo[] a) { } [DoesNotThrow] public static void M(IFoo f) { P(f); }")]
    [TestCase("[DoesNotThrow] public static void M(IFoo f) { var l = new List<IFoo>(); l.Add(f); }")]
    [TestCase(
        "public static int M(List<IFoo> a, IFoo f) { Contract.Requires(a != null && a.Count > 0); Contract.Ensures(Contract.Result<int>() > 0); a[0] = f; return a.Count; }"
    )]
    [TestCase(
        "public static int M(List<IFoo> a, IFoo f) { Contract.Requires(a != null); Contract.Ensures(Contract.Result<int>() > 0); a.Add(f); return a.Count; }"
    )]
    [TestCase(
        "public static int M(List<IFoo> a, IFoo f) { Contract.Requires(a != null); Contract.Ensures(Contract.Result<int>() > 0); a.Insert(0, f); return a.Count; }"
    )]
    [TestCase("[DoesNotThrow] public static void M(IFoo f) { var l = new Stack<IFoo>(); l.Push(f); }")]
    [TestCase("[DoesNotThrow] public static void M(IFoo f) { var l = new Queue<IFoo>(); l.Enqueue(f); }")]
    [TestCase(
        "public static bool M(Queue<IFoo> q, IFoo f) { Contract.Requires(q != null && q.Count == 0 && f != null); Contract.Ensures(Contract.Result<bool>()); q.Enqueue(f); if (q.Count != 1) return true; return q.Dequeue() == f; }"
    )]
    [TestCase(
        "public static bool M(Stack<IFoo> s, IFoo f) { Contract.Requires(s != null && s.Count == 0 && f != null); Contract.Ensures(Contract.Result<bool>()); s.Push(f); if (s.Count != 1) return true; return s.Pop() == f; }"
    )]
    public async Task ClaimsOverAnInterfaceCheckStayUnknown(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        Assert.That((await ResultAsync(member)).Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown));
    }

    // No object's code runs: a sealed source or one that declares the
    // interface, a class target, a struct's box, a `new` of a class that does
    // not implement it, and an array of exactly object.
    [TestCase("[DoesNotThrow] public static bool M(Sealed o) => o is IFoo;")]
    [TestCase("[DoesNotThrow] public static bool M(Plain o) => o is IFoo;")]
    [TestCase("[DoesNotThrow] public static bool M(object o) => o is Base;")]
    [TestCase("[DoesNotThrow] public static bool M(string o) => o is IComparable;")]
    [TestCase("public static bool M(int x) { Contract.Ensures(Contract.Result<bool>()); object o = x; return o is int; }")]
    [TestCase("[DoesNotThrow] public static void M() { var a = new IFoo[] { new Plain() }; }")]
    [TestCase("[EnforcePure] public static void M(object o) { var a = new object[] { o }; }")]
    public async Task ClaimsThatRunNoObjectCodeAreProven(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);
        using var project = await ShadowTestProject.CreateAsync(Types + "\npublic static class C { " + member + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete), response.FailureReason.ToString());
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal)
            && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
