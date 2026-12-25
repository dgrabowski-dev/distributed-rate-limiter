namespace RateLimiting.Redis;

/// <summary>
/// The same GCRA decision as gcra.lua, in C#. It is the in-memory fallback when Redis is unreachable, and the
/// reference the Lua script is tested against.
/// </summary>
internal static class Gcra
{
    public readonly record struct Decision(bool Allowed, int Remaining, long RetryAfterMicroseconds, long ResetAfterMicroseconds, long? NewTat);

    /// <param name="storedTat">The stored theoretical arrival time, or null for a new or expired key.</param>
    /// <param name="now">Current time in microseconds.</param>
    /// <param name="emission">Microseconds one permit costs.</param>
    /// <param name="burst">Permits that may be used at once.</param>
    /// <param name="cost">Permits this request takes.</param>
    public static Decision Decide(long? storedTat, long now, long emission, int burst, int cost)
    {
        var tolerance = emission * burst;
        var tat = storedTat is { } stored && stored > now ? stored : now;
        var newTat = tat + (emission * cost);
        var allowAt = newTat - tolerance;

        if (now < allowAt)
        {
            var remainingIfRejected = (int)Math.Max(0, (tolerance - (tat - now)) / emission);
            return new Decision(false, remainingIfRejected, allowAt - now, tat - now, null);
        }

        var remaining = (int)((tolerance - (newTat - now)) / emission);
        return new Decision(true, remaining, 0, newTat - now, newTat);
    }
}
