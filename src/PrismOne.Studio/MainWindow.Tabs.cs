using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PrismOne.Db.Core;

namespace PrismOne.Studio;

/// <summary>
/// Query 탭줄 — 우클릭 메뉴, 이름 바꾸기(더블클릭), 끌어서 순서 바꾸기, 닫은 탭 다시 열기,
/// 저장 안 한 파일 탭은 닫기 전 확인. 파일·세션 쪽은 MainWindow.TabFiles.cs.
/// </summary>
public partial class MainWindow
{
    private const double TabDragThreshold = 6;
    private const int MaxClosedTabs = 20;
    private const int MaxTabTitleLength = 100;
    private static readonly TimeSpan StopStatementTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan TabStateInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>이름을 고치는 중인 탭 — 그 동안 창 단축키(Shift+Enter 실행 등)를 막는다.</summary>
    private TabItem? _renamingTab;
    /// <summary>고치는 동안 Header 는 입력칸이라 — 그 사이 제목을 읽는 곳(세션 저장·MCP 등)은 이 이름을 본다.</summary>
    private string _renamingOldName = "";
    /// <summary>닫은 탭 (마지막이 가장 최근) — Reopen Closed Tab.</summary>
    private readonly List<SessionTab> _closedTabs = [];
    /// <summary>닫는 중(확인 창이 떠 있는) 탭 — Ctrl+W 연타나 "다른 탭 닫기"와 겹쳐 두 번 닫지 않게.</summary>
    private readonly HashSet<TabItem> _closingTabs = [];
    private TabItem? _dragTab;
    private Point _dragStart;

    private void HookTabManagement()
    {
        QueryTabs.AddHandler(DoubleTappedEvent, OnQueryTabsDoubleTapped);
        QueryTabs.AddHandler(PointerPressedEvent, OnQueryTabsPointerPressed, RoutingStrategies.Bubble, handledEventsToo: true);
        QueryTabs.AddHandler(PointerMovedEvent, OnQueryTabsPointerMoved, RoutingStrategies.Bubble, handledEventsToo: true);
        QueryTabs.AddHandler(PointerReleasedEvent, (_, _) => _dragTab = null, RoutingStrategies.Bubble, handledEventsToo: true);
        HookTabFiles();
        RefreshResultsDockMenu();
        // 탭 머리의 실행 중·오류·TX·접속 색 표시 — 바뀌는 곳이 여럿이라 짧게 훑는다 (탭 수만큼의 속성 읽기)
        var states = new DispatcherTimer { Interval = TabStateInterval };
        states.Tick += (_, _) =>
        {
            foreach (var tab in _tabs)
            {
                if (tab.Content is QueryTabView view)
                    RefreshTabState(tab, view);
            }
        };
        states.Start();
    }

    /// <summary>
    /// 탭 머리(제목 줄)에서 난 포인터 이벤트면 그 탭. 본문(에디터·그리드)과
    /// 탭 안의 단추(✕)·이름 입력칸에서 난 것은 null.
    /// </summary>
    private static TabItem? HeaderTabFrom(object? source)
    {
        if (source is not Visual visual
            || visual.FindAncestorOfType<QueryTabView>(includeSelf: true) is not null
            || visual.FindAncestorOfType<Button>(includeSelf: true) is not null
            || visual.FindAncestorOfType<TextBox>(includeSelf: true) is not null)
            return null;
        return visual.FindAncestorOfType<TabItem>(includeSelf: true);
    }

    /// <summary>탭 제목 — 이름을 고치는 중이면 고치기 전 이름. Header 를 직접 읽지 말고 이것을 쓴다.</summary>
    private string TabTitle(TabItem item, string fallback) =>
        item.Header as string
        ?? (ReferenceEquals(item, _renamingTab) ? _renamingOldName : null)
        ?? fallback;

    /// <summary>메뉴 머리글에서 '_' 는 단축 글자 표시라 그대로 보이게 겹친다.</summary>
    private static string MenuText(string text) => text.Replace("_", "__");

