using System;
using System.Collections.Generic;
using System.Threading;

namespace HD.Emulator.Plc.Model
{
    /// <summary>
    /// Conveyor 포트 1개 (설비 쪽 PLC 동작 시뮬레이터).
    ///
    /// McBinary 서버는 자동문과 같은 <see cref="PlcServerHost"/> 를 공유한다(같은 PLC, 같은 포트).
    /// 에뮬은 Passable(D1010) · Error(D1011) 를 쓰고 Busy · Complete · AmrError(D2010~D2012) 를 읽는다.
    /// <b>Busy 주소는 쓰지 않는다</b> — 커넥터가 같은 주소를 되읽어 Busy 가 실제로 들어갔는지 확인하므로,
    /// 에뮬이 손대면 커넥터의 실측 확인 자체가 무의미해진다(사양: PLC 는 이 주소를 쓰거나 초기화하지 않음).
    ///
    /// 자동 시뮬 (AutoSimEnabled)
    ///   Busy 0→1 감지        → ReactionDelayMs 뒤 Passable=0 (설비의 정상 응답)
    ///   Complete 1→0 하강    → ReadyDelayMs 뒤 Passable=1 (다음 AMR 받을 준비)
    ///   Complete=9 수신      → ResetAckDelayMs 뒤 Passable=9 (사양 v0.3 초기화 완료 응답)
    ///   Complete 9→0         → ReadyDelayMs 뒤 Passable=1
    ///   FaultNoResetAck      초기화 요청에 응답하지 않는다 (Connector ResetAckTimeout 경고 검증)
    ///
    /// 고장 주입
    ///   FaultKeepPassable    Busy 를 받아도 Passable 을 내리지 않는다 (사양 "내리지 않고 유지하는 방식" 검증)
    ///   Error 토글           새 진입 차단 검증
    ///
    /// Complete 펄스 폭은 1 상승부터 0 하강까지를 TickMs 해상도로 잰다.
    /// </summary>
    public class ConveyorEmulator
    {
        private readonly PlcServerHost _host;
        private readonly ConveyorPortEmulatorConfig _config;
        private readonly object _lock = new object();

        private Timer? _tickTimer;
        private int _tickBusy;

        // 직전 관측값 (엣지 검출)
        private bool _lastBusy;
        private short _lastCompleteValue;

        /// <summary>사양 v0.3 — Complete=9 초기화 요청 / Passable=9 초기화 완료 응답</summary>
        private const short ResetRequestValue = 9;
        private const short ResetAckValue = 9;
        private bool _lastAmrError;
        private bool _baselineTaken;

        // 예약된 Passable 변경 (자동 시뮬)
        private short? _pendingPassable;
        private DateTime _pendingAt;
        private string _pendingReason = "";

        // Complete 펄스 측정
        private DateTime? _completeRiseAt;
        private double? _lastPulseWidthMs;
        private int _pulseCount;

        public ConveyorEmulator(PlcServerHost host, ConveyorPortEmulatorConfig config)
        {
            _host = host;
            _config = config;
        }

        public ConveyorPortEmulatorConfig Config => _config;
        public PlcServerHost Host => _host;
        public bool IsRunning { get; private set; }

        public bool AutoSimEnabled { get; set; } = true;

        /// <summary>[고장 주입] Busy 를 받아도 Passable 을 내리지 않는다</summary>
        public bool FaultKeepPassable { get; set; } = false;

        /// <summary>[고장 주입] 초기화 요청(Complete=9)을 받아도 Passable=9 로 응답하지 않는다 (Connector 의 ResetAckTimeout 경고 검증)</summary>
        public bool FaultNoResetAck { get; set; } = false;

        public int OnlineCount => IsRunning ? _host.OnlineCount : 0;

        #region 기동 / 정지

        public void StartServer()
        {
            if (IsRunning)
                return;

            _host.Acquire();
            IsRunning = true;

            lock (_lock)
            {
                _baselineTaken = false;
                _pendingPassable = null;
                _completeRiseAt = null;
            }

            int tick = _config.TickMs > 0 ? _config.TickMs : 20;
            _tickTimer = new Timer(_ => Tick(), null, tick, tick);

            DoorEmulHub.Log("SERVER", $"{_config.Name} 기동 - [{_host.DisplayName}] {_host.Config.Ip}:{_host.Port}");
        }

