namespace PrismOne.Db.Core.Tests;

public sealed class TabSessionTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aurum-tabsession-" + Guid.NewGuid().ToString("N"));
    private string SessionPath => Path.Combine(_dir, "session.json");

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void SaveThenLoad_RoundTripsTabsActiveIndexAndRecentFiles()
    {
        // Arrange
        var session = new TabSession
        {
            Tabs =
            [
                new SessionTab("Query 1", "select 1"),
                new SessionTab("report.sql", "select 2", @"C:\scripts\report.sql", IsModified: true),
                new SessionTab("Private 3", "select 3", IsPrivate: true, IsPinned: true),
            ],
            ActiveIndex = 1,
            RecentFiles = [@"C:\scripts\report.sql"],
        };

        // Act
        session.Save(SessionPath);
        var loaded = TabSession.Load(SessionPath);

        // Assert
        Assert.Equal(session.Tabs, loaded.Tabs);
        Assert.Equal(1, loaded.ActiveIndex);
        Assert.Equal(session.RecentFiles, loaded.RecentFiles);
        Assert.False(File.Exists(SessionPath + ".tmp"));
    }

    [Fact]
    public void Load_ReturnsEmptySession_WhenFileMissing()
    {
        var loaded = TabSession.Load(SessionPath);

        Assert.Empty(loaded.Tabs);
        Assert.Empty(loaded.RecentFiles);
    }

    [Fact]
    public void Load_ReturnsEmptySession_WhenFileIsCorrupt()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(SessionPath, "{ not json");

        var loaded = TabSession.Load(SessionPath);

        Assert.Empty(loaded.Tabs);
    }

    [Fact]
    public void PushRecent_MovesExistingPathToFront_IgnoringCase()
    {
        IReadOnlyList<string> recent = [@"C:\a.sql", @"C:\b.sql", @"C:\c.sql"];

        var result = TabSession.PushRecent(recent, @"c:\B.SQL");

        Assert.Equal([@"c:\B.SQL", @"C:\a.sql", @"C:\c.sql"], result);
        Assert.Equal(3, recent.Count);   // 원본은 그대로
    }

    [Fact]
    public void PushRecent_KeepsAtMostMaxRecentFiles()
    {
        IReadOnlyList<string> recent = [.. Enumerable.Range(0, TabSession.MaxRecentFiles).Select(i => $"/s/{i}.sql")];

        var result = TabSession.PushRecent(recent, "/s/new.sql");

        Assert.Equal(TabSession.MaxRecentFiles, result.Count);
        Assert.Equal("/s/new.sql", result[0]);
        Assert.DoesNotContain($"/s/{TabSession.MaxRecentFiles - 1}.sql", result);
    }

    [Fact]
    public void RemoveRecent_DropsPath_IgnoringCase()
    {
        var result = TabSession.RemoveRecent([@"C:\a.sql", @"C:\b.sql"], @"c:\A.sql");

        Assert.Equal([@"C:\b.sql"], result);
    }
}
