using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace BlackjackAdvisor.Solving;

/// <summary>Aggregate statistics from a Monte Carlo run of N rounds at the current table rules.</summary>
public sealed class SimResult
{
    public long Rounds;          // initial deals played (one base bet each)
    public long Hands;           // individual hands resolved (splits create extra hands per round)

    public double NetUnits;      // total net profit, in base-bet units
    public double MeanPerRound => Rounds > 0 ? NetUnits / Rounds : 0.0; // realized edge per round
    public double StdDevPerRound;
    public double BestRound;
    public double WorstRound;

    public long Wins, Losses, Pushes;   // per resolved hand
    public long PlayerBlackjacks;
    public long PlayerBusts;
    public long DealerBusts;
    public long DealerBlackjacks;
    public long Doubles, Splits, Surrenders;

    // Flat-bet gil bankroll path.
    public long Bet;
    public long StartBank;
    public long EndBank;
    public long PeakBank;
    public long TroughBank;
    public bool Busted;          // bankroll fell below one bet (only when stop-on-ruin is on)
    public long RoundsBeforeBust;

    public bool Canceled;
}

/// <summary>
/// Plays out random rounds of blackjack under a <see cref="GameConfig"/>, making decisions from a
/// pre-solved <see cref="StrategyTable"/> (the same optimal strategy the advisor uses). The card model
/// matches the solver: an infinite shoe (draw with replacement, P(ten) = 4/13) and ENHC / no-peek
/// dealing, so a dealer natural takes the full wager including money added by doubling and splitting.
/// Resolution mirrors <see cref="Solver"/> exactly, so the realized mean converges to <c>strategy.Edge</c>.
///
/// One instance is single-use per run and not thread-safe; create a fresh one (with its own
/// <see cref="Random"/>) for each background run.
/// </summary>
public sealed class Simulator
{
    private readonly GameConfig _cfg;
    private readonly StrategyTable _strategy;
    private readonly Random _rng;

    /// <summary>Rounds completed so far — read from the UI thread for a progress bar.</summary>
    public long Progress;

    public Simulator(GameConfig cfg, StrategyTable strategy, Random rng)
    {
        _cfg = cfg;
        _strategy = strategy;
        _rng = rng;
    }

    /// <summary>Draw one card value from the infinite shoe: 1 = ace, 10 = any ten-valued card.</summary>
    private int Draw()
    {
        int rank = _rng.Next(1, 14); // 1..13
        return rank >= 10 ? 10 : rank;
    }

    // ---------------------------------------------------------------- public entry point

    public SimResult Run(long rounds, long bet, long startBank, bool stopOnRuin, CancellationToken ct)
    {
        var res = new SimResult
        {
            Bet = bet,
            StartBank = startBank,
            BestRound = double.NegativeInfinity,
            WorstRound = double.PositiveInfinity,
        };

        long bank = startBank;
        long peak = startBank, trough = startBank;
        double sumSq = 0;

        for (long i = 0; i < rounds; i++)
        {
            if ((i & 0x3FFF) == 0)
            {
                if (ct.IsCancellationRequested) { res.Canceled = true; break; }
                Progress = i;
            }

            if (stopOnRuin && bet > 0 && bank < bet)
            {
                res.Busted = true;
                res.RoundsBeforeBust = i;
                break;
            }

            double net = RunRound(res);
            res.Rounds++;
            res.NetUnits += net;
            sumSq += net * net;
            if (net > res.BestRound) res.BestRound = net;
            if (net < res.WorstRound) res.WorstRound = net;

            bank += (long)Math.Round(net * bet);
            if (bank > peak) peak = bank;
            if (bank < trough) trough = bank;
        }

        res.Hands = res.Wins + res.Losses + res.Pushes;
        if (res.Rounds > 0)
        {
            double mean = res.NetUnits / res.Rounds;
            double variance = (sumSq / res.Rounds) - (mean * mean);
            res.StdDevPerRound = variance > 0 ? Math.Sqrt(variance) : 0.0;
        }
        else
        {
            res.BestRound = res.WorstRound = 0;
        }

        res.EndBank = bank;
        res.PeakBank = peak;
        res.TroughBank = trough;
        Progress = res.Rounds;
        return res;
    }

    // ---------------------------------------------------------------- one round

