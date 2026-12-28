using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BlackjackAdvisor.Solving;
using Dalamud.Bindings.ImGui;

namespace BlackjackAdvisor;

// Table manuelle : pour un blackjack qui n'ecrit pas dans le chat (celui de GrabbySlappy).
// Tu cliques tes cartes et la carte du croupier ; le solveur exact donne le conseil.
public sealed partial class Plugin
{
    private readonly List<int> _manCards = new();   // 1 = As, 2..10
    private int _manUp = 0;
    private StrategyTable? _manTable;
    private string _manKey = "";
    private string _manBuildingKey = "";

    private GameConfig BuildManualCfg() => new GameConfig
    {
        NormalPayRate = 2.0,
        BlackjackPayRate = _config.ManBj32 ? 2.5 : 2.2,
        MaxSplits = _config.ManMaxSplits,
        EnableDoubleDowns = _config.ManDouble,
        EnableDoubleOnSplits = _config.ManDoubleSplit,
        PlayerBlackjackBeatsDealerBlackjack = false,
        DealerStandHard = 17,
        DealerAllowSoftStand = _config.ManSoftStand,
        DealerStandSoft = 17,
        FiveCardCharlie = _config.ManCharlie,
        Win5PlusUsesBlackjackPayout = false,
        Surrender = _config.ManSurrender ? SurrenderMode.Early : SurrenderMode.None,
        AllowSurrenderOnSplits = false,
        Enable777 = false,
    };

    private string ManualKey() =>
        $"{_config.ManBj32}|{_config.ManCharlie}|{_config.ManSoftStand}|{_config.ManDouble}|{_config.ManDoubleSplit}|{_config.ManMaxSplits}|{_config.ManSurrender}";

    private void EnsureManualTable()
    {
        var key = ManualKey();
        if (key == _manKey || key == _manBuildingKey) return;
        _manBuildingKey = key;
        var cfg = BuildManualCfg();
        Task.Run(() =>
        {
            try { var t = StrategyTable.Build(cfg); _manTable = t; _manKey = key; }
            catch (Exception e) { Log.Error(e, "[BlackjackAdvisor] Table manuelle"); }
            finally { if (_manBuildingKey == key) _manBuildingKey = ""; }
        });
    }

    private static string CardName(int v) => v == 1 ? "A" : v.ToString();

