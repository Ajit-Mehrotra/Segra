using System.Text.RegularExpressions;
using Segra.Backend.Core.Models;

namespace Segra.Backend.Games.Peak
{
    internal abstract record PeakSessionAction;

    internal sealed record PeakRunStarted(string Map, string Mode) : PeakSessionAction;

    internal sealed record PeakRunUpdated(string? Map, string? Mode, MatchResult? Result, int Deaths) : PeakSessionAction;

    internal sealed record PeakRunEnded(string? Map, string? Mode, MatchResult? Result, int Deaths, bool Finished) : PeakSessionAction;

    internal sealed record PeakBookmarkAction(
        string EventKey,
        BookmarkType Type,
        BookmarkSubtype? Subtype,
        string Reason
    ) : PeakSessionAction;

    internal sealed record PeakEndScreenOpened : PeakSessionAction;

    internal sealed record PeakIgnoredLobbyObserved : PeakSessionAction;

    /// <summary>
    /// Pure, cross-platform state machine and parser for PEAK's Unity Player.log (compatible with both
    /// v3.2+ and legacy v1.5x log output) plus HUD-confirmed events (death, victory, defeat, biome titles).
    /// Keeps all run-splitting, biome normalization, deduplication, and debounce logic 100% unit-testable.
    /// </summary>
    internal sealed class PeakLogParser
    {
        private static readonly TimeSpan PassOutCooldown = TimeSpan.FromSeconds(8);
        private static readonly TimeSpan ReviveCooldown = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan FallCooldown = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan DeathLogDuplicateWindow = TimeSpan.FromSeconds(1.5);
        private static readonly TimeSpan SpawnFallGraceWindow = TimeSpan.FromSeconds(12);
        private static readonly TimeSpan LocalDeathCooldown = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan ScoutmasterCooldown = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan LevelLoadDedupeWindow = TimeSpan.FromSeconds(15);
        private const int ConsecutiveAlivePollsRequired = 3;
        private const double MinBigFallSeconds = 2.5;

