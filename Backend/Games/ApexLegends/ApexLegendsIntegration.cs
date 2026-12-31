using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using global::Windows.Graphics.Imaging;
using global::Windows.Media.Ocr;
using ObsKit.NET.Sources;
using Segra.Backend.Core.Models;
using Segra.Backend.Recorder;
using Serilog;

namespace Segra.Backend.Games.ApexLegends
{
    /// <summary>
    /// Apex Legends integration providing Outplayed-style per-match splitting and timeline event bookmarks
    /// (Knockdowns, Eliminations, Squad Wipes, Assists, Deaths, and Champion Victories) using 100% EAC-safe
    /// visual HUD analysis and Windows OCR over OBS's captured frames.
    ///
    /// Works seamlessly whether OBS is using Game Capture or falls back to Window/Display Capture via
    /// <see cref="OBSService.TakeCanvasScreenshot"/>.
    /// </summary>
    internal class ApexLegendsIntegration : Integration, IDisposable
    {
        private const int PollIntervalMs = 250;
        private const int ScenePollStride = 4; // Run full scene OCR at 1 Hz; combat banner OCR at 4 Hz while in-match
        private const int ReferenceHeight = 2160;
        private static readonly TimeSpan EventTimeCompensation = TimeSpan.FromSeconds(0.5);

        private readonly OcrEngine _ocrEngine;
        private readonly MatchTracker _matches = new();
        private readonly ApexMatchStateMachine _stateMachine = new();
        private readonly ApexEventTracker _eventTracker = new();

        private CancellationTokenSource? _cts;
        private Task? _loopTask;
        private int _pollTick;

        private readonly record struct PixelRect(int X, int Y, int Width, int Height);

        public ApexLegendsIntegration()
        {
            _ocrEngine = OcrEngine.TryCreateFromUserProfileLanguages()
                         ?? OcrEngine.TryCreateFromLanguage(new global::Windows.Globalization.Language("en-US"))
                         ?? throw new InvalidOperationException("No Windows OCR engine available for Apex Legends integration");
        }

        public override Task Start()
        {
            _cts = new CancellationTokenSource();
            Log.Information("[Apex] Starting Apex Legends HUD & OCR match/event integration");
            _loopTask = Task.Run(() => MonitorLoopAsync(_cts.Token));
            return Task.CompletedTask;
        }

        public override async Task Shutdown()
        {
            Log.Information("[Apex] Shutting down Apex Legends integration");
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

            var finalEnd = _stateMachine.FlushOnShutdown(DateTime.Now);
            if (finalEnd != null)
                ApplyMatchAction(finalEnd);
            else if (_matches.IsRunning)
                _matches.End();

            _cts?.Dispose();
            _cts = null;
        }

        public void Dispose()
        {
            Shutdown().GetAwaiter().GetResult();
        }

        private async Task MonitorLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    var gameCapture = OBSService.GameCaptureSource;
                    bool useGameCapture = gameCapture is { IsHooked: true, Width: > 0, Height: > 0 };

                    if (useGameCapture)
                    {
                        await PollFromGameCaptureAsync(gameCapture!).ConfigureAwait(false);
                    }
                    else
                    {
                        var canvas = OBSService.TakeCanvasScreenshot();
                        if (canvas is { Width: > 0, Height: > 0 })
                            await PollFromCanvasAsync(canvas).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Log.Warning($"[Apex] Monitor loop error: {ex.Message}");
                }

