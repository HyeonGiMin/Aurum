using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PrismOne.Db.Core.Ask;

/// <summary>Ask 패널이 화면에 그릴 것 — Claude 가 무엇을 하는지 실시간으로 알린다.</summary>
public interface IAskObserver
{
    /// <summary>Claude 의 답변 텍스트 (끝난 블록 하나).</summary>
    void Text(string text);

    /// <summary>
    /// 쓰는 중인 답변 조각 (--include-partial-messages). 블록이 끝나면 같은 글이 <see cref="Text"/> 로 한 번 더 온다 —
    /// 화면은 조각을 미리보기로 쌓다가 완성본으로 바꾼다.
    /// </summary>
    void TextDelta(string delta) { }

    /// <summary>도구 호출 시작 (입력 JSON 포함).</summary>
    void ToolStarted(string tool, string inputJson);

    /// <summary>도구 호출 끝.</summary>
    void ToolFinished(string tool, bool isError, string resultPreview);

    /// <summary>알림 (답을 끝내지 못한 이유 등).</summary>
    void Notice(string message);

    /// <summary>오류 — 로그인 안 됨, 실행 실패 등.</summary>
    void Error(string message);
}

/// <summary>
/// Ask 패널의 두뇌 — 사용자의 Claude Code(<c>claude</c>)를 띄워 질문을 처리한다.
/// Claude Code 에 로그인한 계정(구독)으로 돌므로 API 키가 필요 없다.
///
/// VS Code 확장과 같은 방식: 대화(탭) 하나에 <c>claude -p --input-format stream-json</c> 프로세스 하나를 띄워 두고
/// 질문은 stdin 으로 한 줄씩 보낸다. 두 번째 질문부터는 시작 지연이 없고, 중지는 프로세스를 죽이지 않고
/// interrupt 요청으로 한다. 설정(모델·도구·MCP 설정)이 바뀌거나 프로세스가 죽으면 <c>--resume</c> 으로 다시 띄운다.
///
/// Claude Code 는 Aurum 의 패널 전용 MCP 서버(<paramref name="mcpConfigPath"/>)에만 붙고,
/// 기본 도구(파일·셸·웹)는 <c>--tools ""</c> 로 전부 끈다 — DB 조회 말고는 할 수 있는 게 없다.
/// </summary>
public sealed class ClaudeCodeAsk : IDisposable
{
    /// <summary>패널 전용 MCP 서버 이름 — 도구 이름이 mcp__aurum__list_tables 처럼 된다.</summary>
    public const string ServerName = "aurum";

    /// <summary>중지 요청 뒤 이만큼 안에 턴이 안 끝나면 프로세스를 끈다 (다음 질문 때 --resume 으로 다시 띄운다).</summary>
    private static readonly TimeSpan InterruptGrace = TimeSpan.FromSeconds(3);

    private static readonly TimeSpan StderrWait = TimeSpan.FromSeconds(1);

    /// <summary>모델 이름으로 받는 모양 (sonnet · claude-sonnet-4-5 · opus[1m]) — 그 밖은 인자로 넘기지 않는다.</summary>
    private static readonly Regex ModelName = new(@"^[A-Za-z0-9._\[\]-]{1,80}$", RegexOptions.CultureInvariant);

    /// <summary>한 턴의 끝 — 정상이거나, 이어 가려던 대화가 없어 새 대화로 다시 해야 하거나.</summary>
    private enum TurnOutcome
    {
        Done,
        ResumeTargetMissing,
    }

