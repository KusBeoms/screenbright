# ScreenBright 기술 명세

사용법과 UI/UX 기능은 [README.md](../README.md)에 있습니다. 이 문서는 구현, 빌드, 릴리스, 보안에 관한 내용입니다.

## 구조

```
src/ScreenBright.Core    UI 없는 로직
  Ddc/                   DDC/CI 모니터 제어 (dxva2), 모니터 열거(왼쪽부터 정렬)
  BrightnessLevels.cs    50단계 눈금, 원시값 변환, 합친 눈금(밝기+대비), 가속 단계, 주변 밝기 변환
  BrightnessHotkeys, BrightnessKeyState   단축키 유효성 검사와 키 입력 처리
  ScreenBrightSettings   settings.json 읽기/쓰기
  Log.cs                 로그 파일
  Update/Updater.cs      GitHub 릴리스 확인, 다운로드, 서명 검증, 교체
src/ScreenBright.Mcp     MCP 서버 라이브러리 (stdio)
src/ScreenBright         WPF 앱
  BrightnessController   F3/F4 상태기계, 하드웨어 적용, 카메라 자동 모드, 모니터 재검색
  BrightnessOsd          슬라이더 창 (화면마다 하나)
  TrayIcon, SettingsWindow, Theme, UpdateService, Autostart, NativeUi
  Input/                 저수준 키보드 후크, 누름 가속
  CameraBrightnessSensor 웹캠 주변 밝기 (OpenCvSharp)
  Program.cs             --mcp 면 MCP 서버, 아니면 트레이 앱
tests/ScreenBright.Tests xUnit 테스트
Directory.Build.props    버전과 공통 빌드 설정
```

## 구현 메모

