using System.Text;
using System.Text.Json;
using Segra.Backend.Core.Models;

namespace Segra.Backend.Games.RocketLeague
{
    /// <summary>
    /// Extracts complete JSON objects from a raw Rocket League Stats API TCP stream.
    /// Objects may be newline-delimited, concatenated back-to-back, or split across reads.
    /// </summary>
    internal sealed class RocketLeagueJsonFramer
    {
        private readonly List<byte> _buffer = [];
        private const int MaxBufferBytes = 4 * 1024 * 1024;

        public List<string> Append(ReadOnlySpan<byte> chunk)
        {
            for (int i = 0; i < chunk.Length; i++)
                _buffer.Add(chunk[i]);

            var messages = new List<string>();
            int consumed = 0;

            while (consumed < _buffer.Count)
            {
                // Skip leading whitespace or garbage before the next JSON object
                int start = consumed;
                while (start < _buffer.Count && _buffer[start] != (byte)'{')
                    start++;

                if (start >= _buffer.Count)
                {
                    consumed = _buffer.Count;
                    break;
                }

                int depth = 0;
                bool inString = false;
                bool escape = false;
                int end = -1;

                for (int i = start; i < _buffer.Count; i++)
                {
                    byte b = _buffer[i];
                    if (inString)
                    {
                        if (escape)
                        {
                            escape = false;
                        }
                        else if (b == (byte)'\\')
                        {
                            escape = true;
                        }
                        else if (b == (byte)'"')
                        {
                            inString = false;
                        }
                        continue;
                    }

                    if (b == (byte)'"')
                    {
                        inString = true;
                    }
                    else if (b == (byte)'{')
                    {
                        depth++;
                    }
                    else if (b == (byte)'}')
                    {
                        depth--;
                        if (depth == 0)
                        {
                            end = i;
                            break;
                        }
                    }
                }

                if (end < 0)
                {
                    // Incomplete JSON object; keep bytes from `start` onward
                    consumed = start;
                    break;
                }

                var slice = _buffer.GetRange(start, end - start + 1).ToArray();
                messages.Add(Encoding.UTF8.GetString(slice));
                consumed = end + 1;
            }

            if (consumed > 0)
                _buffer.RemoveRange(0, consumed);

            if (_buffer.Count > MaxBufferBytes)
                _buffer.Clear();

            return messages;
        }
    }

    internal abstract record RocketLeagueAction;
    internal sealed record RocketLeagueMatchStarted(string? Map, string? Mode, TimeSpan StartedAgo = default) : RocketLeagueAction;
    internal sealed record RocketLeagueMatchUpdated(int? Score, int? OpponentScore, string? Map, string? Mode) : RocketLeagueAction;
    internal sealed record RocketLeagueMatchEnded(MatchResult? Result, int? Score, int? OpponentScore, bool Finished) : RocketLeagueAction;
    internal sealed record RocketLeagueMatchCancelled(string Reason) : RocketLeagueAction;
    internal sealed record RocketLeagueMatchIgnored(int? PlaylistId, string? Arena, int PlayerCount, string Reason) : RocketLeagueAction;
    internal sealed record RocketLeagueBookmark(BookmarkType Type, BookmarkSubtype? Subtype, string Reason) : RocketLeagueAction;
    internal sealed record RocketLeagueBookmarkUpgrade(BookmarkType Type, BookmarkSubtype Subtype, string Reason) : RocketLeagueAction;

    /// <summary>
    /// Stateful parser for Rocket League's official Psyonix Stats API JSON events.
    /// Tracks match boundaries (start/score/result/end) and local-player gameplay events
    /// (goals, assists, saves, epic saves, hat tricks, demolitions, and being demolished).
    /// </summary>
    internal sealed class RocketLeagueStatsSession
    {
        private static readonly TimeSpan EventDedupeWindow = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan MinEarlyLeaveDuration = TimeSpan.FromSeconds(15);

        // Training / freeplay / non-matchmaking playlists that should not generate match recordings
        private static readonly HashSet<int> IgnoredPlaylists = [9, 19, 20, 21, 24];

