using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text.Json;
using TwinSeat.Core.Common;

namespace TwinSeat.Streaming;

/// <summary>
/// Downloads and extracts official portable Sunshine (LizardByte/Sunshine) from GitHub Releases
/// so users do not have to hunt for sunshine.exe manually.
/// </summary>
public sealed class SunshineDownloader(HttpClient httpClient)
{
    private const string LatestReleaseApi = "https://api.github.com/repos/LizardByte/Sunshine/releases/latest";

    public async Task<Result<string>> DownloadAndExtractPortableAsync(
        string destinationDir,
        IProgress<(int Percent, string Status)>? progress = null,
        CancellationToken ct = default)
    {
        try
        {
            Directory.CreateDirectory(destinationDir);
            progress?.Report((5, "Checking LizardByte/Sunshine latest release..."));

            using var req = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApi);
            req.Headers.UserAgent.Add(new ProductInfoHeaderValue("TwinSeat", "0.2.0"));
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

            using var resp = await httpClient.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return Result<string>.Failure($"GitHub API returned HTTP {(int)resp.StatusCode} for Sunshine.", "SUNSHINE_API_FAIL");

            await using var jsonStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(jsonStream, cancellationToken: ct).ConfigureAwait(false);

            string? zipUrl = null;
            string? zipName = null;
            if (doc.RootElement.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                // Prefer portable/lite Windows AMD64 zip, fallback to any non-debug Windows AMD64 zip
                foreach (var asset in assets.EnumerateArray())
                {
                    var name = asset.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                    var url = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
                    if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!name.Contains("windows", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!name.Contains("amd64", StringComparison.OrdinalIgnoreCase)) continue;
                    if (name.Contains("debug", StringComparison.OrdinalIgnoreCase)) continue;

                    var isPreferred = name.Contains("portable", StringComparison.OrdinalIgnoreCase)
                                   || name.Contains("lite", StringComparison.OrdinalIgnoreCase);

                    if (isPreferred || zipUrl is null)
                    {
                        zipUrl = url;
                        zipName = name;
                        if (isPreferred) break;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(zipUrl))
                return Result<string>.Failure("Could not find Windows AMD64 ZIP (portable/lite) in latest Sunshine release.", "SUNSHINE_ASSET_NOT_FOUND");

            var tempZip = Path.Combine(Path.GetTempPath(), $"twinseat-{zipName}");
            progress?.Report((15, $"Downloading {zipName}..."));

            using (var dlResp = await httpClient.GetAsync(zipUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                dlResp.EnsureSuccessStatusCode();
                var totalBytes = dlResp.Content.Headers.ContentLength ?? -1L;
                await using var remote = await dlResp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var local = File.Create(tempZip);

                var buffer = new byte[81920];
                long readTotal = 0;
                int lastPct = 15;
                int read;
                while ((read = await remote.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await local.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    readTotal += read;
                    if (totalBytes > 0)
                    {
                        var pct = 15 + (int)(readTotal * 65 / totalBytes);
                        if (pct >= lastPct + 3)
                        {
                            lastPct = pct;
                            progress?.Report((pct, $"Downloading Sunshine ({readTotal / 1024 / 1024} MB)..."));
                        }
                    }
                }
            }

            progress?.Report((82, "Extracting portable Sunshine..."));
            var tempExtract = Path.Combine(Path.GetTempPath(), $"twinseat-sunshine-extract-{Guid.NewGuid():N}");
            ZipFile.ExtractToDirectory(tempZip, tempExtract, overwriteFiles: true);

            // Handle ZIPs that wrap everything in a single top-level "Sunshine/" folder
            var foundExe = Directory.GetFiles(tempExtract, "sunshine.exe", SearchOption.AllDirectories).FirstOrDefault();
            if (foundExe is null)
                return Result<string>.Failure("Downloaded archive did not contain sunshine.exe.", "SUNSHINE_EXE_MISSING");

            var sourceRoot = Path.GetDirectoryName(foundExe)!;
            CopyDirectory(sourceRoot, destinationDir);

            try { File.Delete(tempZip); } catch { }
            try { Directory.Delete(tempExtract, recursive: true); } catch { }

            var finalExe = Path.Combine(destinationDir, "sunshine.exe");
            progress?.Report((100, "Sunshine ready!"));
            return Result<string>.Success(finalExe);
        }
        catch (Exception ex)
        {
            return Result<string>.Failure($"Sunshine download failed: {ex.Message}", "SUNSHINE_DL_ERROR");
        }
    }

    private static void CopyDirectory(string sourceDir, string targetDir)
    {
        Directory.CreateDirectory(targetDir);
        foreach (var file in Directory.GetFiles(sourceDir))
        {
            var dest = Path.Combine(targetDir, Path.GetFileName(file));
            File.Copy(file, dest, overwrite: true);
        }
        foreach (var subDir in Directory.GetDirectories(sourceDir))
        {
            var destSub = Path.Combine(targetDir, Path.GetFileName(subDir));
            CopyDirectory(subDir, destSub);
        }
    }
}
