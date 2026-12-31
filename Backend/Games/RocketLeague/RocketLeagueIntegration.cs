using System.Net.Sockets;
using Serilog;
using Segra.Backend.Core.Models;

namespace Segra.Backend.Games.RocketLeague
{
    /// <summary>
    /// Connects to Rocket League's official local Psyonix Stats API (configured via <c>TAStatsAPI.ini</c>, default TCP port 49123).
    /// Tracks individual matches via <see cref="MatchTracker"/> for per-match session splitting and adds timeline bookmarks
    /// for goals, assists, saves, epic saves, hat tricks, demolitions, and being demolished.
    /// </summary>
    internal class RocketLeagueIntegration : Integration
    {
        private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(3);
        private static readonly TimeSpan EventTimeCompensation = TimeSpan.FromSeconds(0.5);

        private readonly MatchTracker _matches = new();
        private CancellationTokenSource? _cts;
        private Task? _loopTask;

        public override Task Start()
        {
            _cts = new CancellationTokenSource();
            var setup = RocketLeagueStatsConfig.EnsureEnabled(ExePath);

            if (setup.RestartRequired)
            {
                Log.Information("[RL] Rocket League Stats API was just enabled in TAStatsAPI.ini. If Rocket League was already open, restart it once to start streaming match & event telemetry.");
            }
            else
            {
                Log.Information($"[RL] Starting Rocket League Stats API integration on 127.0.0.1:{setup.Port}");
            }

            _loopTask = Task.Run(() => RunLoopAsync(setup.Port, _cts.Token));
            return Task.CompletedTask;
        }

        public override async Task Shutdown()
        {
            Log.Information("[RL] Shutting down Rocket League Stats API integration");
            _cts?.Cancel();

            if (_loopTask != null)
            {
                try
                {
                    await _loopTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                }
                catch
                {
                    // ignore shutdown cancellation/timeout
                }
                _loopTask = null;
            }

            if (_matches.IsRunning)
                _matches.End();

            _cts?.Dispose();
            _cts = null;
        }

