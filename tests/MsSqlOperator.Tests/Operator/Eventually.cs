namespace MsSqlOperator.Tests.Operator;

/// <summary>Waits for something another task does, without a fixed delay.</summary>
internal static class Eventually
{
    public static async Task True(Func<bool> condition)
    {
        for (var i = 0; i < 1000 && !condition(); i++)
            await Task.Delay(10, TestContext.Current.CancellationToken);
        Assert.True(condition(), "not reached within 10 s");
    }
}
