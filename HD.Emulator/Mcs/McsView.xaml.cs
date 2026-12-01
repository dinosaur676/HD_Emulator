using HD.Emulator.Mcs;
using System;
using System.Windows;
using System.Windows.Controls;

namespace HD.Emulator.Mcs
{
    public partial class McsView : UserControl
    {
        private readonly McsReportServer _reportServer = new();
        private McsEmulClient? _client;
        private string _clientTarget = "";

        // 고빈도 텔레메트리 숨김 여부 — Grapevine 백그라운드 스레드에서 안전히 읽도록 컨트롤 대신 필드로 캡처.
        private volatile bool _hideTelemetry = true;

        public McsView()
        {
            InitializeComponent();
            EmulHub.OnLog += OnLog;
            // 해제는 Shutdown() (통합 창이 닫힐 때 호출)
            TxtBootId.Text = McsReportResource.EmulBootId;
            EmulHub.Log("INFO", "log", $"로그 파일: {EmulHub.LogPath}");

            // 오더 재현 기본값: 오늘 0시 ~ 지금, 시뮬레이션 ID = SIM + 시각
            TxtReplayFrom.Text = OrderReplay.Fmt(DateTime.Today);
            TxtReplayTo.Text = OrderReplay.Fmt(DateTime.Now);
            TxtReplaySimId.Text = $"SIM{DateTime.Now:MMddHHmm}";

            // 주기 health 조회 (기본 켜짐)
            _healthTimer = new System.Windows.Threading.DispatcherTimer();
            _healthTimer.Tick += async (_, _) => await HealthPollTick();
            // 주기 조회 시작은 ApplySettings 에서 (저장된 대상 주소를 먼저 반영한 뒤)
        }

        // ── 통합 창 연동 ──
        public bool ReportServerRunning => _reportServer.Running;
        public string HealthSummary => TxtHealthPollStatus.Text;
        public string TargetText => _clientTarget.Length > 0 ? _clientTarget : $"{TxtTargetIp.Text.Trim()}:{TxtTargetPort.Text.Trim()}";

        /// <summary>저장된 설정 반영 + 주기 health 시작</summary>
        public void ApplySettings(AppSettings.McsPart s)
        {
            TxtTargetIp.Text = s.TargetIp;
            TxtTargetPort.Text = s.TargetPort.ToString();
            TxtListenIp.Text = s.ListenIp;
            TxtListenPort.Text = s.ListenPort.ToString();
            TxtHealthPollSec.Text = s.HealthPollSec.ToString();
            TxtReplayRest.Text = s.ReplayRest;
            ChkHealthPoll.IsChecked = s.HealthPoll;
            ApplyHealthPoll();
        }

        public void CollectSettings(AppSettings.McsPart s)
        {
            s.TargetIp = TxtTargetIp.Text.Trim();
            if (int.TryParse(TxtTargetPort.Text.Trim(), out int tp)) s.TargetPort = tp;
            s.ListenIp = TxtListenIp.Text.Trim();
            if (int.TryParse(TxtListenPort.Text.Trim(), out int lp)) s.ListenPort = lp;
            s.HealthPoll = ChkHealthPoll.IsChecked == true;
            if (int.TryParse(TxtHealthPollSec.Text.Trim(), out int hs)) s.HealthPollSec = hs;
            s.ReplayRest = TxtReplayRest.Text.Trim();
            s.ReportServer = _reportServer.Running;
        }

        /// <summary>리포트 서버가 꺼져 있으면 켠다 ('모두 시작')</summary>
        public void StartReportServer()
        {
            if (!_reportServer.Running) BtnStartServer_Click(this, new RoutedEventArgs());
        }

        /// <summary>통합 창이 닫힐 때 — 타이머·서버·재현 정리</summary>
        public void Shutdown()
        {
            _healthTimer.Stop();
            _replayCts?.Cancel();
            if (_reportServer.Running) _reportServer.Stop();
            EmulHub.OnLog -= OnLog;
        }

        private void ChkHideTelemetry_Changed(object sender, RoutedEventArgs e)
            => _hideTelemetry = ChkHideTelemetry.IsChecked == true;