- **밝기**: DDC/CI(VESA MCCS)로 0~100%를 50단계(2%씩)로 나눠 조절하며, 모니터별 min/max 범위를 자동으로 맞춥니다. 모니터 목록은 열거할 때 한 번 읽어 둔 범위를 써서, 키 입력마다 읽기와 쓰기를 짝지어 하지 않습니다.
- **가속**: F3/F4를 0.2초 이상 누르고 있으면 반복 입력이 시작되고, 250ms마다 1단계씩 늘어 최대 5단계까지 가속됩니다. 짧은 탭은 항상 정확히 1단계만 이동합니다 (`BrightnessLevels.AcceleratedStep`).
- **대비**: 밝기가 0인 상태에서 F3을 한 번 더 누르면 대비(VCP 0x12)로 넘어갑니다. 슬라이더 최대치(50단계)는 모니터 실제 대비의 `contrastCeilingPercent`(기본 70)에 매핑됩니다. 대비 조절 중에는 밝기 0, 밝기 조절 중에는 대비를 설정된 최대값으로 항상 함께 하드웨어에 전송해 두 값이 어긋나지 않게 합니다.
- **합친 눈금**: 밝기와 대비를 한 눈금으로 이어 붙입니다. Max..2*Max는 밝기, 그 아래는 밝기 0에서 대비가 이어받습니다 (`Combined`, `Split`). 카메라 자동 모드와 수동 조작이 같은 눈금을 씁니다.
- **화면 끄기 / 켜기**: 대비가 최저(1단계)일 때 F3을 0.2초 이상 누르면 DDC/CI 전원 명령 VCP 0xD6=0x05(hard off)를 보냅니다. F4를 누르면 켜기(0xD6=0x01)를 먼저 보냅니다. **0x04(DPMS식 끄기)는 쓰지 않습니다.** SKG V32Q-75는 0x04를 받고 약 2초 뒤 입력 신호가 계속 들어오는 것을 감지해 스스로 켜졌고, 0x02와 0x03은 무시했으며, 0x05만 신호와 관계없이 꺼진 채 유지됐습니다 (웹캠으로 화면 밝기를 1초마다 재서 확인). 이 모니터는 명령 뒤에 0xD6을 읽어도 항상 1을 돌려줘서 DDC로는 전원 상태를 알 수 없습니다. 화면을 끈 동안(`_monitorsAsleep`)에는 워치독, 시작 재시도, 키 유휴 재검색을 모두 건너뜁니다. 절전 중에는 응답이 없고, DDC 통신만으로 깨어나는 모니터도 있기 때문입니다. PC 절전 복귀(`PowerModes.Resume`)에서만 이 상태를 풀고 다시 검색합니다. 후크는 F3/F4 누름과 뗌마다 키 코드, 스캔 코드, 주입 여부(`LLKHF_INJECTED`)를 로그에 남깁니다.
- **입력 처리**: 밝기 키(기본 F3/F4)를 저수준 키보드 후크(WH_KEYBOARD_LL)로 전역 캡처합니다. `BrightnessKeyState`는 첫 누름에서 확장 키 플래그(`LLKHF_EXTENDED`)가 있거나 대체 Fn이 눌려 있으면 밝기 키를 그대로 통과시킵니다. 이 플래그는 Fn 자체를 뜻하지 않으며 펌웨어가 소비한 조합은 후크에 오지 않습니다. 대체 Fn 자체는 후크가 소비합니다. 자동 반복과 뗌은 첫 누름 때의 결정을 따르므로 Fn을 먼저 떼거나 설정을 저장해도 밝기 반복 타이머가 남지 않습니다.
- **단축키 설정**: `settings.json`의 `hotkeys` 기본값은 `{"decrease":"F3","increase":"F4","fn":"None"}`입니다. 밝기 키는 F1~F24, 대체 Fn은 `BrightnessHotkeys.FnKeys`에 등록된 키 중에서 고릅니다. 중복이나 미지원 값은 저장 창에서 거부하고, 파일에서 읽으면 단축키만 기본값으로 복구합니다. 저장하면 UI 스레드가 불변 설정 객체를 교체하고 후크 스레드는 다음 누름부터 새 설정을 읽습니다.
- **후크 스레드**: 후크는 전용 스레드("Keyboard hook", 자체 `GetMessage` 루프)에 걸려 있고, 후크 함수는 키를 삼킬지 정한 뒤 로그와 `KeyChanged` 를 `Dispatcher.BeginInvoke` 로 UI 스레드에 넘기기만 합니다. 그래서 UI 스레드가 DDC 통신이나 OSD 창 재생성으로 바빠도 후크는 바로 답합니다. Windows 는 `LowLevelHooksTimeout` 안에 답하지 못한 저수준 후크를 알림 없이 떼어 내고, 나중에 설치된 다른 프로그램(게임)의 후크는 우리보다 먼저 불려 키를 삼킬 수 있습니다. 둘 다 "후크가 다시는 불리지 않음"으로만 보이므로 후크 스레드가 5초마다 새 후크를 건 뒤 이전 것을 뗍니다 (틈 없이, 그리고 늘 체인 맨 앞). 실제로 RDR2 실행 중 디스플레이 변경이 몰린 뒤 F3/F4 가 전혀 오지 않았고, 앱을 다시 켜 후크를 새로 걸면 게임이 앞에 있어도 바로 들어왔습니다. 재검색은 `Task.Run` 으로 열거와 밝기 읽기를 모두 백그라운드에서 하고 결과만 UI 스레드로 돌려받습니다.
- **모니터 재검색**: 시작 때 0개면 1.5초 간격 5회, 10초 주기 워치독(응답하는 모니터가 없을 때), PC 절전 복귀, 마지막 키 입력 후 10초 넘게 지나 다시 누를 때. 결과 모니터 구성이 같으면 새로 연 핸들만 닫고 진행 중인 상태는 건드리지 않습니다. 키 유휴 중에는 워치독이 실제 밝기를 읽어 와서 모니터 버튼이나 MCP로 바꾼 값을 따라갑니다.
- **켠 직후 복구**: hard off에서 돌아온 모니터는 DDC/CI 핸들이 새로 만들어지고, 켜기 명령 뒤 약 2초(측정: 1.9초, 중간에 한 대만 검색되기도 함) 동안 읽기와 쓰기가 모두 실패합니다. 이전 핸들로 보낸 명령은 버려집니다. 그래서 켜기 명령을 보낸 직후(`StartRecovery("after wake")`), 그리고 밝기 명령을 모니터가 거부했을 때(`brightness command refused`, 5초 쿨다운)에 0.5초 간격으로 최대 30번 다시 검색해서, 이전 모니터 수 이상이 검색되고 모두 밝기를 읽을 수 있으면 핸들을 바꾸고 현재 밝기와 대비를 한 번 더 보냅니다. 대비 명령의 거부는 트리거로 쓰지 않습니다(대비를 지원하지 않는 모니터가 있음).
- **슬라이더(OSD)**: 창은 레이어드 창(`AllowsTransparency`) 대신 DWM 프레임 확장(`NativeUi.MakeGpuTransparent`)으로 투명하게 하고, 안쪽 둥근 패널만 페이드합니다. 값 이동은 `CompositionTarget.Rendering` 에서 시간 기반 보간(15ms당 0.35)이라 주사율과 관계없이 같은 속도입니다. 앱은 시스템 DPI 인식(매니페스트 없음)이라 모든 창이 한 배율을 씁니다. 화면 구성이 바뀌면(`DisplaySettingsChanged`) 창을 다시 만듭니다. SystemEvents 는 다른 스레드에서 올 수 있어 `Dispatcher` 로 넘깁니다.
- **카메라 자동 모드**: 2초마다 프레임 평균 밝기를 합친 눈금(1..100)으로 바꿉니다. 목표와 2단계 이상 다른 상태가 3초 이상 이어질 때만 새 목표를 정하고, 60ms마다 한 단계씩 이동합니다. F3/F4를 직접 누르면 꺼지고 설정(`autoBrightness`)에도 반영됩니다.
- **설정**: `%APPDATA%\ScreenBright\settings.json` (camelCase). 없으면 기본값으로 만들고, 깨진 파일은 덮어쓰지 않고 기본값으로 동작합니다. `contrastCeilingPercent` 는 50~100으로 맞춥니다. `launchAtStartup` 은 `HKCU\...\Run\ScreenBright` 를 실행 중인 exe 경로로 맞춥니다.
- **로그**: `%LOCALAPPDATA%\ScreenBright\screenbright.log`, 1MB가 넘으면 새로 시작합니다. 화면 구성 변경, 전원 모드, 재검색, 절전/켜기 명령과 그 요청 원인(F3 길게/F4/트레이 메뉴)을 남깁니다. 단위 테스트 중 "깨진 설정 파일" 시험이 이 로그에 오류 한 줄을 남깁니다.
- **단일 인스턴스**: 뮤텍스 `Local\ScreenBright.SingleInstance`. 업데이트 직후(`--updated <이전 exe>`)에는 이전 프로세스가 끝나기를 20초까지 기다립니다.

