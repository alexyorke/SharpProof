public sealed class Token { }
public static class Subject
{
    public static object Target(Token value) => Library.Target(value);
}


using SharpProof.Attributes;
public static class Library
{
    public static object Target([NonNull] object value) => value;
}
