using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BlackjackAdvisor.Solving;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using V4 = System.Numerics.Vector4;
using V2 = System.Numerics.Vector2;

namespace BlackjackAdvisor;

// Fenetre d'outils : banque (journal / annuler / mode), sessions, detection du chat modifiable, simulateur.
public sealed partial class Plugin
{
    private bool _toolsVisible = false;
    private DateTime _confirmEndSessionUtc = DateTime.MinValue;
    private string _manualAmount = "500k";
    private string _testLine = "";
    private string _testResult = "";

    // Simulation
    private Simulator? _sim;
    private CancellationTokenSource? _simCts;
    private SimResult? _simResult;
    private bool _simRunning;
    private string _simError = "";

    private void DrawToolsWindow()
    {
        if (!_toolsVisible) return;
        ImGui.SetNextWindowSize(new V2(560, 520), ImGuiCond.FirstUseEver);
        if (ImGui.Begin(L("Blackjack Advisor - Outils", "Blackjack Advisor - Tools") + "##bjtools", ref _toolsVisible))
        {
            if (ImGui.BeginTabBar("##bjtabs"))
            {
                if (ImGui.BeginTabItem(L("Table manuelle", "Manual table"))) { DrawManualTab(); ImGui.EndTabItem(); }
                if (ImGui.BeginTabItem(L("Lecture d'ecran", "Screen reading"))) { DrawScreenTab(); ImGui.EndTabItem(); }
                if (ImGui.BeginTabItem(L("Banque", "Bank"))) { DrawBankTab(); ImGui.EndTabItem(); }
                if (ImGui.BeginTabItem("Sessions")) { DrawSessionsTab(); ImGui.EndTabItem(); }
                if (ImGui.BeginTabItem(L("Detection du chat", "Chat detection"))) { DrawPatternsTab(); ImGui.EndTabItem(); }
                if (ImGui.BeginTabItem(L("Simulation", "Simulation"))) { DrawSimTab(); ImGui.EndTabItem(); }
                ImGui.EndTabBar();
            }
        }
        ImGui.End();
    }

    private static string Signed(long v) => (v >= 0 ? "+" : "") + v.ToString("N0");

