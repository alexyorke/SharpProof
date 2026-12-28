using SharpProof.Attributes;

public static class Subject
{
    public static void Target(int value)
    {
        Contract.Ensures(value >= 0);
    }
}
