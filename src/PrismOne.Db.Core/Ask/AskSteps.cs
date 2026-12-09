using System.Text.Json;

namespace PrismOne.Db.Core.Ask;

/// <summary>
/// 도구 호출을 사람말 한 줄로 — 패널의 "작업 단계" 목록에 쓴다.
/// 예) describe_table {"table":"public.study"} → ("구조 확인", "public.study")
/// </summary>
public static class AskSteps
{
    private const int MaxDetail = 48;

    public static (string Label, string? Detail) Describe(string tool, string inputJson)
    {
        var args = Parse(inputJson);
        return tool switch
        {
            "aurum_status" => ("접속 상태 확인", null),
            "list_tables" => ("테이블 찾기", Arg(args, "filter") ?? Arg(args, "schema")),
            "describe_table" => ("구조 확인", Arg(args, "table")),
            "validate_sql" => ("SQL 검사", FirstLine(Arg(args, "sql"))),
            "get_editor" => ("에디터 읽기", TabDetail(args)),
            "set_editor" => ("에디터에 SQL 넣기", FirstLine(Arg(args, "sql"))),
            "new_tab" => ("새 탭 열기", Arg(args, "title")),
            "rename_tab" => ("탭 이름 바꾸기", Arg(args, "title")),
            "run_query" => ("쿼리 실행", FirstLine(Arg(args, "sql"))),
            "get_results" => ("결과 읽기", TabDetail(args)),
            "commit" => ("커밋 요청", TabDetail(args)),
            "rollback" => ("롤백 요청", TabDetail(args)),
            _ => (tool, null),
        };
    }

    private static JsonElement? Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.Clone() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Arg(JsonElement? args, string name) =>
        args is { } a && a.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
        && v.GetString() is { Length: > 0 } s
            ? s
            : null;

    private static string? TabDetail(JsonElement? args) =>
        args is { } a && a.TryGetProperty("tab", out var v) && v.ValueKind == JsonValueKind.Number
            ? $"탭 {v.GetRawText()}"
            : null;

    /// <summary>SQL 첫 줄(공백 정리) — 길면 자른다.</summary>
    private static string? FirstLine(string? sql)
    {
        if (sql is null)
            return null;
        var line = string.Join(' ', sql.Split((char[])['\n', '\r', '\t', ' '], StringSplitOptions.RemoveEmptyEntries));
        return line.Length <= MaxDetail ? line : line[..MaxDetail] + "…";
    }
}