    // ---------------------------------------------------------------- Banque
    private void DrawBankTab()
    {
        ImGui.TextWrapped(L("Mode de suivi : \"Auto\" enregistre chaque manche detectee, \"Confirmer\" attend ton clic, \"Off\" ne compte rien.",
                            "Tracking mode: \"Auto\" records each detected round, \"Confirm\" waits for your click, \"Off\" counts nothing."));
        var modes = new[] { "auto", "confirm", "off" };
        var labels = new[] { "Auto", L("Confirmer", "Confirm"), "Off" };
        var cur = Math.Max(0, Array.IndexOf(modes, _config.BankMode));
        ImGui.SetNextItemWidth(160);
        if (ImGui.Combo("##bankmode", ref cur, labels, labels.Length)) { _config.BankMode = modes[cur]; SaveConfig(force: true); }

        if (_pendingRounds.Count > 0)
        {
            Section(L("Manches detectees (en attente)", "Detected rounds (pending)"));
            for (var i = 0; i < _pendingRounds.Count; i++)
            {
                var e = _pendingRounds[i];
                ImGui.TextColored(e.Amount >= 0 ? ColGood : ColBad, $"{e.Outcome}  {Signed(e.Amount)}");
                ImGui.SameLine();
                if (ImGui.SmallButton(L("Valider", "Accept") + "##acc" + i)) { AcceptPending(i); break; }
                ImGui.SameLine();
                if (ImGui.SmallButton(L("Ignorer", "Skip") + "##skp" + i)) { _pendingRounds.RemoveAt(i); break; }
            }
        }

        Section(L("Ajout manuel", "Manual entry"));
        ImGui.SetNextItemWidth(140);
        ImGui.InputText("##manamt", ref _manualAmount, 24);
        var amt = ParseGilAmount(_manualAmount);
        ImGui.SameLine(); if (ImGui.Button(L("+ Gain", "+ Win") + "##mw")) AddManual(amt, false);
        ImGui.SameLine(); if (ImGui.Button(L("- Perte", "- Loss") + "##ml")) AddManual(-amt, false);
        if (ImGui.Button(L("+ Depot", "+ Deposit") + "##ma")) AddManual(amt, true);
        ImGui.SameLine(); if (ImGui.Button(L("- Retrait", "- Withdrawal") + "##mr")) AddManual(-amt, true);
        ImGui.SameLine(); ImGui.TextDisabled(L("(depots/retraits : hors statistiques)", "(deposits/withdrawals: excluded from stats)"));

        Section(L("Journal", "Log"));
        if (ImGui.Button(L("Annuler la derniere manche", "Undo last round") + "##undo")) UndoLastRound();
        if (ImGui.BeginTable("##log", 5, ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.RowBg))
        {
            ImGui.TableSetupColumn(L("Heure", "Time")); ImGui.TableSetupColumn(L("Type", "Type"));
            ImGui.TableSetupColumn(L("Montant", "Amount")); ImGui.TableSetupColumn(L("Croupier", "Dealer")); ImGui.TableSetupColumn("");
            ImGui.TableHeadersRow();
            var start = Math.Max(0, _config.RoundLog.Count - 25);
            for (var i = _config.RoundLog.Count - 1; i >= start; i--)
            {
                var e = _config.RoundLog[i];
                ImGui.TableNextRow();
                ImGui.TableNextColumn(); ImGui.TextUnformatted(e.Time.ToString("dd/MM HH:mm"));
                ImGui.TableNextColumn(); ImGui.TextUnformatted(e.Outcome);
                ImGui.TableNextColumn(); ImGui.TextColored(e.Amount >= 0 ? ColGood : ColBad, Signed(e.Amount));
                ImGui.TableNextColumn(); ImGui.TextUnformatted(e.Dealer);
                ImGui.TableNextColumn();
                if (ImGui.SmallButton("x##del" + i)) { DeleteLogEntry(i); break; }
            }
            ImGui.EndTable();
        }
    }

