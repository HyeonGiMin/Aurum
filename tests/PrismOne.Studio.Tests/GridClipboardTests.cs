namespace PrismOne.Studio.Tests;

/// <summary>
/// 결과 그리드 복사. 셀 하나(Ctrl+C)는 값 그대로, 여러 행(Ctrl+Shift+C)은 엑셀에 붙여 넣을 수 있는
/// 탭 구분 텍스트 — 탭·줄바꿈이 든 값은 따옴표로 감싸야 칸이 밀리지 않는다.
/// </summary>
public class GridClipboardTests
{
    [Theory]
    [InlineData("Cells[0]", 0)]
    [InlineData("Cells[12]", 12)]
    [InlineData("[3]", 3)]
    [InlineData("Seq", -1)]
    [InlineData("No", -1)]
    [InlineData(null, -1)]
    [InlineData("Cells[x]", -1)]
    public void CellIndexReadsTheIndexFromTheBindingPath(string? path, int expected)
    {
        Assert.Equal(expected, GridClipboard.CellIndex(path));
    }

    [Fact]
    public void PlainValuesAreNotQuoted()
    {
        Assert.Equal("ST20260801-0007", GridClipboard.Escape("ST20260801-0007"));
        Assert.Equal("", GridClipboard.Escape(null));
    }

    [Fact]
    public void ValuesWithTabNewlineOrQuoteAreQuoted()
    {
        Assert.Equal("\"a\tb\"", GridClipboard.Escape("a\tb"));
        Assert.Equal("\"line1\nline2\"", GridClipboard.Escape("line1\nline2"));
        Assert.Equal("\"say \"\"hi\"\"\"", GridClipboard.Escape("say \"hi\""));
    }

    [Fact]
    public void FormatJoinsCellsWithTabsAndRowsWithNewlines()
    {
        var text = GridClipboard.Format(
            ["id", "name"],
            [["1", "CT"], ["2", null]],
            includeHeader: false);

        Assert.Equal("1\tCT" + Environment.NewLine + "2\t", text);
    }

    [Fact]
    public void FormatPutsHeaderFirstWhenAsked()
    {
        var text = GridClipboard.Format(["id", "note"], [["1", "a\tb"]], includeHeader: true);

        Assert.Equal("id\tnote" + Environment.NewLine + "1\t\"a\tb\"", text);
    }
}