                try
                {
                    await Task.Delay(PollIntervalMs, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        private async Task PollFromGameCaptureAsync(GameCapture source)
        {
            int srcW = (int)source.Width;
            int srcH = (int)source.Height;
            var now = DateTime.Now;
            bool runSceneCheck = (_pollTick++ % ScenePollStride) == 0;

            if (runSceneCheck)
            {
                bool hasHudPixels = DetectInMatchHudPixels(
                    CaptureRect(source, GetBottomLeftHealthRect(srcW, srcH)),
                    CaptureRect(source, GetTopLeftMinimapRect(srcW, srcH)));

                string? topNav = await RecognizeRectAsync(CaptureRect(source, GetTopNavRect(srcW, srcH)), srcH, threshold: 155, localContrast: false).ConfigureAwait(false);
                string? readyArea = await RecognizeRectAsync(CaptureRect(source, GetLobbyReadyRect(srcW, srcH)), srcH, threshold: 155, localContrast: false).ConfigureAwait(false);
                string? centerBanner = await RecognizeRectAsync(CaptureRect(source, GetUpperCenterBannerRect(srcW, srcH)), srcH, threshold: 150, localContrast: true).ConfigureAwait(false);
                string? topLeftHud = hasHudPixels
                    ? null
                    : await RecognizeRectAsync(CaptureRect(source, GetTopLeftRingRect(srcW, srcH)), srcH, threshold: 155, localContrast: true).ConfigureAwait(false);

                ProcessSceneAndCenterBanner(topNav, readyArea, centerBanner, topLeftHud, hasHudPixels, now);
            }

            if (_stateMachine.AllowCombatEvents)
            {
                var combatCrop = CaptureRect(source, GetCombatBannerRect(srcW, srcH));
                await ProcessCombatCropAsync(combatCrop, srcH, now).ConfigureAwait(false);
            }
        }

        private async Task PollFromCanvasAsync(ScreenshotData canvas)
        {
            int srcW = (int)canvas.Width;
            int srcH = (int)canvas.Height;
            var now = DateTime.Now;
            bool runSceneCheck = (_pollTick++ % ScenePollStride) == 0;

            if (runSceneCheck)
            {
                bool hasHudPixels = DetectInMatchHudPixels(
                    CropFromFrame(canvas, GetBottomLeftHealthRect(srcW, srcH)),
                    CropFromFrame(canvas, GetTopLeftMinimapRect(srcW, srcH)));

                string? topNav = await RecognizeRectAsync(CropFromFrame(canvas, GetTopNavRect(srcW, srcH)), srcH, threshold: 155, localContrast: false).ConfigureAwait(false);
                string? readyArea = await RecognizeRectAsync(CropFromFrame(canvas, GetLobbyReadyRect(srcW, srcH)), srcH, threshold: 155, localContrast: false).ConfigureAwait(false);
                string? centerBanner = await RecognizeRectAsync(CropFromFrame(canvas, GetUpperCenterBannerRect(srcW, srcH)), srcH, threshold: 150, localContrast: true).ConfigureAwait(false);
                string? topLeftHud = hasHudPixels
                    ? null
                    : await RecognizeRectAsync(CropFromFrame(canvas, GetTopLeftRingRect(srcW, srcH)), srcH, threshold: 155, localContrast: true).ConfigureAwait(false);

                ProcessSceneAndCenterBanner(topNav, readyArea, centerBanner, topLeftHud, hasHudPixels, now);
            }

            if (_stateMachine.AllowCombatEvents)
            {
                var combatCrop = CropFromFrame(canvas, GetCombatBannerRect(srcW, srcH));
                await ProcessCombatCropAsync(combatCrop, srcH, now).ConfigureAwait(false);
            }
        }

        private void ProcessSceneAndCenterBanner(
            string? topNav,
            string? readyArea,
            string? centerBanner,
            string? topLeftHud,
            bool hasHudPixels,
            DateTime now)
        {
            var prevState = _stateMachine.State;
            var scene = ApexEventClassifier.ClassifyScene(topNav, readyArea, centerBanner, topLeftHud, hasHudPixels);

            foreach (var action in _stateMachine.FeedScene(scene, now))
                ApplyMatchAction(action);

            if (_stateMachine.State != prevState)
            {
                Log.Information($"[Apex] Scene={scene} (hudPixels={hasHudPixels}) -> State {_stateMachine.State}");
            }

            // Center banners (Victory / Squad Eliminated / Death) can fire while InMatch or right at TentativeEnd
            if (_stateMachine.State is ApexMatchState.InMatch or ApexMatchState.TentativeEnd &&
                !string.IsNullOrWhiteSpace(centerBanner))
            {
                var outcome = ApexEventClassifier.ClassifyMatchOutcome(centerBanner);
                var centerEvent = ApexEventClassifier.ClassifyCenterBanner(centerBanner);
                if (centerEvent != null && _eventTracker.TryAccept(centerEvent, now))
                {
                    AddBookmark(centerEvent.Type, centerEvent.Subtype, now, centerEvent.MatchedPhrase);
                    var stats = _stateMachine.RecordEvent(centerEvent.Type, outcome);
                    if (stats != null)
                        ApplyMatchAction(stats);
                }
                else if (outcome.HasValue)
                {
                    var stats = _stateMachine.RecordEvent(BookmarkType.Manual, outcome);
                    if (stats != null)
                        ApplyMatchAction(stats);
                }
            }
        }

        private async Task ProcessCombatCropAsync(CroppedBgra? crop, int srcH, DateTime now)
        {
            if (crop == null)
                return;

            string? text = await RecognizeRectAsync(crop, srcH, threshold: 145, localContrast: true, maxChannel: true).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text))
                return;

            var ev = ApexEventClassifier.ClassifyCombatBanner(text);
            if (ev == null)
                return;

            if (_eventTracker.TryAccept(ev, now))
            {
                AddBookmark(ev.Type, ev.Subtype, now, $"{ev.MatchedPhrase} ({ev.TargetKey})");
                var stats = _stateMachine.RecordEvent(ev.Type);
                if (stats != null)
                    ApplyMatchAction(stats);
            }
        }

