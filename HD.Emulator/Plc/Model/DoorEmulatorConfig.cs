using System.Collections.Generic;

namespace HD.Emulator.Plc.Model
{
    /// <summary>
    /// 자동문 물리 상태. 값 코드는 커넥터 DoorDefine.EDoorState 와 정합(0/1/2/3/9).
    /// (Connector: LGACS.Connector.Server.HD.ULSAN.Data.Door.EDoorState)
    /// </summary>
    public enum EDoorState
    {
        Closed = 0,
        Open = 1,
        Opening = 2,
        Closing = 3,
        Error = 9,
    }

    /// <summary>
    /// 자동문 운전 모드. 값 코드는 커넥터 DoorDefine.EDoorMode 와 정합(0=Manual / 1=Auto).
    /// </summary>
    public enum EDoorMode
    {
        Manual = 0,
        Auto = 1,
    }

    /// <summary>
    /// PLC 신호 주소맵 (주소맵 v0.2 — 7신호).
    /// 실제 커넥터 config(PlcConfig.xml AddressList)의 Address 와 반드시 동일한 문자열로
    /// 맞춰야 통신이 성립한다(같은 주소 = 같은 레지스터).
    ///
    /// 전 신호를 D(워드) 디바이스에 <b>신호 1개당 워드 1개</b>로 할당한다.
    /// 비트 디바이스로 정의하면 PLC 측이 한 워드에 16개 신호를 비트로 몰아넣기 쉽고,
    /// 그러면 비트 마스킹 + read-modify-write 가 필요해져 양방향 동시 조작 구간에서 경합이 생긴다.
    /// 불리언 신호는 0=OFF / 1=ON 으로 싣는다.
    ///
    /// 커넥터의 BusyReadback 은 Busy 와 같은 주소를 읽기 방향으로 한 번 더 등록한 것이라
    /// 여기에는 별도 항목이 없다.
    /// </summary>
    public class DoorAddressMap
    {
        // MCS → PLC. 에뮬(서버)은 이 주소를 Read 하여 커넥터가 쓴 값을 확인한다.
        /// <summary>열림 요청 (Word 0/1). 커넥터는 완료까지 1을 유지한다.</summary>
        public string DoorUp { get; set; } = "";
        /// <summary>닫힘 요청 (Word 0/1). 커넥터는 완료까지 1을 유지한다.</summary>
        public string DoorDown { get; set; } = "";
        /// <summary>AMR 통과중 인터락 (Word 0/1). 1이면 닫지 않는다. 미배선이면 빈 값.</summary>
        public string Busy { get; set; } = "";

        // PLC → MCS. 에뮬(서버)이 이 주소에 Write 하면 커넥터가 Read 한다.
        /// <summary>문 상태 (Word, 0닫힘 1열림 2열리는중 3닫히는중 9고장)</summary>
        public string DoorStatus { get; set; } = "";
        /// <summary>운전 모드 (Word, 0=Manual / 1=Auto). 미배선이면 빈 값 → Auto 로 본다.</summary>
        public string DoorMode { get; set; } = "";
    }

    /// <summary>
    /// 자동문용 PLC 1대 에뮬 설정 = <b>McBinary TCP 서버 1대</b>.
    ///
    /// 실 설비가 PLC 1대에 자동문 여러 대를 무는 구성이라 문 목록을 안에 둔다.
    /// HeartBeat 는 연결 단위라 여기에 한 벌만 둔다 — 문마다 두면 커넥터가 양쪽을
    /// 각각 토글해야 하고 얻는 것이 없다.
    /// </summary>
    public class PlcEmulatorConfig
    {
        /// <summary>PLC 이름 (표시·로그용)</summary>
        public string Name { get; set; } = "DOOR-PLC-01";

        /// <summary>표시용 IP (실제 리슨은 로컬 모든 인터페이스). 커넥터가 이 IP:Port 로 접속.</summary>
        public string Ip { get; set; } = "127.0.0.1";

        /// <summary>McBinary 서버 리슨 포트</summary>
        public ushort Port { get; set; } = 5010;

        /// <summary>PLC 생존 신호 (Word, 주기 반전). 연결 단위라 PLC 에 한 벌.</summary>
        public string PlcHeartBeat { get; set; } = "D1001";

        /// <summary>MCS 생존 신호 (Word, 커넥터가 반전). 연결 단위라 PLC 에 한 벌.</summary>
        public string McsHeartBeat { get; set; } = "D2002";

