namespace Meitou.Game.Host;

/// <summary>
/// The epochs of the worlds the process shows (<see cref="ClientSession.Epoch"/>): one counter for every session's worlds, its own and a server's, so
/// no epoch repeats when the game swaps its world session for a replica and back (docs/replication.md "Replica session").
/// </summary>
static class SessionEpochs
{
    /// <summary>
    /// The last epoch handed out.
    /// </summary>
    static long s_last;

    /// <summary>
    /// The next epoch (never 0).
    /// </summary>
    internal static long Next() => Interlocked.Increment(ref s_last);
}
