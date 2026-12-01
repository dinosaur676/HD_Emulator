using HD.Emulator.Plc.Model;
using Reactive.Bindings;
using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Threading;

namespace HD.Emulator.Plc.ViewModel
{
    /// <summary>
    /// 메인 VM. 문 추가/삭제 UI 는 두지 않고 아래 목록으로 구성을 정한다.
    ///
    /// 현장이 <b>PLC 1대에 자동문 2대</b> 구성으로 바뀌어 기본값도 그렇게 맞췄다.
    /// <b>포트가 같으면 서버(=PLC) 하나를 공유</b>하고 주소 대역만 달라진다(PlcServerHost).
    /// 문마다 포트를 다르게 주면 종전처럼 PLC 2대로 동작한다.
    ///
    /// 주소는 PLC 구현 기준 <b>문2 = 문1 + 2000</b> (2026-08-08 회신).
    ///
    /// <b>현장에 실제로 배선된 신호만 둔다.</b> `DoorMode`·`Busy` 는 설비 개조 불가로 없으므로
    /// 에뮬에도 두지 않는다 — 없는 신호를 조작하며 검증하면 실기와 다른 것을 보게 된다.
    /// HeartBeat 는 연결 단위라 DOOR-01 것 한 벌만 둔다(+2000 자리는 쓰지 않는다).
    /// </summary>
    public class MainViewModel
    {
        /// <summary>화면에 세로로 나열되는 문 패널들 (PLC 구분 없이 평면)</summary>
        public ObservableCollection<DoorEmulatorViewModel> Doors { get; } = new();

        private readonly PlcServerHost _host;
        private readonly PlcEmulatorConfig _plc;
        private readonly DispatcherTimer _stateTimer;

        /// <summary>리슨 IP 입력값 (서버 정지 중에만 수정). IPv4 → IPv4 전체, localhost·IPv6 → IPv6 전체로 리슨</summary>
        public ReactiveProperty<string> IpText { get; }

        /// <summary>리슨 포트 입력값 (서버 정지 중에만 수정 가능)</summary>
        public ReactiveProperty<string> PortText { get; }

        /// <summary>IP·포트 입력이 모두 유효한가. false 면 서버 시작이 막힌다.</summary>
        public ReactiveProperty<bool> PortValid { get; }

        /// <summary>서버가 정지 상태라 IP·포트를 바꿀 수 있는가</summary>
        public ReactiveProperty<bool> PortEditable { get; }

        /// <summary>입력 옆 안내/오류 문구</summary>
        public ReactiveProperty<string> PortMessage { get; }

        /// <summary>상단 공통 버튼 문구 (서버 시작 ↔ 서버 중지)</summary>
        public ReactiveProperty<string> ToggleText { get; }

        /// <summary>서버 상태 문구 (정지 / 리슨 IPv4 :3001 …)</summary>
        public ReactiveProperty<string> ServerStatus { get; }

        /// <summary>접속 커넥터 수</summary>
        public ReactiveProperty<int> OnlineCount { get; }

        public bool IsRunning => _host.IsRunning;

