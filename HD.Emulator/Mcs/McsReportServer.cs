using LGACS.RestAPI.Core.Model;

namespace HD.Emulator.Mcs
{
    /// <summary>
    /// P-01~P-07 리포트 수신 전용 서버 — 우리가 리포트를 POST 하는 주소(McsIfClient IP:Port)에서 McsReportResource 를 호스팅.
    /// routeFilter 로 McsReportResource 라우트만 유지(다른 [RestResource] 유입 방지).
    /// </summary>
    public class McsReportServer
    {
        private RestAPIServer? _server;

        public bool Running => _server != null;

        public void Start(string ip, int port)
        {
            if (_server != null) return;
            _server = new RestAPIServer(ip, port,
                msg => EmulHub.Log("INFO", "server", msg),
                routeFilter: r => r?.Name != null && r.Name.Contains(nameof(McsReportResource)));
        }

        /// <summary>
        /// 수신 서버를 내린다 — MCS 단절 시뮬레이션용.
        /// 종전에는 정지 수단이 없어 단절을 만들려면 에뮬 프로세스를 재시작해야 했고,
        /// 그러면 bootId 까지 바뀌어 "단절"과 "MCS 재기동"이 한 번에 일어나 변수가 섞였다.
        /// </summary>
        public void Stop()
        {
            if (_server == null) return;
            try { _server.RestServer.Stop(); }
            catch (System.Exception ex) { EmulHub.Log("INFO", "server", $"정지 중 예외(무시): {ex.Message}"); }
            try { _server.RestServer.Dispose(); } catch { /* 이미 정리됨 */ }
            _server = null;
        }
    }
}
