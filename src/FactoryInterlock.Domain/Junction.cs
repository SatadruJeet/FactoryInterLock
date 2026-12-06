namespace FactoryInterlock.Domain;

public class InvariantViolationException : Exception
{
    public InvariantViolationException(string message) : base(message) { }
}

/// <summary>
/// Framework-agnostic junction engine. NOT thread-safe by design: the host serialises
/// all calls for one junction (see JunctionManager). Time is always passed in, so the
/// engine is deterministic and needs no sleeps or timers of its own.
/// </summary>
public class Junction
{
    public JunctionState S { get; }
    readonly List<ControllerCommand> _outbox = new();
    readonly List<AuditEntry> _audit = new();

    public Junction(JunctionState state) { S = state; }

    public static Junction Create(string id, string name, DateTime now, bool autoAck = true)
    {
        var s = new JunctionState { Id = id, Name = name, StepStartedAt = now };
        s.Config.AutoAck = autoAck;
        var j = new Junction(s);
        j.Log(now, "JUNCTION_CREATED", null, $"junction '{name}' created, starting in ALL_RED");
        return j;
    }

    public List<ControllerCommand> DrainCommands() { var r = _outbox.ToList(); _outbox.Clear(); return r; }
    public List<AuditEntry> DrainAudit() { var r = _audit.ToList(); _audit.Clear(); return r; }
    public int QueueCount(Direction d) => S.Queues[d].Count;

    void Log(DateTime now, string type, Direction? dir, string detail) =>
        _audit.Add(new AuditEntry { JunctionId = S.Id, Time = now, Type = type, Direction = dir, Mode = S.Mode, Detail = detail });

    // ───────────────────────── Telemetry ─────────────────────────

    public TelemetryOutcome Ingest(TelemetryEvent e, DateTime now)
    {
        var error = Validate(e);
        if (error != null)
        {
            Log(now, "TELEMETRY_REJECTED", e?.Direction, error);
            return new(TelemetryResult.Rejected, error);
        }

        // 1. Idempotency: same event_id is applied at most once.
        if (!S.SeenEventIds.Add(e.EventId))
        {
            Log(now, "TELEMETRY_DUPLICATE", e.Direction, $"event {e.EventId} already processed");
            return new(TelemetryResult.Duplicate, "duplicate event_id ignored");
        }

        // 2. Ordering: sequence_no is per vehicle. An event not newer than the last applied one
        //    for that vehicle is stale (e.g. CLEARED(2) arrived before ARRIVED(1)).
        var seq = e.SequenceNo.Value;
        if (S.LastSeq.TryGetValue(e.VehicleId, out var last) && seq <= last)
        {
            Log(now, "TELEMETRY_STALE", e.Direction, $"{e.EventType} {e.VehicleId} seq {seq} <= last {last}, ignored");
            return new(TelemetryResult.Stale, "stale sequence_no ignored");
        }
        S.LastSeq[e.VehicleId] = seq;

        var dir = e.Direction.Value;
        if (e.EventType == EventType.VehicleArrived)
        {
            RemoveVehicle(e.VehicleId);   // a vehicle can only be in one queue
            S.Queues[dir].Add(new Vehicle { VehicleId = e.VehicleId, Type = e.VehicleType.Value, Direction = dir, ArrivedAt = now });
            Log(now, "VEHICLE_ARRIVED", dir, $"{e.VehicleType} {e.VehicleId} (queue {dir}={S.Queues[dir].Count})");
        }
        else
        {
            // Removing only what exists means a queue can never go below 0.
            var removed = RemoveVehicle(e.VehicleId);
            Log(now, "VEHICLE_CLEARED", dir, removed
                ? $"{e.VehicleId} cleared (queue {dir}={S.Queues[dir].Count})"
                : $"{e.VehicleId} not queued, nothing to remove");
        }

        Tick(now);
        return new(TelemetryResult.Accepted, "accepted");
    }

