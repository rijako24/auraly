namespace Auraly.Pos.Edge.Infrastructure;

public static class PosSynchronizationRetryPolicy
{
    public static TimeSpan? NextDelay(int completedAutomaticRetries) =>
        completedAutomaticRetries switch
        {
            0 => TimeSpan.FromSeconds(5),
            1 => TimeSpan.FromSeconds(10),
            2 => TimeSpan.FromSeconds(20),
            _ => null
        };
}
