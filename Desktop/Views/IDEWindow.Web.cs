using System;
using System.Collections.Generic;
using System.Diagnostics;
using HIDE.Models;
using HIDE.Services;

namespace HIDE.Views;

/// <summary>
/// Web shortcuts driven by Settings → Browser and Settings → Docs. The WPF build opened these in an in-window WebView2 tab; Avalonia
/// has no built-in web view, so they open in the system's default browser instead.
/// </summary>
public partial class IDEWindow
{
    private static string HomepageUrl => Normalize(SettingsService.GetString("browser.homepage", "https://duckduckgo.com"), "https://duckduckgo.com");
    private static string SearchTemplate => SettingsService.GetString("browser.searchProvider", "https://duckduckgo.com/?q=");
    private static string DocsUrl => Normalize(SettingsService.GetString("docs.hubUrl", "https://learn.microsoft.com/en-us/dotnet/"), "https://learn.microsoft.com/en-us/dotnet/");

    private static string Normalize(string url, string fallback)
    {
        url = url.Trim();
        if (url.Length == 0) return fallback;
        return url.Contains("://") ? url : "https://" + url;
    }

    /// <summary>Only http(s) URLs are ever handed to the shell.</summary>
    private void OpenInBrowser(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps))
        {
            StatusText.Text = "Not a web address: " + url;
            return;
        }
        try { OpenBrowserTab(u.AbsoluteUri); StatusText.Text = "Opened " + u.Host; }
        catch (Exception ex) { StatusText.Text = "Could not open the browser: " + ex.Message; }
    }

    private void SearchWeb(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return;
        OpenInBrowser(SearchTemplate + Uri.EscapeDataString(query.Trim()));
    }

    /// <summary>Palette results for the "?" prefix (web search).</summary>
    private List<CommandPaletteItem> WebSearchResults(string query) => query.Length == 0
        ? new() { new CommandPaletteItem { Name = "Type to search the web", Subtext = "Uses the search provider from Settings → Browser" } }
        : new() { new CommandPaletteItem { Name = $"Search the web for \"{query}\"", Subtext = new Uri(SearchTemplate.Replace("{", "")).Host, Action = () => SearchWeb(query) } };
}
