using HD.Emulator.Plc.Model;
using HD.Emulator.Plc.ViewModel;
using System;
using System.Windows;
using System.Windows.Controls;

namespace HD.Emulator.Plc
{
    /// <summary>
    /// PLC 탭 — 자동문·Conveyor PLC(McBinary 서버) 에뮬레이터. 문·Conveyor 패널은 서버 하나를 공유하며,
    /// 시작/중지는 상단 버튼 하나로 한다.
    /// </summary>
    public partial class PlcView : UserControl
    {
        private readonly MainViewModel _vm = new();

        public PlcView()
        {
            InitializeComponent();
            DataContext = _vm;
            DoorEmulHub.OnLog += OnLog;
            DoorEmulHub.Log("INFO", $"로그 파일: {DoorEmulHub.LogPath}");
        }

        // ── 통합 창 연동 ──
        public bool ServerRunning => _vm.IsRunning;
        public string StatusText => $"{_vm.ServerStatus.Value} · 접속 {_vm.OnlineCount.Value}";
        public int OnlineCount => _vm.OnlineCount.Value;

        public void ApplySettings(AppSettings.PlcPart s)
        {
            _vm.IpText.Value = s.Ip;
            _vm.PortText.Value = s.Port.ToString();
        }

        public void CollectSettings(AppSettings.PlcPart s)
        {
            s.Ip = (_vm.IpText.Value ?? "").Trim();
            if (int.TryParse(_vm.PortText.Value, out int p)) s.Port = p;
            s.Server = _vm.IsRunning;
        }

        public void StartServer() => _vm.StartServer();

        public void Shutdown()
        {
            _vm.Dispose();
            DoorEmulHub.OnLog -= OnLog;
        }

        private void BtnPlcToggle_Click(object sender, RoutedEventArgs e) => _vm.ToggleServer();

        // ⚠️ DoorEmulator 의 HeartBeat 타이머(ThreadPool)에서도 호출될 수 있어 Dispatcher 로 마샬링.
        private void OnLog(string category, string message)
        {
            string line = $"[{DateTime.Now:HH:mm:ss.fff}] [{category}] {message}\r\n";
            Dispatcher.BeginInvoke(() =>
            {
                TxtLog.AppendText(line);
                TxtLog.ScrollToEnd();
            });
        }

        private void BtnClearLog_Click(object sender, RoutedEventArgs e) => TxtLog.Clear();
    }
}
