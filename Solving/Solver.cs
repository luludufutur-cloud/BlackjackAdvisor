using System;
using System.Collections.Generic;
using System.Linq;
namespace BlackjackAdvisor.Solving;

public enum PlayerAction
{
    Stand,
    Hit,
    Double,
    Split,
    Surrender,
    Blackjack // natural; nothing to decide, kept for chart display
}

/// <summary>Best action for a hand vs an upcard, with the EV of every legal option.</summary>
public sealed class CellResult
{
    public PlayerAction Best;
    public double BestEv;
    public double StandEv;
    public double HitEv;
    public double DoubleEv = double.NegativeInfinity;
    public double SplitEv = double.NegativeInfinity;
    public double SurrenderEv = double.NegativeInfinity;
}

/// <summary>
/// Exact expected-value solver. EV is expressed as net profit per one unit of the base bet:
/// +1.0 means "on average you double your money", 0 is break-even, -1.0 is a total loss.
/// All actions are evaluated and the highest-EV one is the recommendation.
/// </summary>
public sealed class Solver
{
    private readonly GameConfig _cfg;
    private readonly DealerModel _dealer;

    private DealerDist _dist = new();
    private int _upcard = -1;
    // memo for the hit/stand sub-game keyed by (total, soft, cards, allSevens, canDouble)
    private readonly Dictionary<(int, bool, int, bool, bool), double> _memo = new();

    public Solver(GameConfig cfg)
    {
        _cfg = cfg;
        _dealer = new DealerModel(cfg);
    }

    private enum Outcome { Win, Push, Loss }

    /// <summary>Switch the active dealer upcard, recomputing its distribution and clearing the memo.</summary>
    private void SetUpcard(int upcard)
    {
        if (upcard == _upcard)
            return;
        _dist = _dealer.Distribution(upcard);
        _upcard = upcard;
        _memo.Clear();
    }

    // ---------- Hand resolution against the dealer ----------

    /// <summary>
    /// Expected net result of standing on a completed (non-busted) hand, per <paramref name="stake"/>
    /// units. <paramref name="halfOnPush"/> models "tie on double returns only half the total bet".
    /// </summary>
    private double Resolve(int total, int cards, bool isNaturalBj, bool is777, double stake, bool halfOnPush)
    {
        double ev = 0;

        // Dealer natural blackjack branch (ENHC: takes the full stake).
        if (_dist.Blackjack > 0)
            ev += _dist.Blackjack * stake * BjBranchNet(isNaturalBj, is777);

        // Dealer non-blackjack branches: totals 17..21 and bust (22).
        for (int d = 17; d <= 22; d++)
        {
            double p = _dist.Final[d];
            if (p == 0) continue;

            bool dealerBust = d == 22;
            (Outcome outcome, double rate) = Compare(total, cards, isNaturalBj, is777, dealerBust, d);

            ev += outcome switch
            {
                Outcome.Win => p * stake * (rate - 1.0),
                Outcome.Loss => p * stake * (-1.0),
                _ => p * (halfOnPush ? -0.5 * stake : 0.0) // push
            };
        }

        return ev;
    }

    /// <summary>Net-per-unit result when the dealer has a natural blackjack.</summary>
    private double BjBranchNet(bool isNaturalBj, bool is777)
    {
        if (isNaturalBj)
            return _cfg.PlayerBlackjackBeatsDealerBlackjack ? _cfg.BlackjackPayRate - 1.0 : 0.0;
        if (is777)
            return _cfg.SevenSevenVsBj == SevenSevenVsBlackjack.BeatsAny ? _cfg.SevenSevenPayRate - 1.0 : -1.0;
        return -1.0;
    }

    /// <summary>Compares a non-busted player hand to a non-blackjack dealer result.</summary>
    private (Outcome, double) Compare(int playerTotal, int cards, bool isNaturalBj, bool is777, bool dealerBust, int dealerTotal)
    {
        // 5-card Charlie: any non-busted 5+ card hand auto-wins when the dealer has no natural.
        if (_cfg.FiveCardCharlie && cards >= 5)
            return (Outcome.Win, _cfg.Win5PlusUsesBlackjackPayout ? _cfg.BlackjackPayRate : _cfg.NormalPayRate);

        if (isNaturalBj) // dealer has no natural here, so a player natural always wins
            return (Outcome.Win, _cfg.BlackjackPayRate);

        if (is777)
        {
            if (dealerBust || dealerTotal < 21) return (Outcome.Win, _cfg.SevenSevenPayRate);
            // dealer has a (multi-card) 21
            return _cfg.SevenSevenVsBj == SevenSevenVsBlackjack.DoesNot
                ? (Outcome.Push, 0.0)
                : (Outcome.Win, _cfg.SevenSevenPayRate);
        }

        double winRate = (_cfg.Win5PlusUsesBlackjackPayout && cards >= 5) ? _cfg.BlackjackPayRate : _cfg.NormalPayRate;

        if (dealerBust) return (Outcome.Win, winRate);
        if (playerTotal > dealerTotal) return (Outcome.Win, winRate);
        if (playerTotal == dealerTotal) return (Outcome.Push, 0.0);
        return (Outcome.Loss, 0.0);
    }

