namespace LeadRelay;

public sealed record Delivery(LeadEvent Event, string State, int Attempts, DateTimeOffset? NextAttemptAt,
    DateTimeOffset? LeaseExpiresAt, DateTimeOffset? DeliveredAt, string? LastError);
public sealed record Claim(LeadEvent Event, string Lease, int Attempt);

public sealed class Outbox(Database database, TimeProvider time)
{
    public const int MaxAttempts = 4;
    public static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(20);

    public IReadOnlyList<Delivery> List(Guid? leadId = null, string? state = null, int offset = 0)
    {
        if (state is not (null or "pending" or "sending" or "dead" or "sent"))
            throw Fault.Invalid("Unknown event state");
        if (offset < 0) throw Fault.Invalid("offset must be nonnegative");

        using var db = database.Open();
        using var query = db.Sql("""
            SELECT payload, state, attempts, due, delivered, last_error FROM outbox
            WHERE ($lead IS NULL OR lead_id=$lead) AND ($state IS NULL OR state=$state)
            ORDER BY rowid DESC LIMIT 50 OFFSET $offset
            """, ("lead", leadId?.ToString()), ("state", state), ("offset", offset));
        using var rows = query.ExecuteReader();
        var result = new List<Delivery>();
        while (rows.Read())
        {
            var status = rows.GetString(1);
            var due = DateTimeOffset.FromUnixTimeMilliseconds(rows.GetInt64(3));
            result.Add(new(Json.Decode<LeadEvent>(rows.GetString(0)), status, rows.GetInt32(2),
                status == "pending" ? due : null, status == "sending" ? due : null,
                rows.IsDBNull(4) ? null : DateTimeOffset.FromUnixTimeMilliseconds(rows.GetInt64(4)),
                rows.IsDBNull(5) ? null : rows.GetString(5)));
        }
        return result;
    }

    public Claim? TryClaim()
    {
        using var db = database.Open();
        using var tx = db.BeginTransaction(deferred: false);
        var now = time.GetUtcNow();
        using var recover = tx.Sql("""
            UPDATE outbox SET state=CASE WHEN attempts >= $max THEN 'dead' ELSE 'pending' END,
                last_error='lease_expired', lease=NULL
            WHERE state='sending' AND due <= $now
            """, ("max", MaxAttempts), ("now", now.ToUnixTimeMilliseconds()));
        recover.ExecuteNonQuery();

        // A dead predecessor fences its own stream, but other leads continue.
        var token = Guid.NewGuid().ToString();
        using var claim = tx.Sql("""
            UPDATE outbox SET state='sending', lease=$lease, due=$until, attempts=attempts+1
            WHERE id=(
                SELECT e.id FROM outbox e
                WHERE e.state='pending' AND e.due <= $now AND NOT EXISTS (
                    SELECT 1 FROM outbox prev WHERE prev.lead_id=e.lead_id
                        AND prev.version < e.version AND prev.state <> 'sent'
                )
                ORDER BY e.due, e.rowid LIMIT 1
            )
            RETURNING payload, attempts
            """, ("lease", token), ("until", now.Add(LeaseDuration).ToUnixTimeMilliseconds()),
            ("now", now.ToUnixTimeMilliseconds()));
        Claim? result = null;
        using (var row = claim.ExecuteReader())
        {
            if (row.Read()) result = new(Json.Decode<LeadEvent>(row.GetString(0)), token, row.GetInt32(1));
        }
        tx.Commit();
        return result;
    }

    public bool Finish(Claim claim, string? error = null, bool permanent = false)
    {
        using var db = database.Open();
        var now = time.GetUtcNow();
        var state = error is null ? "sent" : permanent || claim.Attempt >= MaxAttempts ? "dead" : "pending";
        var due = now.AddSeconds(1 << (claim.Attempt - 1));
        // An expired worker cannot acknowledge or reschedule another worker's delivery.
        using var complete = db.Sql("""
            UPDATE outbox SET state=$state, lease=NULL, due=$due, delivered=$delivered,
                last_error=COALESCE($error,last_error)
            WHERE id=$id AND state='sending' AND lease=$lease AND due > $now
            """, ("state", state), ("due", due.ToUnixTimeMilliseconds()),
            ("delivered", error is null ? now.ToUnixTimeMilliseconds() : null), ("error", error),
            ("id", claim.Event.Id.ToString()), ("lease", claim.Lease), ("now", now.ToUnixTimeMilliseconds()));
        return complete.ExecuteNonQuery() == 1;
    }

    public void Replay(Guid id)
    {
        using var db = database.Open();
        using var replay = db.Sql("""
            UPDATE outbox SET state='pending', attempts=0, due=$now, last_error=NULL
            WHERE id=$id AND state='dead'
            """, ("id", id.ToString()), ("now", time.GetUtcNow().ToUnixTimeMilliseconds()));
        if (replay.ExecuteNonQuery() != 1)
            throw Fault.Conflict("not_dead", "Replay requires an existing dead event");
    }
}
