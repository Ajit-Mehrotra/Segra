using System.Runtime.InteropServices.WindowsRuntime;
using global::Windows.Graphics.Imaging;
using global::Windows.Media.Ocr;
using ObsKit.NET.Sources;
using Segra.Backend.Core.Models;
using Segra.Backend.Recorder;
using Serilog;

namespace Segra.Backend.Games.Peak
{
    /// <summary>
    /// PEAK integration combining deterministic Unity Player.log tailing (per-run splitting, Airport lobby
    /// filtering, Campfire checkpoints, Biome transitions, Scoutmaster spawns, Revives, and Badges) with
    /// lightweight 1 Hz Windows OCR while inside a climb run (for local Deaths, non-host Biome banners,
    /// and End Screen Victory / Defeat detection on PEAK v3.2+).
    /// </summary>
    internal sealed class PeakIntegration : LogTailIntegration
    {
        private const int OcrPollIntervalMs = 1000;
        private const int BootstrapTailBytes = 2 * 1024 * 1024;
        private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(3);
        private static readonly TimeSpan OcrEventCompensation = TimeSpan.FromSeconds(0.5);

        private readonly object _sync = new();
        private readonly MatchTracker _matches = new();
        private readonly PeakLogParser _parser;
        private readonly OcrEngine? _ocrEngine;

        private CancellationTokenSource? _ocrCts;
        private Task? _ocrTask;
        private DateTime _lastHeartbeatUtc = DateTime.MinValue;
        private bool _shuttingDown;

        private readonly record struct PixelRect(int X, int Y, int Width, int Height);
        private sealed record CroppedBgra(byte[] Pixels, int Width, int Height);

        protected override string LogPrefix => "PEAK";
        protected override int PollIntervalMs => 350;

        public PeakIntegration()
        {
            _parser = new PeakLogParser(eventKey =>
                Settings.Instance.GameIntegrations.Peak.IsEventEnabled(eventKey, defaultValue: true));

            try
            {
                // PEAK's HUD strings are English; prefer en-US first so non-Latin Windows profiles still read them accurately
                _ocrEngine = OcrEngine.TryCreateFromLanguage(new global::Windows.Globalization.Language("en-US"))
                             ?? OcrEngine.TryCreateFromUserProfileLanguages();
            }
            catch (Exception ex)
            {
                Log.Warning($"[PEAK] Windows OCR engine initialization failed ({ex.Message}); running in Player.log-only mode");
                _ocrEngine = null;
            }

            if (_ocrEngine == null)
                Log.Warning("[PEAK] Windows OCR engine unavailable; running in Player.log-only mode");
        }

        private static bool KeepAirportLobby =>
            Settings.Instance.GameIntegrations.Peak.GetOption("keepAirportLobby", defaultValue: false);

        protected override string? ResolveLogPath()
        {
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrEmpty(userProfile))
                return null;

            string path = Path.Combine(userProfile, "AppData", "LocalLow", "LandCrab", "PEAK", "Player.log");
            return File.Exists(path) ? path : null;
        }

        public override Task Start()
        {
            lock (_sync)
                _shuttingDown = false;

            if (_ocrEngine != null)
            {
                _ocrCts = new CancellationTokenSource();
                _ocrTask = Task.Run(() => OcrLoopAsync(_ocrCts.Token));
            }

            return base.Start();
        }

