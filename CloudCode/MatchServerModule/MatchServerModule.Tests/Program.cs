using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using KLTN.CloudCode.MatchServer;
using KLTN.CloudCode.Shared;
using KLTN.Game.Domain.Ranking;

// Integration test against the Firestore emulator (see CloudCode/MatchServerModule/README.md).
// UGS is faked: player tokens are signed with a local RSA key served as the JWKS, and the
// oidc-firebase lookup is a dictionary. Times are explicit so cooldown/season cases are exact.
class P
{
    const string Project = "proj-kltn";
    const string Issuer = "https://player-auth.test";
    static readonly HttpClient http = new HttpClient();
    static FirestoreAdmin fs;
    static int fails;
    static RSA key = RSA.Create(2048);

    sealed class FakeLookup : IPlayerIdentityLookup
    {
        public readonly Dictionary<string, string> Links = new Dictionary<string, string>();
        public int Calls;

        public Task<string> GetFirebaseUidAsync(string playerId, string accessToken, string projectId)
        {
            Calls++;
            return Task.FromResult(Links.TryGetValue(playerId, out string uid) ? uid : null);
        }
    }

    static void Check(bool ok, string name)
    {
        Console.WriteLine((ok ? "ok   " : "FAIL ") + name);
        if (!ok) fails++;
    }

