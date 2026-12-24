using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BlackjackAdvisor.Solving;

namespace BlackjackAdvisor;

// Strategie exacte (solveur du plugin d'un ami, adapte) pour les regles annoncees par The Devil :
// jeu infini, croupier sans "peek" (son blackjack bat toute la mise, doubles et splits compris),
// 5-Card Charlie, blackjack 2,5x, double apres split, 3 splits max, pas de surrender, croupier reste sur 17.
public sealed partial class Plugin
{
    private StrategyTable? _devilTable;
    private GameConfig? _devilCfg;
    private bool _devilTableBuilding;

    private void EnsureDevilTable()
    {
        if (_devilTable != null || _devilTableBuilding) return;
        _devilTableBuilding = true;
        Task.Run(() =>
        {
            try
            {
                var cfg = new GameConfig
                {
                    NormalPayRate = 2.0,
                    BlackjackPayRate = 2.5,
                    MaxSplits = 3,
                    EnableDoubleDowns = true,
                    EnableDoubleOnSplits = true,
                    PlayerBlackjackBeatsDealerBlackjack = false,
                    DealerStandHard = 17,
                    DealerAllowSoftStand = true,
                    DealerStandSoft = 17,
                    FiveCardCharlie = true,
                    Win5PlusUsesBlackjackPayout = true,
                    Surrender = SurrenderMode.None,
                    AllowSurrenderOnSplits = false,
                    Enable777 = false,
                };
                _devilCfg = cfg;
                _devilTable = StrategyTable.Build(cfg);
                Log.Information($"[BlackjackAdvisor] Strategie exacte prete (avantage joueur {_devilTable.Edge * 100:F2} %).");
            }
            catch (Exception e) { Log.Error(e, "[BlackjackAdvisor] Construction de la strategie exacte"); }
            finally { _devilTableBuilding = false; }
        });
    }

    private static int RankToValue(string r) => r == "A" ? 1 : r is "J" or "Q" or "K" or "10" ? 10 : int.Parse(r);

    private string? SolverAdvice(List<string> ranks, int dealerValue, string? pairRank)
    {
        var table = _devilTable;
        if (table == null) return null;
        var up = dealerValue == 11 ? 1 : dealerValue;
        if (up < 1 || up > 10) return null;
        var cards = ranks.Select(RankToValue).ToList();
        var res = table.Lookup(cards, up);
        if (res == null) return null;

        Log.Information($"[BlackjackAdvisor] (solveur) {string.Join(",", ranks)} vs {up} : meilleur={res.Best} EV={res.BestEv:F3} (rester {res.StandEv:F3}, tirer {res.HitEv:F3}, doubler {res.DoubleEv:F3}, split {res.SplitEv:F3})");
        return res.Best switch
        {
            PlayerAction.Hit => TranslateAdvice(AdviceKind.Hit, null),
            PlayerAction.Stand or PlayerAction.Blackjack => TranslateAdvice(AdviceKind.Stand, null),
            PlayerAction.Double => IsFr ? "Double." : "Double down.",
            PlayerAction.Split => TranslateAdvice(AdviceKind.SplitRank, pairRank ?? "?"),
            _ => null,
        };
    }
}
