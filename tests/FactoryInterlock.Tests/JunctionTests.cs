using FactoryInterlock.Domain;
using Xunit;

namespace FactoryInterlock.Tests;

class Clock { public DateTime Now = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc); }

static class Sim
{
    /// <summary>Advance time in 100 ms steps, like the host timer, optionally acting as an auto-ACK controller.</summary>
    public static void Run(Junction j, Clock clk, double seconds, bool ack = true, List<ControllerCommand> log = null, Action<DateTime> each = null)
    {
        var end = clk.Now.AddSeconds(seconds);
        while (clk.Now < end)
        {
            clk.Now = clk.Now.AddMilliseconds(100);
            j.Tick(clk.Now);
            foreach (var c in j.DrainCommands())
            {
                log?.Add(c);
                if (ack) j.Ack(AckResult.Ack, c.Id, clk.Now);
            }
            each?.Invoke(clk.Now);
        }
    }

    public static TelemetryEvent Ev(string id, string vehicle, VehicleType t, EventType e, Direction d, long seq, DateTime now) => new()
    {
        JunctionId = "A", EventId = id, VehicleId = vehicle, VehicleType = t, EventType = e, Direction = d, SequenceNo = seq, Timestamp = now
    };
}

public class JunctionTests
{
    static (Junction j, Clock clk) NewJunction()
    {
        var clk = new Clock();
        return (Junction.Create("A", "Junction A", clk.Now), clk);
    }

    [Fact]
    public void Soak_never_shows_conflicting_signals_and_follows_the_clearance_sequence()
    {
        var (j, clk) = NewJunction();
        var rnd = new Random(42);
        var log = new List<ControllerCommand>();
        var live = new List<(string id, Direction d)>();
        var n = 0;

        for (var i = 0; i < 6000; i++)   // 10 simulated minutes
        {
            if (rnd.Next(15) == 0)
            {
                var d = (Direction)rnd.Next(4);
                var t = rnd.Next(25) == 0 ? VehicleType.Emergency : (VehicleType)rnd.Next(1, 4);
                var id = "v" + (++n);
                j.Ingest(Sim.Ev("e" + n, id, t, EventType.VehicleArrived, d, 1, clk.Now), clk.Now);
                live.Add((id, d));
            }
            if (rnd.Next(12) == 0 && live.Count > 0)
            {
                var k = rnd.Next(live.Count);
                j.Ingest(Sim.Ev("c" + (++n), live[k].id, VehicleType.Truck, EventType.VehicleCleared, live[k].d, 2, clk.Now), clk.Now);
                live.RemoveAt(k);
            }
            if (rnd.Next(200) == 0)
                j.Command(new OperatorCommand { Type = CommandType.ManualGreenRequest, Direction = (Direction)rnd.Next(4), OperatorId = "op", DurationSeconds = 20 }, clk.Now);

            Sim.Run(j, clk, 0.1, log: log, each: _ =>
            {
                Assert.True(j.S.Desired.IsSafe);
                Assert.True(j.S.Actual.IsSafe);
                foreach (var d in Enum.GetValues<Direction>()) Assert.True(j.QueueCount(d) >= 0);
            });
        }

        for (var i = 1; i < log.Count; i++)
        {
            var (a, b) = (log[i - 1], log[i]);
            var ok = (a.Step, b.Step) switch
            {
                (Step.Green, Step.Yellow) => a.Axis == b.Axis,
                (Step.Yellow, Step.AllRed) => a.Axis == b.Axis,
                (Step.AllRed, Step.Green) => true,
                _ => false
            };
            Assert.True(ok, $"illegal sequence {a.Step}/{a.Axis} -> {b.Step}/{b.Axis}");
        }
        Assert.True(log.Count > 20);
    }

    [Fact]
    public void Duplicate_event_id_is_applied_once()
    {
        var (j, clk) = NewJunction();
        var e = Sim.Ev("e1", "v1", VehicleType.Truck, EventType.VehicleArrived, Direction.North, 1, clk.Now);
        Assert.Equal(TelemetryResult.Accepted, j.Ingest(e, clk.Now).Result);
        Assert.Equal(TelemetryResult.Duplicate, j.Ingest(e, clk.Now).Result);
        Assert.Equal(1, j.QueueCount(Direction.North));
    }