        public void StopServer()
        {
            if (!IsRunning)
                return;

            _tickTimer?.Dispose();
            _tickTimer = null;
            IsRunning = false;

            lock (_lock) { _pendingPassable = null; }

            _host.Release();
            DoorEmulHub.Log("SERVER", $"{_config.Name} 정지");
        }

        #endregion

        #region 수동 조작 (UI)

        /// <summary>Passable 수동 설정. 예약된 자동 변경은 취소한다(수동이 우선).</summary>
        public void SetPassable(bool on)
        {
            lock (_lock) { _pendingPassable = null; }

            _host.WriteShort(_config.Address.Passable, on ? (short)1 : (short)0);
            DoorEmulHub.Log("SET", $"{_config.Name} Passable={(on ? 1 : 0)} (수동)");
        }

        /// <summary>Error 수동 설정</summary>
        public void SetError(bool on)
        {
            _host.WriteShort(_config.Address.Error, on ? (short)1 : (short)0);
            DoorEmulHub.Log("SET", $"{_config.Name} Error={(on ? 1 : 0)}");
        }

        /// <summary>펄스 측정 기록 초기화</summary>
        public void ResetPulseMeasure()
        {
            lock (_lock)
            {
                _lastPulseWidthMs = null;
                _pulseCount = 0;
            }
        }

        #endregion

        #region 시뮬

