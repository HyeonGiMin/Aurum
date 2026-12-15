using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;

namespace PrismOne.Studio;

/// <summary>
/// 상태바를 창 폭에 맞춘다. 오른쪽 칸들은 고정 폭이라 창이 좁으면 메시지 칸이 0 이 되고
/// 접속 pill·메시지가 옆 칸 위로 넘쳐 겹쳐 보였다. 메시지 칸이 최소 폭을 지킬 때까지
/// 덜 중요한 칸부터 숨긴다 (Selected → Script → Fetched → 커서 → Modified).
/// </summary>
public partial class MainWindow
{
    /// <summary>StatusGrid 칸 폭 (MainWindow.axaml 의 ColumnDefinitions 와 같게). 0 번은 메시지(*).</summary>
    private static readonly double[] StatusColumnWidths = { 0, 76, 150, 88, 196, 124 };

    /// <summary>폭이 모자랄 때 숨기는 순서 — 앞쪽일수록 덜 중요.</summary>
    private static readonly int[] StatusHideOrder = { 2, 5, 4, 3, 1 };

    /// <summary>메시지 칸(접속 pill + 메시지)이 지킬 최소 폭.</summary>
    private const double StatusMessageMinWidth = 240;

    private void HookStatusBarFit() =>
        StatusGrid.SizeChanged += (_, e) => FitStatusBar(e.NewSize.Width);

    private void FitStatusBar(double width)
    {
        var hidden = HiddenStatusColumns(width);
        for (var i = 1; i < StatusColumnWidths.Length; i++)
            StatusGrid.ColumnDefinitions[i].Width = new GridLength(hidden.Contains(i) ? 0 : StatusColumnWidths[i]);
        foreach (var child in StatusGrid.Children)
        {
            var column = Grid.GetColumn(child);
            if (column > 0)
                child.IsVisible = !hidden.Contains(column);
        }
    }

    /// <summary>폭 <paramref name="width"/> 에서 숨길 칸 번호들.</summary>
    private static HashSet<int> HiddenStatusColumns(double width)
    {
        var hidden = new HashSet<int>();
        foreach (var column in StatusHideOrder)
        {
            var fixedWidth = StatusColumnWidths.Where((_, i) => i > 0 && !hidden.Contains(i)).Sum();
            if (width - fixedWidth >= StatusMessageMinWidth)
                break;
            hidden.Add(column);
        }
        return hidden;
    }
}
