# Aurum

**Au(금, 79)** — Oracle 시절 쓰던 Benthic **Golden** 의 후계자.
**PostgreSQL · Oracle · SQLite** 를 지원하는 데스크톱 DB 쿼리 툴로, Golden 의
가벼움·키맵·세션 모델을 그대로 유지하면서 DataGrip 의 "스키마를 아는" 기능
(introspection 캐시 · SQL 검증 · Explain Plan 시각화 · ERD · Schema Diff)을 얹었다.
.NET 10 + Avalonia 12 (Windows · macOS · Linux), 외부 라이브러리 최소.

| 라이트 (기본, Golden 배색) | 다크 |
|---|---|
| ![main light](docs/img/main-light.png) | ![main dark](docs/img/main-dark.png) |

## 주요 기능

**쿼리 실행 (Golden 파리티 완료)**
- **F9** 커서 문장 실행 · **F5/Shift+Enter** 스크립트(커서부터 끝까지) · Cancel
- 공유 세션 모델 + 전용 세션 탭(Ctrl+Shift+T), 수동 커밋 기본(Ctrl+F5/F6),
  Tx Isolation 툴바
- **SSH 터널** — 점프(bastion) 호스트를 거쳐 접속. 비밀번호 · 개인키 · **ssh-agent/Pageant** ·
  **`~/.ssh/config`** 인증, **ProxyJump 다단 경유**, **호스트 키 확인**(known_hosts 대조 +
  지문 확인 창), 여러 접속이 나눠 쓰는 **이름 붙인 설정**, 대상마다 터널 하나를 재사용
  (PG · Oracle · MongoDB)
- 실행 즉시 전체 fetch(5만 행 안전 상한) 또는 점진 fetch — 결과는
  DataGrid / Text / Log 3종 보기(F12), 결과 스냅샷을 새 창에 고정(Pin)
- **Run and Edit(F11)** — 그리드에서 셀 수정·행 추가·삭제 → ✓ Post 후 Commit/Rollback (Golden EditMode)
- 내보내기: CSV(COPY) · TSV · INSERT · **xlsx**(외부 라이브러리 없이 10만 행 ≈ 0.2초)
- **CSV/TSV Import** — 헤더 매핑, 전량 성공 아니면 전량 롤백
- Favorites(앱 내 쿼리 저장) · **Query History 조회 창**(시각·검색) · 워크스페이스

**스키마를 아는 에디터**
- 자동완성(테이블·컬럼·별칭 해석, 3개 DB 공통) — introspection 캐시로 접속 왕복 없음.
  호출 방식은 Options 에서 자동 / Ctrl+Space 로만(Golden 방식) / 끄기 중에 고른다
- **SQL Builder** — 테이블을 골라 SELECT 조립. 여러 테이블 **JOIN**(FK 에서 ON 자동 채움),
  집계 + GROUP BY, distinct, 미리보기 후 에디터 삽입
- **SQL 검증** — 없는 테이블/컬럼에 빨간 물결 밑줄 + 툴팁 (실행 전에 오타를 잡는다)
- **Explain Plan 시각화** — 노드별 self 비용 막대·%·행수 예측 오차 배지 (PG)

![explain plan](docs/img/explain-plan.png)

**스키마 도구 (읽기 전용 — DDL 을 만들지 않는다)**
- **ERD** (Tools > Diagram) — FK 관계·카디널리티 추론, Focus(선택+N홉), PNG 저장
- **Schema Diff** — 표준 스키마 스냅샷(JSON)과 현재 접속을 비교. 패치 누락·드리프트 탐지
- Object Browser(F8) · describe(Ctrl+D) · Session Monitor · 스키마 버전 pill

**AI 연동 (MCP)**
- **Claude Code 가 실행 중인 Aurum 을 조작** — 스키마 조회 → 에디터에 SQL → 실행 → 결과 읽기를
  화면에 보이는 그대로 수행 (Tools > MCP Server). 단순 SELECT 외 문장과 COMMIT·ROLLBACK 은 매번 승인 창,
  localhost 전용 + Bearer 토큰, 감사 로그. 연결 방법은 **[MCP 연결 가이드](docs/MCP_GUIDE.md)**
