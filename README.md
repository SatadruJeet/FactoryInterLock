# Factory Floor Traffic and Bay Interlock System

An event driven backend (ASP.NET Core on .NET 10, minimal API, PostgreSQL) with a domain engine that knows nothing about HTTP or databases, plus a small Vue 3 operator console.

## Running it

1. Install the .NET 10 SDK and open `FactoryInterlock.sln` in Visual Studio 2022.
2. Set `FactoryInterlock.Api` as the startup project and press F5. The console opens at `http://localhost:5080`.
3. Run tests with Test > Run All Tests, or `dotnet test`. Sample API calls are in `src/FactoryInterlock.Api/FactoryInterlock.Api.http`.

You need a local PostgreSQL server. Put your password in `src/FactoryInterlock.Api/appsettings.json`; the app creates the database and tables on its own. The console loads Vue from a CDN, so the browser needs internet.

```
src/FactoryInterlock.Domain   Junction engine: state machine, scheduler, invariants
src/FactoryInterlock.Api      REST, PostgreSQL, per junction locking, timer, simulated PLC, UI
tests/FactoryInterlock.Tests  xunit tests against the domain engine
```

## 1. Architecture and concurrency

The code is split into four parts:

* **Transport** (`Program.cs`): REST endpoints and status codes, no business rules.
* **Domain engine** (`Domain/Junction.cs`): state machine, scheduling, safety checks and audit entries. Time is passed in, so tests are deterministic and never sleep.
* **Persistence** (`PostgresStore`): one JSON snapshot per junction plus an append only `audit` table, saved in a single transaction.
* **Controller adapter** (`JunctionManager.Settle`): a simulated PLC. With `auto_ack` on it acknowledges every command, otherwise the operator answers through `/api/controller/ack`.

Nothing is tied to Junction A. Junctions are created with `POST /api/junctions` and the UI shows whatever exists.

Every input for a junction (telemetry, command, ACK, timer tick) runs inside a lock on that junction, so the engine always sees one event at a time. Different junctions never block each other. Handlers never sleep: a 250 ms `TickService` advances timers, and a delayed ACK is a scheduled task outside the request. Events that arrive out of order are a different problem, handled by deduplication and per vehicle sequence numbers (section 2).

I picked a lock over an actor or queue because it gives the same guarantee with much less code. The downside is that a slow database write holds the junction's lock, which is fine at this scale.

## 2. Scheduling and state machine

`Junction.Issue` is the only place that changes the desired state. The sequence is GREEN, YELLOW (5s), ALL_RED (2s), GREEN. Anything else throws `InvariantViolationException`. Signals are stored per axis, so north and south always match, as do east and west, and at most one axis is ever non red.

**Desired vs actual.** Each command has an id and a 3s deadline. Desired changes when a command is sent, actual only when it is acknowledged. Step timers start on confirmation, not on sending, and GREEN is refused unless the confirmed state is ALL_RED. A missing ACK, a NACK, an OFFLINE or a late ACK puts the junction in DEGRADED: desired drops to ALL_RED, scheduling stops and manual requests are rejected. `RETURN_TO_AUTOMATIC` leaves DEGRADED by driving the controller back to ALL_RED.

**Modes:** AUTOMATIC, MANUAL, EMERGENCY, DEGRADED.

**Scoring.** For each axis, the higher score wins and ties keep the current axis:

```
score = sum over waiting vehicles of [ 2 + typeWeight + min(waitSeconds, 120) / 5 ]
        + 1000 if the axis is not being served and its oldest vehicle has waited 45s or more
typeWeight: EMERGENCY 100, TRUCK 6, FORKLIFT 3, EMPLOYEE_VEHICLE 1
```

The 1000 bonus is starvation protection. A green lasts at least 10s, after which the other axis takes over only if its score is strictly higher. At 30s the green ends if anyone is waiting on the other axis. Wait time uses the server's arrival time rather than the client timestamp.

**Telemetry.** A repeated `event_id` returns `DUPLICATE` (HTTP 200). `sequence_no` is tracked per vehicle, and anything not newer than the last applied event for that vehicle is `STALE` and ignored. So a CLEARED event with sequence 2 arriving before ARRIVED with sequence 1 leaves the queue empty and never brings the vehicle back. Counts cannot go below zero, and malformed payloads get HTTP 400.

