using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace PrismOne.Db.Core.Ask;

/// <summary>Ask 패널이 화면에 그릴 것 — Claude 가 무엇을 하는지 실시간으로 알린다.</summary>
public interface IAskObserver
{
    /// <summary>Claude 의 답변 텍스트.</summary>
    void Text(string text);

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
/// Ask 패널의 두뇌 — 사용자의 Claude Code(<c>claude -p</c>)를 띄워 질문 하나를 처리한다.
/// Claude Code 에 로그인한 계정(구독)으로 돌므로 API 키가 필요 없다.
///
/// Claude Code 는 Aurum 의 패널 전용 MCP 서버(<paramref name="mcpConfigPath"/>)에만 붙고,
/// 기본 도구(파일·셸·웹)는 <c>--tools ""</c> 로 전부 끈다 — DB 조회 말고는 할 수 있는 게 없다.
/// 대화는 Claude Code 세션으로 이어 간다 (<c>--resume</c>).
/// </summary>
public sealed class ClaudeCodeAsk
{
    /// <summary>패널 전용 MCP 서버 이름 — 도구 이름이 mcp__aurum__list_tables 처럼 된다.</summary>
    public const string ServerName = "aurum";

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
        "- Work in the dedicated 'Claude' tab (the default when `tab` is omitted). Only touch another tab when the " +
        "user refers to it by number.\n" +
        "- Keep queries cheap: add a row limit for exploratory SELECTs and avoid full scans of large tables when a " +
        "filter is available.\n" +
        "- Writes (INSERT/UPDATE/DELETE/DDL) need the user's approval in a dialog and stay uncommitted unless the " +
        "user asked to commit. Only write when the user clearly asked for it.\n" +
        "- Each question starts with a bracketed [Mode: …] line from Aurum. Follow it for that question; a tool " +
        "the mode does not allow will be refused.\n\n" +
        "Answer in the user's language (usually Korean). Be brief: show the final SQL in a ```sql block and " +
        "explain in one or two sentences what it does or what the result means.";

    /// <summary>지금 이어 가는 Claude Code 세션. 없으면 다음 질문이 새 대화를 연다.</summary>
    public string? SessionId { get; private set; }

    public void Reset() => SessionId = null;

    /// <summary>
    /// 질문 하나를 끝까지 처리한다. 취소되면 claude 프로세스를 끝내고
    /// <see cref="OperationCanceledException"/> 을 던진다.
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
        var prompt = AskPolicy.TurnPreamble(mode, sendRows) + "\n\n" + question;
        var start = new ProcessStartInfo(claudePath)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in BuildArguments(prompt, mcpConfigPath, allowedTools, settings, SessionId))
            start.ArgumentList.Add(arg);

        using var process = new Process { StartInfo = start };
        process.Start();
        process.StandardInput.Close();   // 질문은 인자로 넘겼다 — 입력을 기다리지 않게
        var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);

        var reader = new ClaudeStreamReader(observer);
        try
        {
            while (await process.StandardOutput.ReadLineAsync(ct) is { } line)
                reader.Feed(line);
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            // 중지해도 세션은 남는다 — 다음 질문은 거기서 이어 간다
            if (reader.SessionId is { } partial)
                SessionId = partial;
            throw;
        }

        if (reader.SessionId is { } id)
            SessionId = id;
        if (reader.GotResult)
            return;

        var error = (await stderr).Trim();
        observer.Error(error.Length > 0
            ? $"Claude Code 가 끝나지 않고 멈췄습니다 (종료 코드 {process.ExitCode}): {Clip(error, 600)}"
            : $"Claude Code 가 답 없이 끝났습니다 (종료 코드 {process.ExitCode}).");
    }

    /// <summary>claude 인자. 순수 함수라 테스트한다.</summary>
    public static IReadOnlyList<string> BuildArguments(
        string prompt,
        string mcpConfigPath,
        IReadOnlyList<string> allowedTools,
        AskSettings settings,
        string? resumeSessionId)
    {
        var args = new List<string>
        {
            "-p", prompt,
            "--output-format", "stream-json",
            "--verbose",                       // stream-json 은 --verbose 가 있어야 도구 이벤트까지 나온다
            "--tools", "",                     // 기본 도구(파일·셸·웹) 전부 끔
            "--mcp-config", mcpConfigPath,
            "--strict-mcp-config",             // 사용자가 등록해 둔 다른 MCP 서버는 쓰지 않는다
            "--allowedTools", string.Join(",", allowedTools),
            "--system-prompt", SystemPrompt,
            "--effort", settings.Effort,
        };
        if (!string.IsNullOrWhiteSpace(settings.Model))
            args.AddRange(["--model", settings.Model.Trim()]);
        if (resumeSessionId is not null)
            args.AddRange(["--resume", resumeSessionId]);
        return args;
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

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // 이미 끝났다
        }
    }

    internal static string Clip(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";
}

/// <summary>
/// <c>claude -p --output-format stream-json</c> 의 줄(JSON 이벤트)을 패널 이벤트로 바꾼다.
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

            switch (Str(root, "type"))
            {
                case "system" when Str(root, "subtype") == "init":
                    CheckMcpConnected(root);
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

        var message = Str(root, "result") is { Length: > 0 } text ? text : subtype;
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
