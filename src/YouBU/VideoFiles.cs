using System.Runtime.InteropServices;

namespace YouBU;

public static class VideoFiles
{
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".mov", ".mkv", ".avi", ".wmv", ".webm", ".flv", ".mpg", ".mpeg",
        ".mpeg4", ".mpegps", ".3gp", ".3gpp", ".ts", ".mts", ".m2ts", ".ogv", ".hevc",
    };

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int StrCmpLogicalW(string a, string b);

    /// <summary>Expands folders, keeps only videos and sorts them like Explorer does (2 before 10).</summary>
    public static List<string> Collect(IEnumerable<string> paths, out int ignored)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
        var videos = new List<string>();
        ignored = 0;
        foreach (var path in paths)
        {
            if (Directory.Exists(path))
                videos.AddRange(Directory.EnumerateFiles(path, "*", options).Where(IsVideo));
            else if (File.Exists(path) && IsVideo(path))
                videos.Add(path);
            else
                ignored++;
        }
        videos = videos.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        videos.Sort(StrCmpLogicalW);
        return videos;
    }

    private static bool IsVideo(string path) => Extensions.Contains(Path.GetExtension(path));
}