    static string Validate(TelemetryEvent e)
    {
        if (e == null) return "body is required";
        if (string.IsNullOrWhiteSpace(e.EventId) || e.EventId.Length > 100) return "event_id is required (max 100 chars)";
        if (string.IsNullOrWhiteSpace(e.VehicleId) || e.VehicleId.Length > 100) return "vehicle_id is required (max 100 chars)";
        if (e.VehicleType == null || !Enum.IsDefined(typeof(VehicleType), e.VehicleType.Value)) return "vehicle_type is required";
        if (e.EventType == null || !Enum.IsDefined(typeof(EventType), e.EventType.Value)) return "event_type is required";
        if (e.Direction == null || !Enum.IsDefined(typeof(Direction), e.Direction.Value)) return "direction is required";
        if (e.SequenceNo == null || e.SequenceNo < 0) return "sequence_no is required and must be >= 0";
        if (e.Timestamp == null) return "timestamp is required";
        return null;
    }

    bool RemoveVehicle(string vehicleId)
    {
        foreach (var q in S.Queues.Values)
        {
            var i = q.FindIndex(v => v.VehicleId == vehicleId);
            if (i >= 0) { q.RemoveAt(i); return true; }
        }
        return false;
    }

    // ───────────────────────── Scheduling ─────────────────────────

    static double Weight(VehicleType t) => t switch
    {
        VehicleType.Emergency => 100, VehicleType.Truck => 6, VehicleType.Forklift => 3, _ => 1
    };

    IEnumerable<Vehicle> Waiting(Axis a) =>
        S.Queues.Where(kv => kv.Key.AxisOf() == a).SelectMany(kv => kv.Value);

    /// <summary>
    /// score(axis) = sum over waiting vehicles of [ 2 + typeWeight + min(waitSeconds,120)/5 ]
    ///               + 1000 if the axis is not being served and its oldest vehicle waited >= StarvationSeconds.
    /// typeWeight: EMERGENCY 100, TRUCK 6, FORKLIFT 3, EMPLOYEE_VEHICLE 1.
    /// </summary>
    public double Score(Axis axis, DateTime now)
    {
        var list = Waiting(axis).ToList();
        if (list.Count == 0) return 0;
        double score = 0;
        foreach (var v in list)
            score += 2 + Weight(v.Type) + Math.Min((now - v.ArrivedAt).TotalSeconds, 120) / 5.0;
        var oldest = list.Max(v => (now - v.ArrivedAt).TotalSeconds);
        if (axis != S.Axis && oldest >= S.Config.StarvationSeconds) score += 1000;
        return score;
    }

    Axis BestAxis(DateTime now)
    {
        var ns = Score(Axis.NorthSouth, now);
        var ew = Score(Axis.EastWest, now);
        return ew > ns ? Axis.EastWest : ns > ew ? Axis.NorthSouth : S.Axis;   // ties keep current axis
    }

    Vehicle OldestEmergency() => S.Queues.Values.SelectMany(q => q)
        .Where(v => v.Type == VehicleType.Emergency)
        .OrderBy(v => v.ArrivedAt).ThenBy(v => v.VehicleId, StringComparer.Ordinal)
        .FirstOrDefault();

    // ───────────────────────── State machine ─────────────────────────

    /// <summary>Drive the machine. Called after every input and by the host's timer (no blocking).</summary>
    public void Tick(DateTime now)
    {
        var p = S.Pending;
        if (p != null && now >= p.Deadline)
        {
            EnterDegraded("ACK_TIMEOUT", $"no ACK for command {p.Id} within {S.Config.AckTimeoutSeconds}s", now);
            return;
        }
        if (S.Mode == Mode.Degraded) return;

        if (S.Mode == Mode.Manual && S.ManualUntil.HasValue && now >= S.ManualUntil.Value)
        {
            ClearManual();
            SetMode(Mode.Automatic, now, "MANUAL_EXPIRED", "manual override expired, back to AUTOMATIC");
        }

        var em = OldestEmergency();
        if (em != null)
        {
            if (S.Mode != Mode.Emergency)
            {
                var wasManual = S.Mode == Mode.Manual;
                ClearManual();
                SetMode(Mode.Emergency, now, "EMERGENCY_PREEMPT",
                    $"emergency {em.VehicleId} from {em.Direction}" + (wasManual ? " (manual override cancelled)" : ""));
            }
        }
        else if (S.Mode == Mode.Emergency)
        {
            SetMode(Mode.Automatic, now, "EMERGENCY_CLEARED", "no emergency vehicle waiting, back to AUTOMATIC");
        }

        if (S.Pending != null) return;   // waiting for controller; never stack commands
        Advance(now);
    }

