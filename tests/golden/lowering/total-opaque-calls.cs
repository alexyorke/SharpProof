public static class C
{
    public static int Target(System.Version version, int value)
    {
        try
        {
            var ignored = version.GetHashCode() + System.Environment.TickCount;
            return value;
        }
        catch
        {
            return version.Major;
        }
    }
}
