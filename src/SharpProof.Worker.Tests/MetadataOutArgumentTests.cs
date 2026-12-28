using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// Check both what survives an opaque call and what the call must invalidate.
[TestFixture]
public sealed class MetadataOutArgumentTests
{
    private const string Types = "using SharpProof.Attributes;\npublic static class S { public static int F; }\n";

    [TestCase(
        "public static int M(System.ReadOnlySpan<byte> input, int seed) { Contract.Ensures(Contract.Result<int>() == seed); int v = 0; try { System.Buffers.Binary.BinaryPrimitives.TryReadInt32BigEndian(input, out v); } catch { return seed; } return seed; }"
    )]
    [TestCase(
        "public static int M(string s) { Contract.Ensures(Contract.Result<int>() >= 0); return int.TryParse(s, out var v) && v >= 0 ? v : 0; }"
    )]
    [TestCase(
        "public static int M(string s, System.Span<byte> bytes, int seed) { Contract.Ensures(Contract.Result<int>() == seed); try { System.Convert.TryFromBase64String(s, bytes, out _); } catch { return seed; } return seed; }"
    )]
    [TestCase(
        "public static int M(string s) { Contract.Ensures(Contract.Result<int>() == 0 || Contract.Result<int>() == 1); return int.TryParse(s, out _) ? 1 : 0; }"
    )]
    [TestCase(
        "public static int M(System.ReadOnlySpan<char> s, System.Span<byte> bytes, int seed) { Contract.Ensures(Contract.Result<int>() == seed); try { System.Convert.FromHexString(s, bytes, out _, out _); } catch { return seed; } return seed; }"
    )]
    [TestCase(
        "public static int M(System.Collections.Generic.Dictionary<string, int> d, string k) { Contract.Ensures(Contract.Result<int>() >= -1); return d != null && d.TryGetValue(k, out var v) && v >= 0 ? v : -1; }"
    )]
    [TestCase(
        "public static int M(string s, int seed) { Contract.Ensures(Contract.Result<int>() == seed); var v = seed; var keep = seed; int.TryParse(s, out v); return keep; }"
    )]
    // A protected region runs the call as an unknown one, whatever the handler does.
    [TestCase(
        "public static int M(System.Text.Encoder e, System.ReadOnlySpan<char> chars, System.Span<byte> bytes, int seed) { Contract.Ensures(Contract.Result<int>() == seed); try { e.Convert(chars, bytes, true, out _, out _, out _); } catch { return seed; } return seed; }"
    )]
    [TestCase(
        "public static int M(ref System.Buffers.SequenceReader<byte> reader, int seed) { Contract.Ensures(Contract.Result<int>() == seed); try { reader.TryPeek(out _); } catch { return seed; } return seed; }"
    )]
    [TestCase(
        "public static int M(ref System.Buffers.SequenceReader<byte> reader, int seed) { Contract.Ensures(Contract.Result<int>() == seed); try { System.Buffers.SequenceReaderExtensions.TryReadBigEndian(ref reader, out int value); } catch { return seed; } return seed; }"
    )]
    [TestCase(
        "public static int M(System.ReadOnlySpan<char> s, int seed) { Contract.Ensures(Contract.Result<int>() == seed); try { System.Enum.TryParse<System.DayOfWeek>(s, true, out _); } catch { return seed; } return seed; }"
    )]
    [TestCase(
        "public static int M(System.ReadOnlySpan<char> s, int seed) { Contract.Ensures(Contract.Result<int>() == seed); try { System.DateTimeOffset.TryParse(s, null, System.Globalization.DateTimeStyles.None, out _); } catch { return seed; } return seed; }"
    )]
    [TestCase(
        "public static int M(System.ReadOnlySpan<char> s, int n) { Contract.Ensures(Contract.Result<int>() == n); try { System.DateTime.TryParse(s, null, System.Globalization.DateTimeStyles.None, out var value); } catch { return n; } return n; }"
    )]
    [TestCase(
        "public static int M(System.DateTime value, System.Span<byte> bytes, int seed) { Contract.Ensures(Contract.Result<int>() == seed); try { value.TryFormat(bytes, out _); } catch { return seed; } return seed; }"
    )]
    [TestCase(
        "public static int M(System.ReadOnlySpan<char> s, int n) { Contract.Ensures(Contract.Result<int>() == n); try { System.DateOnly.TryParseExact(s, \"yyyy-MM-dd\", null, System.Globalization.DateTimeStyles.None, out var date); } catch { return n; } return n; }"
    )]
    [TestCase(
        "public static int M(System.ReadOnlySpan<char> source, int seed) { Contract.Ensures(Contract.Result<int>() == seed); try { int.TryParse(source, out _); } catch { return seed; } return seed; }"
    )]
    [TestCase(
        "public static int M(System.ReadOnlySpan<byte> source, int seed) { Contract.Ensures(Contract.Result<int>() == seed); try { System.Buffers.Text.Utf8Parser.TryParse(source, out int value, out var count); } catch { return seed; } return seed; }"
    )]
    [TestCase(
        "public static int M(string s) { Contract.Ensures(Contract.Result<int>() == 1); int v = 0; try { int.TryParse(s, out v); } catch (System.Exception) { } return 1; }"
    )]
    [TestCase(
        "public static int M(string s, int seed) { Contract.Ensures(Contract.Result<int>() == seed); var keep = seed; int v = 0; try { int.TryParse(s, out v); } catch (System.Exception) { return keep; } return keep; }"
    )]
    [TestCase(
        "public static int M(System.Text.Json.JsonElement e, int seed) { Contract.Ensures(Contract.Result<int>() == seed); int value = 0; try { e.TryGetInt32(out value); } catch { return seed; } return seed; }"
    )]
    [TestCase(
        "public static int M(System.Text.Json.JsonElement e, string key) { Contract.Ensures(Contract.Result<int>() >= 0); try { return e.TryGetProperty(key, out var child) ? 1 : 0; } catch { return 0; } }"
    )]
    [TestCase(
        "public static int M(System.Span<byte> destination, int seed) { Contract.Ensures(Contract.Result<int>() == seed); int value = 1; try { System.Runtime.InteropServices.MemoryMarshal.Write(destination, in value); } catch { return seed; } return seed; }"
    )]
    [TestCase(
        "public static int M(System.ReadOnlySpan<char> s, int seed) { Contract.Ensures(Contract.Result<int>() == seed); try { System.Guid.TryParse(s, out _); } catch { } return seed; }"
    )]
    [TestCase(
        "public static int M(System.Collections.Generic.Dictionary<string, int> d, int[] a, int seed) { Contract.Ensures(Contract.Result<int>() == seed); try { d.TryGetValue(string.Empty, out a[0]); } catch { } return seed; }"
    )]
    public async Task OutArgumentsAreModeled(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    // The value the callee stores is unknown.
    [TestCase(
        "public static int M(System.Text.Decoder d, System.ReadOnlySpan<byte> bytes, System.Span<char> chars) { Contract.Ensures(Contract.Result<int>() == 0); int n = 0; try { d.Convert(bytes, chars, true, out n, out _, out _); } catch { return n; } return 0; }"
    )]
    [TestCase(
        "public static int M(System.Text.Encoder e, System.ReadOnlySpan<char> chars, System.Span<byte> bytes) { Contract.Ensures(Contract.Result<int>() == 0); int n = 0; try { e.Convert(chars, bytes, true, out _, out n, out _); } catch { } return n; }"
    )]
    [TestCase(
        "public static bool M(System.Text.Decoder d, System.ReadOnlySpan<byte> bytes, System.Span<char> chars) { Contract.Ensures(Contract.Result<bool>()); bool done = true; try { d.Convert(bytes, chars, true, out _, out _, out done); } catch { } return done; }"
    )]
    [TestCase(
        "[DoesNotThrow] public static void M(System.Text.Encoder e, System.ReadOnlySpan<char> chars, System.Span<byte> bytes) => e.Convert(chars, bytes, true, out _, out _, out _);"
    )]
    [TestCase(
        "public static byte M(ref System.Buffers.SequenceReader<byte> reader) { Contract.Ensures(Contract.Result<byte>() == 0); byte value = 0; try { reader.TryPeek(out value); } catch { return value; } return 0; }"
    )]
    [TestCase(
        "[DoesNotThrow] public static bool M(ref System.Buffers.SequenceReader<byte> reader, out byte value) => reader.TryPeek(out value);"
    )]
    [TestCase(
        "public static int M(ref System.Buffers.SequenceReader<byte> reader) { Contract.Ensures(Contract.Result<int>() == 0); int value = 0; try { System.Buffers.SequenceReaderExtensions.TryReadLittleEndian(ref reader, out value); } catch { return value; } return 0; }"
    )]
    [TestCase(
        "[DoesNotThrow] public static bool M(ref System.Buffers.SequenceReader<byte> reader, out long value) => System.Buffers.SequenceReaderExtensions.TryReadBigEndian(ref reader, out value);"
    )]
    [TestCase(
        "public static bool M(ref System.Buffers.SequenceReader<byte> reader) { Contract.Ensures(Contract.Result<bool>()); long before = reader.Consumed; System.Buffers.SequenceReaderExtensions.TryReadBigEndian(ref reader, out short value); return reader.Consumed == before; }"
    )]
    [TestCase(
        "[DoesNotThrow] public static bool M(System.ReadOnlySpan<char> s, out System.DayOfWeek value) => System.Enum.TryParse(s, out value);"
    )]
    [TestCase(
        "[DoesNotThrow] public static bool M(System.ReadOnlySpan<char> s, out System.DateTimeOffset value) => System.DateTimeOffset.TryParse(s, null, System.Globalization.DateTimeStyles.RoundtripKind, out value);"
    )]
    [TestCase(
        "[DoesNotThrow] public static bool M(System.ReadOnlySpan<char> s, out System.DateTime value) => System.DateTime.TryParse(s, null, System.Globalization.DateTimeStyles.None, out value);"
    )]
    [TestCase(
        "[DoesNotThrow] public static bool M(System.DateTimeOffset value, System.Span<char> chars, out int written) => value.TryFormat(chars, out written);"
    )]
    [TestCase(
        "public static int M(System.DateTime value, System.Span<byte> bytes) { Contract.Ensures(Contract.Result<int>() == 0); int count = 0; try { value.TryFormat(bytes, out count); } catch { return count; } return 0; }"
    )]
    [TestCase(
        "[DoesNotThrow] public static bool M(System.ReadOnlySpan<char> s, out System.DateOnly date) => System.DateOnly.TryParseExact(s, \"yyyy-MM-dd\", null, System.Globalization.DateTimeStyles.None, out date);"
    )]
    [TestCase(
        "public static int M(System.ReadOnlySpan<char> source) { Contract.Ensures(Contract.Result<int>() == 0); int value = 0; try { int.TryParse(source, out value); } catch { return value; } return 0; }"
    )]
    [TestCase(
        "[DoesNotThrow] public static bool M(System.ReadOnlySpan<char> source, out int value) => int.TryParse(source, System.Globalization.NumberStyles.Integer, null, out value);"
    )]
    [TestCase(
        "public static int M(System.ReadOnlySpan<byte> source) { Contract.Ensures(Contract.Result<int>() == 0); int value = 0; try { System.Buffers.Text.Utf8Parser.TryParse(source, out value, out _); } catch { return value; } return 0; }"
    )]
    [TestCase(
        "public static int M(System.ReadOnlySpan<byte> source) { Contract.Ensures(Contract.Result<int>() == 0); int count = 0; try { System.Buffers.Text.Utf8Parser.TryParse(source, out long value, out count, 'X'); } catch { } return count; }"
    )]
    [TestCase(
        "[DoesNotThrow] public static bool M(System.ReadOnlySpan<byte> source, out int value) => System.Buffers.Text.Utf8Parser.TryParse(source, out value, out _, '?');"
    )]
    [TestCase("public static int M(string s) { Contract.Ensures(Contract.Result<int>() == 0); int.TryParse(s, out var v); return v; }")]
    [TestCase(
        "public static int M(System.ReadOnlySpan<char> s, System.Span<byte> bytes) { Contract.Ensures(Contract.Result<int>() == 0); int n = 0; try { System.Convert.TryFromBase64Chars(s, bytes, out n); } catch { return n; } return 0; }"
    )]
    [TestCase(
        "[DoesNotThrow] public static bool M(string s, System.Span<byte> bytes, out int count) => System.Convert.TryFromBase64String(s, bytes, out count);"
    )]
    // A handler could see a value stored before a throw; a field may be read
    // by the callee itself.
    [TestCase(
        "public static int M(System.ReadOnlySpan<char> s, System.Span<byte> bytes) { Contract.Ensures(Contract.Result<int>() == 0); int n = 0; try { System.Convert.FromHexString(s, bytes, out n, out _); } catch { return n; } return 0; }"
    )]
    [TestCase(
        "public static int M(System.ReadOnlySpan<char> s, System.Span<byte> bytes) { Contract.Ensures(Contract.Result<int>() == 0); int n = 0; try { System.Convert.FromHexString(s, bytes, out _, out n); } catch { } return n; }"
    )]
    [TestCase(
        "public static int M(System.ReadOnlySpan<byte> input) { Contract.Ensures(Contract.Result<int>() == 0); int value = 0; try { System.Buffers.Binary.BinaryPrimitives.TryReadInt32BigEndian(input, out value); } catch { return value; } return 0; }"
    )]
    [TestCase(
        "[DoesNotThrow] public static bool M(System.ReadOnlySpan<byte> input, out int value) => System.Buffers.Binary.BinaryPrimitives.TryReadInt32LittleEndian(input, out value);"
    )]
    [TestCase(
        "public static int M(string s) { Contract.Ensures(Contract.Result<int>() == 0); int v = 0; try { int.TryParse(s, out v); } catch (System.Exception) { return v; } return 0; }"
    )]
    [TestCase(
        "public static int M(string s) { Contract.Ensures(Contract.Result<int>() == 0); int v = 0; try { int.TryParse(s, out v); } catch (System.Exception) { } return v; }"
    )]
    [TestCase(
        "public static int M(System.Text.Json.JsonElement e) { Contract.Ensures(Contract.Result<int>() == 0); int value = 0; try { e.TryGetInt32(out value); } catch { return value; } return 0; }"
    )]
    [TestCase(
        "public static int M(System.Text.Json.JsonElement e) { Contract.Ensures(Contract.Result<int>() == 0); int value = 0; try { e.TryGetInt32(out value); } catch { } return value; }"
    )]
    [TestCase(
        "[DoesNotThrow] public static bool M(System.Text.Json.JsonElement e, string key, out System.Text.Json.JsonElement value) => e.TryGetProperty(key, out value);"
    )]
    [TestCase("public static int M(string s) { Contract.Ensures(Contract.Result<int>() == 1); int.TryParse(s, out S.F); return 1; }")]
    [TestCase(
        "[DoesNotThrow] public static bool M(System.Span<byte> destination, int value) => System.Runtime.InteropServices.MemoryMarshal.TryWrite(destination, in value);"
    )]
    [TestCase(
        "public static int M(System.Span<byte> destination) { Contract.Ensures(Contract.Result<int>() == 0); int value = 0; System.Runtime.InteropServices.MemoryMarshal.Write(destination, in value); return value; }"
    )]
    [TestCase("[DoesNotThrow] public static bool M(System.ReadOnlySpan<char> s, out int value) => System.Enum.TryParse(s, out value);")]
    [TestCase(
        "public static long M(System.ReadOnlySpan<byte> s) { Contract.Ensures(Contract.Result<long>() == 0); long n = 0; try { System.Buffers.Binary.BinaryPrimitives.TryReadInt64BigEndian(s, out n); } catch { return n; } return 0; }"
    )]
    [TestCase(
        "public static int M(System.Collections.Generic.Dictionary<string, int> d, int[] a) { Contract.Ensures(Contract.Result<int>() == 0); a[0] = 0; try { d.TryGetValue(string.Empty, out a[0]); } catch { } return a[0]; }"
    )]
    public async Task UnknownOrUnadmittedOutArgumentsAreNotProven(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);
        using var project = await ShadowTestProject.CreateAsync(Types + "public static class C { " + member + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal)
            && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
