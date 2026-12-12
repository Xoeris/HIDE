using System;
using System.Diagnostics;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using HIDE.Services.Auth;

namespace HIDE.Views;

/// <summary>
/// Xoeris sign-in and sign-up dialog with custom APEX window design.
/// </summary>
public sealed class AuthWindow : Window
{
    private static IBrush B(string c) => Brush.Parse(c);
    private static readonly IBrush Field = B("#24242E"), Line = B("#3A3A48"), Dim = B("#8A8A98"), Gold = B("#32F18A");

    private const string GithubIconData = "M12 2C6.477 2 2 6.484 2 12.017c0 4.425 2.865 8.18 6.839 9.504.5.092.682-.217.682-.483 0-.237-.008-.868-.013-1.703-2.782.605-3.369-1.343-3.369-1.343-.454-1.158-1.11-1.466-1.11-1.466-.908-.62.069-.608.069-.608 1.003.07 1.53 1.032 1.53 1.032.892 1.53 2.341 1.088 2.91.832.092-.647.35-1.088.636-1.338-2.22-.253-4.555-1.113-4.555-4.951 0-1.093.39-1.988 1.029-2.688-.103-.253-.446-1.272.098-2.65 0 0 .84-.27 2.75 1.026A9.564 9.564 0 0 1 12 6.844c.85.004 1.705.115 2.504.337 1.909-1.296 2.747-1.027 2.747-1.027.546 1.379.202 2.398.1 2.651.64.7 1.028 1.595 1.028 2.688 0 3.848-2.339 4.695-4.566 4.943.359.309.678.92.678 1.855 0 1.338-.012 2.419-.012 2.747 0 .268.18.58.688.482A10.019 10.019 0 0 0 22 12.017C22 6.484 17.522 2 12 2z";
    private const string GoogleIconData = "M22.56 12.25c0-.78-.07-1.53-.2-2.25H12v4.26h5.92c-.26 1.37-1.04 2.53-2.21 3.31v2.77h3.57c2.08-1.92 3.28-4.74 3.28-8.09z M12 23c2.97 0 5.46-.98 7.28-2.66l-3.57-2.77c-.98.66-2.23 1.06-3.71 1.06-2.86 0-5.29-1.93-6.16-4.53H2.18v2.84C3.99 20.53 7.7 23 12 23z M5.84 14.09c-.22-.66-.35-1.36-.35-2.09s.13-1.43.35-2.09V7.06H2.18C1.43 8.55 1 10.22 1 12s.43 3.45 1.18 4.94l2.85-2.22.81-.63z M12 5.38c1.62 0 3.06.56 4.21 1.64l3.15-3.15C17.45 2.09 14.97 1 12 1 7.7 1 3.99 3.47 2.18 7.06l3.66 2.84c.87-2.6 3.3-4.52 6.16-4.52z";

    private readonly TextBox _signId = new(), _signPw = new() { PasswordChar = '•' }, _signOtp = new() { MaxLength = 6 };
    private readonly TextBox _upUser = new(), _upEmail = new(), _upPw = new() { PasswordChar = '•' }, _upOtp = new() { MaxLength = 6 };
    private readonly CheckBox _remember = new() { Content = "Remember this device", IsChecked = true, Foreground = B("#CCCCCC"), Margin = new Thickness(0, 4, 0, 8) };
    private readonly TextBlock _signStatus = new() { TextWrapping = TextWrapping.Wrap, IsVisible = false, Margin = new Thickness(0, 6, 0, 0) };
    private readonly TextBlock _upStatus = new() { TextWrapping = TextWrapping.Wrap, IsVisible = false, Margin = new Thickness(0, 6, 0, 0) };
    private readonly StackPanel _signOtpPanel = new() { IsVisible = false, Spacing = 8, Margin = new Thickness(0, 8, 0, 0) };
    private readonly StackPanel _upOtpPanel = new() { IsVisible = false, Spacing = 8, Margin = new Thickness(0, 8, 0, 0) };
    private readonly TextBlock _otpHint = new() { Foreground = B("#8A8A98"), FontSize = 12 };
    private readonly Button _signBtn = new() { Content = "Sign In" };
    private string? _pendingId, _pendingPw; private bool _pendingRemember;