- **Ask Claude 패널 (View > Ask Claude, Alt+2)** — Aurum 오른쪽 패널에서 자연어로 묻는다.
  설치된 **Claude Code 를 띄워 쓰므로 API 키가 필요 없다** (Claude Code 에 로그인한 계정으로 동작).
  탭이 둘이고 대화가 서로 따로다. **SQL 작성** 탭: 스키마를 보고 SQL 을 Claude 탭 에디터에 넣어 준다
  (실행은 하지 않는다 — 직접 F9). **데이터 질문** 탭: 직접 실행하고 결과를 보고 답한다 — 위 MCP 와 같은
  도구라 승인 창·감사 로그가 그대로 붙는다. 결과 값은 "결과 값 공유" 를 켰을 때만 보낸다 (기본은 컬럼·행 수만).
  Claude Code 는 탭 전용 MCP 서버(임의 포트·토큰)에만 붙고 파일·셸·웹 도구는 꺼진 채로 돈다.
  질문은 한 번에 하나만 돈다 (한 탭이 답하는 동안 다른 탭은 읽기·써 두기만).
  `~/.prismone-studio/ask.json` 에서 `ClaudePath`(자동으로 못 찾을 때) · `Model` · `Effort` 를 바꾼다

![erd](docs/img/erd.png)

**UI**
- 라이트(기본, Golden 배색) / 다크 / 시스템 테마 — **View > Dark Mode** 로 즉시 전환
- 창 위치·크기 기억, 긴 작업 진행 표시, 모든 다이얼로그 Esc 닫기

전체 사용법은 **[docs/USER_GUIDE.md](docs/USER_GUIDE.md)** 참조.

## 빠른 시작

1. **실행** — 배포본(`Aurum.app` / `Aurum.exe`)을 실행하면 로그온 창이 뜬다.
2. **접속** — Type(PostgreSQL/Oracle/SQLite) 선택, `host[:port]/database` + 계정 입력.
   접속 정보는 AES-256-GCM 으로 암호화되어 `~/.prismone-studio/` 에 저장된다.
   DB 포트가 막혀 있으면 **SSH Tunnel** 을 켜고 점프 호스트를 지정한다 (DataGrip 과 같은 방식).
3. **실행** — 에디터에 SQL 을 쓰고 **F9**. 자동완성은 `.` 입력 또는 Ctrl+Space.
4. 이후는 키맵이 곧 사용법이다:

| 키 | 동작 |
|---|---|
| Ctrl+L | 로그온 (Login List) |
| F9 / F5 | 문장 실행 / 스크립트 실행 |
| Ctrl+F5 / Ctrl+F6 | Commit / Rollback |
| F8 | Object Browser |
| Ctrl+D | 커서 위치 테이블 describe |
| F11 | Run and Edit (그리드 편집) |
| F12 | 결과 보기 전환 (Grid/Text/Log) |
| Ctrl+End | 끝까지 fetch |
| Ctrl+↑/↓ | 히스토리 순환 (조회 창은 Tools > Query History) |
| Ctrl+Shift+F | 즐겨찾기 추가 |
| Ctrl+O / Ctrl+S | SQL 파일 열기 / 저장 |

## 위치

