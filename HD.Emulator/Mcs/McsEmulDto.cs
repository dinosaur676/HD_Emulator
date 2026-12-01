using System.Collections.Generic;

namespace HD.Emulator.Mcs
{
    /// <summary>
    /// 우리 Server 의 McsInterfaceDto 와 대응하는 송신용 DTO 미러. 에뮬레이터는 테스트 툴이라 Server 를 참조하지 않고
    /// JSON 계약(필드명·형)만 맞춘 독립 DTO 를 둔다. (필드명이 곧 와이어 계약이므로 변경 시 Server 와 동기 필요)
    /// </summary>
    public class EmulHeader
    {
        public string? CorrelationId { get; set; }
        public string? IdempotencyKey { get; set; }
        public string? SeqNo { get; set; }
        public string? SchemaVersion { get; set; }
        public string? Authorization { get; set; }

        /// <summary>송신 시 RestAPIClient.Request 의 headers 인자로 사용. Server ReadHeader 와 키 일치.</summary>
        public Dictionary<string, string> ToDict()
        {
            var d = new Dictionary<string, string>();
            if (!string.IsNullOrEmpty(CorrelationId)) d["X-Correlation-Id"] = CorrelationId;
            if (!string.IsNullOrEmpty(IdempotencyKey)) d["X-Idempotency-Key"] = IdempotencyKey;
            if (!string.IsNullOrEmpty(SeqNo)) d["X-Seq-No"] = SeqNo;
            if (!string.IsNullOrEmpty(SchemaVersion)) d["X-Schema-Version"] = SchemaVersion;
            if (!string.IsNullOrEmpty(Authorization)) d["Authorization"] = Authorization;
            return d;
        }
    }

    // ── R 요청 페이로드 (MCS → 우리) ──

    /// <summary>R-01 RequestControlState.</summary>
    public class ControlStateInfo { public string controlState { get; set; } = ""; }

    /// <summary>R-02 RequestAcsState.</summary>
    public class AcsStateInfo { public string acsState { get; set; } = ""; }

    /// <summary>R-05 RequestCommand (Mission A/B/C 공통).</summary>
    public class MissionInfo
    {
        public string commandId { get; set; } = "";
        public string commandType { get; set; } = "transfer";
        public string source { get; set; } = "";
        public string destination { get; set; } = "";
        public string palletId { get; set; } = "";
        public string palletType { get; set; } = "";  // 실 MCS 가 쓰는 이름(2026-07-31 실 payload 확인). rackType 보다 우선순위 낮음
        public string priority { get; set; } = "";   // MCS 통신 = string
        public string vehicleId { get; set; } = "";
        public string createdTime { get; set; } = "";
        public string rackId { get; set; } = "";      // → ACS palletId (B3). 실 MCS 는 미사용, 별칭으로만 유지
        public string rackType { get; set; } = "";    // → ACS palletType (B3). 실 MCS 는 미사용, 별칭으로만 유지
        public string seq { get; set; } = "";         // 통신 순번(body, B1)
    }

    /// <summary>R-06 RequestCancel.</summary>
    public class CancelInfo
    {
        public string commandId { get; set; } = "";
        public string reason { get; set; } = "";
    }

    /// <summary>R-07 RequestGetConfig.</summary>
    public class GetConfigInfo { public string name { get; set; } = ""; }

    /// <summary>
    /// 계획 Update 승인 요청 (POST /acs/update). MCS 가 정지·패치 전에 Connector 승인을 받는다.
    /// Connector 는 진행 중 이송이 있으면 ERROR + STATE_CONFLICT "이송 중 (N건)" 으로 거부한다.
    /// </summary>
    public class UpdateInfo
    {
        public string reason { get; set; } = "";
        public string type { get; set; } = "PATCH";
        public string bootId { get; set; } = "";
        public string seq { get; set; } = "";
    }
}
