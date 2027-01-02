using NUnit.Framework;

namespace SharpProof.Frontend.Test;

// Out parameters are signature-admitted per parameter (count-independent)
// whenever the context admits out parameters and the shared admitted-domain
// conjunction passes, exactly like every other reference-kind alternative in
// HasScalarSignature. Multiple outs, out+in mixes, and non-scalar outs whose
// types pass that conjunction all lower; outs whose types fail it do not.
[TestFixture]
public sealed class OutParameterSignatureTests
{
    [TestCase("bool Target(string s, out int a) { a = s.Length; return true; }")]
    [TestCase("bool Target(string s, out int a, out int b) { a = s.Length; b = a + 1; return true; }")]
    [TestCase("bool Target(string s, out int a, out long b) { a = s.Length; b = a; return true; }")]
    [TestCase("bool Target(string s, out int a, in int c) { a = s.Length + c; return true; }")]
    [TestCase("bool Target(string s, out string a, out int b) { a = s; b = s.Length; return true; }")]
    [TestCase("bool Target(out string a) { a = \"x\"; return true; }")]
    [TestCase("bool Target(out int[] a) { a = new int[2]; return true; }")]
    [TestCase("bool Target(out double a) { a = 1.5; return true; }")]
    public void MultipleOutParametersLowerExactly(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        subject.Context.AdmitsOutParameters = true;
        var lowered = subject.LowerSourceCalls(arrayModels: true, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, member + " :: " + lowered.Classification.Abstention);
    }

    public void MultipleOutParametersWithoutAdmissionStayRefused()
    {
        using var subject = TypedProgramSubject.Create(
            "bool Target(string s, out int a, out int b) { a = s.Length; b = a + 1; return true; }");
        var lowered = subject.LowerSourceCalls(arrayModels: true, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.False);
    }
}
