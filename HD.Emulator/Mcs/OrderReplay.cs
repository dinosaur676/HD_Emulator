using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace HD.Emulator.Mcs
{
    /// <summary>재현 대상 오더 1건 (Connector mcs_order 의 MCS 오더 행)</summary>
    public sealed class ReplayOrder
    {
        public string OrigId { get; init; } = "";
        public DateTime RegTime { get; init; }
        public string Source { get; init; } = "";
        public string Dest { get; init; } = "";
        public string CarrierId { get; init; } = "";
        public string PalletType { get; init; } = "";
        public string Priority { get; init; } = "";
        public string State { get; init; } = "";

        /// <summary>목록 표시용 등록 시각</summary>
        public string RegTimeText => RegTime.ToString("yyyy-MM-dd HH:mm:ss.fff");
    }

    /// <summary>
    /// 오더 재현 — Connector 공용 REST(/api/table/mcs_order) 에서 기간 내 MCS 오더(OrderSrc=MCS)를 받아,
    /// 원래 등록 시각 간격(÷ 배속)대로 acs/command 로 다시 보낸다.
    /// commandId = "원래ID:시뮬레이션ID" (Connector 중복 commandId 거부 회피). 호기는 비워 ACS 자동 배차.
    /// </summary>
    public static class OrderReplay
    {
        /// <summary>/api/table 1회 최대 행 수 (Connector TableQueryOption.MaxLimit)</summary>
        private const int PageLimit = 1000;
        private static readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };

        /// <summary>
        /// 기간 내 MCS 오더 조회 (등록 시각 오름차순). 응답이 1000건이면 가장 오래된 등록 시각을 새 to 로 두고 이어 받는다
        /// (mcs_order 는 registration_date DESC 정렬, to 는 포함 조건이라 경계 행은 order_id 로 중복 제거).
        /// </summary>
        public static async Task<List<ReplayOrder>> FetchAsync(string restBase, DateTime from, DateTime to, CancellationToken ct)
        {
            var byId = new Dictionary<string, ReplayOrder>();
            DateTime curTo = to;
            for (int page = 1; ; page++)
            {
                string url = $"{restBase.TrimEnd('/')}/api/table/mcs_order?limit={PageLimit}&OrderSrc=eq:MCS"
                           + $"&from={Uri.EscapeDataString(Fmt(from))}&to={Uri.EscapeDataString(Fmt(curTo))}";
                string json = await _http.GetStringAsync(url, ct);
                var rows = JArray.Parse(json);

                int added = 0;
                DateTime? oldest = null;
                foreach (var r in rows)
                {
                    var o = Parse(r);
                    if (o == null) continue;
                    if (oldest == null || o.RegTime < oldest) oldest = o.RegTime;
                    if (byId.TryAdd(o.OrigId, o)) added++;
                }
                EmulHub.Log("INFO", "replay", $"조회 page {page}: rows={rows.Count}, 신규={added}, to={Fmt(curTo)}");

                if (rows.Count < PageLimit || added == 0 || oldest == null) break;
                // 같은 초에 1000건 넘게 몰린 극단 경우가 아니면 to 를 앞당겨 다음 페이지를 받는다
                DateTime next = oldest.Value.AddTicks(-(oldest.Value.Ticks % TimeSpan.TicksPerSecond)); // 초 단위로 내림 (registration_date 정밀도)
                if (next >= curTo) break;
                curTo = next;
            }
            // 이전 재현으로 들어간 오더("원래ID:시뮬레이션ID")는 제외 — 같은 기간을 다시 재현할 때 재현분이 또 재현되지 않게.
            // (페이지 진행 판단에는 포함해야 하므로 조회가 끝난 뒤 거른다)
            int replayed = byId.Values.Count(o => o.OrigId.Contains(':'));
            if (replayed > 0)
                EmulHub.Log("INFO", "replay", $"이전 재현 오더 {replayed}건 제외 (ID 에 ':' 포함)");
            return byId.Values.Where(o => !o.OrigId.Contains(':'))
                .OrderBy(o => o.RegTime).ThenBy(o => o.OrigId, StringComparer.Ordinal).ToList();
        }

        /// <summary>
        /// 재현 실행. 첫 오더를 즉시 보내고, 이후는 (원래 등록 시각 - 첫 시각) ÷ 배속 시점에 보낸다(절대 일정 — 송신 지연이 누적되지 않음).
        /// </summary>
        public static async Task RunAsync(IReadOnlyList<ReplayOrder> orders, string simId, double speed,
            McsEmulClient client, Action<int, int, string> progress, CancellationToken ct)
        {
            if (orders.Count == 0) return;
            DateTime t0 = orders[0].RegTime;
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < orders.Count; i++)
            {
                var o = orders[i];
                double dueMs = (o.RegTime - t0).TotalMilliseconds / speed;
                double waitMs = dueMs - sw.Elapsed.TotalMilliseconds;
                if (waitMs > 0)
                    await Task.Delay(TimeSpan.FromMilliseconds(waitMs), ct);
                ct.ThrowIfCancellationRequested();

                string cmdId = $"{o.OrigId}:{simId}";
                await client.RequestCommand(new MissionInfo
                {
                    commandId = cmdId,
                    source = o.Source,
                    destination = o.Dest,
                    palletId = o.CarrierId,
                    palletType = o.PalletType,
                    priority = o.Priority,
                    vehicleId = "",   // ACS 자동 배차 (원래 기록의 호기는 배차 결과)
                });
                progress(i + 1, orders.Count, cmdId);
            }
        }

        private static ReplayOrder? Parse(JToken r)
        {
            string id = Str(r, "order_id");
            if (id.Length == 0) return null;
            if (!TryTime(r, out DateTime reg)) return null;
            string palletType = Str(r, "pallet_type");
            if (palletType.Length == 0) palletType = Str(r, "carrier_type");
            return new ReplayOrder
            {
                OrigId = id,
                RegTime = reg,
                Source = Str(r, "source"),
                Dest = Str(r, "dest"),
                CarrierId = Str(r, "carrier_id"),
                PalletType = palletType,
                Priority = Str(r, "priority"),
                State = Str(r, "transfer_state"),
            };
        }

        /// <summary>등록 시각: time("yyyy-MM-dd HH:mm:ss:fff", ms 포함) 우선, 없으면 registration_date(초)</summary>
        private static bool TryTime(JToken r, out DateTime t)
        {
            string time = Str(r, "time");
            if (DateTime.TryParseExact(time, "yyyy-MM-dd HH:mm:ss:fff", CultureInfo.InvariantCulture, DateTimeStyles.None, out t))
                return true;
            return DateTime.TryParse(Str(r, "registration_date"), CultureInfo.InvariantCulture, DateTimeStyles.None, out t);
        }

        /// <summary>문자열 값 — 없거나 "None" 이면 빈 문자열 (Connector 테이블 DTO 의 빈 값 표기)</summary>
        private static string Str(JToken r, string key)
        {
            string v = r[key]?.ToString()?.Trim() ?? "";
            return string.Equals(v, "None", StringComparison.Ordinal) ? "" : v;
        }

        public static string Fmt(DateTime t) => t.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    }
}
