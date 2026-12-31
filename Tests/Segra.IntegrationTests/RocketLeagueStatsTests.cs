using System.Text;
using Segra.Backend.Core.Models;
using Segra.Backend.Games.RocketLeague;
using Xunit;

namespace Segra.IntegrationTests
{
    public class RocketLeagueStatsTests
    {
        [Fact]
        public void IniParser_ReadsCustomPort_AndUpdatesPacketSendRate()
        {
            const string ini = "[Other]\r\nFoo=1\r\n[TAGame.MatchStatsExporter_TA]\r\nPort=50123\r\nPacketSendRate=0\r\n[Next]\r\nBar=2\r\n";

            Assert.Equal(50123, RocketLeagueStatsConfig.ParsePort(ini));
            Assert.Equal(0, RocketLeagueStatsConfig.ParsePacketSendRate(ini));

            string updated = RocketLeagueStatsConfig.SetPacketSendRate(ini, 10);
            Assert.Contains("Port=50123\r\nPacketSendRate=10\r\n[Next]", updated);
            Assert.Equal(10, RocketLeagueStatsConfig.ParsePacketSendRate(updated));
        }

        [Fact]
        public void IniParser_CreatesSection_WhenEmpty()
        {
            string updated = RocketLeagueStatsConfig.SetPacketSendRate(string.Empty, 10);
            Assert.Equal(RocketLeagueStatsConfig.DefaultPort, RocketLeagueStatsConfig.ParsePort(updated));
            Assert.Equal(10, RocketLeagueStatsConfig.ParsePacketSendRate(updated));
        }

        [Fact]
        public void AccountIdParsers_ExtractSteamAndEpicIds()
        {
            const string vdf = "\"users\"\n{\n\t\"76561198012345678\"\n\t{\n\t\t\"AccountName\"\t\"player\"\n\t}\n}";
            Assert.Contains("76561198012345678", RocketLeagueStatsConfig.ParseSteamLoginUsersIds(vdf));

            const string log = "[0001.20] Log: OnlinePlayer PrimaryId=Epic|0123456789abcdef0123456789abcdef|0 ready";
            Assert.Contains("0123456789abcdef0123456789abcdef", RocketLeagueStatsConfig.ParseLaunchLogAccountIds(log));
        }

        [Fact]
        public void JsonFramer_SplitsConcatenatedAndChunkedObjects()
        {
            var framer = new RocketLeagueJsonFramer();
            var chunk1 = Encoding.UTF8.GetBytes("junk{\"Event\":\"A\",\"Data\":{\"Text\":\"hello}\"}}{\"Event\":\"B\"");
            var chunk2 = Encoding.UTF8.GetBytes(",\"Data\":{}}\r\n{\"Event\":\"C\"}");

            var m1 = framer.Append(chunk1);
            Assert.Single(m1);
            Assert.Contains("\"Event\":\"A\"", m1[0]);

            var m2 = framer.Append(chunk2);
            Assert.Equal(2, m2.Count);
            Assert.Contains("\"Event\":\"B\"", m2[0]);
            Assert.Contains("\"Event\":\"C\"", m2[1]);
        }

