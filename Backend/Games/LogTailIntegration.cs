using Serilog;
using System.Text;
using Segra.Backend.Core.Models;

namespace Segra.Backend.Games
{
    /// <summary>
    /// Base class for game integrations that detect events by tailing a single log file.
    /// Handles file polling, rotation detection, and offset bookkeeping; subclasses only
    /// need to provide the log path and parse individual lines via <see cref="ProcessLine"/>.
    /// </summary>
    internal abstract class LogTailIntegration : Integration, IDisposable
    {
        private CancellationTokenSource? _cts;
        private Task? _tailTask;
        private int _shutdownStarted;
        private long _lastLength;
        private string? _currentPath;

        protected abstract string LogPrefix { get; }
        protected virtual int PollIntervalMs => 500;
        protected virtual int FileResolveTimeoutSec => 30;

        /// <summary>
        /// Returns the absolute path to the log file (or null if it cannot be resolved yet).
        /// Called repeatedly until a non-null path is returned or the integration shuts down.
        /// </summary>
        protected abstract string? ResolveLogPath();

        /// <summary>
        /// Called once per new line of log output. May be invoked concurrently across
        /// different files (after rotation), but never concurrently for the same file.
        /// </summary>
        protected abstract void ProcessLine(string line);

        /// <summary>
        /// Called when the integration starts watching a (newly resolved) log file.
        /// Override to reset per-session state.
        /// </summary>
        protected virtual void OnLogOpened(string path) { }

        /// <summary>
        /// Extended hook called on initial attach (<paramref name="isInitialAttach"/> = true) or after
        /// log truncation/rotation (<paramref name="isInitialAttach"/> = false). Returns the byte offset
        /// from which <see cref="TailLoop"/> should begin reading subsequent lines.
        /// </summary>
        protected virtual long OnLogOpened(string path, bool isInitialAttach)
        {
            OnLogOpened(path);
            if (!isInitialAttach)
                return 0;

            try { return new FileInfo(path).Length; }
            catch { return 0; }
        }

        /// <summary>
        /// Called once per polling cycle while tailing the active log file.
        /// </summary>
        protected virtual void OnPollTick() { }

        public override Task Start()
        {
            Interlocked.Exchange(ref _shutdownStarted, 0);
            _cts = new CancellationTokenSource();
            Log.Information($"[{LogPrefix}] Starting log-tail integration");
            _tailTask = Task.Run(() => TailLoop(_cts.Token));
            return Task.CompletedTask;
        }

        public override async Task Shutdown()
        {
            if (Interlocked.Exchange(ref _shutdownStarted, 1) != 0)
                return;

            Log.Information($"[{LogPrefix}] Shutting down log-tail integration");
            try
            {
                _cts?.Cancel();
            }
            catch { }

            if (_tailTask != null)
            {
                try
                {
                    await _tailTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                }
                catch { }
                _tailTask = null;
            }

            try
            {
                _cts?.Dispose();
            }
            catch { }
            _cts = null;
        }

        public void Dispose() => Shutdown().GetAwaiter().GetResult();

        private async Task TailLoop(CancellationToken token)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(FileResolveTimeoutSec);
            while (!token.IsCancellationRequested)
            {
                try
                {
                    string? path = ResolveLogPath();
                    if (path != null && File.Exists(path))
                    {
                        _currentPath = path;
                        // Start tailing from the exact byte offset consumed by OnLogOpened
                        _lastLength = OnLogOpened(path, isInitialAttach: true);
                        Log.Information($"[{LogPrefix}] Tailing log file: {path} (offset {_lastLength})");
                        break;
                    }

                    if (DateTime.UtcNow > deadline)
                    {
                        Log.Warning($"[{LogPrefix}] Log file not yet available, continuing to retry");
                        deadline = DateTime.UtcNow.AddSeconds(FileResolveTimeoutSec);
                    }
                }
                catch (Exception ex)
                {
                    Log.Warning($"[{LogPrefix}] Error resolving log path: {ex.Message}");
                }

                try { await Task.Delay(1000, token).ConfigureAwait(false); } catch { return; }
            }