    static async Task<int> Main()
    {
        string emulator = "http://127.0.0.1:" + (Environment.GetEnvironmentVariable("KLTN_TEST_EMULATOR_PORT") ?? "8080");
        fs = new FirestoreAdmin(http, null, "demo-kltn", emulator);
        await http.DeleteAsync(emulator + "/emulator/v1/projects/demo-kltn/databases/(default)/documents");

        long H = 3_600_000, M = 60_000;
        long T = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        // Season 1 = [T - 1h, T + 2h), points locked from T + 1.5h.
        await Put("config/season", new JsonObject
        {
            ["anchorSeasonId"] = FirestoreAdmin.Integer(1),
            ["anchorStartMs"] = FirestoreAdmin.Integer(T - H),
            ["durationMs"] = FirestoreAdmin.Integer(3 * H),
            ["lockMs"] = FirestoreAdmin.Integer(30 * M),
            ["pendingSeasonId"] = FirestoreAdmin.Integer(0),
        });
        await User("u1", "user000001", 0, 0, "MaDa", "MaDoi", "MaMatMam");
        await User("u2", "user000002", 100, 0, "MaDa");
        await User("u3", "user000003", 0, 0, "MaDa");
        await Put("seasons/1/entries/u2", Row("user000002", 160, 0, 0));  // Gold
        await Put("seasons/1/entries/u3", Row("user000003", 10, 0, 0));   // Bronze

        var lookup = new FakeLookup();
        lookup.Links["p1"] = "u1";
        lookup.Links["p2"] = "u2";
        lookup.Links["p3"] = "u3";
        string jwks = Jwks();
        var verifier = new UgsPlayerTokenVerifier(() => Task.FromResult(jwks), Issuer);

        // ---- Ticket tier (FR-RANK-12) ----
        TicketTierResult t1 = await TicketTier.GetAsync(fs, lookup, "p1", "tok", Project, T);
        TicketTierResult t2 = await TicketTier.GetAsync(fs, lookup, "p2", "tok", Project, T);
        Check(t1.Tier == 0 && t1.SeasonId == 1 && t2.Tier == (int)RankTier.Gold, $"GetTicketTier reads season points (p1 {t1.Tier}, p2 {t2.Tier}, season {t1.SeasonId})");
        Check(await PlayerDirectory.GetUidAsync(fs, "p1") == "u1", "GetTicketTier records ugsPlayers/p1 = u1");
        int calls = lookup.Calls;
        await TicketTier.GetAsync(fs, lookup, "p1", "tok", Project, T);
        Check(lookup.Calls == calls, "second GetTicketTier uses the stored link");
        Check(await Throws(() => TicketTier.GetAsync(fs, lookup, "nobody", "tok", Project, T), "no_firebase_link"), "player without Firebase link refused");
        Check(MatchRecords.TiersCanMeet(new[] { RankTier.Silver, RankTier.Gold }) && !MatchRecords.TiersCanMeet(new[] { RankTier.Bronze, RankTier.Gold }), "allocator tier rule: 1 tier apart ok, 2 apart refused");
        await TicketTier.GetAsync(fs, lookup, "p3", "tok", Project, T);
        (RankTier tierP3, _) = await SeasonDocuments.TierAsync(fs, await PlayerDirectory.GetUidAsync(fs, "p3"), T);
        Check(!MatchRecords.TiersCanMeet(new[] { tierP3, RankTier.Gold }), "allocator re-check from Firestore: Bronze p3 vs Gold p2 refused");

        // ---- Admission (FR-MM-09) ----
        string token = MatchRecords.NewToken();
        await MatchRecords.CreateAsync(fs, "m1", MatchRecords.HashToken(token), new[] { "p1", "p2" }, new[] { RankTier.Bronze, RankTier.Bronze }, true, "mm-1", T - 5 * M);
        Check(MatchRecords.HashToken(token).Length == 64 && token.Length >= 43, "token is >= 32 bytes base64url, Firestore keeps SHA-256 hex");
        Task<AdmitResult> Admit(string match, string tok, string player, string jwt) => MatchService.AdmitAsync(fs, verifier, lookup, Project, match, tok, player, jwt, T);
        string good = Jwt("p1", T / 1000 + 3600);
        Check((await Admit("nope", token, "p1", good)).Reason == "unknown_match", "unknown match refused");
        Check((await Admit("m1", "wrong", "p1", good)).Reason == "bad_token", "wrong match token refused");
        Check((await Admit("m1", token, "p3", Jwt("p3", T / 1000 + 3600))).Reason == "not_in_match", "player not in the match refused");
        Check((await Admit("m1", token, "p1", Jwt("p2", T / 1000 + 3600))).Reason == "bad_player_token:wrong_player", "token of another player refused");
        Check((await Admit("m1", token, "p1", Jwt("p1", T / 1000 - 600))).Reason == "bad_player_token:expired", "expired player token refused");
        Check((await Admit("m1", token, "p1", Jwt("p1", T / 1000 + 3600, project: "other"))).Reason == "bad_player_token:wrong_project", "token of another project refused");
        Check((await Admit("m1", token, "p1", Forged("p1", T / 1000 + 3600))).Reason == "bad_player_token:bad_signature", "forged signature refused");
        AdmitResult a1 = await Admit("m1", token, "p1", good);
        Check(a1.Admitted && a1.Uid == "u1" && a1.Username == "user000001" && string.Join(",", a1.OwnedCardIds) == "MaDa,MaDoi,MaMatMam" && a1.Tier == 0,
            $"valid player admitted with loadout ({string.Join(",", a1.OwnedCardIds)})");

        // ---- Settlement (FR-SHOP-08/09, FR-RANK-05..07) ----
        MatchService.Report Rep(string match, string tok, string outcome, string surrendered, int round, long started) => new MatchService.Report
        {
            MatchId = match, MatchToken = tok, HostPlayerId = "p1", GuestPlayerId = "p2",
            Outcome = outcome, SurrenderedPlayerId = surrendered, RoundNumber = round, MatchStartedUtcMs = started,
        };
        long now = T;
        Check(await Throws(() => MatchService.ReportAsync(fs, Rep("m1", "wrong", "HostWon", null, 5, T - 4 * M), now), "bad_token"), "report with wrong token refused");
        var outsider = Rep("m1", token, "HostWon", null, 5, T - 4 * M);
        outsider.GuestPlayerId = "p3";
        Check(await Throws(() => MatchService.ReportAsync(fs, outsider, now), "not_in_match"), "report naming a player outside the match refused");
        Check(await Throws(() => MatchService.ReportAsync(fs, Rep("m1", token, "Running", null, 5, T - 4 * M), now), "bad_outcome"), "running/unknown outcome refused");

        ReportResultResponse r1 = await MatchService.ReportAsync(fs, Rep("m1", token, "HostWon", null, 5, T - 4 * M), now);
        PlayerSettlement h = r1.Players[0], g = r1.Players[1];
        Check(!r1.AlreadyReported && h.Result == "win" && h.Coins == 75 && h.Silver == 1 && g.Result == "loss" && g.Coins == 25 && g.Silver == 0, "win: 75 coins + 1 silver, loss: 25 coins");
        Check(h.Ranked && h.RankDelta == 30 && h.PointsAfter == 30 && g.Ranked && g.PointsBefore == 160 && g.PointsAfter == 140 && g.TierBefore == 2 && g.TierAfter == 1, "points: +30 / -20, tier Gold -> Silver");
        Check(await Coins("u1") == (75, 1) && await Coins("u2") == (125, 0), "wallets incremented once");
        var (row1, _) = await fs.GetAsync("seasons/1/entries/u1");
        var f1 = FirestoreAdmin.Fields(row1);
        Check(FirestoreAdmin.GetLong(f1, "wins") == 1 && FirestoreAdmin.GetLong(f1, "matches") == 1 && FirestoreAdmin.GetLong(f1, "winRate") == 10000
            && FirestoreAdmin.GetString(f1, "lastMatchId") == "m1" && FirestoreAdmin.GetString(f1, "username") == "user000001", "season row created with counters, winRate and username");
        var (res1, _) = await fs.GetAsync("seasons/1/entries/u2/results/m1");
        var (rew1, _) = await fs.GetAsync("users/u1/matchRewards/m1");
        Check(FirestoreAdmin.GetString(FirestoreAdmin.Fields(res1), "result") == "loss" && FirestoreAdmin.GetLong(FirestoreAdmin.Fields(res1), "delta") == -20
            && FirestoreAdmin.GetLong(FirestoreAdmin.Fields(rew1), "coins") == 75, "results/{matchId} and matchRewards/{matchId} written");
        var (m1doc, _) = await fs.GetAsync("matches/m1");
        Check(FirestoreAdmin.Has(FirestoreAdmin.Fields(m1doc), "reportedAt") && FirestoreAdmin.GetString(FirestoreAdmin.Fields(m1doc), "settlement").Contains("\"rankDelta\":30"), "matches/m1 has reportedAt + settlement");

        ReportResultResponse again = await MatchService.ReportAsync(fs, Rep("m1", token, "GuestWon", null, 9, T - 4 * M), now + M);
        Check(again.AlreadyReported && again.Players[0].Coins == 75 && again.Players[0].Result == "win", "repeated report returns the stored settlement (alreadyReported)");
        Check(await Coins("u1") == (75, 1) && await Coins("u2") == (125, 0), "repeated report pays nothing twice");
        Check(a1.Profile.Username == "user000001" && a1.Profile.Points == 0
            && a1.Profile.SeasonId == 1, "dedicated admission includes verified public profile");
        Check((await Admit("m1", token, "p1", good)).Reason == "match_finished", "finished match admits nobody");

        // Concurrent duplicate reports: exactly one settles.
        string tc = await NewMatch("mc", T - 3 * M);
        var parallel = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => MatchService.ReportAsync(fs, Rep("mc", tc, "Draw", null, 6, T - 2 * M), now + 2 * M)));
        Check(parallel.Count(x => !x.AlreadyReported) == 1, $"3 concurrent reports settle once ({parallel.Count(x => x.AlreadyReported)} saw alreadyReported)");
        Check(await Coins("u1") == (100, 1) && await Coins("u2") == (150, 0), "draw: 25 coins each, paid once");
        Check(parallel[0].Players.All(p => p.Ranked && p.RankDelta == 0 && p.Result == "draw"), "draw scores 0 points (counted as played)");

        // Cooldown: the next result within 60 s of the previous scored one is not scored (still rewarded).
        string tq = await NewMatch("mq", T - 3 * M);
        ReportResultResponse quick = await MatchService.ReportAsync(fs, Rep("mq", tq, "HostWon", null, 4, T - 2 * M), now + 2 * M + 30_000);
        Check(quick.Players.All(p => !p.Ranked && p.NotScoredReason == "cooldown") && quick.Players[0].Coins == 75, "result within 60 s: rewarded, not scored (cooldown)");

        // Early surrender (before round 3): the surrendering player gets nothing, the winner the full reward.
        string te = await NewMatch("me", T - M);
        ReportResultResponse early = await MatchService.ReportAsync(fs, Rep("me", te, "GuestWon", "p1", 2, T), now + 5 * M);
        Check(early.Players[0].Result == "surrender_early" && early.Players[0].Coins == 0 && early.Players[0].RankDelta == -20
            && early.Players[1].Result == "win" && early.Players[1].Coins == 75, "early surrender: 0 coins, -20 points; winner +75");

        // Floor at 0: p1 has 30 - 20 = 10 points; another loss leaves 0 (delta reported as -10).
        string tf = await NewMatch("mf", T + 6 * M);
        ReportResultResponse floor = await MatchService.ReportAsync(fs, Rep("mf", tf, "GuestWon", null, 5, T + 7 * M), now + 8 * M);
        Check(floor.Players[0].PointsBefore == 10 && floor.Players[0].PointsAfter == 0 && floor.Players[0].RankDelta == -10, "points never go below 0");

        // Late surrender (round >= 3): counts as a loss reward, "surrender" result.
        string tl = await NewMatch("ml", T + 9 * M);
        ReportResultResponse late = await MatchService.ReportAsync(fs, Rep("ml", tl, "HostWon", "p2", 3, T + 10 * M), now + 15 * M);
        Check(late.Players[1].Result == "surrender" && late.Players[1].Coins == 25 && late.Players[1].RankDelta == -20, "late surrender: 25 coins, -20 points");

        // Season window (FR-RANK-05): started before the season / after the lock / no season.
        string tb = await NewMatch("mb", T - H - 10 * M);
        ReportResultResponse before = await MatchService.ReportAsync(fs, Rep("mb", tb, "HostWon", null, 5, T - H - 5 * M), now + 20 * M);
        Check(before.Players.All(p => !p.Ranked && p.NotScoredReason == "started_before_season") && before.Players[0].Coins == 75, "match started before the season: rewarded, not scored");
        string ta = await NewMatch("ma", T + 95 * M);
        ReportResultResponse afterLock = await MatchService.ReportAsync(fs, Rep("ma", ta, "HostWon", null, 5, T + 96 * M), T + 100 * M);
        Check(afterLock.Players.All(p => p.NotScoredReason == "started_after_lock"), "match started after the points lock: not scored");
        string tw = await NewMatch("mw", T + 25 * M);
        ReportResultResponse wild = await MatchService.ReportAsync(fs, Rep("mw", tw, "HostWon", null, 5, T - 5 * H), now + 30 * M);
        Check(wild.Players[0].Ranked && wild.Players[0].RankDelta == 30, "impossible matchStartedUtcMs falls back to the allocation time");
        string tx = await NewMatch("mx", T + 30 * M);
        ReportResultResponse ended = await MatchService.ReportAsync(fs, Rep("mx", tx, "HostWon", null, 5, T + 31 * M), T + 2 * H + M);
        Check(ended.Players.All(p => !p.Ranked && p.NotScoredReason == "started_before_season"), "reported after its season ended: not scored in the next season");
        var drop = new HttpRequestMessage(HttpMethod.Delete, emulator + "/v1/projects/demo-kltn/databases/(default)/documents/config/season");
        drop.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "owner");
        (await http.SendAsync(drop)).EnsureSuccessStatusCode();
        string tn = await NewMatch("mn", T + 40 * M);
        ReportResultResponse noSeason = await MatchService.ReportAsync(fs, Rep("mn", tn, "HostWon", null, 5, T + 41 * M), now + 45 * M);
        Check(noSeason.Players.All(p => p.NotScoredReason == "no_active_season") && noSeason.Players[0].Coins == 75, "no season calendar yet: rewarded, not scored");

        // Unranked allocation.
        string tu = MatchRecords.NewToken();
        await MatchRecords.CreateAsync(fs, "mu", MatchRecords.HashToken(tu), new[] { "p1", "p2" }, new[] { RankTier.Bronze, RankTier.Bronze }, false, "mm-u", T + 35 * M);
        ReportResultResponse unranked = await MatchService.ReportAsync(fs, Rep("mu", tu, "HostWon", null, 5, T + 36 * M), now + 40 * M);
        Check(unranked.Players.All(p => !p.Ranked && p.NotScoredReason == "unranked") && unranked.Players[0].Coins == 75, "unranked match: rewarded, not scored");

        // ---- Multi-match servers (FR-MM-10, plan 05) ----
        var pick = ServerRecords.Candidates(new[]
        {
            new ServerInfo { ServerId = "dead", Capacity = 2, LastHeartbeatMs = T - 60_000 },
            new ServerInfo { ServerId = "draining", Capacity = 2, LastHeartbeatMs = T, Draining = true },
            new ServerInfo { ServerId = "full", Capacity = 2, LastHeartbeatMs = T, Slots = { "a", "b" } },
            new ServerInfo { ServerId = "empty", Capacity = 4, LastHeartbeatMs = T },
            new ServerInfo { ServerId = "half", Capacity = 2, LastHeartbeatMs = T, Slots = { "a" } },
        }, T);
        Check(string.Join(",", pick.Select(s => s.ServerId)) == "half,empty", $"candidates skip dead/draining/full servers, fullest first ({string.Join(",", pick.Select(s => s.ServerId))})");

        string serverToken = MatchRecords.NewToken();
        string firstToken = await NewMatch("sA", T);
        await MatchRecords.SetServerAsync(fs, "sA", "srv1");
        await ServerRecords.CreateAsync(fs, "srv1", "deploy-1", MatchRecords.HashToken(serverToken), 2, "sA", T);
        string bToken = await NewMatch("sB", T);
        Check(await ServerRecords.TryReserveAsync(fs, "sB", T) == null, "a booting server (no heartbeat yet) is not reused");

        Task<AssignedMatchesResult> Beat(string token, string[] known, string[] active, bool draining = false, long at = 0) =>
            ServerService.GetAssignedAsync(fs, "srv1", token, 2, known, active, draining, at == 0 ? T : at);
        Check(await Throws(() => Beat("wrong", new[] { "sA" }, new[] { "sA" }), "bad_token"), "heartbeat with a wrong SERVER_TOKEN refused");
        Check(await Throws(() => ServerService.GetAssignedAsync(fs, "nope", serverToken, 2, null, null, false, T), "unknown_server"), "heartbeat of an unknown server refused");
        AssignedMatchesResult beat1 = await Beat(serverToken, new[] { "sA" }, new[] { "sA" });
        Check(beat1.Matches.Count == 0, "first heartbeat: the env match is not handed out again");

        ServerInfo reused = await ServerRecords.TryReserveAsync(fs, "sB", T);
        Check(reused != null && reused.ServerId == "srv1" && reused.DeploymentId == "deploy-1" && reused.Slots.Count == 2, "allocator reuses the running server with a free slot");
        await MatchRecords.SetServerAsync(fs, "sB", "srv1");
        string cToken = await NewMatch("sC", T);
        Check(await ServerRecords.TryReserveAsync(fs, "sC", T) == null, "a full server is not chosen (allocator starts a new deployment)");

        AssignedMatchesResult beat2 = await Beat(serverToken, new[] { "sA" }, new[] { "sA" });
        AssignedMatch handed = beat2.Matches.SingleOrDefault();
        Check(handed != null && handed.MatchId == "sB" && handed.MatchmakerMatchId == "mm-sB" && string.Join(",", handed.Players) == "p1,p2" && handed.MatchToken.Length >= 43,
            "heartbeat hands the placed match to its server with players and a fresh token");
        Check((await Admit("sB", handed.MatchToken, "p1", good)).Admitted, "the handed-out MATCH_TOKEN admits players");
        Check((await Admit("sB", bToken, "p1", good)).Reason == "bad_token", "the allocator's discarded token for a reused match is refused");
        Check((await Admit("sA", firstToken, "p1", good)).Admitted, "the first match keeps its env MATCH_TOKEN");
        Check((await Beat(serverToken, new[] { "sA", "sB" }, new[] { "sA", "sB" })).Matches.Count == 0, "a known match is never handed out twice");

        await Beat(serverToken, new[] { "sA", "sB" }, new[] { "sB" });
        ServerInfo afterEnd = await ServerRecords.TryReserveAsync(fs, "sC", T);
        Check(afterEnd?.ServerId == "srv1", "a slot frees when the server reports the match ended");
        await MatchRecords.SetServerAsync(fs, "sC", "srv1");

        string dToken = await NewMatch("sD", T);
        await Beat(serverToken, new[] { "sA", "sB", "sC" }, new[] { "sB", "sC" }, at: T - 60_000);
        Check(await ServerRecords.TryReserveAsync(fs, "sD", T) == null, "a server whose heartbeat is stale is not chosen");

        await Beat(serverToken, new[] { "sA", "sB", "sC" }, new[] { "sC" }, draining: true);
        Check(await ServerRecords.TryReserveAsync(fs, "sD", T) == null, "a draining server is not chosen");
        await Beat(serverToken, new[] { "sA", "sB", "sC" }, new[] { "sC" });
        Task<ServerInfo>[] race = { ServerRecords.TryReserveAsync(fs, "sD", T), ServerRecords.TryReserveAsync(fs, "sE", T) };
        ServerInfo[] raced = await Task.WhenAll(race);
        (JsonObject srv, _) = await fs.GetAsync(ServerRecords.ServerPath("srv1"));
        List<string> slotsNow = FirestoreAdmin.GetStrings(FirestoreAdmin.Fields(srv), "slots");
        Check(raced.Count(r => r != null) == 1 && slotsNow.Count == 2, $"two allocations racing for the last slot: only one wins (slots {string.Join(",", slotsNow)})");

        string winner = raced[0] != null ? "sD" : "sE";
        await NewMatch("sE", T);
        await MatchRecords.SetServerAsync(fs, winner, "srv1");
        AssignedMatchesResult stale = await Beat(serverToken, new[] { "sA", "sB", "sC" }, new[] { "sC" }, at: T + ServerService.AssignmentTtlMs + 1000);
        Check(stale.Matches.Count == 0, "a placed match older than the TTL is dropped instead of handed out");
        _ = cToken;
        _ = dToken;

        var recoveryId = MatchRecords.NewMatchId();
        var recoveryToken = await NewMatch(recoveryId, T);
        Check(await Throws(() => MatchRecovery.PlayerAsync(fs, recoveryId, "outsider", true, now),
            "not_in_match"), "recovery checks authenticated roster");
        Check(await Throws(() => MatchRecovery.PollAsync(fs, recoveryId, null, "invalid", 1, now),
            "bad_token"), "dedicated poll requires its own match token");
        Check(await MatchRecovery.PlayerAsync(fs, recoveryId, "p2", true, now) == "preparing",
            "allocated seat cannot surrender before the match starts");
        await MatchRecovery.PollAsync(fs, recoveryId, null, recoveryToken, 1, now);
        string routeJson = new JsonObject {
            ["owner"] = "p2", ["matchId"] = recoveryId, ["route"] = 1,
            ["ip"] = "example.invalid", ["port"] = 443
        }.ToJsonString();
        Check(await MatchRecovery.FindRouteAsync(fs, "p2", now) == "",
            "fresh account has no recovery route");
        await MatchRecovery.SaveRouteAsync(fs, "p2", recoveryId, routeJson);
        Check(await MatchRecovery.FindRouteAsync(fs, "p2", now) == routeJson,
            "new browser with no local storage discovers its active match by authenticated account");
        Check(await MatchRecovery.FindRouteAsync(fs, "p1", now) == "",
            "opponent cannot receive the other account recovery route");
        Check(await Throws(() => MatchRecovery.SaveRouteAsync(fs, "p1", recoveryId, routeJson),
            "bad_route"), "cannot save another account route");
        await MatchRecovery.PlayerAsync(fs, recoveryId, "p2", true, now);
        Check(await MatchRecovery.PollAsync(fs, recoveryId, null, recoveryToken, 1, now) == "p2",
            "dedicated receives pending surrender");
        await MatchService.ReportAsync(fs, Rep(recoveryId, recoveryToken, "HostWon", "p2", 3, T), now);
        Check(await MatchRecovery.PlayerAsync(fs, recoveryId, "p2", true, now) == "lost",
            "lost acknowledgement returns finalized dedicated result");
        Check(await MatchRecovery.FindRouteAsync(fs, "p2", now) == "",
            "finished match is not rediscovered after browser restart");
        recoveryId = MatchRecords.NewMatchId();
        recoveryToken = await NewMatch(recoveryId, T);
        var beforeDraw = await Coins("u1");
        await MatchService.ReportAsync(fs, Rep(recoveryId, recoveryToken, "AbandonedDraw", null, 3, T), now);
        Check(await Coins("u1") == beforeDraw &&
            await MatchRecovery.PlayerAsync(fs, recoveryId, "p1", false, now) == "finished",
            "both absent closes recovery without rewards");
        await CheckListenMatches(lookup, T + 10 * H);

        Console.WriteLine(fails == 0 ? "\nall passed" : $"\n{fails} failed");
        fails += await UsernameChecks.Run(fs, T);
        return fails;
    }

    #region Helpers

    static async Task CheckListenMatches(FakeLookup lookup, long at)
    {
        await Put("config/season", new JsonObject
        {
            ["anchorSeasonId"] = FirestoreAdmin.Integer(50),
            ["anchorStartMs"] = FirestoreAdmin.Integer(at - 60000),
            ["durationMs"] = FirestoreAdmin.Integer(3600000),
            ["lockMs"] = FirestoreAdmin.Integer(300000),
        });
        Task<string> Join(string id, string player, long time) => ListenMatchService.RegisterAsync(
            fs, lookup, Project, player, "tok", id, "p1", time);
        Task<ReportResultResponse> Report(string id, string caller, long time,
            string outcome = "HostWon", bool hostSurrendered = false, int round = 5) =>
            ListenMatchService.ReportAsync(fs, caller, id, outcome, hostSurrendered, false, round, time);

        string id = MatchRecords.NewMatchId();
        Check(await Throws(() => Join("../bad", "p1", at), "bad_match_id"), "listen rejects malformed IDs");
        Check(await Throws(() => Join(id, "p2", at), "host_not_registered"), "listen guest cannot create host's match");
        Check(await Join(id, "p1", at) == "p1", "listen host registers own identity");
        var beforeHost = await Coins("u1");
        var beforeGuest = await Coins("u2");
        Check(await Throws(() => Report(id, "p1", at), "players_not_registered"), "listen requires both participants");
        Check(await Join(id, "p1", at + 1000) == "p1", "listen registration retry is idempotent");
        lookup.Links["p1-alias"] = "u1";
        Check(await Throws(() => Join(id, "p1-alias", at), "same_account"), "listen rejects two identities for same account");
        Check(await Join(id, "p2", at + 2000) == "p2", "listen guest registers own identity");
        Check(await Join(id, "p2", at + 3000) == "p2", "listen guest can reconnect without changing roster");
        Check(await Throws(() => Join(id, "p3", at + 3000), "match_full_or_finished"), "listen third player cannot replace guest");
        Check(await Throws(() => Report(id, "p2", at + 5000), "not_listen_host"), "listen guest cannot report");
        Check(await Throws(() => Report(id, "p3", at + 5000), "not_listen_host"), "listen outsider cannot report");
        Check(await Throws(() => Report(id, "p1", at + 5000, "Running"), "bad_outcome"), "listen rejects unfinished outcome");
        var results = await Task.WhenAll(Report(id, "p1", at + 10000), Report(id, "p1", at + 10000));
        Check(results.Count(r => !r.AlreadyReported) == 1, "listen concurrent reports commit once");
        var result = results[0];
        Check(result.Players[0].RankDelta == 30 && result.Players[0].Coins == 75
            && result.Players[0].Silver == 1 && result.Players[1].Coins == 25,
            "listen settles rank, coins and silver together");
        Check(await Coins("u1") == (beforeHost.coins + 75, beforeHost.silver + 1)
            && await Coins("u2") == (beforeGuest.coins + 25, beforeGuest.silver), "listen duplicate report never pays twice");
        var replay = await Report(id, "p1", at + 20000, "GuestWon");
        Check(replay.AlreadyReported && replay.Players[0].Result == "win", "listen replay returns original result");

        string expired = MatchRecords.NewMatchId();
        await Join(expired, "p1", at);
        Check(await Throws(() => Join(expired, "p2", at + 120001), "registration_expired"), "listen rejects late first registration");
        string crash = MatchRecords.NewMatchId();
        var wallet = await Coins("u1");
        await Join(crash, "p1", at);
        await Join(crash, "p2", at);
        Check(await Coins("u1") == wallet, "listen registration alone never grants rewards (host crash)");
        var (crashed, _) = await fs.GetAsync(MatchRecords.MatchPath(crash));
        Check(!FirestoreAdmin.Has(FirestoreAdmin.Fields(crashed), "reportedAt"), "listen unfinished match has no settlement");
        var surrender = await Report(crash, "p1", at + 90000, "GuestWon", true, 2);
        Check(surrender.Players[0].Coins == 0 && surrender.Players[0].RankDelta == -20
            && surrender.Players[1].Coins == 75, "listen early surrender retains existing points and rewards policy");

        string dedicated = MatchRecords.NewMatchId();
        await NewMatch(dedicated, at);
        Check(await Throws(() => Join(dedicated, "p1", at), "not_listen_host"), "listen cannot register over dedicated allocation");
        Check(await Throws(() => Report(dedicated, "p1", at), "not_listen_host"), "listen endpoint cannot settle dedicated match");

        // Profile-only registration must never change rewards or trust a supplied rank.
        string casual = MatchRecords.NewMatchId();
        Task<string> Casual(string player, bool ranked = false) =>
            ListenMatchService.RegisterAsync(fs, lookup, Project, player, "tok",
                casual, "p1", at, ranked);
        await Casual("p1");
        Check(await Throws(() => ListenMatchService.GetProfilesAsync(fs, "p1", casual, at),
            "players_not_registered"), "profiles wait for authenticated pair");
        await Casual("p2");
        await Put("seasons/50/entries/u1", Row("user000001", 60, 0, 0));
        await Put("seasons/50/entries/u2", Row("user000002", 420, 0, 0));
        var profiles = await ListenMatchService.GetProfilesAsync(fs, "p1", casual, at);
        Check(profiles.Host.Username == "user000001" && profiles.Host.Points == 60
            && profiles.Guest.Username == "user000002" && profiles.Guest.Points == 420
            && profiles.Guest.SeasonId == 50, "profiles use backend points in host/guest order");
        var properties = typeof(PublicMatchProfile).GetProperties()
            .Select(p => p.Name).OrderBy(n => n).ToArray();
        Check(string.Join(",", properties) == "Points,SeasonId,Username",
            "public profile allowlist excludes account IDs, wallets and cards");
        Check(await Throws(() => ListenMatchService.GetProfilesAsync(fs, "p3", casual, at),
            "not_listen_host"), "outsider cannot read another match profiles");
        Check(await Throws(() => ListenMatchService.GetProfilesAsync(fs, "p2", casual, at),
            "not_listen_host"), "guest cannot impersonate profile-fetching host");
        Check(await Throws(() => ListenMatchService.GetProfilesAsync(fs, "p1", dedicated, at),
            "not_listen_host"), "listen profile endpoint cannot cross into dedicated match");
        Check(await Throws(() => Casual("p1", true), "ranked_mode_mismatch"),
            "profile-only registration cannot be upgraded to ranked");
        wallet = await Coins("u1");
        Check(await Throws(() => Report(casual, "p1", at + 90000), "unranked_match"),
            "profile-only match cannot award currency or points");
        Check(await Coins("u1") == wallet, "profile reads leave wallet unchanged");
        Check(await Casual("p2") == "p2", "profile-only reconnect preserves roster");
        async Task<string> RecoveryRoom()
        {
            var id = MatchRecords.NewMatchId();
            foreach (var player in new[] { "p1", "p2" })
                await ListenMatchService.RegisterAsync(fs, lookup, Project, player, "tok", id,
                    "p1", at, ranked: false);
            await MatchRecovery.PollAsync(fs, id, "p1", null, 1, at);
            return id;
        }
        var room = await RecoveryRoom();
        Check(await MatchRecovery.PlayerAsync(fs, room, "p2", false, at + 44999) == "active",
            "held for exactly 45 seconds");
        Check(await Throws(() => MatchRecovery.PollAsync(fs, room, "p2", null, 1, at + 1000),
            "not_listen_host"), "guest cannot renew host lease");
        await MatchRecovery.PollAsync(fs, room, "p1", null, 3, at + 40000);
        Check(await MatchRecovery.PlayerAsync(fs, room, "p2", false, at + 45000) == "active",
            "guest losing contact cannot forfeit a live host");
        Check((await fs.DueListenMatchesAsync(at + 85000)).Contains(room), "sweeper finds overdue match");
        var decisions = await Task.WhenAll(MatchRecovery.PlayerAsync(fs, room, "p2", false, at + 85000),
            MatchRecovery.PlayerAsync(fs, room, "p1", true, at + 85001));
        Check(decisions[0] == "won" && decisions[1] == "lost", "simultaneous expiry and quit settle once");
        Check(await Coins("u1") == wallet, "casual recovery does not pay rewards");
        room = await RecoveryRoom();
        Check(await MatchRecovery.PlayerAsync(fs, room, "p2", true, at + 1) == "pending"
            && await MatchRecovery.PlayerAsync(fs, room, "p2", true, at + 2) == "pending",
            "surrender survives lost reply and retry");
        Check(await MatchRecovery.PollAsync(fs, room, "p1", null, 3, at + 3) == "p2",
            "host receives surrender from registered guest");
        Check(await MatchRecovery.PlayerAsync(fs, room, "p2", false, at + 50000) == "lost",
            "earlier surrender survives host expiry");
        room = await RecoveryRoom();
        Check(await MatchRecovery.PlayerAsync(fs, room, "p1", true, at + 1) == "lost",
            "explicit host exit settles immediately");
        room = await RecoveryRoom();
        await MatchRecovery.SweepAsync(fs, at + 45000);
        var finalized = FirestoreAdmin.Fields((await fs.GetAsync(MatchRecords.MatchPath(room))).document);
        Check(FirestoreAdmin.GetString(finalized, "winnerPlayerId") == "p2"
            && !(await fs.DueListenMatchesAsync(at + 50000)).Contains(room),
            "offline sweep closes match without either participant and removes it from due matches");
        var noSeason = await PublicMatchProfile.ReadAsync(fs, "u1", at - 120000);
        Check(noSeason.SeasonId == 0 && noSeason.Points == -1,
            "no active season is unavailable, not fabricated Bronze zero");
    }

    static async Task<string> NewMatch(string id, long createdAt)
    {
        string tok = MatchRecords.NewToken();
        await MatchRecords.CreateAsync(fs, id, MatchRecords.HashToken(tok), new[] { "p1", "p2" }, new[] { RankTier.Bronze, RankTier.Bronze }, true, "mm-" + id, createdAt);
        return tok;
    }

    static Task Put(string path, JsonObject fields) => fs.CommitAsync(new JsonArray { fs.Write(path, fields) });

    static async Task User(string uid, string username, int coins, int silver, params string[] cards)
    {
        await Put("users/" + uid, new JsonObject
        {
            ["username"] = FirestoreAdmin.String(username),
            ["coins"] = FirestoreAdmin.Integer(coins),
            ["silver"] = FirestoreAdmin.Integer(silver),
        });

        foreach (string card in cards)
        {
            await Put($"users/{uid}/ownedCards/{card}", new JsonObject { ["source"] = FirestoreAdmin.String("starter") });
        }
    }

    static JsonObject Row(string username, int points, int wins, int matches) => new JsonObject
    {
        ["username"] = FirestoreAdmin.String(username),
        ["points"] = FirestoreAdmin.Integer(points),
        ["wins"] = FirestoreAdmin.Integer(wins),
        ["losses"] = FirestoreAdmin.Integer(matches - wins),
        ["draws"] = FirestoreAdmin.Integer(0),
        ["matches"] = FirestoreAdmin.Integer(matches),
        ["winRate"] = FirestoreAdmin.Integer(SeasonStanding.WinRateOf(wins, matches)),
        ["updatedAt"] = FirestoreAdmin.Timestamp(0),
    };

    static async Task<(long coins, long silver)> Coins(string uid)
    {
        var (user, _) = await fs.GetAsync("users/" + uid);
        var f = FirestoreAdmin.Fields(user);
        return (FirestoreAdmin.GetLong(f, "coins"), FirestoreAdmin.GetLong(f, "silver"));
    }

    static async Task<bool> Throws(Func<Task> call, string reason)
    {
        try
        {
            await call();
            return false;
        }
        catch (MatchRejectedException exception)
        {
            return exception.Reason == reason;
        }
    }

    static string B64(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    static string Jwks()
    {
        RSAParameters p = key.ExportParameters(false);
        return JsonSerializer.Serialize(new { keys = new[] { new { kty = "RSA", kid = "k1", alg = "RS256", n = B64(p.Modulus), e = B64(p.Exponent) } } });
    }

    static string Jwt(string sub, long exp, string project = Project, RSA signer = null)
    {
        string header = B64(JsonSerializer.SerializeToUtf8Bytes(new { alg = "RS256", kid = "k1", typ = "JWT" }));
        string claims = B64(JsonSerializer.SerializeToUtf8Bytes(new
        {
            iss = Issuer, sub, project_id = project, aud = new[] { "upid:" + project, "envName:production" },
            exp, nbf = exp - 7200, iat = exp - 7200,
        }));
        byte[] signature = (signer ?? key).SignData(Encoding.ASCII.GetBytes(header + "." + claims), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return header + "." + claims + "." + B64(signature);
    }

    static string Forged(string sub, long exp)
    {
        using RSA other = RSA.Create(2048);
        return Jwt(sub, exp, Project, other);
    }

    #endregion
}