        [Fact]
        public void FullMatchLifecycle_TracksScoreResultAndEvents_WithoutReplayDuplicates()
        {
            var session = new RocketLeagueStatsSession(["76561198012345678"]);
            var t0 = new DateTime(2026, 12, 30, 12, 0, 0);

            session.Feed("""{"Event":"MatchCreated","Data":{"MatchGuid":"M1"}}""", t0);
            // CountdownBegin alone must not start a match before UpdateState confirms it is not Freeplay/Training
            var countdownActions = session.Feed("""{"Event":"CountdownBegin","Data":{"MatchGuid":"M1"}}""", t0.AddSeconds(2));
            Assert.Empty(countdownActions);
            Assert.False(session.IsMatchActive);

            var stateActions = session.Feed("""
            {
              "Event": "UpdateState",
              "Data": {
                "MatchGuid": "M1",
                "Players": [
                  {"Name": "Ajit", "PrimaryId": "Steam|76561198012345678|0", "TeamNum": 1, "bDemolished": false},
                  {"Name": "Opponent", "PrimaryId": "Steam|76561198099999999|0", "TeamNum": 0, "bDemolished": false}
                ],
                "Game": {
                  "Arena": "Stadium_P",
                  "PlaylistId": 11,
                  "bReplay": false,
                  "Teams": [
                    {"TeamNum": 0, "Score": 1},
                    {"TeamNum": 1, "Score": 2}
                  ]
                }
              }
            }
            """, t0.AddSeconds(10));

            var started = Assert.Single(stateActions.OfType<RocketLeagueMatchStarted>());
            Assert.Equal("DFH Stadium", started.Map);
            Assert.Equal("Ranked 2v2", started.Mode);
            Assert.Equal(TimeSpan.FromSeconds(8), started.StartedAgo);
            Assert.True(session.IsMatchActive);

            Assert.Equal("Ajit", session.LocalPlayerName);
            Assert.Equal(1, session.LocalTeamNum);
            var updated = Assert.Single(stateActions.OfType<RocketLeagueMatchUpdated>());
            Assert.Equal(2, updated.Score);
            Assert.Equal(1, updated.OpponentScore);
            Assert.Equal("DFH Stadium", updated.Map);
            Assert.Equal("Ranked 2v2", updated.Mode);

            // Goal scored by local player -> Goal bookmark
            var goalActions = session.Feed("""
            {"Event":"GoalScored","Data":{"Scorer":{"Name":"Ajit","TeamNum":1}}}
            """, t0.AddSeconds(30));
            var goalBm = Assert.Single(goalActions.OfType<RocketLeagueBookmark>());
            Assert.Equal(BookmarkType.Goal, goalBm.Type);

            // Immediate StatfeedEvent "Goal" within 5s should deduplicate
            var dupGoal = session.Feed("""
            {"Event":"StatfeedEvent","Data":{"EventName":"Goal","MainTarget":{"Name":"Ajit"}}}
            """, t0.AddSeconds(30.5));
            Assert.Empty(dupGoal);

            // Goal replay should suppress events
            session.Feed("""{"Event":"GoalReplayStart","Data":{}}""", t0.AddSeconds(32));
            var replayGoal = session.Feed("""{"Event":"GoalScored","Data":{"Scorer":{"Name":"Ajit"}}}""", t0.AddSeconds(34));
            Assert.Empty(replayGoal);
            session.Feed("""{"Event":"GoalReplayEnd","Data":{}}""", t0.AddSeconds(40));

            // EpicSave via stringified StatfeedEvent payload
            var epicSaveActions = session.Feed("""
            {"Event":"StatfeedEvent","Data":"{\"EventName\":\"EpicSave\",\"MainTarget\":{\"Name\":\"Ajit\"}}"}
            """, t0.AddSeconds(60));
            var saveBm = Assert.Single(epicSaveActions.OfType<RocketLeagueBookmark>());
            Assert.Equal(BookmarkType.Save, saveBm.Type);
            Assert.Equal(BookmarkSubtype.EpicSave, saveBm.Subtype);

            // Demolition
            var demoActions = session.Feed("""
            {"Event":"StatfeedEvent","Data":{"EventName":"Demolish","MainTarget":{"Name":"Ajit"}}}
            """, t0.AddSeconds(80));
            var demoBm = Assert.Single(demoActions.OfType<RocketLeagueBookmark>());
            Assert.Equal(BookmarkType.Kill, demoBm.Type);
            Assert.Equal(BookmarkSubtype.Demolition, demoBm.Subtype);

            // Local player demolished -> Death bookmark
            var demoedActions = session.Feed("""
            {
              "Event": "UpdateState",
              "Data": {
                "MatchGuid": "M1",
                "Players": [
                  {"Name": "Ajit", "PrimaryId": "Steam|76561198012345678|0", "TeamNum": 1, "bDemolished": true}
                ],
                "Game": {
                  "bReplay": false,
                  "Teams": [
                    {"TeamNum": 0, "Score": 1},
                    {"TeamNum": 1, "Score": 3}
                  ]
                }
              }
            }
            """, t0.AddSeconds(95));
            var deathBm = Assert.Single(demoedActions.OfType<RocketLeagueBookmark>());
            Assert.Equal(BookmarkType.Death, deathBm.Type);

            // Match ended with Team 1 winning -> Win + finished: true
            var endActions = session.Feed("""{"Event":"MatchEnded","Data":{"MatchGuid":"M1","WinnerTeamNum":1}}""", t0.AddSeconds(300));
            var ended = Assert.Single(endActions.OfType<RocketLeagueMatchEnded>());
            Assert.Equal(MatchResult.Win, ended.Result);
            Assert.Equal(3, ended.Score);
            Assert.Equal(1, ended.OpponentScore);
            Assert.True(ended.Finished);
        }

