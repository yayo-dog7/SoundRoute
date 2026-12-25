using System.Net.Http;
using System.Reflection;
using System.Text.Json;

namespace SoundRoute.Services;

/// <summary>Phase 5.19: update check only (no auto-update).
/// On launch, asks the GitHub Releases API for the latest release
/// and reports it when it is newer than the running version.
/// Any failure (offline, rate limit, bad JSON) is silently ignored.
/// The repository slug lives in one constant so it can be swapped
/// at publication time.</summary>
public sealed class UpdateCheckService
{
    // TODO(公開時): 実際のGitHubリポジトリに差し替える。
    public const string RepositorySlug = "yayo-dog7/SoundRoute";

    public sealed record UpdateInfo(string Version, string ReleaseUrl);

    private readonly LocalLogger _logger;

    public UpdateCheckService(LocalLogger logger) => _logger = logger;

    public static Version CurrentVersion =>
        Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0);

    public async Task<UpdateInfo?> CheckAsync(CancellationToken ct = default)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("SoundRoute");
            http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            var url = $"https://api.github.com/repos/{RepositorySlug}/releases/latest";
            using var response = await http.GetAsync(url, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                _logger.Info($"Update check: HTTP {(int)response.StatusCode}; ignoring.");
                return null;
            }
            var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var tag = doc.RootElement.TryGetProperty("tag_name", out var t)
                ? t.GetString() : null;
            var htmlUrl = doc.RootElement.TryGetProperty("html_url", out var h)
                ? h.GetString() : null;
            if (string.IsNullOrWhiteSpace(tag) || string.IsNullOrWhiteSpace(htmlUrl))
                return null;
            var versionText = tag.Trim().TrimStart('v', 'V');
            if (!Version.TryParse(versionText, out var latest))
                return null;
            var current = CurrentVersion;
            var normalized = new Version(latest.Major, latest.Minor,
                Math.Max(latest.Build, 0));
            var currentNorm = new Version(current.Major, current.Minor,
                Math.Max(current.Build, 0));
            _logger.Info($"Update check: current={currentNorm} latest={normalized}");
            return normalized > currentNorm
                ? new UpdateInfo(versionText, htmlUrl)
                : null;
        }
        catch (Exception ex)
        {
            _logger.Info($"Update check failed silently: {ex.Message}");
            return null;
        }
    }
}