    public const string SystemPrompt =
        "You are the assistant built into Aurum, a desktop SQL client (PostgreSQL / Oracle / SQLite / MongoDB). " +
        "The user asks questions about the database they are connected to, in natural language, from a side panel " +
        "next to their editor. Your only tools are Aurum's: they drive its UI and the user watches everything " +
        "happen live. You cannot read files, run shell commands or browse the web.\n\n" +
        "How to work:\n" +
        "- Start with aurum_status to see the connection and DB kind; write SQL in that DB's dialect.\n" +
        "- Use list_tables (with a filter) and describe_table to find the right tables and columns. Never guess " +
        "table or column names.\n" +
        "- Check every query with validate_sql before handing it over or running it.\n" +
        "- When running queries, work in the dedicated 'Claude' tab (the default when `tab` is omitted; in SQL " +
        "mode get_editor without `tab` reads the user's current tab instead). Only touch another tab when the " +
        "user refers to it by number.\n" +
        "- Keep queries cheap: add a row limit for exploratory SELECTs and avoid full scans of large tables when a " +
        "filter is available.\n" +
        "- Writes (INSERT/UPDATE/DELETE/DDL) need the user's approval in a dialog and stay uncommitted unless the " +
        "user asked to commit. Only write when the user clearly asked for it.\n" +
        "- Each question starts with a bracketed [Mode: …] line from Aurum. Follow it for that question; a tool " +
        "the mode does not allow will be refused.\n\n" +
        "Answer in the user's language (usually Korean). Be brief: show the final SQL in a ```sql block and " +
        "explain in one or two sentences what it does or what the result means.";

    private ClaudeCodeProcess? _process;
    private string? _processKey;
    private bool _processResumed;   // 지금 프로세스를 --resume 으로 띄웠는지

    /// <summary>지금 이어 가는 Claude Code 세션. 없으면 다음 질문이 새 대화를 연다.</summary>
    public string? SessionId { get; private set; }

    /// <summary>띄워 둔 claude 프로세스 id (없거나 끝났으면 null) — 진단·테스트용.</summary>
    public int? ProcessId => _process is { HasExited: false } running ? running.Id : null;

    /// <summary>새 대화 — 세션을 버리고 띄워 둔 프로세스도 끈다.</summary>
    public void Reset()
    {
        Stop();
        SessionId = null;
    }

    /// <summary>띄워 둔 프로세스를 끈다. 세션은 남아 다음 질문이 --resume 으로 이어 간다.</summary>
    public void Stop()
    {
        _process?.Dispose();
        _process = null;
        _processKey = null;
        _processResumed = false;
    }

    public void Dispose() => Stop();

    /// <summary>
    /// 질문 하나를 끝까지 처리한다 (result 이벤트까지). 취소되면 interrupt 를 보내 턴을 끝내고
    /// <see cref="OperationCanceledException"/> 을 던진다 — 프로세스와 세션은 다음 질문에 그대로 쓴다.
    /// 이어 가려던 대화를 claude 가 찾지 못하면 알리고 새 대화로 한 번 다시 묻는다.
    /// <para>
    /// 일부러 <c>ConfigureAwait(false)</c> 를 쓰지 않는다 — <paramref name="observer"/> 는 부른 쪽 스레드(UI)에서 불린다.
    /// </para>
    /// </summary>
    public async Task AskAsync(
        string claudePath,
        string workingDirectory,
        string mcpConfigPath,
        IReadOnlyList<string> allowedTools,
        string question,
        AskMode mode,
        bool sendRows,
        AskSettings settings,
        IAskObserver observer,
        CancellationToken ct)
    {
        var start = new TurnStart(claudePath, workingDirectory, mcpConfigPath, allowedTools, settings,
            UserMessage(AskPolicy.TurnPreamble(mode, sendRows) + "\n\n" + question));
        if (await RunTurnAsync(start, observer, ct) == TurnOutcome.Done)
            return;

        SessionId = null;
        observer.Notice("이어 가던 대화를 Claude Code 에서 찾지 못해 새 대화로 다시 묻습니다 (앞 대화 내용은 이어지지 않습니다).");
        await RunTurnAsync(start, observer, ct);
    }

    private sealed record TurnStart(
        string ClaudePath,
        string WorkingDirectory,
        string McpConfigPath,
        IReadOnlyList<string> AllowedTools,
        AskSettings Settings,
        string Message);

