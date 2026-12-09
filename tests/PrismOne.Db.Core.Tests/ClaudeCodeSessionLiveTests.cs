using System.Diagnostics;
using PrismOne.Db.Core.Ask;

namespace PrismOne.Db.Core.Tests;

/// <summary>
/// 진짜 Claude Code 로 세션 관리를 끝까지 — 띄워 둔 프로세스를 다시 쓰는지, 중지·설정 변경·프로세스 죽음 뒤에도
/// 같은 대화를 잇는지, 새 대화·Dispose 가 프로세스를 남기지 않는지. 사용량이 들므로 AURUM_CLAUDE_LIVE=1 일 때만 돈다.
/// </summary>
public sealed class ClaudeCodeSessionLiveTests : IDisposable
{
    private static readonly TimeSpan TurnTimeout = TimeSpan.FromMinutes(2);

    private readonly string _dir = Directory.CreateTempSubdirectory("aurum-ask-session").FullName;
    private readonly ClaudeCodeAsk _ask = new();
    private AskSettings _settings = new() { Model = "haiku", Effort = "low" };

    private static string? Claude =>
        Environment.GetEnvironmentVariable("AURUM_CLAUDE_LIVE") == "1" ? ClaudeCodeAsk.FindClaude(null) : null;

    private string McpConfig
    {
        get
        {
            var path = Path.Combine(_dir, "mcp.json");
            if (!File.Exists(path))
                File.WriteAllText(path, """{"mcpServers":{}}""");
            return path;
        }
    }

