using System.Collections.Concurrent;
using FactoryInterlock.Domain;
using Npgsql;
using NpgsqlTypes;

namespace FactoryInterlock.Api;

/// <summary>PostgreSQL persistence: one JSON snapshot per junction + an append-only audit table.</summary>
public class PostgresStore
{
    readonly string _cs;

    public PostgresStore(string connectionString)
    {
        _cs = connectionString;
        EnsureDatabase();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = @"
            CREATE TABLE IF NOT EXISTS junction(id TEXT PRIMARY KEY, state_json TEXT NOT NULL, updated_at TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS audit(
                id BIGSERIAL PRIMARY KEY, junction_id TEXT NOT NULL, ts TEXT NOT NULL,
                type TEXT NOT NULL, direction TEXT, mode TEXT NOT NULL, detail TEXT);
            CREATE INDEX IF NOT EXISTS ix_audit_junction ON audit(junction_id, id);
            CREATE OR REPLACE FUNCTION audit_immutable() RETURNS trigger AS $$
            BEGIN RAISE EXCEPTION 'audit log is immutable'; END;
            $$ LANGUAGE plpgsql;
            DROP TRIGGER IF EXISTS audit_no_change ON audit;
            CREATE TRIGGER audit_no_change BEFORE UPDATE OR DELETE ON audit
                FOR EACH ROW EXECUTE FUNCTION audit_immutable();";
        cmd.ExecuteNonQuery();
    }

    /// <summary>Creates the database itself if it does not exist yet.</summary>
    void EnsureDatabase()
    {
        var b = new NpgsqlConnectionStringBuilder(_cs);
        var name = b.Database;
        b.Database = "postgres";
        using var c = new NpgsqlConnection(b.ConnectionString);
        c.Open();
        using var check = c.CreateCommand();
        check.CommandText = "SELECT 1 FROM pg_database WHERE datname = @n";
        check.Parameters.Add(P("n", name));
        if (check.ExecuteScalar() == null)
        {
            using var create = c.CreateCommand();
            create.CommandText = "CREATE DATABASE \"" + name.Replace("\"", "") + "\"";
            create.ExecuteNonQuery();
        }
    }

    NpgsqlConnection Open() { var c = new NpgsqlConnection(_cs); c.Open(); return c; }

    static NpgsqlParameter P(string name, string value) =>
        new(name, NpgsqlDbType.Text) { Value = (object)value ?? DBNull.Value };

    /// <summary>State snapshot and its audit rows are written in ONE transaction.</summary>
    public void Save(string id, string json, List<AuditEntry> audit)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();

        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = @"INSERT INTO junction(id, state_json, updated_at) VALUES(@id,@j,@t)
                                ON CONFLICT(id) DO UPDATE SET state_json=EXCLUDED.state_json, updated_at=EXCLUDED.updated_at";
            cmd.Parameters.Add(P("id", id));
            cmd.Parameters.Add(P("j", json));
            cmd.Parameters.Add(P("t", DateTime.UtcNow.ToString("o")));
            cmd.ExecuteNonQuery();
        }

        foreach (var a in audit)
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT INTO audit(junction_id, ts, type, direction, mode, detail) VALUES(@j,@t,@ty,@d,@m,@de)";
            cmd.Parameters.Add(P("j", a.JunctionId));
            cmd.Parameters.Add(P("t", a.Time.ToString("o")));
            cmd.Parameters.Add(P("ty", a.Type));
            cmd.Parameters.Add(P("d", a.Direction?.ToString().ToUpperInvariant()));
            cmd.Parameters.Add(P("m", a.Mode.ToString().ToUpperInvariant()));
            cmd.Parameters.Add(P("de", a.Detail));
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public List<string> LoadAll()
    {
        var list = new List<string>();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT state_json FROM junction";
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    public List<object> History(string junctionId, string type, string direction, string mode, int limit)
    {
        var sql = "SELECT id, ts, type, direction, mode, detail FROM audit WHERE junction_id=@j";
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.Parameters.Add(P("j", junctionId));
        if (!string.IsNullOrWhiteSpace(type)) { sql += " AND type=@ty"; cmd.Parameters.Add(P("ty", type.ToUpperInvariant())); }
        if (!string.IsNullOrWhiteSpace(direction)) { sql += " AND direction=@d"; cmd.Parameters.Add(P("d", direction.ToUpperInvariant())); }
        if (!string.IsNullOrWhiteSpace(mode)) { sql += " AND mode=@m"; cmd.Parameters.Add(P("m", mode.ToUpperInvariant())); }
        sql += " ORDER BY id DESC LIMIT @l";
        cmd.Parameters.AddWithValue("l", Math.Clamp(limit, 1, 500));
        cmd.CommandText = sql;

        var list = new List<object>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new
            {
                id = r.GetInt64(0), junction_id = junctionId, time = r.GetString(1), type = r.GetString(2),
                direction = r.IsDBNull(3) ? null : r.GetString(3), mode = r.GetString(4),
                detail = r.IsDBNull(5) ? null : r.GetString(5)
            });
        return list;
    }
}