    // ---------- Player decision recursion (hit / stand / double) ----------

    private bool Is777(bool allSevens, int cards) => _cfg.Enable777 && allSevens && cards == 3;

    /// <summary>
    /// Best EV of a hand that may still hit/stand (and double on its first action when
    /// <paramref name="canDouble"/>). Splitting is handled by <see cref="EvalSplit"/>.
    /// </summary>
    private double EvalHand(int total, bool soft, int cards, bool allSevens, bool canDouble)
    {
        // Charlie / forced stands are terminal: nothing beats an auto-win or improves on 21.
        if (_cfg.FiveCardCharlie && cards >= 5)
            return Resolve(total, cards, false, Is777(allSevens, cards), 1.0, false);

        var key = (total, soft, Math.Min(cards, 5), allSevens, canDouble);
        if (_memo.TryGetValue(key, out var cached))
            return cached;

        double standEv = Resolve(total, cards, false, Is777(allSevens, cards), 1.0, false);
        double best = standEv;

        if (total < 21)
        {
            double hitEv = 0;
            foreach (int v in Cards.Values)
            {
                double p = Cards.Prob(v);
                var (nt, ns) = Cards.Add(total, soft, v);
                hitEv += p * (nt > 21 ? -1.0 : EvalHand(nt, ns, cards + 1, allSevens && v == 7, false));
            }
            if (hitEv > best) best = hitEv;

            if (canDouble && _cfg.EnableDoubleDowns)
            {
                double dblEv = 0;
                foreach (int v in Cards.Values)
                {
                    double p = Cards.Prob(v);
                    var (nt, _) = Cards.Add(total, soft, v);
                    dblEv += p * (nt > 21
                        ? -2.0
                        : Resolve(nt, cards + 1, false, Is777(allSevens && v == 7, cards + 1), 2.0, _cfg.TieOnDoubleReturnsHalf));
                }
                if (dblEv > best) best = dblEv;
            }
        }

        _memo[key] = best;
        return best;
    }

    // ---------- Splitting ----------

    private double SurrenderEv()
    {
        return _cfg.Surrender switch
        {
            SurrenderMode.Early => -0.5,
            SurrenderMode.Late => -1.0 * _dist.Blackjack + -0.5 * (1.0 - _dist.Blackjack),
            _ => double.NegativeInfinity
        };
    }

    /// <summary>
    /// Total EV of having split a pair of <paramref name="cardValue"/>, having performed
    /// <paramref name="splitsDone"/> splits so far. By symmetry the two hands have equal EV, so this
    /// returns 2 * (EV of one resulting hand).
    /// </summary>
    private double EvalSplit(int cardValue, int splitsDone)
    {
        bool aces = cardValue == 1;
        bool canDoubleAfterSplit = _cfg.EnableDoubleDowns && _cfg.EnableDoubleOnSplits;
        bool canSurrenderAfterSplit = _cfg.AllowSurrenderOnSplits && _cfg.Surrender != SurrenderMode.None;

        double perHand = 0;
        var (baseTotal, baseSoft) = Cards.Start(cardValue);

        foreach (int v in Cards.Values)
        {
            double p = Cards.Prob(v);
            var (t, s) = Cards.Add(baseTotal, baseSoft, v);
            bool allSevens = cardValue == 7 && v == 7;

            double handEv;
            if (aces && !_cfg.AllowHitOnSplitAces)
            {
                // Split aces get exactly one card and must stand (a resulting 21 is not a natural).
                handEv = Resolve(t, 2, false, false, 1.0, false);
            }
            else
            {
                handEv = EvalHand(t, s, 2, allSevens, canDoubleAfterSplit);
            }

            if (canSurrenderAfterSplit)
                handEv = Math.Max(handEv, SurrenderEv());

            // Option to resplit when the drawn card pairs up again.
            bool canResplit = v == cardValue
                              && splitsDone < _cfg.MaxSplits
                              && (!aces || _cfg.AllowResplitAces);
            if (canResplit)
                handEv = Math.Max(handEv, EvalSplit(cardValue, splitsDone + 1));

            perHand += p * handEv;
        }

        return 2.0 * perHand;
    }

    // ---------- Top-level cell evaluation ----------

