using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace HIDE.Services;

/// <summary>The public GitHub repository: its documents, and new-release detection from its Releases page.</summary>
public static class UpdateService
{
    public const string Repo = "https://github.com/Xoeris/HIDE-IDE";
    public const string TermsUrl = Repo + "/blob/main/TERMS.md";
    public const string PrivacyUrl = Repo + "/blob/main/PRIVACY.md";
    public const string OpenSourceUrl = Repo + "/blob/main/OPEN-SOURCE.md";
    public const string HelpUrl = Repo + "/blob/main/HELP.md";
    public const string ContactUrl = Repo + "/blob/main/CONTACT.md";
    public const string ReportIssueUrl = Repo + "/issues/new";
    public const string ReleasesUrl = Repo + "/releases";

    /// <summary>The app version from the project's &lt;Version&gt;, e.g. "1.0.0".</summary>
    public static string CurrentVersion { get; } = ReadVersion();

    /// <summary>The date this build was made (yyyy-MM-dd), stamped in by the project file; empty if missing.</summary>
    public static string BuildDate { get; } =
        (Assembly.GetEntryAssembly() ?? typeof(UpdateService).Assembly).GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "BuildDate")?.Value ?? "";

    public sealed record Result(bool UpdateAvailable, string? LatestVersion, string? ReleaseUrl, string Message);

    /// <summary>
    /// Asks github.com/…/releases/latest where it redirects: to /releases/tag/&lt;tag&gt; when a release exists, or to
    /// /releases when none does. Not following the redirect keeps this to one small request and avoids the
    /// api.github.com rate limit (60 unauthenticated calls an hour).
    /// </summary>
    public static async Task<Result> CheckAsync()
    {
        try
        {
            using var handler = new HttpClientHandler { AllowAutoRedirect = false };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("HIDE/" + CurrentVersion);
            using var resp = await http.GetAsync(ReleasesUrl + "/latest", HttpCompletionOption.ResponseHeadersRead);
            string? location = resp.Headers.Location?.ToString();

            if (resp.StatusCode is HttpStatusCode.NotFound)
                return new(false, null, null, "Could not find the HIDE releases page.");
            if (location == null || !IsRedirect(resp.StatusCode))
                return new(false, null, null, $"Could not check for updates (GitHub answered {(int)resp.StatusCode}).");

            var m = Regex.Match(location, @"/releases/tag/([^/?#]+)");
            if (!m.Success)
                return new(false, null, null, $"HIDE is up to date (Version {CurrentVersion}). No releases have been published yet.");

            string tag = Uri.UnescapeDataString(m.Groups[1].Value);
            string releaseUrl = location.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? location : "https://github.com" + location;
            return IsNewer(tag, CurrentVersion)
                ? new(true, tag, releaseUrl, $"HIDE {tag} is available (you have {CurrentVersion}). Opening the release page…")
                : new(false, tag, releaseUrl, $"HIDE is up to date (Version {CurrentVersion}).");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new(false, null, null, "Could not check for updates: GitHub is not reachable.");
        }
    }

    private static bool IsRedirect(HttpStatusCode code) => (int)code is >= 300 and < 400;

    /// <summary>Compares "v1.2.3", "1.2.3-beta" etc. by their numeric part; a tag that isn't a version never counts as newer.</summary>
    internal static bool IsNewer(string tag, string current)
    {
        static Version? Parse(string s)
        {
            var m = Regex.Match(s, @"\d+(\.\d+){0,3}");
            return m.Success && Version.TryParse(m.Value.Contains('.') ? m.Value : m.Value + ".0", out var v) ? Normalize(v) : null;
        }
        static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0), Math.Max(v.Revision, 0));
        var latest = Parse(tag);
        var mine = Parse(current);
        return latest != null && mine != null && latest > mine;
    }

    private static string ReadVersion()
    {
        var asm = Assembly.GetEntryAssembly() ?? typeof(UpdateService).Assembly;
        string? info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrEmpty(info)) return info.Split('+')[0];   // drop the "+<commit>" suffix the SDK appends
        var v = asm.GetName().Version;
        return v == null ? "1.0.0" : $"{v.Major}.{v.Minor}.{Math.Max(v.Build, 0)}";
    }
}
