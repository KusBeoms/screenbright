using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ScreenBright.Core.Update;

/// <summary>
/// Self-update from GitHub Releases: downloads ScreenBright_v*.zip (ScreenBright.exe + ScreenBright.exe.sig), checks the
/// ECDSA signature, product name and version, then swaps the exe (a running exe can be renamed) and starts the new one.
/// </summary>
public static class Updater
{
    private const string ExeName = "ScreenBright.exe";
    private const long MaxBytes = 1L << 30;

    // Same release key as Quicklight; only the public half lives here (tools\sign-release.ps1 signs with the private half).
    private const string PublicKeyPem = """
        -----BEGIN PUBLIC KEY-----
        MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEzO8BoZFzfKl7w3+9JSSuHVzQvrhp
        Pz6EMykbVtJF2txcCgpNpIiBhdqli6M5e9LvE/9OefboxnZxeBLIMv+3Ng==
        -----END PUBLIC KEY-----
        """;

    private static readonly Regex AssetName = new(@"^ScreenBright(_v\d+(\.\d+){1,3})?\.zip$", RegexOptions.IgnoreCase);
    private static readonly HttpClient Http = CreateClient();

    /// <summary>Only the published single-file exe updates itself; a development build must not replace its own apphost.</summary>
#pragma warning disable IL3000 // empty Location is exactly how a single-file build is told apart
    public static bool IsPublishedBuild => string.IsNullOrEmpty(Assembly.GetEntryAssembly()?.Location);
#pragma warning restore IL3000

    private static string ExePath => Environment.ProcessPath ?? throw new InvalidOperationException("설치 위치를 알 수 없습니다.");

