using Segra.Backend.Core.Models;
using Segra.Backend.Games.ApexLegends;
using Xunit;

namespace Segra.IntegrationTests
{
    public class ApexLegendsIntegrationTests
    {
        [Theory]
        [InlineData("KNOCKED DOWN WRAITH_TTV +100", BookmarkType.Knockdown, null)]
        [InlineData("ELIMINATED PATHFINDER99", BookmarkType.Kill, null)]
        [InlineData("SQUAD WIPE +200", BookmarkType.Kill, BookmarkSubtype.SquadWipe)]
        [InlineData("ASSIST ELIMINATION OCTANE_PRO", BookmarkType.Assist, null)]
        [InlineData("KNOCKDOWN ASSIST GIBBY", BookmarkType.Assist, null)]
        [InlineData("FASSIST, KNOCKED DOWN LOCALMUSLIMMAN + 100", BookmarkType.Assist, null)]
        [InlineData("PARTICIPATION +50", BookmarkType.Assist, null)]
        public void CombatClassifier_MapsEventsAccurately(string ocrText, BookmarkType expectedType, BookmarkSubtype? expectedSubtype)
        {
            var ev = ApexEventClassifier.ClassifyCombatBanner(ocrText);
            Assert.NotNull(ev);
            Assert.Equal(expectedType, ev!.Type);
            Assert.Equal(expectedSubtype, ev.Subtype);
        }

        [Theory]
        [InlineData("RING COUNTDOWN 0:45")]
        [InlineData("SETTINGS VIDEO AUDIO GAMEPLAY")]
        [InlineData("YOU WERE ELIMINATED BY HORIZON")]
        [InlineData("SQUAD ELIMINATED #4")]
        [InlineData("YOU WERE KNOCKED DOWN")]
        [InlineData("SKILL BASED MATCHMAKING")]
        [InlineData("a flat RP amount as each Kill, Assist or PLACEMENT")]
        public void CombatClassifier_RejectsNoiseAndSelfDeaths(string ocrText)
        {
            Assert.Null(ApexEventClassifier.ClassifyCombatBanner(ocrText));
        }

        [Fact]
        public void CenterBannerClassifier_DetectsVictoryAndDeath()
        {
            var win = ApexEventClassifier.ClassifyCenterBanner("YOU ARE THE CHAMPION");
            Assert.NotNull(win);
            Assert.Equal(BookmarkType.Victory, win!.Type);
            Assert.Equal(BookmarkSubtype.Champion, win.Subtype);
            Assert.Equal(MatchResult.Win, ApexEventClassifier.ClassifyMatchOutcome("YOU ARE THE CHAMPION"));

            var loss = ApexEventClassifier.ClassifyCenterBanner("SQUAD ELIMINATED");
            Assert.NotNull(loss);
            Assert.Equal(BookmarkType.Death, loss!.Type);
            Assert.Equal(MatchResult.Loss, ApexEventClassifier.ClassifyMatchOutcome("SQUAD ELIMINATED"));
        }