        [Fact]
        public void SavedReplayAndTraining_DoNotCreateMatchesOrBookmarks()
        {
            var session = new RocketLeagueStatsSession(["76561198012345678"]);
            var t0 = new DateTime(2026, 12, 30, 12, 0, 0);

            session.Feed("""{"Event":"ReplayCreated","Data":{}}""", t0);
            Assert.Empty(session.Feed("""{"Event":"CountdownBegin","Data":{}}""", t0.AddSeconds(1)));
            Assert.Empty(session.Feed("""{"Event":"GoalScored","Data":{"Scorer":{"Name":"Ajit"}}}""", t0.AddSeconds(10)));
            Assert.False(session.IsMatchActive);
        }

        [Theory]
        [InlineData(9)]
        [InlineData(0)]
        [InlineData(19)]
        [InlineData(20)]
        [InlineData(21)]
        [InlineData(24)]
        public void FreeplayAndTrainingPlaylists_NeverStartOrEndMatch(int playlistId)
        {
            var session = new RocketLeagueStatsSession(["76561198012345678"]);
            var t0 = new DateTime(2026, 12, 31, 0, 43, 6);

            Assert.Empty(session.Feed("""{"Event":"MatchCreated","Data":{"MatchGuid":"FP1"}}""", t0));
            Assert.Empty(session.Feed("""{"Event":"CountdownBegin","Data":{"MatchGuid":"FP1"}}""", t0.AddSeconds(1)));
            var state = session.Feed($$"""
            {
              "Event": "UpdateState",
              "Data": {
                "MatchGuid": "FP1",
                "Players": [{"Name": "Ajit", "PrimaryId": "Steam|76561198012345678|0", "TeamNum": 0}],
                "Game": {
                  "Arena": "CHN_Stadium_Day_P",
                  "PlaylistId": {{playlistId}},
                  "Teams": [{"TeamNum": 0, "Score": 12}, {"TeamNum": 1, "Score": 0}]
                }
              }
            }
            """, t0.AddSeconds(2));

            Assert.DoesNotContain(state, a => a is RocketLeagueMatchStarted or RocketLeagueMatchUpdated or RocketLeagueMatchEnded or RocketLeagueBookmark);
            Assert.Single(state.OfType<RocketLeagueMatchIgnored>());
            Assert.False(session.IsMatchActive);

            // Goals and MatchEnded in Freeplay must emit nothing
            Assert.Empty(session.Feed("""{"Event":"GoalScored","Data":{"Scorer":{"Name":"Ajit","TeamNum":0}}}""", t0.AddSeconds(5)));
            Assert.Empty(session.Feed("""{"Event":"MatchEnded","Data":{"MatchGuid":"FP1","WinnerTeamNum":0}}""", t0.AddSeconds(11)));
            Assert.Empty(session.Feed("""{"Event":"MatchDestroyed","Data":{"MatchGuid":"FP1"}}""", t0.AddSeconds(12)));
        }