        private void ApplyMatchAction(ApexMatchAction action)
        {
            switch (action)
            {
                case ApexMatchStarted started:
                    _eventTracker.Reset();
                    Log.Information($"[Apex] Match started (backdated {started.StartedAgo.TotalSeconds:0.1}s)");
                    _matches.Start(m =>
                    {
                        m.Kills = 0;
                        m.Deaths = 0;
                        m.Assists = 0;
                    }, startedAgo: started.StartedAgo);
                    break;

                case ApexMatchStatsUpdated stats:
                    _matches.Update(m =>
                    {
                        if (stats.Result.HasValue) m.Result = stats.Result.Value;
                        m.Kills = stats.Kills;
                        m.Deaths = stats.Deaths;
                        m.Assists = stats.Assists;
                    });
                    break;

                case ApexMatchEnded ended:
                    Log.Information($"[Apex] Match ended (Result={ended.Result?.ToString() ?? "unknown"}, K/D/A={ended.Kills}/{ended.Deaths}/{ended.Assists}, Finished={ended.Finished})");
                    _matches.End(m =>
                    {
                        if (ended.Result.HasValue) m.Result = ended.Result.Value;
                        m.Kills = ended.Kills;
                        m.Deaths = ended.Deaths;
                        m.Assists = ended.Assists;
                    }, finished: ended.Finished);
                    _eventTracker.Reset();
                    break;
            }
        }

        private static string? GetEventSettingKey(BookmarkType type, BookmarkSubtype? subtype) => (type, subtype) switch
        {
            (BookmarkType.Kill, BookmarkSubtype.SquadWipe) => "squadWipe",
            (BookmarkType.Kill, _) => "elimination",
            (BookmarkType.Knockdown, _) => "knockdown",
            (BookmarkType.Assist, _) => "assist",
            (BookmarkType.Death, _) => "death",
            (BookmarkType.Victory, _) => "champion",
            _ => null
        };