## 빌드

```powershell
dotnet build -c Release
dotnet run -c Release --project src\ScreenBright
dotnet test -c Release
.\publish.bat      # 테스트 후 dist\ScreenBright.exe 단일 파일, 서명, dist\ScreenBright_v<버전>.zip
.\install.ps1      # dist\ScreenBright.exe 를 %LOCALAPPDATA%\Programs\ScreenBright 에 설치하고 실행
```

단일 파일은 프레임워크 의존(`--self-contained false`)이며 OpenCV 네이티브 DLL을 안에 넣습니다(`IncludeNativeLibrariesForSelfExtract`). 실행하려면 .NET 8 데스크톱 런타임이 필요합니다. 설치 폴더는 사용자 쓰기 가능이어야 업데이터가 권한 상승 없이 exe를 바꿉니다.

## 업데이트

확인 주기: 시작 30초 뒤와 6시간마다(`autoUpdate` 가 켜져 있을 때), 그리고 트레이 메뉴의 "업데이트 확인". `settings.json` 의 `updateRepository` 의 최신 릴리스를 봅니다. 설치는 다음 순서로 진행됩니다.

1. 릴리스의 `ScreenBright_v1.1.8.zip` 같은 zip을 받습니다 (`github.com` 의 https 주소만).
2. zip 안의 `ScreenBright.exe` 가 **릴리스 키로 서명되었는지** `ScreenBright.exe.sig` 로 확인합니다(ECDSA P-256, SHA-256). 없거나 맞지 않으면 설치하지 않습니다.
3. exe의 제품명이 `ScreenBright` 이고 안의 버전이 지금보다 새로운지 확인합니다. 태그만 바꿔 예전 빌드를 올리는 식의 되돌리기를 막습니다.
4. 마지막 F3/F4 입력 후 3초가 지나면 실행 중인 exe를 `.old-<guid>` 로 이름 바꾸고(실행 중에도 가능) 새 exe를 제자리에 둔 뒤 `--updated <이전 exe>` 로 실행합니다. 새 버전이 실행되지 않으면 원래 파일로 되돌립니다. 새 버전은 이전 파일과 남은 `.old*`, `.new` 를 지웁니다.