        private void Tick()
        {
            if (Interlocked.Exchange(ref _tickBusy, 1) == 1)
                return;

            try
            {
                var now = DateTime.Now;
                bool busy = ReadFlag(_config.Address.Busy);
                short completeValue = string.IsNullOrWhiteSpace(_config.Address.Complete) ? (short)0 : _host.ReadShort(_config.Address.Complete);
                bool amrError = ReadFlag(_config.Address.AmrError);

                lock (_lock)
                {
                    // 첫 관측은 기준값으로만 쓴다. 기동 전부터 남아 있던 값(예: 커넥터 재기동 중 Busy=1)을 엣지로 오인하지 않는다.
                    if (!_baselineTaken)
                    {
                        _lastBusy = busy;
                        _lastCompleteValue = completeValue;
                        _lastAmrError = amrError;
                        _baselineTaken = true;
                        if (completeValue == 1) _completeRiseAt = now;
                        return;
                    }

                    if (busy != _lastBusy)
                    {
                        DoorEmulHub.Log("CV", $"{_config.Name} Busy {(_lastBusy ? 1 : 0)}→{(busy ? 1 : 0)} (커넥터)");

                        if (busy && AutoSimEnabled)
                        {
                            if (FaultKeepPassable)
                                DoorEmulHub.Log("CV", $"{_config.Name} [고장] Passable 유지 - 내리지 않음");
                            else
                                Schedule(0, now.AddMilliseconds(Math.Max(0, _config.ReactionDelayMs)), "Busy=1 응답");
                        }
                    }

                    if (completeValue != _lastCompleteValue)
                    {
                        short prev = _lastCompleteValue;

                        if (completeValue == ResetRequestValue)
                        {
                            // 사양 v0.3 초기화 요청 — 설비를 초기화하고 Passable=9 로 응답한다
                            _completeRiseAt = null;
                            DoorEmulHub.Log("CV", $"{_config.Name} Complete {prev}→{ResetRequestValue} (커넥터 초기화 요청)");
                            if (AutoSimEnabled)
                            {
                                if (FaultNoResetAck)
                                    DoorEmulHub.Log("CV", $"{_config.Name} [고장] 초기화 무응답 - Passable={ResetAckValue} 를 보내지 않음");
                                else
                                    Schedule(ResetAckValue, now.AddMilliseconds(Math.Max(0, _config.ResetAckDelayMs)), "초기화 완료 응답");
                            }
                        }
                        else if (prev == ResetRequestValue && completeValue == 0)
                        {
                            // 초기화 종료 — 준비되면 Passable=1
                            DoorEmulHub.Log("CV", $"{_config.Name} Complete {ResetRequestValue}→0 (커넥터 초기화 종료)");
                            if (AutoSimEnabled)
                                Schedule(1, now.AddMilliseconds(Math.Max(0, _config.ReadyDelayMs)), "초기화 종료 후 준비 완료");
                        }
                        else if (completeValue != 0 && prev == 0)
                        {
                            _completeRiseAt = now;
                            DoorEmulHub.Log("CV", $"{_config.Name} Complete 0→{completeValue} (커넥터) - 펄스 측정 시작"
                                                + (busy ? "  ※Busy=1 인 채로 Complete" : ""));
                        }
                        else if (completeValue == 0)
                        {
                            double width = _completeRiseAt.HasValue ? (now - _completeRiseAt.Value).TotalMilliseconds : -1;
                            _completeRiseAt = null;
                            if (width >= 0)
                            {
                                _lastPulseWidthMs = width;
                                _pulseCount++;
                            }
                            DoorEmulHub.Log("CV", $"{_config.Name} Complete {prev}→0 (커넥터) - 펄스 폭 {(width >= 0 ? $"{width:0}ms" : "측정 불가")}");

                            if (AutoSimEnabled)
                                Schedule(1, now.AddMilliseconds(Math.Max(0, _config.ReadyDelayMs)), "Complete 하강 후 준비 완료");
                        }
                        else
                        {
                            DoorEmulHub.Log("CV", $"{_config.Name} Complete {prev}→{completeValue} (커넥터)");
                        }
                    }

                    if (amrError != _lastAmrError)
                        DoorEmulHub.Log("CV", $"{_config.Name} AmrError {(_lastAmrError ? 1 : 0)}→{(amrError ? 1 : 0)} (커넥터)");

                    _lastBusy = busy;
                    _lastCompleteValue = completeValue;
                    _lastAmrError = amrError;

                    if (_pendingPassable.HasValue && now >= _pendingAt)
                    {
                        short value = _pendingPassable.Value;
                        string reason = _pendingReason;
                        _pendingPassable = null;

                        _host.WriteShort(_config.Address.Passable, value);
                        DoorEmulHub.Log("SET", $"{_config.Name} Passable={value} (자동: {reason})");
                    }
                }
            }
            catch (Exception ex)
            {
                DoorEmulHub.Log("ERROR", $"{_config.Name} tick 예외: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _tickBusy, 0);
            }
        }

        private void Schedule(short passable, DateTime at, string reason)
        {
            _pendingPassable = passable;
            _pendingAt = at;
            _pendingReason = reason;
        }

        #endregion

        #region 조회

        public bool ReadFlag(string address) => !string.IsNullOrWhiteSpace(address) && _host.ReadShort(address) != 0;

        public short ReadWord(string address) => _host.ReadShort(address);

        /// <summary>예약된 자동 변경 설명 (없으면 "-")</summary>
        public string PendingText
        {
            get
            {
                lock (_lock)
                {
                    if (!_pendingPassable.HasValue) return "-";
                    double remain = Math.Max(0, (_pendingAt - DateTime.Now).TotalMilliseconds);
                    return $"Passable={_pendingPassable.Value} 예정 ({remain:0}ms 후, {_pendingReason})";
                }
            }
        }

        /// <summary>Complete 펄스 측정 표시. 진행 중이면 경과 시간, 아니면 마지막 폭</summary>
        public string PulseText
        {
            get
            {
                lock (_lock)
                {
                    if (_completeRiseAt.HasValue)
                        return $"진행 중 {(DateTime.Now - _completeRiseAt.Value).TotalMilliseconds:0}ms";
                    if (_lastPulseWidthMs.HasValue)
                        return $"마지막 {_lastPulseWidthMs.Value:0}ms (±{_config.TickMs}ms, {_pulseCount}회)";
                    return "-";
                }
            }
        }

        /// <summary>전 신호 모니터 행</summary>
        public List<EmulSignalRow> ReadAllSignals()
        {
            var rows = new List<EmulSignalRow>();

            void Add(string name, string address, string dir)
            {
                if (string.IsNullOrWhiteSpace(address))
                    return;

                short v = _host.ReadShort(address);
                rows.Add(new EmulSignalRow { Name = name, Address = address, Dir = dir, Value = v.ToString(), IsOn = v != 0 });
            }

            Add("Passable", _config.Address.Passable, "R");
            Add("Error", _config.Address.Error, "R");
            Add("Busy", _config.Address.Busy, "W");
            Add("Complete", _config.Address.Complete, "W");
            Add("AmrError", _config.Address.AmrError, "W");

            return rows;
        }

        #endregion
    }
}