    Axis? ForcedAxis() => S.Mode switch
    {
        Mode.Emergency => OldestEmergency()?.Direction.AxisOf(),
        Mode.Manual => S.ManualAxis,
        _ => null
    };

    void Advance(DateTime now)
    {
        var c = S.Config;
        var elapsed = (now - S.StepStartedAt).TotalSeconds;
        var forced = ForcedAxis();

        switch (S.Step)
        {
            case Step.Green:
                Axis? goal = forced;
                if (goal == null && S.Mode == Mode.Automatic && elapsed >= c.MinGreenSeconds)
                {
                    var other = S.Axis.Other();
                    if (Score(other, now) > Score(S.Axis, now) ||
                        (elapsed >= c.MaxGreenSeconds && Waiting(other).Any()))
                        goal = other;
                }
                if (goal.HasValue && goal.Value != S.Axis)
                {
                    S.Target = goal;
                    Issue(Step.Yellow, S.Axis, now, $"switching to {goal.Value} ({S.Mode})");
                }
                break;

            case Step.Yellow:
                if (forced.HasValue) S.Target = forced;
                if (elapsed >= c.YellowSeconds) Issue(Step.AllRed, S.Axis, now, "yellow elapsed");
                break;

            case Step.AllRed:
                if (forced.HasValue) S.Target = forced;
                if (elapsed >= c.AllRedSeconds)
                {
                    var next = forced ?? S.Target ?? BestAxis(now);
                    S.Target = null;
                    Issue(Step.Green, next, now, $"clearance elapsed, serving {next}");
                }
                break;
        }
    }

    static bool ValidNext(Step cur, Step next, Axis curAxis, Axis nextAxis) => (cur, next) switch
    {
        (Step.Green, Step.Yellow) => curAxis == nextAxis,
        (Step.Yellow, Step.AllRed) => curAxis == nextAxis,
        (Step.AllRed, Step.Green) => true,
        _ => false   // includes GREEN -> GREEN and GREEN -> ALL_RED
    };

    /// <summary>The ONLY place desired state changes. Enforces the sequence and the safety invariant.</summary>
    void Issue(Step step, Axis axis, DateTime now, string why, bool failSafe = false)
    {
        if (!failSafe && !ValidNext(S.Step, step, S.Axis, axis))
            throw new InvariantViolationException($"illegal transition {S.Step}/{S.Axis} -> {step}/{axis}");
        var desired = Signals.Of(axis, step);
        if (!desired.IsSafe) throw new InvariantViolationException("conflicting signals");
        if (step == Step.Green && !(S.ActualKnown && S.Actual.NorthSouth == Signal.Red && S.Actual.EastWest == Signal.Red))
            throw new InvariantViolationException("GREEN requires a confirmed ALL_RED on the controller");

        S.Step = step; S.Axis = axis; S.Desired = desired;
        var cmd = new ControllerCommand
        {
            Id = "C" + (++S.CommandSeq), Step = step, Axis = axis, Desired = desired,
            SentAt = now, Deadline = now.AddSeconds(S.Config.AckTimeoutSeconds)
        };
        S.Pending = cmd;
        _outbox.Add(cmd);
        Log(now, "SIGNAL_COMMAND", null, $"{cmd.Id}: {step} {axis} - {why}");
    }

    void SetMode(Mode m, DateTime now, string type, string detail)
    {
        S.Mode = m;
        Log(now, type, null, detail);
    }

    void ClearManual() { S.ManualOperator = null; S.ManualAxis = null; S.ManualUntil = null; }

    void EnterDegraded(string reason, string detail, DateTime now)
    {
        S.Pending = null; S.Target = null; ClearManual();
        S.Mode = Mode.Degraded; S.DegradedReason = reason;
        S.Step = Step.AllRed;
        S.Desired = Signals.Of(S.Axis, Step.AllRed);   // fail-safe intent; controller hardware falls back to red itself
        Log(now, reason, null, detail + " -> DEGRADED, desired=ALL_RED (fail-safe)");
    }

    // ───────────────────────── Controller ACKs ─────────────────────────