        // ── 로그 ──
        private void OnLog(string direction, string title, string body)
        {
            // 고빈도 텔레메트리(P-03/P-04)는 UI 폭주 방지를 위해 옵션 시 UI에서만 숨김(파일에는 EmulHub가 항상 기록).
            // ⚠️ 이 콜백은 Grapevine 백그라운드 스레드에서 호출됨 → WPF 컨트롤 직접 접근 금지. 필드/Dispatcher만 사용.
            if (direction == "REPORT" && _hideTelemetry
                && (title.Contains("P-03") || title.Contains("P-04")))
                return;

            string arrow = direction switch
            {
                "SEND" => "→ 송신",
                "RECV" => "← 응답",
                "REPORT" => "◀ 리포트",
                _ => "·"
            };
            string line = $"[{DateTime.Now:HH:mm:ss.fff}] {arrow}  {title}\r\n{body}\r\n\r\n";

            // 비블로킹 marshaling — 폭주 시 Grapevine 스레드를 막지 않음.
            Dispatcher.BeginInvoke(() =>
            {
                TxtLog.AppendText(line);
                TxtLog.ScrollToEnd();
            });
        }

        private void BtnClearLog_Click(object sender, RoutedEventArgs e) => TxtLog.Clear();

        private void BtnOpenLogFolder_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string folder = System.IO.Path.GetDirectoryName(EmulHub.LogPath) ?? AppContext.BaseDirectory;
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = folder,
                    UseShellExecute = true,
                });
            }
            catch (Exception ex)
            {
                MessageBox.Show($"로그 폴더 열기 실패: {ex.Message}");
            }
        }

        // ── 리포트 서버 ──
        /// <summary>
        /// 리포트 수신 서버 시작/정지 토글.
        /// 정지는 MCS 단절 시뮬레이션용이다 — 종전에는 정지 수단이 없어 단절을 만들려면 프로세스를 재시작해야 했고,
        /// 그러면 bootId 까지 바뀌어 "단절"과 "MCS 재기동"이 동시에 일어났다.
        /// </summary>
        private void BtnStartServer_Click(object sender, RoutedEventArgs e)
        {
            if (_reportServer.Running)
            {
                _reportServer.Stop();
                TxtStatus.Text = "정지 (단절 시뮬레이션)";
                TxtStatus.Foreground = System.Windows.Media.Brushes.Firebrick;
                BtnStartServer.Content = "리포트 서버 시작";
                EmulHub.Log("INFO", "server", "리포트 서버 정지 — Connector 는 약 15초 후 MCS link DOWN 으로 판정한다");
                return;
            }

            try
            {
                if (!int.TryParse(TxtListenPort.Text, out int port)) { MessageBox.Show("리슨 포트가 올바르지 않습니다."); return; }
                _reportServer.Start(TxtListenIp.Text.Trim(), port);
                TxtStatus.Text = $"수신 대기 {TxtListenIp.Text}:{port}";
                TxtStatus.Foreground = System.Windows.Media.Brushes.Green;
                BtnStartServer.Content = "리포트 서버 정지";
                EmulHub.Log("INFO", "server", $"리포트 서버 시작 - {TxtListenIp.Text}:{port} (P-01~P-07 수신)");
            }
            catch (Exception ex)
            {
                MessageBox.Show($"서버 시작 실패: {ex.Message}");
            }
        }

        // ── 에뮬 동작 제어 (테스트 시나리오용) ──

        /// <summary>health 가 응답할 status 변경 — Connector 의 "MCS status changed" 소비를 검증한다.</summary>
        private void CmbHealthStatus_Changed(object sender, RoutedEventArgs e)
        {
            if (CmbHealthStatus == null) return;
            string s = (CmbHealthStatus.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "RUNNING";
            McsReportResource.HealthStatus = s;
            EmulHub.Log("INFO", "health", $"status → {s}");
        }

        /// <summary>bootId 재발급 — Connector 가 MCS 재기동으로 인식해 이벤트 재생을 트리거한다.</summary>
        private void BtnNewBootId_Click(object sender, RoutedEventArgs e)
        {
            string id = McsReportResource.RegenerateBootId();
            TxtBootId.Text = id;
            EmulHub.Log("INFO", "health", $"bootId 재발급 → {id} (Connector 가 MCS 재기동으로 인식)");
        }

        /// <summary>리포트 응답 지연 적용 — Connector 송신 타임아웃(10초) 검증용.</summary>
        private void BtnApplyDelay_Click(object sender, RoutedEventArgs e)
        {
            if (!int.TryParse(TxtReportDelay.Text.Trim(), out int ms) || ms < 0)
            {
                MessageBox.Show("지연(ms)이 올바르지 않습니다.");
                return;
            }
            McsReportResource.ReportDelayMs = ms;
            EmulHub.Log("INFO", "delay", ms > 0
                ? $"리포트 응답 {ms}ms 지연 적용 (10000 이상이면 Connector 가 타임아웃 처리)"
                : "리포트 응답 지연 해제");
        }

        private async void BtnMapPorts_Click(object sender, RoutedEventArgs e)
        {
            var c = GetClient(); if (c == null) return;
            await c.RequestMapPorts();
        }

        /// <summary>차량 설정 조회 — Connector 가 ACS 에 재조회한 뒤 vehicles 목록으로 응답한다.</summary>
        private async void BtnVehicleConfig_Click(object sender, RoutedEventArgs e)
        {
            var c = GetClient(); if (c == null) return;
            await c.RequestVehicleConfig();
        }

        private async void BtnHealth_Click(object sender, RoutedEventArgs e)
        {
            var c = GetClient(); if (c == null) return;
            await c.RequestHealth();
        }

        // ── 송신 클라이언트 ──
        private McsEmulClient? GetClient()
        {
            if (!int.TryParse(TxtTargetPort.Text, out int port)) { MessageBox.Show("대상 포트가 올바르지 않습니다."); return null; }
            string target = $"{TxtTargetIp.Text.Trim()}:{port}";
            if (_client == null || _clientTarget != target)
            {
                _client = new McsEmulClient(TxtTargetIp.Text.Trim(), port, "v0.3");
                _clientTarget = target;
            }
            return _client;
        }

        private static string ComboText(ComboBox cmb) => (cmb.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "";

        // ── R 요청 핸들러 ──
        private async void BtnR01_Click(object sender, RoutedEventArgs e)
        {
            var c = GetClient(); if (c == null) return;
            await c.RequestControlState(new ControlStateInfo { controlState = ComboText(CmbControlState) });
        }

        private async void BtnR02_Click(object sender, RoutedEventArgs e)
        {
            var c = GetClient(); if (c == null) return;
            await c.RequestAcsState(new AcsStateInfo { acsState = ComboText(CmbAcsState) });
        }

        private async void BtnR03_Click(object sender, RoutedEventArgs e)
        {
            var c = GetClient(); if (c == null) return;
            await c.RequestActiveCommands();
        }

        private async void BtnR04_Click(object sender, RoutedEventArgs e)
        {
            var c = GetClient(); if (c == null) return;
            await c.RequestActiveAlarms();
        }

        private async void BtnR05_Click(object sender, RoutedEventArgs e)
        {
            var c = GetClient(); if (c == null) return;
            await c.RequestCommand(new MissionInfo
            {
                commandId = TxtCmdId.Text.Trim(),
                source = TxtSource.Text.Trim(),
                destination = TxtDest.Text.Trim(),
                palletId = TxtPallet.Text.Trim(),
                palletType = TxtPalletType.Text.Trim(),   // 실 MCS 와 동일한 이름으로 송신(B3 수용)
                priority = TxtPriority.Text.Trim(),   // MCS 통신 = string
                vehicleId = TxtVehicleId.Text.Trim(),   // 호기 지정(McsVehicleName). 비우면 ACS 자동 배차
            });
        }

        private async void BtnR06_Click(object sender, RoutedEventArgs e)
        {
            var c = GetClient(); if (c == null) return;
            await c.RequestCancel(new CancelInfo { commandId = TxtCancelId.Text.Trim(), reason = TxtReason.Text.Trim() });
        }

        private async void BtnR07_Click(object sender, RoutedEventArgs e)
        {
            var c = GetClient(); if (c == null) return;
            await c.RequestGetConfig(new GetConfigInfo { name = CmbConfigName.Text.Trim() });
        }

        /// <summary>계획 Update 승인 요청 송신 — Connector 는 진행 중 이송이 있으면 거부한다.</summary>
        private async void BtnUpdate_Click(object sender, RoutedEventArgs e)
        {
            var c = GetClient(); if (c == null) return;
            await c.RequestUpdate(new UpdateInfo
            {
                reason = TxtUpdateReason.Text.Trim(),
                type = CmbUpdateType.Text.Trim(),
                bootId = McsReportResource.EmulBootId,
            });
        }

        /// <summary>수신 update 응답 모드 토글 (승인 OK ↔ 거부 ERROR).</summary>
        private void ChkApproveUpdate_Changed(object sender, RoutedEventArgs e)
            => McsReportResource.ApproveUpdate = ChkApproveUpdate.IsChecked == true;

        private void ChkPermitInstrument_Changed(object sender, RoutedEventArgs e)
            => McsReportResource.PermitInstrument = ChkPermitInstrument.IsChecked == true;

        // ── 주기 health 조회 ──
        private readonly System.Windows.Threading.DispatcherTimer _healthTimer;
        private bool _healthBusy;
        private bool? _healthLastOk;

        private void ChkHealthPoll_Changed(object sender, RoutedEventArgs e) => ApplyHealthPoll();

        private void TxtHealthPollSec_LostFocus(object sender, RoutedEventArgs e) => ApplyHealthPoll();

        /// <summary>체크·간격 반영. 간격은 1~60초, 잘못된 값이면 5초.</summary>
        private void ApplyHealthPoll()
        {
            if (_healthTimer == null || TxtHealthPollSec == null) return;   // InitializeComponent 중 이벤트
            if (!int.TryParse(TxtHealthPollSec.Text.Trim(), out int sec) || sec < 1 || sec > 60)
            {
                sec = 5;
                TxtHealthPollSec.Text = "5";
            }
            _healthTimer.Interval = TimeSpan.FromSeconds(sec);

            bool on = ChkHealthPoll.IsChecked == true;
            if (on && !_healthTimer.IsEnabled)
            {
                _healthLastOk = null;
                _healthTimer.Start();
                EmulHub.Log("INFO", "health poll", $"주기 health 조회 시작 - {sec}초 간격");
                _ = HealthPollTick();
            }
            else if (!on && _healthTimer.IsEnabled)
            {
                _healthTimer.Stop();
                TxtHealthPollStatus.Text = "꺼짐 — Connector 는 12초 뒤 MCS 연결 끊김(inbound SILENT)으로 판정한다";
                EmulHub.Log("INFO", "health poll", "주기 health 조회 중지");
            }
        }

        private async Task HealthPollTick()
        {
            if (_healthBusy) return;
            if (!int.TryParse(TxtTargetPort.Text, out int port)) { TxtHealthPollStatus.Text = "대상 포트가 올바르지 않습니다"; return; }
            _healthBusy = true;
            try
            {
                var c = GetClient(); if (c == null) return;
                var (ok, body) = await c.ProbeHealth();
                string detail = ok ? SummarizeHealth(body) : body;
                TxtHealthPollStatus.Text = $"{DateTime.Now:HH:mm:ss} {(ok ? "OK" : "실패")} - {_clientTarget} {detail}";
                TxtHealthPollStatus.Foreground = ok ? System.Windows.Media.Brushes.Green : System.Windows.Media.Brushes.Firebrick;
                if (_healthLastOk != ok)
                    EmulHub.Log("INFO", "health poll", $"{(ok ? "성공" : "실패")} - {_clientTarget} {detail}");
                _healthLastOk = ok;
            }
            finally
            {
                _healthBusy = false;
            }
        }

        /// <summary>health 응답에서 controlState · acsState · status 만 뽑아 한 줄로</summary>
        private static string SummarizeHealth(string body)
        {
            try
            {
                var j = Newtonsoft.Json.Linq.JObject.Parse(body);
                return $"(controlState={j["controlState"]}, acsState={j["acsState"]}, status={j["status"]})";
            }
            catch
            {
                return "";
            }
        }

        // ── 오더 재현 ──
        private List<ReplayOrder> _replayOrders = new();
        private CancellationTokenSource? _replayCts;

        /// <summary>기간 내 MCS 오더 조회 → 목록 표시</summary>
        private async void BtnReplayFetch_Click(object sender, RoutedEventArgs e)
        {
            if (!TryParseTime(TxtReplayFrom.Text, out DateTime from) || !TryParseTime(TxtReplayTo.Text, out DateTime to))
            {
                MessageBox.Show("기간은 yyyy-MM-dd HH:mm:ss 형식으로 입력하십시오.");
                return;
            }
            if (from >= to) { MessageBox.Show("시작이 종료보다 빨라야 합니다."); return; }

            BtnReplayFetch.IsEnabled = false;
            BtnReplayStart.IsEnabled = false;
            TxtReplayStatus.Text = "조회 중...";
            try
            {
                _replayOrders = await OrderReplay.FetchAsync(TxtReplayRest.Text.Trim(), from, to, CancellationToken.None);
                GridReplay.ItemsSource = _replayOrders;
                if (_replayOrders.Count == 0)
                {
                    TxtReplayStatus.Text = "기간 내 MCS 오더가 없습니다.";
                }
                else
                {
                    var span = _replayOrders[^1].RegTime - _replayOrders[0].RegTime;
                    TxtReplayStatus.Text = $"{_replayOrders.Count}건 ({_replayOrders[0].RegTimeText} ~ {_replayOrders[^1].RegTimeText}, 원래 소요 {span:hh\\:mm\\:ss})";
                    BtnReplayStart.IsEnabled = true;
                }
                EmulHub.Log("INFO", "replay", $"조회 완료 - {_replayOrders.Count}건, 기간 {OrderReplay.Fmt(from)} ~ {OrderReplay.Fmt(to)}");
            }
            catch (Exception ex)
            {
                TxtReplayStatus.Text = $"조회 실패: {ex.Message}";
                EmulHub.Log("INFO", "replay 조회 실패", ex.Message);
            }
            finally
            {
                BtnReplayFetch.IsEnabled = true;
            }
        }

        /// <summary>재현 시작 / 중지 토글</summary>
        private async void BtnReplayStart_Click(object sender, RoutedEventArgs e)
        {
            if (_replayCts != null) { _replayCts.Cancel(); return; }

            string simId = TxtReplaySimId.Text.Trim();
            if (simId.Length == 0 || simId.Any(char.IsWhiteSpace) || simId.Contains(':'))
            {
                MessageBox.Show("시뮬레이션 ID 를 입력하십시오 (공백·콜론 불가).");
                return;
            }
            if (!double.TryParse(ComboText(CmbReplaySpeed), out double speed) || speed <= 0) speed = 1;
            var c = GetClient(); if (c == null) return;
            if (_replayOrders.Count == 0) return;

            var span = TimeSpan.FromMilliseconds((_replayOrders[^1].RegTime - _replayOrders[0].RegTime).TotalMilliseconds / speed);
            if (MessageBox.Show($"{_replayOrders.Count}건을 {speed}배속(약 {span:hh\\:mm\\:ss})으로 {_clientTarget} 에 보냅니다.\ncommandId = 원래ID:{simId}\n\n진행할까요?",
                    "오더 재현", MessageBoxButton.OKCancel) != MessageBoxResult.OK)
                return;

            _replayCts = new CancellationTokenSource();
            BtnReplayStart.Content = "중지";
            BtnReplayFetch.IsEnabled = false;
            EmulHub.Log("INFO", "replay", $"재현 시작 - {_replayOrders.Count}건, 배속 {speed}, simId={simId}, 대상 {_clientTarget}");
            int sent = 0;
            try
            {
                await OrderReplay.RunAsync(_replayOrders, simId, speed, c,
                    (done, total, cmdId) => Dispatcher.BeginInvoke(() =>
                    {
                        sent = done;
                        TxtReplayStatus.Text = $"전송 {done}/{total} - {cmdId}";
                    }),
                    _replayCts.Token);
                // 진행 표시(BeginInvoke) 뒤에 오도록 같은 큐로 넣는다
                int total = _replayOrders.Count;
                _ = Dispatcher.BeginInvoke(() => TxtReplayStatus.Text = $"재현 완료 - {total}건 전송");
                EmulHub.Log("INFO", "replay", $"재현 완료 - {_replayOrders.Count}건");
            }
            catch (OperationCanceledException)
            {
                int total = _replayOrders.Count;
                _ = Dispatcher.BeginInvoke(() => TxtReplayStatus.Text = $"중지됨 - {sent}/{total}건 전송");
                EmulHub.Log("INFO", "replay", $"재현 중지 - {sent}/{_replayOrders.Count}건 전송");
            }
            finally
            {
                _replayCts.Dispose();
                _replayCts = null;
                BtnReplayStart.Content = "재현 시작";
                BtnReplayFetch.IsEnabled = true;
            }
        }

        private static bool TryParseTime(string text, out DateTime t)
            => DateTime.TryParseExact(text.Trim(), new[] { "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm", "yyyy-MM-dd" },
                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out t);
    }
}
