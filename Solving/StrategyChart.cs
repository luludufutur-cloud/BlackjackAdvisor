using System;
using System.Collections.Generic;
using System.Linq;
namespace BlackjackAdvisor.Solving;

/// <summary>One row of the strategy chart (a player hand) plus how to evaluate it.</summary>
public readonly struct HandRow
{
    public readonly string Group;   // "hard" | "soft" | "pairs"
    public readonly string Label;   // e.g. "16", "A,7", "8,8"
    public readonly int Total;
    public readonly bool Soft;
    public readonly bool IsPair;
    public readonly int PairValue;

    public HandRow(string group, string label, int total, bool soft, bool isPair, int pairValue)
    {
        Group = group; Label = label; Total = total; Soft = soft; IsPair = isPair; PairValue = pairValue;
    }
}

/// <summary>Defines the shared row/column layout of the optimal-action chart and the action codes.</summary>
public static class StrategyChart
{
    /// <summary>Dealer upcards across the columns: 2..10 then Ace (1).</summary>
    public static readonly int[] Upcards = { 2, 3, 4, 5, 6, 7, 8, 9, 10, 1 };

    /// <summary>The full set of chart rows (hard 20..5, soft A,9..A,2, pairs A,A and 10,10..2,2).</summary>
    public static IEnumerable<HandRow> Rows()
    {
        for (int total = 20; total >= 5; total--)
            yield return new HandRow("hard", total.ToString(), total, false, false, 0);

        for (int other = 9; other >= 2; other--)
            yield return new HandRow("soft", $"A,{other}", 11 + other, true, false, 0);

        yield return PairRow("A,A", 1);
        for (int v = 10; v >= 2; v--)
            yield return PairRow($"{v},{v}", v);
    }

    private static HandRow PairRow(string label, int value)
    {
        var (total, soft) = Cards.Add(Cards.Start(value).total, Cards.Start(value).soft, value);
        return new HandRow("pairs", label, total, soft, true, value);
    }

    /// <summary>Short action code for a cell, with a fallback letter for double/surrender.</summary>
    public static string Code(CellResult r)
    {
        switch (r.Best)
        {
            case PlayerAction.Stand: return "S";
            case PlayerAction.Hit: return "H";
            case PlayerAction.Split: return "P";
            case PlayerAction.Blackjack: return "BJ";
            case PlayerAction.Double:
                return r.StandEv >= r.HitEv ? "Ds" : "Dh";
            case PlayerAction.Surrender:
                double s = r.StandEv, h = r.HitEv, d = r.DoubleEv;
                string fb = (d >= s && d >= h) ? "d" : (s >= h ? "s" : "h");
                return "R" + fb;
            default: return "?";
        }
    }

    /// <summary>Full action name for the recommendation banner.</summary>
    public static string ActionName(PlayerAction action) => action switch
    {
        PlayerAction.Stand => "STAND",
        PlayerAction.Hit => "HIT",
        PlayerAction.Double => "DOUBLE DOWN",
        PlayerAction.Split => "SPLIT",
        PlayerAction.Surrender => "SURRENDER",
        PlayerAction.Blackjack => "BLACKJACK!",
        _ => "?",
    };
}