        public override async Task Shutdown()
        {
            // Flush active run synchronously BEFORE any await so MatchTracker updates while
            // AppState.Instance.Recording is still set (OBSService nulls Recording right after invoking Shutdown).
            lock (_sync)
            {
                if (!_shuttingDown)
                {
                    _shuttingDown = true;
                    var finalEnd = _parser.FlushOnShutdown();
                    if (finalEnd != null)
                        ApplyAction(finalEnd, TimeSpan.Zero, DateTime.Now, isShutdownFlush: true);
                    else if (_matches.IsRunning)
                        _matches.End(finished: false);
                }
            }

            if (_ocrCts != null)
            {
                try { _ocrCts.Cancel(); } catch { }
            }

            if (_ocrTask != null)
            {
                try { await _ocrTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
                _ocrTask = null;
            }

            _ocrCts?.Dispose();
            _ocrCts = null;

            await base.Shutdown().ConfigureAwait(false);
        }

        protected override long OnLogOpened(string path, bool isInitialAttach)
        {
            if (!isInitialAttach)
            {
                // Log truncated or rotated (e.g., PEAK restarted): end any stale active run and read the new log from byte 0
                lock (_sync)
                {
                    if (!_shuttingDown)
                    {
                        var staleEnd = _parser.FlushOnShutdown();
                        if (staleEnd != null)
                            ApplyAction(staleEnd, TimeSpan.Zero, DateTime.Now, isShutdownFlush: false);
                    }
                }
                return 0;
            }

            // Initial attach: scan up to the last 2 MB to recover current scene/player without replaying old bookmarks,
            // returning the exact byte position read so TailLoop neither skips nor double-processes any bytes.
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                long startOffset = Math.Max(0, fs.Length - BootstrapTailBytes);
                fs.Seek(startOffset, SeekOrigin.Begin);
                using var reader = new StreamReader(fs);

                // Discard the first potentially partial line when seeking mid-file
                if (startOffset > 0)
                    reader.ReadLine();

                var recentLines = new List<string>();
                while (reader.ReadLine() is { } line)
                    recentLines.Add(line);

                long consumedOffset = fs.Position;
                var now = DateTime.Now;
                lock (_sync)
                {
                    if (!_shuttingDown)
                    {
                        foreach (var action in _parser.BootstrapFromRecentLines(recentLines, now))
                            ApplyAction(action, TimeSpan.Zero, now, isShutdownFlush: false);
                    }
                }
                return consumedOffset;
            }
            catch (Exception ex)
            {
                Log.Debug($"[PEAK] Could not bootstrap state from Player.log tail: {ex.Message}");
                try { return new FileInfo(path).Length; } catch { return 0; }
            }
        }

        protected override void ProcessLine(string line)
        {
            var compensation = TimeSpan.FromMilliseconds(PollIntervalMs / 2.0);
            var now = DateTime.Now;
            lock (_sync)
            {
                if (_shuttingDown)
                    return;

                foreach (var action in _parser.ProcessLine(line, now))
                    ApplyAction(action, compensation, now, isShutdownFlush: false);
            }
        }

        protected override void OnPollTick()
        {
            var utcNow = DateTime.UtcNow;
            if (utcNow - _lastHeartbeatUtc < HeartbeatInterval)
                return;

            lock (_sync)
            {
                if (_shuttingDown || !_parser.InRun || !_matches.IsRunning)
                    return;

                _lastHeartbeatUtc = utcNow;
                // Keep GameMatch.EndTime advancing continuously so Alt+F4 / crash never truncates a climb
                _matches.Update(_ => { });
            }
        }

        private async Task OcrLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    bool shouldPoll;
                    bool inEndScreen;
                    bool currentlyDead;
                    int runGen;
                    lock (_sync)
                    {
                        shouldPoll = !_shuttingDown && _parser.InRun && !(_parser.InEndScreen && _parser.VictoryRecorded);
                        inEndScreen = _parser.InEndScreen;
                        currentlyDead = _parser.IsLocalPlayerDead;
                        runGen = _parser.RunGeneration;
                    }

