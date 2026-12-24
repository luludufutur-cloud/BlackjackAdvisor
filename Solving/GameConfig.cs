using System;
using System.Collections.Generic;
using System.Linq;
namespace BlackjackAdvisor.Solving;

/// <summary>
/// How surrender is offered. Maps to the "Surrender mode" dropdown.
/// </summary>
public enum SurrenderMode
{
    None,
    /// <summary>Forfeit half the bet BEFORE the dealer's blackjack is resolved (escapes a dealer BJ for half).</summary>
    Early,
    /// <summary>Forfeit half only when the dealer does NOT have blackjack; a dealer BJ takes the full bet.</summary>
    Late
}

/// <summary>
/// Whether a player's 777 (three 7s = 21) beats a dealer 21. Maps to the three radio buttons.
/// "blackjack" here means any dealer 21; "natural" = the dealer's two-card blackjack.
/// </summary>
public enum SevenSevenVsBlackjack
{
    /// <summary>777 never beats a dealer 21 (push vs a non-natural 21, loss vs a natural BJ).</summary>
    DoesNot,
    /// <summary>777 beats a dealer's multi-card 21, but still loses to a two-card natural blackjack.</summary>
    BeatsOnlyNonNatural,
    /// <summary>777 beats any dealer 21, including a natural blackjack.</summary>
    BeatsAny
}

/// <summary>
/// Every rule knob from the Game Rules screen. One instance fully describes a table; the solver
/// is a pure function of this config, so you can sweep configurations and re-solve.
///
/// Modelling decisions (locked with the user):
///  - Infinite deck (cards drawn with replacement).
///  - No-peek / European (ENHC): the dealer takes the second card only AFTER the player finishes,
///    so a dealer blackjack beats the full wager including money added by doubling and splitting.
///  - Payment rates are TOTAL-return multipliers: a win returns bet * rate (Normal 2.0 = even money,
///    Blackjack 2.5 = net +1.5x). A push returns the bet (net 0).
/// </summary>
[Serializable]
public sealed class GameConfig
{
    // ----- Payouts (total-return multipliers) -----
    public double NormalPayRate = 2.0;        // "Normal win payment rate"
    public double BlackjackPayRate = 2.5;     // "Blackjack payment rate"
    public double SevenSevenPayRate = 2.0;    // "777 payment rate"

    // ----- Splitting -----
    public int MaxSplits = 3;                 // "Maximum number of times a player can use split"
    public bool RequireSplitExactMatch = false; // "Require split cards to be exact match" (not modelled: infinite deck treats all tens as one value)
    public bool AllowHitOnSplitAces = false;  // "Allow hit on split aces"
    public bool AllowResplitAces = true;      // (no dedicated toggle; resplit allowed up to MaxSplits)

    // ----- Doubling -----
    public bool EnableDoubleDowns = true;     // "Enable Double Downs"
    public bool EnableDoubleOnSplits = true;  // "Enable double downs on splits"
    public bool TieOnDoubleReturnsHalf = false; // "Tie on double down returns only half of total bet"

    // ----- Blackjack handling -----
    public bool PlayerBlackjackBeatsDealerBlackjack = false; // "Player's blackjack beats dealer's blackjack"

    // ----- Dealer drawing rule -----
    public int DealerStandHard = 17;          // "Score for dealer to stand on"
    public bool DealerAllowSoftStand = true;  // "Allow soft" checkbox
    public int DealerStandSoft = 17;          // "Soft score for dealer to stand on"

    // ----- 5+ card rules -----
    public bool Win5PlusUsesBlackjackPayout = false; // "Win with 5+ cards uses blackjack payout"
    public bool FiveCardCharlie = false;      // "Player with 5+ cards auto-wins if not busted unless dealer has BJ"

    // ----- Surrender -----
    public SurrenderMode Surrender = SurrenderMode.Early; // "Surrender mode"
    public bool AllowSurrenderOnSplits = false; // "Allow surrender on splits"

    // ----- 777 special handling -----
    public bool Enable777 = false;            // "Enable special handling of blackjack with 3x 7 cards"
    public SevenSevenVsBlackjack SevenSevenVsBj = SevenSevenVsBlackjack.DoesNot; // radio group

    // Convenience: the exact ruleset shown in the screenshot (selected/checked state).
    public static GameConfig Screenshot() => new GameConfig
    {
        NormalPayRate = 2.0,
        BlackjackPayRate = 2.5,
        SevenSevenPayRate = 2.0,
        MaxSplits = 3,
        RequireSplitExactMatch = false,
        AllowHitOnSplitAces = false,
        EnableDoubleDowns = true,
        EnableDoubleOnSplits = true,
        TieOnDoubleReturnsHalf = false,
        PlayerBlackjackBeatsDealerBlackjack = false,
        DealerStandHard = 17,
        DealerAllowSoftStand = true,
        DealerStandSoft = 17,
        Win5PlusUsesBlackjackPayout = false,
        FiveCardCharlie = false,
        Surrender = SurrenderMode.Early,
        AllowSurrenderOnSplits = false,
        Enable777 = false,
        SevenSevenVsBj = SevenSevenVsBlackjack.DoesNot,
    };
}
