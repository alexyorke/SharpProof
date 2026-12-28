using SharpProof.Attributes;
public static class Subject
{
    public static int Target(string value) { Contract.Ensures(value != null); return value.Length; }
}
