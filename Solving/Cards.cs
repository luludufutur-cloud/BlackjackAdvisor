using System;
using System.Collections.Generic;
using System.Linq;
namespace BlackjackAdvisor.Solving;

/// <summary>
/// Infinite-deck card math. A "value" is 1..10 where 1 = Ace and 10 = any ten-valued card
/// (10/J/Q/K). With replacement, P(10) = 4/13 and P(each other value) = 1/13.
/// </summary>
public static class Cards
{
    /// <summary>All distinct drawable values (Ace..Ten).</summary>
    public static readonly int[] Values = { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 };

    /// <summary>Probability of drawing a given value from an infinite shoe.</summary>
    public static double Prob(int value) => (value == 10 ? 4.0 : 1.0) / 13.0;

    /// <summary>The one-card starting hand for a given upcard/first card.</summary>
    public static (int total, bool soft) Start(int value)
        => value == 1 ? (11, true) : (value, false);

    /// <summary>
    /// Add a card of the given value to a hand. Aces count as 11 when they fit, otherwise 1;
    /// a soft total that would bust is demoted (the 11-ace becomes a 1). At most one ace can be
    /// soft at a time, so a single bool tracks softness.
    /// </summary>
    public static (int total, bool soft) Add(int total, bool soft, int value)
    {
        if (value == 1)
        {
            if (total + 11 <= 21) { total += 11; soft = true; }
            else { total += 1; }
        }
        else
        {
            total += value;
        }

        if (total > 21 && soft)
        {
            total -= 10;
            soft = false;
        }

        return (total, soft);
    }

    /// <summary>Fold a list of card values into a running (total, soft).</summary>
    public static (int total, bool soft) Total(IReadOnlyList<int> cards)
    {
        if (cards.Count == 0)
            return (0, false);

        var (total, soft) = Start(cards[0]);
        for (var i = 1; i < cards.Count; i++)
            (total, soft) = Add(total, soft, cards[i]);
        return (total, soft);
    }
}
