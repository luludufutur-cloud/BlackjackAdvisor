using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Dalamud.Game.Chat;
using Dalamud.Game.Command;
using Dalamud.Game.Text;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using V2 = System.Numerics.Vector2;
using V4 = System.Numerics.Vector4;

namespace BlackjackAdvisor;

public sealed partial class Plugin : IDalamudPlugin
{
    public string Name => "Blackjack Advisor";

    [PluginService] internal static IChatGui ChatGui { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;
    [PluginService] internal static IPlayerState PlayerState { get; private set; } = null!;
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;

    private Configuration _config = null!;
    private bool _configDirty = false;
    private DateTime _lastConfigSaveUtc = DateTime.MinValue;
    private static readonly TimeSpan ConfigSaveThrottle = TimeSpan.FromSeconds(3);

    private bool _overlayVisible = true;
    private string _lastPlayerHand = "-";
    private int _lastPlayerTotal = 0;
    private string _lastDealerCard = "-";
    private int _lastDealerValue = 0;
    private string _lastAdvice = "";
    private bool _lastIsSoft = false;
    private bool _lastIsPair = false;
    private string _lastParseMode = "-"; // "cartes" ou "numerique", pour info dans l'overlay

    private string _lastKnownBet = "-";
    private long _lastKnownBetGil = 0;
    private bool _expectingBets = false;

    private DateTime _justBustedUtc = DateTime.MinValue;
    private static readonly TimeSpan BustFlashDuration = TimeSpan.FromSeconds(8);

    private string? _lastExportPath = null;
    private string? _lastSessionExportPath = null;
    private int? _lastRecordedDealerValue = null;
    private string? _currentRoundDealerUpCategory = null;

    // Anti-doublon pour l'enregistrement anti-triche (carte visible du croupier). La detection de
    // banniere "phase de resolution" peut clignoter (vrai/faux) sur des lignes de chat proches
    // (ex: le tour d'un autre joueur mal classe comme resolution du croupier), ce qui reinitialise
    // _lastRecordedDealerValue et permettait de reenregistrer la meme manche plusieurs fois en
    // quelques secondes. Une vraie manche de blackjack ne peut pas se terminer et en recommencer
    // une nouvelle en moins de quelques secondes, donc on refuse tout nouvel enregistrement trop
    // rapproche du precedent, meme si la valeur de la carte a change.
    private DateTime _lastDealerRecordUtc = DateTime.MinValue;
    private static readonly TimeSpan MinDealerRecordInterval = TimeSpan.FromSeconds(10);

    // Anti-doublon pour les resultats de manche (gil) : le meme message "<nom>: X - Win/Loss/..."
    // peut arriver deux fois (canal duplique, echo du script du croupier, etc.). Sans ca, un
    // resultat compte deux fois et gonfle artificiellement le bilan net affiche.
    private string? _lastResultSignature = null;
    private DateTime _lastResultUtc = DateTime.MinValue;
    private static readonly TimeSpan ResultDedupWindow = TimeSpan.FromSeconds(5);

    private string _lastTurnPlayer = "-";
    private bool _isMyTurn = false;

    private DateTime _lastActivityUtc = DateTime.MinValue;
    private static readonly TimeSpan InactivityThreshold = TimeSpan.FromSeconds(90);

    // Cache pour EstimateOptimalOutcome : cet appel reconstruit tout un arbre de decision
    // hit/stand recursif (PlayerBestOutcome) avec une nouvelle table de memoisation a CHAQUE
    // appel. DrawOverlay() etant appele a chaque frame ImGui (potentiellement 60x/seconde) alors
    // que (total, soft, carte croupier) ne change en realite qu'a chaque nouveau message de chat
    // (quelques fois par manche), recalculer cet arbre a chaque frame etait un gaspillage pur.
    private (int total, bool isSoft, int dealerValue)? _optimalOutcomeCacheKey;
    private (double win, double push, double lose)? _optimalOutcomeCacheValue;

    private bool _inDealerResolution = false;
    private string? _dealerPersonaName = null;

    // Tampon (taille bornee) des dernieres lignes de chat liees au blackjack mais non
    // reconnues par aucun format supporte. Alimente aux memes endroits que les Log.Warning
    // "(diag)" existants. Sert la commande /bjdiag : plutot que de demander a l'utilisateur
    // de retrouver ces lignes lui-meme dans /xllog (ce qui defile trop vite pour etre lu), la
    // commande les copie directement dans le presse-papier, pretes a etre collees dans le chat.
    private readonly List<string> _unrecognizedLines = new();
    private const int MaxUnrecognizedLines = 25;

    private void RecordUnrecognizedLine(string text)
    {
        _unrecognizedLines.Add($"[{DateTime.Now:HH:mm:ss}] {text}");
        if (_unrecognizedLines.Count > MaxUnrecognizedLines)
            _unrecognizedLines.RemoveRange(0, _unrecognizedLines.Count - MaxUnrecognizedLines);
    }

    // Instantane des compteurs cumules (persistants entre sessions) pris au demarrage du
    // plug-in, pour pouvoir afficher/exporter des stats "cette session seulement" en plus des
    // stats "depuis toujours" deja affichees. Sans ca, impossible de savoir si une bonne ou
    // mauvaise serie vient de la session en cours ou traine depuis des semaines.
    private long _sessionStartNetGil = 0;
    private int _sessionStartRoundsPlayed = 0;
    private int _sessionStartBustCount = 0;
    private readonly DateTime _sessionStartUtc = DateTime.Now;

    // Cle utilisee dans Configuration.DealerStatsByName quand le nom du croupier n'a pas
    // encore pu etre determine (avant la premiere banniere de resolution vue).
    private const string UnknownDealerKey = "?";
    private string CurrentDealerKey => !string.IsNullOrWhiteSpace(_dealerPersonaName) ? _dealerPersonaName : (!string.IsNullOrWhiteSpace(_dealerSender) ? _dealerSender : UnknownDealerKey);

    // Normalise le nom du croupier pour que le meme croupier physique retombe toujours sur la
    // meme cle dans Configuration.DealerStatsByName, meme si le chat FFXIV decore parfois son nom
    // avec des glyphes d'icone (zone Unicode privee U+E000-U+F8FF, ex: "★  Dealer")
    // et d'autres fois non (juste "Dealer"). Sans ca, un seul croupier se retrouve fragmente sur
    // plusieurs cles differentes et ses stats/compteurs de manches sont eparpilles.
    private static string NormalizeDealerName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return name;

        var sb = new System.Text.StringBuilder(name.Length);
        foreach (var ch in name)
        {
            // Ignore les glyphes d'icone de la zone Unicode privee (icones FFXIV) et les etoiles
            // decoratives ; ce ne sont jamais des caracteres significatifs du nom du croupier.
            if (ch >= '' && ch <= '') continue;
            if (ch == '★' || ch == '☆') continue;
            sb.Append(ch);
        }

        // Reduit les espaces multiples restants (les icones retirees laissent souvent des trous)
        // et retire les espaces en debut/fin.
        var collapsed = Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
        return string.IsNullOrWhiteSpace(collapsed) ? name.Trim() : collapsed;
    }

