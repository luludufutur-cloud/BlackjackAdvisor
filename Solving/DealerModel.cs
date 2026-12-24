using System;
using System.Collections.Generic;
using System.Linq;
namespace BlackjackAdvisor.Solving;

/// <summary>
/// Probability distribution of the dealer's final result given a single upcard, under the
/// configured drawing rule and an infinite deck. ENHC: the natural-blackjack probability is the
/// chance the (as-yet-undrawn) hole card completes a two-card 21; it is tracked separately
/// because a natural beats the player's full wager.
/// </summary>
public sealed class DealerDist
{
    public double Blackjack;          // two-card 21 (natural)
    public readonly double[] Final = new double[23]; // index 17..21 = standing totals, 22 = bust

    public double Bust => Final[22];
}

/// <summary>
/// Computes <see cref="DealerDist"/> per upcard. Memoizes the "play a hand out to a stand/bust"
/// distribution keyed by (total, soft) for speed.
/// </summary>
public sealed class DealerModel
{
    private readonly GameConfig _cfg;
    private readonly Dictionary<(int, bool), double[]> _playOut = new();

    public DealerModel(GameConfig cfg) => _cfg = cfg;

    /// <summary>True when the dealer stops drawing on the given total.</summary>
    private bool Stands(int total, bool soft)
    {
        if (soft && _cfg.DealerAllowSoftStand)
            return total >= _cfg.DealerStandSoft;
        return total >= _cfg.DealerStandHard;
    }

    public DealerDist Distribution(int upcard)
    {
        var dist = new DealerDist();
        var (baseTotal, baseSoft) = Cards.Start(upcard);

        foreach (int v in Cards.Values)
        {
            double p = Cards.Prob(v);

            // The hole card can complete a natural blackjack only from a ten or an ace upcard.
            if (upcard == 1 && v == 10) { dist.Blackjack += p; continue; }
            if (upcard == 10 && v == 1) { dist.Blackjack += p; continue; }

            var (t, s) = Cards.Add(baseTotal, baseSoft, v);
            double[] po = PlayOut(t, s);
            for (int i = 17; i <= 22; i++)
                dist.Final[i] += p * po[i];
        }

        return dist;
    }

    /// <summary>Distribution over final totals (17..21, or 22=bust) from a two+ card hand.</summary>
    private double[] PlayOut(int total, bool soft)
    {
        if (total > 21)
        {
            var bust = new double[23];
            bust[22] = 1.0;
            return bust;
        }

        if (Stands(total, soft))
        {
            var stand = new double[23];
            stand[total] = 1.0;
            return stand;
        }

        var key = (total, soft);
        if (_playOut.TryGetValue(key, out var cached))
            return cached;

        var result = new double[23];
        foreach (int v in Cards.Values)
        {
            double p = Cards.Prob(v);
            var (t, s) = Cards.Add(total, soft, v);
            double[] sub = PlayOut(t, s);
            for (int i = 17; i <= 22; i++)
                result[i] += p * sub[i];
        }

        _playOut[key] = result;
        return result;
    }
}
