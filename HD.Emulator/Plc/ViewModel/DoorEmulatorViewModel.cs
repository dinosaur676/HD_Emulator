using HD.Emulator.Plc.Model;
using Reactive.Bindings;
using System;
using System.Collections.Generic;
using System.Reactive.Linq;
using System.Windows.Threading;

namespace HD.Emulator.Plc.ViewModel
{
    /// <summary>
    /// 자동문 1대 에뮬 패널 VM. ReactiveProperty 로 Mode/DoorState 설정을 DoorEmulator 에 반영하고,
    /// 폴링으로 PlcHeartBeat(에뮬 송신)/커넥터 송신 신호/접속수/서버상태를 표시한다.
    /// 주소맵 v0.2 기준이라 Ack/Completed/알람메시지 표시는 없다.
    /// </summary>
    public class DoorEmulatorViewModel : IDisposable
    {
        private readonly DoorEmulator _emulator;
        private readonly DispatcherTimer _pollTimer;

        public string DoorName => _emulator.Config.Name;

        /// <summary>붙어 있는 PLC 와 접속 대상. 문끼리 서버를 공유하므로 함께 보여준다.</summary>
        /// <summary>포트는 메인 화면에서 바뀔 수 있어 폴링마다 갱신한다.</summary>
        public ReactiveProperty<string> Endpoint { get; } = new ReactiveProperty<string>("");

        private string BuildEndpoint() =>
            $"{_emulator.Host.DisplayName} — {_emulator.Host.Config.Ip} : {_emulator.Host.Port}";

        /// <summary>
        /// 운전모드 신호가 배선된 문인가. 없으면 조작 UI 를 숨긴다.
        /// 없는 신호를 콤보로 바꿔봐야 아무 일도 일어나지 않아 오해만 만든다.
        /// </summary>
        public bool HasDoorMode => !string.IsNullOrWhiteSpace(_emulator.Config.Address.DoorMode);

        /// <summary>Busy 인터락이 배선된 문인가.</summary>
        public bool HasBusy => !string.IsNullOrWhiteSpace(_emulator.Config.Address.Busy);

        // ── 설정(에뮬 → 커넥터로 보고될 Read 신호) ──
        public ReactiveProperty<EDoorMode> Mode { get; }
        public ReactiveProperty<EDoorState> DoorState { get; }

        public EDoorMode[] ModeOptions { get; } = { EDoorMode.Auto, EDoorMode.Manual };
        public EDoorState[] DoorStateOptions { get; } =
            { EDoorState.Closed, EDoorState.Open, EDoorState.Opening, EDoorState.Closing, EDoorState.Error };

        // ── 표시(폴링 갱신) ──
        public ReactiveProperty<bool> IsRunning { get; }
        public ReactiveProperty<string> ServerStatus { get; }
        public ReactiveProperty<int> OnlineCount { get; }
        public ReactiveProperty<int> PlcHeartBeat { get; }
        public ReactiveProperty<int> McsHeartBeat { get; }
        public ReactiveProperty<string> WSignals { get; }

        /// <summary>에뮬이 구동 중인 실제 DoorState (수동 콤보와 별개로 시뮬이 바꾼 값)</summary>
        public ReactiveProperty<string> LiveDoorState { get; }

        /// <summary>현재 시퀀스 단계</summary>
        public ReactiveProperty<string> SeqState { get; }

        // ── 시각화 ──

        /// <summary>문짝 1개의 폭(px). 열릴수록 줄어들어 문이 벌어지는 것처럼 보인다.</summary>
        public ReactiveProperty<double> DoorLeafWidth { get; }

        /// <summary>열린 정도 0~100 (%) — 진행 바</summary>
        public ReactiveProperty<double> OpenPercent { get; }

        /// <summary>구동 중 여부 (진행 바 표시 제어)</summary>
        public ReactiveProperty<bool> IsDriving { get; }

        /// <summary>전 신호 모니터 행</summary>
        public ReactiveProperty<List<EmulSignalRow>> SignalRows { get; }

        /// <summary>문짝 한 쪽의 최대 폭(px). 완전 닫힘일 때 값.</summary>
        private const double LeafMaxWidth = 110;

        // ── 자동문 동작 시뮬 ──
        public ReactiveProperty<bool> AutoSimEnabled { get; }
        /// <summary>요청을 아예 무시 → 커넥터 타임아웃(구동 미관측) 검증</summary>
        public ReactiveProperty<bool> FaultIgnoreRequest { get; }
        /// <summary>구동은 하되 목표 상태로 전환하지 않음 → 커넥터 타임아웃(구동 관측) 검증</summary>
        public ReactiveProperty<bool> FaultStuckMoving { get; }
        public ReactiveProperty<string> OpenDurationText { get; }
        public ReactiveProperty<string> CloseDurationText { get; }
        public ReactiveProperty<string> ReactionDelayText { get; }