        [Fact]
        public void EventTracker_DeduplicatesSameBanner_AllowsDistinctRapidTargets()
        {
            var tracker = new ApexEventTracker();
            var t0 = new DateTime(2026, 12, 30, 12, 0, 0);

            var knock1 = ApexEventClassifier.ClassifyCombatBanner("KNOCKED DOWN PLAYER_ONE")!;
            Assert.True(tracker.TryAccept(knock1, t0));
            // Same banner still visible 0.5s and 2.5s later
            Assert.False(tracker.TryAccept(knock1, t0.AddSeconds(0.5)));
            Assert.False(tracker.TryAccept(knock1, t0.AddSeconds(2.5)));

            // Single-character OCR typo on same target stays deduped
            var knock1Typo = ApexEventClassifier.ClassifyCombatBanner("KNOCKED DOWN PLAYER_0NE")!;
            Assert.False(tracker.TryAccept(knock1Typo, t0.AddSeconds(2.7)));

            // Different target 1.2s after first knock should fire!
            var knock2 = ApexEventClassifier.ClassifyCombatBanner("KNOCKED DOWN PLAYER_TWO")!;
            Assert.True(tracker.TryAccept(knock2, t0.AddSeconds(3.0)));

            // Distinct numbered targets PLAYER1 vs PLAYER2 should both fire
            var numbered1 = ApexEventClassifier.ClassifyCombatBanner("ELIMINATED PLAYER1")!;
            var numbered2 = ApexEventClassifier.ClassifyCombatBanner("ELIMINATED PLAYER2")!;
            Assert.True(tracker.TryAccept(numbered1, t0.AddSeconds(10.0)));
            Assert.True(tracker.TryAccept(numbered2, t0.AddSeconds(11.5)));

            // Same knockdown when first frame drops red enemy name and second frame recovers it
            var knockNoName = ApexEventClassifier.ClassifyCombatBanner("KNOCKED DOWN 153 DAMAGE INFLICTED")!;
            var knockWithName = ApexEventClassifier.ClassifyCombatBanner("KNOCKED DOWN SHIFTYTX + 150 153 DAMAGE INFLICTED")!;
            Assert.True(tracker.TryAccept(knockNoName, t0.AddSeconds(20.0)));
            Assert.False(tracker.TryAccept(knockWithName, t0.AddSeconds(21.5)));
        }

        [Fact]
        public void SceneClassifier_DistinguishesLobbyPreMatchInMatchSettingsAndSummary()
        {
            Assert.Equal(ApexSceneKind.Lobby,
                ApexEventClassifier.ClassifyScene("PLAY LEGENDS LOADOUT STORE", "READY", "", "", false));

            Assert.Equal(ApexSceneKind.Lobby,
                ApexEventClassifier.ClassifyScene("PLAY CHALLENGES PASSES LEGEND LOCKER STORE", "MODE SELECT", "", "", false));

            Assert.Equal(ApexSceneKind.PreMatch,
                ApexEventClassifier.ClassifyScene("", "", "YOUR SQUAD", "", false));

            Assert.Equal(ApexSceneKind.InMatch,
                ApexEventClassifier.ClassifyScene("", "", "", "RING 1 CLOSING IN 0:45", false));

            Assert.Equal(ApexSceneKind.InMatch,
                ApexEventClassifier.ClassifyScene("", "", "", "", true));

            Assert.Equal(ApexSceneKind.MatchSummary,
                ApexEventClassifier.ClassifyScene("MATCH SUMMARY", "", "DAMAGE DEALT", "", false));

            Assert.Equal(ApexSceneKind.MatchSummary,
                ApexEventClassifier.ClassifyScene("RANKED LIVE SUMMARY 2 Requeue with Squad", "", "", "", true));

            Assert.Equal(ApexSceneKind.MatchSummary,
                ApexEventClassifier.ClassifyScene("", "", "DEATH RECAP SUMMARY EXPERIENCE", "", false));

            // Settings menu stays neutral ("Other")
            Assert.Equal(ApexSceneKind.Other,
                ApexEventClassifier.ClassifyScene("SETTINGS GAMEPLAY VIDEO AUDIO", "", "", "", false));
        }

