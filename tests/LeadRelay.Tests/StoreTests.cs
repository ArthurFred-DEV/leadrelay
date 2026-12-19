using Microsoft.Data.Sqlite;
using Xunit;

namespace LeadRelay.Tests;

public sealed class Clock : TimeProvider
{
    private DateTimeOffset _now = DateTimeOffset.Parse("2026-03-04T05:06:07Z");
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(int seconds) => _now = _now.AddSeconds(seconds);
}

public abstract class StoreFixture : IDisposable
{
    protected static readonly NewLead Example = new("Ana Vale", "ana@example.org", "fair");
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("leadrelay-");
    protected readonly Clock Time = new();
    protected readonly Database Db;
    protected readonly LeadStore Leads;
    protected readonly Outbox Queue;

    protected StoreFixture()
    {
        Db = new Database(Path.Combine(_dir.FullName, "test.db"));
        Db.Initialize();
        Leads = new LeadStore(Db, Time);
        Queue = new Outbox(Db, Time);
    }

    public void Dispose() => _dir.Delete(recursive: true);
}

public sealed class StoreTests : StoreFixture
{
    [Fact]
    public void ReplayReturnsOriginalSnapshotEvenAfterAnotherCommand()
    {
        var first = Leads.Create("A", Example).Lead;
        var changed = Leads.Advance("B", first.Id, new("qualified", 1)).Lead;
        var replay = new LeadStore(Db, Time).Create("A", new(" Ana Vale ", "ANA@example.org", "FAIR"));
        Assert.True(replay.Replayed);
        Assert.Equal(first, replay.Lead);
        Assert.Equal(changed, Leads.Find(first.Id));
        Assert.True(Leads.Advance("B", first.Id, new("qualified", 1)).Replayed);
        Assert.Equal(2, Queue.List().Count);
    }

    [Fact]
    public void KeyCannotBeReusedAcrossPayloadsOrRoutes()
    {
        var id = Leads.Create("A", Example).Lead.Id;
        Assert.Equal("key_reused", Assert.Throws<Fault>(() =>
            Leads.Create("A", Example with { Name = "Lia" })).Code);
        Assert.Equal("key_reused", Assert.Throws<Fault>(() =>
            Leads.Advance("A", id, new("lost", 1))).Code);
        Assert.Equal("duplicate_lead", Assert.Throws<Fault>(() => Leads.Create("B", Example)).Code);
        Assert.Single(Queue.List());
    }

    [Theory]
    [InlineData("", "Ana", "ana@example.org", "fair")]
    [InlineData("invalid key", "Ana", "ana@example.org", "fair")]
    [InlineData("new", null, "ana@example.org", "fair")]
    [InlineData("new", "Ana", "invalid", "fair")]
    [InlineData("new", "Ana", "ana@example.org", "a/b")]
    public void InvalidCommandDoesNotReserveAKey(string key, string? name, string email, string source)
    {
        Assert.Equal(400, Assert.Throws<Fault>(() => Leads.Create(key, new(name, email, source))).Status);
        Assert.Empty(Leads.List(0));
        Assert.Empty(Queue.List());
        Assert.False(Leads.Create("new", Example).Replayed);
    }

    [Fact]
    public void LifecycleRejectsInvalidAndStaleCommands()
    {
        var id = Leads.Create("A", Example).Lead.Id;
        Assert.Equal("invalid_transition", Assert.Throws<Fault>(() =>
            Leads.Advance("B", id, new("won", 1))).Code);
        Leads.Advance("B", id, new("qualified", 1));
        Assert.Equal("stale_version", Assert.Throws<Fault>(() =>
            Leads.Advance("C", id, new("lost", 1))).Code);
        Leads.Advance("C", id, new("proposal", 2));
        var won = Leads.Advance("D", id, new("won", 3)).Lead;
        Assert.Equal(4, won.Version);
        Assert.Equal("invalid_transition", Assert.Throws<Fault>(() =>
            Leads.Advance("E", id, new("lost", 4))).Code);
        Assert.Equal(4, Queue.List(id).Count);
    }

    [Fact]
    public void AFailedOutboxInsertRollsBackTheWholeCommand()
    {
        using var db = Db.Open();
        using var setup = db.CreateCommand();
        setup.CommandText = """
            CREATE TRIGGER fail BEFORE INSERT ON outbox
            BEGIN SELECT RAISE(ABORT, 'simulated storage failure'); END
            """;
        setup.ExecuteNonQuery();
        Assert.Throws<SqliteException>(() => Leads.Create("A", Example));
        Assert.Empty(Leads.List(0));
        Assert.Empty(Queue.List());
        setup.CommandText = "DROP TRIGGER fail";
        setup.ExecuteNonQuery();
        Assert.False(Leads.Create("A", Example).Replayed);
    }

    [Fact]
    public async Task ConcurrentDuplicateRequestsProduceExactlyOneEvent()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => Leads.Create("same", Example))));
        Assert.Single(results, result => !result.Replayed);
        Assert.Single(results.Select(result => result.Lead.Id).Distinct());
        Assert.Single(Queue.List());
    }

    [Fact]
    public async Task OnlyOneConcurrentWriterCanAdvanceTheSameVersion()
    {
        var id = Leads.Create("A", Example).Lead.Id;
        var results = await Task.WhenAll(new[] { "qualified", "lost" }.Select(stage => Task.Run(() =>
        {
            try
            {
                Leads.Advance(stage, id, new(stage, 1));
                return "ok";
            }
            catch (Fault error)
            {
                return error.Code;
            }
        })));
        Assert.Contains("ok", results);
        Assert.Contains("stale_version", results);
        Assert.Equal(2, Queue.List(id).Count);
    }
}