        [Fact]
        public void SoloFreeplayWithoutPlaylistId_AndFreeplayFlag_DoNotStartMatch()
        {
            var session = new RocketLeagueStatsSession(["76561198012345678"]);
            var t0 = new DateTime(2026, 12, 31, 0, 57, 38);

            session.Feed("""{"Event":"MatchCreated","Data":{"MatchGuid":"FP2"}}""", t0);
            Assert.Empty(session.Feed("""{"Event":"CountdownBegin","Data":{"MatchGuid":"FP2"}}""", t0.AddSeconds(1)));
            var solo = session.Feed("""
            {
              "Event": "UpdateState",
              "Data": {
                "MatchGuid": "FP2",
                "Players": [{"Name": "Ajit", "PrimaryId": "Steam|76561198012345678|0", "TeamNum": 0}],
                "Game": {"Arena": "CHN_Stadium_Day_P", "Teams": [{"TeamNum": 0, "Score": 1}]}
              }
            }
            """, t0.AddSeconds(2));
            Assert.Empty(solo.OfType<RocketLeagueMatchStarted>());
            Assert.False(session.IsMatchActive);
            Assert.Empty(session.Feed("""{"Event":"MatchEnded","Data":{"MatchGuid":"FP2","WinnerTeamNum":0}}""", t0.AddSeconds(320)));

            // Explicit bFreeplay flag also blocks even with 2 players
            session.Feed("""{"Event":"MatchCreated","Data":{"MatchGuid":"FP3"}}""", t0.AddSeconds(330));
            var flagged = session.Feed("""
            {
              "Event": "UpdateState",
              "Data": {
                "MatchGuid": "FP3",
                "Players": [
                  {"Name": "Ajit", "PrimaryId": "Steam|76561198012345678|0", "TeamNum": 0},
                  {"Name": "Bot", "PrimaryId": "0", "TeamNum": 1}
                ],
                "Game": {"Arena": "CHN_Stadium_Day_P", "bFreeplay": true}
              }
            }
            """, t0.AddSeconds(331));
            Assert.DoesNotContain(flagged, a => a is RocketLeagueMatchStarted);
            Assert.Single(flagged.OfType<RocketLeagueMatchIgnored>());
        }

        [Fact]
        public void LateIgnoredPlaylistId_CancelsPreviouslyStartedMatch()
        {
            var session = new RocketLeagueStatsSession(["76561198012345678"]);
            var t0 = new DateTime(2026, 12, 31, 0, 49, 27);

            session.Feed("""{"Event":"MatchCreated","Data":{"MatchGuid":"M2"}}""", t0);
            var start = session.Feed("""
            {
              "Event": "UpdateState",
              "Data": {
                "MatchGuid": "M2",
                "Players": [
                  {"Name": "Ajit", "PrimaryId": "Steam|76561198012345678|0", "TeamNum": 0},
                  {"Name": "P2", "PrimaryId": "Steam|76561198099999999|0", "TeamNum": 1}
                ],
                "Game": {"Arena": "Stadium_P"}
              }
            }
            """, t0.AddSeconds(1));
            Assert.Single(start.OfType<RocketLeagueMatchStarted>());

            var cancel = session.Feed("""
            {
              "Event": "UpdateState",
              "Data": {
                "MatchGuid": "M2",
                "Players": [{"Name": "Ajit", "PrimaryId": "Steam|76561198012345678|0", "TeamNum": 0}],
                "Game": {"Arena": "Stadium_P", "PlaylistId": 9}
              }
            }
            """, t0.AddSeconds(2));
            Assert.Single(cancel.OfType<RocketLeagueMatchCancelled>());
            Assert.False(session.IsMatchActive);
            Assert.Empty(session.Feed("""{"Event":"MatchEnded","Data":{"MatchGuid":"M2","WinnerTeamNum":0}}""", t0.AddSeconds(10)));
        }