        private static readonly Dictionary<string, string> ArenaNames = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Stadium_P"] = "DFH Stadium",
            ["Stadium_Day_P"] = "DFH Stadium (Day)",
            ["Stadium_Foggy_P"] = "DFH Stadium (Stormy)",
            ["Stadium_Winter_P"] = "DFH Stadium (Snowy)",
            ["Stadium_Race_Day_P"] = "DFH Stadium (Day)",
            ["Stadium_10a_P"] = "DFH Stadium (10th Anniversary)",
            ["EuroStadium_P"] = "Mannfield",
            ["EuroStadium_Night_P"] = "Mannfield (Night)",
            ["EuroStadium_Rainy_P"] = "Mannfield (Stormy)",
            ["EuroStadium_SnowNight_P"] = "Mannfield (Snowy)",
            ["Park_P"] = "Beckwith Park",
            ["Park_Night_P"] = "Beckwith Park (Midnight)",
            ["Park_Rainy_P"] = "Beckwith Park (Stormy)",
            ["Park_Snowy_P"] = "Beckwith Park (Snowy)",
            ["TrainStation_P"] = "Urban Central",
            ["TrainStation_Night_P"] = "Urban Central (Night)",
            ["TrainStation_Dawn_P"] = "Urban Central (Dawn)",
            ["UtopiaStadium_P"] = "Utopia Coliseum",
            ["UtopiaStadium_Dusk_P"] = "Utopia Coliseum (Dusk)",
            ["UtopiaStadium_Snow_P"] = "Utopia Coliseum (Snowy)",
            ["UtopiaStadium_Lux_P"] = "Utopia Coliseum (Gilded)",
            ["Wasteland_s_P"] = "Wasteland",
            ["Wasteland_Night_S_P"] = "Wasteland (Night)",
            ["Wasteland_GRS_P"] = "Wasteland (Pitched)",
            ["NeoTokyo_Standard_P"] = "Neo Tokyo",
            ["NeoTokyo_Toon_P"] = "Neo Tokyo (Comic)",
            ["NeoTokyo_Hacked_P"] = "Neo Tokyo (Hacked)",
            ["Underwater_P"] = "Aquadome",
            ["Underwater_GRS_P"] = "Aquadome (Salty Shallows)",
            ["ARC_Standard_P"] = "Starbase ARC",
            ["ARC_Darc_P"] = "Starbase ARC (Aftermath)",
            ["CS_P"] = "Champions Field",
            ["CS_Day_P"] = "Champions Field (Day)",
            ["CS_HW_P"] = "Farmstead (Spooky)",
            ["Farm_P"] = "Farmstead",
            ["Farm_Night_P"] = "Farmstead (Night)",
            ["Beach_P"] = "Salty Shores",
            ["Beach_Night_P"] = "Salty Shores (Night)",
            ["Chn_Stadium_P"] = "Forbidden Temple",
            ["Chn_Stadium_Day_P"] = "Forbidden Temple (Day)",
            ["Music_P"] = "Neon Fields",
            ["FF_Dusk_P"] = "Deadeye Canyon",
            ["Outlaw_P"] = "Deadeye Canyon (Oasis)",
            ["Outlaw_Oasis_P"] = "Deadeye Canyon (Oasis)",
            ["Street_P"] = "Sovereign Heights",
            ["FNI_Stadium_P"] = "Estadio Vida",
            ["Mall_Day_P"] = "Boostfield Mall",
            ["Woods_P"] = "Drift Woods",
            ["Parc_P"] = "Parc de Paris",
            ["Futura_P"] = "Futura Garden",
            ["HoopsStadium_P"] = "Dunk House",
            ["HoopsCellBlock_P"] = "The Block",
            ["ShatterShot_P"] = "Core 707",
            ["ThrowbackStadium_P"] = "Throwback Stadium",
        };

        private static readonly Dictionary<int, string> PlaylistNames = new()
        {
            [1] = "Casual 1v1",
            [2] = "Casual 2v2",
            [3] = "Casual 3v3",
            [4] = "Casual 4v4",
            [6] = "Private Match",
            [7] = "Season",
            [8] = "Exhibition",
            [10] = "Ranked 1v1",
            [11] = "Ranked 2v2",
            [12] = "Ranked Solo 3v3",
            [13] = "Ranked 3v3",
            [15] = "Snow Day",
            [16] = "Rocket Labs",
            [17] = "Hoops",
            [18] = "Rumble",
            [22] = "Tournament",
            [23] = "Dropshot",
            [27] = "Ranked Hoops",
            [28] = "Ranked Rumble",
            [29] = "Ranked Dropshot",
            [30] = "Ranked Snow Day",
            [34] = "Tournament",
        };

        private static readonly Dictionary<int, string> PracticePlaylistNames = new()
        {
            [9] = "Freeplay",
            [19] = "Workshop",
            [20] = "Custom Training",
            [21] = "Custom Training",
            [24] = "Training",
        };

        private readonly HashSet<string> _localSteamIds;
        private readonly bool _recordFreeplayAndTraining;
        private readonly Func<string, bool> _isEventEnabled;
        private readonly Dictionary<BookmarkType, DateTime> _lastEventTimes = new();
        private readonly Dictionary<BookmarkType, BookmarkSubtype?> _lastEventSubtypes = new();

