using System.Collections.Immutable;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using NUnit.Framework;

namespace SharpProof.Worker.Test;

[TestFixture]
[NonParallelizable]
public sealed class ExceptionResourceLockOracleTests
{
    [Test]
    public void ResourceLockCertificateMatchesTheAuditedRuntimeBody()
    {
        var core = typeof(Exception).Assembly;

        Assert.That(core.ManifestModule.ModuleVersionId, Is.EqualTo(AuditedCoreLibrary()));

        var resources = core.GetType("System.SR", throwOnError: true)!;
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
        foreach (var name in ImmutableArray.Create("InternalGetResourceString", "GetResourceString", "UsingResourceKeys"))
        {
            var method = resources.GetMethod(name, flags)!;
            var body = method.GetMethodBody()!.GetILAsByteArray()!.ToImmutableArray();
            Assert.That(body, Is.Not.Empty, name);
            Assert.That(Convert.ToHexString(SHA256.HashData(body.AsSpan())), Does.Match("^[0-9A-F]{64}$"), name);
        }
    }

    [TestCase("Argument")]
    [TestCase("ArgumentNull")]
    [TestCase("ArgumentNullName")]
    [TestCase("ArgumentRange")]
    [TestCase("ArgumentRangeName")]
    [TestCase("InvalidOperation")]
    [TestCase("InvalidOperationNull")]
    [TestCase("DivideByZero")]
    [TestCase("NotSupported")]
    [TestCase("NotImplemented")]
    [TestCase("IOException")]
    [TestCase("ObjectDisposedName")]
    [TestCase("Aggregate")]
    [TestCase("AggregateNull")]
    [TestCase("KeyNotFoundNull")]
    public void ActualConstructorHoldsTheCertifiedLockBeforeCallingCulture(string kind)
    {
        ArgumentNullException.ThrowIfNull(kind);

        var previousUi = CultureInfo.CurrentUICulture;
        var previous = CultureInfo.CurrentCulture;
        ObservingCulture? culture = null;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
            var observation = PassiveCallableVcPlan.ProbeExceptionResourceLock(kind);
            Assert.That(observation?.Synchronization, Is.Not.Null);
            culture = new ObservingCulture(observation!.Synchronization!);
            CultureInfo.CurrentUICulture = culture;
            culture.Armed = true;
            _ = Construct(kind);
        }
        finally
        {
            if (culture != null)
            {
                culture.Armed = false;
            }
            CultureInfo.CurrentUICulture = previousUi;
            CultureInfo.CurrentCulture = previous;
        }

