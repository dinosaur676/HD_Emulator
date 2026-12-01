using System;
using System.ComponentModel;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace HD.Emulator
{
    /// <summary>
    /// HD.ULSAN 통합 에뮬레이터 — MCS · PLC(자동문·Conveyor) · Interlock 을 탭 하나의 창에서 관리한다.
    /// 설정(IP·포트·서버 켜짐)은 창을 닫을 때 저장하고, 다음 실행 때 그대로 복원·자동 시작한다.
    /// </summary>
    public partial class MainWindow : Window
    {
        private readonly AppSettings _settings = AppSettings.Load();
        private readonly DispatcherTimer _status;
        private bool _closing;

        public MainWindow()
        {
            InitializeComponent();
            McsTab.ApplySettings(_settings.Mcs);
            PlcTab.ApplySettings(_settings.Plc);
            IlTab.ApplySettings(_settings.Interlock);
            ChkAutoStart.IsChecked = _settings.AutoStart;

            _status = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _status.Tick += (_, _) => UpdateStatus();
            _status.Start();

            Loaded += async (_, _) =>
            {
                if (_settings.AutoStart) await StartAsync(_settings.Mcs.ReportServer, _settings.Plc.Server, _settings.Interlock.Server);
                UpdateStatus();
            };
            Closing += OnClosing;
        }

        private async Task StartAsync(bool mcs, bool plc, bool interlock)
        {
            if (mcs) McsTab.StartReportServer();
            if (plc) PlcTab.StartServer();
            if (interlock) await IlTab.StartServerAsync();
        }

        private async void BtnStartAll_Click(object sender, RoutedEventArgs e)
        {
            await StartAsync(true, true, true);
            UpdateStatus();
        }

        private void UpdateStatus()
        {
            Set(TxtMcsState, McsTab.ReportServerRunning,
                $"리포트 서버 {(McsTab.ReportServerRunning ? "수신 중" : "정지")} · 대상 {McsTab.TargetText} · health {ShortHealth(McsTab.HealthSummary)}");
            Set(TxtPlcState, PlcTab.ServerRunning && PlcTab.OnlineCount > 0, PlcTab.StatusText);
            Set(TxtIlState, IlTab.ServerRunning, IlTab.StatusText);
        }

        private static string ShortHealth(string s)
        {
            if (string.IsNullOrEmpty(s) || s == "-") return "-";
            if (s.Contains(" OK ")) return "OK";
            if (s.StartsWith("꺼짐")) return "꺼짐";
            return "실패";
        }

        private static void Set(System.Windows.Controls.TextBlock tb, bool ok, string text)
        {
            tb.Text = text;
            tb.Foreground = ok ? new SolidColorBrush(Color.FromRgb(0xA5, 0xD6, 0xA7)) : new SolidColorBrush(Color.FromRgb(0xFF, 0xAB, 0x91));
        }

        /// <summary>닫을 때 설정 저장 → 서버 정리(Interlock 은 비동기 종료라 한 번 미뤘다가 닫는다)</summary>
        private async void OnClosing(object? sender, CancelEventArgs e)
        {
            if (_closing) return;
            e.Cancel = true;
            _closing = true;
            _status.Stop();

            McsTab.CollectSettings(_settings.Mcs);
            PlcTab.CollectSettings(_settings.Plc);
            IlTab.CollectSettings(_settings.Interlock);
            _settings.AutoStart = ChkAutoStart.IsChecked == true;
            _settings.Save();

            McsTab.Shutdown();
            PlcTab.Shutdown();
            await IlTab.ShutdownAsync();
            Close();
        }
    }
}