    // Certains croupiers tiers (ex: l'addon "PNX") affichent les totaux de main sous forme
    // d'icones de chiffres FFXIV (zone Unicode privee 0xE060 a 0xE069 = '0' a '9') au lieu de
    // chiffres ASCII normaux, typiquement dans des crochets comme "[⟨icone⟩]". On les decode en
    // chiffres ASCII des la reception du message pour que toutes les regex numeriques existantes
    // fonctionnent normalement dessus, sans avoir a les dupliquer pour ce format.
    private static string DecodePnxDigitIcons(string text)
    {
        var hasIcon = false;
        foreach (var ch in text)
        {
            if (ch >= '' && ch <= '') { hasIcon = true; break; }
        }
        if (!hasIcon)
            return text;

        var sb = new System.Text.StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (ch >= '' && ch <= '')
                sb.Append((char)('0' + (ch - '')));
            else
                sb.Append(ch);
        }
        return sb.ToString();
    }

    private readonly List<string> _pendingRoundQueue = new();
    private List<string> _activeRoundQueue = new();
    private int _activeQueueIndex = 0;

    // ===== Regles GENERIQUES, independantes de la formulation exacte d'un dealer donne =====
    private static readonly Regex CardRegex = new(@"[♣♦♥♠](10|[2-9JQKA])", RegexOptions.Compiled);
    private static readonly Regex DealerKeywordRegex = new(@"dealer", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HandNumberRegex = new(
        @"hand[^\d\[]{0,20}\[?(?<![♣♦♥♠])(?<val>\d{1,2})(?:\s*or\s*(?<val2>\d{1,2}))?\]?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] TurnOrDealMarkers = { "'s turn", "\u2019s turn", "'s cards", "\u2019s cards" };

    private static readonly Regex DealingForRegex = new(
        @"Dealing\s+Cards\s+for\s+(?<name>[A-Za-zÀ-ÿ'\-]+(?:\s+[A-Za-zÀ-ÿ'\-]+)*)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RecapNameHandRegex = new(
        @"^(?<name>[A-Za-zÀ-ÿ'\-]+(?:\s+[A-Za-zÀ-ÿ'\-]+)*)'s hand is (?<val>\d{1,2})(?:\s*or\s*(?<val2>\d{1,2}))?\.",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex GenericBannerRegex = new(
        @"={2,}.*?(?<name>[A-Za-zÀ-ÿ][\wÀ-ÿ'\-]*(?:\s+[A-Za-zÀ-ÿ][\wÀ-ÿ'\-]*)*)['\u2019]s\b.*?={2,}",
        RegexOptions.Compiled);

    // Noms capturés en ".+?" (non-greedy, tout caractère) plutôt qu'une classe de caractères
    // stricte : tolère les emoji/tags de monde colles au nom (ex: "Arka Traalh🐉Raiden").
    private static readonly Regex BetLineRegex = new(
        @"^(?<name>.+?):\s*(?<amount>[\d,\.]+\s*[kKmM]?)\s*gil",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BetAmountOnlyRegex = new(
        @"^(?<name>.+?):\s*(?<amount>[\d,\.]+)\s*$",
        RegexOptions.Compiled);

    // Resultat de manche : "<nom>: <total> - Win/Bust/Loss/Push/Blackjack" + montant optionnel.
    private static readonly Regex ResultLineRegex = new(
        @"^(?<name>.+?):\s*\d{1,2}\s*-\s*(?<outcome>Win|Bust|Loss|Push|Blackjack)(?:\s*\(\s*(?:won\s*)?(?<amount>[\d,\.]+)\s*(?:gil)?\s*\))?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // ===== Regles specifiques au croupier tiers "PNX" (Reis Silverquill vu en jeu) =====
    // Grammaire de messages completement differente de celle geree ci-dessus (pas de bannieres
    // "=== X's turn ===", pas de "<nom>: total - Win"). Les totaux de main y sont donnes en
    // icones-chiffres (decodees par DecodePnxDigitIcons avant d'atteindre ces regex).

    // "Here are your start cards <Nom>! " : annonce le debut de manche pour ce joueur.
    private static readonly Regex PnxStartCardsRegex = new(
        @"start cards (?<name>[A-Za-zÀ-ÿ'\-]+(?:\s+[A-Za-zÀ-ÿ'\-]+)*)!",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // "<Nom> [<total>] vs <carte_visible_du_croupier> ...it/tand/ouble...?" ou variante generique
    // "Score [<total>] vs <carte> ..." (utilisee pour les prompts suivants du meme joueur, ex.
    // apres un hit). Le "|" separe deux totaux possibles pour une main "soft" (As haut/bas), a
    // l'image de "9 or 19" chez d'autres croupiers.
    private static readonly Regex PnxTurnPromptRegex = new(
        @"^(?<name>.+?)\s*\[(?<val>\d{1,2})(?:\s*\|\s*(?<val2>\d{1,2}))?\]\s*vs\s*(?<dealer>\d{1,2})\b",
        RegexOptions.Compiled);

    // "| <Nom> [<total>] won <montant> Gil!" / "| <Nom> [<total>] draws!" / perte (phrasing exact
    // non confirme par un log reel a ce jour, a affiner si un faux negatif est signale).
    private static readonly Regex PnxResultLineRegex = new(
        @"^\|\s*(?<name>.+?)\s*\[[^\]]*\]\s*(?:won\s*(?<amount>[\d,\.]+)\s*Gil!|(?<draw>draws)!|(?<loss>lost|loses|busts?)\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // ===== Regles specifiques au croupier tiers "Phoenix Blackjack" =====
    // "───[Dealing <Nom>'s Hand]───" (decore de caracteres de dessin de boite) : annonce le debut
    // du tour de ce joueur precis. Equivalent du A0 "Dealing Cards for <nom>" pour ce croupier.
    private static readonly Regex DealingHandRegex = new(
        @"Dealing\s+(?<name>[A-Za-zÀ-ÿ'\-]+(?:\s+[A-Za-zÀ-ÿ'\-]+)*)['’]s\s+Hand\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // "Your Hand: [<total>] vs. [<carte_croupier>] Dealer. Would you like to Hit, Stand or Double
    // Down?" : la seule ligne de ce croupier qui donne a la fois le total du joueur ET la carte
    // visible du croupier. Sans regex dediee, la carte du croupier n'etait jamais extraite pour ce
    // format : l'extraction numerique generique (bloc C) ne capture que ce qui suit immediatement
    // le mot-cle "hand", donc uniquement le total du joueur ("Hand: [14]") — le "[5]" du croupier,
    // trop loin de ce mot-cle, restait ignore et le croupier affichait 0.
    private static readonly Regex PhoenixHandVsDealerRegex = new(
        @"Your\s+Hand:\s*\[(?<val>\d{1,2})(?:\s*or\s*(?<val2>\d{1,2}))?\]\s*vs\.?\s*\[(?<dealer>\d{1,2})\]\s*Dealer",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // "You currently have a bank balance of 7,250,000 gil." (tell recu suite a une commande) :
    // bien plus fiable que notre estimation deduite des lignes de resultat.
    private static readonly Regex BankBalanceRegex = new(
        @"bank balance of\s*(?<amount>[\d,\.]+)\s*gil",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // ===== Croupier tiers "The Devil" (Dissendra Blackthorn, Zodiark) =====
    // Format vu en jeu : bannieres decorees de dagues "†", joueurs appeles "Sinner <Nom>", cartes
    // tirees par des jets "Random! (1-13)", recap "† Sinner <Nom>'s hand is 20. †" (sans cartes), et
    // la ligne de decision du joueur : "Your <icone>is: ♦J♠Q - Total: 20. The Devil's Hand: ♠6 - 6.
    // Would you like to hit, stand or double down?" (traitee par l'extraction generique par cartes).
    // Regles annoncees par le croupier : reste sur 17 dur/mou, double autorise, 3 splits au total,
    // pas d'abandon, 5-Card Charlie = victoire immediate payee x2.5.
    private static readonly Regex DevilDealingRegex = new(
        @"Dealing\s+the\s+(?<name>.+?)['\u2019]s\s+Cards",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex DevilDrawsRegex = new(@"The Devil Draws", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex DevilHandRegex = new(
        @"^The Devil['\u2019]s hand is (?<val>\d{1,2})\.", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex DevilPlayerRecapRegex = new(
        @"^(?<name>.+?)['\u2019]s hand is (?<val>\d{1,2})\.", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex DevilGotRegex = new(
        @"^(?<name>.+?)\s+got an?\s+(?<val>\d{1,2})!", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SinnerWordRegex = new(@"\bSinners?\s+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex MultiSpaceRegex = new(@"\s{2,}", RegexOptions.Compiled);
    private static readonly char[] DaggerChars = { '\u2020', '\u2021', '\u271D', '\u271E', '\u271F' };

    private bool _devilMode = false;            // dernier format vu = "The Devil" (active la regle du 5-Card Charlie)
    private bool _devilRoundOpen = false;       // "Collecting bets" vu : la prochaine main du croupier est sa carte visible
    private bool _devilOutcomeRecorded = false;

    // Retire les decorations propres a certains croupiers (dagues "†", mot "Sinner") pour que les
    // regles generiques (bannieres, recaps) s'appliquent sans changement. Ne touche que les lignes
    // contenant une dague, donc sans effet sur les autres croupiers.
    private static string StripDecorations(string text)
    {
        if (text.IndexOfAny(DaggerChars) < 0)
            return text;
        foreach (var d in DaggerChars) text = text.Replace(d, ' ');
        text = SinnerWordRegex.Replace(text, "");
        return MultiSpaceRegex.Replace(text, " ").Trim();
    }

    // Journal des dernieres lignes liees au blackjack (toutes, reconnues ou non), exporte par
    // "/bjdiag all" pour pouvoir analyser une partie entiere d'un nouveau croupier.
    private readonly List<string> _transcript = new();
    private const int MaxTranscriptLines = 400;
    private static readonly string[] TranscriptKeywords =
    {
        "hand", "dealer", "devil", "blackjack", "gil", "bet", "random!", "total", "dealing", "turn", "cards",
        "hit", "stand", "double", "split", "won", "lost", "bust", "push", "charlie", "insurance", "surrender",
        "rules", "soft", "win", "loss", "draw", "====", "\u2020", "\u2500",
    };

    private static readonly Regex NamedHandRegex = new(
        @"(?<word>[A-Za-zÀ-ÿ]+)['\u2019]s\s+Hand\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] DiagnosticKeywords = { "hand", "dealer", "blackjack", "hit or stand", "gamba" };
    private static readonly string[] BetDiagnosticKeywords = { "gil", "bet", "wager" };

    // Lignes narratives frequentes autour des mises, reconnues pour ne pas polluer le diag.
    private static readonly string[] BetNoiseMarkers = { "collecting bets", "betting range", "bets pushed", "have their bets" };

    // Lignes purement narratives/decoratives observees chez certains croupiers (ex: "Phoenix
    // Blackjack") qui n'apportent aucune information exploitable (regles de table rappelees en
    // debut de session, banniere de titre, message de remerciement, blague/RP). Reconnues pour ne
    // pas polluer le diag avec des avertissements sur des lignes qui ne seront jamais "supportees"
    // car elles ne contiennent rien a extraire.
    private static readonly string[] BlackjackFlavorNoiseMarkers =
    {
        "stands on hard", "5-card charlie", "double downs are allowed", "total of", "no surrenders", "pact with the devil", "devil grant", "enough to beat", "gamble your soul",
        "phoenix blackjack", "dealer stands on", "natural blackjack", "dealer on [", "dealer on:",
        "dealer busted with", "having me as your dealer", "luck at first hand"
    };

    public Plugin()
    {
        _config = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        _overlayVisible = _config.OverlayVisible;
        if (string.IsNullOrEmpty(_config.Language)) _config.Language = "fr";
        MigrateLegacyDealerStats();
        MergeDealerStatsByNormalizedName();

        _sessionStartNetGil = _config.NetGil;
        RebuildPatterns();
        if (_config.SessionStart == DateTime.MinValue) _config.SessionStart = DateTime.Now;
        EnsureDevilTable();
        _sessionStartRoundsPlayed = _config.RoundsPlayed;
        _sessionStartBustCount = _config.BustCount;

        ChatGui.ChatMessage += OnChatMessage;
        PluginInterface.UiBuilder.Draw += DrawOverlay;
        PluginInterface.UiBuilder.Draw += DrawToolsWindow;
        PluginInterface.UiBuilder.OpenMainUi += ShowOverlay;
        PluginInterface.UiBuilder.OpenConfigUi += ShowTools;
        CommandManager.AddHandler("/bj", new CommandInfo(OnCommand)
        {
            HelpMessage = "Affiche/masque l'overlay Blackjack Advisor. | Show/hide the Blackjack Advisor overlay."
        });
        CommandManager.AddHandler("/bjtools", new CommandInfo((_, _) => _toolsVisible = !_toolsVisible)
        {
            HelpMessage = "Ouvre les outils : banque, sessions, detection du chat, simulation. | Opens the tools window."
        });
        CommandManager.AddHandler("/bjdiag", new CommandInfo(OnDiagCommand)
        {
            HelpMessage = "Copie les dernieres lignes de chat non reconnues (\"/bjdiag all\" = toute la partie) dans le presse-papier. | Copies the last unrecognized chat lines (\"/bjdiag all\" = the whole game) to the clipboard."
        });
    }

    public void Dispose()
    {
        ChatGui.ChatMessage -= OnChatMessage;
        PluginInterface.UiBuilder.Draw -= DrawOverlay;
        PluginInterface.UiBuilder.Draw -= DrawToolsWindow;
        _simCts?.Cancel();
        CommandManager.RemoveHandler("/bjtools");
        PluginInterface.UiBuilder.OpenMainUi -= ShowOverlay;
        PluginInterface.UiBuilder.OpenConfigUi -= ShowTools;
        CommandManager.RemoveHandler("/bj");
        CommandManager.RemoveHandler("/bjdiag");
        SaveConfig(force: true);
    }

    // Appele quand le joueur clique sur "Ouvrir"/l'icone d'engrenage du plug-in dans /xlplugins.
    // Ce plug-in n'a qu'une seule fenetre (l'overlay), donc les deux boutons font la meme chose :
    // s'assurer qu'elle est visible.
    private void ShowTools() { _toolsVisible = true; }

    private void ShowOverlay()
    {
        _overlayVisible = true;
        _config.OverlayVisible = true;
        SaveConfig(force: true);
    }

    private void OnCommand(string command, string args)
    {
        _overlayVisible = !_overlayVisible;
        _config.OverlayVisible = _overlayVisible;
        SaveConfig(force: true);
    }

    // Diagnostic pour signaler un croupier/format non supporte sans avoir a fouiller /xllog
    // soi-meme (le log defile trop vite pour etre lu en jeu). Copie les dernieres lignes non
    // reconnues dans le presse-papier ET les ecrit dans un fichier (secours si le presse-papier
    // n'est pas accessible depuis ce contexte), puis previent dans le chat.
    private void OnDiagCommand(string command, string args)
    {
        var all = args.Trim().Equals("all", StringComparison.OrdinalIgnoreCase) || args.Trim().Equals("tout", StringComparison.OrdinalIgnoreCase);
        var lines = all ? _transcript : _unrecognizedLines;
        if (lines.Count == 0)
        {
            ChatGui.Print(all
                ? "[BlackjackAdvisor] Aucune ligne de blackjack enregistree depuis le demarrage du plug-in."
                : "[BlackjackAdvisor] Aucune ligne non reconnue depuis le demarrage du plug-in. (\"/bjdiag all\" = toutes les lignes de la partie.)");
            return;
        }

        var dump = string.Join("\n", lines);
        try
        {
            ImGui.SetClipboardText(dump);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "[BlackjackAdvisor] Echec de la copie dans le presse-papier.");
        }

        try
        {
            var dir = PluginInterface.GetPluginConfigDirectory();
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, $"blackjack_{(all ? "partie" : "diag")}_{DateTime.Now:yyyyMMdd_HHmmss}.txt");
            File.WriteAllText(path, dump);
            ChatGui.Print($"[BlackjackAdvisor] {lines.Count} ligne(s) copiee(s) dans le presse-papier (et sauvegardees dans {path}).");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "[BlackjackAdvisor] Echec de l'ecriture du fichier de diagnostic.");
            ChatGui.Print($"[BlackjackAdvisor] {lines.Count} ligne(s) copiee(s) dans le presse-papier.");
        }
    }

    private void SaveConfig(bool force = false)
    {
        if (!force)
        {
            _configDirty = true;
            if (DateTime.UtcNow - _lastConfigSaveUtc < ConfigSaveThrottle)
                return;
        }

        try
        {
            PluginInterface.SavePluginConfig(_config);
            _lastConfigSaveUtc = DateTime.UtcNow;
            _configDirty = false;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "[BlackjackAdvisor] Echec de la sauvegarde de la configuration.");
        }
    }

    // Migre l'historique anti-triche global (v1, tous croupiers melanges) vers un bucket
    // "(avant mise a jour)" dans DealerStatsByName, une seule fois, au premier chargement
    // apres la mise a jour vers la v2. Les nouvelles donnees seront ensuite enregistrees
    // par croupier via CurrentDealerKey. On ne perd pas l'historique existant, mais on ne
    // pretend pas non plus qu'il concerne un croupier en particulier.
    private void MigrateLegacyDealerStats()
    {
        var hasLegacyData = _config.DealerUpHistory.Count > 0
            || _config.DealerRoundCount.Count > 0
            || _config.DealerBustCount.Count > 0;

        if (!hasLegacyData)
        {
            // Ne JAMAIS retrograder une version deja plus recente (ex: 3, apres la migration
            // v2->v3 de normalisation des noms) : sans ce garde-fou, cette methode remettait
            // Version a 2 a CHAQUE lancement du plugin (meme pour un utilisateur deja a jour),
            // ce qui forcait MergeDealerStatsByNormalizedName a reparcourir inutilement tout
            // DealerStatsByName a chaque demarrage (aucun impact visible pour l'utilisateur,
            // juste du travail gaspille).
            if (_config.Version < 2)
                _config.Version = 2;
            return;
        }

        const string legacyKey = "? (avant mise a jour v1.1)";
        var stats = GetOrCreateDealerStats(legacyKey);
        stats.DealerUpHistory.AddRange(_config.DealerUpHistory);
        foreach (var kv in _config.DealerRoundCount)
            stats.DealerRoundCount[kv.Key] = stats.DealerRoundCount.GetValueOrDefault(kv.Key) + kv.Value;
        foreach (var kv in _config.DealerBustCount)
            stats.DealerBustCount[kv.Key] = stats.DealerBustCount.GetValueOrDefault(kv.Key) + kv.Value;

        _config.DealerUpHistory.Clear();
        _config.DealerRoundCount.Clear();
        _config.DealerBustCount.Clear();
        _config.Version = 2;
        SaveConfig(force: true);

        Log.Information($"[BlackjackAdvisor] Migration anti-triche v1 -> v2 : {stats.DealerUpHistory.Count} manches deplacees vers \"{legacyKey}\" (l'historique par croupier repart de zero pour chaque croupier distinct desormais).");
    }

    // Migration v2 -> v3 : avant cette version, le nom du croupier n'etait pas normalise, donc un
    // meme croupier physique pouvait finir enregistre sous plusieurs cles differentes selon que le
    // chat decorait son nom avec des glyphes d'icone ou non (ex: "Dealer" et "★  Dealer"). On
    // fusionne ici toutes les cles existantes qui, une fois normalisees, tombent sur le meme nom.
    private void MergeDealerStatsByNormalizedName()
    {
        if (_config.Version >= 3)
            return;

        var mergedAny = false;
        foreach (var oldKey in _config.DealerStatsByName.Keys.ToList())
        {
            if (oldKey == UnknownDealerKey)
                continue;

            var normalizedKey = NormalizeDealerName(oldKey);
            if (normalizedKey == oldKey)
                continue;

            var oldStats = _config.DealerStatsByName[oldKey];
            var targetStats = GetOrCreateDealerStats(normalizedKey);
            targetStats.DealerUpHistory.AddRange(oldStats.DealerUpHistory);
            foreach (var kv in oldStats.DealerRoundCount)
                targetStats.DealerRoundCount[kv.Key] = targetStats.DealerRoundCount.GetValueOrDefault(kv.Key) + kv.Value;
            foreach (var kv in oldStats.DealerBustCount)
                targetStats.DealerBustCount[kv.Key] = targetStats.DealerBustCount.GetValueOrDefault(kv.Key) + kv.Value;

            _config.DealerStatsByName.Remove(oldKey);
            mergedAny = true;
            Log.Information($"[BlackjackAdvisor] Migration anti-triche v2 -> v3 : fusion de \"{oldKey}\" dans \"{normalizedKey}\".");
        }

        _config.Version = 3;
        if (mergedAny)
            SaveConfig(force: true);
    }

    private DealerStats GetOrCreateDealerStats(string dealerKey)
    {
        if (!_config.DealerStatsByName.TryGetValue(dealerKey, out var stats))
        {
            stats = new DealerStats();
            _config.DealerStatsByName[dealerKey] = stats;
        }
        return stats;
    }

    // ===== Localisation =====
    private bool IsFr => _config.Language == "fr";

    private static readonly Dictionary<string, (string fr, string en)> Strings = new()
    {
        ["no_game"] = ("Aucune partie de blackjack detectee en ce moment.", "No blackjack game detected right now."),
        ["no_game_detail"] = ("Le plug-in n'a recu aucun message reconnu depuis plus d'1 min 30. Verifie que le canal du dealer est bien actif, ou regarde /xllog pour les diagnostics.",
                               "The plug-in hasn't received any recognized message for over 1m30. Check that the dealer's channel is active, or check /xllog for diagnostics."),
        ["bust_alert"] = ("\U0001F4A5 TU AS BUST ! (mise perdue : {0} gil) \U0001F4A5", "\U0001F4A5 YOU BUSTED! (lost bet: {0} gil) \U0001F4A5"),
        ["your_turn"] = ("\u2605 C'EST TON TOUR ({0}) \u2605", "\u2605 IT'S YOUR TURN ({0}) \u2605"),
        ["current_turn"] = ("Tour actuel : {0}", "Current turn: {0}"),
        ["your_hand"] = ("Ta main : {0}", "Your hand: {0}"),
        ["total_label"] = ("Total : {0} ({1}{2})", "Total: {0} ({1}{2})"),
        ["soft"] = ("soft", "soft"),
        ["hard"] = ("hard", "hard"),
        ["pair_suffix"] = (", paire", ", pair"),
        ["dealer_label"] = ("Croupier : {0} ({1})", "Dealer: {0} ({1})"),
        ["numeric_warning"] = ("(cartes non detaillees : paire inconnue, conseil approximatif)", "(cards not detailed: pair unknown, approximate advice)"),
        ["last_bet"] = ("Derniere mise detectee : {0} gil", "Last detected bet: {0} gil"),
        ["bank_balance"] = ("Solde bancaire connu : {0} gil", "Known bank balance: {0} gil"),
        ["net_balance"] = ("Bilan net estime (cumul entre sessions) : {0}{1} gil", "Estimated net balance (cumulative across sessions): {0}{1} gil"),
        ["rounds_played"] = ("Manches jouees : {0}  |  Bust : {1}", "Rounds played: {0}  |  Busts: {1}"),
        ["session_stats"] = ("Cette session : {0}{1} gil  |  {2} manche(s)  |  {3} bust", "This session: {0}{1} gil  |  {2} round(s)  |  {3} busts"),
        ["export_session_button"] = ("Exporter le resume de session (texte)", "Export session summary (text)"),
        ["last_session_export"] = ("Dernier resume exporte : {0}", "Last summary exported: {0}"),
        ["net_disclaimer"] = ("(estimation basee sur les mises/resultats detectes ; le solde bancaire ci-dessus, si connu, est plus fiable)",
                               "(estimate based on detected bets/results; the bank balance above, if known, is more reliable)"),
        ["stand_now"] = ("Si tu restes : {0:F0}% victoire / {1:F0}% egalite / {2:F0}% defaite", "If you stand: {0:F0}% win / {1:F0}% push / {2:F0}% loss"),
        ["optimal"] = ("Avec strategie optimale : {0:F0}% victoire / {1:F0}% egalite / {2:F0}% defaite", "With optimal strategy: {0:F0}% win / {1:F0}% push / {2:F0}% loss"),
        ["optimal_note"] = ("(hit/stand seulement, ne modelise pas double/split ; deck infini)", "(hit/stand only, doesn't model double/split; infinite deck)"),
        ["advice_label"] = ("Conseil :", "Advice:"),
        ["advice_waiting"] = ("En attente d'une main...", "Waiting for a hand..."),
        ["advice_waiting_hand"] = ("En attente de ta main...", "Waiting for your hand..."),
        ["anti_cheat_header"] = ("Analyse anti-triche (beta) — croupier : {0}", "Anti-cheat analysis (beta) — dealer: {0}"),
        ["rounds_recorded"] = ("Manches enregistrees avec ce croupier (cumul entre sessions) : {0}", "Rounds recorded with this dealer (cumulative across sessions): {0}"),
        ["chi_square"] = ("Score chi-carre : {0:F2}", "Chi-square score: {0:F2}"),
        ["anti_cheat_note"] = ("Base sur la distribution des cartes visibles du croupier. Indice statistique, pas une preuve formelle.",
                                "Based on the distribution of the dealer's visible cards. Statistical clue, not formal proof."),
        ["not_enough_data"] = ("Pas assez de donnees ({0}/{1} manches minimum).", "Not enough data ({0}/{1} rounds minimum)."),
        ["verdict_bad"] = ("Distribution ANORMALE (p < 1%). Envisage serieusement de partir.", "Distribution ABNORMAL (p < 1%). Seriously consider leaving."),
        ["verdict_suspect"] = ("Distribution suspecte (p < 5%). Reste vigilant.", "Distribution suspicious (p < 5%). Stay alert."),
        ["verdict_ok"] = ("Distribution normale, rien de suspect pour l'instant.", "Normal distribution, nothing suspicious so far."),
        ["bust_rate_header"] = ("Taux de bust reel vs theorique (par carte visible) :", "Real vs theoretical bust rate (by visible card):"),
        ["export_button"] = ("Exporter l'historique (CSV)", "Export history (CSV)"),
        ["last_export"] = ("Dernier export : {0}", "Last export: {0}"),
        ["reset_history"] = ("Reinitialiser l'historique de ce croupier", "Reset this dealer's history"),
        ["reset_gil"] = ("Reinitialiser le suivi gil", "Reset gil tracking"),
        ["lang_button"] = ("English", "Francais"),
        ["dealer_resolution"] = ("Croupier (resolution)", "Dealer (resolving)"),
        ["waiting_ellipsis"] = ("(en attente...)", "(waiting...)"),
        ["hand_advance_known"] = ("(cartes non detaillees, connue en avance)", "(cards not detailed, known in advance)"),
        ["hand_no_cards"] = ("(cartes non detaillees)", "(cards not detailed)"),
        ["unknown_name"] = ("(nom inconnu)", "(unknown name)"),
        ["other_player"] = ("(autre joueur)", "(other player)"),
        ["charlie_hit"] = ("Tire. (5 cartes sans bust = victoire x{0})", "Hit. (5 cards without busting = win x{0})"),
        ["insurance_note"] = ("N'accepte pas l'assurance (mauvais pari, avantage maison ~7%). ", "Don't take insurance (bad bet, ~7% house edge). "),
    };

    private string T(string key, params object[] args)
    {
        if (!Strings.TryGetValue(key, out var pair))
            return key;
        var template = IsFr ? pair.fr : pair.en;
        return args.Length > 0 ? string.Format(template, args) : template;
    }

    // Depuis Dalamud v15, l'evenement ChatMessage passe un seul objet IHandleableChatMessage
    // (au lieu des 5 parametres separes des versions precedentes).
    private void HandleChatLegacy(IHandleableChatMessage chatMessage)
    {
        var rawText = DecodePnxDigitIcons(chatMessage.Message.TextValue);
        var text = StripDecorations(rawText);
        var chatType = chatMessage.LogKind;

        var looksLikeBlackjack = DiagnosticKeywords.Any(k => text.Contains(k, StringComparison.OrdinalIgnoreCase));

        // A-4) "You hand over X gil." (remise physique de la mise, formulation avec "hand" au sens
        // de "remettre" et non "main de cartes") : sans cette sortie anticipee, le mot "hand" suivi
        // du premier chiffre du montant (ex: "hand over 1,000,000" -> "1") declenchait a tort
        // l'extraction numerique generique (bloc C) avec un faux total de main "1". Sans impact
        // observe jusqu'ici (toujours ignore car _isMyTurn=false au moment ou ce message apparait),
        // mais un vrai faux positif si jamais ce message survient pendant le tour du joueur local.
        if (text.Contains("you hand over", StringComparison.OrdinalIgnoreCase) && text.Contains("gil", StringComparison.OrdinalIgnoreCase))
        {
            _lastActivityUtc = DateTime.UtcNow;
            Log.Information($"[BlackjackAdvisor] [{chatType}] Remise de mise (ignoree, sans impact) : \"{text}\"");
            return;
        }

        // A-3) Solde bancaire connu (tell) : bien plus fiable que notre estimation.
        var balanceMatch = BankBalanceRegex.Match(text);
        if (balanceMatch.Success)
        {
            _config.LastKnownBankBalance = ParseGilAmount(balanceMatch.Groups["amount"].Value);
            SaveConfig(force: true);
            _lastActivityUtc = DateTime.UtcNow;
            Log.Information($"[BlackjackAdvisor] [{chatType}] Solde bancaire connu : {_config.LastKnownBankBalance} gil");
            return;
        }

        // A-3b) Croupier "The Devil" (voir les regex DevilXxx) : reconnu des qu'il apparait dans la ligne.
        if (text.Contains("The Devil", StringComparison.OrdinalIgnoreCase))
        {
            _devilMode = true;
            _dealerPersonaName = "The Devil";
        }
        if (text.Contains("collecting bets", StringComparison.OrdinalIgnoreCase))
        {
            // Nouvelle manche : la prochaine main annoncee du croupier est sa carte visible.
            _devilRoundOpen = true;
            _devilOutcomeRecorded = false;
            _lastRecordedDealerValue = null;
        }

        if (_devilMode)
        {
            var devilDealing = DevilDealingRegex.Match(text);
            if (devilDealing.Success)
            {
                BeginNewPlayerTurn(devilDealing.Groups["name"].Value.Trim(), chatType, "(Devil) ");
                return;
            }

            if (DevilDrawsRegex.IsMatch(text))
            {
                _lastActivityUtc = DateTime.UtcNow;
                Log.Information($"[BlackjackAdvisor] [{chatType}] (Devil) Le croupier tire.");
                return;
            }

            var devilHand = DevilHandRegex.Match(text);
            if (devilHand.Success)
            {
                _lastActivityUtc = DateTime.UtcNow;
                var dv = int.Parse(devilHand.Groups["val"].Value);
                if (dv == 1) dv = 11;
                _lastDealerValue = dv;
                _lastDealerCard = dv == 11 ? "A" : dv.ToString();
                if (_devilRoundOpen)
                {
                    _devilRoundOpen = false;
                    RecordDealerForAntiCheat(dv);
                }
                else if (dv >= 17 && !_devilOutcomeRecorded)
                {
                    _devilOutcomeRecorded = true;
                    RecordDealerRoundOutcome(dv > 21, _currentRoundDealerUpCategory);
                }
                Log.Information($"[BlackjackAdvisor] [{chatType}] (Devil) Main du croupier : {dv}");
                return;
            }

            // Recaps "<Nom>'s hand is N." et "<Nom> Got a N!" d'un joueur : le total exact (dur/mou) et
            // les cartes arrivent sur la ligne de decision du joueur, on ignore donc ces recaps pour ne
            // jamais les prendre pour la main du joueur local.
            if (DevilPlayerRecapRegex.IsMatch(text) || DevilGotRegex.IsMatch(text))
            {
                _lastActivityUtc = DateTime.UtcNow;
                Log.Information($"[BlackjackAdvisor] [{chatType}] (Devil) Recap de main ignore (sans cartes) : \"{text}\"");
                return;
            }
        }

        // A-2) Resultat de manche : "<nom>: <total> - Win/Bust/Loss/Push/Blackjack (montant)".
        var resultMatch = ResultLineRegex.Match(text);
        if (resultMatch.Success)
        {
            var resultName = resultMatch.Groups["name"].Value.Trim();
            var outcome = resultMatch.Groups["outcome"].Value;
            _lastActivityUtc = DateTime.UtcNow;

            if (IsLocalPlayerSubstring(resultName))
            {
                var amountRaw = resultMatch.Groups["amount"].Success ? resultMatch.Groups["amount"].Value : null;

                // Anti-doublon : si on a deja vu exactement ce meme resultat (nom+outcome+montant)
                // il y a moins de ResultDedupWindow, on l'ignore (echo/duplication du message).
                var signature = $"{resultName}|{outcome}|{amountRaw}";
                var now = DateTime.UtcNow;
                if (signature == _lastResultSignature && now - _lastResultUtc < ResultDedupWindow)
                {
                    Log.Information($"[BlackjackAdvisor] Resultat de manche ignore (doublon detecte) : {signature}");
                }
                else
                {
                    _lastResultSignature = signature;
                    _lastResultUtc = now;
                    HandleMyRoundResult(outcome, amountRaw);
                }
            }

            Log.Information($"[BlackjackAdvisor] [{chatType}] Resultat de manche : {resultName} -> {outcome}");
            return;
        }

        // A-2b) Resultat de manche format PNX : "| <nom> [<total>] won <montant> Gil!" / "draws!" / perte.
        var pnxResultMatch = PnxResultLineRegex.Match(text);
        if (pnxResultMatch.Success)
        {
            var pnxResultName = pnxResultMatch.Groups["name"].Value.Trim();
            _lastActivityUtc = DateTime.UtcNow;

            string pnxOutcome;
            if (pnxResultMatch.Groups["amount"].Success) pnxOutcome = "Win";
            else if (pnxResultMatch.Groups["draw"].Success) pnxOutcome = "Push";
            else pnxOutcome = "Loss";

            if (IsLocalPlayerSubstring(pnxResultName))
            {
                var pnxAmountRaw = pnxResultMatch.Groups["amount"].Success ? pnxResultMatch.Groups["amount"].Value : null;

                var pnxSignature = $"{pnxResultName}|{pnxOutcome}|{pnxAmountRaw}";
                var pnxNow = DateTime.UtcNow;
                if (pnxSignature == _lastResultSignature && pnxNow - _lastResultUtc < ResultDedupWindow)
                {
                    Log.Information($"[BlackjackAdvisor] (PNX) Resultat de manche ignore (doublon detecte) : {pnxSignature}");
                }
                else
                {
                    _lastResultSignature = pnxSignature;
                    _lastResultUtc = pnxNow;
                    HandleMyRoundResult(pnxOutcome, pnxAmountRaw);
                }
            }

            Log.Information($"[BlackjackAdvisor] [{chatType}] (PNX) Resultat de manche : {pnxResultName} -> {pnxOutcome}");
            return;
        }

        // A-1) Banniere "Players placed following bets:" : active la capture des mises qui suivent.
        if (text.Contains("placed following bets", StringComparison.OrdinalIgnoreCase))
        {
            _expectingBets = true;
            _lastActivityUtc = DateTime.UtcNow;
            return;
        }

        if (_expectingBets)
        {
            var betAmountMatch = BetAmountOnlyRegex.Match(text);
            if (betAmountMatch.Success)
            {
                var betName = betAmountMatch.Groups["name"].Value.Trim();
                if (IsLocalPlayerSubstring(betName))
                {
                    _lastKnownBetGil = ParseGilAmount(betAmountMatch.Groups["amount"].Value);
                    _lastKnownBet = _lastKnownBetGil.ToString("N0");
                    Log.Information($"[BlackjackAdvisor] [{chatType}] Mise detectee : {_lastKnownBetGil} gil");
                }
                _lastActivityUtc = DateTime.UtcNow;
                return;
            }
            _expectingBets = false;
        }

        var betMatch = BetLineRegex.Match(text);
        if (betMatch.Success)
        {
            var betName = betMatch.Groups["name"].Value.Trim();
            if (IsLocalPlayerSubstring(betName))
            {
                _lastKnownBetGil = ParseGilAmount(betMatch.Groups["amount"].Value);
                _lastKnownBet = _lastKnownBetGil.ToString("N0");
                _lastActivityUtc = DateTime.UtcNow;
                Log.Information($"[BlackjackAdvisor] [{chatType}] Mise detectee : {_lastKnownBetGil} gil");
            }
            return;
        }

        // A0) Variante "Dealing Cards for <nom>".
        var dealingForMatch = DealingForRegex.Match(text);
        if (dealingForMatch.Success)
        {
            BeginNewPlayerTurn(dealingForMatch.Groups["name"].Value.Trim(), chatType, "");
            return;
        }

        // A0b) Variante PNX : "Here are your start cards <nom>! ".
        var pnxStartMatch = PnxStartCardsRegex.Match(text);
        if (pnxStartMatch.Success)
        {
            BeginNewPlayerTurn(pnxStartMatch.Groups["name"].Value.Trim(), chatType, "(PNX) ");
            return;
        }

        // A0c) Variante Phoenix Blackjack : "───[Dealing <nom>'s Hand]───". Detection explicite du
        // changement de tour pour ce format (auparavant non reconnue, le plugin "devinait" bien par
        // chance via un etat laisse par le message precedent, mais sans garantie de fiabilite).
        var dealingHandMatch = DealingHandRegex.Match(text);
        if (dealingHandMatch.Success)
        {
            BeginNewPlayerTurn(dealingHandMatch.Groups["name"].Value.Trim(), chatType, "(Phoenix) ");
            return;
        }

        // A1) Recapitulatif "<nom>'s hand is <n>." sans cartes.
        var recapMatch = RecapNameHandRegex.Match(text);
        if (recapMatch.Success)
        {
            var name = recapMatch.Groups["name"].Value.Trim();
            var isSoftRecap = recapMatch.Groups["val2"].Success;
            var recapVal = isSoftRecap ? int.Parse(recapMatch.Groups["val2"].Value) : int.Parse(recapMatch.Groups["val"].Value);

            if (_dealerPersonaName != null && name.Equals(_dealerPersonaName, StringComparison.OrdinalIgnoreCase))
            {
                _lastDealerCard = recapVal == 11 ? "A" : recapVal.ToString();
                _lastDealerValue = recapVal;
                RecordDealerForAntiCheat(recapVal);
                Log.Information($"[BlackjackAdvisor] [{chatType}] Carte croupier connue en avance (recap) : {recapVal}");
            }
            else if (IsLocalPlayerSubstring(name))
            {
                _lastPlayerHand = T("hand_advance_known");
                _lastPlayerTotal = recapVal;
                _lastIsSoft = isSoftRecap;
                _lastIsPair = false;
                _lastParseMode = "numerique";
                Log.Information($"[BlackjackAdvisor] [{chatType}] Ta main connue en avance (recap) : {recapVal}{(isSoftRecap ? " (soft)" : "")}");
            }
            else
            {
                _pendingRoundQueue.Add(name);
            }

            _lastActivityUtc = DateTime.UtcNow;

            if (_lastPlayerTotal > 0 && _lastDealerValue > 0)
            {
                var allowSurrender = text.Contains("surrender", StringComparison.OrdinalIgnoreCase);
                var allowInsurance = text.Contains("insurance", StringComparison.OrdinalIgnoreCase);
                _lastAdvice = ComposeAdvice(_lastPlayerTotal, _lastDealerValue, _lastIsSoft, false, null, allowSurrender, allowInsurance);
            }
        }

        // A2) Marqueur large de tour/donne.
        var markerIndex = FindTurnOrDealMarkerIndex(text);
        string? cleanedBannerName = null;
        if (markerIndex >= 0)
        {
            cleanedBannerName = CleanPlayerName(text.Substring(0, markerIndex));
        }
        else
        {
            var genericBanner = GenericBannerRegex.Match(text);
            if (genericBanner.Success)
                cleanedBannerName = genericBanner.Groups["name"].Value.Trim();
        }

        if (cleanedBannerName != null)
        {
            _lastActivityUtc = DateTime.UtcNow;

            var matchesKnownPlayer = _pendingRoundQueue.Any(n => n.Equals(cleanedBannerName, StringComparison.OrdinalIgnoreCase))
                                      || _activeRoundQueue.Any(n => n.Equals(cleanedBannerName, StringComparison.OrdinalIgnoreCase));

            var isDealerResolutionBanner = text.Contains("dealer's turn", StringComparison.OrdinalIgnoreCase) ||
                                            text.Contains("dealer\u2019s turn", StringComparison.OrdinalIgnoreCase) ||
                                            (!matchesKnownPlayer && _pendingRoundQueue.Count > 0 && !IsLocalPlayerSubstring(cleanedBannerName));

            if (isDealerResolutionBanner)
            {
                _inDealerResolution = true;
                _isMyTurn = false;
                _lastTurnPlayer = T("dealer_resolution");
                _dealerPersonaName = NormalizeDealerName(cleanedBannerName);

                if (_pendingRoundQueue.Count > 0)
                {
                    _activeRoundQueue = new List<string>(_pendingRoundQueue);
                    _activeQueueIndex = 0;
                    _pendingRoundQueue.Clear();
                }

                Log.Information($"[BlackjackAdvisor] [{chatType}] Phase de resolution/reveal du croupier detectee (persona = \"{_dealerPersonaName}\").");
            }
            else
            {
                if (_inDealerResolution)
                {
                    _lastRecordedDealerValue = null;
                    _inDealerResolution = false;
                }

                var isMine = IsLocalPlayerSubstring(text);
                _isMyTurn = isMine;
                _lastTurnPlayer = isMine ? (PlayerState.CharacterName ?? cleanedBannerName) : cleanedBannerName;
                if (isMine)
                {
                    _lastPlayerHand = T("waiting_ellipsis");
                    _lastPlayerTotal = 0;
                    _lastDealerValue = 0;
                    _lastDealerCard = "-";
                    _lastAdvice = T("advice_waiting_hand");
                }
                Log.Information($"[BlackjackAdvisor] [{chatType}] Tour/donne detecte : {_lastTurnPlayer} (moi = {isMine})");
            }

            // Sans ce retour, le message continuait a etre teste par les blocs suivants (A2b, B, C)
            // qui ne matchaient jamais pour une banniere de tour/resolution deja traitee ici, et
            // finissait quand meme logue comme "non reconnu" (WRN) en D : un meme message produisait
            // alors DEUX lignes de log contradictoires (une INFO confirmant la detection, une WRN
            // pretendant l'inverse), ce qui a induit l'utilisateur en erreur en pensant que le plugin
            // ne reconnaissait pas ces lignes alors qu'il les traitait deja correctement.
            return;
        }

        // A2b) Prompt de tour format PNX : "<Nom> [<total>] vs <carte_croupier> ...?" (ou "Score
        // [...]" pour un prompt suivant du meme joueur, ex. apres un hit). Cette seule ligne donne
        // a la fois le changement de tour ET les valeurs necessaires au conseil, contrairement aux
        // autres croupiers geres plus haut qui les separent sur plusieurs messages.
        var pnxTurnMatch = PnxTurnPromptRegex.Match(text);
        if (pnxTurnMatch.Success)
        {
            _lastActivityUtc = DateTime.UtcNow;
            var pnxName = pnxTurnMatch.Groups["name"].Value.Trim();
            var isScoreAlias = pnxName.Equals("Score", StringComparison.OrdinalIgnoreCase);

            if (!isScoreAlias)
            {
                var isMinePnx = IsLocalPlayerSubstring(pnxName);
                _isMyTurn = isMinePnx;
                _lastTurnPlayer = isMinePnx ? (PlayerState.CharacterName ?? pnxName) : pnxName;
            }

            var dealerValuePnx = int.Parse(pnxTurnMatch.Groups["dealer"].Value);
            RecordDealerForAntiCheat(dealerValuePnx);

            var isSoftPnx = pnxTurnMatch.Groups["val2"].Success;
            var totalPnx = isSoftPnx ? int.Parse(pnxTurnMatch.Groups["val2"].Value) : int.Parse(pnxTurnMatch.Groups["val"].Value);
            ApplyMyTurnNumericAdvice(totalPnx, isSoftPnx, dealerValuePnx, text, "pnx", chatType, "PNX");
            return;
        }

        // A2c) Format "Phoenix Blackjack" : "Your Hand: [<total>] vs. [<carte_croupier>] Dealer. ...".
        // Complete le suivi de tour deja etabli ailleurs (bannieres "X's Turn"/"Dealing X's Hand") en
        // fournissant la carte visible du croupier, qu'aucune autre ligne de ce format n'associe au
        // mot-cle "hand" attendu par l'extraction numerique generique (bloc C).
        var phoenixHandMatch = PhoenixHandVsDealerRegex.Match(text);
        if (phoenixHandMatch.Success)
        {
            _lastActivityUtc = DateTime.UtcNow;
            var dealerValPhoenix = int.Parse(phoenixHandMatch.Groups["dealer"].Value);
            RecordDealerForAntiCheat(dealerValPhoenix);

            var isSoftPhoenix = phoenixHandMatch.Groups["val2"].Success;
            var totalPhoenix = isSoftPhoenix ? int.Parse(phoenixHandMatch.Groups["val2"].Value) : int.Parse(phoenixHandMatch.Groups["val"].Value);
            ApplyMyTurnNumericAdvice(totalPhoenix, isSoftPhoenix, dealerValPhoenix, text, "phoenix", chatType, "Phoenix");
            return;
        }

        // B) Extraction generique via les symboles de carte.
        var cardResult = TryExtractFromCards(text);
        if (cardResult.ok)
        {
            _lastActivityUtc = DateTime.UtcNow;
            if (cardResult.hasPlayer)
            {
                ResolveOwnershipForAnonymousHand(text, cardResult.hand);

                // Filet de securite : ton nom explicite dans CE message force la reconnaissance.
                if (IsLocalPlayerSubstring(text))
                {
                    _isMyTurn = true;
                    _lastTurnPlayer = PlayerState.CharacterName ?? _lastTurnPlayer;
                }

                if (_isMyTurn)
                {
                    var allowSurrender = text.Contains("surrender", StringComparison.OrdinalIgnoreCase);
                    var allowInsurance = text.Contains("insurance", StringComparison.OrdinalIgnoreCase);
                    ApplyResult(cardResult.hand, cardResult.total, cardResult.isSoft,
                        cardResult.hasDealer, cardResult.dealerCard, cardResult.dealerValue, "cartes",
                        allowSurrender, allowInsurance);
                }
                else
                {
                    Log.Information($"[BlackjackAdvisor] (diag) Main ignoree (total={cardResult.total}, _isMyTurn=false, tour connu=\"{_lastTurnPlayer}\") : \"{text}\"");
                }
            }
            else if (cardResult.hasDealer)
            {
                _lastDealerCard = cardResult.dealerValue == 11 ? "A" : cardResult.dealerValue.ToString();
                _lastDealerValue = cardResult.dealerValue;

                var isTerminal = text.Contains("bust", StringComparison.OrdinalIgnoreCase) ||
                                  text.Contains("finished", StringComparison.OrdinalIgnoreCase);

                if (isTerminal)
                {
                    RecordDealerRoundOutcome(cardResult.dealerValue > 21, _currentRoundDealerUpCategory);
                }
                else
                {
                    RecordDealerForAntiCheat(cardResult.dealerValue);
                }

                Log.Information($"[BlackjackAdvisor] [{chatType}] Carte(s)/resultat croupier : {cardResult.dealerCard} = {cardResult.dealerValue} (terminal={isTerminal})");
            }
            return;
        }

        // C) Extraction generique via les nombres pres du mot "hand".
        var numResult = TryExtractFromNumbers(text);
        if (numResult.ok)
        {
            _lastActivityUtc = DateTime.UtcNow;

            if (numResult.hasPlayer)
            {
                var namedPlayer = _activeRoundQueue.FirstOrDefault(n => text.Contains(n, StringComparison.OrdinalIgnoreCase));
                if (namedPlayer != null)
                {
                    _lastTurnPlayer = namedPlayer;
                    _isMyTurn = IsLocalPlayerSubstring(namedPlayer);
                    var pos = _activeRoundQueue.IndexOf(namedPlayer);
                    if (pos >= _activeQueueIndex)
                        _activeQueueIndex = pos + 1;
                }

                if (IsLocalPlayerSubstring(text))
                {
                    _isMyTurn = true;
                    _lastTurnPlayer = PlayerState.CharacterName ?? _lastTurnPlayer;
                }
            }

            if (numResult.hasDealer)
            {
                RecordDealerForAntiCheat(numResult.dealerValue);
            }

            if (numResult.hasPlayer && _isMyTurn)
            {
                var allowSurrender = text.Contains("surrender", StringComparison.OrdinalIgnoreCase);
                var allowInsurance = text.Contains("insurance", StringComparison.OrdinalIgnoreCase);
                var dealerValue = numResult.hasDealer ? numResult.dealerValue : _lastDealerValue;

                _lastPlayerHand = T("hand_no_cards");
                _lastPlayerTotal = numResult.playerTotal;
                if (numResult.hasDealer)
                {
                    _lastDealerCard = dealerValue == 11 ? "A" : dealerValue.ToString();
                    _lastDealerValue = dealerValue;
                }
                _lastIsSoft = numResult.playerIsSoft;
                _lastIsPair = false;
                _lastParseMode = "numerique";
                _lastAdvice = ComposeAdvice(numResult.playerTotal, dealerValue, numResult.playerIsSoft, false, null, allowSurrender, allowInsurance);

                Log.Information($"[BlackjackAdvisor] [{chatType}] (numerique) Total={numResult.playerTotal}{(numResult.playerIsSoft ? " (soft)" : "")} vs Croupier={dealerValue} -> {_lastAdvice}");
            }
            else if (numResult.hasPlayer && !_isMyTurn)
            {
                Log.Information($"[BlackjackAdvisor] (diag) [{chatType}] Total numerique detecte ({numResult.playerTotal}) mais ignore car _isMyTurn=false, tour connu=\"{_lastTurnPlayer}\" : \"{text}\"");
            }
            else if (numResult.hasDealer && !numResult.hasPlayer)
            {
                _lastDealerCard = numResult.dealerValue == 11 ? "A" : numResult.dealerValue.ToString();
                _lastDealerValue = numResult.dealerValue;
                Log.Information($"[BlackjackAdvisor] [{chatType}] Carte croupier isolee (numerique) : {numResult.dealerValue}");
            }
            return;
        }

        // D) Rien n'a matche.
        if (looksLikeBlackjack && BlackjackFlavorNoiseMarkers.Any(k => text.Contains(k, StringComparison.OrdinalIgnoreCase)))
        {
            // Narration/decoration connue et sans impact (regles de table, banniere de titre,
            // remerciements...) : pas la peine de logger un avertissement pour ca.
            Log.Information($"[BlackjackAdvisor] [{chatType}] Narration/decoration connue (ignoree, sans impact) : \"{text}\"");
        }
        else if (looksLikeBlackjack)
        {
            Log.Warning($"[BlackjackAdvisor] (diag) Message lie au blackjack non reconnu sur le canal [{chatType}] : \"{text}\"");
            RecordUnrecognizedLine(text);
        }
        else if (BetNoiseMarkers.Any(k => text.Contains(k, StringComparison.OrdinalIgnoreCase)))
        {
            // Narration connue et sans impact (ex: "Collecting bets!", "All players ... bets pushed!") :
            // pas la peine de logger un avertissement pour ca.
            Log.Information($"[BlackjackAdvisor] [{chatType}] Narration liee aux mises (ignoree, sans impact) : \"{text}\"");
        }
        else if (BetDiagnosticKeywords.Any(k => text.Contains(k, StringComparison.OrdinalIgnoreCase)))
        {
            Log.Warning($"[BlackjackAdvisor] (diag mise) Ligne liee a une mise non reconnue sur le canal [{chatType}] : \"{text}\"");
            RecordUnrecognizedLine(text);
        }
    }

    private static long ParseGilAmount(string raw)
    {
        raw = raw.Trim();
        var multiplier = 1L;
        if (raw.Length > 0 && (raw[^1] == 'k' || raw[^1] == 'K')) { multiplier = 1_000; raw = raw[..^1]; }
        else if (raw.Length > 0 && (raw[^1] == 'm' || raw[^1] == 'M')) { multiplier = 1_000_000; raw = raw[..^1]; }

        // Si un suffixe k/m est present, "raw" peut contenir un point decimal (ex: "1.5m")
        // qui n'est PAS un separateur de milliers mais une vraie decimale : il faut le
        // traiter comme tel (1.5 * 1_000_000), pas jeter le point et lire "15".
        if (multiplier > 1 && raw.Contains('.'))
        {
            var cleanedDecimal = new string(raw.Where(c => char.IsDigit(c) || c == '.').ToArray());
            return double.TryParse(cleanedDecimal, System.Globalization.CultureInfo.InvariantCulture, out var dval)
                ? (long)Math.Round(dval * multiplier)
                : 0;
        }

        // Sinon (pas de suffixe, ou suffixe sans decimale) : "," et "." sont des separateurs
        // de milliers, on les retire simplement.
        var digitsOnly = new string(raw.Where(char.IsDigit).ToArray());
        return long.TryParse(digitsOnly, out var val) ? val * multiplier : 0;
    }

    // Point d'entree unique des resultats de manche (toutes les regles de croupier y passent).
    private void HandleMyRoundResult(string outcome, string? amountRaw)
    {
        var o = outcome.ToLowerInvariant();
        long delta = o switch
        {
            "bust" or "loss" => -_lastKnownBetGil,
            "win" or "blackjack" => amountRaw != null ? ParseGilAmount(amountRaw) : _lastKnownBetGil,
            _ => 0,
        };
        SubmitRound(o, delta);
    }

    private string ComposeAdvice(int total, int dealerValue, bool isSoft, bool isPair, string? pairRank, bool allowSurrender, bool allowInsurance)
    {
        var (kind, param) = BasicStrategy.GetAdviceKind(total, dealerValue, isSoft, isPair, pairRank, allowSurrender);
        var advice = TranslateAdvice(kind, param);
        if (allowInsurance)
            advice = T("insurance_note") + advice;
        return advice;
    }

    private string TranslateAdvice(AdviceKind kind, string? param) => kind switch
    {
        AdviceKind.Hit => IsFr ? "Tire." : "Hit.",
        AdviceKind.Stand => IsFr ? "Reste." : "Stand.",
        AdviceKind.Stand21OrMore => IsFr ? "21 ou plus : Reste." : "21 or more: Stand.",
        AdviceKind.DoubleElseHit => IsFr ? "Double si possible, sinon Tire." : "Double if possible, otherwise Hit.",
        AdviceKind.DoubleElseStand => IsFr ? "Double si possible, sinon Reste." : "Double if possible, otherwise Stand.",
        AdviceKind.SplitRank => IsFr ? $"Split (les {param})." : $"Split ({param}s).",
        AdviceKind.SurrenderElseHit => IsFr ? "Abandonne (surrender) si possible, sinon Tire." : "Surrender if possible, otherwise Hit.",
        _ => "?"
    };

    private static int FindTurnOrDealMarkerIndex(string text)
    {
        int bestIndex = -1;
        foreach (var marker in TurnOrDealMarkers)
        {
            var idx = text.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0 && (bestIndex == -1 || idx < bestIndex))
                bestIndex = idx;
        }
        return bestIndex;
    }

    // Facteur commun aux annonces de debut de tour/donne pour UN joueur precis, quel que soit le
    // format du croupier ("Dealing Cards for X", "Here are your start cards X!", "Dealing X's
    // Hand"...) : ajoute le joueur a la file d'attente du round, met a jour le tour courant et,
    // si c'est le joueur local, reinitialise l'affichage en attente de sa prochaine main. Evite de
    // dupliquer ce bloc identique dans chacun des blocs de reconnaissance par format.
    private void BeginNewPlayerTurn(string name, XivChatType chatType, string logPrefix)
    {
        // Garde-fou defensif : _pendingRoundQueue n'est videe que lorsqu'une banniere de
        // resolution du croupier est detectee (cf. bloc A2). Pour un format de croupier futur qui
        // n'annoncerait jamais explicitement son tour de resolution de cette maniere, la file
        // grossirait sans jamais etre videe au fil d'une longue session de jeu. Une table de
        // blackjack n'a jamais des dizaines de joueurs simultanes, donc une file trop longue ne
        // peut etre que le symptome de ce cas — on la retaille pour ne garder que les entrees
        // recentes plutot que de laisser une liste grossir indefiniment.
        const int maxPendingQueueSize = 30;
        if (_pendingRoundQueue.Count >= maxPendingQueueSize)
            _pendingRoundQueue.RemoveRange(0, _pendingRoundQueue.Count - maxPendingQueueSize + 1);

        _devilMode = logPrefix == "(Devil) ";
        _pendingRoundQueue.Add(name);
        var isMine = IsLocalPlayerSubstring(name);
        _isMyTurn = isMine;
        _lastTurnPlayer = isMine ? (PlayerState.CharacterName ?? name) : name;
        _lastActivityUtc = DateTime.UtcNow;

        if (isMine)
        {
            _lastPlayerHand = T("waiting_ellipsis");
            _lastPlayerTotal = 0;
            _lastDealerValue = 0;
            _lastDealerCard = "-";
            _lastAdvice = T("advice_waiting_hand");
        }

        Log.Information($"[BlackjackAdvisor] [{chatType}] {logPrefix}Donne annoncee pour : {name} (moi = {isMine})");
    }

    // Facteur commun aux formats de croupier ou une seule ligne de chat donne a la fois le total
    // du joueur ET la carte visible du croupier (PNX, Phoenix Blackjack...) : si c'est bien le
    // tour du joueur local, calcule et applique le conseil ; sinon logue simplement que la ligne a
    // ete ignoree (elle concerne un autre joueur). Evite de dupliquer ce bloc identique pour
    // chaque nouveau format de ce type.
    private void ApplyMyTurnNumericAdvice(int total, bool isSoft, int dealerValue, string text, string parseMode, XivChatType chatType, string tag)
    {
        if (!_isMyTurn)
        {
            Log.Information($"[BlackjackAdvisor] (diag {tag}) Prompt ignore (_isMyTurn=false, tour connu=\"{_lastTurnPlayer}\") : \"{text}\"");
            return;
        }

        var allowSurrender = text.Contains("surrender", StringComparison.OrdinalIgnoreCase);
        var allowInsurance = text.Contains("insurance", StringComparison.OrdinalIgnoreCase);

        _lastPlayerHand = T("hand_no_cards");
        _lastPlayerTotal = total;
        _lastDealerCard = dealerValue == 11 ? "A" : dealerValue.ToString();
        _lastDealerValue = dealerValue;
        _lastIsSoft = isSoft;
        _lastIsPair = false;
        _lastParseMode = parseMode;
        _lastAdvice = ComposeAdvice(total, dealerValue, isSoft, false, null, allowSurrender, allowInsurance);

        Log.Information($"[BlackjackAdvisor] [{chatType}] ({tag}) Total={total}{(isSoft ? " (soft)" : "")} vs Croupier={dealerValue} -> {_lastAdvice}");
    }

    private void ResolveOwnershipForAnonymousHand(string text, string handStr)
    {
        if (_activeRoundQueue.Count == 0)
            return;

        var namedPlayer = _activeRoundQueue.FirstOrDefault(n => text.Contains(n, StringComparison.OrdinalIgnoreCase));
        if (namedPlayer != null)
        {
            _lastTurnPlayer = namedPlayer;
            _isMyTurn = IsLocalPlayerSubstring(namedPlayer);
            var pos = _activeRoundQueue.IndexOf(namedPlayer);
            if (pos >= _activeQueueIndex)
                _activeQueueIndex = pos + 1;
            Log.Information($"[BlackjackAdvisor] Main attribuee via nom explicite : {namedPlayer} (moi = {_isMyTurn})");
            return;
        }

        // Le repli "par position dans la file" n'est fiable QUE pendant la phase de resolution/reveal
        // du croupier (_inDealerResolution) : c'est le seul moment ou le croupier revele les mains de
        // chaque joueur dans l'ordre de la table sans forcement repeter leur nom. En dehors de cette
        // phase (donc pendant le tour normal d'un joueur), une banniere explicite de tour ("X's turn")
        // vient deja de determiner correctement qui joue (cf. bloc A2) ; utiliser ce repli ici ecraserait
        // a tort ce resultat avec une file perimee, provenant du round PRECEDENT (elle n'est
        // rafraichie qu'a la PROCHAINE phase de resolution), et pouvait faire croire que ce n'etait pas
        // ton tour alors que ca l'etait.
        if (_inDealerResolution && _activeQueueIndex < _activeRoundQueue.Count && GetRanks(handStr).Count == 2)
        {
            var queuedName = _activeRoundQueue[_activeQueueIndex];
            _lastTurnPlayer = queuedName;
            _isMyTurn = IsLocalPlayerSubstring(queuedName);
            _activeQueueIndex++;
            Log.Information($"[BlackjackAdvisor] Main anonyme attribuee via file d'attente : {queuedName} (moi = {_isMyTurn})");
        }
    }

    private string CleanPlayerName(string region)
    {
        var cleaned = region;
        var arrowIdx = cleaned.LastIndexOf("->", StringComparison.Ordinal);
        if (arrowIdx >= 0)
            cleaned = cleaned.Substring(arrowIdx + 2);

        cleaned = Regex.Replace(cleaned, @"Dealing\s+", "", RegexOptions.IgnoreCase);
        cleaned = cleaned.Trim(' ', '=', '\u2605', '\u2606', '\t', '\r', '\n', '-', '>', ',');

        // Certains croupiers tiers (ex: "Phoenix Blackjack") decorent leurs bannieres avec des
        // caracteres de dessin de boite ("\u2500", "\u2501", "\u2502", "\", "/") et des crochets ("[", "]") au lieu
        // du simple "=" deja gere ci-dessus (ex: " \u2500\u2500\u2500[Dealer's Turn]\u2500\u2500\u2500 " ou " \u2500\u2500\u2500[Kritweaver
        // Traalh's Hand]\u2500\u2500\u2500 "). Sans ce nettoyage supplementaire, ces caracteres restaient colles au
        // nom capture (persona croupier "\u2500\u2500\u2500[Dealer" au lieu de "Dealer", nom de joueur "\u2500\u2500\u2500[Untel"
        // au lieu de "Untel"), ce qui fragmentait inutilement les cles de stats anti-triche et
        // polluait l'affichage/les logs.
        cleaned = cleaned.Trim(' ', '\u2500', '\u2501', '\u2502', '\\', '/', '[', ']', '\t', '\r', '\n', '-', '>', ',');

        return string.IsNullOrWhiteSpace(cleaned) ? T("unknown_name") : cleaned;
    }

    private int FindDealerSplitIndex(string text)
    {
        var literalMatch = DealerKeywordRegex.Match(text);
        var literalIdx = literalMatch.Success ? literalMatch.Index : -1;

        var personaIdx = -1;
        if (_dealerPersonaName != null)
            personaIdx = text.IndexOf(_dealerPersonaName, StringComparison.OrdinalIgnoreCase);

        var genericIdx = -1;
        foreach (Match m in NamedHandRegex.Matches(text))
        {
            if (!m.Groups["word"].Value.Equals("Your", StringComparison.OrdinalIgnoreCase))
            {
                genericIdx = m.Index;
                break;
            }
        }

        var candidates = new[] { literalIdx, personaIdx, genericIdx }.Where(i => i >= 0).ToList();
        return candidates.Count > 0 ? candidates.Min() : -1;
    }

    private (bool ok, bool hasPlayer, string hand, int total, bool isSoft, bool hasDealer, string dealerCard, int dealerValue) TryExtractFromCards(string text)
    {
        var allCards = CardRegex.Matches(text);
        if (allCards.Count == 0)
            return (false, false, "", 0, false, false, "", 0);

        var dealerSplitIndex = FindDealerSplitIndex(text);

        if (dealerSplitIndex >= 0)
        {
            var playerTokens = new List<string>();
            var playerRanks = new List<string>();
            var afterDealerRanks = new List<string>();
            string? dealerToken = null;

            foreach (Match c in allCards)
            {
                if (c.Index < dealerSplitIndex)
                {
                    playerTokens.Add(c.Value);
                    playerRanks.Add(c.Groups[1].Value);
                }
                else
                {
                    afterDealerRanks.Add(c.Groups[1].Value);
                    if (dealerToken == null) dealerToken = c.Value;
                }
            }

            if (playerRanks.Count > 0)
            {
                var (total, isSoft) = ComputeHandValue(playerRanks);
                var handStr = string.Concat(playerTokens);
                if (afterDealerRanks.Count > 0)
                {
                    var (dealerValue, _) = ComputeHandValue(new List<string> { afterDealerRanks[0] });
                    return (true, true, handStr, total, isSoft, true, dealerToken!, dealerValue);
                }
                return (true, true, handStr, total, isSoft, false, "", 0);
            }

            if (afterDealerRanks.Count > 0)
            {
                var (dealerTotal, _) = ComputeHandValue(afterDealerRanks);
                var dealerHandStr = string.Concat(allCards.Where(c => c.Index >= dealerSplitIndex).Select(c => c.Value));
                return (true, false, "", 0, false, true, dealerHandStr, dealerTotal);
            }

            return (false, false, "", 0, false, false, "", 0);
        }

        if (_inDealerResolution)
        {
            var ranks = allCards.Select(c => c.Groups[1].Value).ToList();
            var tokens = allCards.Select(c => c.Value).ToList();
            var (dealerTotal, _) = ComputeHandValue(ranks);
            return (true, false, "", 0, false, true, string.Concat(tokens), dealerTotal);
        }

        if (allCards.Count >= 2)
        {
            var ranks = allCards.Select(c => c.Groups[1].Value).ToList();
            var tokens = allCards.Select(c => c.Value).ToList();
            var (total, isSoft) = ComputeHandValue(ranks);
            return (true, true, string.Concat(tokens), total, isSoft, false, "", 0);
        }

        return (false, false, "", 0, false, false, "", 0);
    }

    private (bool ok, bool hasPlayer, int playerTotal, bool playerIsSoft, bool hasDealer, int dealerValue) TryExtractFromNumbers(string text)
    {
        var matches = HandNumberRegex.Matches(text);
        if (matches.Count == 0)
            return (false, false, 0, false, false, 0);

        bool hasPlayer = false, hasDealer = false, playerIsSoft = false;
        int playerTotal = 0, dealerValue = 0;

        foreach (Match m in matches)
        {
            var isSoftMatch = m.Groups["val2"].Success;
            var val = isSoftMatch ? int.Parse(m.Groups["val2"].Value) : int.Parse(m.Groups["val"].Value);
            var lookbackStart = Math.Max(0, m.Index - 15);
            var context = text.Substring(lookbackStart, m.Index - lookbackStart);
            var nearDealer = context.IndexOf("dealer", StringComparison.OrdinalIgnoreCase) >= 0 ||
                              (_dealerPersonaName != null && context.IndexOf(_dealerPersonaName, StringComparison.OrdinalIgnoreCase) >= 0);

            if (nearDealer)
            {
                if (!hasDealer) { hasDealer = true; dealerValue = val; }
            }
            else
            {
                if (!hasPlayer) { hasPlayer = true; playerTotal = val; playerIsSoft = isSoftMatch; }
            }
        }

        return (hasPlayer || hasDealer, hasPlayer, playerTotal, playerIsSoft, hasDealer, dealerValue);
    }

    private static (int total, bool isSoft) ComputeHandValue(List<string> ranks)
    {
        int total = 0;
        int aceCount = 0;
        foreach (var rank in ranks)
        {
            if (rank == "A") { aceCount++; total += 11; }
            else if (rank is "J" or "Q" or "K" or "10") total += 10;
            else total += int.Parse(rank);
        }
        while (total > 21 && aceCount > 0)
        {
            total -= 10;
            aceCount--;
        }
        return (total, aceCount > 0);
    }

    private void ApplyResult(string handStr, int total, bool isSoft, bool hasDealer, string dealerCard, int dealerValue, string parseMode, bool allowSurrender = false, bool allowInsurance = false)
    {
        var finalDealerCard = hasDealer ? dealerCard : _lastDealerCard;
        var finalDealerValue = hasDealer ? dealerValue : _lastDealerValue;

        var ranks = GetRanks(handStr);
        var isPair = ranks.Count == 2 && NormalizeRank(ranks[0]) == NormalizeRank(ranks[1]);
        var pairRank = isPair ? NormalizeRank(ranks[0]) : null;

        _lastPlayerHand = handStr;
        _lastPlayerTotal = total;
        _lastDealerCard = finalDealerCard;
        _lastDealerValue = finalDealerValue;
        _lastIsSoft = isSoft;
        _lastIsPair = isPair;
        _lastParseMode = parseMode;
        _lastAdvice = ComposeAdvice(total, finalDealerValue, isSoft, isPair, pairRank, allowSurrender, allowInsurance);

        // Regle "5-Card Charlie" du croupier The Devil : 5 cartes sans bust = victoire x2.5. A partir de
        // 3 cartes, le calcul exact (tirer ou rester) en tient compte.
        if ((_devilMode || _charlieMode) && total <= 21 && finalDealerValue > 0 && SolverAdvice(ranks, finalDealerValue, pairRank) is { } solved)
        {
            _lastAdvice = solved;
        }
        else if ((_devilMode || _charlieMode) && ranks.Count >= 3 && total <= 21 && finalDealerValue > 0)
        {
            var (hit, evHit, evStand) = CharlieDecision(ranks, finalDealerValue, _charlieMult);
            _lastAdvice = hit ? T("charlie_hit", _charlieMult.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)) : TranslateAdvice(AdviceKind.Stand, null);
            Log.Information($"[BlackjackAdvisor] (Charlie) {ranks.Count} cartes : EV tirer={evHit:F2} / rester={evStand:F2} -> {(hit ? "tirer" : "rester")}");
        }

        if (hasDealer)
            RecordDealerForAntiCheat(dealerValue);

        Log.Information($"[BlackjackAdvisor] ({parseMode}) Main: {handStr} (Total {total}, {(isSoft ? "soft" : "hard")}{(isPair ? ", paire " + pairRank : "")}) vs Croupier {finalDealerCard} ({finalDealerValue}) -> {_lastAdvice}");
    }

    private void RecordDealerForAntiCheat(int dealerValue)
    {
        if (_inDealerResolution)
            return;

        if (_lastRecordedDealerValue.HasValue && _lastRecordedDealerValue.Value == dealerValue)
            return;

        var nowUtc = DateTime.UtcNow;
        if (_lastDealerRecordUtc != DateTime.MinValue && nowUtc - _lastDealerRecordUtc < MinDealerRecordInterval)
        {
            Log.Information($"[BlackjackAdvisor] (anti-triche) Enregistrement ignore (trop rapproche du precedent, {(nowUtc - _lastDealerRecordUtc).TotalSeconds:0.0}s) pour valeur {dealerValue}.");
            return;
        }

        _lastRecordedDealerValue = dealerValue;
        _lastDealerRecordUtc = nowUtc;
        var category = dealerValue == 11 ? "A" : dealerValue >= 10 ? "10" : dealerValue.ToString();
        _currentRoundDealerUpCategory = category;

        var dealerKey = CurrentDealerKey;
        var stats = GetOrCreateDealerStats(dealerKey);
        stats.DealerUpHistory.Add(new DealerCardRecord { When = DateTime.Now.ToString("o"), Category = category });
        SaveConfig();

        Log.Information($"[BlackjackAdvisor] (anti-triche) Carte croupier enregistree pour \"{dealerKey}\" : {category} (total cumule pour ce croupier : {stats.DealerUpHistory.Count})");
    }

    private void RecordDealerRoundOutcome(bool busted, string? category)
    {
        if (category == null)
            return;

        var dealerKey = CurrentDealerKey;
        var stats = GetOrCreateDealerStats(dealerKey);

        stats.DealerRoundCount.TryGetValue(category, out var rounds);
        stats.DealerRoundCount[category] = rounds + 1;

        if (busted)
        {
            stats.DealerBustCount.TryGetValue(category, out var busts);
            stats.DealerBustCount[category] = busts + 1;
        }

        SaveConfig();
        Log.Information($"[BlackjackAdvisor] (anti-triche) Resultat croupier \"{dealerKey}\" : categorie={category}, bust={busted} ({stats.DealerRoundCount[category]} manches cumulees pour cette categorie)");
    }

    private (int rounds, double chiSquare, string verdict, System.Numerics.Vector4 color) AnalyzeDealerBias(DealerStats stats)
    {
        int n = stats.DealerUpHistory.Count;
        const int minRoundsForAnalysis = 20;

        if (n < minRoundsForAnalysis)
            return (n, 0, T("not_enough_data", n, minRoundsForAnalysis), new System.Numerics.Vector4(0.7f, 0.7f, 0.7f, 1f));

        var categories = new[] { "2", "3", "4", "5", "6", "7", "8", "9", "10", "A" };
        double chiSquare = 0;
        foreach (var cat in categories)
        {
            double expectedProp = cat == "10" ? 4.0 / 13.0 : 1.0 / 13.0;
            double expected = expectedProp * n;
            int observed = stats.DealerUpHistory.Count(x => x.Category == cat);
            chiSquare += Math.Pow(observed - expected, 2) / expected;
        }

        const double criticalAlpha01 = 21.666;
        const double criticalAlpha05 = 16.919;

        if (chiSquare >= criticalAlpha01)
            return (n, chiSquare, T("verdict_bad"), new System.Numerics.Vector4(1f, 0.25f, 0.25f, 1f));

        if (chiSquare >= criticalAlpha05)
            return (n, chiSquare, T("verdict_suspect"), new System.Numerics.Vector4(1f, 0.7f, 0.2f, 1f));

        return (n, chiSquare, T("verdict_ok"), new System.Numerics.Vector4(0.3f, 1f, 0.3f, 1f));
    }

    private void ExportHistoryToCsv()
    {
        try
        {
            var dir = PluginInterface.GetPluginConfigDirectory();
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, $"blackjack_history_{DateTime.Now:yyyyMMdd_HHmmss}.csv");

            var sb = new System.Text.StringBuilder();
            sb.AppendLine("Croupier,Horodatage,CategorieCarteCroupier");
            foreach (var kv in _config.DealerStatsByName)
                foreach (var rec in kv.Value.DealerUpHistory)
                    sb.AppendLine($"\"{kv.Key.Replace("\"", "\"\"")}\",{rec.When},{rec.Category}");

            File.WriteAllText(path, sb.ToString());
            _lastExportPath = path;
            Log.Information($"[BlackjackAdvisor] Historique exporte : {path}");
        }
        catch (Exception ex)
        {
            _lastExportPath = "(echec de l'export, voir /xllog)";
            Log.Error(ex, "[BlackjackAdvisor] Echec de l'export CSV.");
        }
    }

    // Resume texte de la session en cours (depuis le lancement du plug-in), en plus des stats
    // cumulees entre sessions deja affichees dans l'overlay. Permet a l'utilisateur de suivre sa
    // performance soiree par soiree sans avoir a faire le calcul mental (cumul actuel - cumul au
    // demarrage) ni a fouiller le log Dalamud brut.
    private void ExportSessionSummary()
    {
        try
        {
            var dir = PluginInterface.GetPluginConfigDirectory();
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, $"blackjack_session_{DateTime.Now:yyyyMMdd_HHmmss}.txt");

            var sessionNetGil = _config.NetGil - _sessionStartNetGil;
            var sessionRounds = _config.RoundsPlayed - _sessionStartRoundsPlayed;
            var sessionBust = _config.BustCount - _sessionStartBustCount;
            var duration = DateTime.Now - _sessionStartUtc;

            var sb = new System.Text.StringBuilder();
            sb.AppendLine("=== Blackjack Advisor - Resume de session ===");
            sb.AppendLine($"Debut de session : {_sessionStartUtc:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine($"Duree : {duration:hh\\hmm}");
            sb.AppendLine();
            sb.AppendLine("--- Cette session ---");
            sb.AppendLine($"Manches jouees : {sessionRounds}");
            sb.AppendLine($"Bust : {sessionBust}{(sessionRounds > 0 ? $" ({100.0 * sessionBust / sessionRounds:F0}%)" : "")}");
            sb.AppendLine($"Bilan net estime : {(sessionNetGil >= 0 ? "+" : "")}{sessionNetGil:N0} gil");
            sb.AppendLine();
            sb.AppendLine("--- Cumul depuis toujours ---");
            sb.AppendLine($"Manches jouees : {_config.RoundsPlayed}");
            sb.AppendLine($"Bust : {_config.BustCount}{(_config.RoundsPlayed > 0 ? $" ({100.0 * _config.BustCount / _config.RoundsPlayed:F0}%)" : "")}");
            sb.AppendLine($"Bilan net estime : {(_config.NetGil >= 0 ? "+" : "")}{_config.NetGil:N0} gil");
            if (_config.LastKnownBankBalance.HasValue)
                sb.AppendLine($"Dernier solde bancaire connu : {_config.LastKnownBankBalance.Value:N0} gil");
            sb.AppendLine();
            sb.AppendLine("(estimation basee sur les mises/resultats detectes dans le chat ; peut deriver du solde reel)");

            File.WriteAllText(path, sb.ToString());
            _lastSessionExportPath = path;
            Log.Information($"[BlackjackAdvisor] Resume de session exporte : {path}");
        }
        catch (Exception ex)
        {
            _lastSessionExportPath = "(echec de l'export, voir /xllog)";
            Log.Error(ex, "[BlackjackAdvisor] Echec de l'export du resume de session.");
        }
    }

    // Decision exacte tirer/rester avec la regle "5 cartes sans bust = victoire x2.5" (paquet infini,
    // jets /random 1-13, le croupier reste sur 17). Ne modelise pas un blackjack naturel du croupier.
    private static (bool hit, double evHit, double evStand) CharlieDecision(List<string> ranks, int dealerUp, double charlieMult)
    {
        var hard = 0;
        var ace = false;
        foreach (var r in ranks)
        {
            if (r == "A") { hard += 1; ace = true; }
            else if (r is "J" or "Q" or "K" or "10") hard += 10;
            else hard += int.Parse(r);
        }

        var dist = DealerOutcomeDistribution(dealerUp == 11 ? 1 : dealerUp, dealerUp == 11);
        var memo = new Dictionary<(int, bool, int), double>();

        double Stand(int h, bool a)
        {
            var eff = (a && h + 10 <= 21) ? h + 10 : h;
            double w = 0, l = 0;
            foreach (var kv in dist)
            {
                if (kv.Key == "bust") { w += kv.Value; continue; }
                var dt = int.Parse(kv.Key);
                if (dt < eff) w += kv.Value;
                else if (dt > eff) l += kv.Value;
            }
            return w - l;
        }

        double Hit(int h, bool a, int n)
        {
            double ev = 0;
            foreach (var (value, prob) in CardDraws)
                ev += prob * Best(h + value, a || value == 1, n + 1);
            return ev;
        }

        double Best(int h, bool a, int n)
        {
            if (h > 21) return -1.0;
            if (n >= 5)
            {
                // Le blackjack du croupier bat le Charlie (vu en jeu). "paie 2,5x" = +1,5x de gain (hypothese).
                var pBj = dealerUp == 11 ? 4.0 / 13 : dealerUp == 10 ? 1.0 / 13 : 0.0;
                return (1 - pBj) * (charlieMult - 1.0) - pBj;
            }
            if (memo.TryGetValue((h, a, n), out var cached)) return cached;
            var r = Math.Max(Stand(h, a), Hit(h, a, n));
            memo[(h, a, n)] = r;
            return r;
        }

        var evStand = Stand(hard, ace);
        var evHit = Hit(hard, ace, ranks.Count);
        return (evHit > evStand, evHit, evStand);
    }

    private static List<string> GetRanks(string handStr)
    {
        var result = new List<string>();
        foreach (Match c in CardRegex.Matches(handStr))
            result.Add(c.Groups[1].Value);
        return result;
    }

    private static string NormalizeRank(string rank) =>
        (rank is "J" or "Q" or "K") ? "10" : rank;

    private static bool IsLocalPlayerSubstring(string region)
    {
        if (!PlayerState.IsLoaded) return false;
        var local = PlayerState.CharacterName;
        if (string.IsNullOrEmpty(local)) return false;

        if (region.Contains(local, StringComparison.OrdinalIgnoreCase)) return true;
        var localFirstName = local.Split(' ')[0];
        return region.Contains(localFirstName, StringComparison.OrdinalIgnoreCase);
    }

    // ===== Calcul de probabilites (deck infini) =====
    private static readonly Dictionary<(int hardSum, bool hasAce), Dictionary<string, double>> DealerDistCache = new();

    private static readonly (int value, double prob)[] CardDraws =
    {
        (2, 1.0/13), (3, 1.0/13), (4, 1.0/13), (5, 1.0/13), (6, 1.0/13),
        (7, 1.0/13), (8, 1.0/13), (9, 1.0/13), (10, 4.0/13), (1, 1.0/13),
    };

    private static Dictionary<string, double> DealerOutcomeDistribution(int hardSum, bool hasAce)
    {
        if (DealerDistCache.TryGetValue((hardSum, hasAce), out var cached))
            return cached;

        var result = new Dictionary<string, double>();

        if (hardSum > 21)
        {
            result["bust"] = 1.0;
        }
        else
        {
            var eff = (hasAce && hardSum + 10 <= 21) ? hardSum + 10 : hardSum;
            if (eff >= 17)
            {
                result[eff.ToString()] = 1.0;
            }
            else
            {
                foreach (var (value, prob) in CardDraws)
                {
                    var subDist = DealerOutcomeDistribution(hardSum + value, hasAce || value == 1);
                    foreach (var kv in subDist)
                        result[kv.Key] = result.GetValueOrDefault(kv.Key) + prob * kv.Value;
                }
            }
        }

        DealerDistCache[(hardSum, hasAce)] = result;
        return result;
    }

    private static (double win, double push, double lose)? EstimateOutcome(int playerTotal, int dealerUpcard)
    {
        if (playerTotal <= 0 || playerTotal > 21 || dealerUpcard <= 0)
            return null;

        var hardSum = dealerUpcard == 11 ? 1 : dealerUpcard;
        var hasAce = dealerUpcard == 11;
        var dist = DealerOutcomeDistribution(hardSum, hasAce);

        double win = 0, push = 0, lose = 0;
        foreach (var kv in dist)
        {
            if (kv.Key == "bust") { win += kv.Value; continue; }
            var dealerTotal = int.Parse(kv.Key);
            if (dealerTotal < playerTotal) win += kv.Value;
            else if (dealerTotal == playerTotal) push += kv.Value;
            else lose += kv.Value;
        }
        return (win * 100.0, push * 100.0, lose * 100.0);
    }

    private static (double win, double push, double lose) PlayerBestOutcome(
        int hardSum, bool hasAce, Dictionary<string, double> dealerDist,
        Dictionary<(int, bool), (double, double, double)> memo)
    {
        if (memo.TryGetValue((hardSum, hasAce), out var cached))
            return cached;

        if (hardSum > 21)
        {
            var bustResult = (0.0, 0.0, 1.0);
            memo[(hardSum, hasAce)] = bustResult;
            return bustResult;
        }

        var eff = (hasAce && hardSum + 10 <= 21) ? hardSum + 10 : hardSum;

        double standWin = 0, standPush = 0, standLose = 0;
        foreach (var kv in dealerDist)
        {
            if (kv.Key == "bust") { standWin += kv.Value; continue; }
            var dt = int.Parse(kv.Key);
            if (dt < eff) standWin += kv.Value;
            else if (dt == eff) standPush += kv.Value;
            else standLose += kv.Value;
        }

        if (eff >= 21)
        {
            var r = (standWin, standPush, standLose);
            memo[(hardSum, hasAce)] = r;
            return r;
        }

        double hitWin = 0, hitPush = 0, hitLose = 0;
        foreach (var (value, prob) in CardDraws)
        {
            var (w, p, l) = PlayerBestOutcome(hardSum + value, hasAce || value == 1, dealerDist, memo);
            hitWin += prob * w; hitPush += prob * p; hitLose += prob * l;
        }

        var standScore = standWin - standLose;
        var hitScore = hitWin - hitLose;
        var result = hitScore > standScore ? (hitWin, hitPush, hitLose) : (standWin, standPush, standLose);
        memo[(hardSum, hasAce)] = result;
        return result;
    }

    private static (double win, double push, double lose)? EstimateOptimalOutcome(int playerTotal, bool playerIsSoft, int dealerUpcard)
    {
        if (playerTotal <= 0 || playerTotal > 21 || dealerUpcard <= 0)
            return null;

        var dealerHardSum = dealerUpcard == 11 ? 1 : dealerUpcard;
        var dealerHasAce = dealerUpcard == 11;
        var dealerDist = DealerOutcomeDistribution(dealerHardSum, dealerHasAce);

        var playerHardSum = playerIsSoft ? playerTotal - 10 : playerTotal;
        var playerHasAce = playerIsSoft;

        var memo = new Dictionary<(int, bool), (double, double, double)>();
        var (w, p, l) = PlayerBestOutcome(playerHardSum, playerHasAce, dealerDist, memo);
        return (w * 100.0, p * 100.0, l * 100.0);
    }

    // Enveloppe mise en cache de EstimateOptimalOutcome (cf. commentaire sur
    // _optimalOutcomeCacheKey) : ne recalcule l'arbre de decision que si (total, soft, carte
    // croupier) a reellement change depuis le dernier appel, au lieu de le refaire a chaque frame.
    private (double win, double push, double lose)? GetOptimalOutcomeCached(int playerTotal, bool playerIsSoft, int dealerUpcard)
    {
        var key = (playerTotal, playerIsSoft, dealerUpcard);
        if (_optimalOutcomeCacheKey.HasValue && _optimalOutcomeCacheKey.Value.Equals(key))
            return _optimalOutcomeCacheValue;

        var result = EstimateOptimalOutcome(playerTotal, playerIsSoft, dealerUpcard);
        _optimalOutcomeCacheKey = key;
        _optimalOutcomeCacheValue = result;
        return result;
    }

    private static double TheoreticalBustRate(string category)
    {
        var upVal = category == "A" ? 11 : int.Parse(category);
        var hardSum = upVal == 11 ? 1 : upVal;
        var hasAce = upVal == 11;
        var dist = DealerOutcomeDistribution(hardSum, hasAce);
        return dist.GetValueOrDefault("bust", 0) * 100.0;
    }

    // ===== Overlay (refonte v2.0) =====
    // Principe : le conseil est EN HAUT, grand et colore ; le reste (stats, anti-triche, reglages)
    // est replie en dessous. Les actions destructives sont separees et demandent confirmation.
    private static readonly V4 ColGood = new(0.40f, 0.90f, 0.45f, 1f);
    private static readonly V4 ColBad = new(0.95f, 0.40f, 0.38f, 1f);
    private static readonly V4 ColWarn = new(1f, 0.72f, 0.25f, 1f);
    private static readonly V4 ColInfo = new(0.45f, 0.75f, 1f, 1f);
    private static readonly V4 ColSplit = new(0.80f, 0.55f, 1f, 1f);
    private static readonly V4 ColMuted = new(0.62f, 0.64f, 0.68f, 1f);
    private static readonly V4 ColCard = new(1f, 1f, 1f, 0.06f);

    private DateTime _confirmHistoryUtc = DateTime.MinValue;
    private DateTime _confirmGilUtc = DateTime.MinValue;
    private static readonly TimeSpan ConfirmWindow = TimeSpan.FromSeconds(4);
    private (string key, int n, bool fr)? _acCacheKey;
    private (int rounds, double chiSquare, string verdict, V4 color) _acCacheValue;
    private Dictionary<string, double>? _theoBustCache;

    private string L(string fr, string en) => IsFr ? fr : en;

    // Couleur du conseil selon son type (le texte est deja traduit, on reconnait les mots-cles FR/EN).
    private static V4 AdviceColor(string advice)
    {
        if (advice.Contains("Split", StringComparison.OrdinalIgnoreCase)) return ColSplit;
        if (advice.Contains("Abandonne", StringComparison.OrdinalIgnoreCase) || advice.Contains("Surrender", StringComparison.OrdinalIgnoreCase)) return ColMuted;
        if (advice.Contains("Double", StringComparison.OrdinalIgnoreCase)) return ColInfo;
        if (advice.Contains("Tire", StringComparison.OrdinalIgnoreCase) || advice.StartsWith("Hit", StringComparison.OrdinalIgnoreCase)) return ColGood;
        return ColWarn; // Reste / Stand
    }

    private void Section(string title)
    {
        ImGui.Spacing();
        ImGui.TextColored(ColMuted, title.ToUpperInvariant());
        ImGui.Separator();
    }

    private void DrawOutcomeBar(string label, double win, double push, double lose)
    {
        ImGui.TextColored(ColMuted, label);
        var w = Math.Max(60f, ImGui.GetContentRegionAvail().X);
        var h = 12f * _config.FontScale;
        var p = ImGui.GetCursorScreenPos();
        var dl = ImGui.GetWindowDrawList();
        var sum = (float)(win + push + lose);
        if (sum <= 0f) sum = 1f;
        var x = p.X;
        void Seg(double v, V4 c)
        {
            var sw = (float)(v / sum) * w;
            if (sw <= 0.5f) return;
            dl.AddRectFilled(new V2(x, p.Y), new V2(x + sw, p.Y + h), ImGui.GetColorU32(c), 3f);
            x += sw;
        }
        Seg(win, ColGood * new V4(1f, 1f, 1f, 0.85f));
        Seg(push, ColMuted * new V4(1f, 1f, 1f, 0.85f));
        Seg(lose, ColBad * new V4(1f, 1f, 1f, 0.85f));
        ImGui.Dummy(new V2(w, h));
        ImGui.TextColored(ColGood, $"{L("Gagne", "Win")} {win:F0}%");
        ImGui.SameLine();
        ImGui.TextColored(ColMuted, $"{L("Egal", "Push")} {push:F0}%");
        ImGui.SameLine();
        ImGui.TextColored(ColBad, $"{L("Perd", "Lose")} {lose:F0}%");
    }

    // Bouton destructif en deux temps : un premier clic arme (bouton rouge "Confirmer ?"), le second agit.
    private bool DangerButton(string label, ref DateTime armedAtUtc)
    {
        var armed = DateTime.UtcNow - armedAtUtc < ConfirmWindow;
        using var c1 = ImRaii.PushColor(ImGuiCol.Button, new V4(0.65f, 0.15f, 0.15f, 1f), armed);
        var clicked = ImGui.Button((armed ? L("Confirmer ?", "Confirm?") : label) + "##danger" + label);
        if (!clicked) return false;
        if (armed) { armedAtUtc = DateTime.MinValue; return true; }
        armedAtUtc = DateTime.UtcNow;
        return false;
    }

    private Dictionary<string, double> TheoBust()
    {
        if (_theoBustCache != null) return _theoBustCache;
        var d = new Dictionary<string, double>();
        foreach (var cat in new[] { "2", "3", "4", "5", "6", "7", "8", "9", "10", "A" })
            d[cat] = TheoreticalBustRate(cat);
        return _theoBustCache = d;
    }

    private void DrawOverlay()
    {
        if (!_overlayVisible) return;

        if (_config.WindowPosX >= 0)
            ImGui.SetNextWindowPos(new V2(_config.WindowPosX, _config.WindowPosY), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(new V2(_config.WindowSizeX, _config.WindowSizeY), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSizeConstraints(new V2(260f, 220f), new V2(900f, 1200f));
        ImGui.SetNextWindowBgAlpha(Math.Clamp(_config.OverlayAlpha, 0.3f, 1f));

        using var v1 = ImRaii.PushStyle(ImGuiStyleVar.WindowRounding, 8f);
        using var v2 = ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, 6f);
        using var v3 = ImRaii.PushStyle(ImGuiStyleVar.FrameRounding, 5f);
        using var v4 = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new V2(10f, 10f));
        using var v5 = ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new V2(8f, 6f));

        var flags = _config.LockWindow ? ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoResize : ImGuiWindowFlags.None;
        if (ImGui.Begin("Blackjack Advisor", ref _overlayVisible, flags))
        {
            ImGui.SetWindowFontScale(_config.FontScale);

            var winPos = ImGui.GetWindowPos();
            var winSize = ImGui.GetWindowSize();
            if (Math.Abs(winPos.X - _config.WindowPosX) > 1f || Math.Abs(winPos.Y - _config.WindowPosY) > 1f ||
                Math.Abs(winSize.X - _config.WindowSizeX) > 1f || Math.Abs(winSize.Y - _config.WindowSizeY) > 1f)
            {
                _config.WindowPosX = winPos.X;
                _config.WindowPosY = winPos.Y;
                _config.WindowSizeX = winSize.X;
                _config.WindowSizeY = winSize.Y;
                SaveConfig();
            }

            DrawHeader();
            DrawDecisionCard();
            DrawStatsSection();
            DrawAntiCheatSection();
            DrawToolsSection();

            ImGui.SetWindowFontScale(1f);
        }
        else
        {
            if (_config.OverlayVisible != _overlayVisible)
            {
                _config.OverlayVisible = _overlayVisible;
                SaveConfig(force: true);
            }
        }
        ImGui.End();

        if (_configDirty && DateTime.UtcNow - _lastConfigSaveUtc >= ConfigSaveThrottle)
        {
            SaveConfig(force: true);
        }
    }

    // Ligne d'etat (partie detectee ou non) + petit selecteur de langue a droite.
    private void DrawHeader()
    {
        var noGame = _lastActivityUtc == DateTime.MinValue || (DateTime.UtcNow - _lastActivityUtc) > InactivityThreshold;
        ImGui.TextColored(noGame ? ColMuted : ColGood, noGame ? "●  " + L("Aucune partie", "No game") : "●  " + L("Partie detectee", "Game detected") + (_dealerSender.Length > 0 ? " - " + _dealerSender : ""));
        if (noGame && ImGui.IsItemHovered()) ImGui.SetTooltip(T("no_game") + "\n" + T("no_game_detail"));

        var label = T("lang_button");
        var toolsLabel = L("Outils", "Tools");
        var bw = ImGui.CalcTextSize(label).X + 16f;
        var tw = ImGui.CalcTextSize(toolsLabel).X + 16f;
        ImGui.SameLine(ImGui.GetWindowWidth() - bw - tw - 20f);
        if (ImGui.SmallButton(toolsLabel + "##hdrtools")) _toolsVisible = !_toolsVisible;
        ImGui.SameLine(ImGui.GetWindowWidth() - bw - 12f);
        if (ImGui.SmallButton(label + "##lang"))
        {
            _config.Language = IsFr ? "en" : "fr";
            SaveConfig(force: true);
        }
    }

    // Carte principale : tour, conseil en grand, puis ta main contre la carte du croupier et les chances.
    private void DrawDecisionCard()
    {
        var sinceBust = DateTime.UtcNow - _justBustedUtc;
        if (sinceBust < BustFlashDuration)
        {
            var pulse = (float)(0.5 + 0.5 * Math.Sin(ImGui.GetTime() * 8.0));
            ImGui.TextColored(new V4(1f, 0.15f + 0.3f * pulse, 0.15f, 1f), T("bust_alert", _lastKnownBetGil.ToString("N0")));
        }

        var noGame = _lastActivityUtc == DateTime.MinValue || (DateTime.UtcNow - _lastActivityUtc) > InactivityThreshold;

        // Tour
        if (_isMyTurn)
        {
            var pulse = (float)(0.5 + 0.5 * Math.Sin(ImGui.GetTime() * 4.0));
            ImGui.TextColored(new V4(0.25f + 0.5f * pulse, 0.9f, 0.3f, 1f), T("your_turn", _lastTurnPlayer));
        }
        else
        {
            ImGui.TextColored(ColMuted, T("current_turn", _lastTurnPlayer));
        }

        // Conseil (le plus important : en haut, grand, colore)
        // Hors de ton tour, le dernier conseil (le tien, deja joue) ne doit pas rester affiche comme s'il valait pour le joueur en cours.
        var showAdvice = _isMyTurn && !string.IsNullOrEmpty(_lastAdvice);
        var advice = showAdvice ? _lastAdvice : T("advice_waiting");
        var note = T("insurance_note");
        string? insurance = null;
        if (advice.StartsWith(note, StringComparison.Ordinal))
        {
            insurance = note.Trim();
            advice = advice.Substring(note.Length);
        }

        var hasAdvice = showAdvice;
        var advColor = hasAdvice ? AdviceColor(advice) : ColMuted;
        // Pas de child : le fond est dessine a la main pour que la hauteur suive le texte.
        var p0 = ImGui.GetCursorScreenPos();
        var availW = ImGui.GetContentRegionAvail().X;
        var dl = ImGui.GetWindowDrawList();
        var textTop = ImGui.GetCursorScreenPos().Y;
        ImGui.SetWindowFontScale(_config.FontScale * 1.55f);
        ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + availW);
        ImGui.TextColored(advColor, advice);
        ImGui.PopTextWrapPos();
        ImGui.SetWindowFontScale(_config.FontScale);
        var textBottom = ImGui.GetCursorScreenPos().Y;
        dl.AddRectFilled(new V2(p0.X - 4f, textTop - 3f), new V2(p0.X + availW + 4f, textBottom + 3f),
            ImGui.GetColorU32(new V4(advColor.X, advColor.Y, advColor.Z, hasAdvice ? 0.14f : 0.05f)), 6f);
        dl.AddRectFilled(new V2(p0.X - 4f, textTop - 3f), new V2(p0.X - 1f, textBottom + 3f), ImGui.GetColorU32(advColor), 2f);
        if (insurance != null)
            ImGui.TextColored(ColWarn, insurance);
        DrawActionButtons();
        if (_lastParseMode == "numerique")
            ImGui.TextColored(ColWarn, T("numeric_warning"));

        // Ta main / croupier
        ImGui.Spacing();
        if (ImGui.BeginTable("##hands", 2, ImGuiTableFlags.SizingStretchSame))
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextColored(ColMuted, L("TOI", "YOU"));
            ImGui.SetWindowFontScale(_config.FontScale * 1.7f);
            ImGui.TextColored(_lastPlayerTotal > 21 ? ColBad : new V4(1f, 1f, 1f, 1f), _lastPlayerTotal > 0 ? _lastPlayerTotal.ToString() : "-");
            ImGui.SetWindowFontScale(_config.FontScale);
            ImGui.TextColored(ColMuted, $"{T(_lastIsSoft ? "soft" : "hard")}{(_lastIsPair ? T("pair_suffix") : "")}");
            ImGui.TextColored(ColMuted, _lastPlayerHand);

            ImGui.TableNextColumn();
            ImGui.TextColored(ColMuted, L("CROUPIER", "DEALER"));
            ImGui.SetWindowFontScale(_config.FontScale * 1.7f);
            ImGui.TextColored(new V4(1f, 1f, 1f, 1f), _lastDealerValue > 0 ? _lastDealerValue.ToString() : "-");
            ImGui.SetWindowFontScale(_config.FontScale);
            ImGui.TextColored(ColMuted, _lastDealerCard);
            ImGui.EndTable();
        }

        // Chances (hit/stand seulement, voir note)
        if (!noGame || _lastPlayerTotal > 0)
        {
            var standOutcome = EstimateOutcome(_lastPlayerTotal, _lastDealerValue);
            var optimalOutcome = GetOptimalOutcomeCached(_lastPlayerTotal, _lastIsSoft, _lastDealerValue);
            if (standOutcome.HasValue)
            {
                ImGui.Spacing();
                var (w, pu, l) = standOutcome.Value;
                DrawOutcomeBar(L("Si tu restes", "If you stand"), w, pu, l);
            }
            if (optimalOutcome.HasValue)
            {
                ImGui.Spacing();
                var (w, pu, l) = optimalOutcome.Value;
                DrawOutcomeBar(L("Avec le meilleur coup (tirer ou rester)", "With the best play (hit or stand)"), w, pu, l);
                ImGui.TextDisabled(T("optimal_note"));
            }
        }
    }

    private void DrawStatsSection()
    {
        if (!ImGui.CollapsingHeader(L("Statistiques", "Statistics"))) return;

        var sessionNetGil = _config.NetGil - _sessionStartNetGil;
        var sessionRounds = _config.RoundsPlayed - _sessionStartRoundsPlayed;
        var sessionBust = _config.BustCount - _sessionStartBustCount;

        if (ImGui.BeginTable("##stats", 3, ImGuiTableFlags.SizingStretchProp))
        {
            ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthStretch, 1.4f);
            ImGui.TableSetupColumn(L("Session", "Session"), ImGuiTableColumnFlags.WidthStretch, 1f);
            ImGui.TableSetupColumn(L("Total", "All time"), ImGuiTableColumnFlags.WidthStretch, 1f);
            ImGui.TableHeadersRow();

            ImGui.TableNextRow();
            ImGui.TableNextColumn(); ImGui.TextUnformatted(L("Bilan (gil)", "Net (gil)"));
            ImGui.TableNextColumn(); ImGui.TextColored(sessionNetGil >= 0 ? ColGood : ColBad, $"{(sessionNetGil >= 0 ? "+" : "")}{sessionNetGil:N0}");
            ImGui.TableNextColumn(); ImGui.TextColored(_config.NetGil >= 0 ? ColGood : ColBad, $"{(_config.NetGil >= 0 ? "+" : "")}{_config.NetGil:N0}");

            ImGui.TableNextRow();
            ImGui.TableNextColumn(); ImGui.TextUnformatted(L("Manches", "Rounds"));
            ImGui.TableNextColumn(); ImGui.TextUnformatted(sessionRounds.ToString());
            ImGui.TableNextColumn(); ImGui.TextUnformatted(_config.RoundsPlayed.ToString());

            ImGui.TableNextRow();
            ImGui.TableNextColumn(); ImGui.TextUnformatted("Bust");
            ImGui.TableNextColumn(); ImGui.TextUnformatted(sessionBust.ToString());
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(_config.RoundsPlayed > 0
                ? $"{_config.BustCount} ({100.0 * _config.BustCount / _config.RoundsPlayed:F0}%)"
                : _config.BustCount.ToString());
            ImGui.EndTable();
        }
        if (_pendingRounds.Count > 0)
        {
            var pe = _pendingRounds[0];
            ImGui.TextColored(pe.Amount >= 0 ? ColGood : ColBad, $"{L("Manche detectee", "Detected round")} : {pe.Outcome} {Signed(pe.Amount)}");
            ImGui.SameLine(); if (ImGui.SmallButton(L("Valider", "Accept") + "##ovacc")) AcceptPending(0);
            ImGui.SameLine(); if (ImGui.SmallButton(L("Ignorer", "Skip") + "##ovskp")) _pendingRounds.RemoveAt(0);
        }
        if (_config.RoundLog.Count > 0 && ImGui.SmallButton(L("Annuler la derniere manche", "Undo last round") + "##ovundo")) UndoLastRound();
        ImGui.SameLine();
        if (ImGui.SmallButton(L("Outils", "Tools") + "##ovtools")) _toolsVisible = !_toolsVisible;
        ImGui.TextDisabled("?");
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(T("net_disclaimer"));
        ImGui.SameLine();
        ImGui.TextColored(ColMuted, T("last_bet", _lastKnownBet));
        if (_config.LastKnownBankBalance.HasValue)
            ImGui.TextColored(ColInfo, T("bank_balance", _config.LastKnownBankBalance.Value.ToString("N0")));
    }

    private void DrawAntiCheatSection()
    {
        var dealerKey = CurrentDealerKey;
        if (!ImGui.CollapsingHeader(T("anti_cheat_header", dealerKey))) return;

        var dealerStats = GetOrCreateDealerStats(dealerKey);
        var cacheKey = (dealerKey, dealerStats.DealerUpHistory.Count, IsFr);
        if (_acCacheKey == null || !_acCacheKey.Value.Equals(cacheKey))
        {
            _acCacheValue = AnalyzeDealerBias(dealerStats); // recalcule seulement quand l'historique change
            _acCacheKey = cacheKey;
        }
        var (rounds, chiSquare, verdict, color) = _acCacheValue;

        ImGui.TextColored(color, verdict);
        ImGui.TextColored(ColMuted, T("rounds_recorded", rounds));
        if (rounds > 0)
            ImGui.TextColored(ColMuted, T("chi_square", chiSquare));
        ImGui.TextDisabled(T("anti_cheat_note"));

        var theo = TheoBust();
        if (ImGui.BeginTable("##bust", 4, ImGuiTableFlags.SizingStretchSame | ImGuiTableFlags.RowBg))
        {
            ImGui.TableSetupColumn(L("Carte", "Card"));
            ImGui.TableSetupColumn(L("Reel", "Real"));
            ImGui.TableSetupColumn(L("Theorique", "Expected"));
            ImGui.TableSetupColumn("n");
            ImGui.TableHeadersRow();
            foreach (var cat in new[] { "2", "3", "4", "5", "6", "7", "8", "9", "10", "A" })
            {
                if (!dealerStats.DealerRoundCount.TryGetValue(cat, out var total) || total < 5)
                    continue;
                dealerStats.DealerBustCount.TryGetValue(cat, out var busts);
                var observed = 100.0 * busts / total;
                var theoretical = theo.GetValueOrDefault(cat);
                var lineColor = Math.Abs(observed - theoretical) > 15 ? ColWarn : new V4(0.85f, 0.85f, 0.85f, 1f);
                ImGui.TableNextRow();
                ImGui.TableNextColumn(); ImGui.TextColored(lineColor, cat);
                ImGui.TableNextColumn(); ImGui.TextColored(lineColor, $"{observed:F0}%");
                ImGui.TableNextColumn(); ImGui.TextColored(lineColor, $"{theoretical:F0}%");
                ImGui.TableNextColumn(); ImGui.TextColored(ColMuted, total.ToString());
            }
            ImGui.EndTable();
        }
    }

    private void DrawToolsSection()
    {
        if (!ImGui.CollapsingHeader(L("Reglages et outils", "Settings and tools"))) return;

        var alpha = _config.OverlayAlpha;
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X * 0.55f);
        if (ImGui.SliderFloat(L("Opacite", "Opacity") + "##alpha", ref alpha, 0.3f, 1f, "%.2f")) { _config.OverlayAlpha = alpha; SaveConfig(); }
        var fs = _config.FontScale;
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X * 0.55f);
        if (ImGui.SliderFloat(L("Taille du texte", "Text size") + "##fs", ref fs, 0.8f, 1.6f, "%.2f")) { _config.FontScale = fs; SaveConfig(); }
        var lk = _config.LockWindow;
        if (ImGui.Checkbox(L("Verrouiller la fenetre (position et taille)", "Lock the window (position and size)") + "##lock", ref lk)) { _config.LockWindow = lk; SaveConfig(force: true); }

        ImGui.Spacing();
        var sab = _config.ShowActionButtons;
        if (ImGui.Checkbox(L("Boutons d'envoi dans le chat", "Chat send buttons") + "##sab", ref sab)) { _config.ShowActionButtons = sab; SaveConfig(force: true); }
        void TextSetting(string label, string id, Func<string> get, Action<string> set)
        {
            var v = get();
            ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X * 0.4f);
            if (ImGui.InputText(label + "##" + id, ref v, 32)) { set(v); SaveConfig(); }
        }
        TextSetting(L("Canal (prefixe)", "Channel (prefix)"), "pfx", () => _config.ChatPrefix, v => _config.ChatPrefix = v);
        TextSetting(L("Mot : tirer", "Word: hit"), "wh", () => _config.HitText, v => _config.HitText = v);
        TextSetting(L("Mot : rester", "Word: stand"), "ws", () => _config.StandText, v => _config.StandText = v);
        TextSetting(L("Mot : doubler", "Word: double"), "wd", () => _config.DoubleText, v => _config.DoubleText = v);
        TextSetting(L("Mot : split", "Word: split"), "wsp", () => _config.SplitText, v => _config.SplitText = v);

        ImGui.Spacing();
        if (ImGui.Button(T("export_button"))) ExportHistoryToCsv();
        if (_lastExportPath != null) ImGui.TextDisabled(T("last_export", _lastExportPath));
        if (ImGui.Button(T("export_session_button"))) ExportSessionSummary();
        if (_lastSessionExportPath != null) ImGui.TextDisabled(T("last_session_export", _lastSessionExportPath));

        // Zone dangereuse, separee du reste : chaque remise a zero demande une confirmation.
        Section(L("Zone dangereuse", "Danger zone"));
        var dealerKey = CurrentDealerKey;
        if (DangerButton(T("reset_history"), ref _confirmHistoryUtc))
        {
            var dealerStats = GetOrCreateDealerStats(dealerKey);
            dealerStats.DealerUpHistory.Clear();
            dealerStats.DealerBustCount.Clear();
            dealerStats.DealerRoundCount.Clear();
            _lastRecordedDealerValue = null;
            SaveConfig(force: true);
            Log.Information($"[BlackjackAdvisor] (anti-triche) Historique reinitialise pour \"{dealerKey}\" (y compris la sauvegarde persistante).");
        }
        if (DangerButton(T("reset_gil"), ref _confirmGilUtc))
        {
            _config.NetGil = 0;
            _config.BustCount = 0;
            _config.RoundsPlayed = 0;
            SaveConfig(force: true);
            Log.Information("[BlackjackAdvisor] Suivi gil reinitialise.");
        }
    }
}

