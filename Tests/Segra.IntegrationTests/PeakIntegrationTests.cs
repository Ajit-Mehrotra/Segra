using Segra.Backend.Core.Models;
using Segra.Backend.Games.Peak;
using Xunit;

namespace Segra.IntegrationTests;

public class PeakIntegrationTests
{
    private static readonly DateTime T0 = new(2027, 1, 1, 21, 0, 0, DateTimeKind.Local);

    [Fact]
    public void AirportLobby_DoesNotStartRun_AndFlagsIgnoredLobby()
    {
        var parser = new PeakLogParser();

        var a1 = parser.ProcessLine("Network Connector is starting in scene: Airport.", T0);
        var a2 = parser.ProcessLine("Spawning local character in airport.", T0.AddSeconds(2));
        var a3 = parser.ProcessLine("RUN STARTED", T0.AddSeconds(3)); // legacy Airport false positive
        var a4 = parser.ProcessLine("I fell for 4 seconds", T0.AddSeconds(5));

        Assert.False(parser.InRun);
        Assert.Contains(a1, x => x is PeakIgnoredLobbyObserved);
        Assert.Contains(a2, x => x is PeakIgnoredLobbyObserved);
        Assert.Empty(a3);
        Assert.Empty(a4);
    }

    [Fact]
    public void V32_FullExpedition_SplitsPerRun_UsesNonManualEventType_AndTracksVictory()
    {
        var parser = new PeakLogParser();
        var t = T0;

        // Lobby first
        parser.ProcessLine("Network Connector is starting in scene: Airport.", t);
        Assert.False(parser.InRun);

        // Load Level_10 (v3.2.0): Begin scene load RPC -> PHOTON: Loading Level -> Network Connector starting
        var loadActions = parser.ProcessLine("Begin scene load RPC: Level_10", t = t.AddSeconds(30));
        var started = Assert.Single(loadActions.OfType<PeakRunStarted>());
        Assert.Equal("Shore", started.Map);
        Assert.Equal("Expedition", started.Mode);
        Assert.True(parser.InRun);

        var photonLoad = parser.ProcessLine("PHOTON: Loading Level: Level_10", t = t.AddSeconds(1));
        Assert.Empty(photonLoad);

        var sameScene = parser.ProcessLine("Network Connector is starting in scene: Level_10.", t = t.AddSeconds(3));
        Assert.Empty(sameScene);
        Assert.True(parser.InRun);

        // Local player spawn
        parser.ProcessLine("Spawning myself (fast pooper [4]) at (0, 1, 0)! (Flavor: 0)", t = t.AddSeconds(2));
        Assert.Equal("fast pooper", parser.LocalPlayerName);

        // Campfire before Tropics (must emit Event, never Manual, and must NOT suppress subsequent Tropics biomeReached!)
        var campfire = parser.ProcessLine("Save data created for campfire before Tropics with 4 players' data.", t = t.AddMinutes(8));
        Assert.Contains(campfire, a => a is PeakBookmarkAction { EventKey: "campfire", Type: BookmarkType.Event, Subtype: BookmarkSubtype.Campfire });
        Assert.Equal("Tropics", parser.CurrentMap);

        // Entering Tropics after the campfire STILL emits biomeReached once
        var enterTropics = parser.ProcessLine("Jumping from Shore to Tropics. New segment index: 1", t = t.AddSeconds(15));
        Assert.Contains(enterTropics, a => a is PeakBookmarkAction { EventKey: "biomeReached", Type: BookmarkType.Event, Subtype: BookmarkSubtype.BiomeReached });

        // Duplicate Tropics HUD banner does NOT emit a second biomeReached
        var dupTropics = parser.ProcessHudEvent(new PeakHudBiomeTitle("Tropics"), t = t.AddSeconds(2));
        Assert.Empty(dupTropics);

        // Segment jump to Alpine
        var jump = parser.ProcessLine("Jumping from Tropics to Alpine. New segment index: 2", t = t.AddMinutes(9));
        Assert.Contains(jump, a => a is PeakBookmarkAction { EventKey: "biomeReached", Type: BookmarkType.Event, Subtype: BookmarkSubtype.BiomeReached });
        Assert.Equal("Alpine", parser.CurrentMap);

        // Stale "Shore" OCR banner mid-run must NOT downgrade Map back to Shore
        var staleShore = parser.ProcessHudEvent(new PeakHudBiomeTitle("Shore"), t = t.AddSeconds(5));
        Assert.Empty(staleShore);
        Assert.Equal("Alpine", parser.CurrentMap);

        // Scoutmaster spawn -> BookmarkType.Event
        var sm = parser.ProcessLine("SPAWN SCOUTMASTER", t = t.AddMinutes(4));
        Assert.Contains(sm, a => a is PeakBookmarkAction { EventKey: "scoutmaster", Type: BookmarkType.Event, Subtype: BookmarkSubtype.Scoutmaster });

        // Teammate badge is ignored when localPlayerName is known; local player's badge emits BookmarkType.Event
        var mateBadge = parser.ProcessLine("Message sent to player log: <color=#FFB200>Hi-C</color> Got Badge: </color>Alpinist Badge", t = t.AddSeconds(5));
        Assert.Empty(mateBadge);

        var myBadge = parser.ProcessLine("Message sent to player log: <color=#FFB200>fast pooper</color> Got Badge: </color>Alpinist Badge", t = t.AddSeconds(5));
        Assert.Contains(myBadge, a => a is PeakBookmarkAction { EventKey: "badge", Type: BookmarkType.Event, Subtype: BookmarkSubtype.Badge });

        // Revive
        var revive = parser.ProcessLine("Creating post-revive reconnect data. It may report as invalid but we'll fix it...", t = t.AddMinutes(3));
        Assert.Contains(revive, a => a is PeakBookmarkAction { EventKey: "revive", Type: BookmarkType.Assist, Subtype: BookmarkSubtype.Revive });

        // End screen + HUD victory
        var endScreen = parser.ProcessLine("Checking timeline info 0, has infos: 250", t = t.AddMinutes(10));
        Assert.Contains(endScreen, a => a is PeakEndScreenOpened);

        var win = parser.ProcessHudEvent(new PeakHudVictory("YOU PEAKED"), t = t.AddSeconds(2));
        Assert.Contains(win, a => a is PeakBookmarkAction { EventKey: "summit", Type: BookmarkType.Victory, Subtype: BookmarkSubtype.PeakSummit });
        Assert.Equal(MatchResult.Win, parser.CurrentResult);
        Assert.Equal("Peak", parser.CurrentMap);

        // Returning to Airport ends the run cleanly
        var ended = parser.ProcessLine("Network Connector is starting in scene: Airport.", t = t.AddSeconds(20));
        var runEnd = Assert.Single(ended.OfType<PeakRunEnded>());
        Assert.Equal(MatchResult.Win, runEnd.Result);
        Assert.Equal("Peak", runEnd.Map);
        Assert.True(runEnd.Finished);
        Assert.False(parser.InRun);
    }

