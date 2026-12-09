using System.Text.Json.Nodes;
using PrismOne.Db.Core.Ask;
using PrismOne.Db.Core.Mcp;

namespace PrismOne.Db.Core.Tests;

public class AskPolicyTests
{
    [Theory]
    [InlineData("list_tables")]
    [InlineData("describe_table")]
    [InlineData("validate_sql")]
    [InlineData("get_editor")]
    public void SqlMode_AllowsSchemaAndReadOnlyEditorTools(string tool) =>
        Assert.True(AskPolicy.Allows(AskMode.Sql, tool));

    // SQL 작성 탭은 에디터를 건드리지 않는다 — SQL 은 답에 보여 주고 사용자가 [넣기] 로 넣는다
    [Fact]
    public void SqlMode_RejectsSetEditor() =>
        Assert.False(AskPolicy.Allows(AskMode.Sql, "set_editor"));

    // SQL 모드는 DB 에 문장을 보내는 도구를 쓰면 안 된다 — 실행은 사용자가 F9 로
    [Theory]
    [InlineData("run_query")]
    [InlineData("get_results")]
    [InlineData("commit")]
    [InlineData("rollback")]
    [InlineData("new_tab")]
    public void SqlMode_RejectsExecutionTools(string tool) =>
        Assert.False(AskPolicy.Allows(AskMode.Sql, tool));

    [Theory]
    [InlineData("run_query")]
    [InlineData("commit")]
    public void AgentMode_AllowsEverything(string tool) =>
        Assert.True(AskPolicy.Allows(AskMode.Agent, tool));

    [Fact]
    public void Redact_RunQuery_RemovesRowsButKeepsColumnsAndCounts()
    {
        // Arrange — run_query 는 결과 페이지가 "result" 안에 있다
        var page = JsonNode.Parse(McpResultText.Page(["id", "name"], [["1", "홍길동"], ["2", null]], 0, 50))!;
        var text = new JsonObject { ["tab"] = 1, ["status"] = "2 rows", ["result"] = page }.ToJsonString();

        // Act
        var redacted = AskPolicy.Redact("run_query", McpToolResult.Ok(text), sendRows: false);

        // Assert
        Assert.DoesNotContain("홍길동", redacted.Text);
        var result = JsonNode.Parse(redacted.Text)!["result"]!;
        Assert.Null(result["rows"]);
        Assert.NotNull(result["rowsWithheld"]);
        Assert.Equal(2, result["returned"]!.GetValue<int>());
        Assert.Equal("name", result["columns"]![1]!.GetValue<string>());
    }

    [Fact]
    public void Redact_GetResults_RemovesTopLevelRows()
    {
        var text = McpResultText.Page(["secret"], [["s3cr3t"]], 0, 10);

        var redacted = AskPolicy.Redact("get_results", McpToolResult.Ok(text), sendRows: false);

        Assert.DoesNotContain("s3cr3t", redacted.Text);
        Assert.Contains("rowsWithheld", redacted.Text);
    }

    [Fact]
    public void Redact_WhenSendingRows_LeavesResultUnchanged()
    {
        var original = McpToolResult.Ok(McpResultText.Page(["a"], [["x"]], 0, 10));

        Assert.Same(original, AskPolicy.Redact("get_results", original, sendRows: true));
    }

    [Fact]
    public void Redact_LeavesOtherToolsAndNonJsonAlone()
    {
        var schema = McpToolResult.Ok("""{"rows":["not a result grid"]}""");
        var error = McpToolResult.Error("The user declined — the SQL was not run.");

        Assert.Same(schema, AskPolicy.Redact("describe_table", schema, sendRows: false));
        Assert.Same(error, AskPolicy.Redact("run_query", error, sendRows: false));
    }

    [Fact]
    public void TurnPreamble_TellsTheModelWhatItCanDo()
    {
        Assert.Contains("Do NOT run", AskPolicy.TurnPreamble(AskMode.Sql, sendRows: false));
        Assert.Contains("withheld", AskPolicy.TurnPreamble(AskMode.Agent, sendRows: false));
        Assert.DoesNotContain("withheld", AskPolicy.TurnPreamble(AskMode.Agent, sendRows: true));
    }
}

