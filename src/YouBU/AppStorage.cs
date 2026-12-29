using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Google.Apis.Util.Store;

namespace YouBU;

public sealed class AppState
{
    public List<UploadItem> Items { get; set; } = [];
    public List<PlaylistInfo> Playlists { get; set; } = [];
    public string ChannelId { get; set; } = "";
    public string DefaultPlaylistId { get; set; } = "";
    public VideoVisibility DefaultVisibility { get; set; } = VideoVisibility.Private;
    public bool NotifySubscribers { get; set; }
    public AppTheme Theme { get; set; }
}

/// <summary>Files kept in %LOCALAPPDATA%\YouBU (or in YOUBU_DATA when that variable is set).</summary>
public sealed class AppStorage
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public AppStorage(string? folder = null)
    {
        Folder = folder
            ?? Environment.GetEnvironmentVariable("YOUBU_DATA")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "YouBU");
        Directory.CreateDirectory(Folder);
    }

    public string Folder { get; }
    public string ClientSecretPath => Path.Combine(Folder, "client_secret.json");
    private string StatePath => Path.Combine(Folder, "state.json");

    /// <summary>A damaged file is set aside rather than overwritten; its path is returned in <paramref name="damaged"/>.</summary>
    public AppState Load(out string? damaged)
    {
        damaged = null;
        if (!File.Exists(StatePath)) return new();
        try
        {
            var state = JsonSerializer.Deserialize<AppState>(File.ReadAllText(StatePath), Json) ?? new();
            // The app was closed or crashed in the middle of these.
            foreach (var item in state.Items.Where(i => i.IsBusy)) item.Status = ItemStatus.Waiting;
            return state;
        }
        catch (JsonException)
        {
            damaged = Path.Combine(Folder, $"state.damaged-{DateTime.Now:yyyyMMdd-HHmmss}.json");
            File.Move(StatePath, damaged);
            return new();
        }
    }

    public void Save(AppState state)
    {
        var temp = StatePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(state, Json));
        File.Move(temp, StatePath, overwrite: true);
    }

    public void Log(string line)
    {
        try { File.AppendAllText(Path.Combine(Folder, "youbu.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}{Environment.NewLine}"); }
        catch (IOException) { }
    }
}

/// <summary>Keeps the Google sign-in token encrypted for the current Windows user.</summary>
public sealed class ProtectedTokenStore(string folder) : IDataStore
{
    private string PathOf(string key) =>
        Path.Combine(folder, "token-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16] + ".bin");

    public Task StoreAsync<T>(string key, T value)
    {
        var json = Google.Apis.Json.NewtonsoftJsonSerializer.Instance.Serialize(value);
        File.WriteAllBytes(PathOf(key), ProtectedData.Protect(Encoding.UTF8.GetBytes(json), null, DataProtectionScope.CurrentUser));
        return Task.CompletedTask;
    }

    public Task<T> GetAsync<T>(string key)
    {
        try
        {
            if (File.Exists(PathOf(key)))
            {
                var json = ProtectedData.Unprotect(File.ReadAllBytes(PathOf(key)), null, DataProtectionScope.CurrentUser);
                return Task.FromResult(Google.Apis.Json.NewtonsoftJsonSerializer.Instance.Deserialize<T>(Encoding.UTF8.GetString(json)));
            }
        }
        catch (CryptographicException) { } // Copied from another PC or user: sign in again.
        return Task.FromResult(default(T)!);
    }

    public Task DeleteAsync<T>(string key)
    {
        File.Delete(PathOf(key));
        return Task.CompletedTask;
    }

    public Task ClearAsync()
    {
        foreach (var file in Directory.GetFiles(folder, "token-*.bin")) File.Delete(file);
        return Task.CompletedTask;
    }
}
