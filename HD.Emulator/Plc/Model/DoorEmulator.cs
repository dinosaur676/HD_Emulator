using LGACS.Plc.Model;
using LGACS.Plc.Model.Server;
using System;
using System.Collections.Generic;
using System.Threading;

namespace HD.Emulator.Plc.Model
{
    /// <summary>신호 모니터 1행 (표시 전용)</summary>
    public class EmulSignalRow
    {
        public string Name { get; init; } = "";
        public string Address { get; init; } = "";
        /// <summary>R = PLC→MCS / W = MCS→PLC</summary>
        public string Dir { get; init; } = "";
        public string Value { get; init; } = "";
        /// <summary>0 이 아니면 true — 표에서 강조 표시용</summary>
        public bool IsOn { get; init; }
    }

    /// <summary>커넥터가 PLC 에 쓰는 신호 조회 결과.</summary>
    public readonly struct WriteSignalSnapshot
    {
        public short McsHeartBeat { get; init; }
        public bool DoorUp { get; init; }
        public bool DoorDown { get; init; }
        public bool Busy { get; init; }
    }

    /// <summary>자동문 구동 시퀀스 단계 (에뮬 내부 상태)</summary>
    public enum EDoorSeq
    {
        Idle,
        OpenReact,      // 요청 감지 후 구동 시작까지의 반응 지연
        OpenDriving,    // DoorStatus=Opening 유지하며 구동
        CloseReact,
        CloseDriving,
    }

    /// <summary>
    /// 자동문 1대. <b>McBinary 서버는 <see cref="PlcServerHost"/> 가 갖고 있으며 문끼리 공유한다</b>
    /// (PLC 1대에 문 2대 구성 재현). 같은 포트를 쓰는 문들은 한 서버 아래 주소 대역만 달리한다.
    ///
    /// 단순 신호 응답기가 아니라 <b>자동문 장치의 동작을 그대로 흉내내는 시뮬레이터</b>다.
    /// 주소맵 v0.2 기준이라 Ack / Completed 신호가 없고, 커넥터는 DoorStatus 값 도달만으로
    /// 완료를 판정한다. 커넥터의 요청은 완료까지 유지되므로 에뮬은 <b>목표 상태에 이미 도달한
    /// 요청은 무시</b>해야 한다(그러지 않으면 같은 요청으로 구동이 반복된다).
    ///
    ///   열림 : DoorUp=1 감지 → 반응 지연 → DoorStatus=Opening → 시간 경과 → DoorStatus=Open
    ///   닫힘 : DoorDown=1 감지 → 반응 지연 → DoorStatus=Closing → 시간 경과 → DoorStatus=Closed
    ///
    /// 가드
    ///   - DoorMode=Manual 이면 커넥터 요청을 수용하지 않는다
    ///   - DoorStatus=Error 이면 진행 중 시퀀스를 중단하고 새 요청도 받지 않는다
    ///   - <b>Busy=1 이면 닫지 않는다</b> (수동 조작으로도 닫히지 않는다). 안전 인터락.
    ///   - DoorUp 과 DoorDown 이 동시에 1 이면 모순 입력으로 보고 무시한다
    ///     (커넥터의 요청 상호배제가 동작하는지 검증하는 지점)
    ///
    /// 고장 주입(FaultIgnoreRequest / FaultStuckMoving)으로 커넥터의 타임아웃·재시도 경로를 검증한다.
    /// AutoSimEnabled=false 로 두면 수동 조작 전용으로 동작한다.
    /// </summary>
    public class DoorEmulator
    {
        private readonly PlcServerHost _host;
        private readonly DoorEmulatorConfig _config;
        private readonly object _seqLock = new object();

        private Timer? _tickTimer;

        private EDoorSeq _seq = EDoorSeq.Idle;
        private DateTime _seqStamp = DateTime.MinValue;

        /// <summary>tick 재진입 방지 (Timer 는 이전 콜백 종료를 기다리지 않는다)</summary>
        private int _tickBusy;

        public DoorEmulatorConfig Config => _config;
        public bool IsRunning { get; private set; }

        /// <summary>자동문 동작 시뮬 사용 여부. false 면 수동 조작만 반영된다.</summary>
        public bool AutoSimEnabled { get; set; } = true;

