public static class C
{
    public static void Target()
    {
        lock (new object[1])
        { }
        return;
    }
}