        private async Task RunLoopAsync(int port, CancellationToken token)
        {
            var localPlayerIds = RocketLeagueStatsConfig.FindLocalPlayerIds();
            if (localPlayerIds.Count > 0)
                Log.Debug($"[RL] Found {localPlayerIds.Count} local Steam/Epic account ID(s) for player matching");

            var buffer = new byte[16384];

            while (!token.IsCancellationRequested)
            {
                using var client = new TcpClient();
                try
                {
                    using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    connectCts.CancelAfter(TimeSpan.FromSeconds(2));
                    await client.ConnectAsync("127.0.0.1", port, connectCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
                catch
                {
                    try
                    {
                        await Task.Delay(ReconnectDelay, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    continue;
                }

                Log.Information($"[RL] Connected to Rocket League Stats API on 127.0.0.1:{port}");
                var rlSettings = Settings.Instance.GameIntegrations.RocketLeague;
                bool recordFreeplayAndTraining = rlSettings.GetOption("recordFreeplayAndTraining", defaultValue: false);
                if (!recordFreeplayAndTraining && AppState.Instance.Recording is { } activeRecording)
                    activeRecording.DiscardWhenNoMatches = true;

                var framer = new RocketLeagueJsonFramer();
                var session = new RocketLeagueStatsSession(
                    localPlayerIds,
                    recordFreeplayAndTraining,
                    isEventEnabled: key => Settings.Instance.GameIntegrations.RocketLeague.IsEventEnabled(key, defaultValue: true));

                try
                {
                    await using var stream = client.GetStream();
                    while (!token.IsCancellationRequested)
                    {
                        int read = await stream.ReadAsync(buffer, token).ConfigureAwait(false);
                        if (read == 0)
                            break;

                        var now = DateTime.Now;
                        foreach (var message in framer.Append(buffer.AsSpan(0, read)))
                        {
                            var actions = session.Feed(message, now);
                            foreach (var action in actions)
                                ApplyAction(action, now);
                        }
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Log.Debug($"[RL] Stats API stream disconnected: {ex.Message}");
                }

                if (_matches.IsRunning)
                    _matches.End();

                try
                {
                    await Task.Delay(ReconnectDelay, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        private void ApplyAction(RocketLeagueAction action, DateTime now)
        {
            switch (action)
            {
                case RocketLeagueMatchStarted started:
                    Log.Information($"[RL] Match started (Map={started.Map ?? "unknown"}, Mode={started.Mode ?? "unknown"})");
                    _matches.Start(m =>
                    {
                        m.Map = started.Map;
                        m.Mode = started.Mode;
                    }, startedAgo: started.StartedAgo);
                    break;

                case RocketLeagueMatchCancelled cancelled:
                    Log.Information($"[RL] Match cancelled: {cancelled.Reason}");
                    _matches.Discard();
                    break;

                case RocketLeagueMatchIgnored ignored:
                    if (AppState.Instance.Recording is { } currentRecording)
                        currentRecording.SawIgnoredPractice = true;
                    Log.Debug($"[RL] Ignoring non-match session ({ignored.Reason}, Arena={ignored.Arena ?? "unknown"}, Players={ignored.PlayerCount})");
                    break;

                case RocketLeagueMatchUpdated updated:
                    _matches.Update(m =>
                    {
                        if (!string.IsNullOrEmpty(updated.Map)) m.Map = updated.Map;
                        if (!string.IsNullOrEmpty(updated.Mode)) m.Mode = updated.Mode;
                        if (updated.Score.HasValue) m.Score = updated.Score.Value;
                        if (updated.OpponentScore.HasValue) m.OpponentScore = updated.OpponentScore.Value;
                    });
                    break;

                case RocketLeagueMatchEnded ended:
                    Log.Information($"[RL] Match ended (Result={ended.Result?.ToString() ?? "unknown"}, Score={ended.Score}-{ended.OpponentScore}, Finished={ended.Finished})");
                    _matches.End(m =>
                    {
                        if (ended.Result.HasValue) m.Result = ended.Result.Value;
                        if (ended.Score.HasValue) m.Score = ended.Score.Value;
                        if (ended.OpponentScore.HasValue) m.OpponentScore = ended.OpponentScore.Value;
                    }, finished: ended.Finished);
                    break;

                case RocketLeagueBookmark bm:
                    AddBookmark(bm.Type, bm.Subtype, now, bm.Reason);
                    break;

                case RocketLeagueBookmarkUpgrade upgrade:
                    UpgradeRecentBookmark(upgrade.Type, upgrade.Subtype, now, upgrade.Reason);
                    break;
            }
        }

        private static void AddBookmark(BookmarkType type, BookmarkSubtype? subtype, DateTime now, string reason)
        {
            var recording = AppState.Instance.Recording;
            if (recording == null)
            {
                Log.Debug($"[RL] No active recording, skipping {type} bookmark ({reason})");
                return;
            }

            var time = now - recording.StartTime - EventTimeCompensation;
            if (time < TimeSpan.Zero)
                time = TimeSpan.Zero;

            recording.AddBookmark(new Bookmark
            {
                Type = type,
                Subtype = subtype,
                Time = time
            });
            Log.Information($"[RL] BOOKMARK ADDED: {type}{(subtype != null ? $" ({subtype})" : "")} at {time} [{reason}]");
        }

        private static void UpgradeRecentBookmark(BookmarkType type, BookmarkSubtype subtype, DateTime now, string reason)
        {
            var recording = AppState.Instance.Recording;
            if (recording == null)
                return;

            var time = now - recording.StartTime - EventTimeCompensation;
            if (time < TimeSpan.Zero)
                time = TimeSpan.Zero;

            bool upgraded = false;
            recording.UpdateBookmarks(list =>
            {
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    if (list[i].Type == type && Math.Abs((time - list[i].Time).TotalSeconds) <= 6)
                    {
                        list[i].Subtype = subtype;
                        upgraded = true;
                        break;
                    }
                }
            });

            if (upgraded)
            {
                Log.Information($"[RL] BOOKMARK UPGRADED: {type} -> {subtype} [{reason}]");
            }
            else
            {
                AddBookmark(type, subtype, now, reason);
            }
        }
    }
}