    public void Dispose()
    {
        _ask.Dispose();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // claude 가 아직 폴더를 쥐고 있을 수 있다 — 임시 폴더라 남아도 된다
        }
    }

    private async Task<RecordingObserver> Ask(string question, CancellationToken ct = default)
    {
        var observer = new RecordingObserver();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TurnTimeout);
        await _ask.AskAsync(Claude!, _dir, McpConfig, [], question, AskMode.Sql, false, _settings, observer, timeout.Token);
        return observer;
    }

    private static string Answer(RecordingObserver o) =>
        string.Concat(o.Events.Where(e => e.StartsWith("text:", StringComparison.Ordinal)));

    private static void NoErrors(RecordingObserver o) =>
        Assert.DoesNotContain(o.Events, e => e.StartsWith("error:", StringComparison.Ordinal));

    private static bool IsAlive(int pid)
    {
        try
        {
            return !Process.GetProcessById(pid).HasExited;
        }
        catch (ArgumentException)
        {
            return false;   // 그 id 의 프로세스가 없다
        }
    }

    [Fact]
    public async Task Session_SurvivesTurnsInterruptSettingsChangeAndCrash()
    {
        if (Claude is null)
            return;

        // 1) 첫 질문 — 프로세스가 뜨고 세션이 생긴다
        var first = await Ask("Remember the code word PENGUIN. Reply with only: OK");
        NoErrors(first);
        var session = _ask.SessionId;
        var pid = _ask.ProcessId;
        Assert.NotNull(session);
        Assert.NotNull(pid);

        // 2) 두 번째 질문 — 같은 프로세스·같은 세션, 앞 대화를 기억한다
        var second = await Ask("What was the code word? Reply with only the word.");
        NoErrors(second);
        Assert.Equal(pid, _ask.ProcessId);
        Assert.Equal(session, _ask.SessionId);
        Assert.Contains("PENGUIN", Answer(second), StringComparison.OrdinalIgnoreCase);

        // 3) 답하는 도중 중지 — OperationCanceledException, 프로세스·세션은 그대로 다음 질문을 받는다
        using (var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4)))
        {
            var stopped = new RecordingObserver();
            var started = Stopwatch.StartNew();
            var ex = await Record.ExceptionAsync(() => _ask.AskAsync(Claude!, _dir, McpConfig, [],
                "Write 80 different example SQL queries for a hospital database, each in its own ```sql block with a long explanation paragraph.", AskMode.Sql, false, _settings,
                stopped, stop.Token));
            Assert.True(ex is OperationCanceledException,
                $"not stopped after {started.ElapsedMilliseconds} ms; events: " + string.Join(" | ", stopped.Events.Take(12)));
        }
        var afterStop = await Ask("What was the code word? Reply with only the word.");
        NoErrors(afterStop);
        Assert.Equal(session, _ask.SessionId);
        Assert.Contains("PENGUIN", Answer(afterStop), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("```sql", Answer(afterStop), StringComparison.Ordinal);   // 앞 턴 잔여물이 섞이지 않는다
        var pidAfterStop = _ask.ProcessId!.Value;

        // 4) 설정이 바뀌면 새 프로세스로 — --resume 이라 같은 대화를 잇는다
        _settings = _settings with { Effort = "medium" };
        var afterSettings = await Ask("What was the code word? Reply with only the word.");
        NoErrors(afterSettings);
        Assert.NotEqual(pidAfterStop, _ask.ProcessId);
        Assert.False(IsAlive(pidAfterStop));                    // 옛 프로세스는 남기지 않는다
        Assert.Contains("PENGUIN", Answer(afterSettings), StringComparison.OrdinalIgnoreCase);

        // 5) 프로세스가 밖에서 죽어도 — 다음 질문이 다시 띄워 같은 대화를 잇는다
        var victim = _ask.ProcessId!.Value;
        Process.GetProcessById(victim).Kill(entireProcessTree: true);
        await Task.Delay(500);
        var afterCrash = await Ask("What was the code word? Reply with only the word.");
        NoErrors(afterCrash);
        Assert.NotEqual(victim, _ask.ProcessId);
        Assert.Contains("PENGUIN", Answer(afterCrash), StringComparison.OrdinalIgnoreCase);

        // 6) 새 대화 — 프로세스를 끄고 세션을 버린다
        var beforeReset = _ask.ProcessId!.Value;
        _ask.Reset();
        Assert.Null(_ask.SessionId);
        Assert.Null(_ask.ProcessId);
        await Task.Delay(500);
        Assert.False(IsAlive(beforeReset));
        var fresh = await Ask("Reply with only: OK");
        NoErrors(fresh);
        Assert.NotEqual(session, _ask.SessionId);

        // 7) Dispose — 띄워 둔 프로세스를 남기지 않는다
        var last = _ask.ProcessId!.Value;
        _ask.Dispose();
        await Task.Delay(500);
        Assert.False(IsAlive(last));
    }

    [Fact]
    public async Task Session_WhoseTranscriptIsGone_StartsFreshInsteadOfFailingForever()
    {
        if (Claude is null)
            return;

        // 이 테스트가 만든 대화의 기록 파일을 지워 "--resume 할 대화가 없는" 상황을 만든다
        var first = await Ask("Reply with only: OK");
        NoErrors(first);
        var gone = _ask.SessionId!;
        _ask.Stop();
        var projects = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "projects");
        var transcripts = Directory.GetFiles(projects, gone + ".jsonl", SearchOption.AllDirectories);
        Assert.NotEmpty(transcripts);
        foreach (var file in transcripts)
            File.Delete(file);

        // 다음 질문 — 오류로 멈추지 않고 알린 뒤 새 대화로 답한다, 그다음 질문도 계속 된다
        var retried = await Ask("Reply with only: AGAIN");
        NoErrors(retried);
        Assert.Contains(retried.Events, e => e.StartsWith("notice:이어 가던 대화를", StringComparison.Ordinal));
        Assert.Contains("AGAIN", Answer(retried), StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(gone, _ask.SessionId);

        var next = await Ask("Reply with only: NEXT");
        NoErrors(next);
        Assert.Contains("NEXT", Answer(next), StringComparison.OrdinalIgnoreCase);
    }
}