        [Fact]
        public void MatchStateMachine_HandlesPreMatch_SettingsPause_DirectRequeue_AndLobbyEnd()
        {
            var sm = new ApexMatchStateMachine();
            var t = new DateTime(2026, 12, 30, 12, 0, 0);

            // Start in lobby
            Assert.Empty(sm.FeedScene(ApexSceneKind.Lobby, t));
            Assert.False(sm.AllowCombatEvents);

            // Legend select -> PreMatch
            Assert.Empty(sm.FeedScene(ApexSceneKind.PreMatch, t.AddSeconds(10)));
            Assert.Equal(ApexMatchState.PreMatch, sm.State);

            // 2 consecutive InMatch HUD ticks -> Match started backdated to PreMatch
            Assert.Empty(sm.FeedScene(ApexSceneKind.InMatch, t.AddSeconds(40)));
            var startActions = sm.FeedScene(ApexSceneKind.InMatch, t.AddSeconds(41));
            var started = Assert.Single(startActions.OfType<ApexMatchStarted>());
            Assert.Equal(TimeSpan.FromSeconds(31), started.StartedAgo);
            Assert.True(sm.AllowCombatEvents);

            // Record kills/assists/victory
            sm.RecordEvent(BookmarkType.Kill);
            sm.RecordEvent(BookmarkType.Kill);
            sm.RecordEvent(BookmarkType.Assist);
            var winStats = sm.RecordEvent(BookmarkType.Victory, MatchResult.Win);
            Assert.NotNull(winStats);
            Assert.Equal(MatchResult.Win, winStats!.Result);
            Assert.Equal(2, winStats.Kills);
            Assert.Equal(1, winStats.Assists);

            // Opening settings mid-match (Other) must NOT end the match
            Assert.Empty(sm.FeedScene(ApexSceneKind.Other, t.AddSeconds(100)));
            Assert.Empty(sm.FeedScene(ApexSceneKind.Other, t.AddSeconds(110)));
            Assert.Equal(ApexMatchState.InMatch, sm.State);

            // Direct re-queue straight into next PreMatch ends match 1 immediately
            var requeueActions = sm.FeedScene(ApexSceneKind.PreMatch, t.AddSeconds(300));
            var ended1 = Assert.Single(requeueActions.OfType<ApexMatchEnded>());
            Assert.True(ended1.Finished);
            Assert.Equal(MatchResult.Win, ended1.Result);
            Assert.Equal(2, ended1.Kills);
            Assert.Equal(ApexMatchState.PreMatch, sm.State);

            // Match 2 starts -> returns to Lobby -> confirmed end
            sm.FeedScene(ApexSceneKind.InMatch, t.AddSeconds(330));
            var start2 = sm.FeedScene(ApexSceneKind.InMatch, t.AddSeconds(331));
            Assert.Single(start2.OfType<ApexMatchStarted>());

            sm.RecordEvent(BookmarkType.Death, MatchResult.Loss);

            // Return to lobby
            Assert.Empty(sm.FeedScene(ApexSceneKind.Lobby, t.AddSeconds(450)));
            Assert.Empty(sm.FeedScene(ApexSceneKind.Lobby, t.AddSeconds(451)));
            Assert.Equal(ApexMatchState.TentativeEnd, sm.State);
            var end2Actions = sm.FeedScene(ApexSceneKind.Lobby, t.AddSeconds(456));
            var ended2 = Assert.Single(end2Actions.OfType<ApexMatchEnded>());
            Assert.True(ended2.Finished);
            Assert.Equal(MatchResult.Loss, ended2.Result);
            Assert.Equal(1, ended2.Deaths);
            Assert.Equal(ApexMatchState.Idle, sm.State);
        }

        [Fact]
        public void MatchStateMachine_RecoversMidMatchViaHudResume()
        {
            var sm = new ApexMatchStateMachine();
            var t = new DateTime(2026, 12, 30, 12, 0, 0);

            Assert.Empty(sm.FeedScene(ApexSceneKind.InMatch, t));
            Assert.Empty(sm.FeedScene(ApexSceneKind.InMatch, t.AddSeconds(2)));
            var actions = sm.FeedScene(ApexSceneKind.InMatch, t.AddSeconds(3));
            var started = Assert.Single(actions.OfType<ApexMatchStarted>());
            Assert.Equal(TimeSpan.FromSeconds(3), started.StartedAgo);
            Assert.Equal(ApexMatchState.InMatch, sm.State);
        }
    }
}
