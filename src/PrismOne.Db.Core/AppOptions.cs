using System.Text.Json;
using System.Text.Json.Serialization;

namespace PrismOne.Db.Core;

/// <summary>앱 옵션 (~/.prismone-studio/options.json). Golden 의 Options 다이얼로그 대응.</summary>
public sealed class AppOptions
{
    /// <summary>
    /// 점진 fetch 배치 크기. Golden 은 100, DataGrip 은 500 단위로 끊어 보여준다 —
    /// 왕복이 줄어 스크롤이 덜 끊기므로 500 을 기본으로 쓴다.
    /// (전부 가져오기가 기본이라 이 값은 <see cref="FetchAllOnExecute"/> 를 껐을 때와
    /// 상한에 걸린 뒤 이어 받을 때 쓰인다.)
    /// </summary>
    public int FetchBatch { get; set; } = 500;

    /// <summary>탭별 최대 로드 행수. -1 이면 무제한.</summary>
    public int RecordsetLimit { get; set; } = -1;

    /// <summary>NULL 셀 표시 문자열 (빈 문자열이면 공백).</summary>
    public string NullText { get; set; } = "";

    /// <summary>
    /// UI 테마: "Light" · "Dark" · "System". 기본은 Light — Golden(Benthic)의
    /// 라이트 크롬이 이 앱의 정체성이라 시스템 설정을 따르지 않는 게 기본이다.
    /// </summary>
    public string Theme { get; set; } = "Light";

    /// <summary>창 위치·크기 기억 (키 = 창 이름: main/erd/diff). 화면 밖이면 무시.</summary>
    public Dictionary<string, WindowRect>? WindowPlacements { get; set; }

    /// <summary>0 이면 미설정. 세션에 SET statement_timeout 적용 (ms).</summary>
    public int StatementTimeoutMs { get; set; }

    /// <summary>true 면 PG 기본 autocommit, false 면 Golden 식 수동 커밋.</summary>
    public bool AutoCommit { get; set; }

    /// <summary>Golden: "Allow non-Select statements to run from the Favorites Menu." 기본은 차단.</summary>
    public bool AllowNonSelectFavorites { get; set; }

    /// <summary>
    /// 시작할 때 GitHub Releases 에서 새 버전을 확인해 팝업으로 알린다 (Studio AppUpdater).
    /// 끄면 Help > Check for Updates 로만 확인한다. 기본은 켬.
    /// </summary>
    public bool CheckUpdatesOnStartup { get; set; } = true;

    /// <summary>
    /// 앱을 다시 켜면 지난번 Query 탭(이름·SQL·파일 연결, 저장 안 한 내용까지)을 되살린다.
    /// 켜 두면 종료할 때 "저장하지 않고 종료할까요?" 를 묻지 않는다 (내용이 다음 실행에 돌아온다).
    /// </summary>
    public bool RestoreTabsOnStartup { get; set; } = true;

    /// <summary>Query 탭에서 결과 창을 에디터의 어느 쪽에 둘지 — 결과 머리 줄을 끌거나 View 메뉴로 바꾼다.</summary>
    public ResultsDock ResultsDock { get; set; } = ResultsDock.Bottom;

    public const double DefaultResultsSplitVertical = 1.6;
    public const double DefaultResultsSplitHorizontal = 1.0;

    /// <summary>결과를 위·아래에 둘 때 결과 : 에디터 높이 비율 (구분선을 끌면 기억, 더블클릭으로 초기화).</summary>
    public double ResultsSplitVertical { get; set; } = DefaultResultsSplitVertical;

    /// <summary>결과를 왼쪽·오른쪽에 둘 때 결과 : 에디터 너비 비율.</summary>
    public double ResultsSplitHorizontal { get; set; } = DefaultResultsSplitHorizontal;

    /// <summary>
    /// 자동완성 팝업을 언제 띄울지. Golden 은 <b>손으로 부를 때만</b>(Ctrl+Space) 띄우므로
    /// 그 습관을 그대로 쓰고 싶으면 <see cref="PrismOne.Db.Core.CompletionTrigger.Manual"/> 로 둔다.
    /// 기본은 Auto — '.' 과 FROM/JOIN 뒤에서 알아서 뜬다.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter<CompletionTrigger>))]
    public CompletionTrigger CompletionTrigger { get; set; } = CompletionTrigger.Auto;

