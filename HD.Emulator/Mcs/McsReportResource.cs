using Grapevine;
using System;
using System.IO;
using System.Threading.Tasks;

namespace HD.Emulator.Mcs
{
    /// <summary>
    /// P 리포트 수신 라우트 [RestResource] — Connector 송신 클라이언트가 POST 하는 경로를 받는다(McsRestClientModel 의 거울상).
    /// 경로 prefix 는 2026-07-29 MCS 변경안내(v1.1)로 <c>/mcs/</c> 에서 <c>/Services/McsIfReportService.svc/</c> 로 교체됐다.
    /// 여기가 Connector 송신 경로와 어긋나면 실기 이전 단계에서 전량 404 가 되므로 항상 함께 고쳐야 한다.
    /// 본문을 그대로 로그에 표시하고 {resultCode:OK} 로 ack.
    /// Grapevine 이 요청마다 인스턴스화하므로 상태는 EmulHub 로 브릿지.
    /// </summary>
    [RestResource]
    public class McsReportResource
    {
        [RestRoute("Post", "/Services/McsIfReportService.svc/report-command-state")]     // P-01 (구 ReportCommandStateV1/ReportCommandState 통합)
        public Task ReportCommandState(IHttpContext ctx) => Handle(ctx, "P-01 report-command-state");

        [RestRoute("Post", "/Services/McsIfReportService.svc/report-vehicle-state")]     // P-03
        public Task ReportVehicleState(IHttpContext ctx) => Handle(ctx, "P-03 report-vehicle-state");

        [RestRoute("Post", "/Services/McsIfReportService.svc/report-vehicle-location")]  // P-04
        public Task ReportVehicleLocation(IHttpContext ctx) => Handle(ctx, "P-04 report-vehicle-location");

        [RestRoute("Post", "/Services/McsIfReportService.svc/report-alarm")]             // P-05
        public Task ReportAlarm(IHttpContext ctx) => Handle(ctx, "P-05 report-alarm");

        [RestRoute("Post", "/Services/McsIfReportService.svc/report-map-ports")]         // 신규 — ACS Map 변경 시 갱신된 Port 목록 push
        public Task ReportMapPorts(IHttpContext ctx) => Handle(ctx, "report-map-ports");

        /// <summary>
        /// 에뮬 기동 식별자. Connector 는 이 값이 바뀌면 "MCS 재기동"으로 보고 이벤트 재생을 트리거한다.
        /// UI 에서 재발급할 수 있게 해 두었다 — 프로세스를 껐다 켜지 않고도 재기동 시나리오를 만들 수 있다
        /// (프로세스 재시작으로 만들면 단절까지 함께 일어나 변수가 섞인다).
        /// </summary>
        private static string _bootId = NewBootId();

