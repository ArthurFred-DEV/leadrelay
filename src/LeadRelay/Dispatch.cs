using System.Net;
using System.Net.Http.Json;

namespace LeadRelay;

public sealed record RelaySettings(int Port, int MockFailures, Uri Receiver)
{
    public static RelaySettings Parse(IConfiguration config)
    {
        var port = config.GetValue("Relay:Port", 5084);
        if (port is < 1 or > 65535)
            throw new InvalidOperationException("Relay:Port must be between 1 and 65535");
        var failures = config.GetValue("Relay:MockFailures", 0);
        if (failures is < 0 or > 100)
            throw new InvalidOperationException("Relay:MockFailures must be between 0 and 100");
        var target = config["Relay:Receiver"] ?? $"http://127.0.0.1:{port}/mock/events";
        if (!Uri.TryCreate(target, UriKind.Absolute, out var uri) || uri.Scheme != "http"
            || uri.Host != "127.0.0.1" || uri.UserInfo.Length > 0 || uri.Fragment.Length > 0)
            throw new InvalidOperationException("Relay:Receiver must be an HTTP URL on 127.0.0.1");
        return new(port, failures, uri);
    }
}

public sealed class Dispatch(Outbox outbox, RelaySettings settings, HttpClient client)
{
    public async Task<bool> SendNextAsync(CancellationToken stop)
    {
        var claim = outbox.TryClaim();
        if (claim is null) return false;

        // The HTTP call never holds a SQLite transaction.
        using var request = new HttpRequestMessage(HttpMethod.Post, settings.Receiver)
        {
            Content = JsonContent.Create(claim.Event)
        };
        request.Headers.Add("Idempotency-Key", claim.Event.Id.ToString());
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stop);
            if (response.IsSuccessStatusCode)
                outbox.Finish(claim);
            else
            {
                var retryable = (int)response.StatusCode >= 500
                    || response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests;
                outbox.Finish(claim, $"http_{(int)response.StatusCode}", permanent: !retryable);
            }
        }
        catch (HttpRequestException)
        {
            outbox.Finish(claim, "network");
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested)
        {
            outbox.Finish(claim, "timeout");
        }
        return true;
    }
}

public sealed class DeliveryWorker(Dispatch dispatch, IHostApplicationLifetime lifetime, ILogger<DeliveryWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // A restarted service may have pending events before its local receiver is listening.
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = lifetime.ApplicationStarted.Register(() => ready.TrySetResult());
        await ready.Task.WaitAsync(stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await dispatch.SendNextAsync(stoppingToken)) continue;
            }
            catch (Microsoft.Data.Sqlite.SqliteException ex)
            {
                logger.LogWarning("SQLite error {Code} while polling the outbox", ex.SqliteErrorCode);
                await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
            }
            await Task.Delay(250, stoppingToken);
        }
    }
}
