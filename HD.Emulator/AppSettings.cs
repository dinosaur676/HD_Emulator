using System;
using System.IO;
using System.Text.Json;

namespace HD.Emulator
{
    /// <summary>
    /// 통합 에뮬레이터 설정 — exe 옆 HdEmulator.settings.json 에 저장(창을 닫을 때), 시작 시 읽는다.
    /// 다시 띄울 때마다 IP·포트를 맞추고 서버를 켜야 하던 번거로움을 없앤다.
    /// </summary>
    public sealed class AppSettings
    {
        public McsPart Mcs { get; set; } = new();
        public PlcPart Plc { get; set; } = new();
        public InterlockPart Interlock { get; set; } = new();

        /// <summary>마지막에 켜져 있던 서버를 다음 실행 때 자동으로 켠다</summary>
        public bool AutoStart { get; set; } = true;

        public sealed class McsPart
        {
            public string TargetIp { get; set; } = "localhost";
            public int TargetPort { get; set; } = 9000;
            public string ListenIp { get; set; } = "localhost";
            public int ListenPort { get; set; } = 8080;
            public bool ReportServer { get; set; } = true;
            public bool HealthPoll { get; set; } = true;
            public int HealthPollSec { get; set; } = 5;
            public string ReplayRest { get; set; } = "http://localhost:10000";
        }

        public sealed class PlcPart
        {
            /// <summary>IPv4 주소면 IPv4 전체, localhost·IPv6 주소면 IPv6 전체로 리슨(HSL 서버 한계)</summary>
            public string Ip { get; set; } = "127.0.0.1";
            public int Port { get; set; } = 3001;
            public bool Server { get; set; } = true;
        }

        public sealed class InterlockPart
        {
            public int Port { get; set; } = 8580;
            /// <summary>GetAllDrivingAllow 에 항상 싣는 구역 (MCS Developer interlock-middleware.js 의 knownZones)</summary>
            public string KnownZones { get; set; } = "upper_line_1_1,upper_line_1_2";
            public bool Server { get; set; } = true;
        }

        private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

        public static string FilePath => Path.Combine(AppContext.BaseDirectory, "HdEmulator.settings.json");

        public static AppSettings Load()
        {
            try
            {
                if (File.Exists(FilePath))
                    return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
            }
            catch
            {
                // 깨진 파일이면 기본값
            }
            return new AppSettings();
        }

        public void Save()
        {
            try { File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json)); }
            catch { /* 저장 실패는 무시 (다음 실행 때 기본값) */ }
        }
    }
}
