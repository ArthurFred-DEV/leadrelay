using System.Net;
using LeadRelay;
using Microsoft.Data.Sqlite;

var builder = WebApplication.CreateBuilder(args);
var settings = RelaySettings.Parse(builder.Configuration);
builder.WebHost.ConfigureKestrel(options =>
{
    options.Listen(IPAddress.Loopback, settings.Port);
    options.Limits.MaxRequestBodySize = 16_384;
});
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.Services.AddSingleton(settings);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(new Database(builder.Configuration["Relay:Database"] ?? "data/leadrelay.db"));
builder.Services.AddSingleton<LeadStore>();
builder.Services.AddSingleton<Outbox>();
builder.Services.AddSingleton<MockInbox>();
builder.Services.AddSingleton(_ => new HttpClient(new SocketsHttpHandler
{
    AllowAutoRedirect = false,
    UseProxy = false,
    UseCookies = false
})
{ Timeout = TimeSpan.FromSeconds(5) });
builder.Services.AddSingleton<Dispatch>();
builder.Services.AddHostedService<DeliveryWorker>();
builder.Services.AddProblemDetails();

var app = builder.Build();
app.Services.GetRequiredService<Database>().Initialize();
app.UseExceptionHandler();
app.UseStatusCodePages();
app.Use(async (context, next) =>
{
    try
    {
        await next();
    }
    catch (Fault fault)
    {
        await Results.Problem(statusCode: fault.Status, title: fault.Code, detail: fault.Message)
            .ExecuteAsync(context);
    }
    catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6)
    {
        context.Response.Headers.RetryAfter = "1";
        await Results.Problem(statusCode: 503, title: "database_busy").ExecuteAsync(context);
    }
});

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
app.MapGet("/leads", (LeadStore store, int offset = 0) => store.List(offset));
app.MapGet("/leads/{id:guid}", (Guid id, LeadStore store) => store.Find(id));
app.MapPost("/leads", (NewLead input, LeadStore store, HttpContext http) =>
{
    var result = store.Create(http.Request.Headers["Idempotency-Key"].ToString(), input);
    if (result.Replayed) http.Response.Headers["Idempotency-Replayed"] = "true";
    return Results.Created($"/leads/{result.Lead.Id}", result.Lead);
});
app.MapPost("/leads/{id:guid}/stage", (Guid id, ChangeStage input, LeadStore store, HttpContext http) =>
{
    var result = store.Advance(http.Request.Headers["Idempotency-Key"].ToString(), id, input);
    if (result.Replayed) http.Response.Headers["Idempotency-Replayed"] = "true";
    return Results.Ok(result.Lead);
});

app.MapGet("/events", (Outbox queue, Guid? leadId, string? state, int offset = 0) =>
    queue.List(leadId, state, offset));
app.MapPost("/events/{id:guid}/replay", (Guid id, Outbox queue) =>
{
    queue.Replay(id);
    return Results.Accepted();
});

app.MapGet("/mock/receipts", (MockInbox inbox) => inbox.List());
app.MapPost("/mock/events", (LeadEvent message, MockInbox inbox, HttpRequest request) =>
{
    if (request.Headers["Idempotency-Key"].ToString() != message.Id.ToString())
        throw Fault.Invalid("Idempotency-Key must match the event ID");
    return inbox.Receive(message, settings.MockFailures) ? Results.NoContent() : Results.StatusCode(503);
});
app.Run();
