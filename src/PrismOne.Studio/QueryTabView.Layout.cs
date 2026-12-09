using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using PrismOne.Db.Core;

namespace PrismOne.Studio;

/// <summary>결과 창의 펼침 상태 — 보통 / 크게(에디터 접기) / 숨김(머리 줄만).</summary>
public enum ResultsPaneMode
{
    Normal,
    Maximized,
    Hidden,
}

/// <summary>
/// 결과 창 배치 — 에디터의 아래(기본)·오른쪽·위·왼쪽. 결과 머리 줄을 끌어 놓을 가장자리를 고르거나 단추로 바꾼다.
/// 머리 줄 더블클릭은 결과 창 크게 보기, 구분선 더블클릭은 나눈 비율 초기화.
/// </summary>
public partial class QueryTabView
{
    private const double DockDragThreshold = 6;
    /// <summary>끄는 동안 가운데 이 비율 안에 놓으면 아무것도 바꾸지 않는다 (취소).</summary>
    private const double DockCancelZone = 0.3;
    private const double DockPreviewRatio = 0.45;
    private const double SplitterThickness = 4;
    private const double MinSplitRatio = 0.1;
    private const double MaxSplitRatio = 10;
    /// <summary>옆에 둔 결과를 접었을 때 머리 줄 폭을 아직 모를 때 쓰는 값.</summary>
    private const double CollapsedSideFallbackWidth = 280;

    private ResultsDock _resultsDock = ResultsDock.Bottom;
    /// <summary>결과 : 에디터 크기 비율.</summary>
    private double _splitRatio = AppOptions.DefaultResultsSplitVertical;
    private ResultsPaneMode _paneMode = ResultsPaneMode.Normal;
    private Point? _dockDragStart;
    private IPointer? _dockPointer;
    private TopLevel? _dockKeyHost;
    private bool _dockDragging;
    private ResultsDock? _dockTarget;

    /// <summary>사용자가 결과 창 위치를 바꿨다 — 창이 모든 탭에 같이 맞추고 기억한다.</summary>
    public event Action<QueryTabView, ResultsDock>? ResultsDockRequested;

    /// <summary>사용자가 구분선을 끌어(또는 더블클릭해 초기화) 결과 : 에디터 비율을 바꿨다.</summary>
    public event Action<QueryTabView, double>? ResultsSplitChanged;

    public ResultsDock ResultsDock => _resultsDock;
    public ResultsPaneMode ResultsPaneMode => _paneMode;

    private static bool IsVertical(ResultsDock dock) => dock is ResultsDock.Bottom or ResultsDock.Top;

    private void HookResultsLayout()
    {
        ResultHeader.PointerPressed += OnResultHeaderPressed;
        ResultHeader.PointerMoved += OnResultHeaderMoved;
        ResultHeader.PointerReleased += OnResultHeaderReleased;
        ResultHeader.PointerCaptureLost += (_, _) => EndDockDrag();
        foreach (var button in new[] { DockBottomButton, DockRightButton, DockTopButton, DockLeftButton })
            button.Click += OnDockButtonClick;
        MaximizeResultsButton.Click += (_, _) => ToggleResultsMaximized();
        HideResultsButton.Click += (_, _) => ToggleResultsHidden();
        foreach (var button in new[] { ViewGridButton, ViewTextButton, ViewLogButton })
            button.Click += OnViewModeButtonClick;
        ResultSplitter.DragCompleted += (_, _) => OnSplitterDragCompleted();
        // 구분선 더블클릭 = 비율 초기화 (Thumb 가 누름을 먼저 먹으므로 터널로 받는다)
        ResultSplitter.AddHandler(PointerPressedEvent, OnSplitterPressed, RoutingStrategies.Tunnel);
        ApplyResultsDock(_resultsDock, _splitRatio);
        RefreshViewModeButtons();
    }

