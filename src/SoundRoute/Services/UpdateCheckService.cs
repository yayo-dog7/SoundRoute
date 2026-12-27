using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace SoundRoute.Services;

/// <summary>Update check + one-click update.
/// On launch, asks the GitHub Releases API for the latest release
/// and reports it when it is newer than the running version.
/// When the user clicks the update button, the new SoundRoute.exe
/// is downloaded next to the running exe, verified against the
/// asset size / SHA-256 digest from the API, swapped in by
/// renaming the running exe to SoundRoute.old.exe (a running exe
/// cannot be overwritten, but it can be renamed), and relaunched.
/// The old exe is deleted on the next startup. Settings live in
/// %APPDATA% and are untouched. Any failure rolls back to the
/// previous exe and is reported, never leaving a broken install.
/// The repository slug lives in one constant so it can be swapped
/// at publication time.</summary>
public sealed class UpdateCheckService
{
    public const string RepositorySlug = "yayo-dog7/SoundRoute";

    public sealed record UpdateInfo(
        string Version,
        string ReleaseUrl,
        string? AssetUrl,
        long AssetSize,
        string? AssetDigest);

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
            var root = doc.RootElement;
            var tag = root.TryGetProperty("tag_name", out var t)
                ? t.GetString() : null;
            var htmlUrl = root.TryGetProperty("html_url", out var h)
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
            if (normalized <= currentNorm)
                return null;

            string? assetUrl = null;
            long assetSize = 0;
            string? assetDigest = null;
            if (root.TryGetProperty("assets", out var assets) &&
                assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    var name = asset.TryGetProperty("name", out var n)
                        ? n.GetString() : null;
                    if (!string.Equals(name, "SoundRoute.exe",
                            StringComparison.OrdinalIgnoreCase))
                        continue;
                    assetUrl = asset.TryGetProperty("browser_download_url", out var u)
                        ? u.GetString() : null;
                    assetSize = asset.TryGetProperty("size", out var s) &&
                                s.TryGetInt64(out var size) ? size : 0;
                    assetDigest = asset.TryGetProperty("digest", out var d)
                        ? d.GetString() : null;
                    break;
                }
            }
            return new UpdateInfo(versionText, htmlUrl, assetUrl, assetSize, assetDigest);
        }
        catch (Exception ex)
        {
            _logger.Info($"Update check failed silently: {ex.Message}");
            return null;
        }
    }

    /// <summary>Download the new exe, swap it in, and launch it.
    /// Returns true when the new process was started (the caller
    /// should then shut this process down). Progress is reported
    /// as 0..100 percent of the download.</summary>
    public async Task<bool> DownloadAndApplyAsync(
        UpdateInfo info, IProgress<int>? progress = null,
        CancellationToken ct = default)
    {
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(info.AssetUrl) ||
            string.IsNullOrWhiteSpace(exePath))
            return false;
        var dir = Path.GetDirectoryName(exePath);
        if (string.IsNullOrWhiteSpace(dir))
            return false;
        var newPath = Path.Combine(dir, "SoundRoute.new.exe");
        var oldPath = Path.Combine(dir, "SoundRoute.old.exe");
        var swapped = false;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("SoundRoute");
            using var response = await http.GetAsync(
                info.AssetUrl, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var total = info.AssetSize > 0
                ? info.AssetSize
                : response.Content.Headers.ContentLength ?? 0;
            await using (var source = await response.Content
                             .ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var dest = new FileStream(newPath, FileMode.Create,
                             FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[81920];
                long done = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, ct)
                            .ConfigureAwait(false)) > 0)
                {
                    await dest.WriteAsync(buffer.AsMemory(0, read), ct)
                        .ConfigureAwait(false);
                    done += read;
                    if (total > 0)
                        progress?.Report((int)Math.Min(100, done * 100 / total));
                }
            }

            var downloaded = new FileInfo(newPath);
            if (info.AssetSize > 0 && downloaded.Length != info.AssetSize)
                throw new InvalidDataException(
                    $"size mismatch: {downloaded.Length} != {info.AssetSize}");
            if (!string.IsNullOrWhiteSpace(info.AssetDigest) &&
                info.AssetDigest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            {
                var expected = info.AssetDigest["sha256:".Length..].Trim();
                await using var stream = File.OpenRead(newPath);
                var hash = Convert.ToHexString(
                    await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
                if (!string.Equals(hash, expected, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("SHA-256 digest mismatch");
            }

            // Swap: running exe -> .old.exe, new exe -> exe path.
            try { File.Delete(oldPath); } catch { /* replaced below if possible */ }
            File.Move(exePath, oldPath);
            swapped = true;
            File.Move(newPath, exePath);

            _logger.Info($"Update v{info.Version} applied; relaunching.");
            Process.Start(new ProcessStartInfo
            {
                FileName = exePath,
                WorkingDirectory = dir,
                UseShellExecute = true
            });
            return true;
        }
        catch (Exception ex)
        {
            _logger.Warn($"Update to v{info.Version} failed: {ex.Message}");
            try { File.Delete(newPath); } catch { /* best effort */ }
            if (swapped)
            {
                // Roll back so the previous version stays in place.
                try
                {
                    if (!File.Exists(exePath) && File.Exists(oldPath))
                        File.Move(oldPath, exePath);
                }
                catch { /* best effort */ }
            }
            return false;
        }
    }

    /// <summary>Delete the previous exe left over from a one-click
    /// update. Called on startup; the old process has exited by
    /// then, so the file is no longer locked.</summary>
    public static void CleanupOldExe()
    {
        try
        {
            var exePath = Environment.ProcessPath;
            var dir = string.IsNullOrWhiteSpace(exePath)
                ? null : Path.GetDirectoryName(exePath);
            if (string.IsNullOrWhiteSpace(dir))
                return;
            var oldPath = Path.Combine(dir, "SoundRoute.old.exe");
            if (File.Exists(oldPath))
                File.Delete(oldPath);
            var newPath = Path.Combine(dir, "SoundRoute.new.exe");
            if (File.Exists(newPath))
                File.Delete(newPath);
        }
        catch
        {
            // A leftover file is harmless; retry next startup.
        }
    }
}