            while (!token.IsCancellationRequested && _currentPath != null)
            {
                try
                {
                    // Re-resolve path: file may rotate or change between sessions
                    string? resolved = ResolveLogPath();
                    if (resolved != null && !string.Equals(resolved, _currentPath, StringComparison.OrdinalIgnoreCase))
                    {
                        Log.Information($"[{LogPrefix}] Log path changed: {_currentPath} -> {resolved}");
                        _currentPath = resolved;
                        _lastLength = OnLogOpened(resolved, isInitialAttach: false);
                    }

                    if (!File.Exists(_currentPath))
                    {
                        OnPollTick();
                        try { await Task.Delay(PollIntervalMs, token).ConfigureAwait(false); } catch { return; }
                        continue;
                    }

                    long currentLength;
                    try { currentLength = new FileInfo(_currentPath).Length; }
                    catch { try { await Task.Delay(PollIntervalMs, token).ConfigureAwait(false); } catch { return; } continue; }

                    if (currentLength < _lastLength)
                    {
                        Log.Information($"[{LogPrefix}] Log truncated, resetting offset");
                        _lastLength = OnLogOpened(_currentPath, isInitialAttach: false);
                    }

                    if (currentLength > _lastLength)
                    {
                        try
                        {
                            using var fs = new FileStream(_currentPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                            fs.Seek(_lastLength, SeekOrigin.Begin);
                            const int maxChunk = 16 * 1024 * 1024;
                            byte[] bytes = new byte[Math.Min(currentLength - _lastLength, maxChunk)];
                            int read = await fs.ReadAtLeastAsync(bytes, bytes.Length, false, token).ConfigureAwait(false);
                            int end = read > 0 ? Array.LastIndexOf(bytes, (byte)'\n', read - 1) : -1;
                            if (end < 0 && read == maxChunk)
                                end = read - 1;
                            if (end >= 0)
                            {
                                foreach (string rawLine in Encoding.UTF8.GetString(bytes, 0, end + 1).Split('\n'))
                                {
                                    if (token.IsCancellationRequested) break;
                                    string line = rawLine.TrimEnd('\r');
                                    if (string.IsNullOrWhiteSpace(line)) continue;
                                    try
                                    {
                                        ProcessLine(line);
                                    }
                                    catch (Exception ex)
                                    {
                                        Log.Warning($"[{LogPrefix}] Error processing line: {ex.Message}");
                                    }
                                }
                                _lastLength += end + 1;
                            }
                        }
                        catch (IOException ex)
                        {
                            Log.Debug($"[{LogPrefix}] Read IO error (will retry): {ex.Message}");
                        }
                    }

                    if (!token.IsCancellationRequested)
                        OnPollTick();
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    Log.Warning($"[{LogPrefix}] Tail loop error: {ex.Message}");
                }

                try { await Task.Delay(PollIntervalMs, token).ConfigureAwait(false); } catch { return; }
            }
        }

        protected void AddBookmark(BookmarkType type)
        {
            var recording = AppState.Instance.Recording;
            if (recording == null)
            {
                return;
            }

            // Compensate for the average polling lag — on a PollIntervalMs cycle the
            // line we just read was on average half an interval old.
            var compensation = TimeSpan.FromMilliseconds(PollIntervalMs / 2.0);

            var bookmark = new Bookmark
            {
                Type = type,
                Time = (DateTime.Now - recording.StartTime) - compensation
            };
            recording.AddBookmark(bookmark);
            Log.Information($"[{LogPrefix}] BOOKMARK ADDED: {type} at {bookmark.Time} (compensated -{compensation.TotalMilliseconds:F0}ms)");
        }
    }
}