    public AckOutcome Ack(AckResult result, string commandId, DateTime now)
    {
        var p = S.Pending;
        if (p == null)
        {
            Log(now, "LATE_ACK_IGNORED", null, $"{result} received but no command in flight");
            return AckOutcome.Ignored;
        }
        if (!string.IsNullOrEmpty(commandId) && commandId != p.Id)
        {
            Log(now, "STALE_ACK_IGNORED", null, $"{result} for {commandId}, in flight is {p.Id}");
            return AckOutcome.Ignored;
        }
        if (now >= p.Deadline)
        {
            EnterDegraded("ACK_TIMEOUT", $"{result} for {p.Id} arrived after the {S.Config.AckTimeoutSeconds}s deadline", now);
            return AckOutcome.TooLate;
        }

        switch (result)
        {
            case AckResult.Ack:
                S.Actual = p.Desired; S.ActualKnown = true; S.Pending = null; S.StepStartedAt = now;
                Log(now, "CONTROLLER_ACK", null, $"{p.Id} confirmed: {p.Step} {p.Axis}");
                Tick(now);
                return AckOutcome.Applied;
            case AckResult.Nack:
                EnterDegraded("CONTROLLER_NACK", $"controller rejected {p.Id}", now);
                return AckOutcome.Failed;
            default:
                EnterDegraded("CONTROLLER_OFFLINE", $"controller offline while executing {p.Id}", now);
                return AckOutcome.Failed;
        }
    }

    // ───────────────────────── Operator commands ─────────────────────────

    /// <summary>
    /// Policy:
    ///  - EMERGENCY always beats MANUAL: an emergency cancels manual mode; manual requests are rejected while one is active.
    ///  - DEGRADED rejects manual requests; only RETURN_TO_AUTOMATIC (recovery) is accepted.
    ///  - Two operators: first holder wins; others get LOCKED_BY_OTHER_OPERATOR. Same operator may change direction/extend.
    ///  - RETURN_TO_AUTOMATIC is allowed for anyone (it moves toward the safer, automatic state).
    ///  - Manual expires duration_seconds (15..300, default 60) after acceptance; then AUTOMATIC resumes.
    /// </summary>
    public CommandOutcome Command(OperatorCommand c, DateTime now)
    {
        if (c?.Type == null || !Enum.IsDefined(typeof(CommandType), c.Type.Value))
            return Reject(now, "UNKNOWN_COMMAND", "type must be MANUAL_GREEN_REQUEST or RETURN_TO_AUTOMATIC", invalid: true);

        if (c.Type == CommandType.ManualGreenRequest)
        {
            if (string.IsNullOrWhiteSpace(c.OperatorId)) return Reject(now, "OPERATOR_REQUIRED", "operator_id is required", true);
            if (c.Direction == null || !Enum.IsDefined(typeof(Direction), c.Direction.Value)) return Reject(now, "DIRECTION_REQUIRED", "direction is required", true);
            var secs = c.DurationSeconds ?? 60;
            if (secs < 15 || secs > 300) return Reject(now, "INVALID_DURATION", "duration_seconds must be 15..300", true);
            if (S.Mode == Mode.Degraded) return Reject(now, "DEGRADED", "junction is DEGRADED; return to automatic first");
            if (S.Mode == Mode.Emergency) return Reject(now, "EMERGENCY_ACTIVE", "emergency vehicle has priority");
            if (S.Mode == Mode.Manual && S.ManualOperator != c.OperatorId)
                return Reject(now, "LOCKED_BY_OTHER_OPERATOR", $"manual control held by {S.ManualOperator}");

            S.ManualOperator = c.OperatorId;
            S.ManualAxis = c.Direction.Value.AxisOf();
            S.ManualUntil = now.AddSeconds(secs);
            SetMode(Mode.Manual, now, "MANUAL_REQUEST", $"{c.OperatorId} requests {c.Direction} green for {secs}s");
            Tick(now);
            return new(true, "ACCEPTED", "manual override accepted; will transition through YELLOW/ALL_RED if needed");
        }

        // RETURN_TO_AUTOMATIC
        switch (S.Mode)
        {
            case Mode.Emergency: return Reject(now, "EMERGENCY_ACTIVE", "cannot leave emergency mode manually");
            case Mode.Automatic: return new(true, "ALREADY_AUTOMATIC", "already in AUTOMATIC");
            case Mode.Manual:
                ClearManual();
                SetMode(Mode.Automatic, now, "RETURN_TO_AUTOMATIC", "operator released manual override");
                Tick(now);
                return new(true, "ACCEPTED", "returned to AUTOMATIC");
            default: // Degraded: recover by re-driving the controller to a safe state
                S.DegradedReason = null;
                SetMode(Mode.Automatic, now, "RETURN_TO_AUTOMATIC", "operator recovery from DEGRADED");
                DriveToSafeState(S.Actual, now, "recovery from DEGRADED");
                return new(true, "ACCEPTED", "recovery started; controller must ACK ALL_RED");
        }
    }