                public MainViewModel()
        {
            var plc = new PlcEmulatorConfig
            {
                Name = "DOOR-PLC-01",
                Ip = "127.0.0.1",
                Port = 3001,

                // 연결 단위 — PLC 에 한 벌
                PlcHeartBeat = "D1001",
                McsHeartBeat = "D2002",

                DoorList =
                {
                    new DoorEmulatorConfig
                    {
                        Name = "DOOR-01",
                        Address = new DoorAddressMap
                        {
                            DoorStatus = "D1000",
                            DoorUp = "D2000",
                            DoorDown = "D2001",

                            // 현장 미배선 (설비 개조 불가) — 빈 값이면 해당 기능을 건너뛴다.
                            // 신호가 제공되는 사이트에서는 여기에 주소를 넣으면 그대로 살아난다.
                            DoorMode = "",
                            Busy = "",
                        },
                    },
                    new DoorEmulatorConfig
                    {
                        Name = "DOOR-02",
                        Address = new DoorAddressMap
                        {
                            DoorStatus = "D3000",   // D1000 + 2000
                            DoorUp = "D4000",       // D2000 + 2000
                            DoorDown = "D4001",     // D2001 + 2000
                            DoorMode = "",
                            Busy = "",
                        },
                    },
                },

                // Conveyor 포트 — 자동문과 같은 PLC(같은 서버·포트). 주소는 커넥터 기본 CV-01 과 동일
                // (Conveyor_PLC_포트_핸드셰이크_시퀀스_v0.2). Busy 는 커넥터가 같은 주소를 되읽는다.
                ConveyorList =
                {
                    new ConveyorPortEmulatorConfig
                    {
                        Name = "CV-01",
                        Address = new ConveyorAddressMap
                        {
                            Passable = "D1010",
                            Error = "D1011",
                            Busy = "D2010",
                            Complete = "D2011",
                            AmrError = "D2012",
                        },
                    },
                },
            };

            _plc = plc;
            _host = new PlcServerHost(plc);

            // IP·포트 입력 — 유효하면 즉시 config 에 반영한다. 서버는 Acquire 시점의 config 로 리슨한다.
            IpText = new ReactiveProperty<string>(plc.Ip);
            PortText = new ReactiveProperty<string>(plc.Port.ToString());
            PortValid = new ReactiveProperty<bool>(true);
            PortEditable = new ReactiveProperty<bool>(true);
            PortMessage = new ReactiveProperty<string>("");
            ToggleText = new ReactiveProperty<string>("서버 시작");
            ServerStatus = new ReactiveProperty<string>("정지");
            OnlineCount = new ReactiveProperty<int>(0);
            IpText.Subscribe(_ => Validate());
            PortText.Subscribe(_ => Validate());

            foreach (var door in plc.DoorList)
                Doors.Add(new DoorEmulatorViewModel(_host, door, PortValid));

            foreach (var port in plc.ConveyorList)
                Conveyors.Add(new ConveyorEmulatorViewModel(_host, port, PortValid));

            // 서버(공유) 기동 여부 감시 — 기동 중엔 IP·포트 입력을 잠근다.
            _stateTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
            _stateTimer.Tick += (_, _) =>
            {
                bool running = _host.IsRunning;
                PortEditable.Value = !running;
                ToggleText.Value = running ? "서버 중지" : "서버 시작";
                ServerStatus.Value = running ? $"리슨 {(_host.UseIPv6 ? "IPv6(::)" : "IPv4(0.0.0.0)")} :{_host.Port}" : "정지";
                OnlineCount.Value = _host.OnlineCount;
            };
            _stateTimer.Start();
        }

        /// <summary>IP·포트 검증 + config 반영. IP 는 이 PC 의 주소 · localhost · 0.0.0.0 · :: 만 허용</summary>
        private void Validate()
        {
            if (IpText == null || PortText == null) return;
            string ip = (IpText.Value ?? "").Trim();
            if (!ushort.TryParse((PortText.Value ?? "").Trim(), out var port) || port == 0)
            {
                PortValid.Value = false;
                PortMessage.Value = "포트는 1 ~ 65535 사이 숫자";
                return;
            }
            if (!PlcListenAddress.TryResolve(ip, out bool ipv6, out string error))
            {
                PortValid.Value = false;
                PortMessage.Value = error;
                return;
            }
            _plc.Ip = ip;
            _plc.Port = port;
            _host.UseIPv6 = ipv6;
            PortValid.Value = true;
            PortMessage.Value = ipv6
                ? "IPv6 로 리슨 — 커넥터 PLC 주소가 localhost·::1 일 때"
                : "IPv4 로 리슨 — 커넥터 PLC 주소가 127.0.0.1·IPv4 일 때";
        }

        /// <summary>상단 공통 버튼 — 모든 문·Conveyor 패널의 서버를 함께 켜고 끈다(서버는 하나를 공유)</summary>
        public void ToggleServer()
        {
            if (_host.IsRunning) StopServer();
            else StartServer();
        }

        public void StartServer()
        {
            if (_host.IsRunning || !PortValid.Value) return;
            foreach (var d in Doors) if (d.StartCommand.CanExecute()) d.StartCommand.Execute();
            foreach (var c in Conveyors) if (c.StartCommand.CanExecute()) c.StartCommand.Execute();
        }

        public void StopServer()
        {
            foreach (var d in Doors) if (d.StopCommand.CanExecute()) d.StopCommand.Execute();
            foreach (var c in Conveyors) if (c.StopCommand.CanExecute()) c.StopCommand.Execute();
        }

        public void Dispose()
        {
            _stateTimer.Stop();
            StopServer();
            foreach (var d in Doors) d.Dispose();
            foreach (var c in Conveyors) c.Dispose();
        }

        /// <summary>Conveyor 포트 패널들 (문 패널 아래에 나열)</summary>
        public ObservableCollection<ConveyorEmulatorViewModel> Conveyors { get; } = new();
    }
}
