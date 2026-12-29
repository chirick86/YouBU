using System.IO.Compression;
using System.Security.Cryptography;

namespace YouBU.Tests;

public sealed class UpdaterTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private string At(string name) => Path.Combine(_temp.Path, name);
    public void Dispose() => _temp.Dispose();

    private static string Release(string tag, string asset = "YouBU.zip") =>
        $$"""{"tag_name":"{{tag}}","assets":[{"name":"{{asset}}","browser_download_url":"https://x.test/f","digest":"sha256:AB"}]}""";

    [Theory]
    [InlineData("v27.01.05", true)]
    [InlineData("v26.12.29.1", true)]
    [InlineData("v26.12.29", false)]
    [InlineData("v26.12.28", false)]
    [InlineData("latest", false)]
    public void Only_a_newer_release_is_offered(string tag, bool offered) =>
        Assert.Equal(offered, Updater.Parse(Release(tag), new Version(26, 12, 29)) != null);

    [Fact]
    public void A_release_without_the_archive_is_ignored() =>
        Assert.Null(Updater.Parse(Release("v27.01.05", "YouBU.exe"), new Version(26, 12, 29)));

    [Fact]
    public void The_program_is_taken_from_a_good_archive_only()
    {
        // The test host stands for the program: it is an .exe with a version.
        var program = Environment.ProcessPath!;
        var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(program);
        var version = new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart);
        using (var zip = ZipFile.Open(At("a.zip"), ZipArchiveMode.Create)) zip.CreateEntryFromFile(program, "YouBU.exe");
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(At("a.zip"))));
        var good = new UpdateInfo(version, "x", "", hash);

        Updater.Unpack(good, At("a.zip"), At("new.exe"));
        Assert.Equal(File.ReadAllBytes(program), File.ReadAllBytes(At("new.exe")));
        Assert.Throws<InvalidDataException>(() => Updater.Unpack(good with { Sha256 = "00" }, At("a.zip"), At("new.exe")));
        Assert.Throws<InvalidDataException>(() => Updater.Unpack(good with { Version = new(99, 1, 1, 0) }, At("a.zip"), At("new.exe")));
    }

    [Fact]
    public void Replacing_keeps_the_old_file_and_undoes_a_failure()
    {
        File.WriteAllText(At("a.exe"), "old");
        Assert.Throws<FileNotFoundException>(() => Updater.Replace(At("a.exe"))); // Nothing has been downloaded.
        Assert.Equal("old", File.ReadAllText(At("a.exe")));

        File.WriteAllText(At("a.exe.new"), "new");
        Updater.Replace(At("a.exe"));
        Assert.Equal(("new", "old"), (File.ReadAllText(At("a.exe")), File.ReadAllText(At("a.exe.old"))));
    }
}
