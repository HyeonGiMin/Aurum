using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using PrismOne.Db.Core;

namespace PrismOne.Studio;

/// <summary>
/// 결과 창 배치 — 에디터의 아래(기본)·오른쪽·위·왼쪽. 결과 머리 줄을 끌어 놓을 가장자리를 고르거나 단추로 바꾼다.
/// 머리 줄 더블클릭은 결과 창 크게 보기(에디터 접기).
/// </summary>
public partial class QueryTabView
{
    private const double DockDragThreshold = 6;
    /// <summary>끄는 동안 가운데 이 비율 안에 놓으면 아무것도 바꾸지 않는다 (취소).</summary>
    private const double DockCancelZone = 0.3;
    private const double DockPreviewRatio = 0.45;
    private const double SplitterThickness = 4;

    private ResultsDock _resultsDock = ResultsDock.Bottom;
    private bool _resultsMaximized;
    private Point? _dockDragStart;
    private bool _dockDragging;
    private ResultsDock? _dockTarget;

    /// <summary>사용자가 결과 창 위치를 바꿨다 — 창이 모든 탭에 같이 맞추고 기억한다.</summary>
    public event Action<QueryTabView, ResultsDock>? ResultsDockRequested;

    public ResultsDock ResultsDock => _resultsDock;

    private void HookResultsLayout()
    {
        ResultHeader.PointerPressed += OnResultHeaderPressed;
        ResultHeader.PointerMoved += OnResultHeaderMoved;
        ResultHeader.PointerReleased += OnResultHeaderReleased;
        ResultHeader.PointerCaptureLost += (_, _) => EndDockDrag();
        foreach (var button in new[] { DockBottomButton, DockRightButton, DockTopButton, DockLeftButton })
            button.Click += OnDockButtonClick;
        MaximizeResultsButton.Click += (_, _) => ToggleResultsMaximized();
        ApplyResultsDock(_resultsDock);
    }

    /// <summary>결과 창을 <paramref name="dock"/> 쪽에 둔다. 나눈 비율은 기본값으로 돌아간다.</summary>
    public void ApplyResultsDock(ResultsDock dock)
    {
        _resultsDock = dock;
        var vertical = dock is ResultsDock.Bottom or ResultsDock.Top;
        var resultsFirst = dock is ResultsDock.Top or ResultsDock.Left;
        var editorSize = _resultsMaximized ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        var splitSize = new GridLength(_resultsMaximized ? 0 : SplitterThickness);
        // 아래·위일 때는 결과가 더 넓게 (기존 1 : 1.6), 옆에 둘 때는 반반
        var resultSize = new GridLength(vertical ? 1.6 : 1, GridUnitType.Star);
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
        ResultSplitter.IsVisible = !_resultsMaximized;
        Editor.IsVisible = !_resultsMaximized;

        DockBottomButton.Classes.Set("active", dock == ResultsDock.Bottom);
        DockRightButton.Classes.Set("active", dock == ResultsDock.Right);
        DockTopButton.Classes.Set("active", dock == ResultsDock.Top);
        DockLeftButton.Classes.Set("active", dock == ResultsDock.Left);
        MaximizeResultsButton.Classes.Set("active", _resultsMaximized);
        ToolTip.SetTip(MaximizeResultsButton, _resultsMaximized ? "에디터 다시 보기 (더블클릭)" : "결과 크게 보기 (더블클릭)");
    }

    private static void PlaceInSplit(Control control, int index, bool vertical)
    {
        Grid.SetRow(control, vertical ? index : 0);
        Grid.SetColumn(control, vertical ? 0 : index);
    }

    public void ToggleResultsMaximized()
    {
        _resultsMaximized = !_resultsMaximized;
        ApplyResultsDock(_resultsDock);
        if (!_resultsMaximized)
            Editor.Focus();
    }

    private void OnDockButtonClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && Enum.TryParse<ResultsDock>(tag, out var dock))
            RequestResultsDock(dock);
    }

    private void RequestResultsDock(ResultsDock dock)
    {
        _resultsMaximized = false;
        if (ResultsDockRequested is { } handler)
            handler(this, dock);
        else
            ApplyResultsDock(dock);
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
        }
        ShowDockPreview(DockZoneAt(at, LayoutRoot.Bounds.Size));
    }

    private void OnResultHeaderReleased(object? sender, PointerReleasedEventArgs e)
    {
        var target = _dockDragging ? _dockTarget : null;
        e.Pointer.Capture(null);
        EndDockDrag();
        if (target is { } dock && (dock != _resultsDock || _resultsMaximized))
            RequestResultsDock(dock);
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
        _dockDragging = false;
        _dockTarget = null;
        DockOverlay.IsVisible = false;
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
            ? $"놓으면 결과 창을 {DockName(z)}에 둡니다"
            : "가장자리로 끌어 놓으세요 — 가운데에 놓으면 취소";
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
