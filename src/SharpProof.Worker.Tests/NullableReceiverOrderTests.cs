using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// A member of Nullable<T> takes the place that holds the value before the
// arguments, and reads it when it runs: after the arguments.
[TestFixture]
public sealed class NullableReceiverOrderTests
{
    private const string Types = """
        using SharpProof.Attributes;
        public sealed class Holder
        {
            public int? Field;
            public static int? Shared;
            public int Clear() { Field = null; return 0; }
            public static int ClearShared() { Shared = null; return 0; }
        }
        public struct Wrapper { public int? Inner; }
        public readonly struct S { public readonly int Value; public S(int value) { Value = value; } }
        public static class Writers
        {
            public static int Nothing(int? ignored) => 0;
            public static int? One() => 1;
            public static object Boxed(int? ignored) => null;
            public static int Overwrite(int?[] values) { values[0] = null; return 0; }
            public static int Direct(ref int? place) => place.GetValueOrDefault(Nothing(place = null));
            public static int Aliased(ref int? place, ref int? other) => place.GetValueOrDefault(Nothing(other = null));
            public static int ReadOnlyAliased(in int? place, ref int? other) => place.GetValueOrDefault(Nothing(other = null));
        }
        """;

    // Each claim that the method returns `claimed` is false: execution gives
    // something else.
    // A local or parameter that the argument assigns.
    [TestCase(1, "", "int? n = 1; return n.GetValueOrDefault(Writers.Nothing(n = null));")]
    [TestCase(1, "", "int? n = 1; return n.GetValueOrDefault((n = null) ?? 0);")]
    [TestCase(1, "int? n", "n = 1; return n.GetValueOrDefault(Writers.Nothing(n = null));")]
    [TestCase(1, "", "var b = true; int? n = 1; return n.GetValueOrDefault(b ? Writers.Nothing(n = null) : 0);")]
    [TestCase(1, "", "int? n = 1; return (n).GetValueOrDefault(Writers.Nothing(n = null));")]
    [TestCase(1, "", "S? s = new S(1); return s.GetValueOrDefault(new S(Writers.Nothing((s = null) is null ? 0 : 1))).Value;")]
    // Equals(object) against an object, a boxed T and a boxed T?.
    [TestCase(false, "", "int? n = 1; return n.Equals(Writers.Boxed(n = null));")]
    [TestCase(true, "", "int? n = 1; return n.Equals(Writers.Nothing(n = null) + 1);")]
    [TestCase(false, "", "int? n = 1; return n.Equals(n = null);")]
    // A field, an element and a field of a struct, whose reads are unknown
    // values, so no read of one is taken to equal another.
    [TestCase(1, "", "var h = new Holder(); h.Field = 1; return h.Field.GetValueOrDefault(h.Clear());")]
    [TestCase(1, "", "var h = new Holder(); h.Field = 1; return h.Field.GetValueOrDefault((h.Field = null) ?? 0);")]
    [TestCase(1, "", "Holder.Shared = 1; return Holder.Shared.GetValueOrDefault(Holder.ClearShared());")]
    [TestCase(1, "", "var a = new int?[1]; a[0] = 1; return a[0].GetValueOrDefault(Writers.Overwrite(a));")]
    [TestCase(1, "", "var w = new Wrapper(); w.Inner = 1; return w.Inner.GetValueOrDefault((w = default).Inner ?? 0);")]
    [TestCase(false, "", "var h = new Holder(); h.Field = 1; return h.Field.Equals(Writers.Boxed(h.Field = null));")]
    [TestCase(
        true,
        "",
        "var h = new Holder(); h.Field = 1; var before = h.Field.GetValueOrDefault(); return before == h.Field.GetValueOrDefault(h.Clear());"
    )]
    [TestCase(
        true,
        "",
        "Holder.Shared = 1; var before = Holder.Shared.GetValueOrDefault(); return before == Holder.Shared.GetValueOrDefault(Holder.ClearShared());"
    )]
    [TestCase(
        true,
        "",
        "var a = new int?[1]; a[0] = 1; var before = a[0].GetValueOrDefault(); return before == a[0].GetValueOrDefault(Writers.Overwrite(a));"
    )]
    [TestCase(
        true,
        "",
        "var w = new Wrapper(); w.Inner = 1; var before = w.Inner.GetValueOrDefault(); return before == w.Inner.GetValueOrDefault((w = default).Inner ?? 0);"
    )]
    [TestCase(
        true,
        "",
        "var w = new Wrapper(); w.Inner = 1; var before = w.Inner.GetValueOrDefault(); return before == w.Inner.GetValueOrDefault(Writers.Nothing((w = default).Inner));"
    )]
    [TestCase(
        true,
        "",
        "var w = new Wrapper(); w.Inner = 1; ref int? r = ref w.Inner; var before = r.GetValueOrDefault(); return before == r.GetValueOrDefault(Writers.Nothing((w = default).Inner));"
    )]
    // A receiver passed by reference that is not a local or by-value
    // parameter.
    [TestCase(1, "", "int? n = 1; ref int? r = ref n; return r.GetValueOrDefault(Writers.Nothing(n = null));")]
    [TestCase(1, "ref int? n", "n = 1; return n.GetValueOrDefault(Writers.Nothing(n = null));")]
    [TestCase(1, "", "var b = true; int? n = 1; int? m = 1; return (b ? ref n : ref m).GetValueOrDefault(Writers.Nothing(n = null));")]
    [TestCase(1, "", "int? n = 1; int? m = 1; ref int? r = ref m; return (r = ref n).GetValueOrDefault(Writers.Nothing(n = null));")]
    [TestCase(1, "", "int? n = 1; return Writers.Direct(ref n);")]
    [TestCase(1, "", "int? n = 1; return Writers.Aliased(ref n, ref n);")]
    [TestCase(1, "", "int? n = 1; return Writers.ReadOnlyAliased(in n, ref n);")]
    // The integer members that take an argument.
    [TestCase(1, "", "var b = true; int x = 1; int y = 1; return (b ? ref x : ref y).CompareTo(x = 0);")]
    [TestCase(1, "", "int x = 1; int y = 1; ref int r = ref y; return (r = ref x).CompareTo(x = 0);")]
    [TestCase(1, "", "int x = 1; return x.CompareTo((x = 0) > 5 ? 1 : 0);")]
    [TestCase(false, "", "var b = true; int x = 1; int y = 1; return (b ? ref x : ref y).Equals((object)(x = 0));")]
    public async Task AReceiverTheArgumentsStoreIntoIsNotProven(object claimed, string parameters, string body)
    {
        var member = Member(claimed, parameters, body);

        Assert.That(Execute(member), Is.Not.EqualTo(claimed));

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    // What execution gives is still proven where the receiver is a variable of
    // this method, where no argument can store, and where C# copies the
    // receiver before the arguments.
    [TestCase(0, "", "int? n = 1; return n.GetValueOrDefault(Writers.Nothing(n = null));")]
    [TestCase(1, "", "int? n = 1; return n.GetValueOrDefault(Writers.Nothing(2));")]
    [TestCase(7, "", "int? n = null; return n.GetValueOrDefault(Writers.Nothing(2) + 7);")]
    [TestCase(1, "", "int? n = 1; return (n = 1).GetValueOrDefault(Writers.Nothing(n = null));")]
    [TestCase(1, "", "return Writers.One().GetValueOrDefault(Writers.Nothing(2));")]
    [TestCase(1, "", "S? s = new S(1); return s.GetValueOrDefault(new S(Writers.Nothing(2))).Value;")]
    [TestCase(true, "", "int? n = 1; return n.Equals(Writers.Boxed(n = null));")]
    [TestCase(true, "", "int? n = 1; return n.Equals(1);")]
    public async Task TheValueTheMemberReadsIsProven(object claimed, string parameters, string body)
    {
        var member = Member(claimed, parameters, body);

        Assert.That(Execute(member), Is.EqualTo(claimed));

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    // `C.M`, claiming that it returns `claimed`.
    private static string Member(object claimed, string parameters, string body)
    {
        System.ArgumentNullException.ThrowIfNull(claimed);
        System.ArgumentNullException.ThrowIfNull(parameters);
        System.ArgumentNullException.ThrowIfNull(body);
        var (type, ensures) = claimed is bool truth
            ? ("bool", truth ? "Contract.Result<bool>()" : "!Contract.Result<bool>()")
            : ("int", "Contract.Result<int>() == " + ((int)claimed).ToString(System.Globalization.CultureInfo.InvariantCulture));
        return "public static " + type + " M(" + parameters + ") { Contract.Ensures(" + ensures + "); " + body + " }";
    }

    private static string Source(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);
        return Types + "\npublic static class C { " + member + " }\n";
    }

    // What `C.M` returns when run, with the contract calls compiled out.
    private static object? Execute(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);
        var source = Source(member);
        using var image = new MemoryStream();
        var emission = TestCompilation
            .Create("NullableReceiverOracle", source)
            .RemoveAllSyntaxTrees()
            .AddSyntaxTrees(CSharpSyntaxTree.ParseText(source))
            .Emit(image);
        Assert.That(emission.Success, Is.True, string.Join("\n", emission.Diagnostics));
        image.Position = 0;
        var context = new System.Runtime.Loader.AssemblyLoadContext("NullableReceiverOracle", isCollectible: true);
        try
        {
            var method = context.LoadFromStream(image).GetType("C")!.GetMethod("M")!;
            return method.Invoke(
                null,
                [.. method.GetParameters().Select(static parameter => parameter.ParameterType == typeof(bool) ? (object)true : null)]
            );
        }
        finally
        {
            context.Unload();
        }
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);
        using var project = await ShadowTestProject.CreateAsync(Source(member));
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(
            response.RunStatus,
            Is.EqualTo(WorkerRunStatus.Complete),
            response.FailureReason + ": " + string.Join("; ", response.Errors.Select(static error => error.ToString()))
        );
        var claim = response.Manifest.Claims.Single(claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal) && claim.Kind == WorkerClaimKind.Postcondition
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
