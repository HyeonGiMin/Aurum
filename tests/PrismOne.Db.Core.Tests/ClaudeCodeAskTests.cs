using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using PrismOne.Db.Core.Ask;
using PrismOne.Db.Core.Mcp;

namespace PrismOne.Db.Core.Tests;

public class ClaudeStreamReaderTests
{
    [Fact]
    public void Feed_TurnsStreamJsonIntoPanelEvents()
    {
        // Arrange — claude -p --output-format stream-json --verbose 의 실제 이벤트 모양
        var observer = new RecordingObserver();
        var reader = new ClaudeStreamReader(observer);

        // Act
        reader.Feed("""{"type":"system","subtype":"init","session_id":"s-1","mcp_servers":[{"name":"aurum","status":"connected"}]}""");
        reader.Feed("""{"type":"assistant","message":{"content":[{"type":"tool_use","id":"tu_1","name":"mcp__aurum__describe_table","input":{"table":"patient"}}]},"session_id":"s-1"}""");
        reader.Feed("""{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"tu_1","content":[{"type":"text","text":"{\"columns\":[]}"}]}]},"session_id":"s-1"}""");
        reader.Feed("""{"type":"assistant","message":{"content":[{"type":"text","text":"patient 는 5개 컬럼입니다."}]},"session_id":"s-1"}""");
        reader.Feed("""{"type":"rate_limit_event","rate_limit_info":{}}""");
        reader.Feed("not json");
        reader.Feed("""{"type":"result","subtype":"success","is_error":false,"result":"patient 는 5개 컬럼입니다.","session_id":"s-1"}""");

        // Assert
        Assert.Equal(
            ["tool:describe_table:{\"table\":\"patient\"}", "done:describe_table:ok", "text:patient 는 5개 컬럼입니다."],
            observer.Events);
        Assert.Equal("s-1", reader.SessionId);
        Assert.True(reader.GotResult);
    }

    [Fact]
    public void Feed_ToolError_IsMarked()
    {
        var observer = new RecordingObserver();
        var reader = new ClaudeStreamReader(observer);

        reader.Feed("""{"type":"assistant","message":{"content":[{"type":"tool_use","id":"t9","name":"mcp__aurum__run_query","input":{}}]}}""");
        reader.Feed("""{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"t9","is_error":true,"content":"not available in SQL mode"}]}}""");

        Assert.Equal("done:run_query:error", observer.Events[^1]);
    }

    [Fact]
    public void Feed_McpNotConnected_IsReportedAsError()
    {
        var observer = new RecordingObserver();

        new ClaudeStreamReader(observer).Feed(
            """{"type":"system","subtype":"init","mcp_servers":[{"name":"aurum","status":"failed"}]}""");

        Assert.StartsWith("error:Claude Code 가 Aurum 에 연결하지 못했습니다", Assert.Single(observer.Events));
    }

    [Fact]
    public void Feed_NotLoggedIn_TellsUserToLogIn()
    {
        var observer = new RecordingObserver();
        var reader = new ClaudeStreamReader(observer);

        reader.Feed("""{"type":"result","subtype":"success","is_error":true,"result":"Invalid API key · Please run /login"}""");

        Assert.Contains("로그인되어 있지 않습니다", Assert.Single(observer.Events));
        Assert.True(reader.GotResult);
    }
}

public class ClaudeCodeArgumentsTests
{
    [Fact]
    public void BuildArguments_LocksClaudeCodeDownToAurumTools()
    {
        var args = ClaudeCodeAsk.BuildArguments(
            "질문", "/tmp/ask-mcp.json", ["mcp__aurum__list_tables", "mcp__aurum__set_editor"],
            new AskSettings(), resumeSessionId: null);

        Assert.Equal("질문", ValueOf(args, "-p"));
        Assert.Equal("", ValueOf(args, "--tools"));                 // 파일·셸·웹 도구 없음
        Assert.Contains("--strict-mcp-config", args);              // 사용자 MCP 서버 안 씀
        Assert.Equal("/tmp/ask-mcp.json", ValueOf(args, "--mcp-config"));
        Assert.Equal("mcp__aurum__list_tables,mcp__aurum__set_editor", ValueOf(args, "--allowedTools"));
        Assert.Equal("stream-json", ValueOf(args, "--output-format"));
        Assert.Equal("medium", ValueOf(args, "--effort"));
        Assert.DoesNotContain("--model", args);
        Assert.DoesNotContain("--resume", args);
    }