/// <summary>
/// Owns all junctions. CONCURRENCY STRATEGY: one monitor lock per junction. Every operation
/// (HTTP event, command, ack, timer tick) takes that junction's lock, so the domain engine sees
/// a strictly serial stream of inputs. Different junctions never block each other.
/// </summary>
public class JunctionManager
{
    class Host { public Junction J; public string LastJson; }

    readonly ConcurrentDictionary<string, Host> _hosts = new();
    readonly PostgresStore _store;

    public JunctionManager(PostgresStore store) { _store = store; }

    public void Load()
    {
        foreach (var json in _store.LoadAll())
        {
            var j = new Junction(StateSerializer.Deserialize(json));
            var host = new Host { J = j, LastJson = json };
            _hosts[j.S.Id] = host;
            lock (host)
            {
                var now = DateTime.UtcNow;
                j.Recover(now);
                Settle(host, now);
            }
        }
        if (_hosts.IsEmpty) Create("A", "Junction A", true);
    }

    public bool Exists(string id) => id != null && _hosts.ContainsKey(id);

    public JunctionView Create(string id, string name, bool autoAck)
    {
        var now = DateTime.UtcNow;
        var host = new Host { J = Junction.Create(id, name, now, autoAck) };
        if (!_hosts.TryAdd(id, host)) return null;
        lock (host) { Settle(host, now); return host.J.View(now); }
    }

    public bool TryApply<T>(string id, Func<Junction, DateTime, T> action, out T result)
    {
        result = default;
        if (id == null || !_hosts.TryGetValue(id, out var host)) return false;
        lock (host)
        {
            var now = DateTime.UtcNow;
            result = action(host.J, now);
            Settle(host, now);
        }
        return true;
    }

    public List<JunctionView> ViewAll()
    {
        var now = DateTime.UtcNow;
        return _hosts.Values.OrderBy(h => h.J.S.Id).Select(h => { lock (h) return h.J.View(now); }).ToList();
    }

    public void TickAll()
    {
        foreach (var id in _hosts.Keys) TryApply(id, (j, now) => { j.Tick(now); return 0; }, out _);
    }

    /// <summary>Simulated PLC (auto-ack) + persistence. Called with the junction lock held.</summary>
    void Settle(Host h, DateTime now)
    {
        for (var guard = 0; guard < 10; guard++)
        {
            var p = h.J.S.Pending;
            if (p == null || !h.J.S.Config.AutoAck) break;
            h.J.Ack(AckResult.Ack, p.Id, now);
        }
        h.J.DrainCommands();   // Pending in the state is the source of truth

        var json = StateSerializer.Serialize(h.J.S);
        var audit = h.J.DrainAudit();
        if (audit.Count > 0 || json != h.LastJson)
        {
            _store.Save(h.J.S.Id, json, audit);
            h.LastJson = json;
        }
    }
}

/// <summary>Non-blocking timer: advances all junction state machines every 250 ms.</summary>
public class TickService : BackgroundService
{
    readonly JunctionManager _m;
    public TickService(JunctionManager m) { _m = m; }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        while (await timer.WaitForNextTickAsync(ct))
        {
            try { _m.TickAll(); }
            catch (Exception ex) { Console.Error.WriteLine(ex); }
        }
    }
}
