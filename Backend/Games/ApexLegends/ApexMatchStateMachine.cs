using Segra.Backend.Core.Models;

namespace Segra.Backend.Games.ApexLegends
{
    internal enum ApexMatchState
    {
        Idle,
        PreMatch,
        InMatch,
        TentativeEnd
    }

    internal abstract record ApexMatchAction;
    internal sealed record ApexMatchStarted(TimeSpan StartedAgo) : ApexMatchAction;
    internal sealed record ApexMatchStatsUpdated(MatchResult? Result, int Kills, int Deaths, int Assists) : ApexMatchAction;
    internal sealed record ApexMatchEnded(MatchResult? Result, int Kills, int Deaths, int Assists, bool Finished) : ApexMatchAction;

    /// <summary>
    /// Tracks Apex Legends match boundaries from scene samples (Lobby / PreMatch / InMatch / MatchSummary)
    /// so Segra can split each match into its own video via <see cref="MatchTracker"/> and populate K/D/A + Win/Loss.
    ///
    /// Designed to be resilient against:
    /// - Opening ESC settings, inventory, or the full map mid-match (treated as neutral <see cref="ApexSceneKind.Other"/>).
    /// - Re-queueing straight into the next match from Match Summary without visiting the lobby.
    /// - Joining/starting recording mid-match (HUD resume after 3 s of continuous in-match HUD).
    /// - Brief UI glitches when transitioning between spectating and summary screens.
    /// </summary>
    internal sealed class ApexMatchStateMachine
    {
        private static readonly TimeSpan PreMatchTimeout = TimeSpan.FromSeconds(180);
        private static readonly TimeSpan HudResumeConfirmDuration = TimeSpan.FromSeconds(3);
        private static readonly TimeSpan LobbyEndConfirmDuration = TimeSpan.FromSeconds(4);
        private static readonly TimeSpan SummaryEndConfirmDuration = TimeSpan.FromSeconds(8);
        private static readonly TimeSpan MinFinishedMatchDuration = TimeSpan.FromSeconds(20);

        private ApexMatchState _state = ApexMatchState.Idle;
        private DateTime? _preMatchStartedAt;
        private DateTime? _matchStartedAt;
        private DateTime? _hudStreakStart;
        private int _hudStreakCount;
        private int _lobbyStreakCount;
        private DateTime? _tentativeEndStartedAt;
        private bool _tentativeEndWasLobby;

        private MatchResult? _result;
        private int _kills;
        private int _deaths;
        private int _assists;

        public ApexMatchState State => _state;

        /// <summary>
        /// Combat banner OCR is strictly gated to active gameplay so menus, lobbies, and summary screens never create false bookmarks.
        /// </summary>
        public bool AllowCombatEvents => _state == ApexMatchState.InMatch;

        public List<ApexMatchAction> FeedScene(ApexSceneKind scene, DateTime now)
        {
            var actions = new List<ApexMatchAction>();

            switch (_state)
            {
                case ApexMatchState.Idle:
                    HandleIdle(scene, now, actions);
                    break;

                case ApexMatchState.PreMatch:
                    HandlePreMatch(scene, now, actions);
                    break;

                case ApexMatchState.InMatch:
                    HandleInMatch(scene, now, actions);
                    break;

                case ApexMatchState.TentativeEnd:
                    HandleTentativeEnd(scene, now, actions);
                    break;
            }

            return actions;
        }

        public ApexMatchStatsUpdated? RecordEvent(BookmarkType type, MatchResult? outcome = null)
        {
            if (_state is not (ApexMatchState.InMatch or ApexMatchState.TentativeEnd))
                return null;

            bool changed = false;
            switch (type)
            {
                case BookmarkType.Kill:
                    _kills++;
                    changed = true;
                    break;
                case BookmarkType.Death:
                    _deaths++;
                    changed = true;
                    break;
                case BookmarkType.Assist:
                    _assists++;
                    changed = true;
                    break;
                case BookmarkType.Victory:
                    _result = MatchResult.Win;
                    changed = true;
                    break;
            }

            if (outcome.HasValue && _result != MatchResult.Win)
            {
                _result = outcome.Value;
                changed = true;
            }

            return changed ? new ApexMatchStatsUpdated(_result, _kills, _deaths, _assists) : null;
        }

        public ApexMatchEnded? FlushOnShutdown(DateTime now)
        {
            if (_state is not (ApexMatchState.InMatch or ApexMatchState.TentativeEnd))
                return null;

            bool finished = _state == ApexMatchState.TentativeEnd ||
                            (_matchStartedAt.HasValue && now - _matchStartedAt.Value >= MinFinishedMatchDuration);
            var ended = new ApexMatchEnded(_result, _kills, _deaths, _assists, finished);
            ResetToIdle();
            return ended;
        }