        /// <summary>[고장 주입] 요청을 아예 무시한다 → 커넥터 완료 타임아웃(구동 미관측) 검증</summary>
        public bool FaultIgnoreRequest { get; set; } = false;

        /// <summary>[고장 주입] 구동은 시작하되 목표 상태로 전환하지 않는다 → 커넥터 완료 타임아웃(구동 관측) 검증</summary>
        public bool FaultStuckMoving { get; set; } = false;

        /// <summary>현재 시퀀스 단계 (표시용)</summary>
        public EDoorSeq Sequence { get { lock (_seqLock) return _seq; } }

        /// <summary>현재 접속 중인 커넥터(클라이언트) 수. 서버를 공유하므로 문끼리 같은 값이다.</summary>
        public int OnlineCount => IsRunning ? _host.OnlineCount : 0;

        public DoorEmulator(PlcServerHost host, DoorEmulatorConfig config)
        {
            _host = host;
            _config = config;
        }

        /// <summary>이 문이 붙은 PLC (접속 정보·HeartBeat 보유)</summary>
        public PlcServerHost Host => _host;

        /// <summary>서버 확보(첫 문이면 리슨 시작) + 시퀀스 tick 기동.</summary>
        public void StartServer()
        {
            if (IsRunning)
                return;

            _host.Acquire();
            IsRunning = true;

            lock (_seqLock) { _seq = EDoorSeq.Idle; }

            int tick = _config.TickMs > 0 ? _config.TickMs : 100;
            _tickTimer = new Timer(_ => TickSequence(), null, tick, tick);

            DoorEmulHub.Log("SERVER", $"{_config.Name} 기동 - [{_host.DisplayName}] {_host.Config.Ip}:{_host.Port}");
        }

        /// <summary>시퀀스 정지 + 서버 반납(마지막 문이면 리슨 중지).</summary>
        public void StopServer()
        {
            if (!IsRunning)
                return;

            _tickTimer?.Dispose();
            _tickTimer = null;

            IsRunning = false;
            lock (_seqLock) { _seq = EDoorSeq.Idle; }

            _host.Release();

            DoorEmulHub.Log("SERVER", $"{_config.Name} 정지");
        }

        #region 수동 조작 (UI)

        /// <summary>DoorMode 설정 (Word 0/1). Auto=1 / Manual=0. 미배선이면 아무것도 하지 않는다.</summary>
        public void SetMode(EDoorMode mode)
        {
            if (string.IsNullOrWhiteSpace(_config.Address.DoorMode))
                return;

            WriteFlag(_config.Address.DoorMode, mode == EDoorMode.Auto);
            DoorEmulHub.Log("SET", $"{_config.Name} DoorMode={mode}");
        }

        /// <summary>
        /// DoorStatus(Word) 수동 설정.
        /// Busy 인터락이 걸려 있으면 닫힘 방향 조작은 거부한다 (수동으로도 닫히면 안 됨).
        /// </summary>
        public void SetDoorState(EDoorState state)
        {
            if (state == EDoorState.Closed || state == EDoorState.Closing)
            {
                if (ReadFlag(_config.Address.Busy))
                {
                    DoorEmulHub.Log("INTERLOCK", $"{_config.Name} 수동 닫힘 거부 - Busy 인터락 (요청={state})");
                    return;
                }
            }

            WriteWord(_config.Address.DoorStatus, (short)state);
            lock (_seqLock) { _seq = EDoorSeq.Idle; }

            DoorEmulHub.Log("SET", $"{_config.Name} DoorStatus={state}");
        }

        /// <summary>진행 중 시퀀스를 초기화한다 (표시/조작 복구용).</summary>
        public void ResetSequence()
        {
            lock (_seqLock) { _seq = EDoorSeq.Idle; }
            DoorEmulHub.Log("SET", $"{_config.Name} 시퀀스 초기화");
        }

        #endregion

        #region 조회

        /// <summary>현재 PlcHeartBeat 값(에뮬이 송신 중인 값). 연결 단위라 서버가 갖고 있다.</summary>
        public short GetPlcHeartBeat() => _host.PlcHeartBeat;

        /// <summary>커넥터가 쓴 McsHeartBeat 값 조회. 연결 단위 신호다.</summary>
        public int GetMcsHeartBeat() => ReadWord(_host.McsHeartBeatAddress);