    /// <summary>결과 창을 <paramref name="dock"/> 쪽에, 결과 : 에디터 = <paramref name="ratio"/> 로 둔다.</summary>
    public void ApplyResultsDock(ResultsDock dock, double ratio)
    {
        _resultsDock = dock;
        _splitRatio = Math.Clamp(ratio, MinSplitRatio, MaxSplitRatio);
        var vertical = IsVertical(dock);
        var resultsFirst = dock is ResultsDock.Top or ResultsDock.Left;
        var editorSize = _paneMode == ResultsPaneMode.Maximized ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        var resultSize = _paneMode == ResultsPaneMode.Hidden
            ? new GridLength(CollapsedResultsSize(vertical))
            : new GridLength(_splitRatio, GridUnitType.Star);
        var splitSize = new GridLength(_paneMode == ResultsPaneMode.Normal ? SplitterThickness : 0);
        var first = resultsFirst ? resultSize : editorSize;
        var last = resultsFirst ? editorSize : resultSize;

        SplitHost.RowDefinitions.Clear();
        SplitHost.ColumnDefinitions.Clear();
        if (vertical)
            SplitHost.RowDefinitions.AddRange([new RowDefinition(first), new RowDefinition(splitSize), new RowDefinition(last)]);
        else
            SplitHost.ColumnDefinitions.AddRange([new ColumnDefinition(first), new ColumnDefinition(splitSize), new ColumnDefinition(last)]);

        PlaceInSplit(Editor, resultsFirst ? 2 : 0, vertical);
        PlaceInSplit(ResultSplitter, 1, vertical);
        PlaceInSplit(ResultArea, resultsFirst ? 0 : 2, vertical);
        ResultSplitter.ResizeDirection = vertical ? GridResizeDirection.Rows : GridResizeDirection.Columns;
        ResultSplitter.IsVisible = _paneMode == ResultsPaneMode.Normal;
        Editor.IsVisible = _paneMode != ResultsPaneMode.Maximized;
        ResultBody.IsVisible = _paneMode != ResultsPaneMode.Hidden;

        DockBottomButton.Classes.Set("active", dock == ResultsDock.Bottom);
        DockRightButton.Classes.Set("active", dock == ResultsDock.Right);
        DockTopButton.Classes.Set("active", dock == ResultsDock.Top);
        DockLeftButton.Classes.Set("active", dock == ResultsDock.Left);
        MaximizeResultsButton.Classes.Set("active", _paneMode == ResultsPaneMode.Maximized);
        HideResultsButton.Classes.Set("active", _paneMode == ResultsPaneMode.Hidden);
        ToolTip.SetTip(MaximizeResultsButton,
            _paneMode == ResultsPaneMode.Maximized ? "에디터 다시 보기 (Ctrl+Shift+M · 머리 줄 더블클릭)" : "결과 크게 보기 (Ctrl+Shift+M · 머리 줄 더블클릭)");
        ToolTip.SetTip(HideResultsButton,
            _paneMode == ResultsPaneMode.Hidden ? "결과 펼치기 (Ctrl+Shift+F12)" : "결과 접기 — 에디터만 보기 (Ctrl+Shift+F12)");
    }

    /// <summary>
    /// 접은 결과 창 = 머리 줄만. Auto 로 두면 별(*) 줄과 함께 잴 때 0 이 되어 머리 줄까지 사라지므로 픽셀로 준다.
    /// </summary>
    private double CollapsedResultsSize(bool vertical)
    {
        if (vertical)
            return ResultHeader.Height;
        ResultHeader.Measure(Size.Infinity);
        var width = ResultHeader.DesiredSize.Width;
        return width > 0 ? width : CollapsedSideFallbackWidth;
    }

    private static void PlaceInSplit(Control control, int index, bool vertical)
    {
        Grid.SetRow(control, vertical ? index : 0);
        Grid.SetColumn(control, vertical ? 0 : index);
    }

    public void ToggleResultsMaximized() =>
        SetPaneMode(_paneMode == ResultsPaneMode.Maximized ? ResultsPaneMode.Normal : ResultsPaneMode.Maximized);

    public void ToggleResultsHidden() =>
        SetPaneMode(_paneMode == ResultsPaneMode.Hidden ? ResultsPaneMode.Normal : ResultsPaneMode.Hidden);

    /// <summary>쿼리를 돌리면 접어 둔 결과를 다시 편다 (결과가 안 보이는 채로 끝나지 않게).</summary>
    private void RevealResults()
    {
        if (_paneMode == ResultsPaneMode.Hidden)
            SetPaneMode(ResultsPaneMode.Normal);
    }