internal enum AdviceKind
{
    Hit,
    Stand,
    Stand21OrMore,
    DoubleElseHit,
    DoubleElseStand,
    SplitRank,
    SurrenderElseHit,
}

internal static class BasicStrategy
{
    public static (AdviceKind kind, string? param) GetAdviceKind(int total, int dealerUpcard, bool isSoft, bool isPair = false, string? pairRank = null, bool allowSurrender = false)
    {
        if (isPair && pairRank != null)
        {
            var splitAdvice = PairAdvice(pairRank, dealerUpcard);
            if (splitAdvice != null)
                return (AdviceKind.SplitRank, pairRank);
        }

        if (allowSurrender && !isPair && !isSoft)
        {
            var surrenderAdvice = SurrenderAdvice(total, dealerUpcard);
            if (surrenderAdvice)
                return (AdviceKind.SurrenderElseHit, null);
        }

        if (total >= 21) return (AdviceKind.Stand21OrMore, null);

        if (isSoft)
            return SoftTotalAdvice(total, dealerUpcard);

        return HardTotalAdvice(total, dealerUpcard);
    }

    private static bool SurrenderAdvice(int total, int d)
    {
        if (total == 16 && (d == 9 || d == 10 || d == 11)) return true;
        if (total == 15 && d == 10) return true;
        return false;
    }

