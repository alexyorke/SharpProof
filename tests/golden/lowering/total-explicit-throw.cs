public static class C
{
    public static int Target(bool flag)
    {
        try
        {
            if (flag)
                throw new System.InvalidOperationException("failed");
            return 1;
        }
        catch (System.InvalidOperationException)
        {
            return 0;
        }
    }
}
