using Dalamud.Game.Chat;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Dalamud.Game.Text;
using Dalamud.Plugin.Services;

namespace BlackjackAdvisor;

// ===== Detection UNIVERSELLE (independante du format d'un croupier donne) =====
//
// Les regles par croupier (Seraphine, PNX, Phoenix, The Devil...) restent en place, mais ce
// module ne depend d'aucune formulation precise. Il s'appuie sur ce qui est vrai pour TOUS les
// croupiers :
//   1. Le croupier est un personnage qui envoie la quasi-totalite des lignes de jeu. On l'identifie
//      donc par son EXPEDITEUR dans le chat (celui qui parle de mises, de mains, de "hit/stand"),
//      sans connaitre son nom ni son style.
//   2. Quand le croupier te demande ta decision, la ligne contient les mots "hit" et "stand". C'est le
//      declencheur universel de "c'est a toi de jouer", quelle que soit la decoration autour.
//   3. Cette ligne (ou celles juste avant) contient ta main (cartes ♦J♠Q ou total) et la carte du
//      croupier. On les extrait par des motifs generiques (symboles de cartes, crochets, "Total:",
//      "vs", mot "dealer" ou nom du croupier).
//   4. A qui s'adresse la ligne : ton nom (ou "your") = toi ; le nom d'un autre joueur = pas toi.
//
// Ce module s'execute APRES les regles existantes et ne remplace leur resultat que si elles n'ont
// pas produit une main coherente avec la ligne de decision.
public sealed partial class Plugin
{
    private enum Addressee { Unknown, Me, Other }

