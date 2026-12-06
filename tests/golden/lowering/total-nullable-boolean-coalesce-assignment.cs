// golden-mode: Total
public static class Subject
{
    public static bool Target(bool? fillForward, bool universe)
    {
        fillForward ??= universe;
        return fillForward.HasValue;
    }
}