    [Fact]
    public void Out_of_order_clear_before_arrive_never_goes_negative_or_resurrects_vehicle()
    {
        var (j, clk) = NewJunction();
        j.Ingest(Sim.Ev("e2", "v1", VehicleType.Forklift, EventType.VehicleCleared, Direction.East, 2, clk.Now), clk.Now);
        Assert.Equal(0, j.QueueCount(Direction.East));
        var late = j.Ingest(Sim.Ev("e1", "v1", VehicleType.Forklift, EventType.VehicleArrived, Direction.East, 1, clk.Now), clk.Now);
        Assert.Equal(TelemetryResult.Stale, late.Result);
        Assert.Equal(0, j.QueueCount(Direction.East));
    }

    [Fact]
    public void Malformed_payload_is_rejected()
    {
        var (j, clk) = NewJunction();
        var e = Sim.Ev("", "v1", VehicleType.Truck, EventType.VehicleArrived, Direction.North, 1, clk.Now);
        Assert.Equal(TelemetryResult.Rejected, j.Ingest(e, clk.Now).Result);
        e = Sim.Ev("e1", "v1", VehicleType.Truck, EventType.VehicleArrived, Direction.North, -5, clk.Now);
        Assert.Equal(TelemetryResult.Rejected, j.Ingest(e, clk.Now).Result);
        Assert.Equal(0, j.QueueCount(Direction.North));
    }

    [Fact]
    public void Emergency_forces_yellow_then_all_red_then_green_for_its_direction()
    {
        var (j, clk) = NewJunction();
        Sim.Run(j, clk, 3);   // NORTH_SOUTH green confirmed
        Assert.Equal(Signal.Green, j.S.Actual.NorthSouth);

        var log = new List<ControllerCommand>();
        j.Ingest(Sim.Ev("e1", "amb1", VehicleType.Emergency, EventType.VehicleArrived, Direction.East, 1, clk.Now), clk.Now);
        Assert.Equal(Mode.Emergency, j.S.Mode);
        log.AddRange(j.DrainCommands());   // the immediate YELLOW command
        j.Ack(AckResult.Ack, log[0].Id, clk.Now);
        Sim.Run(j, clk, 9, log: log);

        Assert.Equal(Signal.Green, j.S.Actual.EastWest);
        Assert.Equal(new[] { Step.Yellow, Step.AllRed, Step.Green }, log.Select(c => c.Step).ToArray());
    }

    [Fact]
    public void Ack_timeout_enters_degraded_with_all_red_desired()
    {
        var (j, clk) = NewJunction();
        Sim.Run(j, clk, 6, ack: false);   // first GREEN command is never ACKed
        Assert.Equal(Mode.Degraded, j.S.Mode);
        Assert.Null(j.S.Pending);
        Assert.Equal(new Signals(Signal.Red, Signal.Red), j.S.Desired);
    }

    [Fact]
    public void Late_ack_after_deadline_degrades_instead_of_being_applied()
    {
        var (j, clk) = NewJunction();
        Sim.Run(j, clk, 2.1, ack: false);
        var cmd = j.S.Pending;
        Assert.NotNull(cmd);
        clk.Now = cmd.Deadline.AddMilliseconds(50);
        Assert.Equal(AckOutcome.TooLate, j.Ack(AckResult.Ack, cmd.Id, clk.Now));
        Assert.Equal(Mode.Degraded, j.S.Mode);
    }

    [Fact]
    public void Nack_degrades_and_return_to_automatic_recovers()
    {
        var (j, clk) = NewJunction();
        Sim.Run(j, clk, 2.1, ack: false);
        j.Ack(AckResult.Nack, null, clk.Now);
        Assert.Equal(Mode.Degraded, j.S.Mode);

        var r = j.Command(new OperatorCommand { Type = CommandType.ManualGreenRequest, Direction = Direction.North, OperatorId = "op" }, clk.Now);
        Assert.False(r.Accepted);

        Assert.True(j.Command(new OperatorCommand { Type = CommandType.ReturnToAutomatic, OperatorId = "op" }, clk.Now).Accepted);
        Assert.Equal(Mode.Automatic, j.S.Mode);
        Sim.Run(j, clk, 5);
        Assert.Equal(Signal.Green, j.S.Actual.NorthSouth);
    }

