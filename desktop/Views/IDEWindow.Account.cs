using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using HIDE.Services.Auth;

namespace HIDE.Views;

/// <summary>Xoeris account: title-bar popup, sign-in dialog and the state shared with the Account settings page (ported from IDEWindow.Menu.UserAccount).</summary>
public partial class IDEWindow
{
    private void InitAccount()
    {
        var t = TitleBarPart;
        RefreshUserIdentity();
        t.AuthActionButton.Click += async (_, _) => { t.AccountToggleBtn.IsChecked = false; await SignInOrOutAsync(); };

        void Close() => t.AccountToggleBtn.IsChecked = false;
        t.AccountPopup.Child?.AddHandler(Button.ClickEvent, (object? _, Avalonia.Interactivity.RoutedEventArgs e) =>
        {
            if (e.Source is not Button b || b == t.AuthActionButton) return;
            switch (b.Content as string)
            {
                case "Settings": Close(); OpenSettings("General"); break;
                case "Manage Account": Close(); OpenSettings("Account"); break;
                case "Upgrade Plan": Close(); StatusText.Text = "Upgrade Plan: Not configured yet."; break;
                case "Check for Updates": Close(); _ = CheckForUpdatesAsync(); break;
                case "Help Document": Close(); OpenExternal(Services.UpdateService.HelpUrl); break;
                case "Contact Us": Close(); OpenExternal(Services.UpdateService.ContactUrl); break;
                case "Report Issue": Close(); OpenExternal(Services.UpdateService.ReportIssueUrl); break;
            }
        });
    }

    private async Task CheckForUpdatesAsync()
    {
        StatusText.Text = "Checking for updates…";
        var r = await Services.UpdateService.CheckAsync();
        StatusText.Text = r.Message;
        if (r.UpdateAvailable && r.ReleaseUrl != null) OpenExternal(r.ReleaseUrl);
    }

    private static void OpenExternal(string url)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    internal void RefreshUserIdentity()
    {
        var t = TitleBarPart;
        t.TitleBarAvatarInitial.Text = UserIdentity.AvatarInitial;
        t.PopupAvatarInitial.Text = UserIdentity.AvatarInitial;
        t.PopupDisplayName.Text = UserIdentity.DisplayName;
        t.PopupPlanTier.Text = UserIdentity.PlanTier;
        t.AuthActionButton.Content = UserIdentity.IsLoggedIn ? "Log Out" : "Sign In";
        ToolTip.SetTip(t.AuthActionButton, UserIdentity.IsLoggedIn ? UserIdentity.UserEmail : "Sign in with your Xoeris account (Levelist)");
        _settingsView?.RefreshAccount();
    }

    /// <summary>Opens the sign-in dialog; returns true when the user signed in.</summary>
    internal async Task<bool> SignInAsync()
    {
        var w = new AuthWindow();
        await w.ShowDialog(this);
        RefreshUserIdentity();
        if (w.SignedIn) StatusText.Text = $"Signed in as {UserIdentity.DisplayName}.";
        return w.SignedIn;
    }

    internal async Task SignInOrOutAsync()
    {
        if (!UserIdentity.IsLoggedIn) { await SignInAsync(); return; }
        if (await ConfirmSignOutAsync())
        {
            UserIdentity.Logout();
            RefreshUserIdentity();
            StatusText.Text = "Signed out. Click the account avatar to sign in.";
        }
    }

    private async Task<bool> ConfirmSignOutAsync()
    {
        bool yes = false;
        var ok = new Button { Content = "Log Out", Classes = { "accentFlat" }, MinWidth = 90, HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center };
        var no = new Button { Content = "Cancel", MinWidth = 90, HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center };
        var dlg = new Window
        {
            Title = "Log Out", Width = 380, SizeToContent = SizeToContent.Height, CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse("#1B1B22")),
        };
        var row = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right, Margin = new Avalonia.Thickness(0, 18, 0, 0) };
        row.Children.Add(no); row.Children.Add(ok);
        var body = new StackPanel { Margin = new Avalonia.Thickness(24) };
        body.Children.Add(new TextBlock { Text = $"Sign out {UserIdentity.DisplayName} ({UserIdentity.UserEmail})?", TextWrapping = Avalonia.Media.TextWrapping.Wrap, Foreground = HIDE.Services.Theme.Brush("#FFFFFF") });
        body.Children.Add(row);
        dlg.Content = body;
        ok.Click += (_, _) => { yes = true; dlg.Close(); };
        no.Click += (_, _) => dlg.Close();
        await dlg.ShowDialog(this);
        return yes;
    }
}
