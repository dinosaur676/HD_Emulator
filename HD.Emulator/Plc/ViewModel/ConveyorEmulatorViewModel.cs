using HD.Emulator.Plc.Model;
using Reactive.Bindings;
using System;
using System.Collections.Generic;
using System.Reactive.Linq;
using System.Windows.Threading;

namespace HD.Emulator.Plc.ViewModel
{
    /// <summary>
    /// Conveyor 포트 1개 에뮬 패널 VM (DoorEmulatorViewModel 과 같은 ReactiveProperty 패턴).
    ///
    /// Passable 은 자동 시뮬도 바꾸므로 체크박스로 두지 않고 ON/OFF 버튼 + 현재값 표시로 둔다.
    /// 체크박스로 두면 시뮬이 바꾼 값과 화면 값이 어긋나거나, 구독이 시뮬 값을 되써 버린다.
    /// </summary>
    public class ConveyorEmulatorViewModel : IDisposable
    {
        private readonly ConveyorEmulator _emulator;
        private readonly DispatcherTimer _pollTimer;

        public string PortName => _emulator.Config.Name;

        /// <summary>접속 대상 표시. 포트는 메인 화면에서 바뀔 수 있어 폴링마다 갱신한다.</summary>
        public ReactiveProperty<string> Endpoint { get; } = new ReactiveProperty<string>("");

        private string BuildEndpoint() =>
            $"{_emulator.Host.DisplayName} — {_emulator.Host.Config.Ip} : {_emulator.Host.Port}";

        public string AddressText
        {
            get
            {
                var a = _emulator.Config.Address;
                return $"Passable {a.Passable} · Error {a.Error} · Busy {a.Busy} · Complete {a.Complete} · AmrError {a.AmrError}";
            }
        }

        // ── 설정 ──
        /// <summary>Error 는 수동으로만 바뀌므로 체크박스로 둔다</summary>
        public ReactiveProperty<bool> ErrorOn { get; }
        public ReactiveProperty<bool> AutoSimEnabled { get; }
        public ReactiveProperty<bool> FaultKeepPassable { get; }
        /// <summary>[고장] 초기화 무응답 — Complete=9 를 받아도 Passable=9 를 보내지 않는다</summary>
        public ReactiveProperty<bool> FaultNoResetAck { get; }
        public ReactiveProperty<string> ResetAckDelayText { get; }
        public ReactiveProperty<string> ReactionDelayText { get; }
        public ReactiveProperty<string> ReadyDelayText { get; }

        // ── 표시 ──
        public ReactiveProperty<bool> IsRunning { get; }
        public ReactiveProperty<string> ServerStatus { get; }
        public ReactiveProperty<int> OnlineCount { get; }
        public ReactiveProperty<string> PassableNow { get; }
        public ReactiveProperty<bool> PassableIsOn { get; }
        public ReactiveProperty<string> PortState { get; }
        public ReactiveProperty<string> PendingText { get; }
        public ReactiveProperty<string> PulseText { get; }
        public ReactiveProperty<List<EmulSignalRow>> SignalRows { get; }

        // ── 커맨드 ──
        public ReactiveCommand StartCommand { get; }
        public ReactiveCommand StopCommand { get; }
        public ReactiveCommand PassableOnCommand { get; }
        public ReactiveCommand PassableOffCommand { get; }
        public ReactiveCommand ResetPulseCommand { get; }

