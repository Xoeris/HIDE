using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace HIDE.Views.Viewers;

/// <summary>Small modal prompts shared by the viewers.</summary>
internal static class ViewerDialogs
{
    public static async Task<bool> ConfirmAsync(Control owner, string message, string okText = "OK")
    {
        if (TopLevel.GetTopLevel(owner) is not Window window) return false;
        bool ok = false;
        var yes = new Button { Content = okText, MinWidth = 96, Classes = { "primary" } };
        var no = new Button { Content = "Cancel", MinWidth = 84, Classes = { "inactive" } };
        var dlg = new Window
        {
            Title = "HIDE", Width = 460, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = HIDE.Services.Theme.Brush("#1F1F1F"),
        };
        yes.Click += (_, _) => { ok = true; dlg.Close(); };
        no.Click += (_, _) => dlg.Close();
        dlg.Content = new StackPanel
        {
            Margin = new Thickness(20), Spacing = 18,
            Children =
            {
                new TextBlock { Text = message, Foreground = HIDE.Services.Theme.Brush("#FFFFFF"), TextWrapping = TextWrapping.Wrap },
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { yes, no } },
            },
        };
        await dlg.ShowDialog(window);
        return ok;
    }
}