public class AskMarkdownTests
{
    [Fact]
    public void Parse_HandlesParagraphsHeadingsListsCodeAndTables()
    {
        var blocks = AskMarkdown.Parse("""
            ## 결과
            최근 7일 **CT** 가 가장 많습니다.

            - 첫째 `study`
            - 둘째
            1. 하나

            ```sql
            select 1
            from dual
            ```

            | day | n |
            |-----|---|
            | 12-01 | 3 |
            | 12-02 | 5 |
            """);

        Assert.Collection(blocks,
            b => Assert.Equal(2, Assert.IsType<AskHeading>(b).Level),
            b => Assert.Equal(
                [new AskInline("최근 7일 ", AskInlineKind.Text), new AskInline("CT", AskInlineKind.Bold),
                 new AskInline(" 가 가장 많습니다.", AskInlineKind.Text)],
                Assert.IsType<AskParagraph>(b).Inlines),
            b =>
            {
                var item = Assert.IsType<AskListItem>(b);
                Assert.Equal("•", item.Marker);
                Assert.Equal(new AskInline("study", AskInlineKind.Code), item.Inlines[1]);
            },
            b => Assert.Equal("•", Assert.IsType<AskListItem>(b).Marker),
            b => Assert.Equal("1.", Assert.IsType<AskListItem>(b).Marker),
            b => Assert.Equal(new AskCode("select 1\nfrom dual", "sql"), b),
            b =>
            {
                var table = Assert.IsType<AskTable>(b);
                Assert.Equal(["day", "n"], table.Header);
                Assert.Equal(2, table.Rows.Count);
                Assert.Equal(["12-02", "5"], table.Rows[1]);
            });
    }

    [Fact]
    public void Parse_UnclosedFence_IsStillCode()
    {
        Assert.Equal(new AskCode("select 1", null), Assert.Single(AskMarkdown.Parse("```\nselect 1")));
    }

    [Fact]
    public void Inlines_UnmatchedMarkersStayAsText()
    {
        Assert.Equal([new AskInline("a ** b ` c", AskInlineKind.Text)], AskMarkdown.Inlines("a ** b ` c"));
    }
}

public class AskStepsTests
{
    [Theory]
    [InlineData("describe_table", """{"table":"public.study"}""", "구조 확인", "public.study")]
    [InlineData("list_tables", """{"filter":"pat"}""", "테이블 찾기", "pat")]
    [InlineData("aurum_status", "{}", "접속 상태 확인", null)]
    [InlineData("get_results", """{"tab":2}""", "결과 읽기", "탭 2")]
    [InlineData("run_query", """{"sql":"select *\n  from study\n where x = 1"}""", "쿼리 실행", "select * from study where x = 1")]
    [InlineData("mystery", "not json", "mystery", null)]
    public void Describe_GivesAHumanLabel(string tool, string input, string label, string? detail) =>
        Assert.Equal((label, detail), AskSteps.Describe(tool, input));
}

public class SqlTokensTests
{
    [Fact]
    public void Tokenize_ColorsKeywordsStringsCommentsAndNumbers()
    {
        var tokens = SqlTokens.Tokenize("select s.date, 'it''s' -- note\nfrom study where n > 10");

        Assert.Equal("select s.date, 'it''s' -- note\nfrom study where n > 10", string.Concat(tokens.Select(t => t.Text)));
        Assert.Contains(new SqlToken("select", SqlTokenKind.Keyword), tokens);
        Assert.Contains(new SqlToken("'it''s'", SqlTokenKind.String), tokens);
        Assert.Contains(new SqlToken("-- note", SqlTokenKind.Comment), tokens);
        Assert.Contains(new SqlToken("10", SqlTokenKind.Number), tokens);
        // 점 뒤의 date 는 컬럼 이름 — 키워드가 아니다
        Assert.DoesNotContain(new SqlToken("date", SqlTokenKind.Keyword), tokens);
    }
}

public class AskSettingsTests : IDisposable
{
    private readonly string _path = Path.Combine(
        Path.GetTempPath(), "prismone-tests", $"ask-{Guid.NewGuid():N}.json");

    public void Dispose()
    {
        if (File.Exists(_path))
            File.Delete(_path);
        GC.SuppressFinalize(this);
    }

    [Fact]
    public void Defaults_AreSqlTabWithoutSendingRows()
    {
        var settings = AskSettings.Load(_path);

        Assert.Equal(AskMode.Sql, settings.Tab);
        Assert.False(settings.SendResultRows);
        Assert.Null(settings.Model);
        Assert.Equal("medium", settings.Effort);
    }

    [Fact]
    public void Settings_RoundTripWithTabAsText()
    {
        new AskSettings { Tab = AskMode.Agent, SendResultRows = true, Model = "sonnet" }.Save(_path);
        var reloaded = AskSettings.Load(_path);

        var json = File.ReadAllText(_path);
        Assert.Contains("\"Tab\": \"Agent\"", json);
        Assert.DoesNotContain("\"Mode\"", json);
        Assert.Equal(AskMode.Agent, reloaded.Tab);
        Assert.True(reloaded.SendResultRows);
        Assert.Equal("sonnet", reloaded.Model);
    }

    // 탭이 토글이던 때의 ask.json — "Mode" 가 마지막 탭 자리로 넘어온다
    [Fact]
    public void Parse_LegacyModeBecomesTheLastTab()
    {
        var settings = AskSettings.Parse(
            """{ "ClaudePath": "/opt/claude", "Effort": "low", "Mode": "Agent", "SendResultRows": true }""");

        Assert.Equal(AskMode.Agent, settings.Tab);
        Assert.Equal("/opt/claude", settings.ClaudePath);
        Assert.Equal("low", settings.Effort);
        Assert.True(settings.SendResultRows);
    }

