using System.Text.Json;
using System.Text.Json.Serialization;

namespace FactoryInterlock.Domain;

public enum Direction { North, South, East, West }
public enum Axis { NorthSouth, EastWest }
public enum Signal { Red, Yellow, Green }
public enum Step { Green, Yellow, AllRed }
public enum Mode { Automatic, Manual, Emergency, Degraded }
public enum VehicleType { Emergency, Truck, Forklift, EmployeeVehicle }
public enum EventType { VehicleArrived, VehicleCleared }
public enum AckResult { Ack, Nack, Offline }
public enum CommandType { ManualGreenRequest, ReturnToAutomatic }
public enum TelemetryResult { Accepted, Duplicate, Stale, Rejected }
public enum AckOutcome { Applied, Ignored, TooLate, Failed }

public static class Extensions
{
    public static Axis AxisOf(this Direction d) => d is Direction.North or Direction.South ? Axis.NorthSouth : Axis.EastWest;
    public static Axis Other(this Axis a) => a == Axis.NorthSouth ? Axis.EastWest : Axis.NorthSouth;
}

/// <summary>Signal state of the two axes. North and South always show the same light.</summary>
public record Signals(Signal NorthSouth, Signal EastWest)
{
    public static Signals Of(Axis axis, Step step)
    {
        var s = step switch { Step.Green => Signal.Green, Step.Yellow => Signal.Yellow, _ => Signal.Red };
        return axis == Axis.NorthSouth ? new Signals(s, Signal.Red) : new Signals(Signal.Red, s);
    }

    /// <summary>Safe = at most one axis is non-red (so never two greens, never green+yellow).</summary>
    [JsonIgnore]
    public bool IsSafe => NorthSouth == Signal.Red || EastWest == Signal.Red;
}

public class JunctionConfig
{
    public int MinGreenSeconds { get; set; } = 10;
    public int MaxGreenSeconds { get; set; } = 30;
    public int YellowSeconds { get; set; } = 5;
    public int AllRedSeconds { get; set; } = 2;
    public int AckTimeoutSeconds { get; set; } = 3;
    public int StarvationSeconds { get; set; } = 45;
    /// <summary>Simulated PLC: true = controller ACKs every command immediately.</summary>
    public bool AutoAck { get; set; } = true;
}

public class Vehicle
{
    public string VehicleId { get; set; }
    public VehicleType Type { get; set; }
    public Direction Direction { get; set; }
    public DateTime ArrivedAt { get; set; }
}

public class ControllerCommand
{
    public string Id { get; set; }
    public Step Step { get; set; }
    public Axis Axis { get; set; }
    public Signals Desired { get; set; }
    public DateTime SentAt { get; set; }
    public DateTime Deadline { get; set; }
}

public class AuditEntry
{
    public string JunctionId { get; set; }
    public DateTime Time { get; set; }
    public string Type { get; set; }
    public Direction? Direction { get; set; }
    public Mode Mode { get; set; }
    public string Detail { get; set; }
}

/// <summary>Everything that must survive a restart. Serialised as one JSON snapshot.</summary>
public class JunctionState
{
    public string Id { get; set; }
    public string Name { get; set; }
    public JunctionConfig Config { get; set; } = new();
    public Mode Mode { get; set; } = Mode.Automatic;

    // DESIRED side: what we last asked the controller to show.
    public Axis Axis { get; set; } = Axis.NorthSouth;
    public Step Step { get; set; } = Step.AllRed;
    public Axis? Target { get; set; }
    public Signals Desired { get; set; } = new(Signal.Red, Signal.Red);

    // ACTUAL side: what the controller last confirmed.
    public Signals Actual { get; set; } = new(Signal.Red, Signal.Red);
    public bool ActualKnown { get; set; } = true;
    public DateTime StepStartedAt { get; set; }      // when the current step was CONFIRMED
    public ControllerCommand Pending { get; set; }
    public long CommandSeq { get; set; }
    public string DegradedReason { get; set; }

    public string ManualOperator { get; set; }
    public Axis? ManualAxis { get; set; }
    public DateTime? ManualUntil { get; set; }

    public Dictionary<Direction, List<Vehicle>> Queues { get; set; } = new()
    {
        [Direction.North] = new(), [Direction.South] = new(), [Direction.East] = new(), [Direction.West] = new()
    };
    public Dictionary<string, long> LastSeq { get; set; } = new();   // per vehicle_id
    public HashSet<string> SeenEventIds { get; set; } = new();
}

public class TelemetryEvent
{
    public string JunctionId { get; set; }
    public string EventId { get; set; }
    public string VehicleId { get; set; }
    public VehicleType? VehicleType { get; set; }
    public EventType? EventType { get; set; }
    public Direction? Direction { get; set; }
    public long? SequenceNo { get; set; }
    public DateTime? Timestamp { get; set; }
}

public class OperatorCommand
{
    public CommandType? Type { get; set; }
    public Direction? Direction { get; set; }
    public int? DurationSeconds { get; set; }
    public string OperatorId { get; set; }
}

public record TelemetryOutcome(TelemetryResult Result, string Message);
public record CommandOutcome(bool Accepted, string Code, string Message, bool Invalid = false);

public record VehicleView(string VehicleId, VehicleType VehicleType, double WaitSeconds);
public record DirectionQueue(Direction Direction, int Count, List<VehicleView> Vehicles);
public record AxisScore(Axis Axis, double Score);
public record JunctionView(
    string Id, string Name, Mode Mode,
    Signals DesiredSignals, Signals ActualSignals, bool ActualKnown, bool Diverged, bool InvariantOk,
    Step Step, Axis ServedAxis, Axis? NextAxis, double SecondsInStep,
    string ControllerStatus, string DegradedReason, ControllerCommand PendingCommand,
    string ManualOperator, double? ManualSecondsLeft, bool AutoAck,
    List<DirectionQueue> Queues, List<AxisScore> Scores);

public static class StateSerializer
{
    static readonly JsonSerializerOptions Options = new() { Converters = { new JsonStringEnumConverter() } };
    public static string Serialize(JunctionState s) => JsonSerializer.Serialize(s, Options);
    public static JunctionState Deserialize(string json) => JsonSerializer.Deserialize<JunctionState>(json, Options);
}
