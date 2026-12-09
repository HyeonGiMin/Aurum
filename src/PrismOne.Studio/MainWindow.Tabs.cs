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

    /// <summary>이름을 고치는 중인 탭 — 그 동안 창 단축키(Shift+Enter 실행 등)를 막는다.</summary>
    private TabItem? _renamingTab;
    /// <summary>고치는 동안 Header 는 입력칸이라 — 그 사이 제목을 읽는 곳(세션 저장·MCP 등)은 이 이름을 본다.</summary>
    private string _renamingOldName = "";
    /// <summary>닫은 탭 (마지막이 가장 최근) — Reopen Closed Tab.</summary>
    private readonly List<SessionTab> _closedTabs = [];
    private TabItem? _dragTab;
    private Point _dragStart;

    private void HookTabManagement()
    {
        QueryTabs.AddHandler(DoubleTappedEvent, OnQueryTabsDoubleTapped);
        QueryTabs.AddHandler(PointerPressedEvent, OnQueryTabsPointerPressed, RoutingStrategies.Bubble, handledEventsToo: true);
        QueryTabs.AddHandler(PointerMovedEvent, OnQueryTabsPointerMoved, RoutingStrategies.Bubble, handledEventsToo: true);
        QueryTabs.AddHandler(PointerReleasedEvent, (_, _) => _dragTab = null, RoutingStrategies.Bubble, handledEventsToo: true);
        HookTabFiles();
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
        Add(ReopenClosedTabHeader(), () => _ = ReopenClosedTabAsync(), enabled: _closedTabs.Count > 0);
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
        view.ModifiedChanged += _ => RefreshTabState(item, view);
        // 툴팁은 올릴 때마다 새로 — 접속·파일이 그 사이 바뀌어도 맞게
        item.PointerEntered += (_, _) => ToolTip.SetTip(item, TabToolTip(view));
        RefreshTabState(item, view);
    }

    /// <summary>탭 이름 옆 ● (파일에 붙은 탭이 저장 뒤 바뀌었을 때).</summary>
    private void RefreshTabState(TabItem item, QueryTabView view)
    {
        item.Classes.Set("dirty", HasUnsavedFile(view));
        if (ReferenceEquals(view, ActiveView))
            ModifiedLabel.Text = view.IsModified ? "Modified" : "";
    }

    private static string TabToolTip(QueryTabView view)
    {
        var file = view.FilePath ?? "파일 없음 — Ctrl+S 로 저장";
        var session = view.IsConnected
            ? $"{view.SessionDisplayName}{(view.IsPrivateSession ? " (전용 접속)" : "")}"
            : "접속 안 됨";
        return $"{file}\n접속: {session}\n더블클릭 이름 바꾸기 · 우클릭 메뉴 · 끌어서 순서 바꾸기";
    }

    // ---------- 복제 · 닫기 · 다시 열기 ----------

    private SessionTab Snapshot(TabItem item, QueryTabView view) =>
        new(TabTitle(item, "Query"), view.GetSql(), view.FilePath, view.IsModified);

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
        if (HasUnsavedFile(view))
        {
            QueryTabs.SelectedItem = item;
            var name = System.IO.Path.GetFileName(view.FilePath);
            if (!await ConfirmAsync($"'{name}' 의 변경 내용을 저장하지 않았습니다.\n저장하지 않고 닫을까요?"))
                return false;
        }
        if (view.FilePath is not null || !string.IsNullOrWhiteSpace(view.GetSql()))
        {
            _closedTabs.Add(Snapshot(item, view));
            if (_closedTabs.Count > MaxClosedTabs)
                _closedTabs.RemoveAt(0);
        }
        await CloseTabAsync(item, view);
        return true;
    }

    private async Task CloseTabsToRightAsync(TabItem anchor)
    {
        var index = _tabs.IndexOf(anchor);
        if (index < 0)
            return;
        foreach (var tab in _tabs.Skip(index + 1).ToList())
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
        var view = await NewTabAsync(null, tab.Title, tab.Sql);
        if (tab.FilePath is { } path)
            AttachFileSnapshot(view, path, tab.Sql);
        return view;
    }
}