        private string? _matchGuid;
        private bool _matchStarted;
        private bool _matchFinished;
        private DateTime _matchStartedAt;
        private DateTime? _pendingMatchStartAt;
        private bool _isSavedReplay;
        private bool _isIgnoredSession;
        private bool _loggedIgnoredSession;
        private bool _inGoalReplay;
        private bool _isOvertime;
        private bool _wentToOvertime;
        private bool _isSpectator;
        private string? _localPlayerName;
        private int? _localTeamNum;
        private bool _wasDemolished;
        private string? _map;
        private string? _mode;
        private int? _team0Score;
        private int? _team1Score;
        private int? _playlistId;
        private bool _isFreeplay;

        public RocketLeagueStatsSession(
            IEnumerable<string>? localSteamIds = null,
            bool recordFreeplayAndTraining = false,
            Func<string, bool>? isEventEnabled = null)
        {
            _localSteamIds = localSteamIds != null
                ? new HashSet<string>(localSteamIds, StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _recordFreeplayAndTraining = recordFreeplayAndTraining;
            _isEventEnabled = isEventEnabled ?? (_ => true);
        }

        public string? LocalPlayerName => _localPlayerName;
        public int? LocalTeamNum => _localTeamNum;
        public bool IsMatchActive => _matchStarted && !_matchFinished;

        public List<RocketLeagueAction> Feed(string json, DateTime now)
        {
            var actions = new List<RocketLeagueAction>();
            if (string.IsNullOrWhiteSpace(json))
                return actions;

            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    return actions;

                var eventName = GetString(root, "Event", "event");
                if (string.IsNullOrEmpty(eventName))
                    return actions;

                if (!TryGetPropertyCI(root, out var data, "Data", "data"))
                    data = default;

                // Some StatfeedEvent payloads serialize Data as a JSON string inside the outer JSON
                JsonDocument? nestedDoc = null;
                if (data.ValueKind == JsonValueKind.String)
                {
                    var raw = data.GetString();
                    if (!string.IsNullOrWhiteSpace(raw) && raw.TrimStart().StartsWith('{'))
                    {
                        nestedDoc = JsonDocument.Parse(raw);
                        data = nestedDoc.RootElement;
                    }
                }

                try
                {
                    ProcessEvent(eventName, data, now, actions);
                }
                finally
                {
                    nestedDoc?.Dispose();
                }
            }
            catch (JsonException)
            {
                // Skip malformed packet
            }

            return actions;
        }

        private void ProcessEvent(string eventName, JsonElement data, DateTime now, List<RocketLeagueAction> actions)
        {
            switch (eventName)
            {
                case "ReplayCreated":
                    ResetMatchState();
                    _isSavedReplay = true;
                    return;

                case "MatchCreated":
                    EndActiveMatchIfNeeded(now, actions, winnerTeamNum: null, explicitEnd: false);
                    ResetMatchState();
                    _matchGuid = GetString(data, "MatchGuid", "matchGuid");
                    return;

                case "MatchInitialized":
                    if (_isSavedReplay)
                        return;
                    _matchGuid ??= GetString(data, "MatchGuid", "matchGuid");
                    return;

                case "CountdownBegin":
                case "RoundStarted":
                    _inGoalReplay = false;
                    // Defer emitting MatchStarted until UpdateState confirms this is a real match (not Freeplay/Training)
                    if (!_isSavedReplay && !_isIgnoredSession && !IsIgnoredPlaylist() && !_matchStarted && !_matchFinished)
                    {
                        _pendingMatchStartAt ??= now;
                    }
                    return;

                case "GoalReplayStart":
                    _inGoalReplay = true;
                    return;

                case "GoalReplayEnd":
                    _inGoalReplay = false;
                    return;

                case "UpdateState":
                    HandleUpdateState(data, now, actions);
                    return;

                case "GoalScored":
                    HandleGoalScored(data, now, actions);
                    return;

                case "StatfeedEvent":
                    HandleStatfeedEvent(data, now, actions);
                    return;

                case "MatchEnded":
                    if (_isSavedReplay)
                        return;
                    int? winnerTeam = GetInt(data, "WinnerTeamNum", "winnerTeamNum");
                    EndActiveMatchIfNeeded(now, actions, winnerTeam, explicitEnd: true);
                    return;

                case "MatchDestroyed":
                    if (!_isSavedReplay)
                        EndActiveMatchIfNeeded(now, actions, winnerTeamNum: null, explicitEnd: false);
                    ResetMatchState();
                    return;
            }
        }

