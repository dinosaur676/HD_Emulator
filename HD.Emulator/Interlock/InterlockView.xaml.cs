using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace HD.Emulator.Interlock
{
    /// <summary>Interlock 탭 — 구역 주행 허가 서버 + 구역 상태 표 + 로그</summary>
    public partial class InterlockView : UserControl
    {
        private readonly InterlockServer _server = new();
        private readonly DispatcherTimer _refresh;
        private static readonly string LogPath = Path.Combine(AppContext.BaseDirectory, "logs", $"Interlock_{DateTime.Now:yyyyMMdd}.log");

        public InterlockView()
        {
            InitializeComponent();
            _server.OnLog += OnLog;
            _server.OnZonesChanged += () => Dispatcher.BeginInvoke(RefreshZones);
            _refresh = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _refresh.Tick += (_, _) =>
            {
                TxtCount.Text = _server.RequestCount.ToString();
                RefreshZones();
            };
            _refresh.Start();
            OnLog("INFO", $"로그 파일: {LogPath}");
        }

        // ── 통합 창 연동 ──
        public bool ServerRunning => _server.Running;
        public string StatusText => _server.Running ? $"리슨 :{_server.Port} · 요청 {_server.RequestCount}" : "정지";

        public void ApplySettings(AppSettings.InterlockPart s)
        {
            TxtPort.Text = s.Port.ToString();
            TxtKnownZones.Text = s.KnownZones;
            ApplyKnownZones();
        }

        public void CollectSettings(AppSettings.InterlockPart s)
        {
            if (int.TryParse(TxtPort.Text.Trim(), out int p)) s.Port = p;
            s.KnownZones = TxtKnownZones.Text.Trim();
            s.Server = _server.Running;
        }

        public async Task StartServerAsync()
        {
            if (_server.Running) return;
            if (!int.TryParse(TxtPort.Text.Trim(), out int port) || port < 1 || port > 65535)
            {
                MessageBox.Show("Interlock 포트가 올바르지 않습니다.");
                return;
            }
            ApplyKnownZones();
            try
            {
                await _server.StartAsync(port);
            }
            catch (Exception ex)
            {
                OnLog("ERROR", $"서버 시작 실패 (:{port}) - {ex.Message}");
                MessageBox.Show($"Interlock 서버 시작 실패 (:{port})\n{ex.Message}\n\n같은 포트를 쓰는 프로그램(D:\\MCS Developer interlock 서버 등)이 켜져 있는지 확인하십시오.");
            }
            UpdateUi();
        }

        public async Task ShutdownAsync()
        {
            _refresh.Stop();
            await _server.StopAsync();
        }

        private async void BtnToggle_Click(object sender, RoutedEventArgs e)
        {
            BtnToggle.IsEnabled = false;
            try
            {
                if (_server.Running) await _server.StopAsync();
                else await StartServerAsync();
            }
            finally
            {
                BtnToggle.IsEnabled = true;
                UpdateUi();
            }
        }

        private void UpdateUi()
        {
            bool on = _server.Running;
            BtnToggle.Content = on ? "서버 중지" : "서버 시작";
            TxtPort.IsEnabled = !on;
            TxtStatus.Text = on ? $"리슨 [::]:{_server.Port} (IPv4·IPv6)" : "정지";
            TxtStatus.Foreground = on ? System.Windows.Media.Brushes.Green : System.Windows.Media.Brushes.Firebrick;
            RefreshZones();
        }

        private void TxtKnownZones_LostFocus(object sender, RoutedEventArgs e)
        {
            ApplyKnownZones();
            RefreshZones();
        }

        private void ApplyKnownZones()
        {
            var zones = TxtKnownZones.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().ToList();
            _server.SetKnownZones(zones);
        }

        private void RefreshZones()
        {
            var selected = (GridZones.SelectedItem as ZoneStatus)?.zone_id;
            var list = _server.Snapshot();
            GridZones.ItemsSource = list;
            if (selected != null) GridZones.SelectedItem = list.FirstOrDefault(z => z.zone_id == selected);
        }

        private void BtnRelease_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.Tag is string zone)
            {
                if (!_server.Release(zone))
                    OnLog("MANUAL", $"{zone} - 점유 차량 없음");
                RefreshZones();
            }
        }

        private void OnLog(string category, string message)
        {
            string line = $"[{DateTime.Now:HH:mm:ss.fff}] [{category}] {message}\r\n";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
                lock (LogPath) File.AppendAllText(LogPath, line, Encoding.UTF8);
            }
            catch { /* 파일 기록 실패는 화면만 */ }
            Dispatcher.BeginInvoke(() =>
            {
                TxtLog.AppendText(line);
                TxtLog.ScrollToEnd();
            });
        }

        private void BtnClearLog_Click(object sender, RoutedEventArgs e) => TxtLog.Clear();
    }
}
