using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using V4 = System.Numerics.Vector4;
using System;
using FFXIVClientStructs.FFXIV.Client.System.String;
using FFXIVClientStructs.FFXIV.Client.UI;

namespace BlackjackAdvisor;

// Envoie une ligne dans le chat du jeu comme si tu l'avais tapee (ex: "/p hit").
// Un seul envoi par clic de bouton, jamais automatique.
public sealed partial class Plugin
{
    private DateTime _lastSendUtc = DateTime.MinValue;
    private string _lastSentInfo = "";

    private unsafe bool SendChatLine(string line)
    {
        try
        {
            var ui = UIModule.Instance();
            if (ui == null) return false;
            var s = Utf8String.FromString(line);
            ui->ProcessChatBoxEntry(s);
            s->Dtor(true);
            return true;
        }
        catch (Exception e)
        {
            Log.Error(e, "[BlackjackAdvisor] Envoi chat");
            return false;
        }
    }

    private void SendAction(string word)
    {
        if ((DateTime.UtcNow - _lastSendUtc).TotalSeconds < 1.5) return; // anti double-clic
        var line = (_config.ChatPrefix ?? "") + word;
        if (SendChatLine(line))
        {
            _lastSendUtc = DateTime.UtcNow;
            _lastSentInfo = line;
            Log.Information($"[BlackjackAdvisor] Envoye dans le chat : \"{line}\"");
        }
        else _lastSentInfo = L("Envoi impossible (voir /xllog)", "Could not send (see /xllog)");
    }

    // Boutons d'action : un clic = une commande envoyee. Le conseil est mis en evidence.
    private void DrawActionButtons()
    {
        if (!_config.ShowActionButtons || !_isMyTurn) return;

        var adv = _lastAdvice ?? "";
        var rec = adv.Contains("Split", StringComparison.OrdinalIgnoreCase) ? "split"
                : adv.StartsWith("Double", StringComparison.OrdinalIgnoreCase) ? "double"
                : (adv.Contains("Tire", StringComparison.OrdinalIgnoreCase) || adv.StartsWith("Hit", StringComparison.OrdinalIgnoreCase)) ? "hit"
                : "stand";

        ImGui.Spacing();
        void Btn(string id, string label, string word)
        {
            var isRec = rec == id;
            using (ImRaii.PushColor(ImGuiCol.Button, new V4(0.15f, 0.55f, 0.25f, 1f), isRec))
            using (ImRaii.PushColor(ImGuiCol.ButtonHovered, new V4(0.2f, 0.7f, 0.3f, 1f), isRec))
            {
                if (ImGui.Button(label + "##act_" + id)) SendAction(word);
            }
            ImGui.SameLine();
        }
        Btn("hit", L("Tirer", "Hit"), _config.HitText);
        Btn("stand", L("Rester", "Stand"), _config.StandText);
        Btn("double", L("Doubler", "Double"), _config.DoubleText);
        if (_lastIsPair) Btn("split", "Split", _config.SplitText);
        ImGui.NewLine();
        if (_lastSentInfo.Length > 0) ImGui.TextColored(ColMuted, L("Envoye : ", "Sent: ") + _lastSentInfo);
    }
}