    [Fact]
    public void Parse_TabWinsOverLegacyMode()
    {
        Assert.Equal(AskMode.Sql, AskSettings.Parse("""{ "Mode": "Agent", "Tab": "Sql" }""").Tab);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[1, 2]")]
    [InlineData("""{ "Mode": "Nonsense" }""")]
    public void Parse_BrokenOrUnknown_FallsBackToDefaults(string json)
    {
        Assert.Equal(new AskSettings(), AskSettings.Parse(json));
    }
}

public class AskTabsTests
{
    [Fact]
    public void Tabs_AreSqlThenData_EachWithItsOwnTextAndExamples()
    {
        Assert.Equal([AskMode.Sql, AskMode.Agent], AskTabs.All.Select(t => t.Mode));
        Assert.Same(AskTabs.Data, AskTabs.For(AskMode.Agent));
        Assert.Same(AskTabs.Sql, AskTabs.For(AskMode.Sql));
        Assert.Equal("SQL 작성", AskTabs.Sql.Title);
        Assert.Equal("데이터 질문", AskTabs.Data.Title);
        Assert.NotEmpty(AskTabs.Sql.Examples);
        Assert.NotEmpty(AskTabs.Data.Examples);
        Assert.Empty(AskTabs.Sql.Examples.Intersect(AskTabs.Data.Examples));
    }

    [Fact]
    public void McpConfig_IsPerTabAndCarriesTheBearerToken()
    {
        Assert.NotEqual(AskTabs.McpConfigFileName(AskMode.Sql), AskTabs.McpConfigFileName(AskMode.Agent));

        var server = JsonNode.Parse(AskTabs.McpConfigJson("http://127.0.0.1:5123/mcp", "t0ken"))!["mcpServers"]!["aurum"]!;

        Assert.Equal("http", server["type"]!.GetValue<string>());
        Assert.Equal("http://127.0.0.1:5123/mcp", server["url"]!.GetValue<string>());
        Assert.Equal("Bearer t0ken", server["headers"]!["Authorization"]!.GetValue<string>());
    }
}

public class AskScrollFollowTests
{
    // offset · extent · viewport — 맨 아래는 offset = extent - viewport
    [Fact]
    public void NewContent_WhileAtTheEnd_AsksToScrollDown()
    {
        var follow = new AskScrollFollow();

        Assert.True(follow.OnScrollChanged(offset: 600, extent: 1200, viewport: 400, contentGrew: true));
        Assert.True(follow.Following);
    }

    [Fact]
    public void UserScrolledUp_NewContentDoesNotYankThemDown()
    {
        var follow = new AskScrollFollow();

        follow.OnScrollChanged(offset: 200, extent: 1000, viewport: 400, contentGrew: false);

        Assert.False(follow.Following);
        Assert.False(follow.OnScrollChanged(offset: 200, extent: 1300, viewport: 400, contentGrew: true));
        Assert.False(follow.Following);
    }

    [Fact]
    public void ScrollingBackToTheEnd_ResumesFollowing()
    {
        var follow = new AskScrollFollow();
        follow.OnScrollChanged(200, 1000, 400, contentGrew: false);

        // 맨 아래 근처(허용 오차 안)까지 내려오면 다시 따라간다
        follow.OnScrollChanged(600 - AskScrollFollow.Tolerance, 1000, 400, contentGrew: false);

        Assert.True(follow.Following);
    }

    [Fact]
    public void Resume_FollowsAgainAfterSendingAQuestion()
    {
        var follow = new AskScrollFollow();
        follow.OnScrollChanged(0, 1000, 400, contentGrew: false);

        follow.Resume();

        Assert.True(follow.Following);
    }

    [Fact]
    public void AlreadyAtTheEnd_NothingToDo()
    {
        Assert.False(new AskScrollFollow().OnScrollChanged(600, 1000, 400, contentGrew: true));
    }
}

public class AskTableTests
{
    [Fact]
    public void IsNumericColumn_TrueForNumbersPercentAndEmphasis()
    {
        var table = new AskTable(["날짜", "건수", "비율", "메모"],
        [
            ["12-05", "1,234", "42%", "많음"],
            ["12-06", "**9**", "-3.5%", ""],
            ["12-07", "", "0%", "7"],
        ]);

        Assert.Equal(4, table.ColumnCount);
        Assert.False(table.IsNumericColumn(0));
        Assert.True(table.IsNumericColumn(1));
        Assert.True(table.IsNumericColumn(2));
        Assert.False(table.IsNumericColumn(3));
    }

    [Fact]
    public void IsNumericColumn_EmptyColumnIsNotNumeric()
    {
        var table = new AskTable(["a", "b"], [["x"], ["y", ""]]);

        Assert.Equal(2, table.ColumnCount);
        Assert.False(table.IsNumericColumn(1));
    }
}