        private void HandleUpdateState(JsonElement data, DateTime now, List<RocketLeagueAction> actions)
        {
            if (data.ValueKind != JsonValueKind.Object)
                return;

            var guid = GetString(data, "MatchGuid", "matchGuid");
            if (!string.IsNullOrEmpty(guid) && !string.IsNullOrEmpty(_matchGuid) &&
                !guid.Equals(_matchGuid, StringComparison.OrdinalIgnoreCase))
            {
                EndActiveMatchIfNeeded(now, actions, winnerTeamNum: null, explicitEnd: false);
                ResetMatchState();
            }
            if (!string.IsNullOrEmpty(guid))
                _matchGuid = guid;

            bool hasPlayers = TryGetPropertyCI(data, out var players, "Players", "players") && players.ValueKind == JsonValueKind.Array;
            int playerCount = hasPlayers ? players.GetArrayLength() : 0;

            bool hasGame = TryGetPropertyCI(data, out var game, "Game", "game") && game.ValueKind == JsonValueKind.Object;
            string? rawArena = null;
            if (hasGame)
            {
                var bReplay = GetBool(game, "bReplay");
                if (bReplay.HasValue)
                    _inGoalReplay = bReplay.Value;

                var bOvertime = GetBool(game, "bOvertime", "isOT");
                if (bOvertime.HasValue)
                {
                    _isOvertime = bOvertime.Value;
                    if (bOvertime.Value)
                        _wentToOvertime = true;
                }

                if (GetBool(game, "bFreeplay", "bIsFreeplay", "isFreeplay") == true)
                    _isFreeplay = true;

                int? playlistId = GetInt(game, "PlaylistId", "playlistId");
                if (playlistId.HasValue)
                {
                    _playlistId = playlistId.Value;
                    _mode = FormatPlaylist(playlistId.Value, includePractice: _recordFreeplayAndTraining);
                }

                rawArena = GetString(game, "Arena", "arena");
                if (!string.IsNullOrEmpty(rawArena))
                    _map = FormatArena(rawArena);
            }

            if (GetBool(data, "bFreeplay", "bIsFreeplay", "isFreeplay") == true)
                _isFreeplay = true;

            if (_recordFreeplayAndTraining && _isFreeplay && string.IsNullOrEmpty(_mode))
                _mode = "Freeplay";

            if (_isSavedReplay || _isIgnoredSession || IsIgnoredPlaylist())
            {
                _isIgnoredSession = true;
                _pendingMatchStartAt = null;
                string reason = _isSavedReplay
                    ? "Saved replay"
                    : _isFreeplay
                        ? "Freeplay flag set"
                        : $"Ignored PlaylistId={_playlistId}";
                if (_matchStarted && !_matchFinished)
                {
                    _matchStarted = false;
                    _matchFinished = false;
                    actions.Add(new RocketLeagueMatchCancelled(reason));
                }
                else if (!_loggedIgnoredSession && !_isSavedReplay)
                {
                    _loggedIgnoredSession = true;
                    actions.Add(new RocketLeagueMatchIgnored(_playlistId, rawArena ?? _map, playerCount, reason));
                }
                return;
            }

            if (hasGame && TryGetPropertyCI(game, out var teams, "Teams", "teams") && teams.ValueKind == JsonValueKind.Array)
            {
                foreach (var team in teams.EnumerateArray())
                {
                    int? num = GetInt(team, "TeamNum", "teamNum");
                    int? score = GetInt(team, "Score", "score");
                    if (num == 0 && score.HasValue) _team0Score = score.Value;
                    else if (num == 1 && score.HasValue) _team1Score = score.Value;
                }
            }

            if (hasPlayers)
            {
                ResolveLocalPlayer(players, hasGame ? game : default);
            }

            // Require positive match evidence before starting so Freeplay/Training/menus never start bogus matches
            // or cancel the previous real match's post-match split (unless the user opted into recording Freeplay/Training).
            bool hasConfirmedMatch = _recordFreeplayAndTraining
                ? (_playlistId.HasValue || !string.IsNullOrEmpty(_map) || _isFreeplay)
                : (_playlistId.HasValue && _playlistId.Value > 0 && !IgnoredPlaylists.Contains(_playlistId.Value))
                    || (!_playlistId.HasValue && !string.IsNullOrEmpty(_map) && playerCount >= 2);

            if (!_matchStarted && !_matchFinished && !_isSpectator && playerCount > 0 && hasConfirmedMatch)
            {
                StartMatch(now, actions);
            }

            if (_matchStarted && !_matchFinished)
            {
                var (myScore, oppScore) = GetPerspectiveScores();
                actions.Add(new RocketLeagueMatchUpdated(myScore, oppScore, _map, FormatEffectiveMode()));

                // Check if local player was demolished (edge-triggered false -> true)
                if (!_inGoalReplay && !_isSpectator && hasPlayers && !string.IsNullOrEmpty(_localPlayerName))
                {
                    foreach (var player in players.EnumerateArray())
                    {
                        var name = GetString(player, "Name", "name");
                        if (!string.Equals(name, _localPlayerName, StringComparison.OrdinalIgnoreCase))
                            continue;

                        bool demolished = GetBool(player, "bDemolished") == true;
                        if (demolished && !_wasDemolished && _isEventEnabled("demolished"))
                        {
                            TryAddBookmark(actions, BookmarkType.Death, BookmarkSubtype.Demolition, "Local player demolished", now);
                        }
                        _wasDemolished = demolished;
                        break;
                    }
                }
            }
        }

