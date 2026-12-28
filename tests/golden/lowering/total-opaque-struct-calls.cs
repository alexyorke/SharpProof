public static class C
{
    public static int Target(System.DateTime time, int value)
    {
        var copy = time;
        var ignored = copy.AddTicks(1).Ticks;
        return value;
    }
}
