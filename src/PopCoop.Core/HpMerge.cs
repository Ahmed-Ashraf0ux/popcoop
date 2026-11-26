namespace PopCoop.Core;

/// <summary>
/// The lower-HP-wins merge used when a remote actor sample arrives. Both peers take the lower
/// value, so either player's damage sticks and a higher value never heals. The overwrite branch
/// exists only for the QA mutation twin and is off in shipping code.
/// </summary>
public static class HpMerge
{
    /// <summary>Picks the value to write. <paramref name="overwrite"/> is the test-only twin:
    /// it accepts a higher remote value and therefore breaks the rule.</summary>
    public static int Pick(int local, int remote, bool overwrite = false)
        => overwrite || remote < local ? remote : local;

    /// <summary>Ratio form for callers that carry 0..1 samples.</summary>
    public static float Pick(float local, float remote, bool overwrite = false)
        => overwrite || remote < local ? remote : local;
}
