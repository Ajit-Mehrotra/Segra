using System.Text.RegularExpressions;

namespace Segra.Backend.Games.Peak
{
    internal abstract record PeakHudEvent;

    internal sealed record PeakHudVictory(string MatchedPhrase) : PeakHudEvent;

    internal sealed record PeakHudDefeat(string MatchedPhrase) : PeakHudEvent;

    internal sealed record PeakHudLocalDeath(string MatchedPhrase) : PeakHudEvent;

    internal sealed record PeakHudNotSpectating : PeakHudEvent;

    internal sealed record PeakHudBiomeTitle(string Biome) : PeakHudEvent;

    /// <summary>
    /// Classifies OCR text captured from PEAK's English HUD regions while a climb run is active.
    /// Strings match PEAK v3.2.0's official localization table (YOU PEAKED, YOU WIN, YOUR FRIENDS LEFT YOU TO DIE,
    /// SCOUTING REPORT, DEAD, SPECTATING:, and the 11 biome hero titles).
    /// </summary>
    internal static class PeakHudClassifier
    {
        private static readonly Regex VictoryRegex = new(
            @"\b(?:YOU\s+PEAK[E3F]D|YOU\s+W[I1L]N)\b",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex LeftToDieRegex = new(
            @"LEFT\s+YOU\s+TO\s+D[I1L]E",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex ScoutingReportRegex = new(
            @"SCOUT[I1L]NG\s+REPORT",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex DeadWordRegex = new(
            @"\bDEAD\b",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex SpectatingRegex = new(
            @"\bSPECTAT[I1L]NG\s*[:\w]",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex DayBannerRegex = new(
            @"\bDAY\s*\d+\b",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly (string Title, Regex Pattern)[] BiomeTitles =
        [
            BuildBiomePattern("THE CITADEL"),
            BuildBiomePattern("THE KILN"),
            BuildBiomePattern("TROPICS"),
            BuildBiomePattern("CALDERA"),
            BuildBiomePattern("ALPINE"),
            BuildBiomePattern("CITADEL"),
            BuildBiomePattern("SHORE"),
            BuildBiomePattern("ROOTS"),
            BuildBiomePattern("GLOOM"),
            BuildBiomePattern("NADIR"),
            BuildBiomePattern("MESA"),
            BuildBiomePattern("KILN"),
            BuildBiomePattern("THE PEAK"),
            BuildBiomePattern("PEAK"),
        ];

        private static (string Title, Regex Pattern) BuildBiomePattern(string title) =>
            (title, new Regex($@"(?:^|[^A-Za-z]){Regex.Escape(title)}(?:$|[^A-Za-z])", RegexOptions.Compiled | RegexOptions.IgnoreCase));

        /// <summary>
        /// Evaluates the upper/center banner region for End Screen Victory/Defeat or Biome Hero Title banners.
        /// </summary>
        public static PeakHudEvent? ClassifyCenterBanner(string? ocrText, bool inEndScreen)
        {
            if (string.IsNullOrWhiteSpace(ocrText))
                return null;

            string text = NormalizeWhitespace(ocrText);

            var win = VictoryRegex.Match(text);
            if (win.Success)
                return new PeakHudVictory(win.Value);

            var left = LeftToDieRegex.Match(text);
            if (left.Success)
                return new PeakHudDefeat(left.Value);

            bool hasScoutingReport = ScoutingReportRegex.IsMatch(text);
            if ((inEndScreen || hasScoutingReport) && DeadWordRegex.IsMatch(text))
                return new PeakHudDefeat("SCOUTING REPORT / DEAD");

            // Ignore biome matching when on the end screen (end screen mentions badges/biomes)
            if (inEndScreen || hasScoutingReport)
                return null;

            // Check for big biome hero title banner (e.g. "TROPICS", "DAY 2 ROOTS", "THE KILN", "THE PEAK")
            // Guard against badge descriptions / tooltips by requiring concise banner text
            // (<= 32 chars total or accompanied by "DAY N") and rejecting badge/climbing copy.
            if (text.Contains("BADGE", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("CLIMB", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("ESCAPE", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("SUMMIT", StringComparison.OrdinalIgnoreCase))
                return null;

            bool hasDayPrefix = DayBannerRegex.IsMatch(text);
            if (text.Length <= 32 || hasDayPrefix)
            {
                foreach (var (title, pattern) in BiomeTitles)
                {
                    if (!pattern.IsMatch(text))
                        continue;

                    // Avoid false-matching standalone "PEAK" inside longer sentences unless clean banner
                    if (title == "PEAK" && !hasDayPrefix && !text.Equals("PEAK", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var canonical = PeakLogParser.NormalizeBiome(title);
                    if (canonical != null)
                        return new PeakHudBiomeTitle(canonical);
                }
            }

            return null;
        }

        /// <summary>
        /// Evaluates the spectate / death status region (bottom-center HUD) to detect when the local
        /// player dies and enters spectator mode in multiplayer, or has returned to alive gameplay.
        /// </summary>
        public static PeakHudEvent? ClassifySpectateBanner(string? ocrText, bool currentlyDead)
        {
            if (string.IsNullOrWhiteSpace(ocrText))
                return currentlyDead ? new PeakHudNotSpectating() : null;

            string text = NormalizeWhitespace(ocrText);

            var spec = SpectatingRegex.Match(text);
            if (spec.Success)
                return new PeakHudLocalDeath(spec.Value);

            if (text.Contains("YOU DIED", StringComparison.OrdinalIgnoreCase))
                return new PeakHudLocalDeath("YOU DIED");

            if (currentlyDead && !DeadWordRegex.IsMatch(text))
                return new PeakHudNotSpectating();

            return null;
        }

        private static string NormalizeWhitespace(string input) =>
            Regex.Replace(input.Trim(), @"\s+", " ");
    }
}