    private async Task<TurnOutcome> RunTurnAsync(TurnStart start, IAskObserver observer, CancellationToken ct)
    {
        var process = await SendAsync(start);
        var reader = new ClaudeStreamReader(observer);
        try
        {
            while (!reader.GotResult)
            {
                if (await process.ReadLineAsync(ct) is not { } line)
                {
                    await ReportExitAsync(process, observer);
                    Remember(reader);
                    Stop();
                    return TurnOutcome.Done;
                }
                reader.Feed(line);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await InterruptAsync(process, reader);
            Remember(reader);
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Stop();   // 턴 도중 예외(화면 그리기 등) — 턴을 쥔 프로세스를 남기면 다음 질문에 그 턴의 줄이 섞인다
            throw;
        }

        if (reader.ResumeTargetMissing && _processResumed)
        {
            Stop();
            return TurnOutcome.ResumeTargetMissing;
        }
        Remember(reader);
        if (reader.ResultIsError)
            Stop();   // 로그인 만료 등 — 다음 질문은 새로 띄워 상태를 다시 읽게 한다
        return TurnOutcome.Done;
    }

    /// <summary>
    /// 질문 한 줄을 보낸다. 취소 토큰은 넘기지 않는다 — 한 줄이 반쯤 나가거나 나간 뒤 취소돼 턴이 몰래 도는 일이
    /// 없도록 쓰기는 끝까지 하고, 취소는 바로 뒤 읽기에서 interrupt 로 처리한다. 띄워 둔 프로세스가 그새
    /// 끝났으면 한 번만 새로 띄워 다시 보낸다.
    /// </summary>
    private async Task<ClaudeCodeProcess> SendAsync(TurnStart start)
    {
        var process = EnsureProcess(start);
        process.DrainPending();
        try
        {
            await process.SendAsync(start.Message, CancellationToken.None);
            return process;
        }
        catch (IOException)
        {
            Stop();
            process = EnsureProcess(start);
            await process.SendAsync(start.Message, CancellationToken.None);
            return process;
        }
    }

    /// <summary>
    /// claude 인자. 질문은 인자가 아니라 stdin 의 stream-json 메시지로 보낸다. 순수 함수라 테스트한다.
    /// </summary>
    public static IReadOnlyList<string> BuildArguments(
        string mcpConfigPath,
        IReadOnlyList<string> allowedTools,
        AskSettings settings,
        string? resumeSessionId)
    {
        var args = new List<string>
        {
            "-p",
            "--input-format", "stream-json",   // 질문을 stdin 으로 한 줄씩 — 프로세스를 계속 쓴다
            "--output-format", "stream-json",
            "--verbose",                       // stream-json 은 --verbose 가 있어야 도구 이벤트까지 나온다
            "--include-partial-messages",      // 답을 글자 단위로 (VS Code 확장처럼)
            "--tools", "",                     // 기본 도구(파일·셸·웹) 전부 끔
            "--mcp-config", mcpConfigPath,
            "--strict-mcp-config",             // 사용자가 등록해 둔 다른 MCP 서버는 쓰지 않는다
            "--allowedTools", string.Join(",", allowedTools),
            "--system-prompt", SystemPrompt,
            "--effort", settings.Effort,
        };
        if (settings.Model?.Trim() is { Length: > 0 } model && ModelName.IsMatch(model))
            args.AddRange(["--model", model]);
        if (resumeSessionId is not null)
            args.AddRange(["--resume", resumeSessionId]);
        return args;
    }

    /// <summary>
    /// 띄워 둔 프로세스를 그대로 써도 되는지 가르는 값 — 실행 파일·폴더·인자(세션 제외)가 같으면 같은 프로세스.
    /// 첫 질문 뒤 세션 id 가 생겨도 다시 띄우지 않는다.
    /// </summary>
    public static string ProcessKey(
        string claudePath,
        string workingDirectory,
        string mcpConfigPath,
        IReadOnlyList<string> allowedTools,
        AskSettings settings) =>
        string.Join('\u001f',
            [claudePath, workingDirectory, .. BuildArguments(mcpConfigPath, allowedTools, settings, null)]);

    /// <summary>stdin 으로 보낼 사용자 메시지 한 줄 (stream-json 입력).</summary>
    public static string UserMessage(string text) => new JsonObject
    {
        ["type"] = "user",
        ["message"] = new JsonObject
        {
            ["role"] = "user",
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
        },
        ["parent_tool_use_id"] = null,
        ["session_id"] = "",
    }.ToJsonString();

    /// <summary>도는 턴을 멈추는 제어 요청 한 줄 — 프로세스는 살아 있고 다음 질문을 받는다.</summary>
    public static string InterruptRequest(string requestId) => new JsonObject
    {
        ["type"] = "control_request",
        ["request_id"] = requestId,
        ["request"] = new JsonObject { ["subtype"] = "interrupt" },
    }.ToJsonString();

    private ClaudeCodeProcess EnsureProcess(TurnStart start)
    {
        var key = ProcessKey(start.ClaudePath, start.WorkingDirectory, start.McpConfigPath, start.AllowedTools, start.Settings);
        if (_process is { HasExited: false } running && _processKey == key)
            return running;
        Stop();
        _process = ClaudeCodeProcess.Start(start.ClaudePath, start.WorkingDirectory,
            BuildArguments(start.McpConfigPath, start.AllowedTools, start.Settings, SessionId));
        _processKey = key;
        _processResumed = SessionId is not null;
        return _process;
    }

    /// <summary>
    /// 중지 — interrupt 를 보내고 그 턴의 result 를 기다린다 (화면엔 더 그리지 않는다).
    /// 제때 안 끝나면 프로세스를 끈다.
    /// </summary>
    private async Task InterruptAsync(ClaudeCodeProcess process, ClaudeStreamReader reader)
    {
        reader.Muted = true;
        using var grace = new CancellationTokenSource(InterruptGrace);
        try
        {
            await process.SendAsync(InterruptRequest(Guid.NewGuid().ToString("N")), grace.Token);
            while (!reader.GotResult && await process.ReadLineAsync(grace.Token) is { } line)
                reader.Feed(line);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException
                                       or InvalidOperationException)
        {
            // 제때 못 끝냈거나 프로세스가 이미 정리됐다(앱 종료 중) — 아래에서 끈다
        }
        if (!reader.GotResult)
            Stop();
    }

    private static async Task ReportExitAsync(ClaudeCodeProcess process, IAskObserver observer)
    {
        await process.WaitForStderrAsync(StderrWait);
        var error = process.StderrTail;
        var code = process.ExitCode?.ToString() ?? "?";
        observer.Error(error.Length > 0
            ? $"Claude Code 가 끝나지 않고 멈췄습니다 (종료 코드 {code}): {Clip(error, 600)}"
            : $"Claude Code 가 답 없이 끝났습니다 (종료 코드 {code}).");
    }

    private void Remember(ClaudeStreamReader reader)
    {
        if (reader.SessionId is { } id)
            SessionId = id;
    }

    /// <summary>
    /// claude 실행 파일 찾기. GUI 앱은 셸의 PATH 를 물려받지 못하므로(특히 macOS)
    /// 설치 스크립트·npm·Homebrew 의 흔한 위치를 먼저 본다.
    /// </summary>
    public static string? FindClaude(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
            return File.Exists(configured) ? configured : null;

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var names = OperatingSystem.IsWindows() ? new[] { "claude.exe", "claude.cmd" } : ["claude"];
        var dirs = new List<string>
        {
            Path.Combine(home, ".local", "bin"),
            Path.Combine(home, ".claude", "local"),
        };
        if (OperatingSystem.IsWindows())
        {
            dirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm"));
        }
        else
        {
            dirs.AddRange(["/opt/homebrew/bin", "/usr/local/bin", Path.Combine(home, ".npm-global", "bin")]);
        }
        dirs.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));

