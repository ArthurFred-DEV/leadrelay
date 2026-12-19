using Microsoft.Data.Sqlite;

namespace LeadRelay;

public sealed class LeadStore(Database database, TimeProvider time)
{
    public Lead Find(Guid id)
    {
        using var db = database.Open();
        using var query = db.Sql("SELECT snapshot FROM leads WHERE id=$id", ("id", id.ToString()));
        return Read(query);
    }

    private static Lead Read(SqliteCommand query) => query.ExecuteScalar() is string snapshot
        ? Json.Decode<Lead>(snapshot) : throw Fault.Missing("Lead");

    public IReadOnlyList<Lead> List(int offset)
    {
        if (offset < 0) throw Fault.Invalid("offset must be nonnegative");
        using var db = database.Open();
        using var query = db.Sql("SELECT snapshot FROM leads ORDER BY rowid DESC LIMIT 50 OFFSET $offset",
            ("offset", offset));
        using var rows = query.ExecuteReader();
        var result = new List<Lead>();
        while (rows.Read()) result.Add(Json.Decode<Lead>(rows.GetString(0)));
        return result;
    }

    public WriteResult Create(string key, NewLead input)
    {
        var data = input.Normalize();
        return Write(key, Json.Encode(new { create = data }), "lead.created", (tx, now) =>
        {
            var lead = new Lead(Guid.NewGuid(), data.Name!, data.Email!, data.Source!, "new", 1, now, now);
            using var insert = tx.Sql("""
                INSERT INTO leads (id, email, source, snapshot) VALUES ($id, $email, $source, $data)
                ON CONFLICT (email, source) DO NOTHING
                """, ("id", lead.Id.ToString()), ("email", lead.Email), ("source", lead.Source),
                ("data", Json.Encode(lead)));
            if (insert.ExecuteNonQuery() == 0)
                throw Fault.Conflict("duplicate_lead", "This source already has a lead with that email");
            return lead;
        });
    }

    public WriteResult Advance(string key, Guid id, ChangeStage input)
    {
        var data = input.Normalize();
        return Write(key, Json.Encode(new { id, advance = data }), "lead.stage_changed", (tx, now) =>
        {
            using var read = tx.Sql("SELECT snapshot FROM leads WHERE id=$id", ("id", id.ToString()));
            var next = Read(read).Advance(data, now);
            using var update = tx.Sql("UPDATE leads SET snapshot=$snapshot WHERE id=$id",
                ("snapshot", Json.Encode(next)), ("id", id.ToString()));
            update.ExecuteNonQuery();
            return next;
        });
    }

    private WriteResult Write(string key, string request, string type,
        Func<SqliteTransaction, DateTimeOffset, Lead> apply)
    {
        Token.CheckKey(key);
        using var db = database.Open();
        // BEGIN IMMEDIATE queues writers before checking the key or the expected version.
        using var tx = db.BeginTransaction(deferred: false);
        using var prior = tx.Sql("SELECT request, response FROM commands WHERE key=$key", ("key", key));
        using (var rows = prior.ExecuteReader())
        {
            if (rows.Read())
            {
                if (rows.GetString(0) != request)
                    throw Fault.Conflict("key_reused", "This key already identifies another command");
                return new(Json.Decode<Lead>(rows.GetString(1)), true);
            }
        }

        var now = time.GetUtcNow();
        var lead = apply(tx, now);
        var message = new LeadEvent(Guid.NewGuid(), type, now, lead);
        using var persist = tx.Sql("""
            INSERT INTO commands (key, request, response) VALUES ($key, $request, $response);
            INSERT INTO outbox (id, lead_id, version, payload, state, due)
            VALUES ($id, $lead, $version, $payload, 'pending', $now);
            """, ("key", key), ("request", request), ("response", Json.Encode(lead)),
            ("id", message.Id.ToString()), ("lead", lead.Id.ToString()), ("version", lead.Version),
            ("payload", Json.Encode(message)), ("now", now.ToUnixTimeMilliseconds()));
        persist.ExecuteNonQuery();
        tx.Commit();
        return new(lead, false);
    }
}
