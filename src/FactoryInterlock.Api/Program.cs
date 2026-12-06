using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using FactoryInterlock.Api;
using FactoryInterlock.Domain;

var builder = WebApplication.CreateBuilder(args);

// JSON contract: snake_case properties, SCREAMING_SNAKE enums, numbers not accepted for enums.
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
    o.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseUpper, false));
});

var pg = builder.Configuration.GetConnectionString("Postgres")
         ?? "Host=localhost;Port=5432;Database=factory_interlock;Username=postgres;Password=postgres";
builder.Services.AddSingleton(new PostgresStore(pg));
builder.Services.AddSingleton<JunctionManager>();
builder.Services.AddHostedService<TickService>();

var app = builder.Build();
app.UseDefaultFiles();
app.UseStaticFiles();
app.Services.GetRequiredService<JunctionManager>().Load();

IResult NotFound(string id) => Results.NotFound(new { error = $"junction '{id}' not found" });

// ── Junctions ─────────────────────────────────────────────
app.MapGet("/api/junctions", (JunctionManager m) => Results.Ok(m.ViewAll()));

app.MapGet("/api/junctions/{id}", (string id, JunctionManager m) =>
    m.TryApply(id, (j, now) => j.View(now), out var v) ? Results.Ok(v) : NotFound(id));

app.MapPost("/api/junctions", (CreateJunction r, JunctionManager m) =>
{
    if (r?.Id == null || !Regex.IsMatch(r.Id, "^[A-Za-z0-9_-]{1,32}$"))
        return Results.BadRequest(new { error = "id is required: 1-32 chars, letters/digits/_/-" });
    var v = m.Create(r.Id, string.IsNullOrWhiteSpace(r.Name) ? $"Junction {r.Id}" : r.Name.Trim(), r.AutoAck ?? true);
    return v == null
        ? Results.Conflict(new { error = $"junction '{r.Id}' already exists" })
        : Results.Created($"/api/junctions/{r.Id}", v);
});

app.MapGet("/api/junctions/{id}/history", (string id, string type, string direction, string mode, int? limit,
        JunctionManager m, PostgresStore store) =>
    m.Exists(id) ? Results.Ok(store.History(id, type, direction, mode, limit ?? 100)) : NotFound(id));

// ── Operator commands (intents only, never raw signal states) ──
app.MapPost("/api/junctions/{id}/commands", (string id, OperatorCommand c, JunctionManager m) =>
{
    if (!m.TryApply(id, (j, now) => j.Command(c, now), out var o)) return NotFound(id);
    return o.Accepted ? Results.Ok(o) : o.Invalid ? Results.BadRequest(o) : Results.Conflict(o);
});

// ── Telemetry ─────────────────────────────────────────────
app.MapPost("/api/telemetry/events", (TelemetryEvent e, JunctionManager m) =>
{
    if (e == null || string.IsNullOrWhiteSpace(e.JunctionId)) return Results.BadRequest(new { error = "junction_id is required" });
    if (!m.TryApply(e.JunctionId, (j, now) => j.Ingest(e, now), out var r)) return NotFound(e.JunctionId);
    return r.Result == TelemetryResult.Rejected ? Results.BadRequest(r) : Results.Ok(r);   // duplicates/stale are 200: idempotent
});

// ── Simulated controller ──────────────────────────────────
app.MapPost("/api/controller/ack", (AckRequest r, JunctionManager m) =>
{
    if (r?.JunctionId == null || r.Result == null) return Results.BadRequest(new { error = "junction_id and result (ACK|NACK|OFFLINE) are required" });
    if (!m.Exists(r.JunctionId)) return NotFound(r.JunctionId);

    if (r.DelayMs is > 0)
    {
        // Delayed ACK: scheduled, never blocks the request. If it lands after the deadline, the engine degrades.
        var delay = Math.Min(r.DelayMs.Value, 30_000);
        _ = Task.Run(async () =>
        {
            await Task.Delay(delay);
            m.TryApply(r.JunctionId, (j, now) => j.Ack(r.Result.Value, r.CommandId, now), out _);
        });
        return Results.Accepted(value: new { scheduled_in_ms = delay });
    }
    m.TryApply(r.JunctionId, (j, now) => j.Ack(r.Result.Value, r.CommandId, now), out var outcome);
    return Results.Ok(new { outcome });
});

app.MapPost("/api/junctions/{id}/simulation", (string id, SimRequest r, JunctionManager m) =>
{
    if (r?.AutoAck == null) return Results.BadRequest(new { error = "auto_ack is required" });
    return m.TryApply(id, (j, now) => { j.S.Config.AutoAck = r.AutoAck.Value; return j.View(now); }, out var v)
        ? Results.Ok(v) : NotFound(id);
});

app.Run();

record CreateJunction(string Id, string Name, bool? AutoAck);
record AckRequest(string JunctionId, string CommandId, AckResult? Result, int? DelayMs);
record SimRequest(bool? AutoAck);
