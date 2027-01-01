using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using TwinSeat.Core.Common;

namespace TwinSeat.Core.Updates;

/// <summary>
/// Metadata describing a newer GitHub Release ready for download and verification.
/// </summary>
public sealed record UpdateCheckResult(
    bool UpdateAvailable,
    string CurrentVersion,
    string LatestVersion,
    string? DownloadUrl,
    string? ChecksumsUrl,
    string? ReleaseNotesUrl,
    string? ReleaseName);

/// <summary>
/// Checks GitHub Releases, downloads the new single-file <c>TwinSeat.exe</c>, verifies SHA-256,
/// and stages a safe detached self-swap script with automatic backup rollback.
/// </summary>
public sealed class GitHubReleaseUpdater(HttpClient httpClient)
{
    private const string ExpectedAssetName = "TwinSeat.exe";
    private const string ChecksumsAssetName = "SHA256SUMS.txt";

    public async Task<Result<UpdateCheckResult>> CheckForUpdateAsync(
        string repoSlug,
        string currentVersion,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(repoSlug) || !repoSlug.Contains('/'))
            return Result<UpdateCheckResult>.Failure("GitHub repository is not configured (expected owner/repo).", "REPO_NOT_SET");

        try
        {
            var url = $"https://api.github.com/repos/{repoSlug}/releases/latest";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.Add(new ProductInfoHeaderValue("TwinSeat", currentVersion));
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

            using var resp = await httpClient.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return Result<UpdateCheckResult>.Failure($"GitHub API returned HTTP {(int)resp.StatusCode}.", "GITHUB_HTTP_ERROR");

            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            var root = doc.RootElement;

            var tag = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? "" : "";
            var latestClean = tag.TrimStart('v', 'V');
            var releaseName = root.TryGetProperty("name", out var nameEl) ? nameEl.GetString() : tag;
            var htmlUrl = root.TryGetProperty("html_url", out var htmlEl) ? htmlEl.GetString() : null;

            string? exeUrl = null;
            string? exeAssetName = null;
            string? shaUrl = null;
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    var assetName = asset.TryGetProperty("name", out var aName) ? aName.GetString() : null;
                    var browserUrl = asset.TryGetProperty("browser_download_url", out var bUrl) ? bUrl.GetString() : null;
                    if (assetName is null) continue;

                    // Prefer versioned portable binary (TwinSeat-v0.3.1.exe), fallback to TwinSeat.exe
                    var isVersionedPortable = assetName.StartsWith("TwinSeat-v", StringComparison.OrdinalIgnoreCase)
                                           && assetName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                                           && !assetName.Contains("Setup", StringComparison.OrdinalIgnoreCase);

                    if (isVersionedPortable)
                    {
                        exeUrl = browserUrl;
                        exeAssetName = assetName;
                    }
                    else if (exeUrl is null && string.Equals(assetName, ExpectedAssetName, StringComparison.OrdinalIgnoreCase))
                    {
                        exeUrl = browserUrl;
                        exeAssetName = assetName;
                    }
                    else if (string.Equals(assetName, ChecksumsAssetName, StringComparison.OrdinalIgnoreCase))
                    {
                        shaUrl = browserUrl;
                    }
                }
            }

            var isNewer = IsNewerVersion(currentVersion, latestClean);
            return Result<UpdateCheckResult>.Success(new UpdateCheckResult(
                isNewer,
                currentVersion.TrimStart('v', 'V'),
                latestClean,
                exeUrl,
                shaUrl,
                htmlUrl,
                exeAssetName ?? releaseName));
        }
        catch (Exception ex)
        {
            return Result<UpdateCheckResult>.Failure($"Update check failed: {ex.Message}", "UPDATE_CHECK_FAILED");
        }
    }

    public async Task<Result<string>> DownloadAndVerifyAsync(
        UpdateCheckResult update,
        string updatesDir,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(update.DownloadUrl))
            return Result<string>.Failure("Release does not contain TwinSeat.exe asset.", "ASSET_MISSING");

        if (string.IsNullOrWhiteSpace(update.ChecksumsUrl))
            return Result<string>.Failure("Release does not contain SHA256SUMS.txt asset (refusing unverified binary).", "CHECKSUM_MISSING");

        try
        {
            Directory.CreateDirectory(updatesDir);

            // Download expected SHA-256 sums first
            var sumsText = await httpClient.GetStringAsync(update.ChecksumsUrl, ct).ConfigureAwait(false);
            var assetFileName = Path.GetFileName(new Uri(update.DownloadUrl).LocalPath);
            var expectedHash = ParseExpectedSha256(sumsText, assetFileName)
                            ?? ParseExpectedSha256(sumsText, ExpectedAssetName);
            if (string.IsNullOrWhiteSpace(expectedHash))
                return Result<string>.Failure($"SHA256SUMS.txt does not list {assetFileName}.", "CHECKSUM_PARSE_FAILED");

            var targetPath = Path.Combine(updatesDir, $"TwinSeat-{update.LatestVersion}.exe");
            await using (var remote = await httpClient.GetStreamAsync(update.DownloadUrl, ct).ConfigureAwait(false))
            await using (var local = File.Create(targetPath))
            {
                await remote.CopyToAsync(local, ct).ConfigureAwait(false);
            }

            var actualHash = await ComputeSha256Async(targetPath, ct).ConfigureAwait(false);
            if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(targetPath);
                return Result<string>.Failure("SHA-256 checksum mismatch! Update aborted.", "CHECKSUM_MISMATCH");
            }

            return Result<string>.Success(targetPath);
        }
        catch (Exception ex)
        {
            return Result<string>.Failure($"Download failed: {ex.Message}", "DOWNLOAD_FAILED");
        }
    }

    /// <summary>
    /// Writes and starts a detached PowerShell swap script that waits for the current process to exit,
    /// backs up the old executable to .bak, moves the verified update into place, and relaunches it.
    /// </summary>
    public static Result LaunchSelfSwapScript(string newExePath, string currentExePath, int currentPid, string updatesDir)
    {
        try
        {
            Directory.CreateDirectory(updatesDir);
            var scriptPath = Path.Combine(updatesDir, "apply-update.ps1");
            var escapedNew = newExePath.Replace("'", "''");
            var escapedCur = currentExePath.Replace("'", "''");
            var escapedBak = (currentExePath + ".bak").Replace("'", "''");

            var script = $$"""
                $ErrorActionPreference = 'Continue'
                $pidToWait = {{currentPid}}
                $newExe = '{{escapedNew}}'
                $curExe = '{{escapedCur}}'
                $bakExe = '{{escapedBak}}'
                $oldExe = $curExe + '.old'
                $logDir = Join-Path $env:LOCALAPPDATA 'TwinSeat\logs'
                New-Item -ItemType Directory -Force -Path $logDir | Out-Null
                $logFile = Join-Path $logDir 'update.log'
                function Log($m) { Add-Content -Path $logFile -Value "[$(Get-Date -Format 'HH:mm:ss')] $m" }

                Log "Update swap started: pid=$pidToWait new=$newExe cur=$curExe"
                try { Wait-Process -Id $pidToWait -Timeout 30 -ErrorAction SilentlyContinue } catch {}
                Start-Sleep -Milliseconds 900

                if (Test-Path $oldExe) { Remove-Item -Path $oldExe -Force -ErrorAction SilentlyContinue }
                if (Test-Path $curExe) { Copy-Item -Path $curExe -Destination $bakExe -Force -ErrorAction SilentlyContinue }

                $swapped = $false
                for ($i = 1; $i -le 12; $i++) {
                    try {
                        # Copy works across drives; rename-aside handles locked running exe (e.g. Seat 2 agent)
                        if (Test-Path $curExe) {
                            try {
                                Copy-Item -Path $newExe -Destination $curExe -Force -ErrorAction Stop
                                $swapped = $true
                                break
                            } catch {
                                Log "Direct copy attempt $i failed: $($_.Exception.Message); trying rename-aside..."
                                if (Test-Path $oldExe) { Remove-Item -Path $oldExe -Force -ErrorAction SilentlyContinue }
                                Rename-Item -Path $curExe -NewName ([System.IO.Path]::GetFileName($oldExe)) -Force -ErrorAction Stop
                                Copy-Item -Path $newExe -Destination $curExe -Force -ErrorAction Stop
                                $swapped = $true
                                break
                            }
                        } else {
                            Copy-Item -Path $newExe -Destination $curExe -Force -ErrorAction Stop
                            $swapped = $true
                            break
                        }
                    } catch {
                        Log "Swap attempt $i failed: $($_.Exception.Message)"
                        Start-Sleep -Milliseconds 600
                    }
                }

                if ($swapped) {
                    Remove-Item -Path $newExe -Force -ErrorAction SilentlyContinue
                    Log "Swap succeeded! Launching $curExe"
                } else {
                    Log "Swap FAILED — restoring backup $bakExe"
                    if (-not (Test-Path $curExe) -and (Test-Path $bakExe)) {
                        Copy-Item -Path $bakExe -Destination $curExe -Force -ErrorAction SilentlyContinue
                    }
                }

                if (Test-Path $curExe) {
                    Start-Process -FilePath $curExe -ArgumentList '--host'
                } else {
                    Log "CRITICAL: $curExe does not exist after swap!"
                }
                """;

            File.WriteAllText(scriptPath, script);

            Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true
            });

            return Result.Success();
        }
        catch (Exception ex)
        {
            return Result.Failure($"Failed to launch updater script: {ex.Message}", "SWAP_LAUNCH_FAILED");
        }
    }

    public static bool IsNewerVersion(string currentVersion, string candidateVersion)
    {
        var cur = ParseComparableVersion(currentVersion);
        var cand = ParseComparableVersion(candidateVersion);
        return cur is not null && cand is not null && cand > cur;
    }

    public static string? ParseExpectedSha256(string sumsContent, string fileName)
    {
        foreach (var rawLine in sumsContent.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = rawLine.Trim().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && parts[0].Length == 64 &&
                string.Equals(parts[^1].TrimStart('*'), fileName, StringComparison.OrdinalIgnoreCase))
            {
                return parts[0].ToLowerInvariant();
            }
        }
        return null;
    }

    private static Version? ParseComparableVersion(string raw)
    {
        var clean = raw.Trim().TrimStart('v', 'V').Split('-', '+')[0];
        if (Version.TryParse(clean, out var v))
            return new Version(v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision));
        return null;
    }

    private static async Task<string> ComputeSha256Async(string filePath, CancellationToken ct)
    {
        await using var stream = File.OpenRead(filePath);
        var hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