        private void HandleIdle(ApexSceneKind scene, DateTime now, List<ApexMatchAction> actions)
        {
            if (scene == ApexSceneKind.PreMatch)
            {
                _state = ApexMatchState.PreMatch;
                _preMatchStartedAt = now;
                _hudStreakCount = 0;
                _hudStreakStart = null;
                _lobbyStreakCount = 0;
                return;
            }

            if (scene == ApexSceneKind.InMatch)
            {
                _hudStreakStart ??= now;
                _hudStreakCount++;
                if (now - _hudStreakStart.Value >= HudResumeConfirmDuration && _hudStreakCount >= 2)
                {
                    StartMatch(_hudStreakStart.Value, now, actions);
                }
                return;
            }

            _hudStreakStart = null;
            _hudStreakCount = 0;
        }

        private void HandlePreMatch(ApexSceneKind scene, DateTime now, List<ApexMatchAction> actions)
        {
            if (scene == ApexSceneKind.Lobby)
            {
                _lobbyStreakCount++;
                if (_lobbyStreakCount >= 2)
                {
                    // Cancelled matchmaking / returned to lobby before match began
                    ResetToIdle();
                }
                return;
            }

            _lobbyStreakCount = 0;

            if (scene == ApexSceneKind.InMatch)
            {
                _hudStreakCount++;
                if (_hudStreakCount >= 2)
                {
                    StartMatch(_preMatchStartedAt ?? now, now, actions);
                }
                return;
            }

            _hudStreakCount = 0;

            if (_preMatchStartedAt.HasValue && now - _preMatchStartedAt.Value > PreMatchTimeout)
            {
                ResetToIdle();
            }
        }

        private void HandleInMatch(ApexSceneKind scene, DateTime now, List<ApexMatchAction> actions)
        {
            if (scene == ApexSceneKind.Lobby)
            {
                _lobbyStreakCount++;
                if (_lobbyStreakCount >= 2)
                {
                    _state = ApexMatchState.TentativeEnd;
                    _tentativeEndStartedAt = now;
                    _tentativeEndWasLobby = true;
                    _hudStreakCount = 0;
                }
                return;
            }

            _lobbyStreakCount = 0;

            if (scene == ApexSceneKind.MatchSummary)
            {
                _state = ApexMatchState.TentativeEnd;
                _tentativeEndStartedAt = now;
                _tentativeEndWasLobby = false;
                _hudStreakCount = 0;
                return;
            }

            if (scene == ApexSceneKind.PreMatch && _matchStartedAt.HasValue && now - _matchStartedAt.Value >= MinFinishedMatchDuration)
            {
                // Queued straight into the next match without returning to lobby
                EndMatch(now, actions, finished: true);
                _state = ApexMatchState.PreMatch;
                _preMatchStartedAt = now;
            }
        }

        private void HandleTentativeEnd(ApexSceneKind scene, DateTime now, List<ApexMatchAction> actions)
        {
            if (scene == ApexSceneKind.InMatch)
            {
                _hudStreakCount++;
                if (_hudStreakCount >= 2)
                {
                    // False alarm or still playing — resume current match
                    _state = ApexMatchState.InMatch;
                    _tentativeEndStartedAt = null;
                    _lobbyStreakCount = 0;
                }
                return;
            }

            _hudStreakCount = 0;

            if (scene == ApexSceneKind.PreMatch)
            {
                // Straight into next match's Legend Select
                EndMatch(now, actions, finished: true);
                _state = ApexMatchState.PreMatch;
                _preMatchStartedAt = now;
                return;
            }

            if (scene == ApexSceneKind.Lobby)
                _tentativeEndWasLobby = true;

            var threshold = _tentativeEndWasLobby ? LobbyEndConfirmDuration : SummaryEndConfirmDuration;
            if (_tentativeEndStartedAt.HasValue && now - _tentativeEndStartedAt.Value >= threshold)
            {
                EndMatch(now, actions, finished: true);
            }
        }

        private void StartMatch(DateTime startedAt, DateTime now, List<ApexMatchAction> actions)
        {
            _state = ApexMatchState.InMatch;
            _matchStartedAt = startedAt;
            _preMatchStartedAt = null;
            _hudStreakStart = null;
            _hudStreakCount = 0;
            _lobbyStreakCount = 0;
            _tentativeEndStartedAt = null;
            _result = null;
            _kills = 0;
            _deaths = 0;
            _assists = 0;

            var startedAgo = now > startedAt ? now - startedAt : TimeSpan.Zero;
            actions.Add(new ApexMatchStarted(startedAgo));
        }

        private void EndMatch(DateTime now, List<ApexMatchAction> actions, bool finished)
        {
            bool qualifiesAsFinished = finished &&
                                       (!_matchStartedAt.HasValue || now - _matchStartedAt.Value >= MinFinishedMatchDuration);
            actions.Add(new ApexMatchEnded(_result, _kills, _deaths, _assists, qualifiesAsFinished));
            ResetToIdle();
        }

        private void ResetToIdle()
        {
            _state = ApexMatchState.Idle;
            _preMatchStartedAt = null;
            _matchStartedAt = null;
            _hudStreakStart = null;
            _hudStreakCount = 0;
            _lobbyStreakCount = 0;
            _tentativeEndStartedAt = null;
            _tentativeEndWasLobby = false;
            _result = null;
            _kills = 0;
            _deaths = 0;
            _assists = 0;
        }
    }
}
