using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace YouBU;

/// <param name="Sha256">Hash published by GitHub, or null when the answer has none.</param>
public sealed record UpdateInfo(Version Version, string Text, string DownloadUrl, string? Sha256);

/// <summary>
/// Updates YouBU from its GitHub releases. The archive is downloaded and checked while the program runs; the files are
/// swapped when it closes. Windows allows renaming a running program, so no separate updater is needed.
/// </summary>
public static class Updater
{
    private const string LatestRelease = "https://api.github.com/repos/chirick86/YouBU/releases/latest";
    private const string AssetName = "YouBU.zip", ProgramName = "YouBU.exe";
    private const string ZipSuffix = ".zip", NewSuffix = ".new", OldSuffix = ".old";

    public static Version Current { get; } = Normalize(typeof(Updater).Assembly.GetName().Version!);

    /// <summary>The version as in the release tag: 27.01.05, not 27.1.5.</summary>
    public static string CurrentText { get; } =
        typeof(Updater).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? Current.ToString();

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var http = new HttpClient();
        http.DefaultRequestHeaders.UserAgent.ParseAdd("YouBU/" + Current); // GitHub refuses requests without it.
        return http;
    }

    /// <summary>The latest release when it is newer than this program, otherwise null.</summary>
    public static async Task<UpdateInfo?> CheckAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var answer = await Http.GetAsync(LatestRelease, limit.Token);
        if (answer.StatusCode == HttpStatusCode.NotFound) return null; // No releases yet.
        answer.EnsureSuccessStatusCode();
        return Parse(await answer.Content.ReadAsStringAsync(limit.Token), Current);
    }

    /// <summary>Reads GitHub's description of a release. Null when it is not newer or has no archive.</summary>
    public static UpdateInfo? Parse(string json, Version current)
    {
        using var doc = JsonDocument.Parse(json);
        var text = (Text(doc.RootElement, "tag_name") ?? "").TrimStart('v', 'V');
        if (!Version.TryParse(text, out var parsed) || Normalize(parsed) is var version && version <= Normalize(current)) return null;
        if (!doc.RootElement.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return null;
        foreach (var asset in assets.EnumerateArray())
        {
            if (!AssetName.Equals(Text(asset, "name"), StringComparison.OrdinalIgnoreCase)) continue;
            if (Text(asset, "browser_download_url") is not { } url) return null;
            const string prefix = "sha256:";
            var digest = Text(asset, "digest");
            return new(version, text, url, digest?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true ? digest[prefix.Length..] : null);
        }
        return null;
    }

    private static string? Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>26.12.24 and 26.12.24.0 are the same version, but Version does not think so.</summary>
    private static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0), Math.Max(v.Revision, 0));

    /// <summary>Downloads and checks the update, leaving it next to <paramref name="exe"/>, which is not touched yet.</summary>
    public static async Task PrepareAsync(UpdateInfo update, string exe, IProgress<double>? progress = null)
    {
        var (zip, fresh) = (exe + ZipSuffix, exe + NewSuffix);
        try
        {
            await DownloadAsync(update.DownloadUrl, zip, progress);
            await Task.Run(() => Unpack(update, zip, fresh));
        }
        catch
        {
            TryDelete(fresh);
            throw;
        }
        finally
        {
            TryDelete(zip);
        }
    }

    private static async Task DownloadAsync(string url, string target, IProgress<double>? progress)
    {
        using var answer = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        answer.EnsureSuccessStatusCode();
        var total = answer.Content.Headers.ContentLength;
        await using var source = await answer.Content.ReadAsStreamAsync();
        await using var file = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None);
        var buffer = new byte[81920];
        long done = 0;
        while (true)
        {
            // The client's own time limit ends with the headers.
            using var stalled = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var read = await source.ReadAsync(buffer, stalled.Token);
            if (read == 0) break;
            await file.WriteAsync(buffer.AsMemory(0, read));
            done += read;
            if (total > 0) progress?.Report((double)done / total.Value);
        }
    }

    /// <summary>Checks the archive and takes the program out of it.</summary>
    public static void Unpack(UpdateInfo update, string zip, string fresh)
    {
        if (update.Sha256 is not null)
        {
            using var stream = File.OpenRead(zip);
            if (!Convert.ToHexString(SHA256.HashData(stream)).Equals(update.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The downloaded file is damaged.");
        }
        using (var archive = ZipFile.OpenRead(zip))
        {
            var entry = archive.GetEntry(ProgramName) ?? throw new InvalidDataException($"The archive has no {ProgramName}.");
            entry.ExtractToFile(fresh, overwrite: true);
        }
        var info = FileVersionInfo.GetVersionInfo(fresh);
        if (new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart) != update.Version)
            throw new InvalidDataException($"The downloaded file is not YouBU {update.Text}.");
    }

    /// <summary>
    /// Swaps the files; the old one stays as .old because it is still running. Call it last: parts of the running
    /// program that have not been loaded yet can no longer be read from its file afterwards.
    /// </summary>
    public static void Replace(string exe)
    {
        var old = exe + OldSuffix;
        File.Delete(old);
        File.Move(exe, old);
        try { File.Move(exe + NewSuffix, exe); }
        catch
        {
            File.Move(old, exe);
            throw;
        }
    }

    /// <summary>Deletes what an update has left. The previous version may need a moment to close.</summary>
    public static async Task CleanUpAsync(string exe)
    {
        for (var i = 0; i < 20 && !(TryDelete(exe + OldSuffix) & TryDelete(exe + NewSuffix) & TryDelete(exe + ZipSuffix)); i++) await Task.Delay(500);
    }

    private static bool TryDelete(string file)
    {
        try { File.Delete(file); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}
