using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

internal sealed partial class NativeSpecifiedCallTests
{
    [TestCase("short", "int", "ToInt32", "value")]
    [TestCase("int", "byte", "ToByte", "(byte)value")]
    [TestCase("long", "uint", "ToUInt32", "(uint)value")]
    [TestCase("uint", "ulong", "ToUInt64", "(ulong)value")]
    [TestCase("int", "char", "ToChar", "(char)value")]
    [TestCase("bool", "short", "ToInt16", "(value ? (short)1 : (short)0)")]
    public async Task IntegralConversionsPreserveNormalValues(string source, string target, string method, string expected)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(expected);

        await CheckInterfaceArrayContractAsync(
            source + " value",
            "Contract.Ensures(Contract.Result<" + target + ">() == " + expected + "); return unchecked(System.Convert." + method + "(value));",
            WorkerClaimOutcome.Proven,
            target
        );
    }

    [Test]
    public async Task NarrowingKeepsOverflowAndInitializationEffects()
    {
        await CheckInterfaceArrayContractAsync(
            "int value",
            "Contract.Ensures(Contract.Result<byte>() == 0); return unchecked(System.Convert.ToByte(value));",
            WorkerClaimOutcome.Refuted,
            "byte"
        );
        await CheckInterfaceArrayEffectsAsync(
            "[DoesNotThrow, ZeroAllocations, EnforcePure]",
            "int value",
            "return unchecked(System.Convert.ToByte(value));",
            false,
            false,
            false,
            "byte"
        );
        await CheckInterfaceArrayEffectsAsync(
            "[DoesNotThrow, ZeroAllocations, EnforcePure]",
            "short value",
            "return System.Convert.ToInt32(value);",
            false,
            false,
            false
        );
    }

    [Test]
    public async Task NarrowingOverflowCanInvalidateCallerMemory()
    {
        await CheckInterfaceArrayContractAsync(
            "int[] values, int value",
            "Contract.Requires(values != null && values.Length > 0 && value < 0); Contract.Ensures(Contract.Result<int>() == 17); "
                + "values[0] = 17; try { System.Convert.ToByte(value); } catch (System.OverflowException) { return values[0]; } return 0;",
            WorkerClaimOutcome.Unknown
        );
    }

    [TestCase("sbyte")]
    [TestCase("byte")]
    [TestCase("short")]
    [TestCase("ushort")]
    [TestCase("char")]
    [TestCase("int")]
    [TestCase("uint")]
    [TestCase("long")]
    public async Task IntegralToInt64PreservesValueAndEffects(string type)
    {
        ArgumentNullException.ThrowIfNull(type);

        await CheckInterfaceArrayContractAsync(
            type + " value",
            "Contract.Ensures(Contract.Result<long>() == (long)value); return System.Convert.ToInt64(value);",
            WorkerClaimOutcome.Proven,
            "long"
        );
        await CheckInterfaceArrayContractAsync(
            type + " value",
            "Contract.Ensures(Contract.Result<long>() != (long)value); return System.Convert.ToInt64(value);",
            WorkerClaimOutcome.Refuted,
            "long"
        );
        await CheckInterfaceArrayEffectsAsync(
            "[DoesNotThrow, ZeroAllocations, EnforcePure]",
            type + " value",
            "return System.Convert.ToInt64(value);",
            false,
            false,
            false,
            "long"
        );
    }

    [Test]
    public async Task IntegralToInt64ClausesRemainUnknownWithoutInitializationEvidence()
    {
        await CheckInterfaceArrayContractAsync(
            "int value",
            "Contract.Ensures(Contract.Result<long>() == System.Convert.ToInt64(value)); return value;",
            WorkerClaimOutcome.Unknown,
            "long"
        );
        await CheckInterfaceArrayContractAsync(
            "ulong value",
            "Contract.Requires(value <= long.MaxValue); Contract.Ensures(Contract.Result<long>() == System.Convert.ToInt64(value)); return (long)value;",
            WorkerClaimOutcome.Unknown,
            "long"
        );
    }

    [Test]
    public async Task IntegralToInt64BooleanUsesZeroAndOne()
    {
        await CheckInterfaceArrayContractAsync(
            "bool value",
            "Contract.Ensures(Contract.Result<long>() == (value ? 1L : 0L)); return System.Convert.ToInt64(value);",
            WorkerClaimOutcome.Proven,
            "long"
        );
        await CheckInterfaceArrayEffectsAsync(
            "[DoesNotThrow, ZeroAllocations, EnforcePure]",
            "bool value",
            "return System.Convert.ToInt64(value);",
            false,
            false,
            false,
            "long"
        );
    }

    [Test]
    public async Task IntegralToInt64UInt64KeepsCheckedOverflowEvenInUncheckedContext()
    {
        await CheckInterfaceArrayContractAsync(
            "ulong value",
            "Contract.Requires(value <= long.MaxValue); Contract.Ensures(Contract.Result<long>() == (long)value); return unchecked(System.Convert.ToInt64(value));",
            WorkerClaimOutcome.Proven,
            "long"
        );
        await CheckInterfaceArrayContractAsync(
            "ulong value",
            "Contract.Ensures(Contract.Result<int>() == 1); try { System.Convert.ToInt64(value); return value <= long.MaxValue ? 1 : 0; } catch (System.OverflowException) { return value > long.MaxValue ? 1 : 0; }",
            WorkerClaimOutcome.Unknown
        );
        await CheckInterfaceArrayEffectsAsync(
            "[DoesNotThrow, ZeroAllocations, EnforcePure]",
            "ulong value",
            "return System.Convert.ToInt64(value);",
            false,
            false,
            false,
            "long"
        );
        await CheckInterfaceArrayEffectsAsync(
            "[DoesNotThrow, ZeroAllocations, EnforcePure]",
            "ulong value",
            "Contract.Requires(value <= long.MaxValue); return System.Convert.ToInt64(value);",
            false,
            false,
            false,
            "long"
        );
    }

    [Test]
    public async Task IntegralToInt64NormalUInt64RangeAndBooleanRefutationsRemainConcrete()
    {
        await CheckInterfaceArrayContractAsync(
            "ulong value",
            "Contract.Ensures(Contract.Result<long>() >= 0); return System.Convert.ToInt64(value);",
            WorkerClaimOutcome.Proven,
            "long"
        );
        await CheckInterfaceArrayContractAsync(
            "ulong value",
            "Contract.Ensures(Contract.Result<long>() < 0); return System.Convert.ToInt64(value);",
            WorkerClaimOutcome.Refuted,
            "long"
        );
        await CheckInterfaceArrayContractAsync(
            "bool value",
            "Contract.Ensures(Contract.Result<long>() == 2); return System.Convert.ToInt64(value);",
            WorkerClaimOutcome.Refuted,
            "long"
        );
    }

    [Test]
    public async Task IntegralToInt64KeepsUnknownArgumentEffects()
    {
        await CheckInterfaceArrayEffectsAsync(
            "[DoesNotThrow, ZeroAllocations, EnforcePure]",
            "System.Func<int> read",
            "return System.Convert.ToInt64(read());",
            false,
            false,
            false,
            "long"
        );
    }

    [Test]
    public async Task IntegralToInt64InitializationPreservesUnrelatedCallerArrayState()
    {
        await CheckInterfaceArrayContractAsync(
            "int[] values, int value",
            "Contract.Requires(values != null && values.Length > 0); Contract.Ensures(Contract.Result<int>() == 17); values[0] = 17; System.Convert.ToInt64(value); return values[0];",
            WorkerClaimOutcome.Proven
        );
    }

    [Test]
    public async Task IntegralToInt64EvaluatesArgumentOnce()
    {
        await CheckInterfaceArrayContractAsync(
            "int value",
            "Contract.Ensures(Contract.Result<long>() == 18); var n = 16; var converted = System.Convert.ToInt64(++n); return converted + n - 16;",
            WorkerClaimOutcome.Proven,
            "long"
        );
    }
}