개발 빌드(`Assembly.Location` 이 비어 있지 않음)는 업데이트하지 않습니다.

### 릴리스 올리는 법

1. `Directory.Build.props` 의 버전을 확인하고 `publish.bat` 을 실행합니다. `dist\ScreenBright_v<버전>.zip` 이 만들어집니다.
2. GitHub에서 태그 `v<버전>` 으로 릴리스를 만들고 zip을 첨부합니다. 본문에는 `RELEASE.md` 의 해당 버전 절을 붙여 넣습니다. 파일 이름은 `ScreenBright_v버전.zip` 형식이어야 합니다. 초안과 사전 릴리스는 업데이트 대상에서 빠집니다.

### 서명 키

- Quicklight 와 같은 키를 씁니다. 비밀 키는 `%USERPROFILE%\.quicklight\update-signing-key.pem` 에 있고(다른 곳은 환경 변수 `QUICKLIGHT_SIGNING_KEY`), 저장소에는 들어가지 않습니다.
- **이 파일을 안전한 곳에 백업하십시오.** 잃어버리면 이미 설치된 ScreenBright 와 Quicklight 가 모두 이후 업데이트를 받지 못합니다.
- 공개 키는 `src\ScreenBright.Core\Update\Updater.cs` 에 있습니다. `tools\sign-release.ps1` 이 서명 전에 이 공개 키로 검증해서, 키가 맞지 않으면 패키징을 멈춥니다.

## MCP 서버

`ScreenBright.exe --mcp` 는 stdio MCP 서버입니다 (프로토콜 2025-06-18, 2025-03-26, 2024-11-05). 트레이 앱과 같은 exe이며 따로 동작합니다. 한 줄에 JSON-RPC 메시지 하나이고, 요청은 동시에 처리하므로 응답 순서는 요청 순서와 다를 수 있습니다. 각 도구 호출은 상태를 갖지 않습니다: 모니터를 열어(`GetPhysicalMonitors`) 작업하고 곧바로 닫습니다. 모니터 번호는 열거한 뒤 왼쪽 위치(`Left`)로 정렬한 순서입니다. 잘못된 인자(범위 밖 퍼센트, 틀린 JSON 형식, 없는 모니터 번호)는 오류 응답이 아니라 `isError: true` 도구 결과로 돌려줍니다. 인자 검사는 하드웨어에 닿기 전에 끝냅니다. `read_log` 는 로그 파일을 공유 모드로 열어(앱이 쓰는 중에도 읽힘) 마지막 N줄을 돌려줍니다. `--read-only` 면 제어 도구(`set_*`, `monitor_power`)는 목록에도 없고 호출하면 알 수 없는 도구 오류입니다. 단위 테스트(`McpServerTests`)는 하드웨어를 건드리지 않는 경우만 다룹니다.