    [Fact]
    public void SameLevelReloadMidRun_SplitsIntoTwoDistinctRuns_AndResetsState()
    {
        var parser = new PeakLogParser();
        var t = T0;

        // Run 1 on Level_10
        parser.ProcessLine("Begin scene load RPC: Level_10", t);
        parser.ProcessLine("Network Connector is starting in scene: Level_10.", t = t.AddSeconds(3));
        parser.ProcessLine("Jumping from Shore to Tropics. New segment index: 1", t = t.AddMinutes(5));
        Assert.Equal("Tropics", parser.CurrentMap);

        // Mid-run Restart Run reloads Level_10 without hitting End Screen or Airport
        var reload = parser.ProcessLine("Begin scene load RPC: Level_10", t = t.AddMinutes(2));
        var ended = Assert.Single(reload.OfType<PeakRunEnded>());
        var restarted = Assert.Single(reload.OfType<PeakRunStarted>());
        Assert.Equal("Tropics", ended.Map);
        Assert.False(ended.Finished);
        Assert.Equal("Shore", restarted.Map);
        Assert.True(parser.InRun);

        // Reaching Tropics again in Run 2 MUST emit biomeReached again (visited state was reset)
        var tropics2 = parser.ProcessLine("Jumping from Shore to Tropics. New segment index: 1", t = t.AddMinutes(4));
        Assert.Contains(tropics2, a => a is PeakBookmarkAction { EventKey: "biomeReached", Subtype: BookmarkSubtype.BiomeReached });
    }