    /// <summary>Deal and play one round (one base bet); returns the round's net result in bet units.</summary>
    private double RunRound(SimResult res)
    {
        int dealerUp = Draw();

        var finished = new List<Hand>(4);
        var first = new List<int>(6) { Draw(), Draw() };
        PlayHand(first, dealerUp, fromSplit: false, splitsDone: 0, stake: 1.0, finished, res);

        // ENHC: the dealer reveals the hole card only after the player has finished.
        int hole = Draw();
        var (dt, _) = Cards.Total(new[] { dealerUp, hole });
        bool dealerNatural = dt == 21;
        int dealerFinal;
        if (dealerNatural)
        {
            res.DealerBlackjacks++;
            dealerFinal = 21;
        }
        else
        {
            dealerFinal = PlayDealer(dealerUp, hole);
            if (dealerFinal == 22) res.DealerBusts++;
        }

        double net = 0;
        foreach (var h in finished)
            net += ResolveHand(h, dealerNatural, dealerFinal, res);
        return net;
    }

    // ---------------------------------------------------------------- player play

    private readonly struct Hand
    {
        public readonly int Total;
        public readonly int Cards;
        public readonly bool NaturalBj;
        public readonly bool Is777;
        public readonly bool Surrendered;
        public readonly bool Doubled;
        public readonly double Stake;

        public Hand(int total, int cards, bool naturalBj, bool is777, bool surrendered, bool doubled, double stake)
        {
            Total = total; Cards = cards; NaturalBj = naturalBj; Is777 = is777;
            Surrendered = surrendered; Doubled = doubled; Stake = stake;
        }
    }

    /// <summary>Play a hand (2+ cards) to a terminal state, appending the resulting hand(s) to the list.</summary>
    private void PlayHand(List<int> cards, int dealerUp, bool fromSplit, int splitsDone, double stake, List<Hand> outHands, SimResult res)
    {
        while (true)
        {
            var (total, soft) = Cards.Total(cards);

            if (total > 21)
            {
                res.PlayerBusts++;
                outHands.Add(new Hand(total, cards.Count, false, false, false, false, stake));
                return;
            }

            if (total == 21)
            {
                bool natural = cards.Count == 2 && !fromSplit;
                if (natural) res.PlayerBlackjacks++;
                bool is777 = _cfg.Enable777 && cards.Count == 3 && AllSevens(cards);
                outHands.Add(new Hand(21, cards.Count, natural, is777, false, false, stake));
                return;
            }

            var cell = _strategy.Lookup(cards, dealerUp)!;
            switch (Choose(cell, cards, total, fromSplit, splitsDone))
            {
                case PlayerAction.Stand:
                    outHands.Add(new Hand(total, cards.Count, false, false, false, false, stake));
                    return;

                case PlayerAction.Surrender:
                    res.Surrenders++;
                    outHands.Add(new Hand(total, cards.Count, false, false, true, false, 1.0));
                    return;

                case PlayerAction.Double:
                    res.Doubles++;
                    cards.Add(Draw());
                    var (dtot, _) = Cards.Total(cards);
                    if (dtot > 21) res.PlayerBusts++;
                    outHands.Add(new Hand(dtot, cards.Count, false, false, false, true, 2.0));
                    return;

                case PlayerAction.Split:
                    res.Splits++;
                    PlaySplit(cards[0], splitsDone + 1, dealerUp, outHands, res);
                    return;

                case PlayerAction.Hit:
                default:
                    cards.Add(Draw());
                    continue;
            }
        }
    }

    /// <summary>Play out the two hands produced by splitting a pair of <paramref name="cardValue"/>.</summary>
    private void PlaySplit(int cardValue, int splitsDone, int dealerUp, List<Hand> outHands, SimResult res)
    {
        bool aces = cardValue == 1;

        for (int k = 0; k < 2; k++)
        {
            int v = Draw();
            var cards = new List<int>(6) { cardValue, v };

            // Split aces get exactly one card and must stand — unless they pair up and resplitting
            // aces is allowed and EV-positive.
            if (aces && !_cfg.AllowHitOnSplitAces)
            {
                bool canResplit = v == cardValue && splitsDone < _cfg.MaxSplits && _cfg.AllowResplitAces;
                if (canResplit)
                {
                    var cell = _strategy.Lookup(cards, dealerUp);
                    if (cell != null && cell.SplitEv > cell.StandEv)
                    {
                        res.Splits++;
                        PlaySplit(cardValue, splitsDone + 1, dealerUp, outHands, res);
                        continue;
                    }
                }

                var (t, _) = Cards.Total(cards);
                outHands.Add(new Hand(t, 2, false, false, false, false, 1.0));
                continue;
            }

            PlayHand(cards, dealerUp, fromSplit: true, splitsDone, stake: 1.0, outHands, res);
        }
    }