        private void ResolveLocalPlayer(JsonElement players, JsonElement game)
        {
            // Spectator streams expose Speed on every player's car; normal player streams do not
            if (!_inGoalReplay)
            {
                bool anyHasSpeed = false;
                bool targetIsSpectatorCamera = false;
                foreach (var player in players.EnumerateArray())
                {
                    if (TryGetPropertyCI(player, out var speedProp, "Speed", "speed") && speedProp.ValueKind == JsonValueKind.Number)
                    {
                        // During normal online play, Psyonix Stats API omits Speed for non-spectators or only sends it for spectator slots
                        if (TryGetPropertyCI(game, out _, "bHasTarget") && GetBool(game, "bHasTarget") == true &&
                            !MatchesAnyLocalSteamId(player))
                        {
                            targetIsSpectatorCamera = true;
                        }
                        anyHasSpeed = true;
                    }
                }
                if (anyHasSpeed && targetIsSpectatorCamera && _localSteamIds.Count > 0)
                {
                    // Check whether any local Steam account is actually playing in the match
                    bool localInPlayers = false;
                    foreach (var p in players.EnumerateArray())
                    {
                        if (MatchesAnyLocalSteamId(p))
                        {
                            localInPlayers = true;
                            break;
                        }
                    }
                    _isSpectator = !localInPlayers;
                }
            }

            // 1. Deterministic match via local SteamID64 in Players[].PrimaryId
            if (_localSteamIds.Count > 0)
            {
                foreach (var player in players.EnumerateArray())
                {
                    if (!MatchesAnyLocalSteamId(player))
                        continue;

                    var name = GetString(player, "Name", "name");
                    int? team = GetInt(player, "TeamNum", "teamNum");
                    if (!string.IsNullOrEmpty(name))
                    {
                        _localPlayerName = name;
                        if (team.HasValue) _localTeamNum = team.Value;
                        _isSpectator = false;
                        return;
                    }
                }
            }

            // 2. Camera target while live (not during goal replay)
            if (!_inGoalReplay && game.ValueKind == JsonValueKind.Object && GetBool(game, "bHasTarget") == true)
            {
                string? targetName = null;
                if (TryGetPropertyCI(game, out var targetProp, "Target", "target"))
                {
                    targetName = targetProp.ValueKind == JsonValueKind.Object
                        ? GetString(targetProp, "Name", "name")
                        : targetProp.ValueKind == JsonValueKind.String ? targetProp.GetString() : null;
                }

                if (!string.IsNullOrEmpty(targetName))
                {
                    _localPlayerName = targetName;
                    foreach (var player in players.EnumerateArray())
                    {
                        if (string.Equals(GetString(player, "Name", "name"), targetName, StringComparison.OrdinalIgnoreCase))
                        {
                            var team = GetInt(player, "TeamNum", "teamNum");
                            if (team.HasValue) _localTeamNum = team.Value;
                            break;
                        }
                    }
                }
            }

            // Keep team updated if we already know local player name
            if (!string.IsNullOrEmpty(_localPlayerName))
            {
                foreach (var player in players.EnumerateArray())
                {
                    if (string.Equals(GetString(player, "Name", "name"), _localPlayerName, StringComparison.OrdinalIgnoreCase))
                    {
                        var team = GetInt(player, "TeamNum", "teamNum");
                        if (team.HasValue) _localTeamNum = team.Value;
                        break;
                    }
                }
            }
        }

        private bool MatchesAnyLocalSteamId(JsonElement player)
        {
            var primaryId = GetString(player, "PrimaryId", "primaryId");
            if (string.IsNullOrEmpty(primaryId))
                return false;

            // Format is either "Steam|76561198000000001|0" or "76561198000000001"
            foreach (var part in primaryId.Split('|'))
            {
                if (_localSteamIds.Contains(part))
                    return true;
            }
            return false;
        }