    private void OnQueryTabsDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (HeaderTabFrom(e.Source) is not { } item)
            return;
        e.Handled = true;
        BeginRenameTab(item);
    }

    // ---------- 끌어서 순서 바꾸기 ----------

    private void OnQueryTabsPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _dragTab = e.GetCurrentPoint(QueryTabs).Properties.IsLeftButtonPressed && _renamingTab is null
            ? HeaderTabFrom(e.Source)
            : null;
        _dragStart = e.GetPosition(QueryTabs);
    }

    private void OnQueryTabsPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragTab is not { } dragged)
            return;
        if (!e.GetCurrentPoint(QueryTabs).Properties.IsLeftButtonPressed)
        {
            _dragTab = null;
            return;
        }
        var pos = e.GetPosition(QueryTabs);
        if (Math.Abs(pos.X - _dragStart.X) < TabDragThreshold)
            return;
        if (QueryTabs.InputHitTest(pos) is not Visual hit
            || hit.FindAncestorOfType<TabItem>(includeSelf: true) is not { } target
            || ReferenceEquals(target, dragged))
            return;
        var from = _tabs.IndexOf(dragged);
        var to = _tabs.IndexOf(target);
        if (from < 0 || to < 0 || !PassedMiddle(target, pos.X, movingRight: to > from))
            return;
        _tabs.Move(from, to);
        QueryTabs.SelectedItem = dragged;
        _dragStart = pos;
    }

    /// <summary>대상 탭의 가운데를 넘어야 자리를 바꾼다 — 폭이 다른 탭 사이에서 왔다 갔다 하지 않게.</summary>
    private bool PassedMiddle(TabItem target, double x, bool movingRight)
    {
        if (target.TranslatePoint(new Point(0, 0), QueryTabs) is not { } origin)
            return false;
        var middle = origin.X + target.Bounds.Width / 2;
        return movingRight ? x > middle : x < middle;
    }

    // ---------- 우클릭 메뉴 ----------

    private void ShowTabContextMenu(TabItem item)
    {
        if (item.Content is not QueryTabView view)
            return;
        QueryTabs.SelectedItem = item;
        var index = _tabs.IndexOf(item);
        var hasFile = view.FilePath is not null;
        var flyout = new MenuFlyout();

        void Add(string header, Action action, bool enabled = true, KeyGesture? gesture = null)
        {
            var menuItem = new MenuItem { Header = header, IsEnabled = enabled, InputGesture = gesture };
            menuItem.Click += (_, _) => action();
            flyout.Items.Add(menuItem);
        }

        Add("Rename Tab…", () => BeginRenameTab(item));
        Add("Duplicate Tab", () => _ = DuplicateTabAsync(item, view));
        Add(view.IsPinned ? "Unpin Tab" : "Pin Tab", () => TogglePin(item, view));
        flyout.Items.Add(new Separator());
        Add(hasFile ? "Save Script" : "Save Script…", () => _ = SaveTabAsync(item, view, saveAs: false),
            gesture: new KeyGesture(Key.S, KeyModifiers.Control));
        Add("Save Script As…", () => _ = SaveTabAsync(item, view, saveAs: true));
        Add("Copy File Path", () => _ = Clipboard?.SetTextAsync(view.FilePath ?? ""), enabled: hasFile);
        Add("Show in Folder", () => RevealInFolder(view.FilePath!), enabled: hasFile);
        flyout.Items.Add(new Separator());
        Add("Close Tab", () => _ = TryCloseTabAsync(item, view), gesture: new KeyGesture(Key.W, KeyModifiers.Control));
        Add("Close Other Tabs", () => _ = CloseOtherTabsAsync(), enabled: _tabs.Count > 1);
        Add("Close Tabs to the Right", () => _ = CloseTabsToRightAsync(item), enabled: index >= 0 && index < _tabs.Count - 1);
        Add(ReopenClosedTabHeader(), () => _ = ReopenClosedTabAsync(), enabled: _closedTabs.Count > 0,
            gesture: new KeyGesture(Key.T, KeyModifiers.Control | KeyModifiers.Alt));
        flyout.ShowAt(item, showAtPointer: true);
    }

    private string ReopenClosedTabHeader() =>
        _closedTabs.Count > 0 ? $"Reopen Closed Tab — {MenuText(_closedTabs[^1].Title)}" : "Reopen Closed Tab";

    // ---------- 이름 바꾸기 (탭 머리 자리에서 바로 고친다) ----------

    private void BeginRenameTab(TabItem item)
    {
        if (_renamingTab is not null || item.Header is not string oldName)
            return;
        QueryTabs.SelectedItem = item;
        _renamingTab = item;
        _renamingOldName = oldName;
        var box = new TextBox
        {
            Text = oldName,
            MaxLength = MaxTabTitleLength,
            MinWidth = 90,
            MinHeight = 0,
            Padding = new Thickness(4, 1),
            FontSize = 12.5,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
        };
        var finished = false;
        void Finish(bool commit)
        {
            if (finished)
                return;
            finished = true;
            _renamingTab = null;
            var name = box.Text?.Trim();
            item.Header = commit && !string.IsNullOrEmpty(name) ? name : oldName;
            if (item.Content is QueryTabView view)
                view.FocusEditor();
        }
        box.KeyDown += (_, e) =>
        {
            if (e.Key is Key.Enter or Key.Escape)
            {
                e.Handled = true;
                Finish(commit: e.Key == Key.Enter);
            }
        };
        box.LostFocus += (_, _) => Finish(commit: true);
        item.Header = box;   // Control 은 HeaderTemplate 을 거치지 않고 그대로 그려진다
        Dispatcher.UIThread.Post(() =>
        {
            box.Focus();
            box.SelectAll();
        }, DispatcherPriority.Input);
    }

    // ---------- 탭 상태 표시 ----------

    private void TrackTab(TabItem item, QueryTabView view)
    {
        view.ApplyResultsDock(_options.ResultsDock, ResultsSplitFor(_options.ResultsDock));
        view.ResultsDockRequested += (_, dock) => SetResultsDock(dock);
        view.ResultsSplitChanged += SetResultsSplit;
        view.ModifiedChanged += _ => RefreshTabState(item, view);
        // 툴팁은 올릴 때마다 새로 — 접속·파일이 그 사이 바뀌어도 맞게
        item.PointerEntered += (_, _) => ToolTip.SetTip(item, TabToolTip(view));
        RefreshTabState(item, view);
    }

    /// <summary>
    /// 탭 머리 표시 — ● 저장 안 됨 · 📌 고정 · 실행 중 점 · ! 오류 · TX 커밋 안 한 트랜잭션 ·
    /// 접속 색 띠 (로그온 창에서 고른 색).
    /// </summary>
    private void RefreshTabState(TabItem item, QueryTabView view)
    {
        item.Classes.Set("dirty", HasUnsavedFile(view));
        item.Classes.Set("pinned", view.IsPinned);
        item.Classes.Set("running", view.IsExecuting);
        item.Classes.Set("failed", !view.IsExecuting && view.LastError is not null);
        item.Classes.Set("tx", view.InTransaction);
        var color = view.IsConnected ? view.SessionProfile?.Color ?? ConnectionColor.None : ConnectionColor.None;
        foreach (var each in ConnectionColors)
            item.Classes.Set($"conn{each}", each == color);
        if (ReferenceEquals(view, ActiveView))
            ModifiedLabel.Text = view.IsModified ? "Modified" : "";
    }

    private static readonly ConnectionColor[] ConnectionColors =
        [.. Enum.GetValues<ConnectionColor>().Where(c => c != ConnectionColor.None)];

    private void TogglePin(TabItem item, QueryTabView view)
    {
        view.IsPinned = !view.IsPinned;
        // 고정한 탭은 왼쪽 고정 무리의 끝으로, 푼 탭은 그 무리 바로 뒤로
        var from = _tabs.IndexOf(item);
        var to = _tabs.Count(t => !ReferenceEquals(t, item) && t.Content is QueryTabView { IsPinned: true });
        if (from >= 0 && from != to)
        {
            _tabs.Move(from, to);
            QueryTabs.SelectedItem = item;
        }
        RefreshTabState(item, view);
    }

    /// <summary>결과 창 자리를 모든 Query 탭에 맞추고 기억한다.</summary>
    private void SetResultsDock(ResultsDock dock)
    {
        _options.ResultsDock = dock;
        if (!IsShotMode)
            _options.Save();
        foreach (var view in AllViews())
            view.ApplyResultsDock(dock, ResultsSplitFor(dock));
        RefreshResultsDockMenu();
        StatusLabel.Text = $"결과 창을 {QueryTabView.DockName(dock)}에 둡니다";
    }

    private double ResultsSplitFor(ResultsDock dock) =>
        dock is ResultsDock.Bottom or ResultsDock.Top ? _options.ResultsSplitVertical : _options.ResultsSplitHorizontal;

    /// <summary>한 탭에서 구분선을 옮기면 다른 탭도 같은 비율로 (탭을 옮겨 다녀도 화면이 흔들리지 않게).</summary>
    private void SetResultsSplit(QueryTabView source, double ratio)
    {
        if (source.ResultsDock is ResultsDock.Bottom or ResultsDock.Top)
            _options.ResultsSplitVertical = ratio;
        else
            _options.ResultsSplitHorizontal = ratio;
        if (!IsShotMode)
            _options.Save();
        foreach (var view in AllViews())
        {
            if (!ReferenceEquals(view, source))
                view.ApplyResultsDock(_options.ResultsDock, ratio);
        }
    }

    private void OnMenuToggleResultsHidden(object? sender, RoutedEventArgs e) => ActiveView?.ToggleResultsHidden();
    private void RefreshResultsDockMenu()
    {
        ResultsBottomMenuItem.IsChecked = _options.ResultsDock == ResultsDock.Bottom;
        ResultsRightMenuItem.IsChecked = _options.ResultsDock == ResultsDock.Right;
        ResultsTopMenuItem.IsChecked = _options.ResultsDock == ResultsDock.Top;
        ResultsLeftMenuItem.IsChecked = _options.ResultsDock == ResultsDock.Left;
    }

    private void OnMenuResultsDock(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string tag } && Enum.TryParse<ResultsDock>(tag, out var dock))
            SetResultsDock(dock);
    }

    private void OnMenuToggleResultsMaximized(object? sender, RoutedEventArgs e) => ActiveView?.ToggleResultsMaximized();

    private static bool IsPinned(TabItem item) => item.Content is QueryTabView { IsPinned: true };

    /// <summary>Ctrl+1…8 = 그 번호의 탭, Ctrl+9 = 마지막 탭 (브라우저와 같게).</summary>
    private void SelectTabByNumber(int number)
    {
        if (_tabs.Count == 0)
            return;
        var index = number == 9 ? _tabs.Count - 1 : number - 1;
        if (index < _tabs.Count)
            QueryTabs.SelectedIndex = index;
    }

    private static int? TabNumberKey(Key key) => key switch
    {
        >= Key.D1 and <= Key.D9 => key - Key.D0,
        >= Key.NumPad1 and <= Key.NumPad9 => key - Key.NumPad0,
        _ => null,
    };

    private static string TabToolTip(QueryTabView view)
    {
        var encoding = view.FileEncoding is { } enc ? $"  ({ScriptFile.Label(enc)})" : "";
        var file = view.FilePath is { } path ? path + encoding : "파일 없음 — Ctrl+S 로 저장";
        var session = view.IsConnected
            ? $"{view.SessionDisplayName}{(view.IsPrivateSession ? " (전용 접속)" : "")}"
            : view.WantsPrivateSession ? "로그온하면 전용 접속으로 붙습니다" : "접속 안 됨";
        var state = view.IsExecuting ? "\n실행 중" : view.InTransaction ? "\n커밋 안 한 트랜잭션이 있습니다 (TX)" : "";
        return $"{file}\n접속: {session}{state}\n더블클릭 이름 바꾸기 · 우클릭 메뉴 · 끌어서 순서 바꾸기";
    }

    // ---------- 복제 · 닫기 · 다시 열기 ----------

    private SessionTab Snapshot(TabItem item, QueryTabView view) =>
        new(TabTitle(item, "Query"), view.GetSql(), view.FilePath, view.IsModified,
            view.IsPrivateSession || view.WantsPrivateSession, view.IsPinned);

    private async Task DuplicateTabAsync(TabItem item, QueryTabView view)
    {
        var isPrivate = view.IsPrivateSession && _profile is not null;
        await NewTabAsync(_profile, $"{TabTitle(item, "Query")} (copy)", view.GetSql(), isPrivate);
    }

    private static bool HasUnsavedFile(QueryTabView view) => view.FilePath is not null && view.IsModified;

    /// <summary>
    /// 사용자가 닫을 때 — 파일에 붙은 탭에 저장 안 한 변경이 있으면 먼저 묻는다.
    /// 닫은 탭은 Reopen Closed Tab 으로 되살릴 수 있게 기억한다.
    /// </summary>
    private async Task<bool> TryCloseTabAsync(TabItem item, QueryTabView view)
    {
        if (!_closingTabs.Add(item))
            return false;
        try
        {
            return await CloseConfirmedTabAsync(item, view);
        }
        finally
        {
            _closingTabs.Remove(item);
        }
    }

    private async Task<bool> CloseConfirmedTabAsync(TabItem item, QueryTabView view)
    {
        if (!await ConfirmCloseTabAsync(item, view))
            return false;
        if (view.FilePath is not null || !string.IsNullOrWhiteSpace(view.GetSql()))
        {
            _closedTabs.Add(Snapshot(item, view));
            if (_closedTabs.Count > MaxClosedTabs)
                _closedTabs.RemoveAt(0);
        }
        await CloseTabAsync(item, view);
        return true;
    }

    /// <summary>닫으면 잃는 것이 있으면 묻는다 — 실행 중인 쿼리, 전용 접속의 커밋 안 한 트랜잭션, 저장 안 한 파일.</summary>
    private async Task<bool> ConfirmCloseTabAsync(TabItem item, QueryTabView view)
    {
        var title = TabTitle(item, "Query");
        if (view.IsExecuting)
        {
            QueryTabs.SelectedItem = item;
            var txNote = view.InTransaction ? $"\n{AbortedTransactionNote}" : "";
            if (!await ConfirmAsync($"'{title}' 에서 쿼리가 실행 중입니다.{txNote}\n중단하고 닫을까요?"))
                return false;
            view.Cancel();
        }
        // 공유 접속의 트랜잭션은 탭을 닫아도 남는다 (다른 탭에서 커밋·롤백). 전용 접속은 탭과 함께 끊겨 롤백된다.
        if (view.IsPrivateSession && view.InTransaction)
        {
            QueryTabs.SelectedItem = item;
            if (!await ResolveTransactionsAsync([view],
                    $"'{title}' 의 전용 접속에 커밋하지 않은 변경이 있습니다.\n그냥 닫으면 롤백됩니다.", "닫기"))
                return false;
        }
        if (HasUnsavedFile(view))
        {
            QueryTabs.SelectedItem = item;
            var name = System.IO.Path.GetFileName(view.FilePath);
            if (!await ConfirmAsync($"'{name}' 의 변경 내용을 저장하지 않았습니다.\n저장하지 않고 닫을까요?"))
                return false;
        }
        return true;
    }

    /// <summary>
    /// 커밋 / 롤백 / 취소 를 묻고 그대로 한다 (Golden 의 닫기 전 Commit 확인).
    /// 고른 뒤에도 트랜잭션이 남으면 (실패·아직 실행 중) false — 닫지 않는다.
    /// </summary>
    private async Task<bool> ResolveTransactionsAsync(IReadOnlyList<QueryTabView> owners, string message, string action)
    {
        var choice = await ConfirmDialog.ChoiceAsync(this, message, $"커밋 후 {action}", $"롤백 후 {action}", "취소");
        if (choice is not (0 or 1))
            return false;
        // 같은 세션을 쓰는 탭의 문장·커서가 남아 있으면 커밋·롤백이 거부된다 — 먼저 멈추고 닫는다.
        // 공유 접속은 그 접속에 붙은 탭 모두, 전용 접속은 그 탭만.
        var sharing = owners.Any(o => !o.IsPrivateSession) ? AllViews().Where(v => !v.IsPrivateSession) : [];
        foreach (var view in owners.Where(o => o.IsPrivateSession).Concat(sharing).Distinct())
        {
            if (!await view.StopStatementAsync(StopStatementTimeout))
            {
                StatusLabel.Text = $"쿼리가 {StopStatementTimeout.TotalSeconds:0}초 안에 멈추지 않아 {action}하지 않았습니다 — Stop 뒤 다시 시도하세요";
                return false;
            }
        }
        foreach (var owner in owners)
        {
            if (choice == 0)
                await owner.CommitAsync();
            else
                await owner.RollbackAsync();
        }
        if (owners.FirstOrDefault(o => o.InTransaction) is not { } stuck)
            return true;
        StatusLabel.Text = $"{(choice == 0 ? "커밋" : "롤백")}하지 못해 {action}하지 않았습니다 — {stuck.InfoMessage}";
        return false;
    }

    /// <summary>
    /// PostgreSQL 은 문장이 실패·중단되면 그 트랜잭션 전체를 실패로 둔다 (Aurum 은 세이브포인트를 쓰지 않는다) —
    /// 그 뒤의 커밋은 롤백이 된다.
    /// </summary>
    private const string AbortedTransactionNote =
        "커밋 안 한 트랜잭션이 있습니다. 문장을 중단하면 PostgreSQL 은 그 트랜잭션을 커밋하지 못하고 롤백합니다.";

    private async Task CloseTabsToRightAsync(TabItem anchor)
    {
        var index = _tabs.IndexOf(anchor);
        if (index < 0)
            return;
        foreach (var tab in _tabs.Skip(index + 1).Where(t => !IsPinned(t)).ToList())
        {
            if (tab.Content is QueryTabView view)
                await TryCloseTabAsync(tab, view);
        }
    }

    private async void OnMenuReopenClosedTab(object? sender, RoutedEventArgs e) => await ReopenClosedTabAsync();

    private async Task ReopenClosedTabAsync()
    {
        if (_closedTabs.Count == 0)
        {
            StatusLabel.Text = "다시 열 탭이 없습니다";
            return;
        }
        var last = _closedTabs[^1];
        _closedTabs.RemoveAt(_closedTabs.Count - 1);
        await RestoreTabAsync(last);
    }

    /// <summary>기억해 둔 탭을 되살린다 — 파일이 있으면 디스크 내용과 같을 때만 "저장됨".</summary>
    private async Task<QueryTabView> RestoreTabAsync(SessionTab tab)
    {
        // 전용 접속 탭: 이미 로그온했으면 바로 전용 접속, 아니면 로그온할 때 연다
        var connectNow = tab.IsPrivate && _profile is not null;
        var view = await NewTabAsync(connectNow ? _profile : null, tab.Title, tab.Sql, connectNow);
        view.WantsPrivateSession = tab.IsPrivate && !connectNow;
        view.IsPinned = tab.IsPinned;
        if (tab.FilePath is { } path)
            AttachFileSnapshot(view, path, tab.Sql);
        if (_tabs.FirstOrDefault(t => ReferenceEquals(t.Content, view)) is { } item)
            RefreshTabState(item, view);
        return view;
    }
}