원래 [iap-database](https://github.com/inftai111/iap-database) repo 의 `tools/` 로
시작했고 2026-08 에 분리했다. **DB 초기 설치·패치 CLI(`iapdb`)는 iap-database 에
남아 있다** — 설계 원칙: 초기화·패치는 배포 키트(iapdb + sql/ + patches/)의 몫이고,
Aurum 은 스키마 버전에 종속되지 않는 조회·관리 도구다. 그래서 Aurum 의 스키마
도구는 전부 읽기 전용이며 동기화 DDL 을 생성하지 않는다.

## 구조

```
Aurum.sln
src/
  PrismOne.Db.Core/    # 드라이버 중립 코어: 세션·fetch·편집·export/import·카탈로그·diff·검증 (테스트 281개)
  PrismOne.Studio/     # GUI (제품명 Aurum) — 네임스페이스는 역사적 이유로 PrismOne.Studio 유지
tests/
  PrismOne.Db.Core.Tests/   # 코어 로직
  PrismOne.Studio.Tests/    # UI 계층의 순수 로직 (자동완성 위치 판정·정렬 비교자 등)
packaging/             # macOS .app · Windows 단일 exe
docs/                  # 사용법·설계 문서 (아래 문서 지도)
```

| 문서 | 내용 |
|---|---|
| [USER_GUIDE.md](docs/USER_GUIDE.md) | **사용법 전체** |
| [STATUS.md](docs/STATUS.md) | 진행 상황 · 다음 작업 (인수인계용) |
| [TOOL_COMPARISON.md](docs/TOOL_COMPARISON.md) | Golden vs DataGrip — 무엇을 취하고 버렸나 |
| [DATAGRIP_GAP.md](docs/DATAGRIP_GAP.md) | DataGrip 대비 갭과 구현 기록 |
| [MULTI_DB_PLAN.md](docs/MULTI_DB_PLAN.md) | 멀티 DB 계획 (PG/Oracle/SQLite/MongoDB) |
| [UI_POLISH.md](docs/UI_POLISH.md) | UI 로드맵 (P1 완료 · P2 진행 예정) |

## 빌드 · 배포

```bash
# .NET 10 SDK 필요
dotnet build Aurum.sln
dotnet test Aurum.sln            # 코어 + Studio 테스트 프로젝트
dotnet run --project src/PrismOne.Studio
```

배포 패키지:

```bash
sh packaging/macos/make-app.sh          # → dist/Aurum.app
```

```powershell
powershell -ExecutionPolicy Bypass -File packaging/windows/make-app.ps1
# → dist/Aurum/Aurum.exe (self-contained 단일 exe, 약 48MB)
```

> `packaging/**/*.ps1` 은 **UTF-8 BOM** 으로 저장한다. PowerShell 5.1 은 BOM 없는
> UTF-8 을 CP949 로 읽어 한글 주석이 깨지면서 스크립트 파싱이 어긋난다.

## 설치 · 자동 업데이트

배포본은 [GitHub Releases](https://github.com/HyeonGiMin/Aurum/releases/latest) 에서 받는다.

| OS | 받을 것 | 설치 |
|---|---|---|
| Windows | `Aurum-win-Setup.exe` | 실행하면 `%LocalAppData%\Aurum` 에 설치된다 (관리자 권한 없음) |
| macOS (Apple Silicon) | `Aurum-osx-arm64.dmg` | 열어서 **`Aurum.app` 을 Applications 로 끌어다 놓는다** |

**맥은 앱 하나로만 배포한다.** DMG 를 열면 `Aurum.app` 과 Applications 바로가기가 나란히 있고,
끌어다 놓으면 복사가 끝이다. 업데이터까지 번들 안에 들어 있어서 **지우려면 `Aurum.app` 을
휴지통에 넣으면 끝**이다 (설치 프로그램도, 시스템 수신 기록도, 흩어진 파일도 없다).
앱을 다른 폴더로 옮겨도 자동 업데이트는 그대로 된다.
남는 것은 업데이트 캐시(`~/Library/Caches/velopack/Aurum/`)와 접속 설정
(`~/.prismone-studio/`) 두 폴더뿐이라, 완전히 지우려면 이 둘도 함께 지운다.

> 맥에서 처음 열 때 "확인되지 않은 개발자" 경고가 뜬다 — 서명·공증을 하지 않았기 때문이다.
> **앱을 우클릭 → 열기**로 한 번 허용하면 그 뒤로는 그냥 열린다.

배포본은 **시작할 때 — 로그온 창보다 먼저 — 새 릴리즈를 확인해 팝업으로 알리고,
Update 를 누르면 내려받아 다시 시작**한다 (Velopack). 접속해서 일을 시작한 뒤에 재시작을
요구하지 않으려는 것이고, 네트워크가 느리면 4초만 기다렸다 로그온을 먼저 띄운다.
팝업은 현재→새 버전, 내려받을 용량(델타가 있으면 그만큼만), 릴리즈 노트를 보여준다.
Help > Check for Updates 로 직접 확인할 수도 있고, Options 에서 시작 시 확인을 끌 수 있다.
아래 `make-app.ps1` 로 만든 단일 exe 본은 자동 업데이트가 되지 않는다.

릴리즈 절차 — 태그를 밀면 `.github/workflows/release.yml` 이 두 플랫폼을 빌드해 Release 에 올린다:

```bash
git tag v0.4.0 && git push origin v0.4.0
```

로컬에서 Setup/업데이트 패키지를 미리 만들어 보려면:

```powershell
powershell -ExecutionPolicy Bypass -File packaging/velopack/pack.ps1 -Version 0.4.0
# → dist/releases/Aurum-win-Setup.exe 등
```

## 자가 검증 (스크린샷 하니스)

화면 회귀는 사람 눈이 아니라 스크린샷으로 잡는다:

```bash
IAPDM_SHOT_DIR=/tmp/shots dotnet run --project src/PrismOne.Studio   # 샘플 데이터 12종 캡처
IAPDM_SHOT_THEME=dark ...                                            # 다크 테마 변형
# IAPDM_SHOT_CONN="host[:port]/db|user|pass" 를 주면 실접속 재현 (+IAPDM_SHOT_RAE=1 은 편집 검증)
# 앱 아이콘 재생성: IAPDM_RENDER_ICON=<png경로>
```
