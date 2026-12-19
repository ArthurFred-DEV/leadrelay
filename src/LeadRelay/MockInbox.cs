namespace LeadRelay;

public sealed record Receipt(Guid EventId, int Calls, DateTimeOffset? AcceptedAt);

// The mock deliberately fails the first N requests per event. Repeated acknowledgements
// increase the call count without repeating the accepted side effect.
public sealed class MockInbox(Database database, TimeProvider time)
{
    public bool Receive(LeadEvent message, int failures)
    {
        if (message.Id == Guid.Empty || message.Lead is null || string.IsNullOrWhiteSpace(message.Type))
            throw Fault.Invalid("Invalid event envelope");

        using var db = database.Open();
        using var save = db.Sql("""
            INSERT INTO mock_inbox (id, payload, calls, accepted)
            VALUES ($id, $payload, 1, CASE WHEN $failures=0 THEN $now END)
            ON CONFLICT (id) DO UPDATE SET
                calls=calls+1,
                accepted=COALESCE(accepted, CASE WHEN calls >= $failures THEN $now END)
            WHERE payload=$payload
            RETURNING accepted IS NOT NULL
            """, ("id", message.Id.ToString()), ("payload", Json.Encode(message)),
            ("failures", failures), ("now", time.GetUtcNow().ToUnixTimeMilliseconds()));
        return save.ExecuteScalar() switch
        {
            long result => result == 1,
            _ => throw Fault.Conflict("event_reused", "Changed content for an existing event")
        };
    }

    public IReadOnlyList<Receipt> List()
    {
        using var db = database.Open();
        using var query = db.Sql("SELECT id, calls, accepted FROM mock_inbox ORDER BY rowid DESC LIMIT 50");
        using var rows = query.ExecuteReader();
        var receipts = new List<Receipt>();
        while (rows.Read())
            receipts.Add(new(Guid.Parse(rows.GetString(0)), rows.GetInt32(1), rows.IsDBNull(2)
                ? null : DateTimeOffset.FromUnixTimeMilliseconds(rows.GetInt64(2))));
        return receipts;
    }
}