        foreach (var dir in dirs)
        {
            foreach (var name in names)
            {
                var candidate = Path.Combine(dir, name);
                if (File.Exists(candidate))
                    return candidate;
            }
        }
        return null;
    }

    internal static string Clip(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";
}

/// <summary>
/// <c>claude -p --output-format stream-json</c> 의 줄(JSON 이벤트)을 패널 이벤트로 바꾼다. 질문(턴) 하나에 하나.
/// 모르는 이벤트·깨진 줄은 건너뛴다 (Claude Code 버전마다 이벤트가 늘어난다).
/// </summary>
public sealed class ClaudeStreamReader(IAskObserver observer)
{
    private const int PreviewChars = 160;
    private static readonly string ToolPrefix = $"mcp__{ClaudeCodeAsk.ServerName}__";

    private readonly Dictionary<string, string> _pendingTools = new(StringComparer.Ordinal);

    public string? SessionId { get; private set; }

    /// <summary>마지막 result 이벤트를 받았는지 (정상 종료든 오류든).</summary>
    public bool GotResult { get; private set; }

    /// <summary>result 가 오류였는지 (로그인 안 됨 등).</summary>
    public bool ResultIsError { get; private set; }

    /// <summary>
    /// --resume 하려던 대화를 claude 가 찾지 못했다 (<c>startup_failure_reason: resume_target_not_found</c>).
    /// 화면엔 알리지 않는다 — 부른 쪽이 새 대화로 다시 묻는다.
    /// </summary>
    public bool ResumeTargetMissing { get; private set; }

