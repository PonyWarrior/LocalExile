namespace GameServer.Modules.Ultimatum;

/// <summary>Round progress on the instance clock; leaving a circle pauses rather than erases its capture.</summary>
public sealed class UltimatumObjective
{
    public enum Kind { Exterminate, Survival, Defense, Conquer }
    public sealed record Circle(int X, int Y, double Seconds = 0);
    public sealed record Snapshot(Kind Kind, double Target, double Elapsed, int Kills,
        uint AltarLife, uint AltarMaximum, double CircleRadius, Circle[] Circles);
    public Snapshot State { get; private set; }
    public bool Ready => State.Kind switch
    {
        Kind.Survival => State.Elapsed >= State.Target,
        Kind.Conquer => State.Circles.Length > 0 && State.Circles.All(c => c.Seconds >= State.Target),
        Kind.Defense => State.AltarLife > 0 && State.Kills >= State.Target,
        _ => State.Kills >= State.Target,
    };
    /// <summary>How much of the round is done, 0 to 1. A circle partly taken counts for its part.</summary>
    public double Fraction => Math.Clamp(State.Kind switch
    {
        Kind.Survival => State.Elapsed / State.Target,
        Kind.Conquer => State.Circles.Length == 0 ? 0 : State.Circles.Sum(c => c.Seconds) / (State.Target * State.Circles.Length),
        _ => State.Kills / State.Target,
    }, 0, 1);
    public bool Destroyed => State.Kind == Kind.Defense && State.AltarLife == 0;
    /// <summary>Waves keep coming: all of them, until a kill round has sent out every monster it asks for.</summary>
    public bool Replenishes => true;
    public int Unsent(int living) => State.Kind != Kind.Exterminate ? int.MaxValue
        : Math.Max(0, (int)Math.Min(int.MaxValue, State.Target) - State.Kills - living);
    public int Captured => State.Circles.Count(c => c.Seconds >= State.Target);

    public UltimatumObjective(Kind kind, double target, uint altarLife = 0, double circleRadius = 0, Circle[]? circles = null)
        => State = new(kind, Math.Max(1, target), 0, 0, altarLife, altarLife, circleRadius, circles?.ToArray() ?? []);

    public void Kill() => State = State with { Kills = State.Kills + 1 };

    public void Advance(double seconds, int x, int y) => Advance(seconds, [(x, y)]);

    public void Advance(double seconds, IEnumerable<(int X, int Y)> positions)
    {
        if (!double.IsFinite(seconds) || seconds <= 0) return;
        if (State.Kind == Kind.Survival) State = State with { Elapsed = Math.Min(State.Target, State.Elapsed + seconds) };
        if (State.Kind != Kind.Conquer) return;
        var present = positions.ToArray();
        var circles = State.Circles.ToArray();
        for (int i = 0; i < circles.Length; i++)
        {
            var c = circles[i];
            if (present.Any(p => ((double)p.X - c.X) * (p.X - c.X) + ((double)p.Y - c.Y) * (p.Y - c.Y)
                <= State.CircleRadius * State.CircleRadius))
                circles[i] = c with { Seconds = Math.Min(State.Target, c.Seconds + seconds) };
        }
        State = State with { Circles = circles };
    }

    public void Damage(uint damage) => State = State with { AltarLife = State.AltarLife - Math.Min(damage, State.AltarLife) };

    public static UltimatumObjective? Restore(Snapshot s)
    {
        if (!Enum.IsDefined(s.Kind) || !double.IsFinite(s.Target) || s.Target is < 1 or > 3600
            || !double.IsFinite(s.Elapsed) || s.Elapsed < 0 || s.Elapsed > s.Target || s.Kills < 0
            || s.AltarLife > s.AltarMaximum || s.Circles is null || s.Circles.Length > 8
            || !double.IsFinite(s.CircleRadius) || s.CircleRadius is < 0 or > 100
            || s.Kind == Kind.Defense && s.AltarMaximum == 0
            || s.Kind == Kind.Conquer && (s.Circles.Length == 0 || s.CircleRadius <= 0)
            || s.Circles.Any(c => c is null || !double.IsFinite(c.Seconds) || c.Seconds < 0 || c.Seconds > s.Target)) return null;
        return new(s.Kind, s.Target) { State = s with { Circles = s.Circles.ToArray() } };
    }
}
