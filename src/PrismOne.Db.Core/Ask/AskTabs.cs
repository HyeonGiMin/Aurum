using System.Text.Json.Nodes;

namespace PrismOne.Db.Core.Ask;

/// <summary>
/// Ask 패널 탭 하나의 글 — 탭 이름·빈 화면 안내. 탭은 <see cref="AskMode"/> 하나에 묶인다.
/// </summary>
public sealed record AskTabInfo(
    AskMode Mode,
    string Title,
    string ToolTip,
    string EmptyTitle,
    string EmptyText,
    string Placeholder);

public static class AskTabs
{
    public static readonly AskTabInfo Sql = new(
        AskMode.Sql,
        "SQL 작성",
        "SQL 을 써서 보여 줍니다. [넣기] 로 지금 탭의 커서 위치에 넣고, 실행은 직접 F9.",
        "어떤 SQL 이 필요한가요?",
        "테이블 구조를 보고 SQL 을 써 드립니다.\n[넣기] 로 지금 탭의 커서 위치에 넣고, 확인한 뒤 F9 로 돌리세요.",
        "필요한 SQL 을 말로 설명해 보세요…");

    public static readonly AskTabInfo Data = new(
        AskMode.Agent,
        "데이터 질문",
        "Claude 가 직접 쿼리를 실행하고 결과를 보고 답합니다. 쓰기는 승인 창을 거칩니다.",
        "데이터에 대해 물어보세요",
        "Claude 가 쿼리를 직접 실행해 답을 찾습니다.\n데이터를 바꾸는 문장은 매번 승인 창을 거칩니다.",
        "데이터에 대해 물어보세요…");

    /// <summary>화면에 놓이는 순서.</summary>
    public static readonly IReadOnlyList<AskTabInfo> All = [Sql, Data];

    public static AskTabInfo For(AskMode mode) => mode == AskMode.Agent ? Data : Sql;

    /// <summary>탭별 MCP 설정 파일 이름 — 서버(포트·토큰)가 탭마다 따로라 파일도 따로다.</summary>
    public static string McpConfigFileName(AskMode mode) =>
        mode == AskMode.Agent ? "ask-mcp-data.json" : "ask-mcp-sql.json";

    /// <summary>Claude Code 의 <c>--mcp-config</c> 파일 내용 — 이 탭의 서버 하나만 들어 있다.</summary>
    public static string McpConfigJson(string url, string token) => new JsonObject
    {
        ["mcpServers"] = new JsonObject
        {
            [ClaudeCodeAsk.ServerName] = new JsonObject
            {
                ["type"] = "http",
                ["url"] = url,
                ["headers"] = new JsonObject { ["Authorization"] = $"Bearer {token}" },
            },
        },
    }.ToJsonString();
}

/// <summary>
/// 대화 목록의 "맨 아래 따라가기". 사용자가 위로 올려 읽는 중이면 새 글이 와도 끌어내리지 않고,
/// 다시 맨 아래로 내려오면 따라가기를 잇는다.
/// </summary>
public sealed class AskScrollFollow
{
    /// <summary>맨 아래에서 이만큼 안쪽이면 "맨 아래"로 친다.</summary>
    public const double Tolerance = 24;

    /// <summary>새 글이 오면 맨 아래로 내릴지.</summary>
    public bool Following { get; private set; } = true;

    public static bool IsAtEnd(double offset, double extent, double viewport) =>
        extent - viewport - offset <= Tolerance;

    /// <summary>
    /// 스크롤 상태가 바뀔 때마다 부른다. 내용이 늘어난 것(<paramref name="contentGrew"/>)은 사용자가 움직인 게
    /// 아니므로 따라가기 여부를 바꾸지 않는다. 돌려주는 값이 true 면 맨 아래로 내려야 한다.
    /// </summary>
    public bool OnScrollChanged(double offset, double extent, double viewport, bool contentGrew)
    {
        if (contentGrew)
            return Following && !IsAtEnd(offset, extent, viewport);
        Following = IsAtEnd(offset, extent, viewport);
        return false;
    }

    /// <summary>질문을 보냈거나 "최신으로" 를 눌렀다 — 다시 따라간다.</summary>
    public void Resume() => Following = true;
}
