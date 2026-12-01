# HD.ULSAN 통합 에뮬레이터

MCS · PLC(자동문 · Conveyor) · Interlock 에뮬레이터를 탭 하나의 창(WPF, .NET 8)에서 관리한다.

| 탭 | 내용 | 기본 포트 |
|---|---|---|
| MCS | MCS I/F 에뮬레이터 (R 요청 송신, 리포트 수신, 오더 재현, 주기 health 조회) | 송신 대상 9000 / 리포트 수신 8080 |
| PLC | 자동문 · Conveyor PLC (McBinary 서버). IPv4 주소 입력 = IPv4 리슨, localhost · ::1 = IPv6 리슨 | 3001 |
| Interlock | 구역 주행 허가 서버 (`/LGAMR/ReqDrivingAllow`, `GetAllDrivingAllow`, `GetDrivingAllow/{zone}`) — MCS Developer `interlock-middleware.js` 와 동일 동작, IPv4·IPv6 수신 | 8580 |

- 설정(IP · 포트 · 서버 켜짐)은 창을 닫을 때 `HdEmulator.settings.json`(exe 옆)에 저장되고 다음 실행 때 복원 · 자동 시작된다.

## 빌드

LGACS 저장소의 Core 프로젝트를 참조한다. 이 저장소와 LGACS 저장소가 같은 상위 폴더에 있어야 한다.

```
D:\HD_EMUL   (이 저장소)
D:\LGACS     (LGACS 저장소 — LGACS.Core, packages\HslCommunication)
```

```
dotnet build HD.Emulator\HD.Emulator.csproj -c Release
```
