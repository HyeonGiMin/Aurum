using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Input.Platform;   // IClipboard.SetTextAsync 확장 메서드

namespace PrismOne.Studio;

/// <summary>
/// 결과 그리드 복사. DataGrid 기본 Ctrl+C 는 선택한 <b>행 전체</b>(헤더 포함)를 복사해서
/// 셀 값 하나만 가져갈 방법이 없었다.
///   Ctrl+C        — 지금 셀 값 하나 (여러 행을 골랐으면 그 행들, 헤더 포함)
///   Ctrl+Shift+C  — 고른 행들을 헤더와 함께
///   우클릭 메뉴    — Copy Cell / Copy Row(s) / Copy Row(s) with Header
/// </summary>
public partial class QueryTabView
{
    private void HookGridCopy()
    {
        ResultGrid.AddHandler(KeyDownEvent, OnGridCopyKeyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        ResultGrid.CellPointerPressed += OnGridCellPointerPressed;
        ResultGrid.ContextMenu = BuildGridContextMenu();
    }

    private void OnGridCopyKeyDown(object? sender, KeyEventArgs e)
    {
        var cmdOrCtrl = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta);
        // 셀 편집 중(편집 TextBox)의 Ctrl+C 는 그 TextBox 의 글자 복사다
        if (e.Key != Key.C || !cmdOrCtrl || e.Source is TextBox)
            return;
        e.Handled = true;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) || ResultGrid.SelectedItems.Count > 1)
            _ = CopySelectedRowsAsync(includeHeader: true);
        else
            _ = CopyCurrentCellAsync();
    }

    /// <summary>우클릭한 셀을 "지금 셀"로 — 그래야 메뉴의 Copy Cell 이 누른 그 셀을 복사한다.</summary>
    private void OnGridCellPointerPressed(object? sender, DataGridCellPointerPressedEventArgs e)
    {
        if (!e.PointerPressedEventArgs.GetCurrentPoint(ResultGrid).Properties.IsRightButtonPressed)
            return;
        var item = e.Row.DataContext;
        // 이미 고른 여러 행 위에서 우클릭하면 선택은 그대로 두고 칸만 옮긴다
        if (item is not null && !ResultGrid.SelectedItems.Contains(item))
            ResultGrid.SelectedItem = item;
        ResultGrid.CurrentColumn = e.Column;
    }

    private ContextMenu BuildGridContextMenu()
    {
        MenuItem Item(string header, string gesture, System.Func<Task> action)
        {
            var item = new MenuItem { Header = header, InputGesture = string.IsNullOrEmpty(gesture) ? null : KeyGesture.Parse(gesture) };
            item.Click += (_, _) => _ = action();
            return item;
        }

        return new ContextMenu
        {
            Items =
            {
                Item("Copy Cell", "Ctrl+C", CopyCurrentCellAsync),
                Item("Copy Row(s)", "", () => CopySelectedRowsAsync(includeHeader: false)),
                Item("Copy Row(s) with Header", "Ctrl+Shift+C", () => CopySelectedRowsAsync(includeHeader: true)),
            },
        };
    }

    /// <summary>지금 셀의 값 그대로 (잘린 셀이면 원문). 순번 칸이면 그 번호.</summary>
    public async Task CopyCurrentCellAsync()
    {
        if (ResultGrid.SelectedItem is not RowItem row || ResultGrid.CurrentColumn is not { } column)
        {
            SetInfo("Select a cell in the result grid first");
            return;
        }
        var index = CellIndexOf(column);
        var text = index < 0 ? row.Seq.ToString() : CellText(row, index) ?? "";
        await SetClipboardTextAsync(text);
        SetInfo($"Copied cell: {column.Header}");
    }

    /// <summary>고른 행들을 화면 순서·화면 컬럼 순서대로 탭 구분 텍스트로.</summary>
    public async Task CopySelectedRowsAsync(bool includeHeader)
    {
        var selected = ResultGrid.SelectedItems.OfType<RowItem>().ToHashSet();
        if (selected.Count == 0)
        {
            SetInfo("Select rows in the result grid first");
            return;
        }
        var columns = ResultGrid.Columns
            .OrderBy(c => c.DisplayIndex)
            .Select(c => (Header: c.Header?.ToString() ?? "", Index: CellIndexOf(c)))
            .Where(c => c.Index >= 0)
            .ToList();
        // SelectedItems 는 고른 순서라 화면 순서로 다시 줄 세운다
        var rows = (ResultGrid.ItemsSource ?? System.Array.Empty<RowItem>())
            .OfType<RowItem>()
            .Where(selected.Contains)
            .Select(r => (IReadOnlyList<string?>)columns.Select(c => CellText(r, c.Index)).ToList());

        await SetClipboardTextAsync(GridClipboard.Format(columns.Select(c => c.Header).ToList(), rows, includeHeader));
        SetInfo($"Copied {selected.Count:N0} row(s){(includeHeader ? " with header" : "")}");
    }

    private static int CellIndexOf(DataGridColumn column) =>
        column is DataGridBoundColumn { Binding: Binding binding } ? GridClipboard.CellIndex(binding.Path) : -1;

    private static string? CellText(RowItem row, int index) =>
        row.Raw is { } raw && index < raw.Length && raw[index] is { } full
            ? full
            : index < row.Cells.Length ? row.Cells[index] : null;

    private async Task SetClipboardTextAsync(string text)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            await clipboard.SetTextAsync(text);
    }
}