        Assert.That(culture!.Reads, Is.GreaterThan(0));
        Assert.That(culture.AlwaysHeld, Is.True);
    }

    private static readonly ImmutableArray<string> AuditedConstructorBody =
    [
        "ldarg.0",
        "call System.SR::get_Arg_{T}()",
        "call System.SystemException::.ctor(System.String)",
        "ldarg.0",
        "ldc.i4 <int32>",
        "call System.Exception::set_HResult(System.Int32)",
        "ret",
    ];

    private static readonly ImmutableArray<string> AuditedResourcePropertyBody =
    [
        "ldstr Arg_{T}",
        "call System.SR::GetResourceString(System.String)",
        "ret",
    ];

    [TestCase(typeof(NotSupportedException))]
    [TestCase(typeof(NotImplementedException))]
    public void ParameterlessConstructorBodyMatchesTheAuditedInvalidOperationBody(Type type)
    {
        ArgumentNullException.ThrowIfNull(type);

        Assert.That(
            typeof(Exception).Assembly.ManifestModule.ModuleVersionId,
            Is.EqualTo(AuditedCoreLibrary())
        );

        var audited = typeof(InvalidOperationException);
        var expected = Normalize(Body(audited.GetConstructor(Type.EmptyTypes)!), audited);
        var actual = Normalize(Body(type.GetConstructor(Type.EmptyTypes)!), type);

        Assert.That(actual, Is.EqualTo(expected));
        Assert.That(expected, Is.EqualTo(AuditedConstructorBody));

        var resources = typeof(Exception).Assembly.GetType("System.SR", throwOnError: true)!;
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;

        Assert.That(
            Normalize(Body(resources.GetProperty("Arg_" + type.Name, flags)!.GetMethod!), type),
            Is.EqualTo(Normalize(Body(resources.GetProperty("Arg_" + audited.Name, flags)!.GetMethod!), audited))
        );
        Assert.That(
            Normalize(Body(resources.GetProperty("Arg_" + type.Name, flags)!.GetMethod!), type),
            Is.EqualTo(AuditedResourcePropertyBody)
        );
    }

    private static Guid AuditedCoreLibrary()
    {
        var system = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux";
        return new Guid(
            (system + "-" + RuntimeInformation.ProcessArchitecture) switch
            {
                "linux-X64" => "dfa0074b-07cb-47a4-91f7-a52720081e9c",
                "linux-Arm64" => "620a541f-925e-43d1-a9c4-5d225f3a1070",
                "win-X64" => "651addfe-f486-4f40-a2e3-38faa7690d44",
                "win-Arm64" => "e97534c8-56e5-4649-9299-3c8a872e314c",
                "win-X86" => "609a7b8b-47ef-4f20-82be-13cce2e6d48a",
                "osx-X64" => "03716c0f-94dc-4796-b8ed-c36a22a93d29",
                "osx-Arm64" => "fe189551-a2e0-4237-8534-190f99ac8d8c",
                var other => throw new PlatformNotSupportedException(other),
            }
        );
    }

    private static ImmutableArray<string> Normalize(ImmutableArray<string> body, Type type)
    {
        ArgumentNullException.ThrowIfNull(type);
        return body.Select(instruction => instruction.Replace("Arg_" + type.Name, "Arg_{T}", StringComparison.Ordinal)).ToImmutableArray();
    }

    private static ImmutableArray<string> Body(MethodBase method)
    {
        ArgumentNullException.ThrowIfNull(method);
        var il = method.GetMethodBody()!.GetILAsByteArray()!;
        var opcodes = typeof(OpCodes)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Select(static field => (OpCode)field.GetValue(null)!)
            .ToImmutableDictionary(static opcode => opcode.Value);
        var body = ImmutableArray.CreateBuilder<string>();
        for (var offset = 0; offset < il.Length; )
        {
            var value = il[offset] == 0xFE ? unchecked((short)(0xFE00 | il[offset + 1])) : il[offset];
            offset += il[offset] == 0xFE ? 2 : 1;
            var opcode = opcodes[value];
            switch (opcode.OperandType)
            {
                case OperandType.InlineNone:
                    body.Add(opcode.Name!);
                    break;
                case OperandType.InlineI:
                    body.Add(opcode.Name + " <int32>");
                    offset += 4;
                    break;
                case OperandType.InlineString:
                    body.Add(opcode.Name + " " + method.Module.ResolveString(BitConverter.ToInt32(il, offset)));
                    offset += 4;
                    break;
                case OperandType.InlineMethod:
                    var callee = method.Module.ResolveMethod(BitConverter.ToInt32(il, offset))!;
                    body.Add(
                        opcode.Name
                            + " "
                            + callee.DeclaringType!.FullName
                            + "::"
                            + callee.Name
                            + "("
                            + string.Join(",", callee.GetParameters().Select(static parameter => parameter.ParameterType.FullName))
                            + ")"
                    );
                    offset += 4;
                    break;
                default:
                    body.Add("unaudited " + opcode.Name);
                    offset = il.Length;
                    break;
            }
        }
        return body.ToImmutable();
    }

    private static Exception Construct(string kind)
    {
        ArgumentNullException.ThrowIfNull(kind);
        return kind switch
        {
            "Argument" => new ArgumentException(),
            "ArgumentNull" => new ArgumentNullException(),
            "ArgumentNullName" => new ArgumentNullException(nameof(kind)),
            "ArgumentRange" => new ArgumentOutOfRangeException(),
            "ArgumentRangeName" => new ArgumentOutOfRangeException(nameof(kind)),
            "InvalidOperation" => new InvalidOperationException(),
            "InvalidOperationNull" => new InvalidOperationException((string?)null),
            "DivideByZero" => new DivideByZeroException(),
            "NotSupported" => new NotSupportedException(),
            "NotImplemented" => new NotImplementedException(),
            "IOException" => new IOException(),
            "ObjectDisposedName" => new ObjectDisposedException(nameof(kind)),
            "Aggregate" => new AggregateException(),
            "AggregateNull" => new AggregateException((string?)null),
            "KeyNotFoundNull" => new KeyNotFoundException((string?)null),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
    }

    private sealed class ObservingCulture(object synchronization) : CultureInfo("en-US")
    {
        private readonly object _synchronization = synchronization ?? throw new ArgumentNullException(nameof(synchronization));
        public bool Armed { get; set; }
        public int Reads { get; private set; }
        public bool AlwaysHeld { get; private set; } = true;
        public override string Name
        {
            get
            {
                if (Armed)
                {
                    Reads++;
                    AlwaysHeld &= Monitor.IsEntered(_synchronization);
                }
                return base.Name;
            }
        }
    }
}
