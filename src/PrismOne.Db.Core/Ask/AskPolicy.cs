using System.Text.Json;
using System.Text.Json.Nodes;
using PrismOne.Db.Core.Mcp;

namespace PrismOne.Db.Core.Ask;

/// <summary>Ask 패널의 두 탭 — 탭마다 대화·Claude Code 세션·MCP 서버가 따로다.</summary>
public enum AskMode
{
    /// <summary>"SQL 작성" 탭. 스키마만 보고 SQL 을 써서 답에 보여 준다. 에디터에 넣기·실행은 사용자가.</summary>
    Sql,

    /// <summary>"데이터 질문" 탭. Claude 가 직접 실행하고 결과를 보고 답한다 (쓰기는 기존 승인 창을 거친다).</summary>
    Agent,
}

/// <summary>
/// 탭(모드)별로 쓸 수 있는 도구와, 결과 행을 보내지 않을 때 도구 결과에서 행을 빼는 규칙.
/// 탭마다 MCP 서버가 따로 뜨고 그 서버의 모드는 <b>고정</b>이다 — "SQL 작성" 탭의 서버는 무슨 일이
/// 있어도 실행 도구를 거절한다 (다른 탭이 무엇을 하고 있든 상관없다).
/// </summary>
public static class AskPolicy
{
    /// <summary>
    /// SQL 모드에서 허용하는 도구 — 읽기·검증만. DB 에 문장을 보내지 않고 에디터도 건드리지 않는다
    /// (SQL 은 답에 보여 주고, 사용자가 [넣기] 로 지금 탭의 커서 위치에 넣는다).
    /// </summary>
    public static readonly IReadOnlySet<string> SqlModeTools = new HashSet<string>(StringComparer.Ordinal)
    {
        "aurum_status", "list_tables", "describe_table", "validate_sql", "get_editor",
    };

    /// <summary>결과 행이 들어 있는 도구.</summary>
    private static readonly IReadOnlySet<string> RowTools = new HashSet<string>(StringComparer.Ordinal)
    {
        "run_query", "get_results",
    };

    public static bool Allows(AskMode mode, string tool) =>
        mode == AskMode.Agent || SqlModeTools.Contains(tool);

    /// <summary>
    /// 한 탭의 MCP 서버에 올리는 도구. <paramref name="mode"/> 는 서버가 사는 동안 바뀌지 않는다.
    /// Claude Code 쪽 --allowedTools 와 별개로 여기서 한 번 더 막는다 (서버가 최종 관문).
    /// <paramref name="sendRows"/> 는 호출 때마다 본다 (질문을 보낼 때의 "결과 값 공유" 설정) —
    /// SQL 탭은 실행 도구 자체가 막혀 있어 값이 나갈 일이 없다.
    /// </summary>
    public static IReadOnlyList<McpTool> Wrap(IEnumerable<McpTool> tools, AskMode mode, Func<bool> sendRows) =>
        tools.Select(tool => tool with
        {
            Handler = async (args, ct) =>
            {
                if (!Allows(mode, tool.Name))
                    return NotAllowed(tool.Name);
                var result = await tool.Handler(args, ct);
                return Redact(tool.Name, result, mode == AskMode.Agent && sendRows());
            },
        }).ToList();

    /// <summary>Claude Code 의 --allowedTools 값 (MCP 도구는 mcp__서버__도구 이름).</summary>
    public static IReadOnlyList<string> AllowedToolNames(AskMode mode, string serverName, IEnumerable<string> toolNames) =>
        toolNames.Where(t => Allows(mode, t)).Select(t => $"mcp__{serverName}__{t}").ToList();

    public static McpToolResult NotAllowed(string tool) => McpToolResult.Error(
        $"'{tool}' is not available in SQL mode. Reply with the SQL in a ```sql code block — the user " +
        "inserts it into the editor and runs it (F9). If they want you to run it, tell them to ask in the '데이터 질문' tab.");

    /// <summary>
    /// 결과 행을 보내지 않는 설정이면 도구 결과에서 행을 지우고 컬럼·행 수만 남긴다.
    /// JSON 이 아닌 결과(오류 문구 등)는 그대로 둔다.
    /// </summary>
    public static McpToolResult Redact(string tool, McpToolResult result, bool sendRows)
    {
        if (sendRows || !RowTools.Contains(tool))
            return result;

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(result.Text);
        }
        catch (JsonException)
        {
            return result;
        }
        if (root is not JsonObject obj)
            return result;

        // get_results 는 결과 페이지가 최상위, run_query 는 "result" 안에 있다
        var changed = StripRows(obj);
        if (obj["result"] is JsonObject page)
            changed |= StripRows(page);
        return changed ? result with { Text = obj.ToJsonString(McpJson.Options) } : result;
    }

    private static bool StripRows(JsonObject page)
    {
        if (!page.ContainsKey("rows"))
            return false;
        page.Remove("rows");
        page["rowsWithheld"] =
            "Row values are not shared (the user turned off sending result data). " +
            "You can see the columns and row counts only; the rows are visible to the user in Aurum's grid.";
        return true;
    }

    /// <summary>매 질문 앞에 붙이는 지시 — 이 탭의 모드와 데이터 공유 여부.</summary>
    public static string TurnPreamble(AskMode mode, bool sendRows) => mode switch
    {
        AskMode.Sql =>
            "[Mode: SQL only. Look up the schema, write the SQL, check it with validate_sql, and reply with it " +
            "in a ```sql code block. Do NOT run it and do not touch the editor — the user inserts it at the " +
            "cursor of their current tab and runs it with F9. get_editor without `tab` reads that current tab.]",
        _ => sendRows
            ? "[Mode: Agent. You may run queries and read result rows to answer.]"
            : "[Mode: Agent. You may run queries, but result values are withheld — you only see the columns and " +
              "how many rows came back (aggregates like COUNT are rows too, so you cannot see their values). " +
              "Run the query that answers the question so the answer appears in Aurum's result grid, then tell " +
              "the user to read it there. Never guess or invent values.]",
    };
}