    public bool SignedIn { get; private set; }

    public AuthWindow()
    {
        Title = "Sign in to Xoeris";
        Width = 440;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        WindowDecorations = WindowDecorations.None;
        Background = Brushes.Transparent;
        TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
        Icon = null;

        var signIn = BuildSignIn();
        var signUp = BuildSignUp();
        signUp.IsVisible = false;

        var tabIn = Tab("Sign In", true);
        var tabUp = Tab("Sign Up", false);

        void Pick(bool inTab)
        {
            signIn.IsVisible = inTab;
            signUp.IsVisible = !inTab;
            ApplyTabStyle(tabIn, inTab);
            ApplyTabStyle(tabUp, !inTab);
        }

        tabIn.Click += (_, _) => Pick(true);
        tabUp.Click += (_, _) => Pick(false);

        var tabs = new Border
        {
            Background = B("#141419"),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(4),
            Margin = new Thickness(0, 0, 0, 16),
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                Children = { tabIn, tabUp }
            }
        };

        // Window Title Bar
        var closeBtn = new Button
        {
            Width = 46,
            Height = 36,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0, 11, 0, 0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
            Focusable = false,
            Content = new Avalonia.Controls.Shapes.Path
            {
                Data = Geometry.Parse("M0,0 L10,10 M10,0 L0,10"),
                StrokeThickness = 1.2,
                Stroke = B("#A0A0A8"),
                Width = 10,
                Height = 10,
                Stretch = Stretch.Uniform
            }
        };
        closeBtn.Click += (_, _) => Close();
        closeBtn.PointerEntered += (_, _) =>
        {
            closeBtn.Background = B("#E81123");
            if (closeBtn.Content is Avalonia.Controls.Shapes.Path p) p.Stroke = Brushes.White;
        };
        closeBtn.PointerExited += (_, _) =>
        {
            closeBtn.Background = Brushes.Transparent;
            if (closeBtn.Content is Avalonia.Controls.Shapes.Path p) p.Stroke = B("#A0A0A8");
        };

