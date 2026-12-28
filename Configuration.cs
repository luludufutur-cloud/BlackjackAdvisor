using System;
using System.Collections.Generic;
using Dalamud.Configuration;

namespace BlackjackAdvisor;

// Une entree d'historique de la carte visible du croupier, avec horodatage (utile pour
// l'export CSV et pour eventuellement analyser des tendances dans le temps plus tard).
[Serializable]
public class DealerCardRecord
{
    public string When { get; set; } = "";       // format ISO 8601 (DateTime.ToString("o"))
    public string Category { get; set; } = "";    // "2".."9", "10" (regroupe 10/J/Q/K), "A"
}

// Statistiques anti-triche pour UN croupier donne (identifie par son nom de persona).
// Chaque croupier a son propre historique : melanger les croupiers rendrait le test
// statistique inutile (un croupier honnete + un croupier malhonnete se moyennent).
[Serializable]
public class DealerStats
{
    public List<DealerCardRecord> DealerUpHistory { get; set; } = new();
    public Dictionary<string, int> DealerRoundCount { get; set; } = new();
    public Dictionary<string, int> DealerBustCount { get; set; } = new();
}

// Une manche (ou main) enregistree dans le journal : montant signe en gil.
[Serializable]
public class RoundLogEntry
{
    public DateTime Time { get; set; } = DateTime.Now;
    public long Amount { get; set; }                  // + gain / - perte
    public string Kind { get; set; } = "hand";        // "hand" (manche) ou "adjust" (depot/retrait, hors stats)
    public string Outcome { get; set; } = "";         // win, loss, bust, push, blackjack, manual
    public string Dealer { get; set; } = "";
}

// Session terminee (historique).
[Serializable]
public class SessionRecord
{
    public DateTime Start { get; set; }
    public DateTime End { get; set; }
    public long Net { get; set; }
    public long Adjustments { get; set; }
    public int Rounds { get; set; }
    public int Wins { get; set; }
    public int Losses { get; set; }
    public long BiggestWin { get; set; }
    public long BiggestLoss { get; set; }
}

// Motifs de detection du chat, modifiables dans l'interface (regex .NET, insensibles a la casse).
[Serializable]
public class ChatPatterns
{
    public string PromptWords { get; set; } = "hit, stand";                       // mots qui marquent "c'est a toi de jouer"
    public string TurnPattern { get; set; } = @"(?<name>[^=\[\]<>]+?)['\u2019]s\s+turn\b";   // bandeau de tour, groupe "name"
    public string DealerHandPattern { get; set; } = @"['\u2019]s\s+hand\b";       // debut de la main du croupier dans une ligne
    public string WinLabel { get; set; } = "Win";
    public string LoseLabel { get; set; } = "Lose";
    public string PushLabel { get; set; } = "Push";
}

// Sauvegarde persistante entre les sessions (fichier JSON gere par Dalamud, stocke dans le
// dossier de config du plug-in). C'est ce qui permet a l'analyse anti-triche de s'affiner
// jour apres jour au lieu de repartir de zero a chaque relance du jeu.
[Serializable]
public class Configuration : IPluginConfiguration
{
    // Version 1 = historique anti-triche global (bug, tous croupiers melanges).
    // Version 2 = historique anti-triche par croupier (DealerStatsByName).
    // Version 3 = cles DealerStatsByName normalisees (fusion des variantes d'un meme croupier
    // dont le nom etait parfois decore de glyphes d'icone dans le chat).
    public int Version { get; set; } = 3;

    // Anti-triche : historique par croupier, cle = nom de persona du croupier (ou "?" si le
    // nom n'a pas pu etre determine). Cumule entre sessions, par croupier.
    public Dictionary<string, DealerStats> DealerStatsByName { get; set; } = new();

