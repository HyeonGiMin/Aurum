using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace PrismOne.Studio;

/// <summary>
/// 예/아니오 확인 창 — 그리드 삭제처럼 되돌리기 어려운 동작에만 쓴다
/// (Golden: "Delete %d selected records?").
/// </summary>
public static class ConfirmDialog
{
    public static async Task<bool> ShowAsync(Window owner, string message)
    {
        var result = false;
        var yes = new Button { Content = "Yes", MinWidth = 80, MinHeight = 30, IsDefault = true };
        var no = new Button { Content = "No", MinWidth = 80, MinHeight = 30, IsCancel = true };
        var dialog = new Window
        {
            Title = "Aurum",
            Icon = AppIcon.Shared,
            Width = 380,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            // Golden 처럼 작업표시줄에는 메인 창 하나만 — 부속 창은 창 선택 목록에 안 뜬다
            ShowInTaskbar = false,
            Content = new StackPanel
            {
                Margin = new Avalonia.Thickness(20),
                Spacing = 16,
                Children =
                {
                    new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { no, yes },
                    },
                },
            },
        };
        yes.Click += (_, _) => { result = true; dialog.Close(); };
        no.Click += (_, _) => dialog.Close();
        await dialog.ShowDialog(owner);
        return result;
    }

    /// <summary>
    /// 여러 갈래 중 하나 (예: 커밋 / 롤백 / 취소) — 고른 단추의 번호, 창을 그냥 닫으면 -1.
    /// 마지막 단추가 Esc(취소)다. 실수로 Enter 를 눌러 커밋되지 않게 기본 단추는 두지 않는다.
    /// </summary>
    public static async Task<int> ChoiceAsync(Window owner, string message, params string[] buttons)
    {
        var result = -1;
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
        };
        var dialog = new Window
        {
            Title = "Aurum",
            Icon = AppIcon.Shared,
            Width = 460,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            Content = new StackPanel
            {
                Margin = new Avalonia.Thickness(20),
                Spacing = 16,
                Children = { new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }, row },
            },
        };
        for (var i = 0; i < buttons.Length; i++)
        {
            var index = i;
            var button = new Button
            {
                Content = buttons[i],
                MinWidth = 80,
                MinHeight = 30,
                IsCancel = i == buttons.Length - 1,
            };
            button.Click += (_, _) =>
            {
                result = index;
                dialog.Close();
            };
            row.Children.Add(button);
        }
        await dialog.ShowDialog(owner);
        return result;
    }
}