        private static void AddBookmark(BookmarkType type, BookmarkSubtype? subtype, DateTime now, string reason)
        {
            string? eventKey = GetEventSettingKey(type, subtype);
            if (eventKey != null && !Settings.Instance.GameIntegrations.ApexLegends.IsEventEnabled(eventKey, defaultValue: true))
            {
                Log.Debug($"[Apex] Bookmark event '{eventKey}' is disabled in settings, skipping {type} ({reason})");
                return;
            }

            var recording = AppState.Instance.Recording;
            if (recording == null)
            {
                Log.Debug($"[Apex] No active recording, skipping {type} bookmark ({reason})");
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
            Log.Information($"[Apex] BOOKMARK ADDED: {type}{(subtype != null ? $" ({subtype})" : "")} at {time} [{reason}]");
        }

        // --- Resolution- & aspect-ratio-aware HUD regions (anchored relative to 1080p height scale) ---

        // Top navigation bar (PLAY / LEGENDS / LOADOUT / STORE) & top-right match counters
        private static PixelRect GetTopNavRect(int w, int h)
        {
            double s = h / 1080.0;
            int y = (int)(10 * s);
            int rh = (int)(85 * s);
            return ClampRect(0, y, w, rh, w, h);
        }

        // Bottom-left Lobby Ready button / mode card
        private static PixelRect GetLobbyReadyRect(int w, int h)
        {
            double s = h / 1080.0;
            return ClampRect((int)(20 * s), (int)(820 * s), (int)(420 * s), (int)(240 * s), w, h);
        }

        // Upper-center announcement region (CHAMPION, SQUAD ELIMINATED, YOUR SQUAD, MATCH SUMMARY)
        private static PixelRect GetUpperCenterBannerRect(int w, int h)
        {
            double s = h / 1080.0;
            int rw = (int)(980 * s);
            int x = (w - rw) / 2;
            return ClampRect(x, (int)(90 * s), rw, (int)(320 * s), w, h);
        }

        // Top-left Ring / Round timer directly below the minimap
        private static PixelRect GetTopLeftRingRect(int w, int h)
        {
            double s = h / 1080.0;
            return ClampRect((int)(20 * s), (int)(295 * s), (int)(300 * s), (int)(85 * s), w, h);
        }

        // Center-bottom combat notification area below crosshair (KNOCKED DOWN, ELIMINATED, ASSIST, SQUAD WIPE)
        private static PixelRect GetCombatBannerRect(int w, int h)
        {
            double s = h / 1080.0;
            int rw = (int)(960 * s);
            int x = (w - rw) / 2;
            return ClampRect(x, (int)(590 * s), rw, (int)(260 * s), w, h);
        }

        // Bottom-left player health & shield bar region (fast pixel check)
        private static PixelRect GetBottomLeftHealthRect(int w, int h)
        {
            double s = h / 1080.0;
            return ClampRect((int)(95 * s), (int)(935 * s), (int)(360 * s), (int)(95 * s), w, h);
        }

        // Top-left square minimap border region (fast pixel check)
        private static PixelRect GetTopLeftMinimapRect(int w, int h)
        {
            double s = h / 1080.0;
            return ClampRect((int)(22 * s), (int)(22 * s), (int)(210 * s), (int)(210 * s), w, h);
        }

        private static PixelRect ClampRect(int x, int y, int rw, int rh, int srcW, int srcH)
        {
            x = Math.Clamp(x, 0, Math.Max(srcW - 1, 0));
            y = Math.Clamp(y, 0, Math.Max(srcH - 1, 0));
            rw = Math.Clamp(rw, 1, Math.Max(srcW - x, 1));
            rh = Math.Clamp(rh, 1, Math.Max(srcH - y, 1));
            return new PixelRect(x, y, rw, rh);
        }

        /// <summary>
        /// Fast pixel heuristic checking whether Apex's in-match HUD (horizontal white health bar in bottom-left
        /// plus bright square minimap border in top-left) is actively rendered on screen.
        /// </summary>
        private static bool DetectInMatchHudPixels(CroppedBgra? healthCrop, CroppedBgra? minimapCrop)
        {
            if (healthCrop == null || minimapCrop == null)
                return false;

            // Check for a horizontal bright white health bar run spanning at least 22% of the health HUD width
            bool hasHealthBar = HasLongBrightHorizontalRun(healthCrop, minWidthFraction: 0.22, minLuma: 205, maxColorDelta: 30);
            if (!hasHealthBar)
                return false;

            // Check for crisp top/bottom minimap border brightness on the top-left minimap box
            bool hasMinimapEdge = HasHorizontalBorderEdge(minimapCrop, minCoverage: 0.45);
            return hasMinimapEdge;
        }

        private static bool HasLongBrightHorizontalRun(CroppedBgra crop, double minWidthFraction, int minLuma, int maxColorDelta)
        {
            int w = crop.Width, h = crop.Height;
            int minRun = Math.Max((int)(w * minWidthFraction), 12);
            int qualifyingRows = 0;

            for (int y = 0; y < h; y += 2)
            {
                int run = 0;
                int best = 0;
                for (int x = 0; x < w; x++)
                {
                    int i = (y * w + x) * 4;
                    int b = crop.Pixels[i], g = crop.Pixels[i + 1], r = crop.Pixels[i + 2];
                    int luma = (r * 77 + g * 150 + b * 29) >> 8;
                    int spread = Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b));

                    if (luma >= minLuma && spread <= maxColorDelta)
                    {
                        if (++run > best) best = run;
                    }
                    else
                    {
                        run = 0;
                    }
                }

                if (best >= minRun)
                {
                    if (++qualifyingRows >= 2)
                        return true;
                }
            }
            return false;
        }