        private void HandleGoalScored(JsonElement data, DateTime now, List<RocketLeagueAction> actions)
        {
            if (_isSavedReplay || _isIgnoredSession || IsIgnoredPlaylist() || _inGoalReplay || _isSpectator || !_matchStarted || string.IsNullOrEmpty(_localPlayerName))
                return;

            if (TryGetPropertyCI(data, out var scorer, "Scorer", "scorer") && scorer.ValueKind == JsonValueKind.Object)
            {
                var scorerName = GetString(scorer, "Name", "name");
                if (string.Equals(scorerName, _localPlayerName, StringComparison.OrdinalIgnoreCase))
                {
                    if (_isOvertime && _isEventEnabled("overtimeGoal"))
                    {
                        TryAddOrUpgradeBookmark(actions, BookmarkType.Goal, BookmarkSubtype.OvertimeGoal, "GoalScored (overtime)", now);
                    }
                    else if (_isEventEnabled("goal"))
                    {
                        TryAddOrUpgradeBookmark(actions, BookmarkType.Goal, null, "GoalScored (scorer)", now);
                    }
                }
            }

            if (TryGetPropertyCI(data, out var assister, "Assister", "assister") && assister.ValueKind == JsonValueKind.Object)
            {
                var assisterName = GetString(assister, "Name", "name");
                if (string.Equals(assisterName, _localPlayerName, StringComparison.OrdinalIgnoreCase) && _isEventEnabled("assist"))
                {
                    TryAddOrUpgradeBookmark(actions, BookmarkType.Assist, null, "GoalScored (assister)", now);
                }
            }
        }

        private void HandleStatfeedEvent(JsonElement data, DateTime now, List<RocketLeagueAction> actions)
        {
            if (_isSavedReplay || _isIgnoredSession || IsIgnoredPlaylist() || _inGoalReplay || _isSpectator || !_matchStarted || string.IsNullOrEmpty(_localPlayerName))
                return;

            if (!TryGetPropertyCI(data, out var mainTarget, "MainTarget", "mainTarget") || mainTarget.ValueKind != JsonValueKind.Object)
                return;

            var targetName = GetString(mainTarget, "Name", "name");
            if (!string.Equals(targetName, _localPlayerName, StringComparison.OrdinalIgnoreCase))
                return;

            var statEvent = GetString(data, "EventName", "eventName", "Type", "type");
            if (string.IsNullOrEmpty(statEvent))
                return;

            switch (statEvent)
            {
                case "Goal":
                    if (_isEventEnabled("goal"))
                        TryAddOrUpgradeBookmark(actions, BookmarkType.Goal, _isOvertime && _isEventEnabled("overtimeGoal") ? BookmarkSubtype.OvertimeGoal : null, "StatfeedEvent: Goal", now);
                    break;
                case "OvertimeGoal":
                    if (_isEventEnabled("overtimeGoal"))
                        TryAddOrUpgradeBookmark(actions, BookmarkType.Goal, BookmarkSubtype.OvertimeGoal, "StatfeedEvent: OvertimeGoal", now);
                    break;
                case "HatTrick":
                    if (_isEventEnabled("hatTrick"))
                        TryAddOrUpgradeBookmark(actions, BookmarkType.Goal, BookmarkSubtype.HatTrick, "StatfeedEvent: HatTrick", now);
                    break;
                case "AerialGoal":
                    if (_isEventEnabled("aerialGoal"))
                        TryAddOrUpgradeBookmark(actions, BookmarkType.Goal, BookmarkSubtype.AerialGoal, "StatfeedEvent: AerialGoal", now);
                    break;
                case "LongGoal":
                    if (_isEventEnabled("longGoal"))
                        TryAddOrUpgradeBookmark(actions, BookmarkType.Goal, BookmarkSubtype.LongGoal, "StatfeedEvent: LongGoal", now);
                    break;
                case "BicycleGoal":
                    if (_isEventEnabled("bicycleGoal"))
                        TryAddOrUpgradeBookmark(actions, BookmarkType.Goal, BookmarkSubtype.BicycleGoal, "StatfeedEvent: BicycleGoal", now);
                    break;
                case "BackwardsGoal":
                    if (_isEventEnabled("backwardsGoal"))
                        TryAddOrUpgradeBookmark(actions, BookmarkType.Goal, BookmarkSubtype.BackwardsGoal, "StatfeedEvent: BackwardsGoal", now);
                    break;
                case "TurtleGoal":
                    if (_isEventEnabled("turtleGoal"))
                        TryAddOrUpgradeBookmark(actions, BookmarkType.Goal, BookmarkSubtype.TurtleGoal, "StatfeedEvent: TurtleGoal", now);
                    break;
                case "PoolShot":
                    if (_isEventEnabled("poolShot"))
                        TryAddOrUpgradeBookmark(actions, BookmarkType.Goal, BookmarkSubtype.PoolShot, "StatfeedEvent: PoolShot", now);
                    break;
                case "Assist":
                    if (_isEventEnabled("assist"))
                        TryAddOrUpgradeBookmark(actions, BookmarkType.Assist, null, "StatfeedEvent: Assist", now);
                    break;
                case "Playmaker":
                    if (_isEventEnabled("playmaker"))
                        TryAddOrUpgradeBookmark(actions, BookmarkType.Assist, BookmarkSubtype.Playmaker, "StatfeedEvent: Playmaker", now);
                    break;
                case "Save":
                    if (_isEventEnabled("save"))
                        TryAddOrUpgradeBookmark(actions, BookmarkType.Save, null, "StatfeedEvent: Save", now);
                    break;
                case "EpicSave":
                    if (_isEventEnabled("epicSave"))
                        TryAddOrUpgradeBookmark(actions, BookmarkType.Save, BookmarkSubtype.EpicSave, "StatfeedEvent: EpicSave", now);
                    break;
                case "Savior":
                    if (_isEventEnabled("savior"))
                        TryAddOrUpgradeBookmark(actions, BookmarkType.Save, BookmarkSubtype.Savior, "StatfeedEvent: Savior", now);
                    break;
                case "Demolish":
                case "Demolition":
                    if (_isEventEnabled("demolition"))
                        TryAddOrUpgradeBookmark(actions, BookmarkType.Kill, BookmarkSubtype.Demolition, "StatfeedEvent: Demolition", now);
                    break;
                case "Extermination":
                    if (_isEventEnabled("extermination"))
                        TryAddOrUpgradeBookmark(actions, BookmarkType.Kill, BookmarkSubtype.Extermination, "StatfeedEvent: Extermination", now);
                    break;
                case "MVP":
                    if (_isEventEnabled("mvp"))
                        TryAddBookmark(actions, BookmarkType.Victory, BookmarkSubtype.Mvp, "StatfeedEvent: MVP", now);
                    break;
            }
        }