        /// <summary>현재 DoorStatus</summary>
        public EDoorState GetDoorState() => (EDoorState)ReadWord(_config.Address.DoorStatus);

        /// <summary>
        /// 현재 DoorMode.
        ///
        /// 주소가 비어 있으면 <b>운전모드 신호가 없는 설비</b>다. 0(=Manual)으로 읽으면
        /// 커넥터 요청을 전부 무시하게 되므로 Auto 로 본다 — 커넥터의 판정과 같은 규칙이다
        /// (AutoDoorService.Current: DoorMode 미배선 시 Auto 간주).
        /// </summary>
        public EDoorMode GetMode()
        {
            if (string.IsNullOrWhiteSpace(_config.Address.DoorMode))
                return EDoorMode.Auto;

            return ReadFlag(_config.Address.DoorMode) ? EDoorMode.Auto : EDoorMode.Manual;
        }

        /// <summary>
        /// 문이 열린 정도 0.0(완전 닫힘) ~ 1.0(완전 열림).
        /// 구동 중에는 경과 시간 비율로 계산해 UI 가 부드럽게 움직이도록 한다.
        /// </summary>
        public double OpenRatio
        {
            get
            {
                EDoorSeq seq;
                DateTime stamp;
                lock (_seqLock) { seq = _seq; stamp = _seqStamp; }

                double Elapsed(int durationMs)
                {
                    if (durationMs <= 0) return 1.0;
                    double r = (DateTime.Now - stamp).TotalMilliseconds / durationMs;
                    return r < 0 ? 0 : (r > 1 ? 1 : r);
                }

                switch (seq)
                {
                    case EDoorSeq.OpenDriving: return Elapsed(_config.OpenDurationMs);
                    case EDoorSeq.CloseDriving: return 1.0 - Elapsed(_config.CloseDurationMs);
                }

                // 구동 중이 아니면 현재 상태값으로 판단
                switch (GetDoorState())
                {
                    case EDoorState.Open: return 1.0;
                    case EDoorState.Opening: return 0.5;
                    case EDoorState.Closing: return 0.5;
                    default: return 0.0;
                }
            }
        }

        /// <summary>구동 중인 단계의 진행률 0~1 (구동 중이 아니면 0)</summary>
        public double DriveProgress
        {
            get
            {
                EDoorSeq seq;
                lock (_seqLock) { seq = _seq; }

                if (seq == EDoorSeq.OpenDriving) return OpenRatio;
                if (seq == EDoorSeq.CloseDriving) return 1.0 - OpenRatio;
                return 0;
            }
        }

        /// <summary>전 신호의 이름·주소·방향·현재값 스냅샷 (모니터 표시용)</summary>
        public List<EmulSignalRow> ReadAllSignals()
        {
            var a = _config.Address;

            var rows = new List<EmulSignalRow>();

            void Add(string name, string address, string dir)
            {
                // 미배선 신호는 표에서 뺀다. 빈 주소를 0 으로 보여주면 "값이 0" 으로 오인된다.
                if (!string.IsNullOrWhiteSpace(address))
                    rows.Add(Row(name, address, dir));
            }

            Add("DoorStatus", a.DoorStatus, "R");
            Add("DoorMode",   a.DoorMode,   "R");
            Add("DoorUp",     a.DoorUp,     "W");
            Add("DoorDown",   a.DoorDown,   "W");
            Add("Busy",       a.Busy,       "W");

            // 연결 단위 신호 — 서버를 공유하므로 문마다 같은 값이 보인다.
            Add("PlcHeartBeat", _host.PlcHeartBeatAddress, "R");
            Add("McsHeartBeat", _host.McsHeartBeatAddress, "W");

            return rows;
        }

        private EmulSignalRow Row(string name, string address, string dir)
        {
            short v = ReadWord(address);
            return new EmulSignalRow
            {
                Name = name,
                Address = address,
                Dir = dir,
                Value = v.ToString(),
                IsOn = v != 0,
            };
        }