        // ── 커맨드 ──
        public ReactiveCommand StartCommand { get; }
        public ReactiveCommand StopCommand { get; }
        public ReactiveCommand ResetSequenceCommand { get; }

        public DoorEmulatorViewModel(PlcServerHost host, DoorEmulatorConfig config, IObservable<bool> portValid)
        {
            _emulator = new DoorEmulator(host, config);
            Endpoint.Value = BuildEndpoint();

            Mode = new ReactiveProperty<EDoorMode>(EDoorMode.Auto);
            DoorState = new ReactiveProperty<EDoorState>(EDoorState.Closed);

            // 설정 변경 → 에뮬 레지스터 반영(구독은 초기값으로 즉시 1회 발화 → 초기 세팅도 겸함).
            Mode.Subscribe(m => _emulator.SetMode(m));
            DoorState.Subscribe(s => _emulator.SetDoorState(s));

            IsRunning = new ReactiveProperty<bool>(false);
            ServerStatus = new ReactiveProperty<string>("정지");
            OnlineCount = new ReactiveProperty<int>(0);
            PlcHeartBeat = new ReactiveProperty<int>(0);
            McsHeartBeat = new ReactiveProperty<int>(0);
            WSignals = new ReactiveProperty<string>("-");
            LiveDoorState = new ReactiveProperty<string>("-");
            SeqState = new ReactiveProperty<string>("Idle");

            DoorLeafWidth = new ReactiveProperty<double>(LeafMaxWidth);
            OpenPercent = new ReactiveProperty<double>(0);
            IsDriving = new ReactiveProperty<bool>(false);
            SignalRows = new ReactiveProperty<List<EmulSignalRow>>(new List<EmulSignalRow>());

            // 자동문 동작 시뮬 설정 → 에뮬에 즉시 반영
            AutoSimEnabled = new ReactiveProperty<bool>(true);
            FaultIgnoreRequest = new ReactiveProperty<bool>(false);
            FaultStuckMoving = new ReactiveProperty<bool>(false);
            AutoSimEnabled.Subscribe(v => _emulator.AutoSimEnabled = v);
            FaultIgnoreRequest.Subscribe(v => _emulator.FaultIgnoreRequest = v);
            FaultStuckMoving.Subscribe(v => _emulator.FaultStuckMoving = v);

            OpenDurationText = new ReactiveProperty<string>(config.OpenDurationMs.ToString());
            CloseDurationText = new ReactiveProperty<string>(config.CloseDurationMs.ToString());
            ReactionDelayText = new ReactiveProperty<string>(config.ReactionDelayMs.ToString());
            OpenDurationText.Subscribe(t => { if (int.TryParse(t, out int v) && v >= 0) config.OpenDurationMs = v; });
            CloseDurationText.Subscribe(t => { if (int.TryParse(t, out int v) && v >= 0) config.CloseDurationMs = v; });
            ReactionDelayText.Subscribe(t => { if (int.TryParse(t, out int v) && v >= 0) config.ReactionDelayMs = v; });

            ResetSequenceCommand = new ReactiveCommand();
            ResetSequenceCommand.Subscribe(() => _emulator.ResetSequence());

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

            // 시퀀스가 초 단위로 진행되므로 1초 폴링으론 중간 상태(Opening/Closing)를 놓친다.
            _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
            _pollTimer.Tick += (_, _) => Poll();
            _pollTimer.Start();
        }

        private void Poll()
        {
            Endpoint.Value = BuildEndpoint();
            if (!_emulator.IsRunning)
            {
                OnlineCount.Value = 0;
                return;
            }

            OnlineCount.Value = _emulator.OnlineCount;
            PlcHeartBeat.Value = _emulator.GetPlcHeartBeat();

            var w = _emulator.ReadWriteSignals();
            McsHeartBeat.Value = w.McsHeartBeat;

            // 미배선 신호는 표시하지 않는다. 0 으로 보이면 "값이 0" 으로 오인된다.
            WSignals.Value = $"DoorUp={On(w.DoorUp)} DoorDown={On(w.DoorDown)}"
                           + (HasBusy ? $" Busy={On(w.Busy)}" : "");

            LiveDoorState.Value = $"{_emulator.GetDoorState()}" + (w.Busy ? "  [Busy 인터락]" : "");

            var seq = _emulator.Sequence;
            SeqState.Value = seq.ToString();

            // 시각화 — 열린 정도에 따라 문짝 폭을 줄여 벌어지는 것처럼 보이게 한다
            double ratio = _emulator.OpenRatio;
            DoorLeafWidth.Value = LeafMaxWidth * (1.0 - ratio);
            OpenPercent.Value = ratio * 100.0;
            IsDriving.Value = seq == EDoorSeq.OpenDriving || seq == EDoorSeq.CloseDriving;

            SignalRows.Value = _emulator.ReadAllSignals();
        }

        private static string On(bool b) => b ? "1" : "0";

        public void Dispose()
        {
            _pollTimer.Stop();
            _emulator.StopServer();
        }
    }
}
