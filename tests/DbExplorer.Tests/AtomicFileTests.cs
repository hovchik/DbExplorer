using System.Text.Json;
using DbExplorer.Application;

namespace DbExplorer.Tests;

public sealed class AtomicFileTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("dbx-atomic-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_temp, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public void Writes_replace_the_file_and_leave_no_temporary_files()
    {
        var file = Path.Combine(_temp, "settings.json");

        AtomicFile.WriteAllText(file, "first");
        AtomicFile.WriteAllText(file, "second");

        Assert.Equal("second", File.ReadAllText(file));
        Assert.Equal([file], Directory.GetFiles(_temp));
    }

    [Fact]
    public async Task A_file_another_program_holds_for_a_moment_is_still_replaced()
    {
        var path = Path.Combine(_temp, "a.json");
        await File.WriteAllTextAsync(path, "1");
        // Like a virus scanner or the search index: open without sharing deletion, so Windows refuses to replace the file.
        var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var release = Task.Run(async () =>
        {
            await Task.Delay(100);
            held.Dispose();
        });

        await AtomicFile.WriteJsonAsync(path, 2, JsonSerializerOptions.Default);

        await release;
        Assert.Equal("2", await File.ReadAllTextAsync(path));
        Assert.Single(Directory.GetFiles(_temp)); // no temporary file left
    }

    [SkippableFact]
    public void A_file_that_stays_locked_fails_and_keeps_its_content()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows refuses to replace an open file.");
        var path = Path.Combine(_temp, "a.txt");
        File.WriteAllText(path, "old");
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            Assert.ThrowsAny<Exception>(() => AtomicFile.WriteAllText(path, "new"));
        Assert.Equal("old", File.ReadAllText(path));
        Assert.Single(Directory.GetFiles(_temp));
    }
}