        private static bool HasHorizontalBorderEdge(CroppedBgra crop, double minCoverage)
        {
            int w = crop.Width, h = crop.Height;
            if (w < 20 || h < 20)
                return false;

            // Scan top 15% and bottom 15% bands for a sharp horizontal border edge
            int band = Math.Max(h / 7, 4);
            bool topEdge = ScanBandForEdge(crop, 1, band, minCoverage);
            bool bottomEdge = ScanBandForEdge(crop, Math.Max(h - band, 1), h - 1, minCoverage);
            return topEdge || bottomEdge;
        }

        private static bool ScanBandForEdge(CroppedBgra crop, int yStart, int yEnd, double minCoverage)
        {
            int w = crop.Width;
            int step = Math.Max(w / 40, 1);
            int totalCols = 0;
            for (int x = 0; x < w; x += step) totalCols++;
            if (totalCols == 0) return false;

            for (int y = yStart; y < yEnd; y++)
            {
                int edgeCols = 0;
                for (int x = 0; x < w; x += step)
                {
                    int iAbove = ((y - 1) * w + x) * 4;
                    int iCurr = (y * w + x) * 4;
                    int lAbove = (crop.Pixels[iAbove + 2] + crop.Pixels[iAbove + 1] + crop.Pixels[iAbove]) / 3;
                    int lCurr = (crop.Pixels[iCurr + 2] + crop.Pixels[iCurr + 1] + crop.Pixels[iCurr]) / 3;
                    if (Math.Abs(lCurr - lAbove) >= 30)
                        edgeCols++;
                }

                if ((double)edgeCols / totalCols >= minCoverage)
                    return true;
            }
            return false;
        }

