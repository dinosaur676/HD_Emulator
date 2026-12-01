using System;
using System.IO;
using System.Text;

namespace HD.Emulator.Mcs
{
    /// <summary>
    /// 에뮬레이터 전역 로그 허브. Report [RestResource](Grapevine 가 요청마다 인스턴스화)와 WPF UI 사이의 브릿지 +
    /// 파일 로깅(전체 기록). direction: SEND(R 송신) / RECV(R 응답 수신) / REPORT(P 수신) / INFO.
    /// UI 는 고빈도 리포트(P-03/P-04)로 밀릴 수 있어 필터 가능하지만, 파일에는 항상 전부 남긴다.
    /// </summary>
    public static class EmulHub
    {
        public static event Action<string, string, string>? OnLog;

        private static readonly object _fileLock = new();
        private static string? _logPath;

        /// <summary>로그 파일 경로 (exe 옆 logs\McsEmul_yyyyMMdd.log). 최초 접근 시 생성.</summary>
        public static string LogPath
        {
            get
            {
                if (_logPath == null)
                {
                    string dir = Path.Combine(AppContext.BaseDirectory, "logs");
                    Directory.CreateDirectory(dir);
                    _logPath = Path.Combine(dir, $"McsEmul_{DateTime.Now:yyyyMMdd}.log");
                }
                return _logPath;
            }
        }

        public static void Log(string direction, string title, string body)
        {
            OnLog?.Invoke(direction, title, body);
            WriteFile(direction, title, body);
        }

        private static void WriteFile(string direction, string title, string body)
        {
            try
            {
                string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{direction}] {title}\r\n{body}\r\n\r\n";
                lock (_fileLock)
                    File.AppendAllText(LogPath, line, Encoding.UTF8);
            }
            catch { /* 파일 로깅 실패는 무시 (UI 로깅은 유지) */ }
        }
    }
}