                    if (shouldPoll)
                    {
                        await PollHudOnceAsync(inEndScreen, currentlyDead, runGen, token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Log.Debug($"[PEAK] OCR poll error: {ex.Message}");
                }

                try
                {
                    await Task.Delay(OcrPollIntervalMs, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        private async Task PollHudOnceAsync(bool inEndScreen, bool currentlyDead, int expectedRunGen, CancellationToken token)
        {
            var gameCapture = OBSService.GameCaptureSource;
            bool useGameCapture = gameCapture is { IsHooked: true, Width: > 0, Height: > 0 };

            CroppedBgra? centerCrop;
            CroppedBgra? spectateCrop;

            if (useGameCapture)
            {
                int srcW = (int)gameCapture!.Width;
                int srcH = (int)gameCapture.Height;
                centerCrop = CaptureRect(gameCapture, GetCenterBannerRect(srcW, srcH));
                spectateCrop = inEndScreen ? null : CaptureRect(gameCapture, GetSpectateHudRect(srcW, srcH));
            }
            else
            {
                var canvas = OBSService.TakeCanvasScreenshot();
                if (canvas is not { Width: > 0, Height: > 0 })
                    return;
                int srcW = (int)canvas.Width;
                int srcH = (int)canvas.Height;
                centerCrop = CropFromFrame(canvas, GetCenterBannerRect(srcW, srcH));
                spectateCrop = inEndScreen ? null : CropFromFrame(canvas, GetSpectateHudRect(srcW, srcH));
            }

            var capturedAt = DateTime.Now;
            string? centerText = await RecognizeRectAsync(centerCrop, token).ConfigureAwait(false);
            if (token.IsCancellationRequested)
                return;

            var centerEvent = PeakHudClassifier.ClassifyCenterBanner(centerText, inEndScreen);

            PeakHudEvent? spectateEvent = null;
            if (!inEndScreen && spectateCrop != null)
            {
                string? spectateText = await RecognizeRectAsync(spectateCrop, token).ConfigureAwait(false);
                if (token.IsCancellationRequested)
                    return;
                spectateEvent = PeakHudClassifier.ClassifySpectateBanner(spectateText, currentlyDead);
            }

            if (centerEvent == null && spectateEvent == null)
                return;

            lock (_sync)
            {
                // Discard stale OCR observations if we shut down or switched runs while OCR was running
                if (_shuttingDown || _parser.RunGeneration != expectedRunGen)
                    return;

                if (centerEvent != null)
                {
                    foreach (var action in _parser.ProcessHudEvent(centerEvent, capturedAt))
                        ApplyAction(action, OcrEventCompensation, capturedAt, isShutdownFlush: false);
                }
                if (spectateEvent != null)
                {
                    foreach (var action in _parser.ProcessHudEvent(spectateEvent, capturedAt))
                        ApplyAction(action, OcrEventCompensation, capturedAt, isShutdownFlush: false);
                }
            }
        }

        private void ApplyAction(PeakSessionAction action, TimeSpan compensation, DateTime eventTime, bool isShutdownFlush)
        {
            switch (action)
            {
                case PeakRunStarted started:
                    Log.Information($"[PEAK] Run started (Map={started.Map}, Mode={started.Mode})");
                    _lastHeartbeatUtc = DateTime.UtcNow;
                    _matches.Start(m =>
                    {
                        m.Map = started.Map;
                        m.Mode = started.Mode;
                        m.Deaths = 0;
                    });
                    break;

                case PeakRunUpdated updated:
                    _lastHeartbeatUtc = DateTime.UtcNow;
                    _matches.Update(m =>
                    {
                        if (!string.IsNullOrEmpty(updated.Map)) m.Map = updated.Map;
                        if (!string.IsNullOrEmpty(updated.Mode)) m.Mode = updated.Mode;
                        if (updated.Result.HasValue) m.Result = updated.Result.Value;
                        m.Deaths = updated.Deaths;
                    });
                    break;

                case PeakRunEnded ended:
                    Log.Information($"[PEAK] Run ended (Map={ended.Map ?? "unknown"}, Mode={ended.Mode ?? "unknown"}, Result={ended.Result?.ToString() ?? "unknown"}, Deaths={ended.Deaths}, Finished={ended.Finished})");
                    _matches.End(m =>
                    {
                        if (!string.IsNullOrEmpty(ended.Map)) m.Map = ended.Map;
                        if (!string.IsNullOrEmpty(ended.Mode)) m.Mode = ended.Mode;
                        if (ended.Result.HasValue) m.Result = ended.Result.Value;
                        m.Deaths = ended.Deaths;
                    }, finished: !isShutdownFlush && ended.Finished);
                    break;

                case PeakBookmarkAction bm:
                    AddPeakBookmark(bm.Type, bm.Subtype, compensation, eventTime, bm.Reason);
                    break;

                case PeakEndScreenOpened:
                    Log.Information("[PEAK] End screen opened (Scouting Report)");
                    _matches.Update(_ => { });
                    break;

                case PeakIgnoredLobbyObserved:
                    MarkIgnoredLobby();
                    break;
            }
        }

        private static void MarkIgnoredLobby()
        {
            var recording = AppState.Instance.Recording;
            if (recording == null)
                return;

            // Only arm Airport-lobby auto-discard once we have actually observed PEAK in Airport/Title
            recording.DiscardWhenNoMatches = !KeepAirportLobby;
            recording.SawIgnoredPractice = true;
        }

        private static void AddPeakBookmark(BookmarkType type, BookmarkSubtype? subtype, TimeSpan compensation, DateTime eventTime, string reason)
        {
            var recording = AppState.Instance.Recording;
            if (recording == null)
            {
                Log.Debug($"[PEAK] No active recording, skipping {type} bookmark ({reason})");
                return;
            }

            var time = eventTime - recording.StartTime - compensation;
            if (time < TimeSpan.Zero)
                time = TimeSpan.Zero;

            recording.AddBookmark(new Bookmark
            {
                Type = type,
                Subtype = subtype,
                Time = time
            });
            Log.Information($"[PEAK] BOOKMARK ADDED: {type}{(subtype != null ? $" ({subtype})" : "")} at {time} [{reason}]");
        }

        // Upper-center banner region (biome hero title, YOU PEAKED / YOU WIN, SCOUTING REPORT)
        private static PixelRect GetCenterBannerRect(int w, int h)
        {
            int rw = (int)(w * 0.62);
            int x = (w - rw) / 2;
            int y = (int)(h * 0.08);
            int rh = (int)(h * 0.42);
            return ClampRect(x, y, rw, rh, w, h);
        }

        // Bottom-center HUD region (spectating: <name> / death status)
        private static PixelRect GetSpectateHudRect(int w, int h)
        {
            int rw = (int)(w * 0.45);
            int x = (w - rw) / 2;
            int y = (int)(h * 0.72);
            int rh = (int)(h * 0.24);
            return ClampRect(x, y, rw, rh, w, h);
        }

        private static PixelRect ClampRect(int x, int y, int rw, int rh, int srcW, int srcH)
        {
            x = Math.Clamp(x, 0, Math.Max(srcW - 1, 0));
            y = Math.Clamp(y, 0, Math.Max(srcH - 1, 0));
            rw = Math.Clamp(rw, 1, Math.Max(srcW - x, 1));
            rh = Math.Clamp(rh, 1, Math.Max(srcH - y, 1));
            return new PixelRect(x, y, rw, rh);
        }

        private static CroppedBgra? CaptureRect(GameCapture source, PixelRect rect)
        {
            var shot = source.TakeScreenshot((uint)rect.X, (uint)rect.Y, (uint)rect.Width, (uint)rect.Height);
            if (shot == null || shot.Width == 0 || shot.Height == 0)
                return null;
            return new CroppedBgra(shot.Pixels, (int)shot.Width, (int)shot.Height);
        }

        private static CroppedBgra? CropFromFrame(ScreenshotData frame, PixelRect rect)
        {
            int fw = (int)frame.Width;
            int fh = (int)frame.Height;
            if (rect.X + rect.Width > fw || rect.Y + rect.Height > fh)
                return null;

            var dest = new byte[rect.Width * rect.Height * 4];
            int rowBytes = rect.Width * 4;
            for (int y = 0; y < rect.Height; y++)
                Buffer.BlockCopy(frame.Pixels, ((rect.Y + y) * fw + rect.X) * 4, dest, y * rowBytes, rowBytes);
            return new CroppedBgra(dest, rect.Width, rect.Height);
        }

        private async Task<string?> RecognizeRectAsync(CroppedBgra? crop, CancellationToken token)
        {
            if (_ocrEngine == null || crop == null || crop.Width <= 0 || crop.Height <= 0 || token.IsCancellationRequested)
                return null;

            int requiredBytes = crop.Width * crop.Height * 4;
            if (crop.Pixels.Length < requiredBytes)
                return null;

            // Create SoftwareBitmap directly from BGRA pixels (no GDI Bitmap / Marshal.WriteByte / BMP encode).
            // Windows.Media.Ocr handles adaptive thresholding natively across both red DEAD text and white-on-snow HUD text.
            using var softwareBitmap = SoftwareBitmap.CreateCopyFromBuffer(
                crop.Pixels.AsBuffer(0, requiredBytes),
                BitmapPixelFormat.Bgra8,
                crop.Width,
                crop.Height,
                BitmapAlphaMode.Premultiplied);

            var result = await _ocrEngine.RecognizeAsync(softwareBitmap).AsTask(token).ConfigureAwait(false);
            return result?.Text;
        }
    }
}