    [Fact]
    public void BuildArguments_ResumesSessionAndUsesConfiguredModel()
    {
        var args = ClaudeCodeAsk.BuildArguments(
            "q", "/tmp/c.json", [], new AskSettings { Model = "sonnet", Effort = "low" }, "sess-42");

        Assert.Equal("sess-42", ValueOf(args, "--resume"));
        Assert.Equal("sonnet", ValueOf(args, "--model"));
        Assert.Equal("low", ValueOf(args, "--effort"));
    }

    [Fact]
    public void AllowedToolNames_SqlModeOmitsExecution()
    {
        var names = AskPolicy.AllowedToolNames(AskMode.Sql, "aurum", ["list_tables", "run_query", "set_editor"]);

        Assert.Equal(["mcp__aurum__list_tables", "mcp__aurum__set_editor"], names);
    }

    private static string ValueOf(IReadOnlyList<string> args, string flag) => args[args.ToList().IndexOf(flag) + 1];
}

public class AskPolicyWrapTests
{
    private static readonly JsonElement NoArgs = JsonDocument.Parse("{}").RootElement;

    private static (IReadOnlyList<McpTool> Tools, Func<int> Runs) Wrapped(string name, AskMode mode)
    {
        var runs = 0;
        var tools = AskPolicy.Wrap(
            [new McpTool(name, "", new JsonObject(), (_, _) =>
            {
                runs++;
                return Task.FromResult(McpToolResult.Ok("{}"));
            })],
            mode, () => true);
        return (tools, () => runs);
    }

    // "SQL 작성" 탭의 서버는 Claude Code 가 --allowedTools 를 무시하고 불러도 실행 도구를 돌리지 않는다
    [Theory]
    [InlineData("run_query")]
    [InlineData("get_results")]
    [InlineData("commit")]
    [InlineData("rollback")]
    [InlineData("new_tab")]
    public async Task Wrap_SqlTabServer_NeverRunsExecutionTools(string tool)
    {
        var (tools, runs) = Wrapped(tool, AskMode.Sql);

        var refused = await tools[0].Handler(NoArgs, CancellationToken.None);

        Assert.True(refused.IsError);
        Assert.Contains("데이터 질문", refused.Text);
        Assert.Equal(0, runs());
    }

    // 탭마다 서버가 따로라 한 탭의 모드가 다른 탭의 서버로 새지 않는다
    [Fact]
    public async Task Wrap_EachTabKeepsItsOwnFixedMode()
    {
        var (sql, sqlRuns) = Wrapped("run_query", AskMode.Sql);
        var (data, dataRuns) = Wrapped("run_query", AskMode.Agent);

        Assert.False((await data[0].Handler(NoArgs, CancellationToken.None)).IsError);
        Assert.True((await sql[0].Handler(NoArgs, CancellationToken.None)).IsError);

        Assert.Equal(1, dataRuns());
        Assert.Equal(0, sqlRuns());
    }

    [Fact]
    public async Task Wrap_SqlTabServer_StillRunsSchemaAndEditorTools()
    {
        var (tools, runs) = Wrapped("set_editor", AskMode.Sql);

        Assert.False((await tools[0].Handler(NoArgs, CancellationToken.None)).IsError);
        Assert.Equal(1, runs());
    }

    [Fact]
    public async Task Wrap_WithholdsRowsUnlessAllowed()
    {
        var sendRows = false;
        var page = McpResultText.Page(["name"], [["홍길동"]], 0, 10);
        var tools = AskPolicy.Wrap(
            [new McpTool("get_results", "", new JsonObject(), (_, _) => Task.FromResult(McpToolResult.Ok(page)))],
            AskMode.Agent, () => sendRows);

        Assert.DoesNotContain("홍길동", (await tools[0].Handler(NoArgs, CancellationToken.None)).Text);
        sendRows = true;
        Assert.Contains("홍길동", (await tools[0].Handler(NoArgs, CancellationToken.None)).Text);
    }
}

