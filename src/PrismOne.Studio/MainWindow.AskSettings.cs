using System;
using System.ComponentModel;
using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Interactivity;
using PrismOne.Db.Core.Ask;

namespace PrismOne.Studio;

/// <summary>
/// Ask 패널 머리의 ⚙ — 모델·생각 깊이(effort)·Claude Code 로그인·claude 경로를 패널 안에서 바꾼다.
/// 설정은 ~/.prismone-studio/ask.json 에 남고, 바뀐 설정은 다음 질문 때 claude 를 --resume 으로 다시 띄워 적용한다.
/// </summary>
public partial class MainWindow
{
    private static readonly (string? Value, string Label)[] AskModels =
    [
        (null, "기본 (Claude Code 설정)"),
        ("sonnet", "Sonnet"),
        ("opus", "Opus"),
        ("haiku", "Haiku — 가장 빠름"),
    ];

    private static readonly (string Value, string Label)[] AskEfforts =
    [
        ("low", "빠르게 (low)"),
        ("medium", "보통 (medium)"),
        ("high", "깊게 (high)"),
    ];

    private void OnAskSettingsClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control anchor)
            return;
        var flyout = new MenuFlyout();

        var model = new MenuItem { Header = "모델" };
        foreach (var (value, label) in AskModels)
        {
            var item = new MenuItem { Header = Checked(SameModel(value), label) };
            item.Click += (_, _) => ApplyAskSettings(_askSettings with { Model = value }, $"모델: {label}");
            model.Items.Add(item);
        }
        flyout.Items.Add(model);

        var effort = new MenuItem { Header = "생각 깊이" };
        foreach (var (value, label) in AskEfforts)
        {
            var item = new MenuItem { Header = Checked(_askSettings.Effort == value, label) };
            item.Click += (_, _) => ApplyAskSettings(_askSettings with { Effort = value }, $"생각 깊이: {label}");
            effort.Items.Add(item);
        }
        flyout.Items.Add(effort);
        flyout.Items.Add(new Separator());

        var login = new MenuItem { Header = "Claude Code 로그인 (터미널 열기)…" };
        login.Click += (_, _) => OpenClaudeLoginTerminal();
        flyout.Items.Add(login);
        flyout.Items.Add(new MenuItem
        {
            Header = ClaudePath is { } path ? $"claude: {path}" : "claude: 찾지 못함",
            IsEnabled = false,
        });
        var setPath = new MenuItem { Header = "claude 경로 직접 지정…" };
        setPath.Click += (_, _) =>
        {
            AskClaudePathInput.Text = _askSettings.ClaudePath ?? ClaudePath ?? "";
            AskSetupBox.IsVisible = true;
            AskClaudePathInput.Focus();
        };
        flyout.Items.Add(setPath);

        flyout.ShowAt(anchor);
    }

    private static string Checked(bool on, string label) => (on ? "✓  " : "     ") + label;

    private bool SameModel(string? value) =>
        string.Equals(
            string.IsNullOrWhiteSpace(_askSettings.Model) ? null : _askSettings.Model.Trim(),
            value,
            StringComparison.OrdinalIgnoreCase);

    private void ApplyAskSettings(AskSettings next, string what)
    {
        SaveAskSettings(next);
        UpdateAskModelLabel();
        StatusLabel.Text = AskBusy
            ? $"Ask {what} — 지금 답하는 질문이 끝난 뒤 다음 질문부터 적용됩니다"
            : $"Ask {what} — 다음 질문부터 적용됩니다";
    }

    /// <summary>패널 제목 옆의 작은 글 — 지금 쓰는 모델과 생각 깊이.</summary>
    private void UpdateAskModelLabel()
    {
        var model = string.IsNullOrWhiteSpace(_askSettings.Model) ? "기본 모델" : _askSettings.Model.Trim();
        AskModelLabel.Text = $"{model} · {_askSettings.Effort}";
    }

    /// <summary>
    /// 로그인은 Claude Code 가 한다 — 터미널에서 claude 를 띄워 주고 /login 을 안내한다
    /// (Aurum 은 토큰을 다루지 않는다). 로그인한 뒤 다음 질문이 claude 를 새로 띄워 새 로그인을 쓴다.
    /// </summary>
    private void OpenClaudeLoginTerminal()
    {
        if (ClaudePath is not { } claude)
        {
            AskSetupBox.IsVisible = true;
            AskClaudePathInput.Focus();
            return;
        }
        try
        {
            Process.Start(LoginTerminal(claude))?.Dispose();
            foreach (var tab in _askTabs.Values)
            {
                if (!ReferenceEquals(tab, _askRunning))
                    tab.Claude.Stop();   // 로그인 뒤 새 프로세스가 새 계정 정보를 읽게
            }
            StatusLabel.Text = "터미널에서 /login 을 입력해 로그인한 뒤, 다시 질문해 주세요";
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            StatusLabel.Text = $"터미널을 열지 못했습니다 — 직접 터미널에서 claude 를 실행해 /login 해 주세요 ({ex.Message})";
        }
    }

    private static ProcessStartInfo LoginTerminal(string claude)
    {
        if (OperatingSystem.IsWindows())
        {
            // start "제목" cmd /k claude — 새 콘솔 창에서 claude 를 띄워 둔다
            var start = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true };
            foreach (var arg in new[] { "/c", "start", "Claude Code", "cmd.exe", "/k", claude })
                start.ArgumentList.Add(arg);
            return start;
        }
        if (OperatingSystem.IsMacOS())
        {
            var start = new ProcessStartInfo("open") { UseShellExecute = false };
            foreach (var arg in new[] { "-a", "Terminal", claude })
                start.ArgumentList.Add(arg);
            return start;
        }
        var linux = new ProcessStartInfo("x-terminal-emulator") { UseShellExecute = false };
        linux.ArgumentList.Add("-e");
        linux.ArgumentList.Add(claude);
        return linux;
    }
}
