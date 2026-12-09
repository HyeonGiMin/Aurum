using System.Diagnostics;
using System.Text;
using System.Threading.Channels;

namespace PrismOne.Db.Core.Ask;

/// <summary>
/// 띄워 둔 <c>claude</c> 프로세스 하나 — stdin 으로 stream-json 메시지를 한 줄씩 보내고,
/// stdout 의 이벤트 줄을 순서대로 꺼내 준다. VS Code 확장처럼 대화 하나에 프로세스 하나를 계속 쓴다.
/// </summary>
internal sealed class ClaudeCodeProcess : IDisposable
{
    private const int StderrTailChars = 4000;

    private readonly Process _process;
    private readonly Channel<string> _lines = Channel.CreateUnbounded<string>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private readonly StringBuilder _stderr = new();
    private readonly Task _stderrPump;
    private volatile bool _disposed;

    private ClaudeCodeProcess(Process process)
    {
        _process = process;
        // 펌프는 UI 스레드에 매이지 않게 스레드 풀에서 — 조각마다 UI 로 건너뛰지 않는다
        _ = Task.Run(PumpStdoutAsync);
        _stderrPump = Task.Run(PumpStderrAsync);
    }

    /// <summary>프로세스를 띄운다. 실행 파일이 없거나 못 띄우면 Win32Exception 이 그대로 나간다.</summary>
    public static ClaudeCodeProcess Start(string claudePath, string workingDirectory, IReadOnlyList<string> args)
    {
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
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        };
        foreach (var arg in args)
            start.ArgumentList.Add(arg);

        var process = new Process { StartInfo = start };
        process.Start();
        return new ClaudeCodeProcess(process);
    }

    public bool HasExited
    {
        get
        {
            try
            {
                return _process.HasExited;
            }
            catch (InvalidOperationException)
            {
                return true;
            }
        }
    }

    public int? ExitCode
    {
        get
        {
            try
            {
                return _process.HasExited ? _process.ExitCode : null;
            }
            catch (InvalidOperationException)
            {
                return null;   // 이미 정리됐다
            }
        }
    }

    public int Id => _process.Id;

    /// <summary>stderr 끝부분 — 프로세스가 답 없이 끝났을 때 이유를 보여 준다.</summary>
    public string StderrTail
    {
        get
        {
            lock (_stderr)
                return _stderr.ToString().Trim();
        }
    }

    /// <summary>
    /// 메시지 한 줄을 보낸다. 프로세스가 끝났거나 이미 정리됐으면(앱 종료 중 등) <see cref="IOException"/> 하나로 알린다.
    /// </summary>
    public async Task SendAsync(string jsonLine, CancellationToken ct)
    {
        if (_disposed)
            throw new IOException("claude 프로세스가 이미 꺼졌습니다.");
        try
        {
            await _process.StandardInput.WriteLineAsync(jsonLine.AsMemory(), ct);
            await _process.StandardInput.FlushAsync(ct);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
        {
            throw new IOException("claude 프로세스가 이미 꺼졌습니다.", ex);
        }
    }

    /// <summary>다음 이벤트 줄. 프로세스가 끝났거나 정리돼 더 올 줄이 없으면 null.</summary>
    public async Task<string?> ReadLineAsync(CancellationToken ct)
    {
        if (_disposed && !_lines.Reader.TryPeek(out _))
            return null;
        try
        {
            return await _lines.Reader.ReadAsync(ct);
        }
        catch (ChannelClosedException)
        {
            return null;
        }
    }

    /// <summary>
    /// 아직 안 읽은 줄을 버린다 — 질문을 보내기 직전에 불러, 앞 턴이 끝난 뒤 늦게 온 이벤트가
    /// 다음 턴에 섞이지 않게 한다. 버린 줄 수를 돌려준다.
    /// </summary>
    public int DrainPending()
    {
        var dropped = 0;
        while (_lines.Reader.TryRead(out _))
            dropped++;
        return dropped;
    }

    /// <summary>stderr 를 다 읽을 때까지 잠깐 기다린다 (끝난 이유를 보여 주기 전).</summary>
    public Task WaitForStderrAsync(TimeSpan timeout) => Task.WhenAny(_stderrPump, Task.Delay(timeout));

    public void Dispose()
    {
        _disposed = true;
        try
        {
            if (!_process.HasExited)
                _process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // 이미 끝났거나 끝나는 중이다
        }
        _process.Dispose();
    }

    private async Task PumpStdoutAsync()
    {
        try
        {
            while (await _process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line)
                await _lines.Writer.WriteAsync(line).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException
                                       or OperationCanceledException)
        {
            // 프로세스를 끈 뒤의 읽기 실패 — 아래에서 채널을 닫아 읽는 쪽에 끝났음을 알린다
        }
        finally
        {
            _lines.Writer.TryComplete();
        }
    }

    private async Task PumpStderrAsync()
    {
        try
        {
            var buffer = new char[1024];
            int read;
            while ((read = await _process.StandardError.ReadAsync(buffer.AsMemory()).ConfigureAwait(false)) > 0)
            {
                lock (_stderr)
                {
                    _stderr.Append(buffer, 0, read);
                    if (_stderr.Length > StderrTailChars)
                        _stderr.Remove(0, _stderr.Length - StderrTailChars);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException
                                       or OperationCanceledException)
        {
            // 프로세스를 끈 뒤의 읽기 실패 — 남은 stderr 로 충분하다
        }
    }
}