        private sealed record CroppedBgra(byte[] Pixels, int Width, int Height);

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
            {
                Buffer.BlockCopy(frame.Pixels, ((rect.Y + y) * fw + rect.X) * 4, dest, y * rowBytes, rowBytes);
            }
            return new CroppedBgra(dest, rect.Width, rect.Height);
        }

        private async Task<string?> RecognizeRectAsync(CroppedBgra? crop, int srcH, int threshold, bool localContrast, bool maxChannel = false)
        {
            if (crop == null || crop.Width == 0 || crop.Height == 0)
                return null;

            int w = crop.Width;
            int h = crop.Height;
            var grays = new byte[w * h];
            for (int i = 0; i < grays.Length; i++)
            {
                byte b = crop.Pixels[i * 4], g = crop.Pixels[i * 4 + 1], r = crop.Pixels[i * 4 + 2];
                grays[i] = maxChannel ? Math.Max(r, Math.Max(g, b)) : (byte)((r * 77 + g * 150 + b * 29) >> 8);
            }

            if (localContrast)
            {
                SubtractLocalMean(grays, w, h, Math.Max(srcH / 180, 1));
                EraseHorizontalLines(grays, w, h, Math.Max(srcH * 25 / 1080, 2));
            }

            using var bitmap = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            var bmpData = bitmap.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try
            {
                for (int y = 0; y < h; y++)
                {
                    var dstPtr = bmpData.Scan0 + y * bmpData.Stride;
                    for (int x = 0; x < w; x++)
                    {
                        byte gray = grays[y * w + x];
                        byte val = threshold <= 0 ? gray : gray >= threshold ? (byte)255 : (byte)0;
                        Marshal.WriteByte(dstPtr, x * 4, val);
                        Marshal.WriteByte(dstPtr, x * 4 + 1, val);
                        Marshal.WriteByte(dstPtr, x * 4 + 2, val);
                        Marshal.WriteByte(dstPtr, x * 4 + 3, 255);
                    }
                }
            }
            finally
            {
                bitmap.UnlockBits(bmpData);
            }

            double scale = srcH > 0 ? (double)ReferenceHeight / srcH : 1.0;
            using var scaled = Math.Abs(scale - 1.0) > 0.01 ? ScaleBitmap(bitmap, scale) : null;
            using var softwareBitmap = await BitmapToSoftwareBitmapAsync(scaled ?? bitmap).ConfigureAwait(false);
            if (softwareBitmap == null)
                return null;

            var result = await _ocrEngine.RecognizeAsync(softwareBitmap);
            return result?.Text;
        }

        private static void SubtractLocalMean(byte[] grays, int w, int h, int radius)
        {
            var sums = new long[(w + 1) * (h + 1)];
            for (int y = 0; y < h; y++)
            {
                long rowSum = 0;
                for (int x = 0; x < w; x++)
                {
                    rowSum += grays[y * w + x];
                    sums[(y + 1) * (w + 1) + x + 1] = sums[y * (w + 1) + x + 1] + rowSum;
                }
            }

            for (int y = 0; y < h; y++)
            {
                int y0 = Math.Max(y - radius, 0), y1 = Math.Min(y + radius + 1, h);
                for (int x = 0; x < w; x++)
                {
                    int x0 = Math.Max(x - radius, 0), x1 = Math.Min(x + radius + 1, w);
                    long sum = sums[y1 * (w + 1) + x1] - sums[y0 * (w + 1) + x1] - sums[y1 * (w + 1) + x0] + sums[y0 * (w + 1) + x0];
                    int mean = (int)(sum / ((x1 - x0) * (y1 - y0)));
                    grays[y * w + x] = (byte)Math.Clamp((grays[y * w + x] - mean) * 6, 0, 255);
                }
            }
        }

        private static void EraseHorizontalLines(byte[] grays, int w, int h, int minLength)
        {
            for (int y = 0; y < h; y++)
            {
                int start = 0;
                for (int x = 0; x <= w; x++)
                {
                    if (x < w && grays[y * w + x] >= 40)
                        continue;
                    if (x - start >= minLength)
                        Array.Clear(grays, y * w + start, x - start);
                    start = x + 1;
                }
            }
        }

        private static Bitmap ScaleBitmap(Bitmap bitmap, double scale)
        {
            int w = Math.Max((int)(bitmap.Width * scale), 1);
            int h = Math.Max((int)(bitmap.Height * scale), 1);
            var result = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            using var graphics = Graphics.FromImage(result);
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            graphics.DrawImage(bitmap, 0, 0, w, h);
            return result;
        }

        private static async Task<SoftwareBitmap?> BitmapToSoftwareBitmapAsync(Bitmap bitmap)
        {
            using var stream = new global::Windows.Storage.Streams.InMemoryRandomAccessStream();
            using var memoryStream = new MemoryStream();
            bitmap.Save(memoryStream, ImageFormat.Bmp);
            memoryStream.Position = 0;
            await memoryStream.CopyToAsync(stream.AsStreamForWrite()).ConfigureAwait(false);
            stream.Seek(0);

            var decoder = await BitmapDecoder.CreateAsync(stream);
            return await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
        }
    }
}