    /// <summary>
    /// Evaluate a starting two-card hand against an upcard. <paramref name="isPair"/>/<paramref name="pairValue"/>
    /// enable the split option; for hard/soft non-pair rows pass isPair = false.
    /// </summary>
    public CellResult Evaluate(int total, bool soft, bool isPair, int pairValue, int upcard)
    {
        SetUpcard(upcard);

        var r = new CellResult();
        bool allSevens = isPair && pairValue == 7;

        // Natural blackjack: nothing to decide.
        if (soft && total == 21)
        {
            r.Best = PlayerAction.Blackjack;
            r.BestEv = r.StandEv = Resolve(21, 2, true, false, 1.0, false);
            r.HitEv = double.NegativeInfinity;
            return r;
        }

        r.StandEv = Resolve(total, 2, false, false, 1.0, false);

        // Hit: draw one card, then play out (no double/split after a hit).
        double hitEv = 0;
        foreach (int v in Cards.Values)
        {
            double p = Cards.Prob(v);
            var (nt, ns) = Cards.Add(total, soft, v);
            hitEv += p * (nt > 21 ? -1.0 : EvalHand(nt, ns, 3, allSevens && v == 7, false));
        }
        r.HitEv = hitEv;

        // Double: one card at twice the stake, then stand.
        if (_cfg.EnableDoubleDowns)
        {
            double dblEv = 0;
            foreach (int v in Cards.Values)
            {
                double p = Cards.Prob(v);
                var (nt, _) = Cards.Add(total, soft, v);
                dblEv += p * (nt > 21
                    ? -2.0
                    : Resolve(nt, 3, false, Is777(allSevens && v == 7, 3), 2.0, _cfg.TieOnDoubleReturnsHalf));
            }
            r.DoubleEv = dblEv;
        }

        // Split.
        if (isPair && _cfg.MaxSplits > 0)
            r.SplitEv = EvalSplit(pairValue, 1);

        // Surrender.
        if (_cfg.Surrender != SurrenderMode.None)
            r.SurrenderEv = SurrenderEv();

        // Pick the best action (stable tie-break order favours the simpler action).
        r.Best = PlayerAction.Stand;
        r.BestEv = r.StandEv;
        Consider(r, PlayerAction.Hit, r.HitEv);
        Consider(r, PlayerAction.Double, r.DoubleEv);
        Consider(r, PlayerAction.Split, r.SplitEv);
        Consider(r, PlayerAction.Surrender, r.SurrenderEv);
        return r;
    }

    /// <summary>
    /// Evaluate an in-progress hand that has already taken at least one hit (3+ cards), so only
    /// Stand and Hit remain legal. <paramref name="cards"/> is the actual card count (clamped to 5 by
    /// the memo) and <paramref name="allSevens"/> marks a three-sevens 21 for 777 handling.
    /// </summary>
    public CellResult EvaluateDraw(int total, bool soft, int cards, bool allSevens, int upcard)
    {
        SetUpcard(upcard);

        var r = new CellResult
        {
            DoubleEv = double.NegativeInfinity,
            SplitEv = double.NegativeInfinity,
            SurrenderEv = double.NegativeInfinity,
        };

        if (total > 21)
        {
            r.Best = PlayerAction.Stand;
            r.BestEv = r.StandEv = -1.0;
            r.HitEv = double.NegativeInfinity;
            return r;
        }

        r.StandEv = Resolve(total, cards, false, Is777(allSevens, cards), 1.0, false);

        if (total < 21)
        {
            double hitEv = 0;
            foreach (int v in Cards.Values)
            {
                double p = Cards.Prob(v);
                var (nt, ns) = Cards.Add(total, soft, v);
                hitEv += p * (nt > 21 ? -1.0 : EvalHand(nt, ns, cards + 1, allSevens && v == 7, false));
            }
            r.HitEv = hitEv;
        }
        else
        {
            r.HitEv = double.NegativeInfinity;
        }

        r.Best = PlayerAction.Stand;
        r.BestEv = r.StandEv;
        Consider(r, PlayerAction.Hit, r.HitEv);
        return r;
    }

    private static void Consider(CellResult r, PlayerAction action, double ev)
    {
        if (ev > r.BestEv + 1e-12)
        {
            r.BestEv = ev;
            r.Best = action;
        }
    }

    /// <summary>
    /// Player's expected edge "off the top" under optimal play: every initial deal (upcard and two
    /// player cards) weighted by infinite-deck probability. Positive = player-favourable table.
    /// </summary>
    public double PlayerEdge()
    {
        double edge = 0;
        foreach (int up in Cards.Values)
        {
            double pUp = Cards.Prob(up);
            foreach (int c1 in Cards.Values)
            {
                double p1 = Cards.Prob(c1);
                foreach (int c2 in Cards.Values)
                {
                    double p2 = Cards.Prob(c2);
                    var (total, soft) = Cards.Add(Cards.Start(c1).total, Cards.Start(c1).soft, c2);
                    bool pair = c1 == c2;
                    var res = Evaluate(total, soft, pair, c1, up);
                    edge += pUp * p1 * p2 * res.BestEv;
                }
            }
        }
        return edge;
    }
}