        /// <summary>커넥터가 쓴 신호 일괄 조회(연결 생존/인터락 참고).</summary>
        public WriteSignalSnapshot ReadWriteSignals()
        {
            var a = _config.Address;
            return new WriteSignalSnapshot
            {
                McsHeartBeat = ReadWord(_host.McsHeartBeatAddress),
                DoorUp = ReadFlag(a.DoorUp),
                DoorDown = ReadFlag(a.DoorDown),
                Busy = ReadFlag(a.Busy),
            };
        }

        #endregion

        #region 자동문 동작 시뮬

        /// <summary>
        /// 자동문 동작 1 tick. 커넥터가 쓴 신호를 읽고 시퀀스를 진행한다.
        /// 예외는 삼켜 타이머가 죽지 않게 한다.
        /// </summary>
        private void TickSequence()
        {
            if (!IsRunning || !AutoSimEnabled)
                return;

            if (Interlocked.CompareExchange(ref _tickBusy, 1, 0) != 0)
                return;

            try
            {
                var a = _config.Address;
                var w = ReadWriteSignals();
                var now = DateTime.Now;

                // 고장 상태면 진행 중 시퀀스를 중단한다
                if (GetDoorState() == EDoorState.Error)
                {
                    lock (_seqLock)
                    {
                        if (_seq != EDoorSeq.Idle)
                        {
                            DoorEmulHub.Log("ALARM", $"{_config.Name} 고장 상태로 시퀀스 중단 (seq={_seq})");
                            _seq = EDoorSeq.Idle;
                        }
                    }
                    return;
                }

                EDoorSeq seq;
                DateTime stamp;
                lock (_seqLock) { seq = _seq; stamp = _seqStamp; }

                switch (seq)
                {
                    case EDoorSeq.Idle:
                        HandleIdle(w);
                        break;

                    // ── 열림 ──
                    case EDoorSeq.OpenReact:
                        if (!w.DoorUp)
                        {
                            // 커넥터가 구동 전에 요청을 내렸다(포기/재시도) → 원위치
                            Transit(EDoorSeq.Idle, now);
                            break;
                        }
                        if ((now - stamp).TotalMilliseconds >= _config.ReactionDelayMs)
                        {
                            WriteWord(a.DoorStatus, (short)EDoorState.Opening);
                            Transit(EDoorSeq.OpenDriving, now);
                            DoorEmulHub.Log("DOOR", $"{_config.Name} 열림 구동 시작 (Opening)");
                        }
                        break;

                    case EDoorSeq.OpenDriving:
                        if ((now - stamp).TotalMilliseconds >= _config.OpenDurationMs)
                        {
                            if (FaultStuckMoving)
                            {
                                DoorEmulHub.Log("FAULT", $"{_config.Name} [고장주입] Opening 유지 - 열림 완료 안 함");
                                break;
                            }

                            WriteWord(a.DoorStatus, (short)EDoorState.Open);
                            Transit(EDoorSeq.Idle, now);
                            DoorEmulHub.Log("DOOR", $"{_config.Name} 열림 완료 (Open)");
                        }
                        break;

                    // ── 닫힘 ──
                    case EDoorSeq.CloseReact:
                        if (!w.DoorDown)
                        {
                            Transit(EDoorSeq.Idle, now);
                            break;
                        }
                        if (w.Busy)
                        {
                            // 지연 중 인터락이 걸리면 구동하지 않는다
                            Transit(EDoorSeq.Idle, now);
                            DoorEmulHub.Log("INTERLOCK", $"{_config.Name} 닫힘 보류 - Busy 인터락");
                            break;
                        }
                        if ((now - stamp).TotalMilliseconds >= _config.ReactionDelayMs)
                        {
                            WriteWord(a.DoorStatus, (short)EDoorState.Closing);
                            Transit(EDoorSeq.CloseDriving, now);
                            DoorEmulHub.Log("DOOR", $"{_config.Name} 닫힘 구동 시작 (Closing)");
                        }
                        break;

                    case EDoorSeq.CloseDriving:
                        // 구동 중 인터락이 걸리면 즉시 멈춘다 (안전)
                        if (w.Busy)
                        {
                            WriteWord(a.DoorStatus, (short)EDoorState.Open);
                            Transit(EDoorSeq.Idle, now);
                            DoorEmulHub.Log("INTERLOCK", $"{_config.Name} 닫힘 구동 중 Busy 감지 - 중단");
                            break;
                        }

                        if ((now - stamp).TotalMilliseconds >= _config.CloseDurationMs)
                        {
                            if (FaultStuckMoving)
                            {
                                DoorEmulHub.Log("FAULT", $"{_config.Name} [고장주입] Closing 유지 - 닫힘 완료 안 함");
                                break;
                            }

                            WriteWord(a.DoorStatus, (short)EDoorState.Closed);
                            Transit(EDoorSeq.Idle, now);
                            DoorEmulHub.Log("DOOR", $"{_config.Name} 닫힘 완료 (Closed)");
                        }
                        break;
                }
            }
            catch (Exception ex)
            {
                DoorEmulHub.Log("ERROR", $"{_config.Name} TickSequence 예외: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _tickBusy, 0);
            }
        }

        /// <summary>대기 상태에서 커넥터 요청을 판정한다.</summary>
        private void HandleIdle(WriteSignalSnapshot w)
        {
            var now = DateTime.Now;
            var state = GetDoorState();

            // 요청은 완료까지 유지되므로 상승·하강이 동시에 1 이면 커넥터의 상호배제가 깨진 것이다.
            if (w.DoorUp && w.DoorDown)
            {
                DoorEmulHub.Log("WARN", $"{_config.Name} 모순 입력 - DoorUp/DoorDown 동시 ON, 무시");
                return;
            }

            // Manual 이면 커넥터 요청을 수용하지 않는다
            if (GetMode() != EDoorMode.Auto)
            {
                if (w.DoorUp || w.DoorDown)
                    DoorEmulHub.Log("MODE", $"{_config.Name} Manual 모드 - 커넥터 요청 무시");
                return;
            }

            if (w.DoorUp)
            {
                // 이미 열려 있으면 재구동하지 않는다.
                // 커넥터는 완료를 확인한 뒤 요청을 내리므로 그 사이에도 요청이 1 로 남아 있다.
                if (state == EDoorState.Open)
                    return;

                // 인터락 구간에는 어느 방향도 구동하지 않는다. AMR 통과 중이라 문을 움직이는 것 자체가 위험하다.
                if (w.Busy)
                {
                    DoorEmulHub.Log("INTERLOCK", $"{_config.Name} Open 요청 거부 - Busy 인터락");
                    return;
                }

                if (FaultIgnoreRequest)
                {
                    DoorEmulHub.Log("FAULT", $"{_config.Name} [고장주입] Open 요청 무시");
                    return;
                }

                Transit(EDoorSeq.OpenReact, now);
                return;
            }

            if (w.DoorDown)
            {
                if (state == EDoorState.Closed)
                    return;

                // Busy 인터락 중에는 닫지 않는다 (안전)
                if (w.Busy)
                {
                    DoorEmulHub.Log("INTERLOCK", $"{_config.Name} Close 요청 거부 - Busy 인터락");
                    return;
                }

                if (FaultIgnoreRequest)
                {
                    DoorEmulHub.Log("FAULT", $"{_config.Name} [고장주입] Close 요청 무시");
                    return;
                }

                Transit(EDoorSeq.CloseReact, now);
            }
        }

        private void Transit(EDoorSeq next, DateTime stamp)
        {
            lock (_seqLock)
            {
                _seq = next;
                _seqStamp = stamp;
            }
        }

        #endregion

        #region 레지스터 R/W — 실제 저장소는 공유 서버(PlcServerHost)의 D 메모리다

        private void WriteWord(string address, short value) => _host.WriteShort(address, value);

        /// <summary>
        /// ON/OFF 신호 쓰기. 전 신호가 D(워드) 디바이스이므로 1/0 을 워드로 싣는다.
        /// (비트 디바이스를 쓰면 PLC 측이 한 워드에 여러 신호를 비트로 묶을 수 있어 워드 1개로 고정한다)
        /// </summary>
        private void WriteFlag(string address, bool value)
        {
            WriteWord(address, value ? (short)1 : (short)0);
        }

        private short ReadWord(string address) => _host.ReadShort(address);

        /// <summary>ON/OFF 신호 읽기. 0 이 아니면 ON 으로 본다.</summary>
        private bool ReadFlag(string address)
        {
            return ReadWord(address) != 0;
        }

        #endregion
    }
}
