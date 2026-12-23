namespace MsSqlOperator.Operator.Runtime;

/// <summary>Spreads delays, so that what started together does not come back together.</summary>
internal static class Jitter
{
    /// <summary>A delay within ± <paramref name="spread"/> (0.2 for 20 %) of <paramref name="delay"/>.</summary>
    public static TimeSpan Around(TimeSpan delay, double spread)
        => delay * (1 - spread + 2 * spread * (System.Security.Cryptography.RandomNumberGenerator.GetInt32(1001) / 1000.0));
}