        [Fact]
        public void FormatArena_MapsNewlyObservedArenas()
        {
            Assert.Equal("DFH Stadium (Day)", RocketLeagueStatsSession.FormatArena("stadium_day_p"));
            Assert.Equal("Wasteland (Pitched)", RocketLeagueStatsSession.FormatArena("Wasteland_GRS_P"));
            Assert.Equal("Aquadome (Salty Shallows)", RocketLeagueStatsSession.FormatArena("Underwater_GRS_P"));
            Assert.Equal("Deadeye Canyon (Oasis)", RocketLeagueStatsSession.FormatArena("Outlaw_Oasis_P"));
        }

        [Fact]
        public void RecordFreeplayAndTrainingOptIn_TracksFreeplaySessionsAndGoals()
        {
            var session = new RocketLeagueStatsSession(["76561198012345678"], recordFreeplayAndTraining: true);
            var t0 = new DateTime(2026, 12, 31, 0, 57, 38);

            session.Feed("""{"Event":"MatchCreated","Data":{"MatchGuid":"FP_OPTIN"}}""", t0);
            Assert.Empty(session.Feed("""{"Event":"CountdownBegin","Data":{"MatchGuid":"FP_OPTIN"}}""", t0.AddSeconds(1)));

            var state = session.Feed("""
            {
              "Event": "UpdateState",
              "Data": {
                "MatchGuid": "FP_OPTIN",
                "Players": [{"Name": "Ajit", "PrimaryId": "Steam|76561198012345678|0", "TeamNum": 0}],
                "Game": {
                  "Arena": "CHN_Stadium_Day_P",
                  "PlaylistId": 9,
                  "Teams": [{"TeamNum": 0, "Score": 0}, {"TeamNum": 1, "Score": 0}]
                }
              }
            }
            """, t0.AddSeconds(2));

            var started = Assert.Single(state.OfType<RocketLeagueMatchStarted>());
            Assert.Equal("Forbidden Temple (Day)", started.Map);
            Assert.Equal("Freeplay", started.Mode);
            Assert.True(session.IsMatchActive);

            var goal = session.Feed("""{"Event":"GoalScored","Data":{"Scorer":{"Name":"Ajit","TeamNum":0}}}""", t0.AddSeconds(10));
            Assert.Single(goal.OfType<RocketLeagueBookmark>());

            var ended = session.Feed("""{"Event":"MatchEnded","Data":{"MatchGuid":"FP_OPTIN","WinnerTeamNum":0}}""", t0.AddSeconds(60));
            Assert.Single(ended.OfType<RocketLeagueMatchEnded>());
        }

        [Fact]
        public void RichEvents_UpgradeSubtypesWithoutDuplicates_AndRespectPerEventToggles()
        {
            var disabled = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "demolition" };
            var session = new RocketLeagueStatsSession(
                ["76561198012345678"],
                recordFreeplayAndTraining: false,
                isEventEnabled: key => !disabled.Contains(key));
            var t0 = new DateTime(2026, 12, 31, 1, 0, 0);

            session.Feed("""{"Event":"MatchCreated","Data":{"MatchGuid":"RICH1"}}""", t0);
            session.Feed("""
            {
              "Event": "UpdateState",
              "Data": {
                "MatchGuid": "RICH1",
                "Players": [
                  {"Name": "Ajit", "PrimaryId": "Steam|76561198012345678|0", "TeamNum": 0},
                  {"Name": "Opp", "PrimaryId": "Steam|76561198099999999|0", "TeamNum": 1}
                ],
                "Game": {
                  "Arena": "Mall_Day_P",
                  "PlaylistId": 11,
                  "bOvertime": false,
                  "Teams": [{"TeamNum": 0, "Score": 2}, {"TeamNum": 1, "Score": 2}]
                }
              }
            }
            """, t0.AddSeconds(1));