        private void StartMatch(DateTime now, List<RocketLeagueAction> actions)
        {
            _matchStarted = true;
            _matchFinished = false;
            var startAt = _pendingMatchStartAt ?? now;
            if (startAt > now)
                startAt = now;
            _matchStartedAt = startAt;
            _pendingMatchStartAt = null;
            var startedAgo = now - startAt;
            actions.Add(new RocketLeagueMatchStarted(_map, _mode, startedAgo));
        }

        private void EndActiveMatchIfNeeded(DateTime now, List<RocketLeagueAction> actions, int? winnerTeamNum, bool explicitEnd)
        {
            if (!_matchStarted || _matchFinished || _isSavedReplay || _isIgnoredSession || IsIgnoredPlaylist())
                return;

            _matchFinished = true;
            var (myScore, oppScore) = GetPerspectiveScores();

            MatchResult? result = null;
            if (winnerTeamNum.HasValue && winnerTeamNum.Value >= 0 && _localTeamNum.HasValue)
            {
                result = winnerTeamNum.Value == _localTeamNum.Value ? MatchResult.Win : MatchResult.Loss;
            }
            else if (winnerTeamNum == -1)
            {
                result = MatchResult.Draw;
            }
            else if (myScore.HasValue && oppScore.HasValue && myScore.Value != oppScore.Value)
            {
                result = myScore.Value > oppScore.Value ? MatchResult.Win : MatchResult.Loss;
            }

            bool finished = explicitEnd || (now - _matchStartedAt >= MinEarlyLeaveDuration);
            actions.Add(new RocketLeagueMatchEnded(result, myScore, oppScore, finished));
        }

        private void TryAddBookmark(List<RocketLeagueAction> actions, BookmarkType type, BookmarkSubtype? subtype, string reason, DateTime now, bool bypassDedupe = false)
        {
            if (!bypassDedupe && _lastEventTimes.TryGetValue(type, out var last) && now - last < EventDedupeWindow)
                return;

            _lastEventTimes[type] = now;
            _lastEventSubtypes[type] = subtype;
            actions.Add(new RocketLeagueBookmark(type, subtype, reason));
        }