        /// <summary>이 PLC 가 제어하는 자동문들</summary>
        public List<DoorEmulatorConfig> DoorList { get; set; } = new List<DoorEmulatorConfig>();

        /// <summary>같은 PLC(같은 서버·포트)에 붙은 Conveyor 포트들</summary>
        public List<ConveyorPortEmulatorConfig> ConveyorList { get; set; } = new List<ConveyorPortEmulatorConfig>();
    }

    /// <summary>
    /// Conveyor 포트 신호 주소맵 (Conveyor_PLC_포트_핸드셰이크_시퀀스_v0.2).
    /// 커넥터 PlcConfig.xml 의 ConveyorPortList/AddressList 와 같은 주소여야 한다.
    /// 커넥터의 BusyReadback 은 Busy 와 같은 주소라 여기에는 별도 항목이 없다.
    /// </summary>
    public class ConveyorAddressMap
    {
        // PLC → MCS. 에뮬이 쓴다.
        /// <summary>1=AMR 진입 가능 (Word 0/1)</summary>
        public string Passable { get; set; } = "";
        /// <summary>1=설비 이상, 새 진입 차단 (Word 0/1)</summary>
        public string Error { get; set; } = "";

        // MCS → PLC. 에뮬은 읽기만 한다. <b>Busy 주소는 에뮬이 쓰거나 초기화하지 않는다</b>(커넥터가 같은 주소를 되읽어 실측 확인).
        /// <summary>1=AMR 포트 점유</summary>
        public string Busy { get; set; } = "";
        /// <summary>1=작업 완료·이탈, 펄스</summary>
        public string Complete { get; set; } = "";
        /// <summary>1=포트 안 AMR 오류 (선택)</summary>
        public string AmrError { get; set; } = "";
    }

    /// <summary>Conveyor 포트 1개 에뮬 설정. 접속 정보는 상위 <see cref="PlcEmulatorConfig"/> 가 갖는다.</summary>
    public class ConveyorPortEmulatorConfig
    {
        /// <summary>포트 이름 (= 커넥터 PortName, 표시용)</summary>
        public string Name { get; set; } = "CV-01";

        public ConveyorAddressMap Address { get; set; } = new ConveyorAddressMap();

        /// <summary>신호 감시 주기 (ms). Complete 펄스 폭 측정 해상도이기도 하다.</summary>
        public int TickMs { get; set; } = 20;

        /// <summary>Busy=1 감지 → Passable=0 까지의 지연 (ms). 설비의 정상 응답을 흉내낸다.</summary>
        public int ReactionDelayMs { get; set; } = 300;

        /// <summary>Complete 1→0 하강 → Passable=1 까지의 지연 (ms). 다음 AMR 받을 준비 시간.</summary>
        public int ReadyDelayMs { get; set; } = 2000;

        /// <summary>Complete=9(초기화 요청) 감지 → Passable=9(초기화 완료 응답)까지의 지연 (ms). 사양 v0.3</summary>
        public int ResetAckDelayMs { get; set; } = 1500;
    }

    /// <summary>
    /// 자동문 1대 에뮬 설정. 접속 정보는 상위 <see cref="PlcEmulatorConfig"/> 가 갖는다.
    /// </summary>
    public class DoorEmulatorConfig
    {
        /// <summary>문 이름(= 커넥터 DoorName, 표시용)</summary>
        public string Name { get; set; } = "DOOR-01";

        /// <summary>이 문의 신호 주소맵</summary>
        public DoorAddressMap Address { get; set; } = new DoorAddressMap();

        // ── 자동문 동작 시뮬 타이밍 ──

        /// <summary>시퀀스 진행 tick 주기 (ms)</summary>
        public int TickMs { get; set; } = 100;

        /// <summary>
        /// 요청 감지 → 구동 시작까지의 반응 지연 (ms).
        /// 실제 PLC 의 스캔 지연을 흉내내, 커넥터가 요청을 유지하는 경로를 실제로 태운다.
        /// </summary>
        public int ReactionDelayMs { get; set; } = 200;

        /// <summary>열림 구동 소요 시간 (ms). 이 동안 DoorStatus=Opening 을 유지한다.</summary>
        public int OpenDurationMs { get; set; } = 2000;

        /// <summary>닫힘 구동 소요 시간 (ms). 이 동안 DoorStatus=Closing 을 유지한다.</summary>
        public int CloseDurationMs { get; set; } = 2000;
    }
}
