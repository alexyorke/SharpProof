using SharpProof.Attributes;
public static class Subject
{
    [ZeroAllocations]
    public static int Root(int value) => value;
}
