using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Ellipse = Avalonia.Controls.Shapes.Ellipse;
using Avalonia.Threading;
using PrismOne.Db.Core.Ask;
using PrismOne.Db.Core.Mcp;

namespace PrismOne.Studio;

/// <summary>
/// Ask 패널 — 메인 창 오른쪽에서 자연어로 묻는다 (View > Ask Claude, Alt+2).
/// 사용자의 <b>Claude Code</b>(<c>claude -p</c>)를 띄워 쓴다 — Claude Code 에 로그인한 계정으로 돌고 API 키는 없다.
///
/// 탭이 둘이고 <b>서로 완전히 따로</b>다 (대화 기록 · Claude Code 세션 · MCP 서버 · 스크롤 위치 · 쓰던 글):
/// <list type="bullet">
/// <item><b>SQL 작성</b>: Claude 가 스키마를 보고 SQL 을 Claude 탭 에디터에 넣는다. 실행은 사용자가 F9.</item>
/// <item><b>데이터 질문</b>: Claude 가 직접 실행하고 결과를 보고 답한다. 결과 값은 "결과 값 공유" 를
///   켰을 때만 넘어간다 (기본은 컬럼·행 수만).</item>
/// </list>
/// Claude Code 는 그 탭 전용 MCP 서버(임의 포트·임의 토큰, 처음 질문할 때 켜짐)에만 붙는다. 도구는
/// Tools > MCP Server 와 같은 것(<see cref="BuildMcpTools"/>)이라 승인 창·감사 로그·"조작 중" 잠금이 그대로 붙고,
/// 탭의 제한(SQL 작성 탭은 실행 불가)·결과 값 가리기는 그 서버가 강제한다 (<see cref="AskPolicy.Wrap"/>).
///
/// 질문은 패널 전체에서 <b>한 번에 하나</b>만 돈다 — 두 탭이 같은 Claude 탭 에디터·같은 접속을 쓰기 때문에
/// 동시에 돌면 서로의 SQL 을 덮어쓴다. 한 탭이 답하는 동안 다른 탭은 읽고 글을 써 둘 수 있지만 보내기는 잠긴다
/// (답하는 탭에는 깜빡이는 점이 붙는다).
/// </summary>
public partial class MainWindow
{
    private const double AskPanelWidth = 420;

    private AskSettings _askSettings = AskSettings.Load();
    private readonly Dictionary<AskMode, AskTabState> _askTabs = [];
    private AskTabState? _askTab;        // 지금 보고 있는 탭
    private AskTabState? _askRunning;    // 답하는 중인 탭 (패널 전체에서 하나)
    private CancellationTokenSource? _askCts;

    private bool AskBusy => _askCts is not null;