    CommandOutcome Reject(DateTime now, string code, string message, bool invalid = false)
    {
        Log(now, "COMMAND_REJECTED", null, $"{code}: {message}");
        return new(false, code, message, invalid);
    }

    // ───────────────────────── Crash recovery ─────────────────────────

    static int Rank(Step s) => s switch { Step.Green => 2, Step.Yellow => 1, _ => 0 };
    static Step StepOf(Signals s) =>
        s.NorthSouth == Signal.Green || s.EastWest == Signal.Green ? Step.Green :
        s.NorthSouth == Signal.Yellow || s.EastWest == Signal.Yellow ? Step.Yellow : Step.AllRed;
    static Axis? LitAxis(Signals s) =>
        s.NorthSouth != Signal.Red ? Axis.NorthSouth : s.EastWest != Signal.Red ? Axis.EastWest : null;

    /// <summary>
    /// Call once after loading a persisted state. We cannot trust what the controller shows now:
    /// assume the worse of (last ACKed state, in-flight command) and walk it to ALL_RED through
    /// the normal sequence (GREEN -> YELLOW -> ALL_RED).
    /// </summary>
    public void Recover(DateTime now)
    {
        Log(now, "RECOVERY", null, "process restarted: controller state unknown, driving to safe state");
        var assumed = S.Actual;
        if (S.Pending != null && Rank(StepOf(S.Pending.Desired)) > Rank(StepOf(assumed))) assumed = S.Pending.Desired;

        S.Pending = null; S.ActualKnown = false; S.Actual = assumed; S.Target = null;
        if (S.Mode == Mode.Degraded) { S.StepStartedAt = now; return; }   // stays degraded until operator recovers

        ClearManual();
        S.Mode = Mode.Automatic;
        DriveToSafeState(assumed, now, "restart recovery");
    }

    void DriveToSafeState(Signals assumed, DateTime now, string why)
    {
        var cur = StepOf(assumed);
        S.Axis = LitAxis(assumed) ?? S.Axis;
        S.Step = cur;
        var next = cur == Step.Green ? Step.Yellow : Step.AllRed;
        Issue(next, S.Axis, now, why, failSafe: cur == Step.AllRed);   // ALL_RED -> ALL_RED just re-confirms
    }

    // ───────────────────────── Read model ─────────────────────────

    public JunctionView View(DateTime now)
    {
        var queues = Enum.GetValues<Direction>().Select(d => new DirectionQueue(d, S.Queues[d].Count,
            S.Queues[d].Select(v => new VehicleView(v.VehicleId, v.Type, Math.Round((now - v.ArrivedAt).TotalSeconds, 1))).ToList())).ToList();

        var status = S.Pending != null ? "AWAITING_ACK" : S.Mode == Mode.Degraded ? S.DegradedReason : "ONLINE";
        return new JunctionView(
            S.Id, S.Name, S.Mode, S.Desired, S.Actual, S.ActualKnown,
            Diverged: !S.ActualKnown || S.Desired != S.Actual,
            InvariantOk: S.Desired.IsSafe && S.Actual.IsSafe,
            S.Step, S.Axis, S.Target, Math.Round((now - S.StepStartedAt).TotalSeconds, 1),
            status, S.DegradedReason, S.Pending,
            S.ManualOperator, S.ManualUntil.HasValue ? Math.Max(0, Math.Round((S.ManualUntil.Value - now).TotalSeconds, 0)) : null,
            S.Config.AutoAck, queues,
            new List<AxisScore> { new(Axis.NorthSouth, Math.Round(Score(Axis.NorthSouth, now), 1)), new(Axis.EastWest, Math.Round(Score(Axis.EastWest, now), 1)) });
    }
}