    public static Version CurrentVersion
    {
        get
        {
            var v = Assembly.GetEntryAssembly()!.GetName().Version!;
            return new Version(v.Major, v.Minor, Math.Max(0, v.Build));
        }
    }

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd($"ScreenBright/{CurrentVersion}");
        c.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return c;
    }

    /// <summary>Downloads and verifies the latest release if it is newer; returns its version and the verified exe, or null.</summary>
    public static async Task<(Version Version, string Path)?> DownloadLatestAsync(string repository)
    {
        if (!Regex.IsMatch(repository, @"^[A-Za-z0-9-]+/[A-Za-z0-9._-]+$")) throw new InvalidDataException($"'{repository}'은 GitHub 저장소(owner/name)가 아닙니다.");
        var json = await Http.GetStringAsync($"https://api.github.com/repos/{repository}/releases/latest");
        if (JsonNode.Parse(json) is not JsonObject release
            || release["draft"]?.GetValue<bool>() == true || release["prerelease"]?.GetValue<bool>() == true)
            return null;

        string? url = null;
        foreach (var a in release["assets"] as JsonArray ?? [])
        {
            // Downloads come from github.com only (it redirects to its own storage host).
            if (a?["name"]?.GetValue<string>() is { } name && AssetName.IsMatch(name)
                && Uri.TryCreate(a["browser_download_url"]?.GetValue<string>(), UriKind.Absolute, out var u)
                && u.Scheme == "https" && u.Host == "github.com")
            {
                url = u.ToString();
                break;
            }
        }
        if (url is null) return null;

        var exePath = ExePath;
        var zipPath = exePath + ".zip.part";
        var target = exePath + ".new";
        try
        {
            using (var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead))
            {
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength > MaxBytes) throw new InvalidDataException("다운로드가 너무 큽니다.");
                await using var src = await response.Content.ReadAsStreamAsync();
                await using var dst = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None);
                await src.CopyToAsync(dst);
            }

            using (var zip = ZipFile.OpenRead(zipPath))
            {
                var exeEntry = zip.GetEntry(ExeName) ?? throw new InvalidDataException($"{ExeName}이 릴리스에 없습니다.");
                var sigEntry = zip.GetEntry(ExeName + ".sig") ?? throw new InvalidDataException("서명 파일이 릴리스에 없습니다.");
                if (exeEntry.Length > MaxBytes || sigEntry.Length > 4096) throw new InvalidDataException("릴리스 파일 크기가 올바르지 않습니다.");
                var exe = ReadExactly(exeEntry);
                if (!VerifySignature(exe, System.Text.Encoding.ASCII.GetString(ReadExactly(sigEntry))))
                    throw new InvalidDataException("릴리스 서명이 일치하지 않습니다.");
                await File.WriteAllBytesAsync(target, exe);
            }

            var info = FileVersionInfo.GetVersionInfo(target);
            if (info.ProductName != "ScreenBright") throw new InvalidDataException("ScreenBright 릴리스가 아닙니다.");
            // The version inside the signed exe decides, not the tag: an old signed build re-published under a new tag must not downgrade anyone.
            var version = new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart);
            if (version <= CurrentVersion)
            {
                File.Delete(target);
                return null;
            }
            return (version, target);
        }
        catch
        {
            TryDelete(target);
            throw;
        }
        finally { TryDelete(zipPath); }
    }

    // The header's declared size is not trusted: read exactly that many bytes and require nothing more.
    private static byte[] ReadExactly(ZipArchiveEntry entry)
    {
        var buffer = new byte[entry.Length];
        using var s = entry.Open();
        s.ReadExactly(buffer);
        if (s.ReadByte() != -1) throw new InvalidDataException("릴리스 zip이 손상되었습니다.");
        return buffer;
    }

    internal static bool VerifySignature(byte[] data, string signatureBase64, string publicKeyPem = PublicKeyPem)
    {
        try
        {
            using var key = ECDsa.Create();
            key.ImportFromPem(publicKeyPem);
            return key.VerifyData(data, Convert.FromBase64String(signatureBase64.Trim()), HashAlgorithmName.SHA256);
        }
        catch (Exception e) when (e is CryptographicException or ArgumentException or FormatException) { return false; }
    }

    /// <summary>Swaps in the downloaded exe and starts it; the caller must exit right after so the new process can take the single-instance mutex.</summary>
    public static void ApplyAndRestart(string downloaded)
    {
        var exePath = ExePath;
        // A unique name: an older .old may still be mapped and cannot be replaced.
        var old = $"{exePath}.old-{Guid.NewGuid():N}";
        File.Move(exePath, old); // allowed while running: the image stays mapped under its new name
        try { File.Move(downloaded, exePath); }
        catch
        {
            File.Move(old, exePath);
            throw;
        }

        var psi = new ProcessStartInfo(exePath) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exePath)! };
        psi.ArgumentList.Add("--updated");
        psi.ArgumentList.Add(old);
        try { Process.Start(psi)?.Dispose(); }
        catch
        {
            // The new version would not start (e.g. blocked by antivirus): put the running version back.
            TryDelete(exePath);
            File.Move(old, exePath);
            throw;
        }
    }

    /// <summary>Run by the new version: deletes the previous exe once its process has exited, plus stale leftovers.</summary>
    public static void Cleanup(string oldFile) => _ = Task.Run(async () =>
    {
        var exePath = ExePath;
        var dir = Path.GetDirectoryName(exePath)!;
        var leftovers = Directory.EnumerateFiles(dir, Path.GetFileName(exePath) + ".old*").Append(exePath + ".new");
        // Only files next to us, never an arbitrary path from the command line.
        if (string.Equals(Path.GetDirectoryName(Path.GetFullPath(oldFile)), dir, StringComparison.OrdinalIgnoreCase))
            leftovers = leftovers.Append(oldFile);
        foreach (var file in leftovers.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            for (int i = 0; i < 60 && File.Exists(file); i++)
            {
                if (TryDelete(file)) break;
                await Task.Delay(500); // the old process is still shutting down
            }
        }
    });

    private static bool TryDelete(string path)
    {
        try { File.Delete(path); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}