**Emergencies.** A waiting emergency vehicle switches the mode to EMERGENCY and forces green for its axis. It skips the minimum green but never YELLOW or ALL_RED, and a transition already underway is retargeted. Two emergencies on different axes are served oldest first. The mode returns to AUTOMATIC once none are waiting.

**Operator rules:**

* Emergency beats manual in both orders. An emergency during manual cancels it (audited as `EMERGENCY_PREEMPT`), and manual requests during an emergency get `409 EMERGENCY_ACTIVE`.
* The first operator to hold the junction wins; a different operator gets `409 LOCKED_BY_OTHER_OPERATOR`. The same operator can change direction or extend.
* Manual requests while degraded get `409 DEGRADED`.
* Manual mode expires after `duration_seconds` (15 to 300, default 60), counted from acceptance, then AUTOMATIC resumes.
* `RETURN_TO_AUTOMATIC` works for any operator, does nothing in AUTOMATIC and is rejected in EMERGENCY.

## 3. Crash recovery

After every real change (compared as JSON, so idle ticks write nothing) the full junction state is saved: mode, signals, step, in flight command, manual lock, queues, per vehicle sequence numbers and seen event ids. Audit rows go into the same transaction, and a PostgreSQL trigger blocks UPDATE and DELETE on `audit`.

On startup, `Junction.Recover` treats the controller's real state as unknown and:

1. Marks `actual` as unknown, which the UI shows.
2. Assumes the worse of the last ACKed state and any in flight command, so a lost GREEN command counts as GREEN.
3. Walks to ALL_RED through the normal sequence, with a full 5s YELLOW first. It never jumps from GREEN to ALL_RED.
4. Drops manual mode, keeps DEGRADED if it was degraded, and recomputes EMERGENCY from the saved queues.
5. Writes a `RECOVERY` audit entry.

If the process dies mid write, PostgreSQL leaves either the old or the new snapshot, and since commands are derived from the snapshot, replaying is safe.

## 4. Assumptions and open questions

* The spec's events have no direction or junction, which you need to queue a vehicle, so I added `junction_id` and `direction`.
* The scope of `sequence_no` is unspecified. I chose per vehicle, because a global sequence would drop valid events from other vehicles.
* "Emergency triggers YELLOW immediately" means the command goes out right away, but a YELLOW already showing is never shortened.
* In DEGRADED, desired goes straight to ALL_RED without waiting for an ACK, since the controller is not answering. This is the one place the yellow step is skipped, and I assume the PLC has its own hardware watchdog.
* Wait time uses server time. The client `timestamp` is only validated and stored.
* `delay_ms` really delays the ACK, and one landing after the 3s deadline degrades the junction.
* Manual expiry includes transition time, which is why the minimum is 15s.
* Authentication is out of scope, so `operator_id` is taken at face value.
* `SeenEventIds` grows without limit inside the snapshot. Fine here, not for production.

## 5. Status and next steps

**Done:** all hard invariants, telemetry (dedupe, ordering, validation), scoring and starvation protection, emergency preemption, manual override and expiry, desired vs actual tracking with timeout, NACK, OFFLINE and late ACK handling, per junction serialisation, PostgreSQL persistence and restart recovery, a filterable immutable audit log, all required endpoints, the operator console, and xunit tests (invariant soak test, dedupe, ordering, emergency, degraded, recovery).

**Partial:** the UI polls every second instead of using SSE, and the stress test shows only a one line summary plus the audit log.

**Not done:** MQTT, SSE or WebSocket push, API level integration tests, a separate pruned table for seen event ids, auth and roles, per junction timings through the API (they exist in `JunctionConfig`, but only `auto_ack` is exposed), and a retry policy before DEGRADED.

This was written without a .NET compiler available, so build and run the tests once before relying on it.

## 6. AI usage

I used Claude (Anthropic) to draft the architecture, code, tests, console and this README from the assessment PDF. I then reviewed and ran the parts listed here: (edit this to say exactly what you checked or changed).