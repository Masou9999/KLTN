using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using KLTN.Game.Domain;
using Newtonsoft.Json.Linq;
using Unity.Services.Authentication;
using Unity.Services.CloudCode;

namespace KLTN.Infrastructure.CloudCode
{
    /// <summary>Player-authenticated registration and settlement for listen matches.</summary>
    public static class ListenMatchClient
    {
        #region Player Calls

        public static string PlayerId => AuthenticationService.Instance.PlayerId;

        public static Task<string> RegisterAsync(
            string matchId, string hostPlayerId, CancellationToken cancellationToken,
            bool ranked = true)
        {
            return CallAsync<string>(ranked ? "RegisterListenMatch" : "RegisterUnrankedListenMatch", new Dictionary<string, object>
            {
                ["matchId"] = matchId,
                ["hostPlayerId"] = hostPlayerId,
            }, cancellationToken);
        }

        /// <summary>Fetches a backend-verified roster; no client-supplied rank is accepted.</summary>
        public static Task<JObject> GetProfilesAsync(
            string matchId, CancellationToken cancellationToken)
        {
            return CallAsync<JObject>("GetListenMatchProfiles",
                new Dictionary<string, object> { ["matchId"] = matchId },
                cancellationToken);
        }

        public static Task<string> FindRecoveryAsync()
        {
            return RecoverAsync("", false);
        }

        public static Task<string> SaveRecoveryAsync(string matchId, string json)
        {
            return CallAsync<string>("RecoverMatch", new Dictionary<string, object>
            {
                ["matchId"] = matchId, ["surrender"] = false, ["recoveryRoute"] = json
            }, CancellationToken.None);
        }

        public static Task<string> RecoverAsync(string matchId, bool surrender)
        {
            return CallAsync<string>("RecoverMatch", new Dictionary<string, object>
            {
                ["matchId"] = matchId, ["surrender"] = surrender
            }, CancellationToken.None);
        }

        public static Task<string> PulseAsync(string matchId, int round, CancellationToken token)
        {
            return CallAsync<string>("ListenPulse", new Dictionary<string, object>
            {
                ["matchId"] = matchId, ["round"] = round
            }, token);
        }

        public static async Task<MatchSettlementResult> ReportAsync(
            string matchId, MatchOutcome outcome, SeatId? surrenderedSeat, int roundNumber,
            CancellationToken cancellationToken, bool ranked = true)
        {
            JObject response = await CallAsync<JObject>(ranked ? "ReportListenResult" : "FinishPrivateMatch",
                new Dictionary<string, object>
                {
                    ["matchId"] = matchId,
                    ["outcome"] = outcome.ToString(),
                    ["hostSurrendered"] = surrenderedSeat == SeatId.Host,
                    ["guestSurrendered"] = surrenderedSeat == SeatId.Guest,
                    ["roundNumber"] = roundNumber,
                }, cancellationToken);
            if (!(response?["players"] is JArray players) || players.Count != 2)
                return MatchSettlementResult.Fail("Máy chủ trả kết quả không hợp lệ.");
            return CloudCodeMatchResultReporter.ParseSettlement(response);
        }

        #endregion

        #region Retry And Timeout

        /// <summary>Retries use the same match ID, so a lost response cannot pay twice.</summary>
        private static async Task<T> CallAsync<T>(
            string endpoint, Dictionary<string, object> parameters,
            CancellationToken cancellationToken)
        {
            string owner = PlayerId;
            for (int attempt = 0; ; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!AuthenticationService.Instance.IsSignedIn || owner != PlayerId)
                    throw new OperationCanceledException("Tài khoản đã thay đổi.");
                Task<T> call = CloudCodeService.Instance.CallModuleEndpointAsync<T>(
                    CloudCodeMatchResultReporter.ModuleName, endpoint, parameters);
                try
                {
                    if (await Task.WhenAny(call, FrameDelay.Delay(15000, cancellationToken)) != call)
                    {
                        ObserveFailure(call);
                        cancellationToken.ThrowIfCancellationRequested();
                        throw new TimeoutException("Máy chủ lưu kết quả phản hồi quá chậm.");
                    }
                    return await call;
                }
                catch when (attempt < 2 && !cancellationToken.IsCancellationRequested)
                {
                    await FrameDelay.Delay(1000 << attempt, cancellationToken);
                }
            }
        }

        private static void ObserveFailure(Task call)
        {
            call.ContinueWith(task => { _ = task.Exception; },
                TaskContinuationOptions.OnlyOnFaulted);
        }

        #endregion
    }
}