/// <summary>
/// 진짜 Claude Code 로 끝까지 — 패널 전용 MCP 서버에 붙어 도구를 부르는지 본다.
/// Claude Code 사용량이 들므로 AURUM_CLAUDE_LIVE=1 일 때만 돈다 (그 밖에는 바로 통과).
/// </summary>
public class ClaudeCodeAskLiveTests
{
    [Fact]
    public async Task Ask_RealClaudeCode_CallsAurumToolsOverMcp()
    {
        if (Environment.GetEnvironmentVariable("AURUM_CLAUDE_LIVE") != "1"
            || ClaudeCodeAsk.FindClaude(null) is not { } claude)
            return;

        // Arrange — 가짜 스키마를 내주는 도구 둘 + 막혀야 하는 run_query
        var runQueryCalled = false;
        var tools = new[]
        {
            new McpTool("aurum_status", "Connection and tabs", Obj(), (_, _) =>
                Task.FromResult(McpToolResult.Ok("""{"connection":{"name":"test","dbKind":"PostgreSql"}}"""))),
            new McpTool("list_tables", "List tables", Obj(), (_, _) =>
                Task.FromResult(McpToolResult.Ok("""{"tables":["public.study","public.patient"]}"""))),
            new McpTool("describe_table", "Columns of a table",
                Obj(("table", "string")), (_, _) =>
                Task.FromResult(McpToolResult.Ok("""{"table":"public.study","columns":[{"name":"study_key","type":"bigint"},{"name":"study_dttm","type":"timestamp"}]}"""))),
            new McpTool("validate_sql", "Validate SQL", Obj(("sql", "string")), (_, _) =>
                Task.FromResult(McpToolResult.Ok("No unknown tables/columns."))),
            new McpTool("set_editor", "Put SQL into the editor", Obj(("sql", "string")), (_, _) =>
                Task.FromResult(McpToolResult.Ok("Tab 1 editor updated."))),
            new McpTool("run_query", "Run SQL", Obj(("sql", "string")), (_, _) =>
            {
                runQueryCalled = true;
                return Task.FromResult(McpToolResult.Ok("{}"));
            }),
        };
        var wrapped = AskPolicy.Wrap(tools, AskMode.Sql, () => false);
        var token = Guid.NewGuid().ToString("N");
        await using var server = new McpHttpServer(FreePort(), token,
            new McpDispatcher("aurum", "test", "test server", wrapped));
        server.Start();

        var dir = Directory.CreateTempSubdirectory("aurum-ask-live").FullName;
        var config = Path.Combine(dir, "mcp.json");
        await File.WriteAllTextAsync(config, new JsonObject
        {
            ["mcpServers"] = new JsonObject
            {
                ["aurum"] = new JsonObject
                {
                    ["type"] = "http",
                    ["url"] = server.Url,
                    ["headers"] = new JsonObject { ["Authorization"] = $"Bearer {token}" },
                },
            },
        }.ToJsonString());

        var observer = new RecordingObserver();
        var ask = new ClaudeCodeAsk();

        // Act
        await ask.AskAsync(claude, dir, config,
            AskPolicy.AllowedToolNames(AskMode.Sql, "aurum", tools.Select(t => t.Name)),
            "study 테이블에서 최근 7일 건수를 날짜별로 세는 SQL 을 에디터에 넣어줘",
            AskMode.Sql, false, new AskSettings { Model = "sonnet", Effort = "low" }, observer,
            new CancellationTokenSource(TimeSpan.FromMinutes(3)).Token);

        // Assert
        Assert.DoesNotContain(observer.Events, e => e.StartsWith("error:", StringComparison.Ordinal));
        Assert.Contains(observer.Events, e => e.StartsWith("tool:describe_table", StringComparison.Ordinal));
        Assert.Contains(observer.Events, e => e.StartsWith("tool:set_editor", StringComparison.Ordinal));
        Assert.False(runQueryCalled);
        Assert.NotNull(ask.SessionId);
    }

    private static JsonObject Obj(params (string Name, string Type)[] props)
    {
        var properties = new JsonObject();
        foreach (var (name, type) in props)
            properties[name] = new JsonObject { ["type"] = type };
        return new JsonObject { ["type"] = "object", ["properties"] = properties };
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}

internal sealed class RecordingObserver : IAskObserver
{
    public List<string> Events { get; } = [];

    public void Text(string text) => Events.Add($"text:{text}");

    public void ToolStarted(string tool, string inputJson) => Events.Add($"tool:{tool}:{inputJson}");

    public void ToolFinished(string tool, bool isError, string resultPreview) =>
        Events.Add($"done:{tool}:{(isError ? "error" : "ok")}");

    public void Notice(string message) => Events.Add($"notice:{message}");

    public void Error(string message) => Events.Add($"error:{message}");
}