    /// <summary>Pick the highest-EV action that is legal in the current game state.</summary>
    private PlayerAction Choose(CellResult r, List<int> cards, int total, bool fromSplit, int splitsDone)
    {
        var best = PlayerAction.Stand;
        double bestEv = r.StandEv;

        if (total < 21 && !double.IsNegativeInfinity(r.HitEv) && r.HitEv > bestEv)
        {
            best = PlayerAction.Hit;
            bestEv = r.HitEv;
        }

        bool isPair = cards.Count == 2 && cards[0] == cards[1];
        bool aces = isPair && cards[0] == 1;

        bool canDouble = cards.Count == 2 && _cfg.EnableDoubleDowns
                         && (!fromSplit || _cfg.EnableDoubleOnSplits)
                         && !double.IsNegativeInfinity(r.DoubleEv);
        if (canDouble && r.DoubleEv > bestEv)
        {
            best = PlayerAction.Double;
            bestEv = r.DoubleEv;
        }

        bool canSplit = isPair && splitsDone < _cfg.MaxSplits
                        && (!aces || !fromSplit || _cfg.AllowResplitAces)
                        && !double.IsNegativeInfinity(r.SplitEv);
        if (canSplit && r.SplitEv > bestEv)
        {
            best = PlayerAction.Split;
            bestEv = r.SplitEv;
        }

        bool canSurrender = cards.Count == 2 && _cfg.Surrender != SurrenderMode.None
                            && (!fromSplit || _cfg.AllowSurrenderOnSplits)
                            && !double.IsNegativeInfinity(r.SurrenderEv);
        if (canSurrender && r.SurrenderEv > bestEv)
            best = PlayerAction.Surrender;

        return best;
    }

    // ---------------------------------------------------------------- dealer play

    private int PlayDealer(int up, int hole)
    {
        var (t, s) = Cards.Total(new[] { up, hole });
        while (!Stands(t, s))
        {
            (t, s) = Cards.Add(t, s, Draw());
            if (t > 21) return 22;
        }
        return t > 21 ? 22 : t;
    }

    private bool Stands(int total, bool soft)
    {
        if (soft && _cfg.DealerAllowSoftStand)
            return total >= _cfg.DealerStandSoft;
        return total >= _cfg.DealerStandHard;
    }

    // ---------------------------------------------------------------- resolution (mirrors Solver)

    private enum Outcome { Win, Push, Loss }

    private double ResolveHand(Hand h, bool dealerNatural, int dealerFinal, SimResult res)
    {
        if (h.Surrendered)
        {
            res.Losses++;
            return _cfg.Surrender == SurrenderMode.Early
                ? -0.5
                : (dealerNatural ? -1.0 : -0.5); // Late: a dealer natural takes the full bet
        }

        if (dealerNatural)
        {
            double net = h.Stake * BjBranchNet(h.NaturalBj, h.Is777);
            if (net > 0) res.Wins++;
            else if (net < 0) res.Losses++;
            else res.Pushes++;
            return net;
        }

        if (h.Total > 21) // player busted (loses even if the dealer would later bust — already drawn)
        {
            res.Losses++;
            return -h.Stake;
        }

        bool dealerBust = dealerFinal == 22;
        var (outcome, rate) = Compare(h.Total, h.Cards, h.NaturalBj, h.Is777, dealerBust, dealerFinal);
        switch (outcome)
        {
            case Outcome.Win:
                res.Wins++;
                return h.Stake * (rate - 1.0);
            case Outcome.Loss:
                res.Losses++;
                return -h.Stake;
            default:
                res.Pushes++;
                return (h.Doubled && _cfg.TieOnDoubleReturnsHalf) ? -0.5 * h.Stake : 0.0;
        }
    }

    private double BjBranchNet(bool isNaturalBj, bool is777)
    {
        if (isNaturalBj)
            return _cfg.PlayerBlackjackBeatsDealerBlackjack ? _cfg.BlackjackPayRate - 1.0 : 0.0;
        if (is777)
            return _cfg.SevenSevenVsBj == SevenSevenVsBlackjack.BeatsAny ? _cfg.SevenSevenPayRate - 1.0 : -1.0;
        return -1.0;
    }

    private (Outcome, double) Compare(int playerTotal, int cards, bool isNaturalBj, bool is777, bool dealerBust, int dealerTotal)
    {
        if (_cfg.FiveCardCharlie && cards >= 5)
            return (Outcome.Win, _cfg.Win5PlusUsesBlackjackPayout ? _cfg.BlackjackPayRate : _cfg.NormalPayRate);

        if (isNaturalBj)
            return (Outcome.Win, _cfg.BlackjackPayRate);

        if (is777)
        {
            if (dealerBust || dealerTotal < 21) return (Outcome.Win, _cfg.SevenSevenPayRate);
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

    private static bool AllSevens(List<int> cards)
    {
        foreach (var c in cards)
            if (c != 7) return false;
        return true;
    }
}
