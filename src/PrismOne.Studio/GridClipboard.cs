using System.Collections.Generic;
using System.Linq;

namespace PrismOne.Studio;

/// <summary>
/// 결과 그리드 → 클립보드 텍스트. UI 와 떼어 둔 순수 함수라 테스트로 고정한다.
/// 여러 행은 엑셀·시트에 그대로 붙는 탭 구분 형식(TSV)으로 만든다.
/// </summary>
public static class GridClipboard
{
    /// <summary>
    /// 그리드 컬럼 바인딩 경로("Cells[3]" / 편집 모드 "[3]")에서 셀 번호를 읽는다.
    /// 순번 컬럼("Seq"/"No")처럼 셀이 아닌 경로면 -1.
    /// </summary>
    public static int CellIndex(string? bindingPath)
    {
        if (bindingPath is null || !bindingPath.EndsWith(']'))
            return -1;
        var open = bindingPath.LastIndexOf('[');
        return open >= 0 && int.TryParse(bindingPath[(open + 1)..^1], out var index) ? index : -1;
    }

    /// <summary>TSV 한 칸. 탭·줄바꿈·따옴표가 있으면 따옴표로 감싸고 안의 따옴표는 겹친다 (엑셀 규칙). NULL 은 빈 칸.</summary>
    public static string Escape(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return "";
        return value.IndexOfAny(['\t', '\r', '\n', '"']) < 0
            ? value
            : "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    /// <summary>행들을 탭 구분 텍스트로. <paramref name="includeHeader"/> 면 맨 위에 컬럼 이름 줄.</summary>
    public static string Format(
        IReadOnlyList<string> headers,
        IEnumerable<IReadOnlyList<string?>> rows,
        bool includeHeader)
    {
        var lines = rows.Select(row => string.Join('\t', row.Select(Escape)));
        if (includeHeader)
            lines = lines.Prepend(string.Join('\t', headers.Select(Escape)));
        return string.Join(System.Environment.NewLine, lines);
    }
}