        var titleStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(14, 0, 0, 0),
            IsHitTestVisible = false
        };
        titleStack.Children.Add(new Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse("M12 2L3 9l9 13 9-13-9-9z"),
            Fill = Gold,
            Width = 13,
            Height = 13,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center
        });
        titleStack.Children.Add(new TextBlock
        {
            Text = "Sign in to Xoeris",
            Foreground = B("#CCCCCC"),
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        });

        var titleBar = new DockPanel
        {
            Height = 36,
            Background = Brushes.Transparent,
            LastChildFill = true
        };
        DockPanel.SetDock(closeBtn, Dock.Right);
        titleBar.Children.Add(closeBtn);
        titleBar.Children.Add(titleStack);

        var titleBarContainer = new Border
        {
            Height = 36,
            Background = B("#141419"),
            CornerRadius = new CornerRadius(11, 11, 0, 0),
            Child = titleBar
        };

        titleBarContainer.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                BeginMoveDrag(e);
            }
        };

        KeyDown += (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.Escape)
            {
                Close();
                e.Handled = true;
            }
        };

        Opened += (_, _) =>
        {
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            {
                var h = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
                if (h != IntPtr.Zero)
                {
                    int round = 2; // DWMWCP_ROUND
                    int colorRef = 0x38 | (0x2E << 8) | (0x2E << 16);
                    DwmSetWindowAttribute(h, 33, ref round, 4);
                    DwmSetWindowAttribute(h, 34, ref colorRef, 4);
                }
            }
        };

        var contentStack = new StackPanel { Margin = new Thickness(28, 20, 28, 24), Spacing = 0 };
        contentStack.Children.Add(new TextBlock
        {
            Text = "Xoeris account",
            FontSize = 20,
            FontWeight = FontWeight.Bold,
            Foreground = B("#FFFFFF"),
            Margin = new Thickness(0, 0, 0, 4)
        });
        contentStack.Children.Add(new TextBlock
        {
            Text = "Sign in to synchronize your account and subscriptions.",
            Foreground = Dim,
            FontSize = 12,
            Margin = new Thickness(0, 0, 0, 16)
        });
        contentStack.Children.Add(tabs);
        contentStack.Children.Add(signIn);
        contentStack.Children.Add(signUp);

        var mainDock = new DockPanel();
        DockPanel.SetDock(titleBarContainer, Dock.Top);
        mainDock.Children.Add(titleBarContainer);
        mainDock.Children.Add(contentStack);

        var outerFrame = new Border
        {
            Background = B("#1B1B22"),
            BorderBrush = B("#2E2E38"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            ClipToBounds = true,
            Child = mainDock
        };

        Content = outerFrame;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    private static Button Tab(string text, bool on)
    {
        var btn = new Button
        {
            Content = text,
            FontSize = 13,
            Padding = new Thickness(16, 7),
            CornerRadius = new CornerRadius(6),
            Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand)
        };
        ApplyTabStyle(btn, on);
        return btn;
    }

    private static void ApplyTabStyle(Button btn, bool active)
    {
        btn.Background = active ? B("#2A2D37") : Brushes.Transparent;
        btn.Foreground = active ? B("#FFFFFF") : Dim;
        btn.BorderBrush = active ? B("#353545") : Brushes.Transparent;
        btn.BorderThickness = new Thickness(1);
        btn.FontWeight = active ? FontWeight.SemiBold : FontWeight.Normal;
    }

    private static void Style(TextBox t, string mark)
    {
        t.Watermark = mark;
        t.Background = Field;
        t.Foreground = B("#FFFFFF");
        t.BorderBrush = Line;
        t.BorderThickness = new Thickness(1);
        t.CornerRadius = new CornerRadius(6);
        t.Padding = new Thickness(10, 8);
        t.MinHeight = 0;
    }

    private static void StylePrimary(Button b)
    {
        b.Background = Gold;
        b.Foreground = B("#1E1E1E");
        b.FontWeight = FontWeight.Bold;
        b.CornerRadius = new CornerRadius(6);
        b.HorizontalAlignment = HorizontalAlignment.Stretch;
        b.HorizontalContentAlignment = HorizontalAlignment.Center;
        b.Height = 36;
        b.Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand);
    }

    private static void StyleSecondary(Button b)
    {
        b.Background = B("#2A2D37");
        b.Foreground = B("#FFFFFF");
        b.BorderBrush = B("#3A3A48");
        b.BorderThickness = new Thickness(1);
        b.CornerRadius = new CornerRadius(6);
        b.Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand);
    }

    private static Control Labeled(string label, Control c)
    {
        var p = new StackPanel { Spacing = 4, Margin = new Thickness(0, 0, 0, 10) };
        p.Children.Add(new TextBlock { Text = label, Foreground = B("#B8B8C4"), FontSize = 12 });
        p.Children.Add(c);
        return p;
    }

    private static void Show(TextBlock t, string msg, bool ok)
    {
        t.Text = msg;
        t.Foreground = B(ok ? "#10B981" : "#FF6B6B");
        t.IsVisible = msg.Length > 0;
    }

    private Control BuildSignIn()
    {
        Style(_signId, "Email or username");
        Style(_signPw, "Password");
        Style(_signOtp, "6-digit code");
        StylePrimary(_signBtn);

        var verify = new Button { Content = "Verify code", Height = 32 };
        StyleSecondary(verify);
        var cancel = new Button { Content = "Cancel", Height = 32 };
        StyleSecondary(cancel);

        verify.Click += async (_, _) => await VerifyOtpAsync();
        cancel.Click += (_, _) =>
        {
            _signOtpPanel.IsVisible = false;
            _signOtp.Text = "";
            _pendingId = null;
            _pendingPw = null;
        };

        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(verify);
        row.Children.Add(cancel);

        _signOtpPanel.Children.Add(_otpHint);
        _signOtpPanel.Children.Add(_signOtp);
        _signOtpPanel.Children.Add(row);

        _signBtn.Click += async (_, _) => await SignInAsync();
        _signPw.KeyDown += async (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.Enter) await SignInAsync();
        };

        var p = new StackPanel();
        p.Children.Add(Labeled("Email or username", _signId));
        p.Children.Add(Labeled("Password", _signPw));
        p.Children.Add(_remember);
        p.Children.Add(new Border { Height = 8 });
        p.Children.Add(_signBtn);
        p.Children.Add(_signStatus);
        p.Children.Add(_signOtpPanel);
        p.Children.Add(Social());
        return p;
    }

    private Control BuildSignUp()
    {
        Style(_upUser, "Username");
        Style(_upEmail, "Email");
        Style(_upPw, "Password");
        Style(_upOtp, "6-digit code");

        var send = new Button { Content = "Send code", Height = 32, Margin = new Thickness(0, 0, 0, 10) };
        StyleSecondary(send);

        send.Click += async (_, _) =>
        {
            var email = (_upEmail.Text ?? "").Trim();
            if (!email.Contains('@'))
            {
                Show(_upStatus, "Valid email required.", false);
                return;
            }
            send.IsEnabled = false;
            Show(_upStatus, "Sending code...", true);
            var (ok, err, _) = await XoerisAuthService.RequestOtpAsync(email);
            send.IsEnabled = true;
            if (ok)
            {
                _upOtpPanel.IsVisible = true;
                Show(_upStatus, $"Code sent to {email}", true);
            }
            else
            {
                Show(_upStatus, err ?? "Failed to send code.", false);
            }
        };

        var create = new Button { Content = "Create account" };
        StylePrimary(create);

        create.Click += async (_, _) =>
        {
            string u = (_upUser.Text ?? "").Trim();
            string em = (_upEmail.Text ?? "").Trim();
            string pw = _upPw.Text ?? "";
            string otp = (_upOtp.Text ?? "").Trim();

            if (u.Length == 0 || em.Length == 0 || pw.Length == 0 || otp.Length != 6)
            {
                Show(_upStatus, "All fields and the 6-digit code are required.", false);
                return;
            }

            create.IsEnabled = false;
            var (ok, err, _) = await XoerisAuthService.SignUpOrUpdateAsync(u, em, pw, otp);
            create.IsEnabled = true;
            if (ok)
            {
                AuthSession.SetLoggedIn(em, u);
                Show(_upStatus, "Account created. Welcome!", true);
                await Task.Delay(600);
                Finish();
            }
            else
            {
                Show(_upStatus, err ?? "Sign up failed.", false);
            }
        };

        _upOtpPanel.Children.Add(Labeled("6-digit verification code", _upOtp));

        var p = new StackPanel();
        p.Children.Add(Labeled("Username", _upUser));
        p.Children.Add(Labeled("Email", _upEmail));
        p.Children.Add(send);
        p.Children.Add(_upOtpPanel);
        p.Children.Add(Labeled("Password", _upPw));
        p.Children.Add(new Border { Height = 8 });
        p.Children.Add(create);
        p.Children.Add(_upStatus);
        return p;
    }

    private Control Social()
    {
        var gitContent = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Spacing = 8 };
        gitContent.Children.Add(new Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse(GithubIconData),
            Fill = Brushes.White,
            Width = 15,
            Height = 15,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center
        });
        gitContent.Children.Add(new TextBlock
        {
            Text = "GitHub",
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 12.5,
            FontWeight = FontWeight.Medium,
            Foreground = B("#FFFFFF")
        });

        var gooContent = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Spacing = 8 };
        gooContent.Children.Add(new Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse(GoogleIconData),
            Fill = Brushes.White,
            Width = 15,
            Height = 15,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center
        });
        gooContent.Children.Add(new TextBlock
        {
            Text = "Google",
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 12.5,
            FontWeight = FontWeight.Medium,
            Foreground = B("#FFFFFF")
        });

        var git = new Button
        {
            Content = gitContent,
            Background = Field,
            BorderBrush = Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Height = 36,
            Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand)
        };

        var goo = new Button
        {
            Content = gooContent,
            Background = Field,
            BorderBrush = Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Height = 36,
            Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand)
        };

        git.Click += async (_, _) => await HostedAsync("github");
        goo.Click += async (_, _) => await HostedAsync("google");

        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 8, Margin = new Thickness(0, 12, 0, 0) };
        g.Children.Add(git);
        Grid.SetColumn(goo, 1);
        g.Children.Add(goo);

        var p = new StackPanel();
        p.Children.Add(new TextBlock
        {
            Text = "or continue with",
            Foreground = Dim,
            FontSize = 11.5,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 16, 0, 0)
        });
        p.Children.Add(g);
        return p;
    }

    private async Task SignInAsync()
    {
        string id = (_signId.Text ?? "").Trim(), pw = _signPw.Text ?? "";
        bool remember = _remember.IsChecked == true;
        if (id.Length == 0 || pw.Length == 0)
        {
            Show(_signStatus, "Identifier and password required.", false);
            return;
        }

        _signBtn.IsEnabled = false;
        _signStatus.IsVisible = false;

        try
        {
            var (ok, err, json) = await XoerisAuthService.LoginAsync(id, pw, AuthSession.DeviceId, null, remember);
            if (!ok || json == null)
            {
                Show(_signStatus, err ?? "Login failed.", false);
                return;
            }

            if (json["require_otp"]?.GetValue<bool>() == true)
            {
                _pendingId = id;
                _pendingPw = pw;
                _pendingRemember = remember;
                _otpHint.Text = $"Code sent to {json["email"]?.ToString() ?? id} (10 min expiry)";
                _signOtpPanel.IsVisible = true;
                Show(_signStatus, "Code required: check your email.", true);
                return;
            }

            string username = json["username"]?.ToString() ?? id;
            string email = json["email"]?.ToString() ?? id;
            string token = json["token"]?.ToString() ?? "";
            AuthSession.SetLoggedIn(email, username, token);
            if (!string.IsNullOrWhiteSpace(token))
            {
                _ = Task.Run(async () => await XoerisAuthService.SyncSubscriptionAsync(token));
            }
            Show(_signStatus, $"Welcome {username}!", true);
            await Task.Delay(500);
            Finish();
        }
        finally
        {
            _signBtn.IsEnabled = true;
        }
    }

    private async Task VerifyOtpAsync()
    {
        string otp = (_signOtp.Text ?? "").Trim();
        if (otp.Length != 6)
        {
            Show(_signStatus, "Enter the 6-digit code.", false);
            return;
        }

        if (_pendingId == null)
        {
            Show(_signStatus, "Session expired, try again.", false);
            _signOtpPanel.IsVisible = false;
            return;
        }

        var (ok, err, json) = await XoerisAuthService.LoginAsync(_pendingId, _pendingPw!, AuthSession.DeviceId, otp, _pendingRemember);
        if (ok && json != null)
        {
            string email = json["email"]?.ToString() ?? _pendingId;
            string username = json["username"]?.ToString() ?? _pendingId;
            string token = json["token"]?.ToString() ?? "";
            AuthSession.SetLoggedIn(email, username, token);
            if (!string.IsNullOrWhiteSpace(token))
            {
                _ = Task.Run(async () => await XoerisAuthService.SyncSubscriptionAsync(token));
            }
            Finish();
        }
        else
        {
            Show(_signStatus, err ?? "Verification failed.", false);
        }
    }

    private void Finish()
    {
        SignedIn = true;
        Close();
    }

    private async Task HostedAsync(string provider)
    {
        try
        {
            var listener = new System.Net.HttpListener();
            int port = 34192;
            for (; port < 34200; port++)
            {
                try
                {
                    listener.Prefixes.Clear();
                    listener.Prefixes.Add($"http://localhost:{port}/callback/");
                    listener.Start();
                    break;
                }
                catch { }
            }

            if (!listener.IsListening)
            {
                Show(_signStatus, "Could not open a local port for the browser sign-in.", false);
                return;
            }

            string redirect = $"/callback?port={port}&client=hide";

            _ = Task.Run(async () =>
            {
                try
                {
                    while (listener.IsListening)
                    {
                        var ctx = await listener.GetContextAsync();
                        ctx.Response.Headers.Add("Access-Control-Allow-Origin", "*");
                        ctx.Response.Headers.Add("Access-Control-Allow-Methods", "GET, POST, OPTIONS");
                        ctx.Response.Headers.Add("Access-Control-Allow-Headers", "*");
                        ctx.Response.Headers.Add("Access-Control-Allow-Private-Network", "true");

                        if (ctx.Request.HttpMethod == "OPTIONS")
                        {
                            ctx.Response.StatusCode = 204;
                            ctx.Response.Close();
                            continue;
                        }

                        string token = ctx.Request.QueryString["token"] ?? "";
                        var bytes = Encoding.UTF8.GetBytes("{\"ok\":true}");
                        ctx.Response.ContentType = "application/json";
                        ctx.Response.ContentLength64 = bytes.Length;
                        ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
                        ctx.Response.OutputStream.Close();

                        if (token.Length > 0)
                        {
                            Dispatcher.UIThread.Post(() => ProcessToken(token));
                            try { listener.Stop(); } catch { }
                            break;
                        }
                    }
                }
                catch { }
            });

            string state = "", authUrl = "";
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
                var body = JsonSerializer.Serialize(new { client = "hide", redirect_uri = redirect, provider });
                var resp = await http.PostAsync("/api/auth/init", new StringContent(body, Encoding.UTF8, "application/json"));
                if (resp.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                    if (doc.RootElement.TryGetProperty("state", out var st)) state = st.GetString() ?? "";
                    if (doc.RootElement.TryGetProperty("auth_url", out var au)) authUrl = au.GetString() ?? "";
                }
            }
            catch
            {
                state = Guid.NewGuid().ToString("N");
                authUrl = $"?state={state}&client=hide&port={port}&redirect_uri={Uri.EscapeDataString(redirect)}";
            }

            if (authUrl.Length == 0) authUrl = $"?state={state}&client=hide&port={port}&redirect_uri={Uri.EscapeDataString(redirect)}";
            if (!authUrl.Contains("provider=")) authUrl += (authUrl.Contains('?') ? "&" : "?") + "provider=" + provider;
            if (!authUrl.Contains("port=")) authUrl += $"&port={port}";

            Process.Start(new ProcessStartInfo { FileName = authUrl, UseShellExecute = true });
            Show(_signStatus, $"Opened your browser for {provider} sign-in. Finish there, then come back to HIDE.", true);
        }
        catch (Exception ex)
        {
            Show(_signStatus, ex.Message, false);
        }
    }

    private void ProcessToken(string token)
    {
        try
        {
            var parts = token.Split('.');
            if (parts.Length == 3)
            {
                string b64 = parts[1].Replace('-', '+').Replace('_', '/');
                b64 = b64.PadRight((b64.Length + 3) / 4 * 4, '=');
                using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(b64)));
                string email = doc.RootElement.TryGetProperty("email", out var em) ? em.GetString() ?? "" : "";
                if (email.Length > 0)
                {
                    AuthSession.SetLoggedIn(email, email.Split('@')[0], token);
                    _ = Task.Run(async () => await XoerisAuthService.SyncSubscriptionAsync(token));
                    Finish();
                    return;
                }
            }
        }
        catch { }
        Show(_signStatus, "Login completed in the browser, but the token could not be read.", false);
    }
}