    [Fact]
    public void MiniRunFallbackBeforeSceneStart_DoesNotSplitOrResetMode()
    {
        var parser = new PeakLogParser();
        var t = T0;

        var start = parser.ProcessLine("Fresh player connected for mini run. Having them spawn at beginning of run.", t);
        var started = Assert.Single(start.OfType<PeakRunStarted>());
        Assert.Equal("Mini Run", started.Mode);

        // Subsequent Network Connector arrival adopts Level_10 without splitting or clobbering Mode
        var arrive = parser.ProcessLine("Network Connector is starting in scene: Level_10.", t = t.AddSeconds(2));
        Assert.Empty(arrive);
        Assert.True(parser.InRun);
        Assert.Equal("Mini Run", parser.CurrentMode);
    }

    [Fact]
    public void TeammateReviveWhileLocalDead_DoesNotCauseDuplicateDeath_AndThreeAlivePollsRecover()
    {
        var parser = new PeakLogParser();
        var t = T0;

        parser.ProcessLine("Network Connector is starting in scene: Level_10.", t);
        parser.ProcessLine("Spawning myself (fast pooper [4]) at (0, 0, 0)! (Flavor: 0)", t = t.AddSeconds(1));

        // Local player dies -> spectating
        var death1 = parser.ProcessHudEvent(new PeakHudLocalDeath("SPECTATING: Hi-C"), t = t.AddSeconds(30));
        Assert.Single(death1.OfType<PeakBookmarkAction>());
        Assert.Equal(1, parser.Deaths);
        Assert.True(parser.IsLocalPlayerDead);

        // A DIFFERENT teammate is revived -> must NOT clear IsLocalPlayerDead
        parser.ProcessLine("Reviving freshly spawned Hi-C!", t = t.AddSeconds(15));
        Assert.True(parser.IsLocalPlayerDead);

        // Next OCR poll still sees SPECTATING -> must NOT count a second death
        var stillDead = parser.ProcessHudEvent(new PeakHudLocalDeath("SPECTATING: Hi-C"), t = t.AddSeconds(2));
        Assert.Empty(stillDead);
        Assert.Equal(1, parser.Deaths);

        // Single-frame flicker (1 non-spectating poll) must NOT clear dead state
        parser.ProcessHudEvent(new PeakHudNotSpectating(), t = t.AddSeconds(1));
        Assert.True(parser.IsLocalPlayerDead);
        parser.ProcessHudEvent(new PeakHudLocalDeath("SPECTATING: Hi-C"), t = t.AddSeconds(1));
        Assert.Equal(1, parser.Deaths);

        // 3 consecutive non-spectating polls (local player revived on non-host client) DO clear dead state
        parser.ProcessHudEvent(new PeakHudNotSpectating(), t = t.AddSeconds(5));
        parser.ProcessHudEvent(new PeakHudNotSpectating(), t = t.AddSeconds(1));
        parser.ProcessHudEvent(new PeakHudNotSpectating(), t = t.AddSeconds(1));
        Assert.False(parser.IsLocalPlayerDead);

        // Now a genuine second death IS recorded
        var death2 = parser.ProcessHudEvent(new PeakHudLocalDeath("SPECTATING: obalys"), t = t.AddSeconds(20));
        Assert.Single(death2.OfType<PeakBookmarkAction>());
        Assert.Equal(2, parser.Deaths);
    }

