using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace LeadRelay.Tests;

public sealed class DeliveryTests : StoreFixture
{
    [Fact]
    public void VersionsAreSerializedPerLeadEvenAcrossDeadLetters()
    {
        var a = Leads.Create("A", Example).Lead;
        Leads.Advance("B", a.Id, new("lost", 1));
        var b = Leads.Create("C", Example with { Source = "site" }).Lead;
        var first = Queue.TryClaim()!;
        Assert.Equal(a, first.Event.Lead);
        Queue.Finish(first, "http_400", permanent: true);

        var other = Queue.TryClaim()!;
        Assert.Equal(b, other.Event.Lead);
        Queue.Finish(other);
        Assert.Null(Queue.TryClaim());
        Queue.Replay(first.Event.Id);
        Assert.Throws<Fault>(() => Queue.Replay(first.Event.Id));
        var retry = Queue.TryClaim()!;
        Assert.Equal(first.Event, retry.Event);
        Assert.Null(Queue.TryClaim());
        Queue.Finish(retry);
        Assert.Equal(2, Queue.TryClaim()!.Event.Lead.Version);
    }

    [Fact]
    public void BackoffStartsAtOneSecondDoublesThenStops()
    {
        Leads.Create("A", Example);
        for (var i = 1; i <= 4; i++)
        {
            var claim = Queue.TryClaim()!;
            Assert.Equal(i, claim.Attempt);
            Queue.Finish(claim, "timeout");
            Assert.Null(Queue.TryClaim());
            var result = Assert.Single(Queue.List());
            if (i < 4)
            {
                var delay = 1 << (i - 1);
                Assert.Equal(Time.GetUtcNow().AddSeconds(delay), result.NextAttemptAt);
                Time.Advance(delay);
            }
            else
            {
                Assert.Equal("dead", result.State);
                Assert.Null(result.NextAttemptAt);
            }
        }
    }

    [Fact]
    public void LeaseRecoveryFencesStaleWorkersAndMockDeduplicatesAcceptedEvents()
    {
        Leads.Create("A", Example);
        var inbox = new MockInbox(Db, Time);
        var claim = Queue.TryClaim()!;
        Assert.True(inbox.Receive(claim.Event, 0));
        var restarted = new Outbox(Db, Time);
        Assert.Null(restarted.TryClaim());
        Time.Advance(20);
        var retry = restarted.TryClaim()!;
        Assert.Equal(claim.Event.Id, retry.Event.Id);
        Assert.NotEqual(claim.Lease, retry.Lease);
        Assert.False(Queue.Finish(claim));
        Assert.True(inbox.Receive(retry.Event, 0));
        Assert.True(restarted.Finish(retry));
        var record = Assert.Single(inbox.List());
        Assert.Equal(2, record.Calls);
        Assert.Equal(Time.GetUtcNow().AddSeconds(-20), record.AcceptedAt);
        Assert.Throws<Fault>(() => inbox.Receive(retry.Event with { Type = "altered" }, 0));
    }

    [Fact]
    public void FourExpiredLeasesExhaustTheBudget()
    {
        Leads.Create("A", Example);
        for (var i = 1; i <= 4; i++)
        {
            Assert.Equal(i, Queue.TryClaim()!.Attempt);
            Time.Advance(20);
        }
        Assert.Null(Queue.TryClaim());
        Assert.Equal("lease_expired", Assert.Single(Queue.List(state: "dead")).LastError);
    }

    [Fact]
    public async Task OnlyOneWorkerCanClaimAnEvent()
    {
        Leads.Create("A", Example);
        var results = await Task.WhenAll(Enumerable.Range(0, 6)
            .Select(_ => Task.Run(() => Queue.TryClaim())));
        Assert.Single(results, result => result is not null);
    }

    [Theory]
    [InlineData(204, "sent")]
    [InlineData(307, "dead")]
    [InlineData(422, "dead")]
    [InlineData(408, "pending")]
    [InlineData(429, "pending")]
    [InlineData(503, "pending")]
    public async Task HttpClassificationAndIdempotencyHeader(int status, string expected)
    {
        Leads.Create("A", Example);
        using var client = new HttpClient(new Receiver(status));
        var worker = new Dispatch(Queue, new(5084, 0, new("http://127.0.0.1:5084/mock/events")), client);
        Assert.True(await worker.SendNextAsync(default));
        Assert.Equal(expected, Assert.Single(Queue.List()).State);
    }

    private sealed class Receiver(int status) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var message = await request.Content!.ReadFromJsonAsync<LeadEvent>(token);
            Assert.Equal(message!.Id.ToString(), request.Headers.GetValues("Idempotency-Key").Single());
            return new((HttpStatusCode)status);
        }
    }

    [Theory]
    [InlineData("http://example.org/webhooks")]
    [InlineData("http://127.0.0.1@example.org")]
    [InlineData("http://anything@127.0.0.1:5100")]
    [InlineData("file:///tmp/out")]
    public void OnlyConfiguredLoopbackHttpReceiverIsAllowed(string url)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Relay:Receiver"] = url }).Build();
        Assert.Throws<InvalidOperationException>(() => RelaySettings.Parse(config));
    }
}