    private readonly List<(string sender, int pts)> _senderRing = new();
    private string _dealerSender = "";
    private bool _charlieMode = false;
    private double _charlieMult = 2.5;
    private Addressee _uniAddressed = Addressee.Unknown;
    // ----- Suivi des gains par calcul (independant du texte de resultat du croupier) -----
    private int _uMyTotal, _uMyCards, _uDealerLines, _uDealerTotal;
    private bool _uDoubled, _uSettled, _uSplit, _uDealerBust;
    private static readonly Regex UTotalRx = new(@"Total:?\s*(?<v>\d{1,2})", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex UHandIsRx = new(@"hand\s+is\s+(?<v>\d{1,2})", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex UGotRx = new(@"Got\s+an?\s+(?<v>\d{1,2})", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex UDealerHandRx = new(@"Devil['\u2019]s\s+hand\s+is\s+(?<v>\d{1,2})", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private void UniResetRound()
    {
        _uMyTotal = 0; _uMyCards = 0; _uDealerLines = 0; _uDealerTotal = 0;
        _uDoubled = false; _uSettled = false; _uSplit = false; _uDealerBust = false; _uNatural = false; _uCharlie = false; _uDealerBJ = false; _uMe = false; _uHandsSeen.Clear(); _uHandDouble.Clear();
    }

    private void UniTrackMyChat(string text)
    {
        if (!_devilMode || _uniTurnOwner != Addressee.Me) return;
        if (text.Contains("double", StringComparison.OrdinalIgnoreCase)) _uDoubled = true;
        if (text.Contains("split", StringComparison.OrdinalIgnoreCase)) _uSplit = true;
    }

    private bool _uNatural, _uCharlie, _uDealerBJ, _uMe;
    private readonly HashSet<int> _uHandsSeen = new();
    private readonly HashSet<int> _uHandDouble = new();
    private static readonly Regex UHandIdxRx = new(@"\((?<n>\d+)(?:st|nd|rd|th)\s+hand\)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private Regex UWinRx = null!;
    private Regex ULoseRx = null!;
    private Regex UPushRx = null!;
    private static readonly Regex UDealerEndRx = new(@"Devil\s+(?:has\s+)?(?<k>finished|busted)\s+with.*?Total:?\s*(?<v>\d{1,2})", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private bool InNameList(string list)
    {
        var me = PlayerState.IsLoaded ? PlayerState.CharacterName : null;
        if (string.IsNullOrEmpty(me)) return false;
        var first = me.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
        return list.Split(',', StringSplitOptions.RemoveEmptyEntries)
                   .Any(n => n.Trim().Equals(first, StringComparison.OrdinalIgnoreCase) || n.Trim().Equals(me, StringComparison.OrdinalIgnoreCase));
    }

    // Les resultats sont lus sur les lignes du croupier : "Win: A, B - Lose: C" / "Push: ..." (prenoms),
    // "The Devil has Blackjack!" (pas de ligne de resultat), et mon bust ("<moi> busted with ...").
    private void UniDevilTrack(string text)
    {
        if (!_devilMode) return;

        // Fin de manche cote croupier -> statistiques anti-triche (bust ou non)
        var de = UDealerEndRx.Match(text);
        if (de.Success && !_devilOutcomeRecorded)
        {
            _devilOutcomeRecorded = true;
            var busted = de.Groups["k"].Value.Equals("busted", StringComparison.OrdinalIgnoreCase);
            RecordDealerRoundOutcome(busted, _currentRoundDealerUpCategory);
        }

        if (_uSettled) return;

        if (IsLocalPlayerSubstring(text))
        {
            _uMe = true;
            var hm = UHandIdxRx.Match(text);
            if (text.Contains("splits their hand", StringComparison.OrdinalIgnoreCase)) _uSplit = true;
            if (hm.Success)
            {
                _uSplit = true;
                var idx = int.Parse(hm.Groups["n"].Value);
                _uHandsSeen.Add(idx);
                if (text.Contains("Double Down", StringComparison.OrdinalIgnoreCase)) _uHandDouble.Add(idx);
            }
            else if (text.Contains("Double Down", StringComparison.OrdinalIgnoreCase)) _uDoubled = true;
            if (text.Contains("Blackjack", StringComparison.OrdinalIgnoreCase) && Regex.IsMatch(text, @"\bgot an?\s+Blackjack", RegexOptions.IgnoreCase)) _uNatural = true;
            if (Regex.IsMatch(text, @"5[- ]?Card\s+Charlie", RegexOptions.IgnoreCase) && text.Contains("win", StringComparison.OrdinalIgnoreCase)) _uCharlie = true;
            if (text.Contains("busted with", StringComparison.OrdinalIgnoreCase) && !_uSplit) { UniSettle("bust"); return; }
        }

        if (Regex.IsMatch(text, @"Devil\s+has\s+Blackjack", RegexOptions.IgnoreCase) && _uMe)
        {
            _uDealerBJ = true;
            UniSettle(_uNatural ? "push" : "loss");
            return;
        }

        if (_uSplit && _uMe && text.Contains("Sinners have busted", StringComparison.OrdinalIgnoreCase))
        {
            _uSettled = true;
            foreach (var i in _uHandsSeen.DefaultIfEmpty(1).ToList()) UniApplyHand("loss", i);
            return;
        }

        var w = UWinRx.Match(text); var l = ULoseRx.Match(text); var pu = UPushRx.Match(text);
        if (!w.Success && !l.Success && !pu.Success) return;
        if (_uSplit)
        {
            var any = false;
            foreach (var (rx, res) in new[] { (w, "win"), (l, "loss"), (pu, "push") })
            {
                if (!rx.Success) continue;
                foreach (var idx in MyHandsIn(rx.Groups["l"].Value)) { UniApplyHand(res, idx); any = true; }
            }
            if (any) _uSettled = true;
            return;
        }
        if (w.Success && InNameList(w.Groups["l"].Value)) UniSettle("win");
        else if (l.Success && InNameList(l.Groups["l"].Value)) UniSettle("loss");
        else if (pu.Success && InNameList(pu.Groups["l"].Value)) UniSettle("push");
    }

    // Entrees de liste "Arka (1st hand), Arka (2nd hand), Fynn" -> numeros de mes mains (0 si pas de numero).
    private List<int> MyHandsIn(string list)
    {
        var res = new List<int>();
        var me = PlayerState.IsLoaded ? PlayerState.CharacterName : null;
        if (string.IsNullOrEmpty(me)) return res;
        var first = me.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
        foreach (var raw in list.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var e = raw.Trim();
            var m = UHandIdxRx.Match(e);
            var name = UHandIdxRx.Replace(e, "").Trim();
            if (name.Equals(first, StringComparison.OrdinalIgnoreCase) || name.Equals(me, StringComparison.OrdinalIgnoreCase))
                res.Add(m.Success ? int.Parse(m.Groups["n"].Value) : 1);
        }
        return res;
    }

    private void UniApplyHand(string result, int idx)
    {
        var bet = _lastKnownBetGil;
        if (bet <= 0) { Log.Warning("[BlackjackAdvisor] (gil) Mise inconnue, main non comptee."); return; }
        var mult = _uHandDouble.Contains(idx) ? 2 : 1;
        var saved = _lastKnownBetGil;
        _lastKnownBetGil = bet * mult;
        try { HandleMyRoundResult(result, result == "win" ? (bet * mult).ToString() : null); }
        finally { _lastKnownBetGil = saved; }
        Log.Information($"[BlackjackAdvisor] (gil) Split, main {idx} : {result}, mise={bet}{(mult == 2 ? " x2" : "")}");
    }

    private void UniSettle(string result)
    {
        if (_uSettled) return;
        _uSettled = true;
        var bet = _lastKnownBetGil;
        if (bet <= 0) { Log.Warning("[BlackjackAdvisor] (gil) Mise inconnue, manche non comptee."); return; }

        var mult = _uDoubled ? 2 : 1;
        long profit = 0;
        string outcome = result;
        if (result == "win")
        {
            // 5-Card Charlie / Blackjack naturel : "paie 2,5x" = 2,5x la mise rendue, soit +1,5x de gain (hypothese).
            if (_uCharlie || _uNatural) { profit = (long)(bet * (_charlieMult - 1.0)); outcome = _uNatural && !_uCharlie ? "blackjack" : "win"; }
            else profit = bet * mult;
        }
        var saved = _lastKnownBetGil;
        _lastKnownBetGil = bet * mult;
        try { HandleMyRoundResult(outcome, outcome is "win" or "blackjack" ? profit.ToString() : null); }
        finally { _lastKnownBetGil = saved; }
        Log.Information($"[BlackjackAdvisor] (gil) Manche : {result}, mise={bet}{(_uDoubled ? " x2" : "")}{(_uCharlie ? " charlie" : "")}{(_uNatural ? " blackjack" : "")}{(_uDealerBJ ? " (croupier blackjack)" : "")}, gain={(result == "win" ? profit : result == "push" ? 0 : -bet * mult)}");
    }

    private Addressee _uniTurnOwner = Addressee.Unknown;
    private DateTime _uniTurnAt = DateTime.MinValue;
    private Regex UniTurnRegex = null!;
    private Regex UniPossHandRegex = null!;
    private string[] _uPromptWords = { "hit", "stand" };
    public readonly Dictionary<string, string> PatternErrors = new();

    // (Re)compile les motifs de detection a partir de la configuration. Une erreur de regex garde le motif par defaut.
    public void RebuildPatterns()
    {
        var pt = _config.Patterns ??= new ChatPatterns();
        PatternErrors.Clear();
        var def = new ChatPatterns();
        Regex Compile(string key, string pattern, string fallback)
        {
            try { return new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant); }
            catch (Exception e) { PatternErrors[key] = e.Message; return new Regex(fallback, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant); }
        }
        string Lbl(string v, string d) => Regex.Escape(string.IsNullOrWhiteSpace(v) ? d : v.Trim());
        const string list = @":\s*(?<l>[^\u2191\u2193\u2192<|]*)";
        UniTurnRegex = Compile("TurnPattern", pt.TurnPattern, def.TurnPattern);
        UniPossHandRegex = Compile("DealerHandPattern", pt.DealerHandPattern, def.DealerHandPattern);
        UWinRx = Compile("WinLabel", Lbl(pt.WinLabel, "Win") + list, "Win" + list);
        ULoseRx = Compile("LoseLabel", Lbl(pt.LoseLabel, "Lose") + list, "Lose" + list);
        UPushRx = Compile("PushLabel", Lbl(pt.PushLabel, "Push") + list, "Push" + list);
        var words = (pt.PromptWords ?? "").Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        _uPromptWords = words.Length > 0 ? words : new[] { "hit", "stand" };
    }
    private (int total, bool soft, string hand, int cards, DateTime at)? _uniPlayerCtx;
    private (int value, string card, DateTime at)? _uniDealerCtx;
    private static readonly TimeSpan UniCtxLifetime = TimeSpan.FromSeconds(120);

    private static readonly Regex UniHitRegex = new(@"\bhit\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex UniStandRegex = new(@"\bstand\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex UniBetsRegex = new(@"collecting bets|place your bets|bets? (are )?open|betting range", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex UniCharlieRegex = new(@"(5|five)[- ]?card\s+charlie", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex UniMultRegex = new(@"(?<m>\d+(?:\.\d+)?)\s*x\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex UniCardRegex = new(
        @"(?<s1>[♣♦♥♠])\s?(?<r1>10|[2-9JQKA])|(?<![A-Za-z0-9])(?<r2>10|[2-9JQKA])\s?(?<s2>[♣♦♥♠])",
        RegexOptions.Compiled);
    private static readonly Regex UniBracketRegex = new(@"\[\s*(?<v>\d{1,2})(?:\s*(?:or|\||/)\s*(?<v2>\d{1,2}))?\s*\]", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex UniTotalRegex = new(@"\b(?:total|score|value)\b\D{0,12}?(?<v>\d{1,2})(?:\s*(?:or|\||/)\s*(?<v2>\d{1,2}))?", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex UniHandNumRegex = new(@"\b(?:hand|have|got)\b[^\d\[♣♦♥♠]{0,20}(?<v>\d{1,2})(?:\s*or\s*(?<v2>\d{1,2}))?", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex UniVsRegex = new(@"\bvs\.?(?=\W|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex UniYourRegex = new(@"\b(your|you|you're|yours)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex UniNameRegex = new(@"\b[A-Z][A-Za-z'\u2019\-]{1,15}\s+[A-Z][A-Za-z'\u2019\-]{1,20}\b", RegexOptions.Compiled);

    private static readonly HashSet<string> UniNameStoplist = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "your", "you", "hit", "stand", "double", "down", "split", "surrender", "insurance", "total", "hand", "dealer",
        "blackjack", "charlie", "random", "collecting", "betting", "dealing", "would", "will", "is", "are", "got", "turn",
        "cards", "card", "devil", "rules", "natural", "soft", "hard", "bust", "push", "win", "lose", "loss", "good", "luck",
        "may", "no", "all", "players", "player", "welcome", "thanks", "thank", "place", "bets", "bet", "maybe", "their",
    };

    private static readonly string[] UniScoreKeywords = { "hand", "dealer", "blackjack", "cards", "dealing", "turn", "total", "hit", "stand", "bet", "gil" };

    private static string SenderKey(string raw)
    {
        var chars = raw.Where(c => !(c >= '\uE000' && c <= '\uF8FF')).ToArray();
        return new string(chars).Trim();
    }

    private bool IsPromptLine(string text) => _uPromptWords.All(w => Regex.IsMatch(text, @"\b" + Regex.Escape(w) + @"\b", RegexOptions.IgnoreCase));

    // ----- Point d'entree : remplace l'abonnement direct a l'ancienne methode -----
    private void OnChatMessage(IHandleableChatMessage chatMessage)
    {
        var sender = "";
        try { sender = SenderKey(chatMessage.Sender.TextValue ?? ""); } catch { /* expediteur indisponible : tolere */ }

        var raw = DecodePnxDigitIcons(chatMessage.Message.TextValue);
        RecordTranscript(sender, raw);

        try { UniversalObserve(sender, raw); }
        catch (Exception e) { Log.Error(e, "[BlackjackAdvisor] Universal observe"); }

        var before = (_lastPlayerHand, _lastPlayerTotal, _lastDealerValue, _lastAdvice, _isMyTurn);
        HandleChatLegacy(chatMessage);

        try { UniversalAfter(sender, raw, chatMessage.LogKind); }
        catch (Exception e) { Log.Error(e, "[BlackjackAdvisor] Universal after"); }
        _ = before;
    }

    // ----- 1) Apprentissage : qui est le croupier ? + contexte de la manche -----
    private void UniversalObserve(string sender, string raw)
    {
        if (sender.Length == 0) return;
        var me = PlayerState.IsLoaded ? PlayerState.CharacterName : null;
        if (!string.IsNullOrEmpty(me) && sender.Contains(me, StringComparison.OrdinalIgnoreCase)) { UniTrackMyChat(raw); return; }

        var text = StripDecorations(raw);
        var pts = 0;
        if (IsPromptLine(text)) pts += 2;
        if (UniBetsRegex.IsMatch(text)) pts += 3;
        if (UniScoreKeywords.Any(k => text.Contains(k, StringComparison.OrdinalIgnoreCase))) pts += 1;
        if (pts == 0) return;

        _senderRing.Add((sender, pts));
        if (_senderRing.Count > 80) _senderRing.RemoveRange(0, _senderRing.Count - 80);

        var top = _senderRing.GroupBy(x => x.sender).Select(g => (sender: g.Key, sum: g.Sum(x => x.pts))).OrderByDescending(x => x.sum).First();
        if (top.sum >= 3 && top.sender != _dealerSender)
        {
            _dealerSender = top.sender;
            _charlieMode = false;
            _uniPlayerCtx = null;
            _uniDealerCtx = null;
            Log.Information($"[BlackjackAdvisor] (universel) Croupier identifie par son expediteur : \"{_dealerSender}\"");
        }

        if (sender != _dealerSender) return;

        UniDevilTrack(text);

        // Regles annoncees (ex: "5-Card Charlie ... pay 2.5x").
        if (UniCharlieRegex.IsMatch(text))
        {
            _charlieMode = true;
            var m = UniMultRegex.Match(text);
            if (m.Success && double.TryParse(m.Groups["m"].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var mult) && mult >= 1.5 && mult <= 5)
                _charlieMult = mult;
        }

        if (UniBetsRegex.IsMatch(text) || text.Contains("Game Begins", StringComparison.OrdinalIgnoreCase))
        { _uniTurnOwner = Addressee.Unknown; _uniPlayerCtx = null; _uniDealerCtx = null; UniResetRound(); }
        var tm = UniTurnRegex.Match(text);
        if (tm.Success && !IsPromptLine(text))
        {
            var nm = tm.Groups["name"].Value.Replace("=", " ").Trim();
            _uniTurnOwner = IsLocalPlayerSubstring(nm) ? Addressee.Me : Addressee.Other;
            _uniTurnAt = DateTime.UtcNow;
        }

        // A qui s'adresse le croupier en ce moment ?
        var who = ClassifyAddressee(text);
        if (who != Addressee.Unknown) _uniAddressed = who;

        // Contexte : ta main / la carte du croupier annoncees sur une ligne precedente.
        if (who == Addressee.Me)
        {
            var ph = ParseHandPart(text, playerSide: true);
            if (ph.has) _uniPlayerCtx = (ph.total, ph.soft, ph.hand, ph.cards, DateTime.UtcNow);
        }
        if (DealerKeywordRegex.IsMatch(text) || (_dealerPersonaName != null && text.Contains(_dealerPersonaName, StringComparison.OrdinalIgnoreCase)))
        {
            var dh = ParseDealerPart(text);
            if (dh.has) _uniDealerCtx = (dh.value, dh.card, DateTime.UtcNow);
        }
    }

    // ----- 2) Apres les regles existantes : verifie / complete sur la ligne de decision -----
    private void UniversalAfter(string sender, string raw, XivChatType chatType)
    {
        if (sender.Length == 0 || sender != _dealerSender) return;
        var text = StripDecorations(raw);
        if (!IsPromptLine(text)) return;

        // Le croupier envoie "Your Hand..." a TOUS les joueurs : seul le bandeau "<nom>'s Turn" dit a qui c'est.
        var who = (_uniTurnOwner != Addressee.Unknown && DateTime.UtcNow - _uniTurnAt < UniCtxLifetime)
            ? _uniTurnOwner
            : ClassifyAddressee(text);
        if (who != Addressee.Me) return;

        var hp = ParseHandPart(text, playerSide: true);
        var dp = ParseDealerPart(text);

        var hasPlayer = hp.has;
        var total = hp.total; var soft = hp.soft; var hand = hp.hand; var cards = hp.cards;
        if (!hasPlayer && _uniPlayerCtx is { } pc && DateTime.UtcNow - pc.at < UniCtxLifetime)
        {
            hasPlayer = true; total = pc.total; soft = pc.soft; hand = pc.hand; cards = pc.cards;
        }

        var dealerValue = 0; var dealerCard = "-";
        if (dp.has) { dealerValue = dp.value; dealerCard = dp.card; }
        else if (_uniDealerCtx is { } dc && DateTime.UtcNow - dc.at < UniCtxLifetime) { dealerValue = dc.value; dealerCard = dc.card; }
        else if (_lastDealerValue > 0) { dealerValue = _lastDealerValue; dealerCard = _lastDealerCard; }

        if (!hasPlayer || dealerValue <= 0)
        {
            Log.Warning($"[BlackjackAdvisor] (universel) Ligne de decision detectee mais main/croupier introuvables (joueur={hasPlayer}, croupier={dealerValue}) : \"{text}\"");
            RecordUnrecognizedLine(text);
            return;
        }

        // Les regles existantes ont-elles deja produit exactement ca ? Alors rien a faire.
        if (_isMyTurn && _lastPlayerTotal == total && _lastDealerValue == dealerValue &&
            !string.IsNullOrEmpty(_lastAdvice) && _lastAdvice != T("advice_waiting_hand") && _lastAdvice != T("advice_waiting"))
            return;

        _isMyTurn = true;
        _lastTurnPlayer = PlayerState.CharacterName ?? _lastTurnPlayer;
        _lastActivityUtc = DateTime.UtcNow;
        var allowSurrender = text.Contains("surrender", StringComparison.OrdinalIgnoreCase);
        var allowInsurance = text.Contains("insurance", StringComparison.OrdinalIgnoreCase);

        if (cards >= 2 && hand.Length > 0)
            ApplyResult(hand, total, soft, true, dealerCard, dealerValue, "universel", allowSurrender, allowInsurance);
        else
            ApplyMyTurnNumericAdvice(total, soft, dealerValue, text, "universel", chatType, "Universel");
        Log.Information($"[BlackjackAdvisor] (universel) Decision appliquee depuis la ligne du croupier \"{_dealerSender}\".");
    }

    // ----- A qui s'adresse la ligne ? -----
    private Addressee ClassifyAddressee(string text)
    {
        if (IsLocalPlayerSubstring(text)) return Addressee.Me;
        if (OtherPlayerMentioned(text)) return Addressee.Other;
        if (UniYourRegex.IsMatch(text)) return Addressee.Me;
        return Addressee.Unknown;
    }

    private bool OtherPlayerMentioned(string text)
    {
        foreach (var n in _pendingRoundQueue.Concat(_activeRoundQueue))
            if (!string.IsNullOrWhiteSpace(n) && text.Contains(n, StringComparison.OrdinalIgnoreCase) && !IsLocalPlayerSubstring(n))
                return true;

        foreach (Match m in UniNameRegex.Matches(text))
        {
            var parts = m.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Any(p => UniNameStoplist.Contains(p))) continue;
            if (_dealerPersonaName != null && _dealerPersonaName.Contains(m.Value, StringComparison.OrdinalIgnoreCase)) continue;
            if (_dealerSender.Length > 0 && _dealerSender.Contains(m.Value, StringComparison.OrdinalIgnoreCase)) continue;
            return true;
        }
        return false;
    }

    // ----- Extraction de ta main (cartes ou nombres) -----
    private int UniSplitIndex(string text)
    {
        var idx = FindDealerSplitIndex(text);
        var vs = UniVsRegex.Match(text);
        if (vs.Success && (idx < 0 || vs.Index < idx)) idx = vs.Index;
        // "<Croupier>'s Hand: ..." (apres ta propre main, jamais en tete de ligne)
        var ph = UniPossHandRegex.Match(text);
        if (ph.Success && ph.Index > 8)
        {
            var start = ph.Index;
            while (start > 0 && (char.IsLetter(text[start - 1]) || text[start - 1] == ' ')) start--;
            if (idx < 0 || start < idx) idx = start;
        }
        return idx;
    }

    private static List<(int index, string token, string rank)> UniCards(string text)
    {
        var list = new List<(int, string, string)>();
        foreach (Match m in UniCardRegex.Matches(text))
        {
            var rank = m.Groups["r1"].Success ? m.Groups["r1"].Value : m.Groups["r2"].Value;
            list.Add((m.Index, m.Value, rank));
        }
        return list;
    }

    private (bool has, int total, bool soft, string hand, int cards) ParseHandPart(string text, bool playerSide)
    {
        var split = UniSplitIndex(text);
        var cards = UniCards(text);
        var mine = split >= 0 ? cards.Where(c => c.index < split).ToList() : cards;
        if (mine.Count >= 2)
        {
            var (total, soft) = ComputeHandValue(mine.Select(c => c.rank).ToList());
            return (true, total, soft, string.Concat(mine.Select(c => c.token)), mine.Count);
        }

        var left = split >= 0 ? text.Substring(0, split) : text;
        Match? m = null;
        foreach (var rx in new[] { UniBracketRegex, UniTotalRegex, UniHandNumRegex })
        {
            var cand = rx.Match(left);
            if (cand.Success) { m = cand; break; }
        }
        if (m == null && split >= 0)
        {
            // "<nombre> vs <carte>" : le nombre juste avant le marqueur
            var near = Regex.Match(left, @"(?<v>\d{1,2})\W*$");
            if (near.Success) m = near;
        }
        if (m == null) return (false, 0, false, "", 0);

        var v = int.Parse(m.Groups["v"].Value);
        var isSoft = m.Groups["v2"].Success;
        if (isSoft) v = Math.Max(v, int.Parse(m.Groups["v2"].Value));
        if (v < 4 || v > 21) return (false, 0, false, "", 0);
        return (true, v, isSoft, "", 0);
    }

    private (bool has, int value, string card) ParseDealerPart(string text)
    {
        var split = UniSplitIndex(text);
        if (split < 0)
            return (false, 0, "-");

        var right = text.Substring(split);
        var cards = UniCards(right);
        if (cards.Count >= 1)
        {
            var (value, _) = ComputeHandValue(new List<string> { cards[0].rank });
            return (true, value, cards[0].token);
        }

        var b = UniBracketRegex.Match(right);
        var n = b.Success ? b.Groups["v"] : Regex.Match(right, @"(?<![\d,.])(?<v>\d{1,2})(?![\d,.]|\s*(?:gil|x\b|%))").Groups["v"];
        if (!n.Success) return (false, 0, "-");
        var val = int.Parse(n.Value);
        if (val == 1) val = 11;
        if (val < 2 || val > 11) return (false, 0, "-");
        return (true, val, val == 11 ? "A" : val.ToString());
    }

    private void RecordTranscript(string sender, string text)
    {
        if (text.Length > 400) return;
        if (!TranscriptKeywords.Any(k => text.Contains(k, StringComparison.OrdinalIgnoreCase))) return;
        _transcript.Add($"[{DateTime.Now:HH:mm:ss}] <{(sender.Length == 0 ? "-" : sender)}> {text}");
        if (_transcript.Count > MaxTranscriptLines)
            _transcript.RemoveRange(0, _transcript.Count - MaxTranscriptLines);
    }
}