    private static bool? PairAdvice(string rank, int d)
    {
        var shouldSplit = rank switch
        {
            "A" => true,
            "10" => false,
            "9" => d != 7 && d != 10 && d != 11,
            "8" => true,
            "7" => d >= 2 && d <= 7,
            "6" => d >= 2 && d <= 6,
            "5" => false,
            "4" => d == 5 || d == 6,
            "3" or "2" => d >= 2 && d <= 7,
            _ => false,
        };
        return shouldSplit ? true : null;
    }

    private static (AdviceKind, string?) HardTotalAdvice(int total, int d)
    {
        if (total <= 8) return (AdviceKind.Hit, null);
        if (total == 9) return (d >= 3 && d <= 6) ? (AdviceKind.DoubleElseHit, null) : (AdviceKind.Hit, null);
        if (total == 10) return (d <= 9) ? (AdviceKind.DoubleElseHit, null) : (AdviceKind.Hit, null);
        if (total == 11) return (AdviceKind.DoubleElseHit, null);
        if (total == 12) return (d >= 4 && d <= 6) ? (AdviceKind.Stand, null) : (AdviceKind.Hit, null);
        if (total >= 13 && total <= 16) return (d >= 2 && d <= 6) ? (AdviceKind.Stand, null) : (AdviceKind.Hit, null);
        return (AdviceKind.Stand, null);
    }

    private static (AdviceKind, string?) SoftTotalAdvice(int total, int d)
    {
        switch (total)
        {
            case 13:
            case 14:
                return (d >= 5 && d <= 6) ? (AdviceKind.DoubleElseHit, null) : (AdviceKind.Hit, null);
            case 15:
            case 16:
                return (d >= 4 && d <= 6) ? (AdviceKind.DoubleElseHit, null) : (AdviceKind.Hit, null);
            case 17:
                return (d >= 3 && d <= 6) ? (AdviceKind.DoubleElseHit, null) : (AdviceKind.Hit, null);
            case 18:
                if (d >= 3 && d <= 6) return (AdviceKind.DoubleElseStand, null);
                if (d == 2 || d == 7 || d == 8) return (AdviceKind.Stand, null);
                return (AdviceKind.Hit, null);
            default:
                return (AdviceKind.Stand, null);
        }
    }
}