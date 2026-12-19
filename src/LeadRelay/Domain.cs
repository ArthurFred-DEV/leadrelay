using System.Net.Mail;
using System.Text.Json;

namespace LeadRelay;

public sealed record NewLead(string? Name, string? Email, string? Source)
{
    public NewLead Normalize()
    {
        var name = Name?.Trim();
        var email = Email?.Trim().ToLowerInvariant();
        var source = Source?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(name) || name.Length > 120 || name.Any(char.IsControl))
            throw Fault.Invalid("name must contain 1–120 printable characters");
        if (string.IsNullOrEmpty(email) || email.Length > 254 || email.Any(char.IsWhiteSpace)
            || !MailAddress.TryCreate(email, out var parsed) || parsed.Address != email)
            throw Fault.Invalid("email must be a single address");
        if (source is not { Length: >= 1 and <= 40 } || !source.All(Token.IsSafe))
            throw Fault.Invalid("source must contain 1–40 letters, digits, dots, dashes or underscores");
        return new(name, email, source);
    }
}

public static class Token
{
    public static bool IsSafe(char c) => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.';
    public static void CheckKey(string key)
    {
        if (key.Length is < 1 or > 100 || !key.All(IsSafe))
            throw Fault.Invalid("Idempotency-Key must contain 1–100 letters, digits, dots, dashes or underscores");
    }
}

public sealed record ChangeStage(string? Stage, int ExpectedVersion)
{
    public ChangeStage Normalize()
    {
        if (ExpectedVersion < 1) throw Fault.Invalid("expectedVersion must be positive");
        var stage = Stage?.Trim().ToLowerInvariant();
        if (stage is not ("qualified" or "proposal" or "won" or "lost"))
            throw Fault.Invalid("stage must be qualified, proposal, won or lost");
        return this with { Stage = stage };
    }
}

public sealed record Lead(Guid Id, string Name, string Email, string Source, string Stage,
    int Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public Lead Advance(ChangeStage change, DateTimeOffset now)
    {
        if (change.ExpectedVersion != Version)
            throw Fault.Conflict("stale_version", $"Expected {change.ExpectedVersion}, current version is {Version}");

        var allowed = (Stage, change.Stage) switch
        {
            ("new", "qualified" or "lost") => true,
            ("qualified", "proposal" or "lost") => true,
            ("proposal", "won" or "lost") => true,
            _ => false
        };
        if (!allowed) throw Fault.Conflict("invalid_transition", $"Cannot move from {Stage} to {change.Stage}");
        return this with { Stage = change.Stage!, Version = Version + 1, UpdatedAt = now };
    }
}

public sealed record LeadEvent(Guid Id, string Type, DateTimeOffset OccurredAt, Lead Lead);
public sealed record WriteResult(Lead Lead, bool Replayed);

public sealed class Fault(int status, string code, string message) : Exception(message)
{
    public int Status => status;
    public string Code => code;
    public static Fault Invalid(string message) => new(400, "invalid_input", message);
    public static Fault Conflict(string code, string message) => new(409, code, message);
    public static Fault Missing(string resource) => new(404, "not_found", $"{resource} was not found");
}

internal static class Json
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    public static string Encode<T>(T obj) => JsonSerializer.Serialize(obj, Options);
    public static T Decode<T>(string data) => JsonSerializer.Deserialize<T>(data, Options)
        ?? throw new InvalidDataException("Null snapshot in storage");
}