    // ---------------------------------------------------------------- Sessions
    private void DrawSessionsTab()
    {
        var s = CurrentSessionStats();
        var hours = Math.Max((s.End - s.Start).TotalHours, 1.0 / 3600);
        Section(L("Session en cours", "Current session"));
        ImGui.TextUnformatted($"{L("Debut", "Start")} : {s.Start:dd/MM/yyyy HH:mm}  ({(s.End - s.Start).TotalMinutes:F0} min)");
        ImGui.TextColored(s.Net >= 0 ? ColGood : ColBad, $"{L("Bilan", "Net")} : {Signed(s.Net)} gil   ({Signed((long)(s.Net / hours))} gil/h)");
        ImGui.TextUnformatted($"{L("Manches", "Rounds")} : {s.Rounds}   {L("Gagnees", "Won")} : {s.Wins}   {L("Perdues", "Lost")} : {s.Losses}   " +
                              $"({(s.Rounds > 0 ? 100.0 * s.Wins / s.Rounds : 0):F0} %)");
        ImGui.TextUnformatted($"{L("Plus gros gain", "Biggest win")} : {s.BiggestWin:N0}   {L("Plus grosse perte", "Biggest loss")} : {s.BiggestLoss:N0}");
        if (s.Adjustments != 0) ImGui.TextColored(ColMuted, $"{L("Ajustements", "Adjustments")} : {Signed(s.Adjustments)}");

        if (DangerButton(L("Terminer la session", "End session"), ref _confirmEndSessionUtc)) EndSession();
        ImGui.SameLine();
        if (ImGui.Button(L("Exporter en CSV", "Export CSV") + "##csvs")) ExportSessionsCsv();
        if (_lastSessionCsv.Length > 0) ImGui.TextDisabled(_lastSessionCsv);

        Section(L("Historique", "History"));
        if (ImGui.BeginTable("##sess", 6, ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.RowBg))
        {
            ImGui.TableSetupColumn(L("Debut", "Start")); ImGui.TableSetupColumn(L("Duree", "Length"));
            ImGui.TableSetupColumn(L("Manches", "Rounds")); ImGui.TableSetupColumn(L("Gagnees %", "Win %"));
            ImGui.TableSetupColumn("Net"); ImGui.TableSetupColumn("gil/h");
            ImGui.TableHeadersRow();
            foreach (var r in Enumerable.Reverse(_config.Sessions).Take(30))
            {
                var h = Math.Max((r.End - r.Start).TotalHours, 1.0 / 3600);
                ImGui.TableNextRow();
                ImGui.TableNextColumn(); ImGui.TextUnformatted(r.Start.ToString("dd/MM HH:mm"));
                ImGui.TableNextColumn(); ImGui.TextUnformatted($"{h:F1} h");
                ImGui.TableNextColumn(); ImGui.TextUnformatted(r.Rounds.ToString());
                ImGui.TableNextColumn(); ImGui.TextUnformatted(r.Rounds > 0 ? $"{100.0 * r.Wins / r.Rounds:F0}" : "-");
                ImGui.TableNextColumn(); ImGui.TextColored(r.Net >= 0 ? ColGood : ColBad, Signed(r.Net));
                ImGui.TableNextColumn(); ImGui.TextUnformatted(Signed((long)(r.Net / h)));
            }
            ImGui.EndTable();
        }
    }

    // ---------------------------------------------------------------- Detection du chat
    private void DrawPatternsTab()
    {
        ImGui.TextWrapped(L("Ces motifs servent a lire un croupier inconnu sans mise a jour du plugin. Les regex .NET sont acceptees. Un motif invalide est remplace par celui par defaut.",
                            "These patterns let you read an unknown dealer without a plugin update. .NET regexes are accepted. An invalid pattern falls back to the default."));
        var pt = _config.Patterns ??= new ChatPatterns();
        var changed = false;
        void Field(string label, string key, string val, Action<string> set)
        {
            var v = val;
            ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X * 0.62f);
            if (ImGui.InputText(label + "##pat" + key, ref v, 200)) { set(v); changed = true; }
            if (PatternErrors.TryGetValue(key, out var err)) ImGui.TextColored(ColBad, err);
        }
        Field(L("Mots du prompt de decision", "Decision prompt words"), "PromptWords", pt.PromptWords, v => pt.PromptWords = v);
        Field(L("Banniere de tour (groupe name)", "Turn banner (group name)"), "TurnPattern", pt.TurnPattern, v => pt.TurnPattern = v);
        Field(L("Debut de la main du croupier", "Dealer hand start"), "DealerHandPattern", pt.DealerHandPattern, v => pt.DealerHandPattern = v);
        Field(L("Mot : victoire", "Word: win"), "WinLabel", pt.WinLabel, v => pt.WinLabel = v);
        Field(L("Mot : defaite", "Word: loss"), "LoseLabel", pt.LoseLabel, v => pt.LoseLabel = v);
        Field(L("Mot : egalite", "Word: push"), "PushLabel", pt.PushLabel, v => pt.PushLabel = v);
        if (changed) { RebuildPatterns(); SaveConfig(); }
        if (ImGui.Button(L("Remettre par defaut", "Reset to defaults") + "##patreset")) { _config.Patterns = new ChatPatterns(); RebuildPatterns(); SaveConfig(force: true); }

