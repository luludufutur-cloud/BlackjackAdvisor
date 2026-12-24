using System;
using System.Collections.Generic;
using System.Linq;
namespace BlackjackAdvisor.Solving;

/// <summary>
/// A fully precomputed optimal-strategy lookup for one <see cref="GameConfig"/>. Building it solves
/// every reachable hand signature once (the expensive part); afterwards a live hand is answered by a
/// dictionary read in <see cref="Lookup"/>. The held solver is kept only as a safety fallback for any
/// signature that was not pre-enumerated, so a lookup is always correct.
/// </summary>
public sealed class StrategyTable
{
    /// <summary>Player edge off the top under optimal play (fraction of the base bet per hand).</summary>
    public double Edge { get; private set; }

    /// <summary>The opening two-card chart, in display order, for rendering in the settings tab.</summary>
    public IReadOnlyList<(HandRow Row, CellResult[] ByUpcard)> Chart => _chart;

    private readonly List<(HandRow Row, CellResult[] ByUpcard)> _chart = new();

    // Opening two-card hands: (total, soft, isPair, pairValue, upcard) -> result.
    private readonly Dictionary<(int, bool, bool, int, int), CellResult> _opening = new();
    // In-progress 3+ card hands (Stand/Hit only): (total, soft, cards, allSevens, upcard) -> result.
    private readonly Dictionary<(int, bool, int, bool, int), CellResult> _draw = new();

    private readonly Solver _solver;

    private StrategyTable(Solver solver) => _solver = solver;

    public static StrategyTable Build(GameConfig cfg)
    {
        var solver = new Solver(cfg);
        var table = new StrategyTable(solver);

        // Opening chart: every display row across every upcard.
        foreach (var row in StrategyChart.Rows())
        {
            var byUp = new CellResult[StrategyChart.Upcards.Length];
            for (int i = 0; i < StrategyChart.Upcards.Length; i++)
            {
                int up = StrategyChart.Upcards[i];
                var res = solver.Evaluate(row.Total, row.Soft, row.IsPair, row.PairValue, up);
                byUp[i] = res;
                table._opening[(row.Total, row.Soft, row.IsPair, row.IsPair ? row.PairValue : 0, up)] = res;
            }
            table._chart.Add((row, byUp));
        }

        // In-progress hands: warm Stand/Hit results for 3, 4 and 5+ card buckets.
        foreach (int up in StrategyChart.Upcards)
        {
            for (int cards = 3; cards <= 5; cards++)
            {
                for (int total = 4; total <= 21; total++)
                    table._draw[(total, false, cards, false, up)] = solver.EvaluateDraw(total, false, cards, false, up);
                for (int total = 12; total <= 21; total++)
                    table._draw[(total, true, cards, false, up)] = solver.EvaluateDraw(total, true, cards, false, up);
            }
            // Three sevens (21) for 777 handling.
            table._draw[(21, false, 3, true, up)] = solver.EvaluateDraw(21, false, 3, true, up);
        }

        table.Edge = solver.PlayerEdge();
        return table;
    }

    /// <summary>
    /// Look up the optimal action for the given player cards versus a dealer upcard. Returns null for
    /// a busted hand (nothing to decide) or empty input. A two-card 21 is reported as
    /// <see cref="PlayerAction.Blackjack"/>.
    /// </summary>
    public CellResult? Lookup(IReadOnlyList<int> playerCards, int upcard)
    {
        if (playerCards.Count == 0)
            return null;

        var (total, soft) = Cards.Total(playerCards);
        if (total > 21)
            return null; // busted

        if (playerCards.Count == 2)
        {
            if (total == 21)
                return _solver.Evaluate(total, soft, false, 0, upcard); // natural blackjack

            bool isPair = playerCards[0] == playerCards[1];
            int pairValue = isPair ? playerCards[0] : 0;
            var key = (total, soft, isPair, pairValue, upcard);
            if (_opening.TryGetValue(key, out var hit))
                return hit;
            // Fallback for any non-enumerated opening signature.
            return _solver.Evaluate(total, soft, isPair, pairValue, upcard);
        }

        // 3+ cards: Stand/Hit only.
        int drawCards = Math.Min(playerCards.Count, 5);
        bool drawAllSevens = true;
        foreach (var c in playerCards)
            drawAllSevens &= c == 7;

        var drawKey = (total, soft, drawCards, drawAllSevens, upcard);
        if (_draw.TryGetValue(drawKey, out var drawHit))
            return drawHit;
        return _solver.EvaluateDraw(total, soft, drawCards, drawAllSevens, upcard);
    }

    /// <summary>
    /// Look up an opening two-card decision directly from its signature (total, softness, and pair
    /// info) rather than from explicit cards — used by the chat auto-player, which reads the hand
    /// total and the offered options from the dealer's prompt. <paramref name="pairValue"/> is ignored
    /// unless <paramref name="isPair"/> is true.
    /// </summary>
    public CellResult? LookupOpening(int total, bool soft, bool isPair, int pairValue, int upcard)
    {
        if (total > 21)
            return null;
        if (total == 21 && soft)
            return _solver.Evaluate(total, soft, false, 0, upcard); // natural blackjack

        var key = (total, soft, isPair, isPair ? pairValue : 0, upcard);
        if (_opening.TryGetValue(key, out var hit))
            return hit;
        return _solver.Evaluate(total, soft, isPair, pairValue, upcard);
    }
}