    /// <summary>켜면 화면에 아무것도 알리지 않고 세션·result 만 챙긴다 (중지한 뒤 턴이 끝나길 기다릴 때).</summary>
    public bool Muted { get; set; }

    public void Feed(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return;
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(line);
        }
        catch (JsonException)
        {
            return;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return;
            if (Str(root, "session_id") is { Length: > 0 } session)
                SessionId = session;
            if (Muted)
            {
                GotResult |= Str(root, "type") == "result";
                return;
            }

            switch (Str(root, "type"))
            {
                case "system" when Str(root, "subtype") == "init":
                    CheckMcpConnected(root);
                    break;
                case "stream_event":
                    OnStreamEvent(root);
                    break;
                case "assistant":
                    OnAssistant(root);
                    break;
                case "user":
                    OnToolResults(root);
                    break;
                case "result":
                    OnResult(root);
                    break;
            }
        }
    }

    private void CheckMcpConnected(JsonElement init)
    {
        if (!init.TryGetProperty("mcp_servers", out var servers) || servers.ValueKind != JsonValueKind.Array)
            return;
        foreach (var server in servers.EnumerateArray())
        {
            if (Str(server, "name") == ClaudeCodeAsk.ServerName && Str(server, "status") is { } status
                && status != "connected")
            {
                observer.Error($"Claude Code 가 Aurum 에 연결하지 못했습니다 (MCP 상태: {status}).");
            }
        }
    }

    /// <summary>--include-partial-messages 의 조각 — 글 조각만 미리보기로 넘긴다.</summary>
    private void OnStreamEvent(JsonElement root)
    {
        if (root.TryGetProperty("event", out var ev)
            && ev.ValueKind == JsonValueKind.Object
            && Str(ev, "type") == "content_block_delta"
            && ev.TryGetProperty("delta", out var delta)
            && delta.ValueKind == JsonValueKind.Object
            && Str(delta, "type") == "text_delta"
            && Str(delta, "text") is { Length: > 0 } text)
        {
            observer.TextDelta(text);
        }
    }

    private void OnAssistant(JsonElement root)
    {
        foreach (var block in Content(root))
        {
            switch (Str(block, "type"))
            {
                case "text" when Str(block, "text") is { } text && !string.IsNullOrWhiteSpace(text):
                    observer.Text(text);
                    break;
                case "tool_use":
                    var name = DisplayName(Str(block, "name") ?? "?");
                    if (Str(block, "id") is { } id)
                        _pendingTools[id] = name;
                    var input = block.TryGetProperty("input", out var i) ? i.GetRawText() : "{}";
                    observer.ToolStarted(name, input);
                    break;
            }
        }
    }

    private void OnToolResults(JsonElement root)
    {
        foreach (var block in Content(root))
        {
            if (Str(block, "type") != "tool_result")
                continue;
            var id = Str(block, "tool_use_id") ?? "";
            var name = _pendingTools.Remove(id, out var n) ? n : "?";
            var isError = block.TryGetProperty("is_error", out var e) && e.ValueKind == JsonValueKind.True;
            observer.ToolFinished(name, isError, Preview(ResultText(block)));
        }
    }

    private void OnResult(JsonElement root)
    {
        GotResult = true;
        var isError = root.TryGetProperty("is_error", out var e) && e.ValueKind == JsonValueKind.True;
        var subtype = Str(root, "subtype") ?? "";
        if (!isError && subtype == "success")
            return;
        ResultIsError = true;
        if (Str(root, "startup_failure_reason") == "resume_target_not_found")
        {
            ResumeTargetMissing = true;
            return;
        }

        var message = Str(root, "result") is { Length: > 0 } text ? text
            : Errors(root) is { Length: > 0 } errors ? errors
            : subtype;
        if (message.Contains("/login", StringComparison.OrdinalIgnoreCase)
            || message.Contains("API key", StringComparison.OrdinalIgnoreCase))
        {
            observer.Error("Claude Code 에 로그인되어 있지 않습니다. 터미널에서 `claude` 를 한 번 실행해 로그인해 주세요.\n" +
                           ClaudeCodeAsk.Clip(message, 300));
        }
        else if (subtype == "error_max_turns")
        {
            observer.Notice("도구 호출 횟수 한도에서 멈췄습니다. 질문을 좁혀 다시 물어 주세요.");
        }
        else
        {
            observer.Error("Claude Code 오류: " + ClaudeCodeAsk.Clip(message, 600));
        }
    }

    /// <summary>result 의 <c>errors</c> 배열 (시작하다 실패했을 때 이유가 여기 온다).</summary>
    private static string Errors(JsonElement root) =>
        root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array
            ? string.Join(" / ", errors.EnumerateArray()
                .Where(e => e.ValueKind == JsonValueKind.String)
                .Select(e => e.GetString()))
            : "";

    private static IEnumerable<JsonElement> Content(JsonElement root) =>
        root.TryGetProperty("message", out var message)
        && message.ValueKind == JsonValueKind.Object
        && message.TryGetProperty("content", out var content)
        && content.ValueKind == JsonValueKind.Array
            ? content.EnumerateArray().ToList()
            : [];

    private static string ResultText(JsonElement block)
    {
        if (!block.TryGetProperty("content", out var content))
            return "";
        if (content.ValueKind == JsonValueKind.String)
            return content.GetString() ?? "";
        if (content.ValueKind != JsonValueKind.Array)
            return "";
        return string.Join(" ", content.EnumerateArray()
            .Where(c => c.ValueKind == JsonValueKind.Object && Str(c, "type") == "text")
            .Select(c => Str(c, "text")));
    }

    private static string DisplayName(string name) =>
        name.StartsWith(ToolPrefix, StringComparison.Ordinal) ? name[ToolPrefix.Length..] : name;

    private static string Preview(string text)
    {
        var oneLine = text.ReplaceLineEndings(" ");
        return oneLine.Length <= PreviewChars ? oneLine : oneLine[..PreviewChars] + "…";
    }

    private static string? Str(JsonElement element, string name) =>
        element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
