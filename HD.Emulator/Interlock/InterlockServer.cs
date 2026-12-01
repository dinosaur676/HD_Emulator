using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace HD.Emulator.Interlock
{
    /// <summary>구역 점유 상태 1건 (응답 JSON 과 같은 모양)</summary>
    public sealed class ZoneStatus
    {
        public string zone_id { get; set; } = "";
        public string req_id { get; set; } = "";
        public string acs_name { get; set; } = "";
        public string vehicle_id { get; set; } = "";
        public bool available { get; set; } = true;
    }

    /// <summary>요청 기록 1건 (/__requests 응답과 화면 로그용)</summary>
    public sealed class InterlockRequestRecord
    {
        public string receivedAt { get; set; } = "";
        public string method { get; set; } = "";
        public string path { get; set; } = "";
        public JsonNode? body { get; set; }
        public double? processingMs { get; set; }
    }

    /// <summary>
    /// Interlock(구역 주행 허가) 서버 — D:\MCS Developer\server\interlock-middleware.js 를 C# 로 옮긴 것.
    /// SmartACS TrafficControlNodeHandlerConfig 의 Interlocks/Endpoint(frameACS) 가 1초마다 호출한다.
    ///   POST /LGAMR/ReqDrivingAllow          진입 요청·진입·반납 보고 (단건 또는 배열) → 구역 상태 응답
    ///   GET  /LGAMR/GetAllDrivingAllow       전 구역 상태 (knownZones + 점유 중인 구역)
    ///   GET  /LGAMR/GetDrivingAllow/{zone}   한 구역 상태
    ///   GET  /health · GET /__requests        점검용
    /// 규칙(원본과 동일): req_flag 또는 enter_flag 가 켜진 보고 → 비었거나 같은 차량이면 점유(available = !enter_flag), 다른 차량이 점유 중이면 거부.
    /// 둘 다 꺼진 보고 → 점유 차량이면 반납. 리슨은 IPv6Any(DualMode) — IPv4·IPv6 모두 받는다(원본 '::').
    /// </summary>
    public sealed class InterlockServer
    {
        private const int MaxBodyBytes = 1_000_000;
        private const int MaxRecords = 500;

        private readonly object _lock = new();
        private readonly Dictionary<string, ZoneStatus> _owners = new(StringComparer.Ordinal);
        private readonly LinkedList<InterlockRequestRecord> _records = new();
        private WebApplication? _app;

        private readonly List<string> _knownZones = new();

        /// <summary>GetAllDrivingAllow 에 항상 싣는 구역 교체 (원본 knownZones)</summary>
        public void SetKnownZones(IEnumerable<string> zones)
        {
            lock (_lock)
            {
                _knownZones.Clear();
                _knownZones.AddRange(zones);
            }
        }
        public int Port { get; private set; }
        public bool Running => _app != null;
        public long RequestCount;

        /// <summary>화면 로그 (방향, 제목, 본문). 1초 폴링(GetAll)은 올리지 않고 상태가 바뀌는 보고만 올린다.</summary>
        public event Action<string, string>? OnLog;

        /// <summary>점유 상태가 바뀌었을 때 (화면 표 갱신)</summary>
        public event Action? OnZonesChanged;

        public async Task StartAsync(int port)
        {
            if (_app != null) return;
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(k =>
            {
                // IPv6Any 는 Kestrel 이 DualMode 로 열어 IPv4(127.0.0.1) 도 받는다.
                // IPv4 만 열면 SmartACS(.NET)가 localhost → ::1 을 먼저 시도해 연결마다 지연되고 타임아웃(800ms)이 난다(원본 주석).
                k.Listen(IPAddress.IPv6Any, port);
                // SmartACS 는 1초마다 폴링하며 연결을 재사용한다 — 유휴 종료로 인한 재연결을 줄인다(원본 65초).
                k.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(65);
                k.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(66);
                k.Limits.MaxRequestBodySize = MaxBodyBytes;
            });
            var app = builder.Build();
            app.Run(Handle);
            await app.StartAsync();
            _app = app;
            Port = port;
            Log("SERVER", $"Interlock 서버 시작 - http://[::]:{port} (IPv4·IPv6)");
        }

        public async Task StopAsync()
        {
            var app = _app;
            if (app == null) return;
            _app = null;
            try
            {
                using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(2));
                await app.StopAsync(cts.Token);
                await app.DisposeAsync();
            }
            catch (Exception ex) { Log("ERROR", $"서버 중지 예외: {ex.Message}"); }
            Log("SERVER", "Interlock 서버 중지");
        }

        // ── 화면 조작 ──
        public List<ZoneStatus> Snapshot()
        {
            lock (_lock) return AllZoneStatusesLocked();
        }

        /// <summary>수동 해제 — 점유 차량을 지워 구역을 비운다(차량이 반납 보고 없이 사라졌을 때)</summary>
        public bool Release(string zoneId)
        {
            ZoneStatus? removed;
            lock (_lock)
            {
                if (!_owners.Remove(zoneId, out removed)) return false;
            }
            Log("MANUAL", $"수동 해제 - zone={zoneId}, vehicle={removed.vehicle_id}");
            OnZonesChanged?.Invoke();
            return true;
        }

        public List<InterlockRequestRecord> Records()
        {
            lock (_lock) return _records.ToList();
        }

        // ── HTTP 처리 ──
        private async Task Handle(HttpContext ctx)
        {
            var sw = Stopwatch.StartNew();
            System.Threading.Interlocked.Increment(ref RequestCount);
            var req = ctx.Request;
            string path = req.Path.Value ?? "/";
            InterlockRequestRecord? rec = null;
            try
            {
                if (HttpMethods.IsOptions(req.Method))
                {
                    await SendJson(ctx, 204, new JsonObject(), sw, null);
                    return;
                }
                if (HttpMethods.IsGet(req.Method) && path == "/health")
                {
                    await SendJson(ctx, 200, new JsonObject { ["status"] = "ok", ["port"] = Port }, sw, null);
                    return;
                }
                if (HttpMethods.IsGet(req.Method) && path == "/__requests")
                {
                    var list = new JsonArray(Records().Select(r => JsonSerializer.SerializeToNode(r)).ToArray());
                    await SendJson(ctx, 200, new JsonObject { ["requests"] = list }, sw, null);
                    return;
                }
                if (HttpMethods.IsPost(req.Method) && path == "/LGAMR/ReqDrivingAllow")
                {
                    JsonNode? payload = await ReadJson(req);
                    JsonNode reply;
                    List<string> changes;
                    lock (_lock)
                    {
                        var results = ApplyDrivingAllowReport(payload, out changes);
                        reply = ReportReply(payload, results);
                    }
                    rec = Record(req.Method, path, payload?.DeepClone());
                    Log("REPORT", $"ReqDrivingAllow {Summarize(payload)}{(changes.Count > 0 ? " → " + string.Join(", ", changes) : "")}");
                    if (changes.Count > 0) OnZonesChanged?.Invoke();
                    await SendJson(ctx, 200, reply, sw, rec);
                    return;
                }
                if (HttpMethods.IsGet(req.Method) && path == "/LGAMR/GetAllDrivingAllow")
                {
                    rec = Record(req.Method, path, null);
                    JsonNode all;
                    lock (_lock) all = JsonSerializer.SerializeToNode(AllZoneStatusesLocked())!;
                    await SendJson(ctx, 200, all, sw, rec);
                    return;
                }
                const string zonePrefix = "/LGAMR/GetDrivingAllow/";
                if (HttpMethods.IsGet(req.Method) && path.StartsWith(zonePrefix, StringComparison.Ordinal)
                    && path.Length > zonePrefix.Length && path.IndexOf('/', zonePrefix.Length) < 0)
                {
                    string zoneId = Uri.UnescapeDataString(path[zonePrefix.Length..]);
                    rec = Record(req.Method, path, null);
                    JsonNode one;
                    lock (_lock) one = JsonSerializer.SerializeToNode(CurrentZoneStatusLocked(zoneId))!;
                    await SendJson(ctx, 200, one, sw, rec);
                    return;
                }
                await SendJson(ctx, 404, new JsonObject { ["error"] = "Not found." }, sw, null);
            }
            catch (InterlockHttpException ex)
            {
                await SendJson(ctx, ex.Status, new JsonObject { ["error"] = ex.Message }, sw, rec);
            }
            catch (Exception ex)
            {
                Log("ERROR", $"{req.Method} {path} - {ex.Message}");
                await SendJson(ctx, 500, new JsonObject { ["error"] = ex.Message }, sw, rec);
            }
        }

        private static async Task SendJson(HttpContext ctx, int status, JsonNode payload, Stopwatch sw, InterlockRequestRecord? rec)
        {
            string body = payload.ToJsonString();
            double ms = Math.Round(sw.Elapsed.TotalMilliseconds, 3);
            if (rec != null) rec.processingMs = ms;
            var res = ctx.Response;
            res.StatusCode = status;
            res.ContentType = "application/json; charset=utf-8";
            res.Headers.CacheControl = "no-store";
            res.Headers["X-Interlock-Processing-Ms"] = ms.ToString(System.Globalization.CultureInfo.InvariantCulture);
            res.Headers["Access-Control-Allow-Origin"] = "*";
            res.Headers["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS";
            res.Headers["Access-Control-Allow-Headers"] = "Content-Type";
            byte[] bytes = Encoding.UTF8.GetBytes(body);
            res.ContentLength = bytes.Length;
            await res.Body.WriteAsync(bytes);
        }

        private static async Task<JsonNode?> ReadJson(HttpRequest req)
        {
            using var reader = new StreamReader(req.Body, Encoding.UTF8);
            string text;
            try { text = await reader.ReadToEndAsync(); }
            catch (Microsoft.AspNetCore.Http.BadHttpRequestException) { throw new InterlockHttpException(413, "JSON body exceeds 1 MB."); }
            if (Encoding.UTF8.GetByteCount(text) > MaxBodyBytes) throw new InterlockHttpException(413, "JSON body exceeds 1 MB.");
            if (string.IsNullOrWhiteSpace(text)) return new JsonObject();
            try { return JsonNode.Parse(text); }
            catch (JsonException) { throw new InterlockHttpException(400, "Request body must be valid JSON."); }
        }

        private InterlockRequestRecord Record(string method, string path, JsonNode? body)
        {
            var item = new InterlockRequestRecord
            {
                receivedAt = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
                method = method,
                path = path,
                body = body,
            };
            lock (_lock)
            {
                _records.AddLast(item);
                if (_records.Count > MaxRecords) _records.RemoveFirst();
            }
            return item;
        }

        // ── 원본 로직 ──
        private static JsonNode? ReadField(JsonNode? value, string snake, string pascal)
            => value is JsonObject o ? (o[snake] ?? o[pascal]) : null;

        private static bool HasField(JsonNode? value, string snake, string pascal)
            => value is JsonObject o && (o.ContainsKey(snake) || o.ContainsKey(pascal));

        private static string FieldText(JsonNode? value, string snake, string pascal)
        {
            var n = ReadField(value, snake, pascal);
            if (n == null) return "";
            return (n is JsonValue v && v.TryGetValue<string>(out var s) ? s : n.ToJsonString()).Trim();
        }

        /// <summary>true / 1 / "true" / "1" 만 켜짐 (원본 asFlag)</summary>
        private static bool AsFlag(JsonNode? n)
        {
            if (n is not JsonValue v) return false;
            if (v.TryGetValue<bool>(out var b)) return b;
            if (v.TryGetValue<string>(out var s)) return s == "true" || s == "1";
            if (v.TryGetValue<double>(out var d)) return d == 1;
            return false;
        }

        private ZoneStatus CurrentZoneStatusLocked(string zoneId)
        {
            if (_owners.TryGetValue(zoneId, out var owner))
                return new ZoneStatus { zone_id = owner.zone_id, req_id = owner.req_id, acs_name = owner.acs_name, vehicle_id = owner.vehicle_id, available = owner.available };
            return new ZoneStatus { zone_id = zoneId, available = true };
        }

        private List<ZoneStatus> AllZoneStatusesLocked()
        {
            var ids = new List<string>(_knownZones);
            foreach (var k in _owners.Keys) if (!ids.Contains(k)) ids.Add(k);
            return ids.Select(CurrentZoneStatusLocked).ToList();
        }

        private sealed class ReportResult
        {
            public string ZoneId = "";
            public bool Accepted;
        }

        private List<ReportResult> ApplyDrivingAllowReport(JsonNode? payload, out List<string> changes)
        {
            changes = new List<string>();
            var reports = payload is JsonArray arr ? arr.ToList() : new List<JsonNode?> { payload };
            var results = new List<ReportResult>();
            foreach (var report in reports)
            {
                string zoneId = FieldText(report, "zone_id", "ZoneId");
                string vehicleId = FieldText(report, "vehicle_id", "VehicleId");
                string reqId = FieldText(report, "req_id", "ReqId");
                string acsName = FieldText(report, "acs_name", "AcsName");
                if (zoneId.Length == 0 || vehicleId.Length == 0
                    || !HasField(report, "req_flag", "ReqFlag") || !HasField(report, "enter_flag", "EnterFlag"))
                {
                    results.Add(new ReportResult { ZoneId = zoneId, Accepted = false });
                    continue;
                }

                bool reqFlag = AsFlag(ReadField(report, "req_flag", "ReqFlag"));
                bool enterFlag = AsFlag(ReadField(report, "enter_flag", "EnterFlag"));
                _owners.TryGetValue(zoneId, out var owner);
                if (reqFlag || enterFlag)
                {
                    if (owner == null || owner.vehicle_id == vehicleId)
                    {
                        bool wasAvailable = owner?.available ?? true;
                        _owners[zoneId] = new ZoneStatus
                        {
                            zone_id = zoneId,
                            req_id = reqId.Length > 0 ? reqId : owner?.req_id ?? "",
                            acs_name = acsName.Length > 0 ? acsName : owner?.acs_name ?? "",
                            vehicle_id = vehicleId,
                            available = !enterFlag,
                        };
                        if (owner == null) changes.Add($"{zoneId} 점유({vehicleId})");
                        else if (wasAvailable && enterFlag) changes.Add($"{zoneId} 진입({vehicleId})");
                        results.Add(new ReportResult { ZoneId = zoneId, Accepted = true });
                    }
                    else
                    {
                        changes.Add($"{zoneId} 거부({vehicleId}, 점유 {owner.vehicle_id})");
                        results.Add(new ReportResult { ZoneId = zoneId, Accepted = false });
                    }
                }
                else if (owner != null && owner.vehicle_id == vehicleId)
                {
                    _owners.Remove(zoneId);
                    changes.Add($"{zoneId} 반납({vehicleId})");
                    results.Add(new ReportResult { ZoneId = zoneId, Accepted = true });
                }
                else
                {
                    results.Add(new ReportResult { ZoneId = zoneId, Accepted = true });
                }
            }
            return results;
        }

        private JsonNode ReportReply(JsonNode? payload, List<ReportResult> results)
        {
            var reports = payload is JsonArray arr ? arr.ToList() : new List<JsonNode?> { payload };
            var replies = new List<JsonNode>();
            for (int i = 0; i < results.Count; i++)
            {
                var result = results[i];
                var report = i < reports.Count ? reports[i] : null;
                if (result.Accepted && result.ZoneId.Length > 0)
                {
                    replies.Add(JsonSerializer.SerializeToNode(CurrentZoneStatusLocked(result.ZoneId))!);
                    continue;
                }
                replies.Add(JsonSerializer.SerializeToNode(new ZoneStatus
                {
                    zone_id = result.ZoneId.Length > 0 ? result.ZoneId : FieldText(report, "zone_id", "ZoneId"),
                    req_id = FieldText(report, "req_id", "ReqId"),
                    acs_name = FieldText(report, "acs_name", "AcsName"),
                    vehicle_id = FieldText(report, "vehicle_id", "VehicleId"),
                    available = false,
                })!);
            }
            if (payload is JsonArray) return new JsonArray(replies.ToArray());
            return replies.Count > 0 ? replies[0] : new JsonObject { ["available"] = false };
        }

        private static string Summarize(JsonNode? payload)
        {
            var reports = payload is JsonArray arr ? arr.ToList() : new List<JsonNode?> { payload };
            return string.Join(" | ", reports.Select(r =>
                $"{FieldText(r, "zone_id", "ZoneId")} v={FieldText(r, "vehicle_id", "VehicleId")} req={(AsFlag(ReadField(r, "req_flag", "ReqFlag")) ? 1 : 0)} enter={(AsFlag(ReadField(r, "enter_flag", "EnterFlag")) ? 1 : 0)}"));
        }

        private void Log(string category, string message) => OnLog?.Invoke(category, message);

        private sealed class InterlockHttpException : Exception
        {
            public int Status { get; }
            public InterlockHttpException(int status, string message) : base(message) => Status = status;
        }
    }
}