        public ConveyorEmulatorViewModel(PlcServerHost host, ConveyorPortEmulatorConfig config, IObservable<bool> portValid)
        {
            _emulator = new ConveyorEmulator(host, config);
            Endpoint.Value = BuildEndpoint();

            // 초기 상태: 진입 가능(Passable=1), 이상 없음(Error=0). 서버 기동 전에도 메모리에 써 둔다(DoorEmulator 와 같은 방식).
            _emulator.SetPassable(true);

            ErrorOn = new ReactiveProperty<bool>(false);
            ErrorOn.Subscribe(v => _emulator.SetError(v));

            AutoSimEnabled = new ReactiveProperty<bool>(true);
            FaultKeepPassable = new ReactiveProperty<bool>(false);
            AutoSimEnabled.Subscribe(v => _emulator.AutoSimEnabled = v);
            FaultKeepPassable.Subscribe(v => _emulator.FaultKeepPassable = v);
            FaultNoResetAck = new ReactiveProperty<bool>(false);
            FaultNoResetAck.Subscribe(v => _emulator.FaultNoResetAck = v);

            ReactionDelayText = new ReactiveProperty<string>(config.ReactionDelayMs.ToString());
            ReadyDelayText = new ReactiveProperty<string>(config.ReadyDelayMs.ToString());
            ReactionDelayText.Subscribe(t => { if (int.TryParse(t, out int v) && v >= 0) config.ReactionDelayMs = v; });
            ReadyDelayText.Subscribe(t => { if (int.TryParse(t, out int v) && v >= 0) config.ReadyDelayMs = v; });
            ResetAckDelayText = new ReactiveProperty<string>(config.ResetAckDelayMs.ToString());
            ResetAckDelayText.Subscribe(t => { if (int.TryParse(t, out int v) && v >= 0) config.ResetAckDelayMs = v; });

            IsRunning = new ReactiveProperty<bool>(false);
            ServerStatus = new ReactiveProperty<string>("정지");
            OnlineCount = new ReactiveProperty<int>(0);
            PassableNow = new ReactiveProperty<string>("-");
            PassableIsOn = new ReactiveProperty<bool>(false);
            PortState = new ReactiveProperty<string>("-");
            PendingText = new ReactiveProperty<string>("-");
            PulseText = new ReactiveProperty<string>("-");
            SignalRows = new ReactiveProperty<List<EmulSignalRow>>(new List<EmulSignalRow>());

            // 포트 입력이 유효할 때만 시작 가능
            StartCommand = IsRunning.CombineLatest(portValid, (r, v) => !r && v).ToReactiveCommand();
            StartCommand.Subscribe(() =>
            {
                _emulator.StartServer();
                IsRunning.Value = true;
                ServerStatus.Value = $"리슨 {_emulator.Host.Port}";
            });

            StopCommand = IsRunning.ToReactiveCommand();
            StopCommand.Subscribe(() =>
            {
                _emulator.StopServer();
                IsRunning.Value = false;
                ServerStatus.Value = "정지";
            });

            PassableOnCommand = new ReactiveCommand();
            PassableOnCommand.Subscribe(() => _emulator.SetPassable(true));
            PassableOffCommand = new ReactiveCommand();
            PassableOffCommand.Subscribe(() => _emulator.SetPassable(false));

            ResetPulseCommand = new ReactiveCommand();
            ResetPulseCommand.Subscribe(() => _emulator.ResetPulseMeasure());

            // 펄스 진행 시간을 보이려면 촘촘해야 한다
            _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
            _pollTimer.Tick += (_, _) => Poll();
            _pollTimer.Start();
        }

        private void Poll()
        {
            Endpoint.Value = BuildEndpoint();
            OnlineCount.Value = _emulator.OnlineCount;

            var a = _emulator.Config.Address;
            bool passable = _emulator.ReadFlag(a.Passable);
            bool busy = _emulator.ReadFlag(a.Busy);
            bool complete = _emulator.ReadFlag(a.Complete);
            bool error = _emulator.ReadFlag(a.Error);
            short completeRaw = _emulator.ReadWord(a.Complete);
            short passableRaw = _emulator.ReadWord(a.Passable);

            PassableNow.Value = passableRaw == 9 ? "9 (초기화 완료 응답)" : passable ? "1 (진입 가능)" : "0 (불가)";
            PassableIsOn.Value = passable;

            PortState.Value = completeRaw == 9 ? "초기화 요청 수신 (Complete=9)"
                            : complete ? "작업 완료 통보 수신 (Complete=1)"
                            : busy ? "AMR 점유 중 (Busy=1)"
                            : error ? "설비 이상 (Error=1)"
                            : passable ? "대기 - 진입 가능"
                            : "대기 - 준비 중";

            PendingText.Value = _emulator.PendingText;
            PulseText.Value = _emulator.PulseText;
            SignalRows.Value = _emulator.ReadAllSignals();
        }

        public void Dispose()
        {
            _pollTimer.Stop();
            _emulator.StopServer();
        }
    }
}