    private static string AskHomeDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".prismone-studio");

    /// <summary>탭 하나의 모든 것 — 다른 탭과 나눠 쓰는 것은 입력 상자뿐이다 (쓰던 글은 탭별로 보관).</summary>
    private sealed class AskTabState(AskTabInfo info)
    {
        public AskTabInfo Info { get; } = info;
        public AskMode Mode => Info.Mode;

        // Claude Code 세션 (--resume) 과 이 탭 전용 MCP 서버
        public ClaudeCodeAsk Claude { get; } = new();
        public McpHttpServer? Server { get; set; }
        public string? McpConfigPath { get; set; }
        /// <summary>지금 도는 질문을 보낼 때의 "결과 값 공유" — 서버가 도구를 부를 때마다 본다.</summary>
        public bool TurnSendRows { get; set; }

        public string Draft { get; set; } = "";
        public string? LastQuestion { get; set; }
        public AskTurnView? Turn { get; set; }
        public AskScrollFollow Follow { get; } = new();
        /// <summary>테마가 바뀌면 다시 칠할 것 (SQL 색).</summary>
        public List<Action> ThemeRefreshers { get; } = [];

        // 화면
        public Button TabButton { get; } = new() { Classes = { "askTab" } };
        public Ellipse BusyDot { get; } = new() { Classes = { "askBusyDot" }, IsVisible = false };
        public Grid Page { get; } = new() { IsVisible = false };
        public ScrollViewer Scroll { get; } = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        public StackPanel Log { get; } = new() { Spacing = 18, Margin = new Thickness(14, 16, 14, 14) };
        public StackPanel Empty { get; } = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(24, 0, 24, 24), Spacing = 8 };
        public Button Jump { get; } = new() { Classes = { "askJump" }, Content = "↓ 최신 답변으로", IsVisible = false };
    }

    // ---------- 패널 열기/닫기 ----------

    /// <summary>패널 닫기 단추 — 열려 있으면 닫고, 닫혀 있으면 마지막에 본 탭으로 연다.</summary>
    private void OnMenuToggleAsk(object? sender, RoutedEventArgs e) => SetAskPanelVisible(!AskPanel.IsVisible);

    private void OnMenuAskSql(object? sender, RoutedEventArgs e) => ToggleAskTab(AskMode.Sql);

    private void OnMenuAskData(object? sender, RoutedEventArgs e) => ToggleAskTab(AskMode.Agent);

    /// <summary>
    /// 탭마다 따로 여는 단추·단축키 (Alt+2 SQL 작성 / Alt+3 데이터 질문) — 패널을 연 뒤 탭을 또 고르지 않게.
    /// 이미 그 탭이 보이고 있으면 닫고, 다른 탭이 보이고 있으면 그 탭으로 바꾼다.
    /// </summary>
    private void ToggleAskTab(AskMode mode)
    {
        if (AskPanel.IsVisible && _askTab?.Mode == mode)
        {
            SetAskPanelVisible(false);
            return;
        }
        if (!AskPanel.IsVisible)
            SetAskPanelVisible(true);
        SelectAskTab(mode, focus: !AskSetupBox.IsVisible);
    }

    private void SetAskPanelVisible(bool show)
    {
        AskPanel.IsVisible = show;
        AskSplitter.IsVisible = show;
        MainGrid.ColumnDefinitions[5].Width = new GridLength(show ? 4 : 0);
        MainGrid.ColumnDefinitions[6].Width = new GridLength(show ? AskPanelWidth : 0);
        UpdateAskEntryPoints();
        if (!show)
        {
            if (AskPanel.IsKeyboardFocusWithin)
                ActiveView?.FocusEditor();   // 닫힌 패널에 포커스가 남지 않게
            return;
        }

        InitAskPanel();
        RefreshAskSetupBox();
        Dispatcher.UIThread.Post(() => (AskSetupBox.IsVisible ? AskClaudePathInput : AskInput).Focus());
    }

    /// <summary>툴바 단추·메뉴의 켜짐 표시 — 패널이 열려 있고 그 탭이 보일 때만.</summary>
    private void UpdateAskEntryPoints()
    {
        var open = AskPanel.IsVisible;
        var sql = open && _askTab?.Mode != AskMode.Agent;
        var data = open && _askTab?.Mode == AskMode.Agent;
        AskSqlButton.Classes.Set("active", sql);
        AskDataButton.Classes.Set("active", data);
        AskSqlMenuItem.Header = sql ? "Ask Claude — SQL 작성 ✓" : "Ask Claude — SQL 작성";
        AskDataMenuItem.Header = data ? "Ask Claude — 데이터 질문 ✓" : "Ask Claude — 데이터 질문";
    }

    private void InitAskPanel()
    {
        if (_askTabs.Count > 0)
            return;
        AskInput.GotFocus += (_, _) => AskInputBox.Classes.Set("focused", true);
        AskInput.LostFocus += (_, _) => AskInputBox.Classes.Set("focused", false);
        AskInput.TextChanged += (_, _) => UpdateAskComposer();
        // TextBox(AcceptsReturn) 는 Enter 를 자기 OnKeyDown 에서 줄바꿈으로 먹어 버린다 — 터널에서 먼저 가로챈다
        AskInput.AddHandler(KeyDownEvent, OnAskInputKeyDown, RoutingStrategies.Tunnel);
        // 상자의 빈 곳을 눌러도 글 쓰는 자리로
        AskInputBox.PointerPressed += (_, args) =>
        {
            if (args.Source is Border or Grid or StackPanel)
                AskInput.Focus();
        };

        foreach (var info in AskTabs.All)
        {
            var tab = new AskTabState(info);
            _askTabs[info.Mode] = tab;
            BuildAskTab(tab);
        }
        if (Environment.GetEnvironmentVariable("IAPDM_SHOT_DIR") is null)   // 스크린샷 하니스는 사용자 파일을 건드리지 않는다
            DeleteLegacyAskMcpConfig();
        UpdateAskModelLabel();
        SelectAskTab(_askSettings.Tab, focus: false);
    }

    /// <summary>탭 단추와 그 탭의 대화 화면(대화 목록 · 빈 화면 · "최신으로")을 만든다.</summary>
    private void BuildAskTab(AskTabState tab)
    {
        tab.TabButton.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Children = { new TextBlock { Text = tab.Info.Title }, tab.BusyDot },
        };
        ToolTip.SetTip(tab.TabButton, tab.Info.ToolTip);
        tab.TabButton.Click += (_, _) => SelectAskTab(tab.Mode, focus: true);
        AskTabStrip.Children.Add(tab.TabButton);

        // 빈 화면: 이 탭이 무엇을 하는지 + 눌러서 바로 보내는 예시
        tab.Empty.Children.Add(new Border
        {
            Classes = { "askHero" },
            Child = new TextBlock
            {
                Text = "✦",
                Foreground = AskAccent,
                FontSize = 21,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        });
        tab.Empty.Children.Add(new TextBlock
        {
            Text = tab.Info.EmptyTitle,
            FontSize = 16,
            FontWeight = FontWeight.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 6, 0, 0),
        });
        tab.Empty.Children.Add(new TextBlock
        {
            Classes = { "askMuted" },
            Text = tab.Info.EmptyText,
            FontSize = 12,
            LineHeight = 18,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        });
        var examples = new StackPanel { Spacing = 7, Margin = new Thickness(0, 14, 0, 0) };
        foreach (var question in tab.Info.Examples)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            row.Children.Add(new TextBlock { Text = question, TextWrapping = TextWrapping.Wrap });
            var arrow = new TextBlock
            {
                Classes = { "askMuted" },
                Text = "↗",
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(arrow, 1);
            row.Children.Add(arrow);
            var chip = new Button { Classes = { "askExample" }, Content = row };
            chip.Click += (_, _) => SendAsk(question);
            examples.Children.Add(chip);
        }
        tab.Empty.Children.Add(examples);

        tab.Scroll.Content = tab.Log;
        tab.Scroll.ScrollChanged += (_, args) =>
        {
            // 내용이 늘었거나 패널 크기가 바뀐 것은 사용자가 움직인 게 아니다
            var grew = args.ExtentDelta.Y != 0 || args.ViewportDelta.Y != 0;
            if (tab.Follow.OnScrollChanged(
                    tab.Scroll.Offset.Y, tab.Scroll.Extent.Height, tab.Scroll.Viewport.Height, grew))
            {
                Dispatcher.UIThread.Post(tab.Scroll.ScrollToEnd, DispatcherPriority.Background);
            }
            UpdateAskJump(tab);
        };
        tab.Jump.Click += (_, _) => ScrollAskToEnd(tab);

        tab.Page.Children.Add(tab.Scroll);
        tab.Page.Children.Add(tab.Empty);
        tab.Page.Children.Add(tab.Jump);
        AskPages.Children.Add(tab.Page);
    }

    // ---------- 탭 ----------

    /// <summary>탭을 바꾼다 — 쓰던 글은 탭별로 보관하고, 고른 탭은 다음 실행 때도 그대로 연다.</summary>
    private void SelectAskTab(AskMode mode, bool focus)
    {
        if (!_askTabs.TryGetValue(mode, out var next))
            return;
        if (_askTab is { } previous && !ReferenceEquals(previous, next))
            previous.Draft = AskInput.Text ?? "";
        var changed = !ReferenceEquals(_askTab, next);
        _askTab = next;
        foreach (var tab in _askTabs.Values)
        {
            var selected = ReferenceEquals(tab, next);
            tab.Page.IsVisible = selected;
            tab.TabButton.Classes.Set("selected", selected);
        }
        if (changed)
        {
            AskInput.Text = next.Draft;
            AskInput.CaretIndex = next.Draft.Length;
            AskInput.PlaceholderText = next.Info.Placeholder;
            if (_askSettings.Tab != mode)
                SaveAskSettings(_askSettings with { Tab = mode });
        }
        UpdateAskComposer();
        UpdateAskEntryPoints();
        if (focus)
            AskInput.Focus();
    }

    private void OnAskSendRowsClick(object? sender, RoutedEventArgs e)
    {
        // 도는 중인 질문의 설정은 바꾸지 않는다 (서버는 보낼 때의 값을 쥐고 있다)
        SaveAskSettings(_askSettings with { SendResultRows = AskSendRows.IsChecked == true });
        UpdateAskComposer();
    }

    /// <summary>
    /// 입력 상자 아래 줄과 머리 단추를 지금 상태에 맞춘다 — 보는 탭 · 답하는 탭 · 쓴 글.
    /// 다른 탭이 답하는 중이면 보내기가 잠기고 그 이유가 적힌다.
    /// </summary>
    private void UpdateAskComposer()
    {
        if (_askTab is not { } tab)
            return;
        var runningHere = ReferenceEquals(_askRunning, tab);
        var runningElsewhere = AskBusy && !runningHere;
        var hasText = !string.IsNullOrWhiteSpace(AskInput.Text);

        AskSendButton.Content = runningHere ? "■" : "↑";
        AskSendButton.Classes.Set("stop", runningHere);
        AskSendButton.IsEnabled = runningHere || (!runningElsewhere && hasText);
        ToolTip.SetTip(AskSendButton, runningHere
            ? "중지 (Esc)"
            : runningElsewhere
                ? $"'{_askRunning!.Info.Title}' 탭이 답하는 중입니다"
                : "보내기 (Enter)");

        var data = tab.Mode == AskMode.Agent;
        AskSendRows.IsVisible = data && !runningElsewhere;
        AskSendRows.IsEnabled = !runningHere;
        AskSendRows.IsChecked = _askSettings.SendResultRows;
        AskComposerNote.IsVisible = !AskSendRows.IsVisible;
        AskComposerNote.Text = runningElsewhere
            ? $"'{_askRunning!.Info.Title}' 탭이 답하는 중 — 끝나면 보낼 수 있습니다"
            : "SQL 만 써서 보여 줍니다 · [넣기] 로 지금 탭에";

        AskNewChatButton.IsEnabled = !runningHere && tab.Log.Children.Count > 0;
        AskKeyHint.Text = runningHere
            ? "Esc 중지 · 답하는 동안에도 다음 질문을 써 둘 수 있습니다"
            : "Enter 보내기 · Shift+Enter 줄바꿈";

        foreach (var each in _askTabs.Values)
        {
            var busy = ReferenceEquals(each, _askRunning);
            each.BusyDot.IsVisible = busy;
            each.BusyDot.Classes.Set("on", busy);
        }
    }

    // ---------- 설정 ----------

    private void OnAskSaveClaudePath(object? sender, RoutedEventArgs e)
    {
        var path = AskClaudePathInput.Text?.Trim();
        if (string.IsNullOrEmpty(path))
            return;
        if (!File.Exists(path))
        {
            StatusLabel.Text = "Ask: 그 경로에 파일이 없습니다.";
            return;
        }
        SaveAskSettings(_askSettings with { ClaudePath = path });
        RefreshAskSetupBox();
        AskInput.Focus();
    }

    private void SaveAskSettings(AskSettings next)
    {
        _askSettings = next;
        if (Environment.GetEnvironmentVariable("IAPDM_SHOT_DIR") is not null)
            return;   // 스크린샷 하니스는 사용자 설정을 건드리지 않는다
        try
        {
            next.Save();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusLabel.Text = $"Ask 설정을 저장하지 못했습니다: {ex.Message}";
        }
    }

    private string? ClaudePath => ClaudeCodeAsk.FindClaude(_askSettings.ClaudePath);

    private void RefreshAskSetupBox() => AskSetupBox.IsVisible = ClaudePath is null;

    // ---------- 탭 전용 MCP 서버 ----------

    /// <summary>
    /// 그 탭에서 처음 질문할 때 켠다. 서버의 모드는 탭의 것으로 <b>고정</b>이라 다른 탭의 상태와 얽히지 않는다.
    /// Claude Code 에 줄 MCP 설정 파일(토큰 포함, 0600)도 탭별로 따로 쓴다.
    /// </summary>
    private async Task EnsureAskServerAsync(AskTabState tab)
    {
        if (tab.Server is { IsRunning: true } && tab.McpConfigPath is not null && File.Exists(tab.McpConfigPath))
            return;
        // 옛 서버를 끝까지 내린 뒤에 새 설정 파일을 쓴다 — 경로가 같아서, 늦게 끝난 정리가 새 파일을 지우지 않게
        await StopAskServerAsync(tab);

        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var dispatcher = new McpDispatcher(
            ClaudeCodeAsk.ServerName,
            typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "0.0.0",
            McpInstructions,
            AskPolicy.Wrap(BuildAskTools(tab.Mode), tab.Mode, () => tab.TurnSendRows));
        var server = new McpHttpServer(FreeLoopbackPort(), token, dispatcher);
        server.Start();
        tab.Server = server;

        Directory.CreateDirectory(AskHomeDir);
        var path = Path.Combine(AskHomeDir, AskTabs.McpConfigFileName(tab.Mode));
        WriteSecretFile(path, AskTabs.McpConfigJson(server.Url, token));
        tab.McpConfigPath = path;
    }

    /// <summary>토큰이 든 파일 — macOS·Linux 에서는 처음 만들 때부터 0600 (만든 뒤 권한을 좁히는 틈이 없게).</summary>
    private static void WriteSecretFile(string path, string text)
    {
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(path, text);   // 사용자 프로필 폴더의 ACL 을 따른다
            return;
        }
        const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var stream = new FileStream(path, new FileStreamOptions
               {
                   Mode = FileMode.Create,
                   Access = FileAccess.Write,
                   UnixCreateMode = ownerOnly,
               }))
        using (var writer = new StreamWriter(stream))
        {
            writer.Write(text);
        }
        File.SetUnixFileMode(path, ownerOnly);   // 이미 있던 파일이면 만들 때 권한이 적용되지 않는다
    }

    /// <summary>
    /// 탭에 올릴 도구. "SQL 작성" 탭은 읽기·검증만 하므로 조작 중 오버레이·입력 잠금 없이 돌고,
    /// get_editor 는 탭을 안 주면 (Claude 탭이 아니라) 사용자가 지금 보고 있는 탭을 읽는다.
    /// </summary>
    private IEnumerable<McpTool> BuildAskTools(AskMode mode) =>
        mode == AskMode.Agent
            ? BuildMcpTools()
            : BuildMcpTools(controlsUi: false)
                .Select(t => t.Name == "get_editor" ? DefaultToActiveTab(t) : t);

    private McpTool DefaultToActiveTab(McpTool tool) => tool with
    {
        Handler = async (args, ct) =>
        {
            if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("tab", out _))
                return await tool.Handler(args, ct);
            var active = await Dispatcher.UIThread.InvokeAsync(
                () => QueryTabs.SelectedItem is TabItem item ? _tabs.IndexOf(item) + 1 : 0);
            if (active < 1)
                return McpToolResult.Error("No query tab is open.");
            var withTab = (args.ValueKind == JsonValueKind.Object
                ? JsonNode.Parse(args.GetRawText()) as JsonObject
                : null) ?? new JsonObject();
            withTab["tab"] = active;
            return await tool.Handler(JsonSerializer.SerializeToElement(withTab), ct);
        },
    };

    private void StopAskClaudeProcesses()
    {
        foreach (var tab in _askTabs.Values)
            tab.Claude.Stop();
    }

    private async Task StopAskServersAsync()
    {
        foreach (var tab in _askTabs.Values.ToList())
            await StopAskServerAsync(tab);
    }

    private static async Task StopAskServerAsync(AskTabState tab)
    {
        // 띄워 둔 claude 는 이 서버의 포트·토큰을 쥐고 있다 — 서버와 같이 끈다 (세션은 남아 --resume 으로 잇는다)
        tab.Claude.Stop();
        if (tab.Server is not { } server)
            return;
        var path = tab.McpConfigPath;
        tab.Server = null;
        tab.McpConfigPath = null;
        await server.DisposeAsync();
        if (path is not null)
            TryDelete(path);   // 토큰이 든 파일을 남기지 않는다 (실패하면 다음 실행 때 새 토큰으로 덮어쓴다)
    }

    /// <summary>탭이 하나의 서버를 나눠 쓰던 때의 설정 파일 — 죽은 토큰이라도 남겨 두지 않는다.</summary>
    private static void DeleteLegacyAskMcpConfig() => TryDelete(Path.Combine(AskHomeDir, "ask-mcp.json"));

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 못 지워도 쓰는 데는 지장이 없다
        }
    }

    private static int FreeLoopbackPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    // ---------- 대화 ----------

    private void OnAskInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && AskBusy)
        {
            e.Handled = true;
            CancelAsk();
            return;
        }
        // 빈 입력에서 ↑ = 이 탭에서 방금 보낸 질문 다시 불러오기
        if (e.Key == Key.Up && string.IsNullOrEmpty(AskInput.Text) && _askTab?.LastQuestion is { } last)
        {
            e.Handled = true;
            AskInput.Text = last;
            AskInput.CaretIndex = last.Length;
            return;
        }
        // Enter 보내기, Shift+Enter 줄바꿈 (한글 조합 중 Enter 는 IME 가 먼저 받는다)
        if (e.Key != Key.Enter || e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            return;
        e.Handled = true;
        SendAsk();
    }

    private void OnAskSendOrStop(object? sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(_askRunning, _askTab) && AskBusy)
            CancelAsk();
        else
            SendAsk();
    }

    /// <summary>보고 있는 탭의 대화만 지운다 (Claude Code 세션도 새로). 다른 탭은 그대로다.</summary>
    private void OnAskNewChat(object? sender, RoutedEventArgs e)
    {
        if (_askTab is not { } tab || ReferenceEquals(_askRunning, tab))
            return;
        tab.Claude.Reset();
        tab.Turn = null;
        tab.LastQuestion = null;
        tab.ThemeRefreshers.Clear();
        tab.Log.Children.Clear();
        tab.Follow.Resume();
        UpdateAskEmpty(tab);
        UpdateAskComposer();
        AskInput.Focus();
    }

    /// <summary>"조작 중" 오버레이의 [중지]/Esc 와 패널의 ■ 가 Ask 대화를 멈춘다.</summary>
    private void CancelAsk() => _askCts?.Cancel();

    private static void UpdateAskEmpty(AskTabState tab)
    {
        tab.Empty.IsVisible = tab.Log.Children.Count == 0;
        UpdateAskJump(tab);
    }

    private static void UpdateAskJump(AskTabState tab) =>
        tab.Jump.IsVisible = !tab.Follow.Following
                             && tab.Log.Children.Count > 0
                             && tab.Scroll.Extent.Height > tab.Scroll.Viewport.Height + 1;

    /// <summary>
    /// 보고 있는 탭에서 질문을 보낸다. <paramref name="question"/> 을 주면 입력 상자 대신 그 글을 보낸다
    /// (예시 질문 · 다시 시도).
    /// </summary>
    private async void SendAsk(string? question = null)
    {
        if (_askTab is not { } tab)
            return;
        if (AskBusy)
        {
            if (!ReferenceEquals(_askRunning, tab))
                StatusLabel.Text = $"Ask: '{_askRunning!.Info.Title}' 탭이 답하는 중입니다 — 끝난 뒤 보내 주세요.";
            return;
        }
        var fromInput = question is null;
        question = (question ?? AskInput.Text)?.Trim();
        if (string.IsNullOrEmpty(question))
            return;
        if (ClaudePath is not { } claude)
        {
            RefreshAskSetupBox();
            AskClaudePathInput.Focus();
            return;
        }

        if (fromInput)
            AskInput.Text = "";
        tab.LastQuestion = question;
        var turn = StartAskTurn(tab, question);
        if (IsClaudePaused)
        {
            turn.Notice("Claude 조작이 중지된 상태입니다. 오른쪽 아래 [재개] 를 누른 뒤 다시 보내 주세요.");
            turn.Finish(canRetry: true);
            return;
        }

        // 서버를 켜는 동안에도 "답하는 중" 으로 잡아 둔다 — 그 사이 Enter 가 한 번 더 와도 두 번 보내지 않게
        var cts = new CancellationTokenSource();
        BeginAskRun(tab, cts);
        try
        {
            try
            {
                await EnsureAskServerAsync(tab);
            }
            catch (Exception ex) when (ex is HttpListenerException or IOException or UnauthorizedAccessException)
            {
                turn.Error($"Aurum 쪽 연결(MCP)을 열지 못했습니다: {ex.Message}");
                return;
            }

            tab.TurnSendRows = tab.Mode == AskMode.Agent && _askSettings.SendResultRows;
            var allowed = AskPolicy.AllowedToolNames(tab.Mode, ClaudeCodeAsk.ServerName, BuildMcpTools().Select(t => t.Name));
            Directory.CreateDirectory(AskWorkDir);
            await tab.Claude.AskAsync(claude, AskWorkDir, tab.McpConfigPath!, allowed, question, tab.Mode,
                tab.TurnSendRows, _askSettings, new AskPanelObserver(turn), cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            turn.Notice("중지했습니다.");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException)
        {
            turn.Error($"Claude Code 를 실행하지 못했습니다 ({claude}): {ex.Message}");
        }
        catch (Exception ex)
        {
            // async void 라 여기서 못 잡으면 앱이 죽는다 — 어떤 실패든 이 질문의 오류로 보여 준다
            turn.Error($"Ask 처리 중 예상하지 못한 오류가 났습니다: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            turn.Finish(canRetry: true);
            EndAskRun();
            cts.Dispose();
        }
    }

    /// <summary>
    /// claude 를 띄우는 폴더 — 비어 있는 전용 폴더라 어떤 프로젝트의 CLAUDE.md·설정도 끌려오지 않는다.
    /// </summary>
    private static string AskWorkDir => Path.Combine(AskHomeDir, "ask-workspace");

    private void BeginAskRun(AskTabState tab, CancellationTokenSource cts)
    {
        _askCts = cts;
        _askRunning = tab;
        UpdateAskComposer();
    }

    private void EndAskRun()
    {
        _askCts = null;
        _askRunning = null;
        UpdateAskComposer();
        // 패널에서 기다리던 중이면 바로 다음 질문을 쓸 수 있게. 에디터로 가 있으면 건드리지 않는다.
        if (AskPanel.IsVisible && AskPanel.IsKeyboardFocusWithin)
            AskInput.Focus();
    }

    // ---------- 그리기 ----------

    private static readonly IBrush AskAccent = new SolidColorBrush(Color.Parse("#D97757"));
    private static readonly IBrush AskInlineCodeBg = new SolidColorBrush(Color.Parse("#22808080"));
    private static readonly FontFamily AskMono = new("Menlo, Consolas, monospace");

    private AskTurnView StartAskTurn(AskTabState tab, string question)
    {
        tab.Log.Children.Add(new Border
        {
            Classes = { "askUser" },
            Child = new SelectableTextBlock { Classes = { "askBody" }, Text = question },
        });
        var turn = new AskTurnView(this, tab, question);
        tab.Turn = turn;
        tab.Log.Children.Add(turn.Root);
        UpdateAskEmpty(tab);
        UpdateAskComposer();
        ScrollAskToEnd(tab);   // 질문을 보냈으면 위로 올려 읽던 중이어도 맨 아래로
        return turn;
    }

    private static void ScrollAskToEnd(AskTabState tab)
    {
        tab.Follow.Resume();
        Dispatcher.UIThread.Post(() =>
        {
            tab.Scroll.ScrollToEnd();
            UpdateAskJump(tab);
        }, DispatcherPriority.Background);
    }

    /// <summary>테마가 바뀌면 코드가 고른 색(답변 속 SQL)을 다시 칠한다.</summary>
    private void RefreshAskTheme()
    {
        foreach (var tab in _askTabs.Values)
        {
            foreach (var refresh in tab.ThemeRefreshers)
                refresh();
        }
    }

    /// <summary>답변 마크다운을 컨트롤로.</summary>
    private Control RenderAskBlock(AskTabState tab, AskBlock block) => block switch
    {
        AskHeading h => new SelectableTextBlock
        {
            Classes = { "askHeading" },
            Inlines = InlinesOf(h.Inlines),
            FontSize = h.Level <= 1 ? 15.5 : h.Level == 2 ? 14.5 : 13.5,
        },
        AskListItem item => ListItemControl(item),
        AskCode code => CodeBlockControl(tab, code),
        AskTable table => TableControl(table),
        AskParagraph p => new SelectableTextBlock { Classes = { "askBody" }, Inlines = InlinesOf(p.Inlines) },
        _ => new TextBlock(),
    };

    private static InlineCollection InlinesOf(IReadOnlyList<AskInline> inlines)
    {
        var collection = new InlineCollection();
        foreach (var inline in inlines)
        {
            collection.Add(inline.Kind switch
            {
                AskInlineKind.Bold => new Run(inline.Text) { FontWeight = FontWeight.SemiBold },
                AskInlineKind.Code => new Run(inline.Text)
                {
                    FontFamily = AskMono,
                    FontSize = 12,
                    Background = AskInlineCodeBg,
                },
                _ => new Run(inline.Text),
            });
        }
        return collection;
    }

    private static Control ListItemControl(AskListItem item)
    {
        var bullet = item.Marker == "•";
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            Margin = new Thickness(2 + item.Indent * 16, -3, 0, -3),   // 목록 항목끼리는 문단보다 붙인다
        };
        grid.Children.Add(new TextBlock
        {
            Classes = { bullet ? "askAccent" : "askMuted" },
            Text = item.Marker,
            FontSize = 13,
            LineHeight = 20.5,
            MinWidth = bullet ? 0 : 16,
            Margin = new Thickness(0, 0, bullet ? 9 : 5, 0),
        });
        var text = new SelectableTextBlock { Classes = { "askBody" }, Inlines = InlinesOf(item.Inlines) };
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        return grid;
    }

    private Control CodeBlockControl(AskTabState tab, AskCode code)
    {
        var isSql = code.Language is null
                    || code.Language.Contains("sql", StringComparison.OrdinalIgnoreCase);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 1 };
        buttons.Children.Add(AskCopyButton(() => code.Code));
        if (isSql && tab.Mode == AskMode.Sql)
        {
            // SQL 작성 탭: Claude 는 에디터를 건드리지 않는다 — 사용자가 지금 탭의 커서 위치에 넣는다
            var put = new Button { Classes = { "askMini", "primary" }, Content = "넣기" };
            ToolTip.SetTip(put, "지금 탭의 커서 위치에 넣습니다 (Ctrl+Z 로 되돌릴 수 있음) · 실행은 F9");
            put.Click += (_, _) => InsertAskSqlAtCaret(code.Code);
            buttons.Children.Add(put);
        }
        else if (isSql)
        {
            var insert = new Button { Classes = { "askMini" }, Content = "에디터에 넣기" };
            ToolTip.SetTip(insert, "Claude 탭 에디터에 넣습니다 (Ctrl+Z 로 되돌릴 수 있음)");
            insert.Click += async (_, _) => await InsertAskSqlAsync(code.Code, run: false);
            buttons.Children.Add(insert);
            // 읽기 전용 문장만 바로 실행 — 쓰기는 에디터에서 직접 보고 실행하게 둔다
            if (McpSqlPolicy.Classify(code.Code) == McpSqlKind.ReadOnly)
            {
                var run = new Button { Classes = { "askMini", "primary" }, Content = "▶ 실행" };
                ToolTip.SetTip(run, "Claude 탭에 넣고 바로 실행합니다 (읽기 전용 SQL)");
                run.Click += async (_, _) => await InsertAskSqlAsync(code.Code, run: true);
                buttons.Children.Add(run);
            }
        }

        var bar = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        bar.Children.Add(new TextBlock
        {
            Classes = { "askMuted" },
            Text = (code.Language ?? "sql").ToUpperInvariant(),
            FontSize = 10,
            FontWeight = FontWeight.SemiBold,
            LetterSpacing = 0.6,
            VerticalAlignment = VerticalAlignment.Center,
        });
        Grid.SetColumn(buttons, 1);
        bar.Children.Add(buttons);

        // 줄을 접으면 SQL 의 들여쓰기가 깨져 읽기 어렵다 — 긴 줄은 옆으로 민다
        var body = new SelectableTextBlock
        {
            FontFamily = AskMono,
            FontSize = 11.5,
            LineHeight = 18,
            Margin = new Thickness(12, 9, 12, 11),
            Inlines = isSql ? SqlInlines(code.Code) : new InlineCollection { new Run(code.Code) },
        };
        if (isSql)
            tab.ThemeRefreshers.Add(() => body.Inlines = SqlInlines(code.Code));
        var bodyScroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = body,
        };

        var panel = new DockPanel();
        var barBorder = new Border { Classes = { "askCodeBar" }, Child = bar };
        DockPanel.SetDock(barBorder, Dock.Top);
        panel.Children.Add(barBorder);
        panel.Children.Add(bodyScroll);
        return new Border { Classes = { "askCode" }, Child = panel };
    }

    /// <summary>누르면 글을 클립보드에 넣고 잠깐 "복사됨" 으로 바뀌는 작은 단추.</summary>
    private Button AskCopyButton(Func<string> text, string label = "복사")
    {
        var copy = new Button { Classes = { "askMini" }, Content = label };
        copy.Click += async (_, _) =>
        {
            if (Clipboard is not { } clipboard)
                return;
            await clipboard.SetTextAsync(text());
            copy.Content = "복사됨 ✓";
            await Task.Delay(1200);
            copy.Content = label;
        };
        return copy;
    }

    /// <summary>SQL 색칠 — 에디터(SqlHighlighting)와 같은 색.</summary>
    private static InlineCollection SqlInlines(string sql)
    {
        var dark = ThemeBrushes.IsDark;
        var keyword = new SolidColorBrush(Color.Parse(dark ? "#E06C75" : "#8B1A1A"));
        var str = new SolidColorBrush(Color.Parse(dark ? "#6CA8FF" : "#1414B8"));
        var comment = new SolidColorBrush(Color.Parse(dark ? "#63A863" : "#207020"));
        var collection = new InlineCollection();
        foreach (var token in SqlTokens.Tokenize(sql))
        {
            var run = new Run(token.Text);
            switch (token.Kind)
            {
                case SqlTokenKind.Keyword:
                    run.Foreground = keyword;
                    run.FontWeight = FontWeight.SemiBold;
                    break;
                case SqlTokenKind.String:
                    run.Foreground = str;
                    break;
                case SqlTokenKind.Comment:
                    run.Foreground = comment;
                    break;
            }
            collection.Add(run);
        }
        return collection;
    }

    private static Control TableControl(AskTable table)
    {
        var columns = table.ColumnCount;
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions(string.Join(",", Enumerable.Repeat("Auto", columns))),
        };
        var numeric = Enumerable.Range(0, columns).Select(table.IsNumericColumn).ToArray();
        void AddRow(IReadOnlyList<string> cells, int row, bool head)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            for (var c = 0; c < columns; c++)
            {
                var text = new SelectableTextBlock
                {
                    Inlines = InlinesOf(AskMarkdown.Inlines(c < cells.Count ? cells[c] : "")),
                    FontSize = 12,
                    FontWeight = head ? FontWeight.SemiBold : FontWeight.Normal,
                    // 숫자 열은 오른쪽으로 맞춰 자릿수가 한눈에 보이게
                    HorizontalAlignment = numeric[c] ? HorizontalAlignment.Right : HorizontalAlignment.Left,
                };
                if (head)
                    text.Classes.Add("askMuted");
                var cell = new Border { Classes = { "askCell" }, Child = text };
                cell.Classes.Set("head", head);
                Grid.SetRow(cell, row);
                Grid.SetColumn(cell, c);
                grid.Children.Add(cell);
            }
        }
        AddRow(table.Header, 0, head: true);
        for (var r = 0; r < table.Rows.Count; r++)
            AddRow(table.Rows[r], r + 1, head: false);

        return new Border
        {
            Classes = { "askTable" },
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = grid,
            },
        };
    }

    /// <summary>답변의 SQL 을 Claude 탭 에디터로 (되돌리기 가능). <paramref name="run"/> 이면 바로 실행.</summary>
    private void InsertAskSqlAtCaret(string sql)
    {
        if (ActiveView is not { } view)
        {
            StatusLabel.Text = "Ask: 열린 쿼리 탭이 없습니다 — 탭을 연 뒤 다시 넣어 주세요";
            return;
        }
        view.InsertAtCaret(sql);
        StatusLabel.Text = "Ask: 지금 탭의 커서 위치에 SQL 을 넣었습니다 — F9 로 실행";
    }

    private async Task InsertAskSqlAsync(string sql, bool run)
    {
        using var noArgs = JsonDocument.Parse("{}");   // tab 미지정 = Claude 탭
        if (await ResolveTabAsync(noArgs.RootElement, create: true) is not { } target)
            return;
        QueryTabs.SelectedItem = target.Item;
        target.View.ReplaceSqlUndoable(sql);
        target.View.FocusEditor();
        if (run && target.View.IsConnected && !target.View.IsExecuting)
        {
            await target.View.RunScriptAsync();
            return;
        }
        StatusLabel.Text = $"Ask: 탭 {TabNo(target)} 에디터에 SQL 을 넣었습니다 — F9 로 실행";
    }

    /// <summary>
    /// 질문 하나에 대한 Claude 의 답 — 상태 줄(생각하는 중 → 작업 N단계) · 작업 단계(접힘) · 답변 · 아래 단추.
    /// </summary>
    private sealed class AskTurnView
    {
        private readonly MainWindow _window;
        private readonly AskTabState _tab;
        private readonly string _question;

        // 상태 줄: [●●● | ✓]  글  [▸]
        private readonly Button _status = new() { Classes = { "askStatus" }, IsEnabled = false };
        private readonly StackPanel _dots = new() { Orientation = Orientation.Horizontal, Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _doneIcon = new() { FontSize = 11, IsVisible = false, VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _statusText = new() { VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _chevron = new() { FontSize = 7.5, Opacity = 0.65, IsVisible = false, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 1, 0, 0) };

        private readonly StackPanel _steps = new() { Spacing = 5 };
        private readonly Border _stepsList;
        private readonly StackPanel _content = new() { Spacing = 11 };
        private readonly StackPanel _footer = new() { Orientation = Orientation.Horizontal, Spacing = 1, IsVisible = false, Margin = new Thickness(-8, -2, 0, 0) };
        private readonly System.Text.StringBuilder _answer = new();
        private readonly DispatcherTimer _timer;
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        // 쓰는 중인 답변 블록의 미리보기 (글자 단위로 쌓다가 완성본이 오면 마크다운으로 바꾼다)
        private SelectableTextBlock? _draft;
        private readonly System.Text.StringBuilder _draftText = new();

        private StackPanel? _pendingStep;
        private TextBlock? _pendingIcon;
        private string? _pendingLabel;
        private int _stepCount;
        private int _failedSteps;
        private bool _failed;
        private bool _finished;

        public StackPanel Root { get; } = new() { Spacing = 10 };

        public AskTurnView(MainWindow window, AskTabState tab, string question)
        {
            _window = window;
            _tab = tab;
            _question = question;

            foreach (var delay in (string[])["d1", "d2", "d3"])
                _dots.Children.Add(new Ellipse { Classes = { "askDot", "run", delay } });
            _status.Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 7,
                Children = { _dots, _doneIcon, _statusText, _chevron },
            };
            _status.Click += (_, _) => SetStepsOpen(!_stepsList!.IsVisible);

            _stepsList = new Border { Classes = { "askStepList" }, Child = _steps, IsVisible = false };
            var statusBox = new StackPanel { Children = { _status, _stepsList } };
            Root.Children.Add(statusBox);
            Root.Children.Add(_content);
            Root.Children.Add(_footer);

            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _timer.Tick += (_, _) => RenderStatus();
            _timer.Start();
            RenderStatus();
        }

        public void ToolStarted(string tool, string inputJson)
        {
            CloseStep(ok: true);   // 결과 없이 다음 도구가 오면 앞 단계는 끝난 것으로
            var (label, detail) = AskSteps.Describe(tool, inputJson);
            _stepCount++;
            _pendingIcon = new TextBlock
            {
                Classes = { "askAccent" },
                Text = "○",
                FontSize = 10.5,
                VerticalAlignment = VerticalAlignment.Center,
            };
            _pendingLabel = label;
            var line = new Grid { ColumnDefinitions = new ColumnDefinitions("18,Auto,*") };
            line.Children.Add(_pendingIcon);
            var name = new TextBlock { Text = label, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(name, 1);
            line.Children.Add(name);
            if (detail is not null)
            {
                var what = new TextBlock
                {
                    Classes = { "askMuted" },
                    Text = detail,
                    FontFamily = AskMono,
                    FontSize = 11,
                    Margin = new Thickness(9, 0, 0, 0),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                ToolTip.SetTip(what, detail);
                Grid.SetColumn(what, 2);
                line.Children.Add(what);
            }
            _pendingStep = new StackPanel { Spacing = 2, Children = { line } };
            _steps.Children.Add(_pendingStep);
            if (_stepCount == 1)
                SetStepsOpen(true);   // 도는 동안은 펼쳐 보인다 (사용자가 접었으면 그대로 둔다)
            RenderStatus();
        }

        public void ToolFinished(bool isError, string resultPreview)
        {
            if (isError && _pendingStep is { } step)
            {
                // 실패한 단계는 이유를 바로 아래에 적는다 (Claude 가 보통 다른 방법으로 이어 간다)
                _failedSteps++;
                if (!string.IsNullOrWhiteSpace(resultPreview))
                {
                    step.Children.Add(new SelectableTextBlock
                    {
                        Classes = { "askFail" },
                        Text = resultPreview,
                        FontSize = 11,
                        TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(18, 0, 0, 2),
                    });
                }
            }
            CloseStep(!isError);
            RenderStatus();
        }

        /// <summary>쓰는 중인 조각 — 미리보기 블록에 그대로 이어 붙인다.</summary>
        public void TextDelta(string delta)
        {
            if (_finished)
                return;
            if (_draft is null)
            {
                _draft = new SelectableTextBlock { Classes = { "askBody" }, TextWrapping = TextWrapping.Wrap };
                _content.Children.Add(_draft);
            }
            _draftText.Append(delta);
            _draft.Text = _draftText.ToString();
        }

        /// <summary>끝난 블록 — 미리보기가 있으면 그 자리를 완성본(마크다운)으로 바꾼다.</summary>
        public void Text(string text)
        {
            var at = TakeDraft();
            if (_answer.Length > 0)
                _answer.Append("\n\n");
            _answer.Append(text.Trim());
            foreach (var block in AskMarkdown.Parse(text))
                _content.Children.Insert(at++, _window.RenderAskBlock(_tab, block));
        }

        /// <summary>미리보기를 걷어 내고 그 자리(없으면 맨 끝)를 돌려준다.</summary>
        private int TakeDraft()
        {
            if (_draft is not { } draft)
                return _content.Children.Count;
            var at = _content.Children.IndexOf(draft);
            _content.Children.Remove(draft);
            _draft = null;
            _draftText.Clear();
            return at < 0 ? _content.Children.Count : at;
        }

        public void Notice(string message) =>
            _content.Children.Add(new Border
            {
                Classes = { "askNote" },
                Child = new TextBlock
                {
                    Classes = { "askMuted" },
                    Text = message,
                    FontSize = 12,
                    LineHeight = 18,
                    TextWrapping = TextWrapping.Wrap,
                },
            });

        public void Error(string message)
        {
            _failed = true;
            var badge = new Border
            {
                Classes = { "askErrorBadge" },
                Child = new TextBlock
                {
                    Text = "!",
                    Foreground = Brushes.White,
                    FontSize = 10.5,
                    FontWeight = FontWeight.Bold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            };
            var body = new SelectableTextBlock { Text = message, FontSize = 12, LineHeight = 18, TextWrapping = TextWrapping.Wrap };
            Grid.SetColumn(body, 1);
            _content.Children.Add(new Border
            {
                Classes = { "askError" },
                Child = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Children = { badge, body } },
            });
        }

        /// <summary>
        /// 답이 끝났다 — 진행 표시를 내리고, 답이 있으면 단계를 접고, 아래에 복사·다시 시도 단추를 단다.
        /// <paramref name="canRetry"/> 는 답 없이 끝났을 때(오류·중지) "다시 시도" 를 보일지.
        /// </summary>
        public void Finish(bool canRetry = false)
        {
            if (_finished)
                return;
            // 중지돼 완성본이 안 온 조각은 받은 데까지 마크다운으로 남긴다
            if (_draft is not null && _draftText.ToString() is { Length: > 0 } partial)
                Text(partial);
            _finished = true;
            _timer.Stop();
            _clock.Stop();
            // 답 없이 끝났으면(중지·오류) 돌던 단계는 끝난 게 아니다
            CloseStep(ok: _answer.Length > 0 ? true : null);
            foreach (var dot in _dots.Children)
                dot.Classes.Remove("run");   // 애니메이션을 멈춘다
            _dots.IsVisible = false;

            var answered = _answer.Length > 0;
            if (answered)
                SetStepsOpen(false);
            RenderStatus();

            if (answered)
                _footer.Children.Add(_window.AskCopyButton(() => _answer.ToString(), "답변 복사"));
            if (canRetry && (_failed || !answered))
            {
                var retry = new Button { Classes = { "askMini" }, Content = "↻ 다시 시도" };
                retry.Click += (_, _) =>
                {
                    if (ReferenceEquals(_window._askTab, _tab))
                        _window.SendAsk(_question);
                };
                _footer.Children.Add(retry);
            }
            _footer.IsVisible = _footer.Children.Count > 0;
        }

        /// <summary>돌던 단계를 닫는다 — 성공 ✓ · 실패 ✕ · 중간에 끊김(null) –.</summary>
        private void CloseStep(bool? ok)
        {
            if (_pendingIcon is not { } icon)
                return;
            icon.Text = ok switch { true => "✓", false => "✕", null => "–" };
            icon.Classes.Remove("askAccent");
            icon.Classes.Add(ok switch { true => "askOk", false => "askFail", null => "askMuted" });
            _pendingIcon = null;
            _pendingStep = null;
            _pendingLabel = null;
        }

        private void SetStepsOpen(bool open)
        {
            _stepsList.IsVisible = open && _stepCount > 0;
            RenderStatus();
        }

        /// <summary>상태 줄 — 도는 중: "●●● 구조 확인 중 · 3초", 끝: "✓ 작업 5단계 · 1.2초 ▸".</summary>
        private void RenderStatus()
        {
            _status.IsEnabled = _stepCount > 0;
            _chevron.IsVisible = _stepCount > 0;
            _chevron.Text = _stepsList.IsVisible ? "▼" : "▶";
            if (!_finished)
            {
                var what = _pendingLabel is { } label
                    ? $"{label} 중"
                    : _stepCount > 0 ? "답을 정리하는 중" : "생각하는 중";
                _statusText.Text = $"{what} · {(int)_clock.Elapsed.TotalSeconds}초";
                return;
            }

            // 도구를 한 번도 안 쓴 답은 상태 줄 없이 글만 둔다
            _status.IsVisible = _stepCount > 0;
            _doneIcon.IsVisible = _failedSteps > 0 || _answer.Length > 0;   // 답 없이 끊긴 것에 ✓ 를 붙이지 않는다
            _doneIcon.Text = _failedSteps > 0 ? "!" : "✓";
            _doneIcon.Classes.Set("askOk", _failedSteps == 0);
            _doneIcon.Classes.Set("askFail", _failedSteps > 0);
            var failed = _failedSteps > 0 ? $" · 실패 {_failedSteps}" : "";
            _statusText.Text = $"작업 {_stepCount}단계{failed} · {_clock.Elapsed.TotalSeconds:0.0}초";
        }
    }

    /// <summary>Claude Code 이벤트를 그 질문의 답 카드로 보낸다. 출력 읽기가 UI 스레드에서 이어지므로 바로 그린다.</summary>
    private sealed class AskPanelObserver(AskTurnView turn) : IAskObserver
    {
        public void Text(string text) => turn.Text(text);

        public void TextDelta(string delta) => turn.TextDelta(delta);

        public void ToolStarted(string tool, string inputJson) => turn.ToolStarted(tool, inputJson);

        public void ToolFinished(string tool, bool isError, string resultPreview) =>
            turn.ToolFinished(isError, resultPreview);

        public void Notice(string message) => turn.Notice(message);

        public void Error(string message) => turn.Error(message);
    }
}
