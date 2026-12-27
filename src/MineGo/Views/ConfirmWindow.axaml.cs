using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace MineGo.Views;

/// <summary>通用确认框（Avalonia 没有内置 MessageBox）。</summary>
public partial class ConfirmWindow : Window
{
    public ConfirmWindow()
    {
        InitializeComponent();
    }

    public static async Task<bool> AskAsync(Window owner, string title, string message,
        string okText = "确定", string cancelText = "取消", bool danger = false)
    {
        var dialog = new ConfirmWindow
        {
            Title = title,
        };
        dialog.TitleText.Text = title;
        dialog.MessageText.Text = message;
        dialog.OkButton.Content = okText;
        dialog.CancelButton.Content = cancelText;

        if (danger)
        {
            dialog.OkButton.Classes.Remove("primary");
            dialog.OkButton.Classes.Add("danger");
        }

        return await dialog.ShowDialog<bool>(owner);
    }

    public static async Task NotifyAsync(Window owner, string title, string message,
        string okText = "好的")
    {
        var dialog = new ConfirmWindow
        {
            Title = title,
        };
        dialog.TitleText.Text = title;
        dialog.MessageText.Text = message;
        dialog.OkButton.Content = okText;
        dialog.CancelButton.IsVisible = false;

        await dialog.ShowDialog<bool>(owner);
    }

    private void OnOk(object? sender, RoutedEventArgs e) => Close(true);

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(false);
}