        private static readonly Regex SceneStartRegex = new(
            @"^Network Connector is starting in scene:\s*(?<scene>[^.\r\n]+)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex PhotonLoadLevelRegex = new(
            @"^(?:PHOTON:\s*Loading Level:|Begin scene load RPC:)\s*(?<scene>[^\s.\r\n]+)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex SpawnMyselfRegex = new(
            @"^Spawning myself \((?<name>.+?)\s*\[[^\]]+\]\)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex LegacyPlayerDataRegex = new(
            @"^Setting Player Data for:\s*(?<name>.+)$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex CampfireSaveRegex = new(
            @"^Save data created for campfire before\s+(?<biome>.+?)\s+with\s+\d+\s+players' data",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex JumpSegmentRegex = new(
            @"^Jumping from\s+(?<from>.+?)\s+to\s+(?<to>.+?)\.\s*New segment index:",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex HeroTitleRegex = new(
            @"^(?:Set hero title:|Checking achievement\.\s*We just reached:)\s*(?<biome>.+)$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex CharacterDiedRegex = new(
            @"^Character \[(?<name>.+?)\s*:\s*\d+\]\s+died\b",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex FallRegex = new(
            @"^I fell for\s+(?<sec>\d+(?:\.\d+)?)\s+seconds?\b",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex LegacyAchievementRegex = new(
            @"^EARNED ACHIEVEMENT:\s*(?<badge>.+)$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex PlayerLogMessageRegex = new(
            @"^Message sent to player log:\s*(?<msg>.+)$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex RichTextTagRegex = new(
            @"<[^>]+>",
            RegexOptions.Compiled);

        private static readonly Regex QuickSaveLevelRegex = new(
            @"^Got QuickSave Level Index\s+(?<idx>\d+)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly (string Key, string Canonical, Regex BoundaryRegex)[] KnownBiomes =
        [
            BuildBiome("THE CITADEL", "The Citadel"),
            BuildBiome("THE KILN", "The Kiln"),
            BuildBiome("SHORE", "Shore"),
            BuildBiome("TROPICS", "Tropics"),
            BuildBiome("ROOTS", "Roots"),
            BuildBiome("ALPINE", "Alpine"),
            BuildBiome("MESA", "Mesa"),
            BuildBiome("CALDERA", "Caldera"),
            BuildBiome("KILN", "The Kiln"),
            BuildBiome("GLOOM", "Gloom"),
            BuildBiome("CITADEL", "The Citadel"),
            BuildBiome("NADIR", "Nadir"),
            BuildBiome("PEAK", "Peak"),
        ];

        private static (string Key, string Canonical, Regex BoundaryRegex) BuildBiome(string key, string canonical) =>
            (key, canonical, new Regex($@"(?:^|[^A-Za-z]){Regex.Escape(key)}(?:$|[^A-Za-z])", RegexOptions.Compiled | RegexOptions.IgnoreCase));

        private readonly Func<string, bool> _isEventEnabled;

        private string? _currentScene;
        private string? _localPlayerName;
        private bool _inRun;
        private bool _inEndScreen;
        private bool _victoryRecorded;
        private bool _localPlayerCurrentlyDead;
        private bool _sceneLoadedConfirmed;
        private bool _awaitingInitialSceneName;
        private int _consecutiveNonSpectatingPolls;
        private int _runGeneration;
        private string _currentMap = "Shore";
        private string _currentMode = "Expedition";
        private MatchResult? _currentResult;
        private int _deaths;

        private DateTime _runStartedAt = DateTime.MinValue;
        private DateTime _lastCharacterDiedAt = DateTime.MinValue;
        private DateTime _lastLocalDeathAt = DateTime.MinValue;
        private DateTime _lastPassOutAt = DateTime.MinValue;
        private DateTime _lastReviveAt = DateTime.MinValue;
        private DateTime _lastFallAt = DateTime.MinValue;
        private DateTime _lastScoutmasterAt = DateTime.MinValue;

        private readonly HashSet<string> _visitedBiomes = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _bookmarkedBiomes = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _earnedBadges = new(StringComparer.OrdinalIgnoreCase);

        public PeakLogParser(Func<string, bool>? isEventEnabled = null)
        {
            _isEventEnabled = isEventEnabled ?? (_ => true);
        }

        public bool InRun => _inRun;
        public bool InEndScreen => _inEndScreen;
        public bool VictoryRecorded => _victoryRecorded;
        public bool IsLocalPlayerDead => _localPlayerCurrentlyDead;
        public int RunGeneration => _runGeneration;
        public string? LocalPlayerName => _localPlayerName;
        public string? CurrentScene => _currentScene;
        public string CurrentMap => _currentMap;
        public string CurrentMode => _currentMode;
        public MatchResult? CurrentResult => _currentResult;
        public int Deaths => _deaths;

        /// <summary>
        /// Scans recent pre-existing log lines when attaching to an already-running PEAK process
        /// to recover the current scene and local player name without replaying old bookmarks.
        /// If PEAK is already inside a climb level, returns a <see cref="PeakRunStarted"/> action;
        /// if PEAK is in Airport/Title, returns <see cref="PeakIgnoredLobbyObserved"/>.
        /// </summary>
        public IReadOnlyList<PeakSessionAction> BootstrapFromRecentLines(IEnumerable<string> recentLines, DateTime now)
        {
            string? lastScene = null;
            string? lastBiome = null;
            string mode = "Expedition";
            bool sawEndScreen = false;
            bool sawMidRunEvidence = false;

            foreach (var raw in recentLines)
            {
                var line = raw.Trim();
                if (line.Length == 0)
                    continue;

                TryExtractLocalPlayerName(line);

                var sceneMatch = SceneStartRegex.Match(line);
                if (sceneMatch.Success)
                {
                    lastScene = sceneMatch.Groups["scene"].Value.Trim();
                    sawEndScreen = false;
                    if (IsLobbyScene(lastScene))
                    {
                        lastBiome = null;
                        mode = "Expedition";
                        sawMidRunEvidence = false;
                    }
                    else if (IsGameplayLevelScene(lastScene))
                    {
                        lastBiome = "Shore";
                        sawMidRunEvidence = true;
                    }
                    continue;
                }

                var loadMatch = PhotonLoadLevelRegex.Match(line);
                if (loadMatch.Success)
                {
                    string target = loadMatch.Groups["scene"].Value.Trim();
                    lastScene = target;
                    sawEndScreen = false;
                    if (IsLobbyScene(target))
                    {
                        lastBiome = null;
                        mode = "Expedition";
                        sawMidRunEvidence = false;
                    }
                    else if (IsGameplayLevelScene(target))
                    {
                        lastBiome = "Shore";
                        sawMidRunEvidence = true;
                    }
                    continue;
                }

                if (IsExplicitLobbyOrExitLine(line))
                {
                    lastScene = "Airport";
                    lastBiome = null;
                    sawEndScreen = false;
                    sawMidRunEvidence = false;
                    mode = "Expedition";
                    continue;
                }

                if (line.Contains("Fresh player connected for mini run", StringComparison.OrdinalIgnoreCase))
                {
                    mode = "Mini Run";
                    sawMidRunEvidence = true;
                    continue;
                }

                if (QuickSaveLevelRegex.IsMatch(line) ||
                    line.StartsWith("Spawning fresh on the shore", StringComparison.OrdinalIgnoreCase))
                {
                    lastBiome ??= "Shore";
                    sawMidRunEvidence = true;
                    continue;
                }

                var campfire = CampfireSaveRegex.Match(line);
                if (campfire.Success && NormalizeBiome(campfire.Groups["biome"].Value) is string cb)
                {
                    lastBiome = cb;
                    sawMidRunEvidence = true;
                }

                var jump = JumpSegmentRegex.Match(line);
                if (jump.Success && NormalizeBiome(jump.Groups["to"].Value) is string jb)
                {
                    lastBiome = jb;
                    sawMidRunEvidence = true;
                }

                var hero = HeroTitleRegex.Match(line);
                if (hero.Success && NormalizeBiome(hero.Groups["biome"].Value) is string hb)
                {
                    lastBiome = hb;
                    sawMidRunEvidence = true;
                }

                if (line.StartsWith("Checking timeline info 0,", StringComparison.OrdinalIgnoreCase))
                {
                    sawEndScreen = true;
                    sawMidRunEvidence = true;
                }
            }

            _currentScene = lastScene;

            if (IsGameplayLevelScene(lastScene) || (!IsLobbyScene(lastScene) && sawMidRunEvidence))
            {
                var actions = new List<PeakSessionAction>();
                StartRun(actions, lastBiome ?? "Shore", mode, now, sceneConfirmed: IsGameplayLevelScene(lastScene));
                if (sawEndScreen)
                {
                    _inEndScreen = true;
                    actions.Add(new PeakEndScreenOpened());
                }
                return actions;
            }

            if (IsLobbyScene(lastScene))
                return [new PeakIgnoredLobbyObserved()];

            return [];
        }

        public IReadOnlyList<PeakSessionAction> ProcessLine(string rawLine, DateTime now)
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
                return [];

            var actions = new List<PeakSessionAction>();

            // Track local player identity whenever PEAK logs it
            TryExtractLocalPlayerName(line);

            // 1. Authoritative scene start (Network Connector is starting in scene: ...)
            var sceneMatch = SceneStartRegex.Match(line);
            if (sceneMatch.Success)
            {
                HandleSceneStart(sceneMatch.Groups["scene"].Value.Trim(), actions, now);
                return actions;
            }

            // 2. Scene load intent (Begin scene load RPC: / PHOTON: Loading Level:)
            var loadMatch = PhotonLoadLevelRegex.Match(line);
            if (loadMatch.Success)
            {
                HandleSceneLoadRequest(loadMatch.Groups["scene"].Value.Trim(), actions, now);
                return actions;
            }

            // 3. Explicit Airport / Lobby / Main Menu / End Screen close lines
            if (IsExplicitLobbyOrExitLine(line))
            {
                HandleLobbyEntered("Airport", actions);
                return actions;
            }

            // 4. QuickSave / Shore / Mini Run start fallback
            if (line.Contains("Fresh player connected for mini run", StringComparison.OrdinalIgnoreCase))
            {
                if (_inRun)
                {
                    if (!string.Equals(_currentMode, "Mini Run", StringComparison.OrdinalIgnoreCase))
                    {
                        _currentMode = "Mini Run";
                        actions.Add(new PeakRunUpdated(_currentMap, _currentMode, _currentResult, _deaths));
                    }
                }
                else
                {
                    StartRun(actions, "Shore", "Mini Run", now, sceneConfirmed: false, awaitingSceneName: true);
                }
                return actions;
            }

            if (QuickSaveLevelRegex.IsMatch(line) ||
                line.StartsWith("Spawning fresh on the shore", StringComparison.OrdinalIgnoreCase))
            {
                if (!_inRun)
                    StartRun(actions, "Shore", _currentMode, now, sceneConfirmed: false, awaitingSceneName: true);
                return actions;
            }

            // 5. Mid-run recovery: if an unambiguous gameplay event arrives while !_inRun (e.g. attach missed scene load),
            //    enter run state automatically so gameplay isn't lost or falsely discarded.
            var campfireMatch = CampfireSaveRegex.Match(line);
            if (campfireMatch.Success)
            {
                if (!_inRun)
                    StartRun(actions, "Shore", _currentMode, now, sceneConfirmed: true);

                string? nextBiome = NormalizeBiome(campfireMatch.Groups["biome"].Value);
                if (nextBiome != null)
                    UpdateBiome(actions, nextBiome, emitBiomeBookmark: false);

                TryAddBookmark(actions, "campfire", BookmarkType.Event, BookmarkSubtype.Campfire,
                    $"Campfire lit before {nextBiome ?? campfireMatch.Groups["biome"].Value.Trim()}");
                return actions;
            }

            var jumpMatch = JumpSegmentRegex.Match(line);
            if (jumpMatch.Success)
            {
                string? toBiome = NormalizeBiome(jumpMatch.Groups["to"].Value);
                if (!_inRun)
                    StartRun(actions, toBiome ?? "Shore", _currentMode, now, sceneConfirmed: true);
                if (toBiome != null)
                    UpdateBiome(actions, toBiome, emitBiomeBookmark: true);
                return actions;
            }

            if (line.StartsWith("Checking timeline info 0,", StringComparison.OrdinalIgnoreCase))
            {
                if (!_inRun)
                    StartRun(actions, "Shore", _currentMode, now, sceneConfirmed: true);
                if (!_inEndScreen)
                {
                    _inEndScreen = true;
                    actions.Add(new PeakEndScreenOpened());
                }
                return actions;
            }

            // All remaining gameplay events only apply inside an active run
            if (!_inRun)
                return actions;

            // 6. Biome Hero Title (v1.5x / hero banner log)
            var heroMatch = HeroTitleRegex.Match(line);
            if (heroMatch.Success)
            {
                string? biome = NormalizeBiome(heroMatch.Groups["biome"].Value);
                if (biome != null)
                    UpdateBiome(actions, biome, emitBiomeBookmark: true);
                return actions;
            }

            // 7. Scoutmaster encounter (v3.2.0 ScoutmasterSpawner)
            if (line.Equals("SPAWN SCOUTMASTER", StringComparison.OrdinalIgnoreCase))
            {
                if (now - _lastScoutmasterAt >= ScoutmasterCooldown)
                {
                    _lastScoutmasterAt = now;
                    TryAddBookmark(actions, "scoutmaster", BookmarkType.Event, BookmarkSubtype.Scoutmaster,
                        "Scoutmaster spawned");
                }
                return actions;
            }

            // 8. Revives (v3.2.0 ReconnectHandler / CharacterSpawner + legacy RECORD REVIVED!)
            if (line.StartsWith("Creating post-revive reconnect data", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("Reviving freshly spawned ", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("Reviving reconnecting player ", StringComparison.OrdinalIgnoreCase) ||
                line.Equals("RECORD REVIVED!", StringComparison.OrdinalIgnoreCase))
            {
                bool isLocalRevive =
                    line.Equals("RECORD REVIVED!", StringComparison.OrdinalIgnoreCase) ||
                    line.StartsWith("Creating post-revive reconnect data", StringComparison.OrdinalIgnoreCase) ||
                    (_localPlayerName != null && line.Contains(_localPlayerName, StringComparison.OrdinalIgnoreCase));

                if (isLocalRevive)
                {
                    _localPlayerCurrentlyDead = false;
                    _consecutiveNonSpectatingPolls = 0;
                }

                if (now - _lastReviveAt >= ReviveCooldown)
                {
                    _lastReviveAt = now;
                    TryAddBookmark(actions, "revive", BookmarkType.Assist, BookmarkSubtype.Revive, line);
                }
                return actions;
            }

            // 9. In-game PlayerConnectionLog messages (v3.2.0 badges)
            var playerLogMatch = PlayerLogMessageRegex.Match(line);
            if (playerLogMatch.Success)
            {
                string cleanMsg = RichTextTagRegex.Replace(playerLogMatch.Groups["msg"].Value, "").Trim();
                int badgeIdx = cleanMsg.IndexOf("Got Badge:", StringComparison.OrdinalIgnoreCase);
                if (badgeIdx >= 0)
                {
                    string prefix = cleanMsg[..badgeIdx].Trim();
                    // When local player name is known and another player's name precedes "Got Badge:", ignore teammate badges
                    bool belongsToOtherPlayer =
                        _localPlayerName != null &&
                        prefix.Length > 0 &&
                        !prefix.Contains(_localPlayerName, StringComparison.OrdinalIgnoreCase);

                    if (!belongsToOtherPlayer)
                    {
                        string badgeText = cleanMsg[(badgeIdx + "Got Badge:".Length)..].Trim();
                        string dedupeKey = string.IsNullOrEmpty(badgeText) ? cleanMsg : badgeText;
                        if (_earnedBadges.Add(dedupeKey))
                        {
                            TryAddBookmark(actions, "badge", BookmarkType.Event, BookmarkSubtype.Badge,
                                $"Got Badge: {dedupeKey}");
                        }
                    }
                }
                return actions;
            }

            // 10. Legacy v1.5x achievement log
            var achMatch = LegacyAchievementRegex.Match(line);
            if (achMatch.Success)
            {
                string badge = achMatch.Groups["badge"].Value.Trim();
                if (_earnedBadges.Add(badge))
                {
                    TryAddBookmark(actions, "badge", BookmarkType.Event, BookmarkSubtype.Badge,
                        $"Earned achievement: {badge}");
                }
                return actions;
            }

            // 11. Legacy v1.5x death / pass-out / big-fall logs
            var diedMatch = CharacterDiedRegex.Match(line);
            if (diedMatch.Success)
            {
                _lastCharacterDiedAt = now;
                string playerName = diedMatch.Groups["name"].Value.Trim();
                bool isLocal = _localPlayerName != null &&
                               string.Equals(playerName, _localPlayerName, StringComparison.OrdinalIgnoreCase);
                if (isLocal)
                {
                    RecordLocalDeath(actions, now, $"Player died ({playerName})");
                }
                else
                {
                    TryAddBookmark(actions, "teammateDeath", BookmarkType.Death, BookmarkSubtype.TeammateDeath,
                        $"Teammate died ({playerName})");
                }
                return actions;
            }

            if (line.Equals("DIE", StringComparison.Ordinal))
            {
                // Ignore the paired bare DIE line that follows "Character [Name : id] died"
                if (now - _lastCharacterDiedAt > DeathLogDuplicateWindow)
                    RecordLocalDeath(actions, now, "DIE");
                return actions;
            }

            if (line.Equals("PASS OUT", StringComparison.Ordinal))
            {
                if (now - _lastPassOutAt >= PassOutCooldown)
                {
                    _lastPassOutAt = now;
                    TryAddBookmark(actions, "passOut", BookmarkType.Death, BookmarkSubtype.PassOut, "Passed out");
                }
                return actions;
            }

            var fallMatch = FallRegex.Match(line);
            if (fallMatch.Success &&
                double.TryParse(fallMatch.Groups["sec"].Value, System.Globalization.CultureInfo.InvariantCulture, out double seconds) &&
                seconds >= MinBigFallSeconds &&
                now - _runStartedAt >= SpawnFallGraceWindow &&
                now - _lastFallAt >= FallCooldown)
            {
                _lastFallAt = now;
                TryAddBookmark(actions, "bigFall", BookmarkType.Event, BookmarkSubtype.BigFall,
                    $"Fell for {seconds:0.#}s");
                return actions;
            }

            return actions;
        }

        /// <summary>
        /// Processes a HUD OCR observation (used in v3.2+ for local deaths, biome titles on non-host clients,
        /// and End Screen Victory/Defeat detection).
        /// </summary>
        public IReadOnlyList<PeakSessionAction> ProcessHudEvent(PeakHudEvent hudEvent, DateTime now)
        {
            if (!_inRun)
                return [];

            var actions = new List<PeakSessionAction>();
            switch (hudEvent)
            {
                case PeakHudVictory victory:
                    if (!_victoryRecorded)
                    {
                        _victoryRecorded = true;
                        _currentResult = MatchResult.Win;
                        _currentMap = "Peak";
                        _visitedBiomes.Add("Peak");
                        _bookmarkedBiomes.Add("Peak");
                        TryAddBookmark(actions, "summit", BookmarkType.Victory, BookmarkSubtype.PeakSummit,
                            $"HUD victory: {victory.MatchedPhrase}");
                        actions.Add(new PeakRunUpdated(_currentMap, _currentMode, _currentResult, _deaths));
                    }
                    break;

                case PeakHudDefeat:
                    if (!_victoryRecorded && _currentResult != MatchResult.Loss)
                    {
                        _currentResult = MatchResult.Loss;
                        actions.Add(new PeakRunUpdated(_currentMap, _currentMode, _currentResult, _deaths));
                    }
                    break;

                case PeakHudLocalDeath death:
                    _consecutiveNonSpectatingPolls = 0;
                    if (!_localPlayerCurrentlyDead)
                        RecordLocalDeath(actions, now, $"HUD death: {death.MatchedPhrase}");
                    break;

                case PeakHudNotSpectating:
                    if (_localPlayerCurrentlyDead)
                    {
                        _consecutiveNonSpectatingPolls++;
                        if (_consecutiveNonSpectatingPolls >= ConsecutiveAlivePollsRequired)
                        {
                            _localPlayerCurrentlyDead = false;
                            _consecutiveNonSpectatingPolls = 0;
                        }
                    }
                    break;

                case PeakHudBiomeTitle biomeEvent:
                    if (NormalizeBiome(biomeEvent.Biome) is string biome)
                        UpdateBiome(actions, biome, emitBiomeBookmark: true);
                    break;
            }

            return actions;
        }

        /// <summary>
        /// Ends an active run cleanly when PEAK closes, log truncates, or the integration shuts down.
        /// </summary>
        public PeakRunEnded? FlushOnShutdown()
        {
            if (!_inRun)
                return null;

            var ended = new PeakRunEnded(_currentMap, _currentMode, _currentResult, _deaths, Finished: _inEndScreen || _currentResult.HasValue);
            ResetRunState();
            return ended;
        }

        private void HandleSceneLoadRequest(string targetScene, List<PeakSessionAction> actions, DateTime now)
        {
            if (IsLobbyScene(targetScene))
            {
                HandleLobbyEntered(targetScene, actions);
                return;
            }

            if (!IsGameplayLevelScene(targetScene))
                return;

            string? previousScene = _currentScene;
            _currentScene = targetScene;

            if (_inRun)
            {
                // Ignore duplicate load requests for the same scene during initial level load
                // (Begin scene load RPC -> PHOTON: Loading Level)
                bool isInitialLoadDuplicate =
                    !_inEndScreen &&
                    !_sceneLoadedConfirmed &&
                    (_awaitingInitialSceneName || string.Equals(previousScene, targetScene, StringComparison.OrdinalIgnoreCase)) &&
                    now - _runStartedAt < LevelLoadDedupeWindow;

                if (isInitialLoadDuplicate)
                {
                    _awaitingInitialSceneName = false;
                    return;
                }

                // Real restart or next level while already in a run -> end old run and start fresh!
                actions.Add(new PeakRunEnded(_currentMap, _currentMode, _currentResult, _deaths, Finished: _inEndScreen || _currentResult.HasValue));
                ResetRunState();
            }

            StartRun(actions, "Shore", "Expedition", now, sceneConfirmed: false);
        }

        private void HandleSceneStart(string scene, List<PeakSessionAction> actions, DateTime now)
        {
            string? previousScene = _currentScene;
            _currentScene = scene;

            if (IsLobbyScene(scene))
            {
                HandleLobbyEntered(scene, actions);
                return;
            }

            if (!IsGameplayLevelScene(scene))
                return;

            if (_inRun)
            {
                // Adopt the scene name when the run started via Begin scene load RPC / PHOTON: Loading Level / Mini Run fallback
                bool isExpectedSceneArrival =
                    !_inEndScreen &&
                    !_sceneLoadedConfirmed &&
                    (_awaitingInitialSceneName || string.Equals(previousScene, scene, StringComparison.OrdinalIgnoreCase)) &&
                    now - _runStartedAt < LevelLoadDedupeWindow;

                if (isExpectedSceneArrival)
                {
                    _sceneLoadedConfirmed = true;
                    _awaitingInitialSceneName = false;
                    return;
                }

                // Scene reloaded mid-run (Restart Run / Retry) or new level started -> split cleanly!
                actions.Add(new PeakRunEnded(_currentMap, _currentMode, _currentResult, _deaths, Finished: _inEndScreen || _currentResult.HasValue));
                ResetRunState();
            }

            StartRun(actions, "Shore", "Expedition", now, sceneConfirmed: true);
        }

        private void HandleLobbyEntered(string scene, List<PeakSessionAction> actions)
        {
            _currentScene = scene;
            if (_inRun)
            {
                actions.Add(new PeakRunEnded(_currentMap, _currentMode, _currentResult, _deaths, Finished: _inEndScreen || _currentResult.HasValue));
                ResetRunState();
            }
            else
            {
                actions.Add(new PeakIgnoredLobbyObserved());
            }
        }

        private void StartRun(
            List<PeakSessionAction> actions,
            string initialMap,
            string mode,
            DateTime now,
            bool sceneConfirmed,
            bool awaitingSceneName = false)
        {
            ResetRunState();
            _runGeneration++;
            _inRun = true;
            _sceneLoadedConfirmed = sceneConfirmed;
            _awaitingInitialSceneName = awaitingSceneName;
            _runStartedAt = now;
            _currentMap = initialMap;
            _currentMode = mode;
            _visitedBiomes.Add(initialMap);
            _bookmarkedBiomes.Add("Shore"); // Never bookmark Shore as a biome arrival
            actions.Add(new PeakRunStarted(_currentMap, _currentMode));
        }

        private void ResetRunState()
        {
            _runGeneration++;
            _inRun = false;
            _inEndScreen = false;
            _victoryRecorded = false;
            _localPlayerCurrentlyDead = false;
            _sceneLoadedConfirmed = false;
            _awaitingInitialSceneName = false;
            _consecutiveNonSpectatingPolls = 0;
            _currentMap = "Shore";
            _currentMode = "Expedition";
            _currentResult = null;
            _deaths = 0;
            _runStartedAt = DateTime.MinValue;
            _lastCharacterDiedAt = DateTime.MinValue;
            _lastLocalDeathAt = DateTime.MinValue;
            _lastPassOutAt = DateTime.MinValue;
            _lastReviveAt = DateTime.MinValue;
            _lastFallAt = DateTime.MinValue;
            _lastScoutmasterAt = DateTime.MinValue;
            _visitedBiomes.Clear();
            _bookmarkedBiomes.Clear();
            _earnedBadges.Clear();
        }

        private void UpdateBiome(List<PeakSessionAction> actions, string biome, bool emitBiomeBookmark)
        {
            // Prevent a stale/false mid-run "Shore" read from downgrading Map after progressing past Shore
            if (string.Equals(biome, "Shore", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(_currentMap, "Shore", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _visitedBiomes.Add(biome);
            bool mapChanged = !string.Equals(_currentMap, biome, StringComparison.OrdinalIgnoreCase);
            if (mapChanged)
            {
                _currentMap = biome;
                actions.Add(new PeakRunUpdated(_currentMap, _currentMode, _currentResult, _deaths));
            }

            if (emitBiomeBookmark && _bookmarkedBiomes.Add(biome))
            {
                TryAddBookmark(actions, "biomeReached", BookmarkType.Event, BookmarkSubtype.BiomeReached,
                    $"Reached {biome}");
            }
        }

        private void RecordLocalDeath(List<PeakSessionAction> actions, DateTime now, string reason)
        {
            _localPlayerCurrentlyDead = true;
            _consecutiveNonSpectatingPolls = 0;
            if (now - _lastLocalDeathAt < LocalDeathCooldown)
                return;

            _lastLocalDeathAt = now;
            _deaths++;
            TryAddBookmark(actions, "death", BookmarkType.Death, null, reason);
            actions.Add(new PeakRunUpdated(_currentMap, _currentMode, _currentResult, _deaths));
        }

        private void TryAddBookmark(List<PeakSessionAction> actions, string eventKey, BookmarkType type, BookmarkSubtype? subtype, string reason)
        {
            if (!_isEventEnabled(eventKey))
                return;

            actions.Add(new PeakBookmarkAction(eventKey, type, subtype, reason));
        }

        private void TryExtractLocalPlayerName(string line)
        {
            var m1 = SpawnMyselfRegex.Match(line);
            if (m1.Success)
            {
                string name = m1.Groups["name"].Value.Trim();
                if (!string.IsNullOrEmpty(name))
                    _localPlayerName = name;
                return;
            }

            var m2 = LegacyPlayerDataRegex.Match(line);
            if (m2.Success)
            {
                string name = m2.Groups["name"].Value.Trim();
                if (!string.IsNullOrEmpty(name))
                    _localPlayerName = name;
            }
        }

        private static bool IsExplicitLobbyOrExitLine(string line) =>
            line.Contains("Spawning local character in airport", StringComparison.OrdinalIgnoreCase) ||
            line.StartsWith("Everyone has closed end screen", StringComparison.OrdinalIgnoreCase) ||
            line.StartsWith("Force every player closed end screen", StringComparison.OrdinalIgnoreCase) ||
            line.StartsWith("Leaving Photon room and returning to main menu", StringComparison.OrdinalIgnoreCase) ||
            line.StartsWith("Clearing stale Scene data!", StringComparison.OrdinalIgnoreCase) ||
            line.StartsWith("No longer in gameplay scene.", StringComparison.OrdinalIgnoreCase);

        public static string? NormalizeBiome(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return null;

            string cleaned = raw.Trim().TrimEnd('.', '!', ':');
            foreach (var (key, canonical, _) in KnownBiomes)
            {
                if (cleaned.Equals(key, StringComparison.OrdinalIgnoreCase))
                    return canonical;
            }

            // Word-boundary match for asset/segment names like "Roots Segment" or "Caldera_Segment"
            // without false-matching words like "OFFSHORE", "PEAKED", or "MESSAGES".
            foreach (var (_, canonical, boundary) in KnownBiomes)
            {
                if (boundary.IsMatch(cleaned))
                    return canonical;
            }

            return null;
        }

        public static bool IsGameplayLevelScene(string? scene) =>
            !string.IsNullOrWhiteSpace(scene) &&
            (scene.StartsWith("Level_", StringComparison.OrdinalIgnoreCase) ||
             scene.StartsWith("Map_", StringComparison.OrdinalIgnoreCase) ||
             scene.Equals("WilIsland", StringComparison.OrdinalIgnoreCase));

        public static bool IsLobbyScene(string? scene) =>
            !string.IsNullOrWhiteSpace(scene) &&
            (scene.Equals("Airport", StringComparison.OrdinalIgnoreCase) ||
             scene.Equals("Title", StringComparison.OrdinalIgnoreCase) ||
             scene.Equals("MainMenu", StringComparison.OrdinalIgnoreCase) ||
             scene.Equals("Pretitle", StringComparison.OrdinalIgnoreCase));
    }
}
