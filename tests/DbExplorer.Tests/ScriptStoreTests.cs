using DbExplorer.Application;
using DbExplorer.Application.Query;

namespace DbExplorer.Tests;

public sealed class ScriptStoreTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("dbx-scripts-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_temp, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public async Task Runs_finishing_together_all_reach_the_history()
    {
        var store = new ScriptStore(new AppPaths(_temp));

        await Task.WhenAll(Enumerable.Range(0, 25).Select(i =>
            Task.Run(() => store.AppendHistoryAsync(new ScriptHistoryEntry { Sql = $"select {i}", Succeeded = true }))));

        var history = await store.LoadHistoryAsync();
        Assert.Equal(25, history.Count);
        Assert.Equal(25, history.Select(h => h.Sql).Distinct().Count());
    }

    [Fact]
    public async Task A_damaged_history_file_is_set_aside_and_reads_as_empty()
    {
        var store = new ScriptStore(new AppPaths(_temp));
        const string damaged = "[{\"Sql\": \"select 1\"}]]";
        await File.WriteAllTextAsync(Path.Combine(_temp, "script-history.json"), damaged);

        Assert.Empty(await store.LoadHistoryAsync());

        await store.AppendHistoryAsync(new ScriptHistoryEntry { Sql = "select 2" });
        Assert.Equal("select 2", Assert.Single(await store.LoadHistoryAsync()).Sql);
        Assert.Equal(damaged, await File.ReadAllTextAsync(Assert.Single(Directory.GetFiles(_temp, "script-history.json.corrupt-*"))));
    }

    [Fact]
    public void Damaged_snippets_are_set_aside_before_the_next_save()
    {
        var snippets = new SnippetLibrary(new AppPaths(_temp));
        File.WriteAllText(Path.Combine(_temp, "snippets.json"), "[{\"Name\": \"a\"");

        Assert.Empty(snippets.Items);
        snippets.Save("b", "SELECT 1");

        Assert.Equal("[{\"Name\": \"a\"", File.ReadAllText(Assert.Single(Directory.GetFiles(_temp, "*.corrupt-*"))));
    }

    [SkippableFact]
    public void Snippets_in_a_locked_file_are_not_overwritten()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Other systems do not lock open files");
        new SnippetLibrary(new AppPaths(_temp)).Save("a", "SELECT 1");
        var snippets = new SnippetLibrary(new AppPaths(_temp));

        using (File.Open(Path.Combine(_temp, "snippets.json"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Empty(snippets.Items);
            Assert.ThrowsAny<IOException>(() => snippets.Save("b", "SELECT 2"));
        }

        snippets.Save("b", "SELECT 2");
        Assert.Equal(["a", "b"], new SnippetLibrary(new AppPaths(_temp)).Items.Select(s => s.Name));
    }
}
