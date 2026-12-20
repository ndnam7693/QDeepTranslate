using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using QDeepTranslate.Models;

namespace QDeepTranslate.Services;

public sealed record UpdateCheckResult(
    bool Success,
    bool HasUpdate,
    string CurrentVersion,
    string LatestVersion,
    string ReleaseNotes,
    string? DownloadUrl,
    long AssetSizeBytes,
    string? ReleasePageUrl,
    string Message);

public static class UpdateService
{
    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"{AppInfo.AppName}/{AppInfo.CurrentVersion}");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    public static string ResolveEffectiveRepo(string? configuredRepo) =>
        !string.IsNullOrWhiteSpace(configuredRepo)
            ? configuredRepo.Trim()
            : AppInfo.DefaultGitHubRepo;

    public static async Task<UpdateCheckResult> CheckForUpdatesAsync(
        string? repoSlug = null,
        CancellationToken ct = default)
    {
        string current = AppInfo.CurrentVersion;
        string repo = ResolveEffectiveRepo(repoSlug).Trim().Trim('/');

        if (string.IsNullOrWhiteSpace(repo) || !repo.Contains('/'))
        {
            return new UpdateCheckResult(
                Success: false,
                HasUpdate: false,
                CurrentVersion: current,
                LatestVersion: current,
                ReleaseNotes: string.Empty,
                DownloadUrl: null,
                AssetSizeBytes: 0,
                ReleasePageUrl: null,
                Message: LocalizationService.Get("update.no_repo"));
        }

        string url = $"https://api.github.com/repos/{repo}/releases/latest";
        try
        {
            using var resp = await Http.GetAsync(url, ct);
            if ((int)resp.StatusCode == 404)
            {
                return new UpdateCheckResult(
                    Success: true,
                    HasUpdate: false,
                    CurrentVersion: current,
                    LatestVersion: current,
                    ReleaseNotes: string.Empty,
                    DownloadUrl: null,
                    AssetSizeBytes: 0,
                    ReleasePageUrl: $"https://github.com/{repo}/releases",
                    Message: LocalizationService.Get("update.no_release"));
            }

            if (!resp.IsSuccessStatusCode)
            {
                return new UpdateCheckResult(
                    Success: false,
                    HasUpdate: false,
                    CurrentVersion: current,
                    LatestVersion: current,
                    ReleaseNotes: string.Empty,
                    DownloadUrl: null,
                    AssetSizeBytes: 0,
                    ReleasePageUrl: $"https://github.com/{repo}/releases",
                    Message: LocalizationService.Format("update.http_err", (int)resp.StatusCode));
            }

            var json = await resp.Content.ReadAsStringAsync(ct);
            return ParseGitHubReleaseJson(json, current);
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult(
                Success: false,
                HasUpdate: false,
                CurrentVersion: current,
                LatestVersion: current,
                ReleaseNotes: string.Empty,
                DownloadUrl: null,
                AssetSizeBytes: 0,
                ReleasePageUrl: null,
                Message: LocalizationService.Format("update.net_err", ex.Message));
        }
    }

    public static UpdateCheckResult ParseGitHubReleaseJson(string json, string currentVersion)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        string tagName = root.TryGetProperty("tag_name", out var t) ? (t.GetString() ?? "") : "";
        string latestClean = CleanVersionString(tagName);
        string body = root.TryGetProperty("body", out var b) ? (b.GetString() ?? "") : "";
        string htmlUrl = root.TryGetProperty("html_url", out var h) ? (h.GetString() ?? "") : "";

        string? downloadUrl = null;
        long assetSize = 0;

        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                string name = asset.TryGetProperty("name", out var n) ? (n.GetString() ?? "") : "";
                if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;

                string? dl = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
                long sz = asset.TryGetProperty("size", out var s) ? s.GetInt64() : 0;

                if (string.Equals(name, "QDeepTranslate.exe", StringComparison.OrdinalIgnoreCase))
                {
                    downloadUrl = dl;
                    assetSize = sz;
                    break;
                }

                if (downloadUrl == null)
                {
                    downloadUrl = dl;
                    assetSize = sz;
                }
            }
        }

        bool hasUpdate = IsNewerVersion(currentVersion, tagName);
        string message = hasUpdate
            ? LocalizationService.Format("update.available", latestClean, currentVersion)
            : LocalizationService.Format("update.up_to_date", currentVersion);

        return new UpdateCheckResult(
            Success: true,
            HasUpdate: hasUpdate,
            CurrentVersion: currentVersion,
            LatestVersion: string.IsNullOrWhiteSpace(latestClean) ? currentVersion : latestClean,
            ReleaseNotes: body.Trim(),
            DownloadUrl: downloadUrl,
            AssetSizeBytes: assetSize,
            ReleasePageUrl: string.IsNullOrWhiteSpace(htmlUrl) ? null : htmlUrl,
            Message: message);
    }

    public static bool IsNewerVersion(string currentVersion, string latestTag)
    {
        var cur = ParseSemVer(currentVersion);
        var latest = ParseSemVer(latestTag);
        if (cur == null || latest == null) return false;
        return latest > cur;
    }

    public static string CleanVersionString(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var s = raw.Trim().TrimStart('v', 'V');
        int dash = s.IndexOf('-');
        if (dash > 0) s = s[..dash];
        return s;
    }

    private static Version? ParseSemVer(string raw)
    {
        var clean = CleanVersionString(raw);
        if (string.IsNullOrWhiteSpace(clean)) return null;
        if (!clean.Contains('.')) clean += ".0.0";
        else if (clean.Count(c => c == '.') == 1) clean += ".0";
        return Version.TryParse(clean, out var v) ? v : null;
    }

    public static async Task<(bool Success, string Message)> DownloadAndInstallUpdateAsync(
        string downloadUrl,
        IProgress<int>? progress,
        Action shutdownApp,
        CancellationToken ct = default)
    {
        string? currentExe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(currentExe) || !File.Exists(currentExe))
            return (false, LocalizationService.Get("update.no_exe_path"));

        string tempExe = Path.Combine(Path.GetTempPath(), $"QDeepTranslate_Update_{Guid.NewGuid():N}.exe");
        string tempCmd = Path.Combine(Path.GetTempPath(), $"QDeepTranslate_ApplyUpdate_{Guid.NewGuid():N}.cmd");

        try
        {
            using var dlClient = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
            dlClient.DefaultRequestHeaders.UserAgent.ParseAdd($"{AppInfo.AppName}/{AppInfo.CurrentVersion}");

            using var resp = await dlClient.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
                return (false, LocalizationService.Format("update.download_http_err", (int)resp.StatusCode));

            long? totalBytes = resp.Content.Headers.ContentLength;
            await using (var srcStream = await resp.Content.ReadAsStreamAsync(ct))
            await using (var dstStream = new FileStream(tempExe, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            {
                var buffer = new byte[81920];
                long readTotal = 0;
                int read;
                while ((read = await srcStream.ReadAsync(buffer, ct)) > 0)
                {
                    await dstStream.WriteAsync(buffer.AsMemory(0, read), ct);
                    readTotal += read;
                    if (totalBytes is > 0)
                    {
                        int pct = (int)Math.Clamp((readTotal * 100L) / totalBytes.Value, 0, 100);
                        progress?.Report(pct);
                    }
                }
            }

            var fi = new FileInfo(tempExe);
            if (!fi.Exists || fi.Length < 500_000)
            {
                try { File.Delete(tempExe); } catch { }
                return (false, LocalizationService.Get("update.invalid_file"));
            }

            progress?.Report(100);

            string scriptContent = BuildUpdateBatchScript(
                Environment.ProcessId,
                tempExe,
                currentExe,
                IsInstallerAssetUrl(downloadUrl));
            await File.WriteAllTextAsync(tempCmd, scriptContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), ct);

            bool needsElevation = AppDataPaths.IsProtectedProgramFilesDirectory(Path.GetDirectoryName(currentExe));
            var psi = new ProcessStartInfo("cmd.exe", $"/c \"{tempCmd}\"")
            {
                WindowStyle = ProcessWindowStyle.Hidden,
                UseShellExecute = needsElevation,
                CreateNoWindow = !needsElevation
            };
            if (needsElevation)
                psi.Verb = "runas";

            Process.Start(psi);

            shutdownApp();
            return (true, LocalizationService.Get("update.installing"));
        }
        catch (Exception ex)
        {
            try { if (File.Exists(tempExe)) File.Delete(tempExe); } catch { }
            return (false, LocalizationService.Format("update.failed", ex.Message));
        }
    }

    public static bool IsInstallerAssetUrl(string? urlOrFileName)
    {
        if (string.IsNullOrWhiteSpace(urlOrFileName)) return false;
        string withoutQuery = urlOrFileName.Split('?', '#')[0];
        string fileName = Path.GetFileName(withoutQuery);
        return fileName.Contains("setup", StringComparison.OrdinalIgnoreCase) &&
               fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
    }

    public static string BuildUpdateBatchScript(
        int pid,
        string tempExePath,
        string currentExePath,
        bool isInstaller = false)
    {
        var script = new StringBuilder();
        script.AppendLine("@echo off");
        script.AppendLine("chcp 65001 >NUL");
        script.AppendLine("setlocal");
        script.AppendLine($"set PID={pid}");
        script.AppendLine("set /a COUNT=0");
        script.AppendLine(":waitloop");
        script.AppendLine("tasklist /FI \"PID eq %PID%\" 2>NUL | find \"%PID%\" >NUL");
        script.AppendLine("if %errorlevel%==0 (");
        script.AppendLine("  set /a COUNT+=1");
        script.AppendLine("  if %COUNT% GEQ 15 goto apply");
        script.AppendLine("  timeout /t 1 /nobreak >NUL");
        script.AppendLine("  goto waitloop");
        script.AppendLine(")");
        script.AppendLine(":apply");
        if (isInstaller)
        {
            script.AppendLine($"start \"\" /WAIT \"{tempExePath}\" /VERYSILENT /NORESTART /SUPPRESSMSGBOXES /CLOSEAPPLICATIONS");
            script.AppendLine($"del /F /Q \"{tempExePath}\" >NUL 2>&1");
        }
        else
        {
            script.AppendLine($"move /Y \"{tempExePath}\" \"{currentExePath}\" >NUL");
        }
        script.AppendLine($"start \"\" \"{currentExePath}\"");
        script.AppendLine("del \"%~f0\"");
        return script.ToString();
    }
}