    /// <summary>
    /// SELECT 실행 후 <c>COUNT(*)</c> 를 따로 돌려 전체 건수를 상태바에 보인다
    /// (Golden 이 레코드 수를 별도 조회하는 방식).
    ///
    /// **기본은 끔** — 운영 DB 전제(STATUS.md §2·3)라 대용량 테이블에서 COUNT(*) 가
    /// 매우 비쌀 수 있다. 켜면 첫 배치를 보여준 뒤 백그라운드로 세고,
    /// 실패하면 조용히 건너뛴다.
    /// </summary>
    public bool CountTotalRecords { get; set; }

    /// <summary>
    /// 실행 즉시 결과를 끝까지 가져온다 (Golden 의 기본 동작 — 점진 fetch 는 Golden 8 에서
    /// 옵션으로 추가된 것이고, 체크하지 않으면 전부 가져오는 게 원래 방식이다).
    ///
    /// 켜면 로드된 행 수가 곧 전체 건수라 **스크롤바가 정확**해지고 COUNT(*) 도 필요 없다.
    ///
    /// **기본은 켬.** 대신 <see cref="RecordsetLimit"/> 이 무제한이어도
    /// <see cref="FetchAllSafetyCap"/> 까지만 가져온다 — 운영 DB 에서 수백만 행을
    /// 통째로 끌어오는 사고를 막기 위해서다. 상한에 걸리면 상태바가 알리고,
    /// 그 뒤는 스크롤·Ctrl+End 로 이어 가져온다.
    /// </summary>
    public bool FetchAllOnExecute { get; set; } = true;

    /// <summary>
    /// 풀 fetch 인데 RecordsetLimit 이 무제한일 때 적용하는 안전 상한.
    /// 옵션이 아니라 코드 상수다 — 예전 options.json 에 -1 이 저장돼 있어도 보호된다.
    /// </summary>
    public const int FetchAllSafetyCap = 50_000;

    /// <summary>DataGrip 의 Tx Isolation — 새 세션에 걸 격리 수준. 기본은 DB 설정을 따른다.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter<TransactionIsolation>))]
    public TransactionIsolation Isolation { get; set; } = TransactionIsolation.DatabaseDefault;

    private static string Dir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".prismone-studio");

    private static string FilePath => Path.Combine(Dir, "options.json");

    public static AppOptions Load()
    {
        try
        {
            return File.Exists(FilePath)
                ? JsonSerializer.Deserialize<AppOptions>(File.ReadAllText(FilePath)) ?? new AppOptions()
                : new AppOptions();
        }
        catch
        {
            return new AppOptions();
        }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { /* 옵션 저장 실패는 치명적이지 않다 */ }
    }
}

/// <summary>Query 탭에서 결과 창의 자리 (에디터 기준).</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<ResultsDock>))]
public enum ResultsDock
{
    Bottom,
    Right,
    Top,
    Left,
}

/// <summary>자동완성 팝업을 띄우는 방식.</summary>
public enum CompletionTrigger
{
    /// <summary>'.' 과 FROM/JOIN 뒤에서 알아서 뜬다. Ctrl+Space 도 그대로 쓴다.</summary>
    Auto,

    /// <summary>Ctrl+Space 로 부를 때만 뜬다 (Golden 방식).</summary>
    Manual,

    /// <summary>쓰지 않는다.</summary>
    Off,
}

/// <summary>기억된 창 위치·크기. Maximized 면 X/Y/W/H 는 복원(normal) 시점 값.</summary>
public sealed record WindowRect(int X, int Y, int Width, int Height, bool Maximized);

/// <summary>워크스페이스: 열린 탭들의 SQL 과 이름 (Golden 의 Workspace 파일).</summary>
public sealed class WorkspaceTab
{
    public string Title { get; set; } = "";
    public string Sql { get; set; } = "";
    public bool IsPrivate { get; set; }
    /// <summary>탭이 연결된 .sql 파일 — 없으면 null (예전 워크스페이스 파일과 호환).</summary>
    public string? FilePath { get; set; }
}

public sealed class Workspace
{
    public string? Connection { get; set; }        // user@host:port/db
    public List<WorkspaceTab> Tabs { get; set; } = [];

    public static Workspace? Load(string path)
    {
        try { return JsonSerializer.Deserialize<Workspace>(File.ReadAllText(path)); }
        catch { return null; }
    }

    public void Save(string path) =>
        File.WriteAllText(path, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
}