    [Fact]
    public void LegacyV15xLogs_DistinguishLocalVsTeammateDeaths_AndSkipIntroSpawnFall()
    {
        var parser = new PeakLogParser();
        var t = T0;

        parser.ProcessLine("Network Connector is starting in scene: Airport.", t);
        parser.ProcessLine("Setting Player Data for: fast pooper", t = t.AddSeconds(2));
        parser.ProcessLine("Network Connector is starting in scene: Level_10.", t = t.AddSeconds(10));

        // Intro spawn drop within grace window should be ignored
        var introFall = parser.ProcessLine("I fell for 7 seconds", t = t.AddSeconds(3));
        Assert.Empty(introFall);

        // Real mid-run big fall after grace window should bookmark as BookmarkType.Event
        var bigFall = parser.ProcessLine("I fell for 5 seconds", t = t.AddSeconds(30));
        Assert.Contains(bigFall, a => a is PeakBookmarkAction { EventKey: "bigFall", Type: BookmarkType.Event, Subtype: BookmarkSubtype.BigFall });

        // Teammate death + paired DIE line -> single teammateDeath bookmark, local Deaths stays 0
        var mateDeath = parser.ProcessLine("Character [Hi-C :) : 2] died", t = t.AddSeconds(20));
        var pairedDie = parser.ProcessLine("DIE", t.AddMilliseconds(50));
        Assert.Contains(mateDeath, a => a is PeakBookmarkAction { EventKey: "teammateDeath", Type: BookmarkType.Death, Subtype: BookmarkSubtype.TeammateDeath });
        Assert.Empty(pairedDie);
        Assert.Equal(0, parser.Deaths);

        // Local player death + paired DIE line -> single Death bookmark, local Deaths = 1
        var myDeath = parser.ProcessLine("Character [fast pooper : 4] died", t = t.AddSeconds(20));
        var myPairedDie = parser.ProcessLine("DIE", t.AddMilliseconds(50));
        Assert.Contains(myDeath, a => a is PeakBookmarkAction { EventKey: "death", Type: BookmarkType.Death, Subtype: null });
        Assert.Empty(myPairedDie);
        Assert.Equal(1, parser.Deaths);

        // End screen closed -> ends run
        var end = parser.ProcessLine("Everyone has closed end screen.. Loading airport", t = t.AddSeconds(30));
        Assert.Single(end.OfType<PeakRunEnded>());
        Assert.False(parser.InRun);
    }

    [Fact]
    public void PerEventToggles_FilterBookmarksWithoutBreakingMatchStats()
    {
        var disabled = new HashSet<string> { "death", "campfire", "scoutmaster" };
        var parser = new PeakLogParser(key => !disabled.Contains(key));
        var t = T0;

        parser.ProcessLine("Network Connector is starting in scene: Level_10.", t);
        var deathActions = parser.ProcessHudEvent(new PeakHudLocalDeath("SPECTATING: Hi-C"), t = t.AddSeconds(30));
        var campfireActions = parser.ProcessLine("Save data created for campfire before Mesa with 2 players' data.", t = t.AddMinutes(5));
        var smActions = parser.ProcessLine("SPAWN SCOUTMASTER", t = t.AddMinutes(1));
        var winActions = parser.ProcessHudEvent(new PeakHudVictory("YOU PEAKED"), t = t.AddMinutes(5));

        Assert.DoesNotContain(deathActions, a => a is PeakBookmarkAction);
        Assert.Equal(1, parser.Deaths);
        Assert.DoesNotContain(campfireActions, a => a is PeakBookmarkAction);
        Assert.DoesNotContain(smActions, a => a is PeakBookmarkAction);
        Assert.Contains(winActions, a => a is PeakBookmarkAction { EventKey: "summit", Type: BookmarkType.Victory });
    }

