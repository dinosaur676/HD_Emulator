using LGACS.Plc.Model;
using LGACS.Plc.Model.Server;
using System;
using System.Collections.Generic;
using System.Threading;

namespace HD.Emulator.Plc.Model
{
    /// <summary>
    /// McBinary(TCP) 서버 1대 = PLC 1대. <b>여러 자동문이 이 서버 하나를 공유한다.</b>
    ///
    /// 실 설비가 PLC 1대에 자동문 2대를 물리는 구성으로 바뀌면서, 커넥터도
    /// "문 1대 = 연결 1개" 에서 "엔드포인트 1개 = 연결 1개" 로 바뀌었다.
    /// 에뮬이 문마다 포트를 따로 열면 그 구성을 재현하지 못해 여기서도 같은 형태로 나눈다.
    ///
    /// 나뉘는 기준은 커넥터와 같다.
    ///   연결 단위 : HeartBeat (PlcHeartBeat 송신 · McsHeartBeat 수신)
    ///   문 단위   : DoorStatus / DoorMode / DoorUp / DoorDown / Busy
    ///
    /// D 메모리는 서버 하나가 통째로 갖고 있으므로, 문마다 주소 대역만 다르면 그대로 공존한다.
    /// </summary>
    public sealed class PlcServerHost
    {
        private readonly PlcEmulatorConfig _config;
        private readonly ServerPLC _server;
        private readonly object _ioLock = new object();
        private readonly object _stateLock = new object();

        private Timer? _heartbeatTimer;
        private short _plcHeartBeat;

        /// <summary>이 서버를 쓰는 문 중 기동한 개수. 0 이 되면 서버를 내린다.</summary>
        private int _running;

        public PlcServerHost(PlcEmulatorConfig config)
        {
            _config = config;
            _server = ServerPLC.Create(config.Name, EPlcType.McBinary)
                      ?? throw new InvalidOperationException("ServerPLC.Create(McBinary) returned null");
        }

        public PlcEmulatorConfig Config => _config;

        public ushort Port => _config.Port;

        /// <summary>PLC 이름 — 로그 표시용</summary>
        public string DisplayName => _config.Name;

        /// <summary>연결 단위 HeartBeat 주소 (PLC 에 한 벌)</summary>
        public string PlcHeartBeatAddress => _config.PlcHeartBeat ?? string.Empty;

        public string McsHeartBeatAddress => _config.McsHeartBeat ?? string.Empty;

        public bool IsRunning { get { lock (_stateLock) return _running > 0; } }

        /// <summary>true 면 IPv6 전체(::)로, false 면 IPv4 전체(0.0.0.0)로 리슨. 서버 시작 시점에 적용된다.</summary>
        public bool UseIPv6 { get; set; }

        /// <summary>에뮬이 송신 중인 PlcHeartBeat 값</summary>
        public short PlcHeartBeat => _plcHeartBeat;

        public int OnlineCount
        {
            get
            {
                if (!IsRunning) return 0;
                try { return _server.OnlineCount; }
                catch { return 0; }
            }
        }

        /// <summary>문 하나가 기동을 요청한다. 첫 요청에만 실제로 리슨을 시작한다.</summary>
        public void Acquire()
        {
            lock (_stateLock)
            {
                _running++;
                if (_running > 1)
                    return;
            }

            // HSL 서버는 IPv4·IPv6 를 동시에 받지 못한다 — 시작 직전에 고른다(PlcListenAddress 참고)
            _server.DeviceServer.EnableIPv6 = UseIPv6;
            _server.StartServer(Port);

            _plcHeartBeat = 0;
            WriteShort(PlcHeartBeatAddress, _plcHeartBeat);
            _heartbeatTimer = new Timer(_ => TickHeartbeat(), null, 1000, 1000);

            DoorEmulHub.Log("SERVER", $"[{DisplayName}] 서버 시작 - {(UseIPv6 ? "IPv6(::)" : "IPv4(0.0.0.0)")}:{Port}"
                                    + (string.IsNullOrWhiteSpace(PlcHeartBeatAddress)
                                       ? "  ※PlcHeartBeat 주소 없음 - 송신 안 함" : ""));
        }

        /// <summary>문 하나가 정지를 요청한다. 마지막 문이 내려갈 때만 서버를 닫는다.</summary>
        public void Release()
        {
            lock (_stateLock)
            {
                if (_running == 0)
                    return;

                _running--;
                if (_running > 0)
                    return;
            }

            _heartbeatTimer?.Dispose();
            _heartbeatTimer = null;

            try { _server.StopServer(); }
            catch (Exception ex) { DoorEmulHub.Log("SERVER", $"[{DisplayName}] 서버 중지 예외: {ex.Message}"); }

            DoorEmulHub.Log("SERVER", $"[{DisplayName}] 서버 중지");
        }

        // PlcHeartBeat 를 1초마다 0↔1 로 반전. Core 의 ALive 처리와 같은 토글 방식이다.
        private void TickHeartbeat()
        {
            _plcHeartBeat = _plcHeartBeat == 0 ? (short)1 : (short)0;
            WriteShort(PlcHeartBeatAddress, _plcHeartBeat);
        }

        #region 레지스터 R/W — 문들이 공유하는 D 메모리

        public void WriteShort(string address, short value)
        {
            if (string.IsNullOrWhiteSpace(address))
                return;

            try { lock (_ioLock) _server.WriteShort(address, value); }
            catch (Exception ex) { DoorEmulHub.Log("ERROR", $"[{DisplayName}] WriteWord({address}) 실패: {ex.Message}"); }
        }

        public short ReadShort(string address)
        {
            if (string.IsNullOrWhiteSpace(address))
                return 0;

            try { lock (_ioLock) return _server.ReadShort(address); }
            catch { return 0; }
        }

        #endregion
    }
}
