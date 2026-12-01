using System;
using System.IO;
using System.Text;

namespace HD.Emulator.Plc.Model
{
    /// <summary>
    /// 에뮬레이터 전역 로그 허브(MCS 에뮬 EmulHub 패턴). UI 와 모델 사이 브릿지 + 파일 로깅.
    /// direction: INFO / SERVER / SET(레지스터 설정) / POLL(참고). UI 는 OnLog 로 표시.
    /// </summary>
    public static class DoorEmulHub
    {
        public static event Action<string, string>? OnLog;

        private static readonly object _fileLock = new();
        private static string? _logPath;

        /// <summary>로그 파일 경로 (exe 옆 logs\PlcEmul_yyyyMMdd.log). 최초 접근 시 생성.</summary>
        public static string LogPath
        {
            get
            {
                if (_logPath == null)
                {
                    string dir = Path.Combine(AppContext.BaseDirectory, "logs");
                    Directory.CreateDirectory(dir);
                    _logPath = Path.Combine(dir, $"PlcEmul_{DateTime.Now:yyyyMMdd}.log");
                }
                return _logPath;
            }
        }

        public static void Log(string category, string message)
        {
            OnLog?.Invoke(category, message);
            WriteFile(category, message);
        }

        private static void WriteFile(string category, string message)
        {
            try
            {
                string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{category}] {message}\r\n";
                lock (_fileLock)
                    File.AppendAllText(LogPath, line, Encoding.UTF8);
            }
            catch { /* 파일 로깅 실패는 무시 */ }
        }
    }
}