        private static string NewBootId()
            => $"mcs-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N").Substring(0, 6)}";

        /// <summary>송신 payload(update 등)에 실을 에뮬 bootId. health 응답과 같은 값이어야 재기동 판정이 일관된다.</summary>
        public static string EmulBootId => _bootId;

        /// <summary>bootId 재발급 — Connector 쪽에서 MCS 재기동으로 인식된다.</summary>
        public static string RegenerateBootId()
        {
            _bootId = NewBootId();
            return _bootId;
        }

        /// <summary>health 가 응답할 운영 상태. UI 에서 바꿔 Connector 의 status 소비를 검증한다.</summary>
        public static string HealthStatus { get; set; } = "RUNNING";

        /// <summary>
        /// 리포트 응답을 일부러 지연시킨다(ms). Connector 의 송신 타임아웃(10초) 동작 검증용.
        /// health 에는 적용하지 않는다 — health 를 늦추면 단절 판정이 먼저 걸려 목적이 흐려진다.
        /// </summary>
        public static int ReportDelayMs { get; set; }

        // 우리(Connector)→MCS 생존 확인. 고빈도라 로그는 생략한다.
        [RestRoute("Get", "/Services/McsIfReportService.svc/health")]
        public async Task McsHealth(IHttpContext ctx)
        {
            string body = $"{{\"resultCode\":\"OK\",\"alive\":true,\"status\":\"{HealthStatus}\",\"bootId\":\"{_bootId}\",\"serverTime\":\"{DateTimeOffset.Now:yyyy-MM-ddTHH:mm:sszzz}\"}}";
            await ctx.Response.SendResponseAsync(body);
        }

        [RestRoute("Post", "/Services/McsIfReportService.svc/acs-reconnected")]          // 신규 — ACS gRPC 재연결 통보
        public Task AcsReconnected(IHttpContext ctx) => Handle(ctx, "acs-reconnected");

        /// <summary>
        /// 에뮬(MCS 역할)의 Update 승인 응답 모드. false 면 거부(ERROR)로 답해 Connector 의 거부 처리 경로를 검증한다.
        /// UI 체크박스로 토글한다. Grapevine 이 요청마다 인스턴스를 만드므로 static.
        /// </summary>
        public static bool ApproveUpdate { get; set; } = true;

        /// <summary>
        /// 계획 Update 승인 요청 수신 (Connector → MCS). 승인이면 OK, 거부면 ERROR + STATE_CONFLICT 로 응답한다.
        /// Connector 는 OK 를 받은 경우에만 LifecycleStatus 를 MAINTENANCE 로 올린다.
        /// </summary>
        [RestRoute("Post", "/Services/McsIfReportService.svc/update")]
        public async Task McsUpdate(IHttpContext ctx)
        {
            string body;
            using (var reader = new StreamReader(ctx.Request.InputStream))
                body = await reader.ReadToEndAsync();

            bool approve = ApproveUpdate;
            EmulHub.Log("REPORT", $"update 승인요청 → {(approve ? "승인(OK)" : "거부(ERROR)")}", body);

            string rsp = approve
                ? "{\"resultCode\":\"OK\",\"correlationId\":null,\"duplicate\":false,\"data\":null}"
                : "{\"resultCode\":\"ERROR\",\"correlationId\":null,\"errorCode\":\"STATE_CONFLICT\",\"message\":\"MCS 처리 중 작업 있음(에뮬 거부 모드)\"}";
            await ctx.Response.SendResponseAsync(rsp);
        }

        /// <summary>
        /// 설비 인터록 허가 응답 모드. true 면 "Y"(허가), false 면 "N"(대기)로 답한다.
        /// UI 체크박스로 토글해 차량이 정지선에서 서고 가는 것을 실기 없이 재현한다.
        ///
        /// 기본값을 false(N)로 둔 이유 — 에뮬을 켜자마자 통과시켜 버리면 게이트가 걸리는지 자체를 못 본다.
        /// 대기 상태에서 시작해 체크를 켜는 순간 출발하는 것이 검증 흐름에 맞다.
        /// </summary>
        public static bool PermitInstrument { get; set; }

        /// <summary>
        /// 설비 인터록 허가 질의 수신 (Connector → MCS). <b>실제 MCS 가 구현해야 할 채널의 참조 구현이다.</b>
        ///
        /// Connector 는 정지선에 차량이 대기하는 동안 약 1초 간격으로 이 경로를 두드리고,
        /// result 가 "Y" 일 때만 차량을 통과시킨다. 그 외 값·무응답은 전부 대기다.
        /// 요청 name/operand 를 그대로 되돌려주어 MCS 구현자가 대조에 쓸 수 있게 한다.
        /// </summary>
        [RestRoute("Post", "/Services/McsIfReportService.svc/instrument-permission")]
        public async Task InstrumentPermission(IHttpContext ctx)
        {
            string body;
            using (var reader = new StreamReader(ctx.Request.InputStream))
                body = await reader.ReadToEndAsync();

            bool permit = PermitInstrument;
            string result = permit ? "Y" : "N";

            // 폴링이라 로그가 초당 1줄씩 쌓인다. 판정을 제목에 실어 스크롤 중에도 전환 시점이 보이게 한다.
            EmulHub.Log("REPORT", $"instrument-permission → {result}", body);

            var req = ParseNameOperand(body);
            string rsp = $"{{\"result\":\"{result}\",\"name\":\"{req.name}\",\"operand\":\"{req.operand}\"," +
                         $"\"message\":\"{(permit ? "" : "에뮬 대기 모드(N)")}\"}}";
            await ctx.Response.SendResponseAsync(rsp);
        }

        /// <summary>
        /// 설비 진입 통보 수신 (Connector → MCS). <b>실제 MCS 가 구현해야 할 채널의 참조 구현이다.</b>
        ///
        /// 허가를 묻는 질의가 아니라 사실 통보라 판정 없이 OK 로 ack 한다. Connector 는 2xx 여부만 보므로
        /// body 규격은 자유다.
        ///
        /// 로그 제목에 차호기·오더·경로·팔레트·wait_mm 을 요약해 싣는다 — 통보는 반송 1건당 1회라
        /// 목록에서 바로 어느 차의 어떤 반송인지 구분돼야 시나리오 추적이 된다(본문 전체는 body 로 함께 남는다).
        ///
        /// ⚠️ ACS 재전송 때문에 같은 통보가 두 번 이상 보일 수 있다. 에뮬에서 중복 줄이 보이는 것은
        /// 버그가 아니라 정상 동작이다.
        /// </summary>
        [RestRoute("Post", "/Services/McsIfReportService.svc/instrument-set")]
        public async Task InstrumentNotify(IHttpContext ctx)
        {
            string body;
            using (var reader = new StreamReader(ctx.Request.InputStream))
                body = await reader.ReadToEndAsync();

            EmulHub.Log("REPORT", $"instrument-set {SummarizeNotify(body)}", body);

            await ctx.Response.SendResponseAsync("{\"resultCode\":\"OK\"}");
        }

        /// <summary>
        /// 진입 통보 요약 문자열 — 로그 제목용. 에뮬이라 DTO 없이 얕게 파싱한다.
        /// 파싱이 깨져도 제목만 밋밋해질 뿐 ack 는 그대로 나간다(본문은 body 로 남으므로 정보 손실이 없다).
        /// </summary>
        private static string SummarizeNotify(string body)
        {
            try
            {
                var o = Newtonsoft.Json.Linq.JObject.Parse(body ?? "");
                string Get(string key) => (string)o[key] ?? "";

                return $"V{Get("vehicleid")} {Get("commandid")} {Get("src")}→{Get("dest")} " +
                       $"pallet={Get("palletid")}/{Get("pallettype")} wait={Get("wait_mm")}ms";
            }
            catch
            {
                return "(파싱 실패)";
            }
        }

        /// <summary>
        /// 요청 body 에서 name/operand 만 꺼낸다. 에뮬이라 DTO 클래스를 두지 않고 얕게 파싱한다.
        /// 실패해도 빈 문자열로 응답한다 — 에코는 대조용이라 없다고 판정이 달라지지 않는다.
        /// </summary>
        private static (string name, string operand) ParseNameOperand(string body)
        {
            try
            {
                var o = Newtonsoft.Json.Linq.JObject.Parse(body ?? "");
                return ((string)o["name"] ?? "", (string)o["operand"] ?? "");
            }
            catch
            {
                return ("", "");
            }
        }

        private static async Task Handle(IHttpContext ctx, string title)
        {
            string body;
            using (var reader = new StreamReader(ctx.Request.InputStream))
                body = await reader.ReadToEndAsync();

            EmulHub.Log("REPORT", title, body);

            // 응답 지연 시뮬레이션 — Connector 송신 타임아웃 검증용.
            int delay = ReportDelayMs;
            if (delay > 0)
            {
                EmulHub.Log("INFO", title, $"응답 {delay}ms 지연 (타임아웃 검증)");
                await Task.Delay(delay);
            }

            await ctx.Response.SendResponseAsync("{\"resultCode\":\"OK\"}");
        }
    }
}
