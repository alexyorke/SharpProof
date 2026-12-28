public static class Subject
{
    public static string Target(string value) => Library.Target(value);
}


using SharpProof.Attributes;
public static class Library
{
    public static string Target([NonNull] string value) => value;
}