    [Fact]
    public void Emergency_beats_manual_in_both_orders()
    {
        var (j, clk) = NewJunction();
        Sim.Run(j, clk, 3);
        Assert.True(j.Command(new OperatorCommand { Type = CommandType.ManualGreenRequest, Direction = Direction.North, OperatorId = "op1" }, clk.Now).Accepted);
        Assert.Equal(Mode.Manual, j.S.Mode);

        // another operator is locked out
        Assert.Equal("LOCKED_BY_OTHER_OPERATOR",
            j.Command(new OperatorCommand { Type = CommandType.ManualGreenRequest, Direction = Direction.East, OperatorId = "op2" }, clk.Now).Code);

        // emergency during manual cancels manual
        j.Ingest(Sim.Ev("e1", "amb", VehicleType.Emergency, EventType.VehicleArrived, Direction.West, 1, clk.Now), clk.Now);
        Assert.Equal(Mode.Emergency, j.S.Mode);
        Assert.Null(j.S.ManualOperator);

        // manual during emergency is rejected
        Assert.Equal("EMERGENCY_ACTIVE",
            j.Command(new OperatorCommand { Type = CommandType.ManualGreenRequest, Direction = Direction.North, OperatorId = "op1" }, clk.Now).Code);
    }

    [Fact]
    public void Manual_override_expires_back_to_automatic()
    {
        var (j, clk) = NewJunction();
        Sim.Run(j, clk, 3);
        j.Command(new OperatorCommand { Type = CommandType.ManualGreenRequest, Direction = Direction.East, OperatorId = "op", DurationSeconds = 15 }, clk.Now);
        Sim.Run(j, clk, 14);
        Assert.Equal(Mode.Manual, j.S.Mode);
        Sim.Run(j, clk, 2);
        Assert.Equal(Mode.Automatic, j.S.Mode);
    }

    [Fact]
    public void Starved_axis_is_eventually_served_despite_heavy_opposing_queue()
    {
        var (j, clk) = NewJunction();
        for (var i = 0; i < 10; i++)
            j.Ingest(Sim.Ev("n" + i, "nv" + i, VehicleType.Truck, EventType.VehicleArrived, Direction.North, 1, clk.Now), clk.Now);
        j.Ingest(Sim.Ev("w1", "wv1", VehicleType.EmployeeVehicle, EventType.VehicleArrived, Direction.West, 1, clk.Now), clk.Now);

        var eastWestServed = false;
        Sim.Run(j, clk, 60, each: _ => { if (j.S.Actual.EastWest == Signal.Green) eastWestServed = true; });
        Assert.True(eastWestServed);
    }

    [Fact]
    public void Restart_mid_transition_assumes_worst_case_and_walks_through_yellow()
    {
        var (j, clk) = NewJunction();
        Sim.Run(j, clk, 2.1, ack: false);                 // GREEN command in flight, never ACKed
        Assert.Equal(Step.Green, j.S.Pending.Step);

        var json = StateSerializer.Serialize(j.S);        // "process is killed here"
        var restored = new Junction(StateSerializer.Deserialize(json));
        restored.Recover(clk.Now);

        Assert.False(restored.S.ActualKnown);
        Assert.Equal(Step.Yellow, restored.S.Pending.Step);   // never jumps straight GREEN -> ALL_RED
        Assert.Equal(Signal.Yellow, restored.S.Desired.NorthSouth);
    }

    [Fact]
    public void Queues_survive_a_snapshot_round_trip()
    {
        var (j, clk) = NewJunction();
        j.Ingest(Sim.Ev("e1", "v1", VehicleType.Truck, EventType.VehicleArrived, Direction.South, 1, clk.Now), clk.Now);
        var restored = new Junction(StateSerializer.Deserialize(StateSerializer.Serialize(j.S)));
        Assert.Equal(1, restored.QueueCount(Direction.South));
        Assert.Equal(TelemetryResult.Duplicate, restored.Ingest(Sim.Ev("e1", "v1", VehicleType.Truck, EventType.VehicleArrived, Direction.South, 1, clk.Now), clk.Now).Result);
    }
}