            // Goal followed immediately by AerialGoal + HatTrick -> 1 Goal bookmark + upgrades (no duplicate Goal bookmarks!)
            var g1 = session.Feed("""{"Event":"StatfeedEvent","Data":{"EventName":"Goal","MainTarget":{"Name":"Ajit"}}}""", t0.AddSeconds(20));
            Assert.Single(g1.OfType<RocketLeagueBookmark>());

            var g2 = session.Feed("""{"Event":"StatfeedEvent","Data":{"EventName":"AerialGoal","MainTarget":{"Name":"Ajit"}}}""", t0.AddSeconds(20.1));
            Assert.Empty(g2.OfType<RocketLeagueBookmark>());
            var aerialUp = Assert.Single(g2.OfType<RocketLeagueBookmarkUpgrade>());
            Assert.Equal(BookmarkSubtype.AerialGoal, aerialUp.Subtype);

            var g3 = session.Feed("""{"Event":"StatfeedEvent","Data":{"EventName":"HatTrick","MainTarget":{"Name":"Ajit"}}}""", t0.AddSeconds(20.2));
            Assert.Empty(g3.OfType<RocketLeagueBookmark>());
            var hatUp = Assert.Single(g3.OfType<RocketLeagueBookmarkUpgrade>());
            Assert.Equal(BookmarkSubtype.HatTrick, hatUp.Subtype);

            // Disabled demolition event should emit nothing
            var demo = session.Feed("""{"Event":"StatfeedEvent","Data":{"EventName":"Demolition","MainTarget":{"Name":"Ajit"}}}""", t0.AddSeconds(35));
            Assert.Empty(demo);

            // Overtime update tags mode with (OT) and tags GoalScored as OvertimeGoal
            var otState = session.Feed("""
            {
              "Event": "UpdateState",
              "Data": {
                "MatchGuid": "RICH1",
                "Players": [
                  {"Name": "Ajit", "PrimaryId": "Steam|76561198012345678|0", "TeamNum": 0},
                  {"Name": "Opp", "PrimaryId": "Steam|76561198099999999|0", "TeamNum": 1}
                ],
                "Game": {
                  "Arena": "Mall_Day_P",
                  "PlaylistId": 11,
                  "bOvertime": true,
                  "Teams": [{"TeamNum": 0, "Score": 2}, {"TeamNum": 1, "Score": 2}]
                }
              }
            }
            """, t0.AddSeconds(50));
            var otUpdate = Assert.Single(otState.OfType<RocketLeagueMatchUpdated>());
            Assert.Equal("Ranked 2v2 (OT)", otUpdate.Mode);
            Assert.Equal("Boostfield Mall", otUpdate.Map);

            var otGoal = session.Feed("""{"Event":"GoalScored","Data":{"Scorer":{"Name":"Ajit","TeamNum":0}}}""", t0.AddSeconds(60));
            var otBm = Assert.Single(otGoal.OfType<RocketLeagueBookmark>());
            Assert.Equal(BookmarkType.Goal, otBm.Type);
            Assert.Equal(BookmarkSubtype.OvertimeGoal, otBm.Subtype);

            // MVP event -> Victory (Mvp)
            var mvp = session.Feed("""{"Event":"StatfeedEvent","Data":{"EventName":"MVP","MainTarget":{"Name":"Ajit"}}}""", t0.AddSeconds(65));
            var mvpBm = Assert.Single(mvp.OfType<RocketLeagueBookmark>());
            Assert.Equal(BookmarkType.Victory, mvpBm.Type);
            Assert.Equal(BookmarkSubtype.Mvp, mvpBm.Subtype);
        }
    }
}