    private void DrawManualTab()
    {
        ImGui.TextWrapped(L("Pour le blackjack qui n'ecrit pas dans le chat : clique tes cartes et celle du croupier, le solveur exact donne le conseil. Les regles en vert sont lues a l'ecran, les autres sont a verifier.",
                            "For the blackjack that doesn't write to chat: click your cards and the dealer's, the exact solver gives the advice. Rules marked 'seen' were read on screen, the others need checking."));
        EnsureManualTable();

        var ch = false;
        void Chk(string label, bool seen, bool val, Action<bool> set)
        {
            var v = val;
            if (ImGui.Checkbox(label + "##man" + label, ref v)) { set(v); ch = true; }
            ImGui.SameLine();
            ImGui.TextColored(seen ? ColGood : ColWarn, seen ? L("(vu a l'ecran)", "(seen)") : L("(a verifier)", "(to check)"));
        }
        if (ImGui.CollapsingHeader(L("Regles", "Rules")))
        {
            Chk(L("Blackjack paye 3:2", "Blackjack pays 3:2"), true, _config.ManBj32, v => _config.ManBj32 = v);
            Chk(L("5 cartes sans bust = gagne", "5 cards without bust wins"), true, _config.ManCharlie, v => _config.ManCharlie = v);
            Chk(L("Croupier reste sur 17 mou", "Dealer stands on soft 17"), false, _config.ManSoftStand, v => _config.ManSoftStand = v);
            Chk(L("Double autorise", "Double allowed"), false, _config.ManDouble, v => _config.ManDouble = v);
            Chk(L("Double apres split", "Double after split"), false, _config.ManDoubleSplit, v => _config.ManDoubleSplit = v);
            Chk(L("Abandon (surrender)", "Surrender"), false, _config.ManSurrender, v => _config.ManSurrender = v);
            var ms = _config.ManMaxSplits;
            ImGui.SetNextItemWidth(100);
            if (ImGui.InputInt(L("Splits max", "Max splits") + "##manms", ref ms)) { _config.ManMaxSplits = Math.Clamp(ms, 0, 6); ch = true; }
            ImGui.SameLine(); ImGui.TextColored(ColWarn, L("(a verifier)", "(to check)"));
            ImGui.TextDisabled(L("Toujours supposes : paquet infini, le croupier ne regarde pas sa 2e carte avant la fin (son blackjack bat doubles et splits), egalite = mise rendue.",
                                  "Always assumed: infinite deck, dealer doesn't peek (his blackjack beats doubles and splits), tie = bet returned."));
        }
        if (ch) SaveConfig(force: true);

        Section(L("Carte visible du croupier", "Dealer upcard"));
        for (var v = 1; v <= 10; v++)
        {
            if (v > 1) ImGui.SameLine();
            var sel = _manUp == v;
            if (sel) ImGui.PushStyleColor(ImGuiCol.Button, ColGood);
            if (ImGui.Button(CardName(v) + "##up" + v, new System.Numerics.Vector2(34, 0))) _manUp = sel ? 0 : v;
            if (sel) ImGui.PopStyleColor();
        }

        Section(L("Tes cartes (10 = 10, V, D, R)", "Your cards (10 = 10, J, Q, K)"));
        for (var v = 1; v <= 10; v++)
        {
            if (v > 1) ImGui.SameLine();
            if (ImGui.Button(CardName(v) + "##pc" + v, new System.Numerics.Vector2(34, 0)) && _manCards.Count < 12) _manCards.Add(v);
        }
        if (ImGui.Button(L("Retirer la derniere", "Remove last") + "##pcundo") && _manCards.Count > 0) _manCards.RemoveAt(_manCards.Count - 1);
        ImGui.SameLine();
        if (ImGui.Button(L("Nouvelle main", "New hand") + "##pcnew")) { _manCards.Clear(); _manUp = 0; }

        Section(L("Conseil", "Advice"));
        ImGui.TextUnformatted($"{L("Ta main", "Your hand")} : {(_manCards.Count == 0 ? "-" : string.Join(" ", _manCards.Select(CardName)))}");
        if (_manCards.Count > 0)
        {
            var (t, soft) = Cards.Total(_manCards);
            ImGui.SameLine(); ImGui.TextUnformatted($"  = {t}{(soft ? " soft" : "")}");
            if (t > 21) ImGui.TextColored(ColBad, L("Bust.", "Bust."));
        }
        ImGui.TextUnformatted($"{L("Croupier", "Dealer")} : {(_manUp == 0 ? "-" : CardName(_manUp))}");

        if (_manTable == null || _manKey != ManualKey())
        {
            ImGui.TextColored(ColWarn, L("Calcul de la strategie en cours...", "Computing strategy..."));
            return;
        }
        if (_manCards.Count == 0 || _manUp == 0) { ImGui.TextDisabled(L("Choisis ta main et la carte du croupier.", "Pick your hand and the dealer card.")); return; }
        var res = _manTable.Lookup(_manCards, _manUp);
        if (res == null) return;
        var text = res.Best switch
        {
            PlayerAction.Hit => L("TIRER", "HIT"),
            PlayerAction.Stand => L("RESTER", "STAND"),
            PlayerAction.Double => L("DOUBLER", "DOUBLE"),
            PlayerAction.Split => L("SEPARER (split)", "SPLIT"),
            PlayerAction.Blackjack => L("BLACKJACK !", "BLACKJACK!"),
            _ => res.Best.ToString(),
        };
        ImGui.SetWindowFontScale(1.6f);
        ImGui.TextColored(ColGood, text);
        ImGui.SetWindowFontScale(1f);
        string Ev(double e) => double.IsNegativeInfinity(e) ? "-" : (e * 100).ToString("+0.0;-0.0") + " %";
        ImGui.TextDisabled($"{L("Gain moyen par mise", "Average gain per bet")} : {L("rester", "stand")} {Ev(res.StandEv)}  |  {L("tirer", "hit")} {Ev(res.HitEv)}  |  {L("doubler", "double")} {Ev(res.DoubleEv)}  |  split {Ev(res.SplitEv)}");
    }
}
