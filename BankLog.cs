using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace BlackjackAdvisor;

// Journal des manches : annulation, validation manuelle, ajustements, sessions et export CSV.
public sealed partial class Plugin
{
    private readonly List<RoundLogEntry> _pendingRounds = new();
    private string _lastSessionCsv = "";

    // Une manche detectee : appliquee tout de suite (auto), mise en attente (confirm) ou ignoree (off).
    private void SubmitRound(string outcome, long delta)
    {
        var e = new RoundLogEntry { Time = DateTime.Now, Amount = delta, Kind = "hand", Outcome = outcome, Dealer = CurrentDealerKey };
        switch (_config.BankMode)
        {
            case "off": return;
            case "confirm":
                _pendingRounds.Add(e);
                Log.Information($"[BlackjackAdvisor] Manche en attente de validation : {outcome} {delta:N0}");
                return;
            default:
                CommitRound(e);
                return;
        }
    }

    private void CommitRound(RoundLogEntry e)
    {
        if (e.Kind == "hand")
        {
            _config.RoundsPlayed++;
            if (e.Outcome == "bust") { _config.BustCount++; _justBustedUtc = DateTime.UtcNow; }
            _config.NetGil += e.Amount;
        }
        _config.RoundLog.Add(e);
        if (_config.RoundLog.Count > 5000) _config.RoundLog.RemoveRange(0, _config.RoundLog.Count - 5000);
        SaveConfig(force: true);
    }

    private void RevertEntry(RoundLogEntry e)
    {
        if (e.Kind == "hand")
        {
            _config.RoundsPlayed = Math.Max(0, _config.RoundsPlayed - 1);
            if (e.Outcome == "bust") _config.BustCount = Math.Max(0, _config.BustCount - 1);
            _config.NetGil -= e.Amount;
        }
    }

    private void UndoLastRound()
    {
        if (_config.RoundLog.Count == 0) return;
        var e = _config.RoundLog[^1];
        _config.RoundLog.RemoveAt(_config.RoundLog.Count - 1);
        RevertEntry(e);
        SaveConfig(force: true);
    }

    private void DeleteLogEntry(int index)
    {
        if (index < 0 || index >= _config.RoundLog.Count) return;
        var e = _config.RoundLog[index];
        _config.RoundLog.RemoveAt(index);
        RevertEntry(e);
        SaveConfig(force: true);
    }

    private void AcceptPending(int i)
    {
        if (i < 0 || i >= _pendingRounds.Count) return;
        var e = _pendingRounds[i];
        _pendingRounds.RemoveAt(i);
        CommitRound(e);
    }

    private void AddManual(long signedAmount, bool adjustment)
    {
        if (signedAmount == 0) return;
        CommitRound(new RoundLogEntry
        {
            Time = DateTime.Now, Amount = signedAmount,
            Kind = adjustment ? "adjust" : "hand",
            Outcome = adjustment ? "adjust" : "manual",
            Dealer = CurrentDealerKey,
        });
    }

    // ----- Sessions -----
    private SessionRecord CurrentSessionStats()
    {
        var from = _config.SessionStart == DateTime.MinValue ? DateTime.Now : _config.SessionStart;
        var rec = new SessionRecord { Start = from, End = DateTime.Now };
        foreach (var e in _config.RoundLog.Where(x => x.Time >= from))
        {
            if (e.Kind == "adjust") { rec.Adjustments += e.Amount; continue; }
            rec.Rounds++;
            rec.Net += e.Amount;
            if (e.Amount > 0) { rec.Wins++; rec.BiggestWin = Math.Max(rec.BiggestWin, e.Amount); }
            else if (e.Amount < 0) { rec.Losses++; rec.BiggestLoss = Math.Max(rec.BiggestLoss, -e.Amount); }
        }
        return rec;
    }

    private void EndSession()
    {
        var rec = CurrentSessionStats();
        if (rec.Rounds > 0 || rec.Adjustments != 0) _config.Sessions.Add(rec);
        if (_config.Sessions.Count > 300) _config.Sessions.RemoveAt(0);
        _config.SessionStart = DateTime.Now;
        SaveConfig(force: true);
    }

    private void ExportSessionsCsv()
    {
        try
        {
            var all = _config.Sessions.Concat(new[] { CurrentSessionStats() }).ToList();
            var sb = new StringBuilder("Debut;Fin;Duree (h);Manches;Gagnees;Perdues;Net (gil);Ajustements (gil);Gil par heure;Plus gros gain;Plus grosse perte\n");
            foreach (var s in all)
            {
                var h = Math.Max((s.End - s.Start).TotalHours, 0.0);
                sb.Append($"{s.Start:yyyy-MM-dd HH:mm};{s.End:yyyy-MM-dd HH:mm};{h:F2};{s.Rounds};{s.Wins};{s.Losses};{s.Net};{s.Adjustments};{(h > 0 ? s.Net / h : 0):F0};{s.BiggestWin};{s.BiggestLoss}\n");
            }
            var path = Path.Combine(PluginInterface.GetPluginConfigDirectory(), $"sessions_{DateTime.Now:yyyyMMdd_HHmmss}.csv");
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
            _lastSessionCsv = path;
        }
        catch (Exception e) { Log.Error(e, "[BlackjackAdvisor] Export sessions"); _lastSessionCsv = "Erreur : " + e.Message; }
    }
}