    private void SetPaneMode(ResultsPaneMode mode)
    {
        _paneMode = mode;
        ApplyResultsDock(_resultsDock, _splitRatio);
        if (mode == ResultsPaneMode.Hidden)
            Editor.Focus();
    }

    private void OnDockButtonClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && Enum.TryParse<ResultsDock>(tag, out var dock))
            RequestResultsDock(dock);
    }

    private void RequestResultsDock(ResultsDock dock)
    {
        _paneMode = ResultsPaneMode.Normal;
        if (ResultsDockRequested is { } handler)
            handler(this, dock);
        else
            ApplyResultsDock(dock, IsVertical(dock) ? AppOptions.DefaultResultsSplitVertical : AppOptions.DefaultResultsSplitHorizontal);
    }

    // ---------- 나눈 비율 ----------

    private void OnSplitterDragCompleted()
    {
        var (editor, results) = SplitSizes();
        if (editor <= 1 || results <= 1)
            return;
        var ratio = Math.Clamp(results / editor, MinSplitRatio, MaxSplitRatio);
        _splitRatio = ratio;
        ResultsSplitChanged?.Invoke(this, ratio);
    }

    private void OnSplitterPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.ClickCount != 2)
            return;
        e.Handled = true;
        var ratio = IsVertical(_resultsDock) ? AppOptions.DefaultResultsSplitVertical : AppOptions.DefaultResultsSplitHorizontal;
        ApplyResultsDock(_resultsDock, ratio);
        ResultsSplitChanged?.Invoke(this, ratio);
    }

    /// <summary>지금 그려진 에디터·결과의 크기 (나눈 방향 기준).</summary>
    private (double Editor, double Results) SplitSizes()
    {
        var resultsFirst = _resultsDock is ResultsDock.Top or ResultsDock.Left;
        if (IsVertical(_resultsDock) && SplitHost.RowDefinitions.Count == 3)
        {
            var rows = SplitHost.RowDefinitions;
            return (rows[resultsFirst ? 2 : 0].ActualHeight, rows[resultsFirst ? 0 : 2].ActualHeight);
        }
        if (!IsVertical(_resultsDock) && SplitHost.ColumnDefinitions.Count == 3)
        {
            var cols = SplitHost.ColumnDefinitions;
            return (cols[resultsFirst ? 2 : 0].ActualWidth, cols[resultsFirst ? 0 : 2].ActualWidth);
        }
        return (0, 0);
    }

    // ---------- 머리 줄: 결과 요약·보기 전환 ----------

    private void UpdateResultSummary()
    {
        var parts = new[] { InfoRows, InfoTime };
        ResultSummary.Text = string.Join("  ·  ", Array.FindAll(parts, p => !string.IsNullOrWhiteSpace(p)));
    }

    private void OnViewModeButtonClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && Enum.TryParse<ResultViewMode>(tag, out var mode))
        {
            RevealResults();
            ResultView = mode;
            InfoChanged?.Invoke(this);   // 창의 Show: 단추도 맞춘다
        }
    }

    private void RefreshViewModeButtons()
    {
        ViewGridButton.Classes.Set("active", _resultView == ResultViewMode.Grid);
        ViewTextButton.Classes.Set("active", _resultView == ResultViewMode.Text);
        ViewLogButton.Classes.Set("active", _resultView == ResultViewMode.Log);
    }

    // ---------- 끌어서 옮기기 ----------

    private void OnResultHeaderPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(ResultHeader).Properties.IsLeftButtonPressed || IsInsideButton(e.Source))
            return;
        if (e.ClickCount == 2)
        {
            ToggleResultsMaximized();
            e.Handled = true;
            return;
        }
        _dockDragStart = e.GetPosition(LayoutRoot);
        _dockPointer = e.Pointer;
        e.Pointer.Capture(ResultHeader);
        e.Handled = true;
    }

    private void OnResultHeaderMoved(object? sender, PointerEventArgs e)
    {
        if (_dockDragStart is not { } start)
            return;
        var at = e.GetPosition(LayoutRoot);
        if (!_dockDragging)
        {
            if (Math.Abs(at.X - start.X) < DockDragThreshold && Math.Abs(at.Y - start.Y) < DockDragThreshold)
                return;
            _dockDragging = true;
            DockOverlay.IsVisible = true;
            // Esc = 취소. 초점이 이 탭 밖에 있어도 받도록 창에 건다
            _dockKeyHost = TopLevel.GetTopLevel(this);
            _dockKeyHost?.AddHandler(KeyDownEvent, OnDockDragKeyDown, RoutingStrategies.Tunnel);
        }
        ShowDockPreview(DockZoneAt(at, LayoutRoot.Bounds.Size));
    }

    private void OnResultHeaderReleased(object? sender, PointerReleasedEventArgs e)
    {
        var target = _dockDragging ? _dockTarget : null;
        e.Pointer.Capture(null);
        EndDockDrag();
        if (target is { } dock && (dock != _resultsDock || _paneMode != ResultsPaneMode.Normal))
            RequestResultsDock(dock);
    }

    private void OnDockDragKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || !_dockDragging)
            return;
        e.Handled = true;
        var pointer = _dockPointer;
        EndDockDrag();
        pointer?.Capture(null);
    }

    /// <summary>스크린샷 하니스용 — 끄는 중의 미리 보기를 그대로 띄운다 (null 이면 닫는다).</summary>
    internal void ShowDockDragPreviewForShot(ResultsDock? zone)
    {
        DockOverlay.IsVisible = zone is not null;
        if (zone is not null)
            ShowDockPreview(zone);
    }

    private void EndDockDrag()
    {
        _dockDragStart = null;
        _dockPointer = null;
        _dockDragging = false;
        _dockTarget = null;
        DockOverlay.IsVisible = false;
        _dockKeyHost?.RemoveHandler(KeyDownEvent, OnDockDragKeyDown);
        _dockKeyHost = null;
    }

    /// <summary>가장 가까운 가장자리 — 가운데 상자 안이면 null (놓으면 취소).</summary>
    internal static ResultsDock? DockZoneAt(Point at, Size size)
    {
        if (size.Width <= 0 || size.Height <= 0)
            return null;
        var x = Math.Clamp(at.X / size.Width, 0, 1);
        var y = Math.Clamp(at.Y / size.Height, 0, 1);
        var low = (1 - DockCancelZone) / 2;
        var high = 1 - low;
        if (x > low && x < high && y > low && y < high)
            return null;
        var nearest = Math.Min(Math.Min(x, 1 - x), Math.Min(y, 1 - y));
        return nearest == y ? ResultsDock.Top
            : nearest == 1 - y ? ResultsDock.Bottom
            : nearest == x ? ResultsDock.Left
            : ResultsDock.Right;
    }

    private void ShowDockPreview(ResultsDock? zone)
    {
        _dockTarget = zone;
        DockPreview.IsVisible = zone is not null;
        DockHint.Text = zone is { } z
            ? $"놓으면 결과 창을 {DockName(z)}에 둡니다 · Esc 취소"
            : "가장자리로 끌어 놓으세요 — 가운데에 놓거나 Esc 면 취소";
        if (zone is not { } dock)
            return;
        var size = LayoutRoot.Bounds.Size;
        var w = size.Width * DockPreviewRatio;
        var h = size.Height * DockPreviewRatio;
        var rect = dock switch
        {
            ResultsDock.Top => new Rect(0, 0, size.Width, h),
            ResultsDock.Left => new Rect(0, 0, w, size.Height),
            ResultsDock.Right => new Rect(size.Width - w, 0, w, size.Height),
            _ => new Rect(0, size.Height - h, size.Width, h),
        };
        Canvas.SetLeft(DockPreview, rect.X);
        Canvas.SetTop(DockPreview, rect.Y);
        DockPreview.Width = rect.Width;
        DockPreview.Height = rect.Height;
    }

    public static string DockName(ResultsDock dock) => dock switch
    {
        ResultsDock.Top => "위",
        ResultsDock.Left => "왼쪽",
        ResultsDock.Right => "오른쪽",
        _ => "아래",
    };

    private bool IsInsideButton(object? source)
    {
        for (var v = source as Visual; v is not null && !ReferenceEquals(v, ResultHeader); v = v.GetVisualParent())
        {
            if (v is Button)
                return true;
        }
        return false;
    }
}
