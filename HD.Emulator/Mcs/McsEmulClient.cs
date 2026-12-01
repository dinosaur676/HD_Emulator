using LGACS.RestAPI.Core.Model;
using Newtonsoft.Json;
using RestSharp;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace HD.Emulator.Mcs
{
    /// <summary>
    /// R 요청 송신 클라이언트 — Connector 수신 서버(McsIfServer IP:Port)의 /acs/* 로 요청. McsRestServerModel 의 거울상.
    /// MCS 합의(2026-07-24): POST+body(control-state·acs-state·command·command/cancel·config) / GET(active-commands·active-alarms·health).
    /// 공통 헤더(seqNo·idempotencyKey·schemaVersion)를 자동 부착한다.
    /// </summary>
    public class McsEmulClient
    {
        private readonly RestAPIClient _client;
        private readonly string _schemaVersion;
        private long _seqNo = 0;

        public McsEmulClient(string ip, int port, string schemaVersion)
        {
            _client = new RestAPIClient(ip, port, msg => EmulHub.Log("INFO", "client", msg));
            _schemaVersion = schemaVersion;
        }

        /// <summary>통신 순번(body seq, B1). 명령은 MissionInfo.seq 로 부착.</summary>
        private string NextSeq() => Interlocked.Increment(ref _seqNo).ToString();

        // B1 확정: X-Seq-No·X-Idempotency-Key·X-Correlation-Id 폐기 → X-Schema-Version 만. (keyBase 미사용, 시그니처 유지)
        private EmulHeader NextHeader(string keyBase) => new EmulHeader { SchemaVersion = _schemaVersion };

        /// <summary>공통 송신(POST + body) — 로그 + POST + 응답 로그. 실패는 삼켜 로그만.</summary>
        private async Task Send(string resource, object dto, string keyBase)
        {
            try
            {
                EmulHub.Log("SEND", resource, JsonConvert.SerializeObject(dto, Formatting.Indented));
                var rsp = await _client.Request(dto, resource, Method.Post, NextHeader(keyBase).ToDict());
                EmulHub.Log("RECV", $"{resource} 응답", rsp?.Content ?? "(no content)");
            }
            catch (Exception ex)
            {
                EmulHub.Log("INFO", $"{resource} 실패", ex.Message);
            }
        }

        /// <summary>본문 없는 송신(GET/DELETE) — 경로/쿼리 파라미터만. Connector 의 GET/DELETE 수신 라우트에 대응.</summary>
        private async Task SendNoBody(string resource, Method method, string keyBase, (string name, string value)? query = null)
        {
            try
            {
                string shown = resource + (query.HasValue ? $"?{query.Value.name}={query.Value.value}" : "");
                EmulHub.Log("SEND", shown, $"({method})");
                var req = new RestRequest(resource, method);
                if (query.HasValue) req.AddQueryParameter(query.Value.name, query.Value.value);
                foreach (var h in NextHeader(keyBase).ToDict()) req.AddHeader(h.Key, h.Value);
                var rsp = await _client.Client.ExecuteAsync(req);
                EmulHub.Log("RECV", $"{shown} 응답", rsp?.Content ?? "(no content)");
            }
            catch (Exception ex)
            {
                EmulHub.Log("INFO", $"{resource} 실패", ex.Message);
            }
        }

        // 경로: 통합시험 정의서 v1.0 §API명세 ⑥ (Connector 수신 /acs/*) 정합.
        public Task RequestControlState(ControlStateInfo dto) => Send("acs/control-state", dto, $"control-state-{dto.controlState}");
        public Task RequestAcsState(AcsStateInfo dto) => Send("acs/acs-state", dto, $"acs-state-{dto.acsState}");
        // MCS 합의: 조회 endpoint POST 통일 (GET→POST). body 없음.
        public Task RequestActiveCommands() => SendNoBody("acs/active-commands", Method.Post, "active-commands");
        public Task RequestActiveAlarms() => SendNoBody("acs/active-alarms", Method.Post, "active-alarms");
        public Task RequestCommand(MissionInfo dto) { dto.seq = NextSeq(); return Send("acs/command", dto, $"{dto.commandId}-req"); }
        // MCS 합의(2026-07-24): 취소·설정조회를 POST + body 로 확정(가변 경로/쿼리 폐기).
        public Task RequestCancel(CancelInfo dto) => Send("acs/command/cancel", dto, $"{dto.commandId}-cancel");
        public Task RequestGetConfig(GetConfigInfo dto) => Send("acs/config", dto, $"config-{dto.name}");
        // 계획 Update 승인 요청 — 진행 중 이송이 있으면 Connector 가 STATE_CONFLICT 로 거부한다.
        public Task RequestUpdate(UpdateInfo dto) { dto.seq = NextSeq(); return Send("acs/update", dto, $"update-{dto.type}"); }
        // Map Port 목록 조회 (body 없음).
        public Task RequestMapPorts() => SendNoBody("acs/map-ports", Method.Post, "map-ports");
        // 차량 설정 목록 조회 (body 없음). Connector 가 ACS 에 재조회한 뒤 응답한다.
        public Task RequestVehicleConfig() => SendNoBody("acs/vehicle-config", Method.Post, "vehicle-config");
        // 하트비트 조회 — Connector 의 alive/controlState/acsState/status/bootId 를 눈으로 확인한다. health 만 GET 이다.
        public Task RequestHealth() => SendNoBody("acs/health", Method.Get, "health");

        /// <summary>
        /// 주기 health 조회용 — 로그를 남기지 않고 결과만 돌려준다(5초마다 로그가 쌓이지 않게).
        /// 실 MCS 처럼 주기적으로 요청을 보내 Connector 의 inbound 생존 판정(12초)을 유지한다.
        /// </summary>
        public async Task<(bool Ok, string Body)> ProbeHealth()
        {
            try
            {
                var req = new RestRequest("acs/health", Method.Get);
                foreach (var h in NextHeader("health").ToDict()) req.AddHeader(h.Key, h.Value);
                var rsp = await _client.Client.ExecuteAsync(req);
                return (rsp.IsSuccessful, rsp.Content ?? rsp.ErrorMessage ?? $"HTTP {(int)rsp.StatusCode}");
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        }
    }
}