        // Adds a new bookmark, or upgrades the subtype of a same-type bookmark emitted moments ago
        // (e.g. Goal + HatTrick / AerialGoal / OvertimeGoal, Save + EpicSave / Savior) so each play is one clean marker.
        private void TryAddOrUpgradeBookmark(List<RocketLeagueAction> actions, BookmarkType type, BookmarkSubtype? subtype, string reason, DateTime now)
        {
            if (_lastEventTimes.TryGetValue(type, out var last) && now - last < EventDedupeWindow)
            {
                if (subtype.HasValue)
                {
                    _lastEventSubtypes.TryGetValue(type, out var existingSubtype);
                    if (GetSubtypePriority(subtype.Value) > GetSubtypePriority(existingSubtype))
                    {
                        _lastEventSubtypes[type] = subtype;
                        actions.Add(new RocketLeagueBookmarkUpgrade(type, subtype.Value, reason));
                    }
                }
                return;
            }

            _lastEventTimes[type] = now;
            _lastEventSubtypes[type] = subtype;
            actions.Add(new RocketLeagueBookmark(type, subtype, reason));
        }

        private static int GetSubtypePriority(BookmarkSubtype? subtype) => subtype switch
        {
            null => 0,
            BookmarkSubtype.Demolition => 1,
            BookmarkSubtype.LongGoal or BookmarkSubtype.BackwardsGoal or BookmarkSubtype.AerialGoal => 5,
            BookmarkSubtype.BicycleGoal or BookmarkSubtype.TurtleGoal or BookmarkSubtype.PoolShot => 6,
            BookmarkSubtype.EpicSave => 6,
            BookmarkSubtype.HatTrick or BookmarkSubtype.Savior or BookmarkSubtype.Playmaker or BookmarkSubtype.Extermination => 8,
            BookmarkSubtype.OvertimeGoal or BookmarkSubtype.Mvp => 10,
            _ => 2,
        };

        private string? FormatEffectiveMode() =>
            _wentToOvertime && !string.IsNullOrEmpty(_mode) ? $"{_mode} (OT)" : _mode;

        private (int? MyScore, int? OpponentScore) GetPerspectiveScores()
        {
            if (!_team0Score.HasValue || !_team1Score.HasValue)
                return (null, null);

            if (_localTeamNum == 1)
                return (_team1Score, _team0Score);

            return (_team0Score, _team1Score);
        }

        private bool IsIgnoredPlaylist() =>
            !_recordFreeplayAndTraining &&
            (_isFreeplay || (_playlistId.HasValue && (_playlistId.Value <= 0 || IgnoredPlaylists.Contains(_playlistId.Value))));

        private void ResetMatchState()
        {
            _matchGuid = null;
            _matchStarted = false;
            _matchFinished = false;
            _pendingMatchStartAt = null;
            _isSavedReplay = false;
            _isIgnoredSession = false;
            _loggedIgnoredSession = false;
            _isFreeplay = false;
            _inGoalReplay = false;
            _isOvertime = false;
            _wentToOvertime = false;
            _isSpectator = false;
            _localPlayerName = null;
            _localTeamNum = null;
            _wasDemolished = false;
            _map = null;
            _mode = null;
            _team0Score = null;
            _team1Score = null;
            _playlistId = null;
            _lastEventTimes.Clear();
            _lastEventSubtypes.Clear();
        }

        public static string FormatArena(string arena)
        {
            if (ArenaNames.TryGetValue(arena, out var friendly))
                return friendly;

            var cleaned = arena.EndsWith("_P", StringComparison.OrdinalIgnoreCase)
                ? arena[..^2]
                : arena;
            return cleaned.Replace('_', ' ').Trim();
        }

        public static string? FormatPlaylist(int playlistId, bool includePractice = false)
        {
            if (PlaylistNames.TryGetValue(playlistId, out var name))
                return name;
            if (includePractice && PracticePlaylistNames.TryGetValue(playlistId, out var practiceName))
                return practiceName;
            return null;
        }

        private static bool TryGetPropertyCI(JsonElement obj, out JsonElement value, params string[] names)
        {
            if (obj.ValueKind == JsonValueKind.Object)
            {
                foreach (var name in names)
                {
                    if (obj.TryGetProperty(name, out value))
                        return true;
                }
                foreach (var prop in obj.EnumerateObject())
                {
                    foreach (var name in names)
                    {
                        if (prop.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                        {
                            value = prop.Value;
                            return true;
                        }
                    }
                }
            }
            value = default;
            return false;
        }

        private static string? GetString(JsonElement obj, params string[] names) =>
            TryGetPropertyCI(obj, out var v, names) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        private static int? GetInt(JsonElement obj, params string[] names) =>
            TryGetPropertyCI(obj, out var v, names) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int i) ? i : null;

        private static bool? GetBool(JsonElement obj, params string[] names) =>
            TryGetPropertyCI(obj, out var v, names) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False) ? v.GetBoolean() : null;
    }
}
