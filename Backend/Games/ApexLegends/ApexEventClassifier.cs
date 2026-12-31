using System.Text.RegularExpressions;
using Segra.Backend.Core.Models;

namespace Segra.Backend.Games.ApexLegends
{
    internal enum ApexSceneKind
    {
        Other,
        Lobby,
        PreMatch,
        InMatch,
        MatchSummary
    }

    internal sealed record ApexDetectedEvent(
        BookmarkType Type,
        BookmarkSubtype? Subtype,
        string TargetKey,
        string MatchedPhrase);

    /// <summary>
    /// Pure text classifier for Apex Legends HUD scenes and combat banners.
    /// Enforces strict token-boundary / multi-word phrase matching and explicit exclusion ordering
    /// so assists, self-deaths, and menus never misclassify as kills or knockdowns.
    /// </summary>
    internal static class ApexEventClassifier
    {
        // Lobby top navigation bar tabs (at least 2 tabs must appear together)
        private static readonly string[] LobbyNavTabs =
            ["PLAY", "LEGENDS", "LEGEND LOCKER", "LOADOUT", "STORE", "BATTLE PASS", "PASSES", "CHALLENGES", "CLUB", "SEASON"];

        private static readonly Regex RingTimerRegex = new(
            @"\b(?:RING|ROUND\s*[1-9]|CLOSING\s+IN|NEXT\s+RING)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex SquadsOrPlayersRegex = new(
            @"\b(?:SQUADS\s+LEFT|PLAYERS\s+LEFT|REMAINING)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex KnockedDownRegex = new(
            @"\bKNOCKED\s+DOWN\b|\bKNOCKDOWN\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex EliminatedRegex = new(
            @"\bELIMINATED\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex SquadWipeRegex = new(
            @"\bSQUAD\s+WIPE\b|\bWHOLE\s+SQUAD\b|\bSQUAD\s+WIPED\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex AssistRegex = new(
            @"(?:^|[\s,\[(\.])?[A-Z]?ASSIST\s*,|\bASSIST\b|\bELIMINATION\s+ASSIST\b|\bKNOCKDOWN\s+ASSIST\b|\bPARTICIPATION\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex SelfDeathBannerRegex = new(
            @"\bYOU\s+WERE\s+(?:ELIMINATED|KILLED)\b|\bSQUAD\s+ELIMINATED\b|\bDEATH\s+RECAP\b|\bKILLED\s+BY\b|\bGAME\s+OVER\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex SelfKnockedRegex = new(
            @"\bYOU\s+WERE\s+KNOCKED\b|\bBEEN\s+KNOCKED\b|\bREVIVE\s+ME\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex ChampionRegex = new(
            @"\bYOU\s+ARE\s+THE\s+CHAMPION\b|\bAPEX\s+CHAMPIONS?\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex PreMatchRegex = new(
            @"\bYOUR\s+SQUAD\b|\bCHAMPION\s+SQUAD\b|\bSELECT\s+(?:A\s+)?LEGEND\b|\bDROPMASTER\b|\bTHIS\s+IS\s+YOUR\s+CHAMPION\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex MatchSummaryRegex = new(
            @"\bMATCH\s+SUMMARY\b|\bSQUAD\s+PLACED\b|\bRETURN\s+TO\s+LOBBY\b|\bDAMAGE\s+DEALT\b|\bSURVIVAL\s+TIME\b|\bREQUEUE\s+(?:WITH\s+SQUAD|PARTY)\b|\b(?:RANKED|LIVE)\s+SUMMARY\b|\bRANKED\s+LIVE\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex DeathRecapSummaryRegex = new(
            @"\bDEATH\s+RECAP\b.*\b(?:SUMMARY|SUMMAR\w|EXPERIENCE|RANKED|PASSES)\b|\b(?:SUMMARY|EXPERIENCE|RANKED)\b.*\bDEATH\s+RECAP\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex LobbyReadyRegex = new(
            @"\bREADY\b|\bMODE\s*SELECT\b|\bMATCHMAKING\b|\bSTARTING\s+SERVER\b|\bPLAYERS\s+IN\s+QUEUE\b|\bPARTY\s+NOT\s+READY\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // Settings / pause / post-match RP explanation menus that should never trigger combat events or lobby transitions
        private static readonly Regex SettingsNoiseRegex = new(
            @"\bSETTINGS\b|\bGAMEPLAY\b|\bKEYBINDS\b|\bMOUSE\s*/\s*KEYBOARD\b|\bCONTROLLER\b|\bVIDEO\b|\bAUDIO\b|\bGRAPHICS\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex CombatNoiseRegex = new(
            @"\bFLAT\s+RP\b|\bPLACEMENT\b|\bRANKED\s+POINTS\b|\bREQUEUE\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>
        /// Classifies the current Apex Legends screen from scene OCR regions plus fast pixel HUD checks.
        /// </summary>
        public static ApexSceneKind ClassifyScene(
            string? topNavText,
            string? readyAreaText,
            string? centerBannerText,
            string? topLeftHudText,
            bool hasInMatchHudPixels)
        {
            string topNav = Normalize(topNavText);
            string ready = Normalize(readyAreaText);
            string center = Normalize(centerBannerText);
            string topLeft = Normalize(topLeftHudText);

            // Settings / pause menus stay neutral so opening settings mid-match doesn't end the match
            if (SettingsNoiseRegex.IsMatch(topNav) && !HasLobbyNavTabs(topNav))
                return ApexSceneKind.Other;

            // Match Summary / post-match spectator screen clearly indicates the player's squad is out
            if (MatchSummaryRegex.IsMatch(topNav) || MatchSummaryRegex.IsMatch(center) || DeathRecapSummaryRegex.IsMatch(center))
                return ApexSceneKind.MatchSummary;

            // Lobby requires the distinct top nav tabs ("PLAY" + another tab) or nav tab + Ready button
            bool lobbyTabs = HasLobbyNavTabs(topNav);
            bool hasReady = LobbyReadyRegex.IsMatch(ready);
            if (lobbyTabs || (hasReady && topNav.Contains("PLAY", StringComparison.OrdinalIgnoreCase)))
                return ApexSceneKind.Lobby;

            // Pre-match screens: Legend select, Your Squad, Champion Squad
            if (PreMatchRegex.IsMatch(center) || PreMatchRegex.IsMatch(topNav))
                return ApexSceneKind.PreMatch;

            // In-match confirmation: either live HUD pixel structure or Ring/Round/Squads HUD text
            if (hasInMatchHudPixels || RingTimerRegex.IsMatch(topLeft) || SquadsOrPlayersRegex.IsMatch(topNav))
                return ApexSceneKind.InMatch;

            return ApexSceneKind.Other;
        }

        /// <summary>
        /// Classifies center-bottom combat notification text (only called while actively In-Match).
        /// </summary>
        public static ApexDetectedEvent? ClassifyCombatBanner(string? rawText)
        {
            string text = Normalize(rawText);
            if (text.Length < 5)
                return null;

            // Ignore settings/menu/Ranked-RP bleed or self-status prompts
            if (SettingsNoiseRegex.IsMatch(text) || CombatNoiseRegex.IsMatch(text) || SelfDeathBannerRegex.IsMatch(text) || SelfKnockedRegex.IsMatch(text))
                return null;

            // 1. Check Assist BEFORE Kill/Knockdown so "ASSIST ELIMINATION" or "KNOCKDOWN ASSIST" is never misclassified
            var assistMatch = AssistRegex.Match(text);
            if (assistMatch.Success)
            {
                string target = ExtractTargetKey(text, assistMatch.Index + assistMatch.Length);
                return new ApexDetectedEvent(BookmarkType.Assist, null, target, assistMatch.Value);
            }

            // 2. Squad Wipe
            var wipeMatch = SquadWipeRegex.Match(text);
            if (wipeMatch.Success)
            {
                string target = ExtractTargetKey(text, wipeMatch.Index + wipeMatch.Length);
                return new ApexDetectedEvent(BookmarkType.Kill, BookmarkSubtype.SquadWipe, target, wipeMatch.Value);
            }

            // 3. Elimination (Kill)
            var elimMatch = EliminatedRegex.Match(text);
            if (elimMatch.Success)
            {
                string target = ExtractTargetKey(text, elimMatch.Index + elimMatch.Length);
                return new ApexDetectedEvent(BookmarkType.Kill, null, target, elimMatch.Value);
            }

            // 4. Knockdown
            var knockMatch = KnockedDownRegex.Match(text);
            if (knockMatch.Success)
            {
                string target = ExtractTargetKey(text, knockMatch.Index + knockMatch.Length);
                return new ApexDetectedEvent(BookmarkType.Knockdown, null, target, knockMatch.Value);
            }

            return null;
        }

        /// <summary>
        /// Classifies upper-center / full-banner announcements (Victory / Squad Eliminated / Death).
        /// </summary>
        public static ApexDetectedEvent? ClassifyCenterBanner(string? rawText)
        {
            string text = Normalize(rawText);
            if (text.Length < 6)
                return null;

            if (ChampionRegex.IsMatch(text))
                return new ApexDetectedEvent(BookmarkType.Victory, BookmarkSubtype.Champion, "CHAMPION", "YOU ARE THE CHAMPION");

            var deathMatch = SelfDeathBannerRegex.Match(text);
            if (deathMatch.Success)
                return new ApexDetectedEvent(BookmarkType.Death, null, "DEATH", deathMatch.Value);

            return null;
        }

        /// <summary>
        /// Returns a match result when the center banner announces a match outcome.
        /// </summary>
        public static MatchResult? ClassifyMatchOutcome(string? rawText)
        {
            string text = Normalize(rawText);
            if (string.IsNullOrEmpty(text))
                return null;

            if (ChampionRegex.IsMatch(text))
                return MatchResult.Win;

            if (text.Contains("SQUAD ELIMINATED", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("GAME OVER", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("DEFEAT", StringComparison.OrdinalIgnoreCase) ||
                DeathRecapSummaryRegex.IsMatch(text))
                return MatchResult.Loss;

            return null;
        }

        private static bool HasLobbyNavTabs(string topNav)
        {
            if (string.IsNullOrEmpty(topNav))
                return false;

            int matched = 0;
            foreach (var tab in LobbyNavTabs)
            {
                if (Regex.IsMatch(topNav, $@"\b{Regex.Escape(tab)}\b", RegexOptions.IgnoreCase))
                    matched++;
            }
            return matched >= 2;
        }

        private static string Normalize(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return string.Empty;

            return Regex.Replace(raw.Trim(), @"\s+", " ");
        }

        private static string ExtractTargetKey(string text, int afterIndex)
        {
            if (afterIndex >= text.Length)
                return string.Empty;

            var tail = text[afterIndex..].Trim();
            // Strip "+ 150 ... DAMAGE INFLICTED" / "+100 XP" score & damage sub-lines that vary across OCR frames
            tail = Regex.Replace(tail, @"\s*\+\s*\d+.*$", "", RegexOptions.IgnoreCase).Trim();
            tail = Regex.Replace(tail, @"(?:^|\s)\d+\s*(?:XP|DAMAGE\b.*)$", "", RegexOptions.IgnoreCase).Trim();
            tail = Regex.Replace(tail, @"\bDAMAGE\s+INFLICT\w*.*$", "", RegexOptions.IgnoreCase).Trim();
            tail = Regex.Replace(tail, @"^\d+(?:\s+\d+)*$", "", RegexOptions.IgnoreCase).Trim();
            // Keep alphanumeric tokens of the enemy name for dedup comparison
            tail = Regex.Replace(tail, @"[^A-Za-z0-9_]", "").ToUpperInvariant();
            return tail.Length > 24 ? tail[..24] : tail;
        }
    }

    /// <summary>
    /// Deduplicates Apex Legends combat banners across 250 ms OCR polls.
    /// Keeps long-lived banners from firing multiple times while allowing rapid back-to-back
    /// eliminations/knockdowns on distinct targets to each fire cleanly.
    /// </summary>
    internal sealed class ApexEventTracker
    {
        private static readonly TimeSpan SameTargetCooldown = TimeSpan.FromSeconds(4.5);
        private static readonly TimeSpan DistinctTargetMinGap = TimeSpan.FromSeconds(0.9);
        private static readonly TimeSpan DeathCooldown = TimeSpan.FromSeconds(12);
        private static readonly TimeSpan VictoryCooldown = TimeSpan.FromSeconds(30);

        private sealed class LastSeen
        {
            public DateTime FirstSeen;
            public DateTime LastVisible;
            public string TargetKey = string.Empty;
        }

        private readonly Dictionary<BookmarkType, LastSeen> _recent = new();

        public bool TryAccept(ApexDetectedEvent ev, DateTime now)
        {
            TimeSpan cooldown = ev.Type switch
            {
                BookmarkType.Victory => VictoryCooldown,
                BookmarkType.Death => DeathCooldown,
                _ => SameTargetCooldown
            };

            if (_recent.TryGetValue(ev.Type, out var prev))
            {
                bool sameTarget = IsSameTarget(prev.TargetKey, ev.TargetKey);
                if (sameTarget && now - prev.LastVisible < cooldown)
                {
                    // Same banner still visible on screen: extend visibility window without re-firing
                    prev.LastVisible = now;
                    return false;
                }

                if (!sameTarget && now - prev.FirstSeen < DistinctTargetMinGap)
                {
                    // Guard against single-frame OCR garbling the enemy name into a "different" target
                    prev.LastVisible = now;
                    return false;
                }
            }

            _recent[ev.Type] = new LastSeen
            {
                FirstSeen = now,
                LastVisible = now,
                TargetKey = ev.TargetKey
            };
            return true;
        }

        public void Reset() => _recent.Clear();

        private static bool IsSameTarget(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b))
                return true;

            if (a.Equals(b, StringComparison.OrdinalIgnoreCase))
                return true;

            // Distinguishable numbered names like PLAYER1 vs PLAYER2 are different enemies
            if (char.IsDigit(a[^1]) && char.IsDigit(b[^1]) && a[^1] != b[^1])
                return false;

            int minLen = Math.Min(a.Length, b.Length);
            if (minLen >= 5 && (a.Contains(b, StringComparison.OrdinalIgnoreCase) || b.Contains(a, StringComparison.OrdinalIgnoreCase)))
                return true;

            int maxDist = minLen >= 10 ? 2 : minLen >= 6 ? 1 : 0;
            return maxDist > 0 && Levenshtein(a, b) <= maxDist;
        }

        private static int Levenshtein(string s, string t)
        {
            int n = s.Length, m = t.Length;
            var prev = new int[m + 1];
            var curr = new int[m + 1];
            for (int j = 0; j <= m; j++) prev[j] = j;
            for (int i = 1; i <= n; i++)
            {
                curr[0] = i;
                for (int j = 1; j <= m; j++)
                {
                    int cost = s[i - 1] == t[j - 1] ? 0 : 1;
                    curr[j] = Math.Min(Math.Min(prev[j] + 1, curr[j - 1] + 1), prev[j - 1] + cost);
                }
                (prev, curr) = (curr, prev);
            }
            return prev[m];
        }
    }
}