    [Fact]
    public void HudClassifierAndNormalizeBiome_HandleTyposVariantsAndBoundaries()
    {
        Assert.IsType<PeakHudVictory>(PeakHudClassifier.ClassifyCenterBanner("YOU PEAKED!", inEndScreen: true));
        Assert.IsType<PeakHudVictory>(PeakHudClassifier.ClassifyCenterBanner("YOU PEAKFD", inEndScreen: true));
        Assert.IsType<PeakHudVictory>(PeakHudClassifier.ClassifyCenterBanner("YOU WIN", inEndScreen: false));
        Assert.IsType<PeakHudDefeat>(PeakHudClassifier.ClassifyCenterBanner("YOUR FRIENDS LEFT YOU TO DIE", inEndScreen: true));
        Assert.IsType<PeakHudDefeat>(PeakHudClassifier.ClassifyCenterBanner("SCOUTING REPORT\nDEAD", inEndScreen: true));

        Assert.Equal("The Kiln", Assert.IsType<PeakHudBiomeTitle>(PeakHudClassifier.ClassifyCenterBanner("DAY 2\nTHE KILN", inEndScreen: false)).Biome);
        Assert.Equal("The Kiln", Assert.IsType<PeakHudBiomeTitle>(PeakHudClassifier.ClassifyCenterBanner("KILN", inEndScreen: false)).Biome);
        Assert.Equal("Peak", Assert.IsType<PeakHudBiomeTitle>(PeakHudClassifier.ClassifyCenterBanner("THE PEAK", inEndScreen: false)).Biome);

        // Badge descriptions must NOT trigger biome titles
        Assert.Null(PeakHudClassifier.ClassifyCenterBanner("Climb past the MESA. NOMAD BADGE", inEndScreen: false));
        Assert.Null(PeakHudClassifier.ClassifyCenterBanner("PEAK BADGE", inEndScreen: false));
        Assert.Null(PeakHudClassifier.ClassifyCenterBanner("TROPICS", inEndScreen: true));

        // Spectating & empty-text alive detection
        Assert.IsType<PeakHudLocalDeath>(PeakHudClassifier.ClassifySpectateBanner("spectat1ng: Hi-C", currentlyDead: false));
        Assert.IsType<PeakHudNotSpectating>(PeakHudClassifier.ClassifySpectateBanner("", currentlyDead: true));
        Assert.Null(PeakHudClassifier.ClassifySpectateBanner("", currentlyDead: false));

        // Word-boundary biome normalization (no substring false positives!)
        Assert.Null(PeakLogParser.NormalizeBiome("OFFSHORE"));
        Assert.Null(PeakLogParser.NormalizeBiome("PEAKED"));
        Assert.Null(PeakLogParser.NormalizeBiome("MESSAGES"));
        Assert.Equal("Roots", PeakLogParser.NormalizeBiome("Roots Segment"));
        Assert.Equal("Caldera", PeakLogParser.NormalizeBiome("Caldera_Segment"));
    }

    [Fact]
    public void BootstrapFromRecentLines_HandlesMidRunWithoutSceneHeader_AndLobbyExit_AndFlushOnShutdown()
    {
        // 1. Mid-run attach where Level_10 scrolled out of buffer, but Campfire line is visible
        var p1 = new PeakLogParser();
        var a1 = p1.BootstrapFromRecentLines(new[]
        {
            "Save data created for campfire before Roots with 4 players' data.",
            "SPAWN SCOUTMASTER",
        }, T0);
        var started = Assert.Single(a1.OfType<PeakRunStarted>());
        Assert.Equal("Roots", started.Map);
        Assert.DoesNotContain(a1, a => a is PeakBookmarkAction);

        // FlushOnShutdown ends active run cleanly
        var flushed = p1.FlushOnShutdown();
        Assert.NotNull(flushed);
        Assert.Equal("Roots", flushed!.Map);
        Assert.False(p1.InRun);

        // 2. Attach right after end screen closed -> treated as lobby, NOT active run
        var p2 = new PeakLogParser();
        var a2 = p2.BootstrapFromRecentLines(new[]
        {
            "Begin scene load RPC: Level_10",
            "Checking timeline info 0, has infos: 193",
            "Everyone has closed end screen.. Loading airport",
        }, T0);
        Assert.False(p2.InRun);
        Assert.Contains(a2, a => a is PeakIgnoredLobbyObserved);
    }
}