    // ===== Champs legacy (v1, cumul global tous croupiers confondus) =====
    // Conserves uniquement pour permettre la migration automatique vers DealerStatsByName au
    // premier chargement apres mise a jour (voir Plugin.MigrateLegacyDealerStats). Plus
    // alimentes depuis la v2 : ne pas les utiliser ailleurs que dans la migration.
    public List<DealerCardRecord> DealerUpHistory { get; set; } = new();
    public Dictionary<string, int> DealerRoundCount { get; set; } = new();
    public Dictionary<string, int> DealerBustCount { get; set; } = new();

    // Position/taille de la fenetre de l'overlay, memorisees entre les sessions. -1 = pas
    // encore definie (l'overlay choisira un emplacement par defaut au premier lancement).
    public float WindowPosX { get; set; } = -1;
    public float WindowPosY { get; set; } = -1;
    public float WindowSizeX { get; set; } = 300;
    public float WindowSizeY { get; set; } = 360;

    public bool OverlayVisible { get; set; } = true;

    // Reglages d'affichage de l'overlay.
    public float OverlayAlpha { get; set; } = 0.92f;   // opacite du fond (0.3 - 1)
    public float FontScale { get; set; } = 1.0f;       // taille du texte (0.8 - 1.6)
    public bool LockWindow { get; set; } = false;      // verrouille position et taille

    // Suivi des gils, cumule entre les sessions. NetGil = somme des gains moins les mises
    // perdues (bust/loss). Hypothese sur "amount" dans les messages de resultat : c'est le
    // PROFIT gagne (pas le total rendu) - deduit du fait qu'un gain normal (non blackjack)
    // affiche le meme montant que la mise placee. A confirmer/corriger si l'usage montre le
    // contraire.
    public long NetGil { get; set; } = 0;
    public int BustCount { get; set; } = 0;
    public int RoundsPlayed { get; set; } = 0;

    // Solde bancaire reel le plus recemment connu (via un message "bank balance of X gil"),
    // bien plus fiable que l'estimation NetGil deduite des lignes de resultat.
    public long? LastKnownBankBalance { get; set; } = null;

    // Boutons d'envoi dans le chat (un clic = une commande). Le prefixe choisit le canal (/p = groupe).
    public bool ShowActionButtons { get; set; } = true;
    public string ChatPrefix { get; set; } = "/p ";
    public string HitText { get; set; } = "hit";
    public string StandText { get; set; } = "stand";
    public string DoubleText { get; set; } = "dd";
    public string SplitText { get; set; } = "split";

    // Journal des manches (annulable), sessions, mode du suivi de banque : "auto", "confirm" ou "off".
    public List<RoundLogEntry> RoundLog { get; set; } = new();
    public DateTime SessionStart { get; set; } = DateTime.MinValue;
    public List<SessionRecord> Sessions { get; set; } = new();
    public string BankMode { get; set; } = "auto";
    public ChatPatterns Patterns { get; set; } = new();

    // Simulation
    // Table manuelle (blackjack integre a GrabbySlappy : regles lues a l'ecran, le reste a verifier)
    public bool ManBj32 { get; set; } = true;          // blackjack paye 3:2 (imprime sur la table)
    public bool ManCharlie { get; set; } = true;       // "5 cards win"
    public bool ManSoftStand { get; set; } = true;     // le croupier reste sur 17 mou (a verifier)
    public bool ManDouble { get; set; } = true;        // double autorise (a verifier)
    public bool ManDoubleSplit { get; set; } = true;   // double apres split (a verifier)
    public int ManMaxSplits { get; set; } = 3;         // splits max (a verifier)
    public bool ManSurrender { get; set; } = false;    // abandon (a verifier)

    public string SimBet { get; set; } = "500k";
    public string SimBank { get; set; } = "5m";
    public int SimRounds { get; set; } = 100000;
    public bool SimStopOnRuin { get; set; } = true;

    // Langue de l'interface : "fr" ou "en".
    public string Language { get; set; } = "fr";
}