        Section(L("Tester une ligne", "Test a line"));
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X * 0.85f);
        ImGui.InputText("##testline", ref _testLine, 600);
        if (ImGui.Button(L("Analyser", "Analyze") + "##testgo")) _testResult = TestLine(_testLine);
        if (_testResult.Length > 0) ImGui.TextWrapped(_testResult);
    }

    private string TestLine(string raw)
    {
        var t = StripDecorations(raw);
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"{L("Texte nettoye", "Cleaned text")} : {t}");
        sb.AppendLine($"{L("Ligne de decision", "Decision prompt")} : {(IsPromptLine(t) ? L("oui", "yes") : L("non", "no"))}");
        var tm = UniTurnRegex.Match(t);
        if (tm.Success && !IsPromptLine(t))
        {
            var nm = tm.Groups["name"].Value.Replace("=", " ").Trim();
            sb.AppendLine($"{L("Banniere de tour", "Turn banner")} : {nm} -> {(IsLocalPlayerSubstring(nm) ? L("toi", "you") : L("un autre joueur", "another player"))}");
        }
        else sb.AppendLine($"{L("Banniere de tour", "Turn banner")} : {L("non", "no")}");
        var h = ParseHandPart(t, true);
        sb.AppendLine($"{L("Ta main", "Your hand")} : {(h.has ? $"{h.total}{(h.soft ? " soft" : "")}  {h.hand}" : L("non trouvee", "not found"))}");
        var d = ParseDealerPart(t);
        sb.AppendLine($"{L("Croupier", "Dealer")} : {(d.has ? $"{d.value} ({d.card})" : L("non trouve", "not found"))}");
        foreach (var (rx, name) in new[] { (UWinRx, "Win"), (ULoseRx, "Lose"), (UPushRx, "Push") })
        {
            var m = rx.Match(t);
            if (m.Success) sb.AppendLine($"{name} : {m.Groups["l"].Value.Trim()}  ->  {(MyHandsIn(m.Groups["l"].Value).Count > 0 ? L("tu y es", "you are in it") : L("pas toi", "not you"))}");
        }
        return sb.ToString();
    }

    // ---------------------------------------------------------------- Simulation
    private void DrawSimTab()
    {
        if (_devilTable == null || _devilCfg == null)
        {
            ImGui.TextColored(ColWarn, L("La strategie exacte n'est pas encore prete (quelques secondes apres le demarrage).", "The exact strategy isn't ready yet (a few seconds after startup)."));
            return;
        }
        ImGui.TextWrapped(L("Simule des manches avec la strategie optimale et les regles du Devil (paquet infini, croupier sans peek). Les montants acceptent 500k, 2m...",
                            "Simulates rounds with optimal strategy and the Devil's rules (infinite deck, no peek). Amounts accept 500k, 2m..."));
        var bet = _config.SimBet; var bank = _config.SimBank; var rounds = _config.SimRounds; var stop = _config.SimStopOnRuin;
        ImGui.SetNextItemWidth(140); if (ImGui.InputText(L("Mise", "Bet") + "##simbet", ref bet, 24)) { _config.SimBet = bet; SaveConfig(); }
        ImGui.SetNextItemWidth(140); if (ImGui.InputText(L("Banque de depart", "Starting bank") + "##simbank", ref bank, 24)) { _config.SimBank = bank; SaveConfig(); }
        ImGui.SetNextItemWidth(140); if (ImGui.InputInt(L("Manches", "Rounds") + "##simrounds", ref rounds, 10000, 100000)) { _config.SimRounds = Math.Clamp(rounds, 1000, 5_000_000); SaveConfig(); }
        if (ImGui.Checkbox(L("S'arreter si la banque ne couvre plus une mise", "Stop when the bank can't cover a bet") + "##simstop", ref stop)) { _config.SimStopOnRuin = stop; SaveConfig(); }

        var betV = ParseGilAmount(_config.SimBet); var bankV = ParseGilAmount(_config.SimBank);
        var edge = _devilTable.Edge;
        ImGui.TextColored(ColInfo, $"{L("Avantage theorique du joueur", "Theoretical player edge")} : {edge * 100:+0.00;-0.00} %");

        if (!_simRunning)
        {
            if (ImGui.Button(L("Lancer la simulation", "Run simulation") + "##simrun")) StartSim(betV, bankV);
        }
        else
        {
            var prog = _sim != null ? (float)_sim.Progress / Math.Max(1, _config.SimRounds) : 0f;
            ImGui.ProgressBar(Math.Clamp(prog, 0f, 1f), new V2(220, 0));
            ImGui.SameLine();
            if (ImGui.Button(L("Annuler", "Cancel") + "##simcancel")) _simCts?.Cancel();
        }
        if (_simError.Length > 0) ImGui.TextColored(ColBad, _simError);

        var r = _simResult;
        if (r != null)
        {
            Section(L("Resultat", "Result"));
            ImGui.TextUnformatted($"{L("Manches jouees", "Rounds played")} : {r.Rounds:N0}   {(r.Canceled ? L("(annulee)", "(canceled)") : "")}{(r.Busted ? L("   RUINE", "   BUSTED OUT") : "")}");
            ImGui.TextColored(r.EndBank >= r.StartBank ? ColGood : ColBad, $"{L("Banque finale", "Final bank")} : {r.EndBank:N0}  ({Signed(r.EndBank - r.StartBank)})");
            ImGui.TextUnformatted($"{L("Plus haut", "Peak")} : {r.PeakBank:N0}   {L("Plus bas", "Trough")} : {r.TroughBank:N0}");
            ImGui.TextUnformatted($"{L("Moyenne par manche", "Mean per round")} : {r.MeanPerRound * 100:+0.00;-0.00} %   {L("Ecart-type", "Std dev")} : {r.StdDevPerRound:F2}");
            ImGui.TextUnformatted($"{L("Mains gagnees", "Hands won")} {r.Wins:N0}  /  {L("perdues", "lost")} {r.Losses:N0}  /  {L("egalites", "pushes")} {r.Pushes:N0}");
            ImGui.TextUnformatted($"Blackjacks {r.PlayerBlackjacks:N0}   Bust {r.PlayerBusts:N0}   {L("Bust croupier", "Dealer bust")} {r.DealerBusts:N0}   {L("Blackjack croupier", "Dealer BJ")} {r.DealerBlackjacks:N0}");
            ImGui.TextUnformatted($"Doubles {r.Doubles:N0}   Splits {r.Splits:N0}");
            if (r.Rounds > 0 && r.StdDevPerRound > 0 && betV > 0)
            {
                var n = (double)bankV / betV;
                var ror = r.MeanPerRound > 0 ? Math.Exp(-2 * r.MeanPerRound * n / (r.StdDevPerRound * r.StdDevPerRound)) : 1.0;
                ImGui.TextColored(ror > 0.2 ? ColBad : ColWarn,
                    $"{L("Risque de ruine estime a long terme", "Estimated long-run risk of ruin")} : {Math.Min(ror, 1.0) * 100:F1} %  ({L("approximation", "approximation")})");
            }
        }
    }

    private void StartSim(long bet, long bank)
    {
        if (_devilCfg == null || _devilTable == null || bet <= 0 || bank <= 0) { _simError = L("Mise et banque doivent etre > 0.", "Bet and bank must be > 0."); return; }
        _simError = "";
        _simRunning = true;
        _simCts = new CancellationTokenSource();
        var ct = _simCts.Token;
        var rounds = _config.SimRounds;
        var stop = _config.SimStopOnRuin;
        _sim = new Simulator(_devilCfg, _devilTable, new Random());
        var sim = _sim;
        Task.Run(() =>
        {
            try { _simResult = sim.Run(rounds, bet, bank, stop, ct); }
            catch (Exception e) { Log.Error(e, "[BlackjackAdvisor] Simulation"); _simError = e.Message; }
            finally { _simRunning = false; }
        });
    }
}
