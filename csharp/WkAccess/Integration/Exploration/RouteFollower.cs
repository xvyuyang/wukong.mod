using System;
using WkAccess.Core.Input;
using WkAccess.Core.Navigation;

namespace WkAccess.Core.Exploration;

public enum RouteCue { None, Left, Right, Bridge, AdjustLeft, AdjustRight, StairsUp, StairsDown, Fork,
    Jump, Drop, Slide, Squeeze, Lift, Breakable, CheckStand, LeaveBridge }

// Tracks adjacent segments only. A nearby later segment may be on the far side of a railing.
public sealed class RouteFollower
{
    private readonly RouteResult _path;
    private readonly double[] _remaining;
    private readonly int[] _corner;
    private bool _guidingBend;
    public WorldPoint? NextSample { get; private set; }
    internal int CurrentPoint => _index;
    internal bool SameStep(RouteFollower other) => ReferenceEquals(_path, other._path) &&
        _index == other._index && State == RouteProgress.OnRoute && !Replan && !UnsafeStep && !_guidingBend;
    internal bool PlainWalk => !_guidingBend && !_path.HasRisk && !Replan &&
        _index < _path.Segments.Count && WalkSimulation.Supported(_path.Segments[_index]);
    internal WorldPoint PointAt(int index) => _path.Points[index];

    // Aiming at the nearest 30 cm sample amplifies small lateral errors. Look
    // ahead within the same clear run, without advancing or crossing a turn.
    internal void AimAlongRun(WorldPoint feet, Func<WorldPoint, bool> clear, bool manualWalk = false)
    {
        if (State != RouteProgress.OnRoute || Replan || _guidingBend || NextSample is not WorldPoint next ||
            _path.Segments[_index] != Passage.Walk || next.DistanceTo(_path.Points[_index+1]) > .001)
            return;
        // W follows control yaw. A far direction point stabilizes yaw, but it
        // must never be used as clearance to move that far or to skip a bend.
        int ahead = manualWalk ? AheadIndex(feet) : _index + 1;
        if (ahead > _index + 1)
        {
            var aim = _path.Points[ahead];
            double distance = feet.DistanceTo(aim);
            if (distance > LiveReach)
            {
                double scale = .85 / distance;
                var step = new WorldPoint(feet.X + (aim.X - feet.X) * scale,
                    feet.Y + (aim.Y - feet.Y) * scale, feet.Z + (aim.Z - feet.Z) * scale);
                if (Math.Abs(step.Z - feet.Z) <= .35 && clear(step)) NextSample = step;
                return;
            }
        }
        int last = _index+1;
        for (int i = last+1; i <= _corner[_index] && i <= _index+8; ++i)
        {
            var p = _path.Points[i];
            if (feet.DistanceTo(p) > LiveReach || Math.Abs(feet.Z-p.Z) > .35 ||
                !WalkSimulation.AcceptsStep(_path.Points[i-1],p,Passage.Walk)) break;
            last = i;
        }
        if (last > _index+1 && clear(_path.Points[last])) NextSample = _path.Points[last];
    }

    // Project forward only on this straight walk. Do not match a nearby
    // parallel corridor, a return leg, a staircase or a different floor.
    private int AheadIndex(WorldPoint feet)
    {
        int last = _index + 1;
        WorldPoint a = _path.Points[_index], b = _path.Points[last];
        double length = a.HorizontalTo(b);
        if (!(length > 0)) return last;
        double along = ((feet.X-a.X)*(b.X-a.X) + (feet.Y-a.Y)*(b.Y-a.Y)) / length;
        // Just over two turning radii at 6 m/s and 240 degrees/s.
        double limit = along + 3;
        for (int i = last + 1; i <= _corner[_index] && i <= _index + 32; ++i)
        {
            var p = _path.Points[i];
            if (a.HorizontalTo(p) > limit || Math.Abs(feet.Z-p.Z) > .65 ||
                !WalkSimulation.AcceptsStep(_path.Points[i-1],p,Passage.Walk)) break;
            if (feet.DistanceTo(p) <= SearchDrift) last = i;
        }
        return last;
    }
    private const double ArrivalRadius = .38;
    internal const double LiveReach = 1;
    internal const double SearchDrift = 6;
    private int _index, _passageStart, _spokenIndex = -1;
    private int _checkedIndex = -1, _lastBridgeExit = -1;
    private int _retriedIndex = -1;
    private long? _retestAt;
    private long _checkedAt;
    private WorldPoint _checkedFeet, _lastFeet;
    private double _sweep;
    internal bool Circling { get; private set; }
    public bool UnsafeStep { get; private set; }
    private RouteCue _spoken;
    public WorldPoint? Next { get; private set; }
    public double? ToNext { get; private set; }
    public double? Remaining { get; private set; }
    public WorldPoint? JumpLanding => !Replan && _index<_path.Segments.Count && _path.Segments[_index]==Passage.Jump ?
        _path.Points[_index+1] : null;
    private int UpcomingJump()
    {
        if (Replan) return -1;
        if (JumpLanding.HasValue) return _index;
        if (Remaining is not double length) return -1;
        for (int i = _index; i < _path.Segments.Count; ++i)
        {
            if (length - _remaining[i] > 4) break;
            if (Manual(_path.Segments[i])) return _path.Segments[i] == Passage.Jump ? i : -1;
        }
        return -1;
    }
    public double? ToJump
    {
        get
        {
            int i = UpcomingJump();
            return i > _index && Remaining is double length ? Math.Max(0, length - _remaining[i]) : null;
        }
    }

    // Only an edge on the planned crossing can keep manual guidance alive. Never use
    // this to authorize movement, suppress an edge warning or infer a valid landing.
    internal bool OnPlannedGap(WorldPoint feet, WorldPoint edge)
    {
        int i = UpcomingJump();
        if (i < 0 || !feet.Valid || !edge.Valid) return false;
        var start = _path.Points[i];
        var end = _path.Points[i + 1];
        double length = start.HorizontalTo(end);
        if (!(length > 0) || feet.BearingTo(end, 0) is not double yaw ||
            feet.BearingTo(edge, yaw) is not double direction || Math.Abs(direction) > 8) return false;
        double dx = (end.X - start.X) / length, dy = (end.Y - start.Y) / length;
        double along = (edge.X - start.X) * dx + (edge.Y - start.Y) * dy;
        double across = (edge.X - start.X) * dy - (edge.Y - start.Y) * dx;
        return along > 0 && along < length && Math.Abs(across) <= .10 &&
            Math.Abs(edge.Z - start.Z) <= .35;
    }
    public double Total => _remaining.Length==0 ? 0 : _remaining[0];
    public RouteCue Cue { get; private set; }
    public bool ApproachingTurn { get; private set; }
    public Grade Grade { get; private set; }
    public bool Replan { get; private set; }
    public RouteProgress State { get; private set; }

    // A transient loss of the floor invalidates the cue, not the route identity.
    // Never resume from the cached clearance result, even at the same position.
    internal void Suspend()
    {
        _guidingBend = false;
        _sweep = 0;
        _checkedIndex = -1;
        Next = NextSample = null;
        Remaining = ToNext = null;
        State = RouteProgress.Unknown;
        Cue = RouteCue.None;
        ApproachingTurn = false;
        Grade = Grade.Unknown;
    }

    // A confirmed capsule/riser contact can depend on where the current
    // stride sampled the slope. Withhold control for one frame and test the
    // exact blocked point before ProjectWalk can advance past it.
    internal bool DeferContact(long now, WalkBlock block)
    {
        if (now < 0 || !Replan || !UnsafeStep || !WalkRepair.CanRetry(true, block) ||
            _retriedIndex == _index || _index >= _path.Segments.Count ||
            !WalkSimulation.Supported(_path.Segments[_index])) return false;
        _retriedIndex = _index;
        _retestAt = now;
        Suspend();
        return true;
    }

    public RouteFollower(RouteResult path)
    {
        _path = path;
        var p = path.Points;
        _remaining = new double[p.Count];
        _corner = new int[p.Count];
        for (int i = p.Count - 2; i >= 0; --i)
        {
            _remaining[i] = p[i].DistanceTo(p[i + 1]) + _remaining[i + 1];
            _corner[i] = i + 1;
            if (i + 2 < p.Count && path.Segments[i] == path.Segments[i + 1] &&
                p[i].BearingTo(p[i + 1], 0) is double yaw &&
                p[i + 1].BearingTo(p[i + 2], yaw) is double bend && Math.Abs(bend) < 2 &&
                p[i].BearingTo(p[_corner[i + 1]], yaw) is double total && Math.Abs(total) < 2)
                _corner[i] = _corner[i + 1];
        }
    }

    // The caller must independently check the correct target and its current usable state.
    public RouteProgress Update(WorldPoint feet, bool atCorrectStand, bool stillValid = true,
        long now = 0, Func<WorldPoint, bool>? checkAhead = null,
        Func<WorldPoint, WorldPoint?>? reconnect = null,
        Func<WorldPoint, WorldPoint, bool>? checkBend = null)
    {
        // A shrine handoff may take another frame. Recheck the stand until the observer accepts it.
        _guidingBend = false;
        Cue = RouteCue.None;
        ApproachingTurn = false;
        Next = NextSample = null;
        Remaining = ToNext = null;
        Grade = Grade.Unknown;
        var p = _path.Points;
        if (_retestAt is long held)
        {
            _retestAt = null;
            if (stillValid && now > held && now - held <= 100 && feet.Valid &&
                feet.DistanceTo(_lastFeet) <= .65 && _index == _retriedIndex &&
                feet.DistanceTo(p[_index+1]) <= LiveReach && checkAhead != null && checkAhead(p[_index+1]))
            {
                Replan = UnsafeStep = false;
                _checkedAt = now;
                _checkedFeet = feet;
                _checkedIndex = _index;
            }
        }
        if (Replan || !stillValid || !feet.Valid || p.Count == 0)
        {
            Replan = true;
            return State = RouteProgress.Unknown;
        }
        int last = p.Count - 1;
        int previous = _index;
        var priorFeet = _lastFeet;
        bool moved = State == RouteProgress.OnRoute && feet.DistanceTo(priorFeet) > .001;
        _lastFeet = feet;
        ProjectWalk(feet, checkAhead != null && reconnect != null);
        if (moved && previous == _index && reconnect != null && checkAhead != null)
            RecoverWalkExit(feet, checkAhead);
        while (_index < last)
        {
            if (!ReachedSample(feet, last, atCorrectStand))
            {
                // The player may round a corner slightly outside the sample tolerance.
                // Require the previously approached corner and the next step to be
                // reachable from these feet. WalkSimulation checks both in Sample.
                if (_index != previous || !moved ||
                    _index + 1 >= last || _corner[_index] != _index + 1 ||
                    _path.Segments[_index] != Passage.Walk || _path.Segments[_index + 1] != Passage.Walk ||
                    feet.DistanceTo(p[_index + 1]) > ArrivalRadius ||
                    Math.Abs(feet.Z - p[_index + 1].Z) > .2) break;
                if (checkAhead != null && !checkAhead(p[_index + 1]))
                {
                    UnsafeStep = Replan = true;
                    return State = RouteProgress.Unknown;
                }
            }
            if (Manual(_path.Segments[_index])) { Replan = true; return State = RouteProgress.Unknown; }
            ++_index;
            if (_index < last && _path.Segments[_index] != _path.Segments[_index - 1])
                _passageStart = _index;
        }
        if (_index == last)
        {
            if (feet.DistanceTo(p[last]) <= ArrivalRadius && atCorrectStand)
            {
                Remaining = 0;
                return State = RouteProgress.VerifiedArrival;
            }
            if (feet.DistanceTo(p[last]) <= ArrivalRadius) Suggest(RouteCue.CheckStand);
            Replan = true;
            return State = RouteProgress.Unknown;
        }
        WorldPoint a = p[_index], b = p[_index + 1];
        // Accumulate signed travel around one unpassed point, not controller yaw.
        // Ordinary turns and changes of direction cancel or reset this measurement.
        if (previous != _index || State != RouteProgress.OnRoute || reconnect == null ||
            _path.Segments[_index] != Passage.Walk || feet.HorizontalTo(b) < .2 ||
            priorFeet.HorizontalTo(b) < .2 || priorFeet.DistanceTo(feet) > LiveReach)
            _sweep = 0;
        else if (b.BearingTo(priorFeet, 0) is double prior && b.BearingTo(feet, prior) is double change)
        {
            _sweep += change;
            if (Math.Abs(_sweep) >= 300)
            {
                Circling = Replan = true;
                return State = RouteProgress.Unknown;
            }
        }
        double dx = b.X - a.X, dy = b.Y - a.Y, dz = b.Z - a.Z;
        double dot = (feet.X - a.X) * dx + (feet.Y - a.Y) * dy + (feet.Z - a.Z) * dz;
        double t = Math.Max(0, Math.Min(1, dot / (dx * dx + dy * dy + dz * dz)));
        var projection = new WorldPoint(a.X + t * dx, a.Y + t * dy, a.Z + t * dz);
        double miss = projection.DistanceTo(feet);
        var kind = _path.Segments[_index];
        // A spoken route can finish planning while the player is already walking.
        // Prefer the forward point on this same run over turning back to the
        // first old sample. Validate the entire connector before using it.
        // This callback is never offered to the automatic movement controller.
        double gap = feet.DistanceTo(b);
        if (gap > LiveReach && gap <= SearchDrift && kind == Passage.Walk &&
            Math.Abs(feet.Z - b.Z) <= 1.5 && checkAhead != null && reconnect != null &&
            ReconnectProgress(feet, checkAhead, reconnect, false) is RouteProgress connected)
            return State = connected;
        if (miss > (kind == Passage.Bridge ? .7 : 1.25) || Math.Abs(feet.Z - projection.Z) > .65)
        {
            Replan = true;
            return State = miss >= 2 ? RouteProgress.ClearlyOffRoute : RouteProgress.Unknown;
        }
        if (Manual(kind))
        {
            Suggest(Describe(kind, dz));
            return State = RouteProgress.Unknown;
        }

        // A different sample needs fresh support and clearance before even a turn announcement.
        if (checkAhead == null) _checkedIndex = -1;
        else if (feet.DistanceTo(b) > LiveReach)
        {
            // The local probe cannot reach this point. No collision was observed.
            Replan = true;
            return State = RouteProgress.Unknown;
        }
        else if (_checkedIndex != _index || _checkedFeet.DistanceTo(feet) > .03 || now < _checkedAt || now - _checkedAt >= 100)
        {
            if (!checkAhead(b))
            {
                // Arrival tolerance can cut a corner. Only a manual guide may
                // return to the point just advanced, with both legs rechecked.
                if (reconnect != null && checkBend != null && TryBend(feet, previous, checkBend))
                    return State = RouteProgress.OnRoute;
                // A nearby sample can be almost sideways to a running player.
                // Try a different, fully measured approach on this straight run.
                // Do not skip a corner, advance the index or retry a blocked line.
                double lateral = Math.Abs(dx * (feet.Y - a.Y) - dy * (feet.X - a.X));
                if (reconnect != null && kind == Passage.Walk && t < 1 && dot >= 0 &&
                    lateral > .2 * a.HorizontalTo(b) && miss <= .85 && Math.Abs(feet.Z - projection.Z) <= .28 &&
                    ReconnectProgress(feet, checkAhead, reconnect, true) is RouteProgress alternate)
                    return State = alternate;
                UnsafeStep = true;
                Replan = true;
                return State = RouteProgress.Unknown;
            }
            _checkedAt = now;
            _checkedFeet = feet;
            _checkedIndex = _index;
        }

        int turn = _corner[_index];
        NextSample = b;
        Next = p[turn];
        Remaining = feet.DistanceTo(b) + _remaining[_index + 1];
        ToNext = Remaining - _remaining[turn];
        bool stairs = kind == Passage.Stairs;
        if (kind == Passage.Bridge)
        {
            double cross = dx * (feet.Y - a.Y) - dy * (feet.X - a.X);
            if (miss > .2 && Math.Abs(cross) > .01)
                Suggest(cross > 0 ? RouteCue.AdjustLeft : RouteCue.AdjustRight, _passageStart);
            else Suggest(RouteCue.Bridge, _passageStart);
        }
        else if (kind != Passage.Walk) Suggest(Describe(kind, dz), stairs ? _passageStart : _index);
        else if (_passageStart > 0 && _lastBridgeExit != _passageStart &&
            _path.Segments[_passageStart-1] == Passage.Bridge)
        {
            _lastBridgeExit = _passageStart;
            Suggest(RouteCue.LeaveBridge, _passageStart);
        }
        else if (turn < last && ToNext <= 3)
        {
            var after = _path.Segments[turn];
            stairs = after == Passage.Stairs;
            var c = p[turn + 1];
            if (after != Passage.Walk) Suggest(Describe(after, c.Z - p[turn].Z), turn);
            else if (TurnAt(_index, turn) is RouteCue direction)
            {
                ApproachingTurn = true;
                Suggest(direction, turn);
            }
        }
        if (!stairs)
        {
            var grade = new GroundProfile(projection);
            for (int i = _index; i < last && !Manual(_path.Segments[i]) && _path.Segments[i] != Passage.Stairs; ++i)
                if (!grade.Append(p[i + 1])) break;
            Grade = grade.Result;
        }
        return State = RouteProgress.OnRoute;
    }

    private RouteProgress? ReconnectProgress(WorldPoint feet, Func<WorldPoint, bool> checkAhead,
        Func<WorldPoint, WorldPoint?> reconnect, bool adjacentBlocked)
    {
        int ahead = AheadIndex(feet);
        if (adjacentBlocked && ahead == _index + 1) return null;
        WorldPoint? candidate = reconnect(_path.Points[ahead]);
        if (candidate == null && !adjacentBlocked && ahead != _index + 1)
        {
            ahead = _index + 1;
            candidate = reconnect(_path.Points[ahead]);
        }
        var anchor = _path.Points[ahead];
        if (candidate is not WorldPoint link || !link.Valid || feet.DistanceTo(link) > LiveReach ||
            !(link.DistanceTo(anchor) < feet.DistanceTo(anchor))) return null;
        _checkedIndex = -1;
        if (!checkAhead(link))
        {
            Replan = UnsafeStep = true;
            return RouteProgress.Unknown;
        }
        NextSample = link;
        Next = anchor;
        ToNext = feet.DistanceTo(link) + link.DistanceTo(anchor);
        Remaining = ToNext + _remaining[ahead];
        Grade = Grade.Unknown;
        return RouteProgress.OnRoute;
    }

    private bool TryBend(WorldPoint feet, int previous, Func<WorldPoint, WorldPoint, bool> checkBend)
    {
        if (_index != previous + 1 || _path.Segments[previous] != Passage.Walk ||
            _path.Segments[_index] != Passage.Walk) return false;
        var origin = _path.Points[previous];
        var via = _path.Points[_index];
        var next = _path.Points[_index + 1];
        double distance = feet.DistanceTo(via);
        if (distance > ArrivalRadius || !WalkSimulation.AcceptsStep(feet, via, Passage.Walk) ||
            !WalkSimulation.AcceptsStep(via, next, Passage.Walk)) return false;

        // Do not steer back to a passed point or merely subdivide the same
        // rejected line. Two centimetres is the native floor probe tolerance.
        double x = via.X - feet.X, y = via.Y - feet.Y;
        double forward = x * (via.X - origin.X) + y * (via.Y - origin.Y);
        double cross = x * (next.Y - feet.Y) - y * (next.X - feet.X);
        if (forward <= .02 * origin.HorizontalTo(via) ||
            Math.Abs(cross) <= .02 * feet.HorizontalTo(next) || !checkBend(via, next)) return false;

        _index = previous;
        _checkedIndex = -1;
        _guidingBend = true;
        NextSample = Next = via;
        ToNext = distance;
        Remaining = distance + _remaining[_index + 1];
        return true;
    }

    // Project onto the current straight run, never the globally nearest leg. A moving
    // player can pass several samples during a multi-frame search. Only the new,
    // adjacent step gets a cue after live validation. WalkSimulation also checks
    // every crossed sample and retains its own tighter frame displacement limit.
    private void ProjectWalk(WorldPoint feet, bool verifiedManualWalk)
    {
        if (_index >= _path.Segments.Count || _path.Segments[_index] != Passage.Walk) return;
        int end = _corner[_index];
        var p = _path.Points;
        if (end <= _index + 1 || feet.DistanceTo(p[_index]) > SearchDrift) return;
        int start = _index;
        for (int i = start; i < end; ++i)
        {
            if (_remaining[start] - _remaining[i] > SearchDrift) break;
            var a = p[i];
            var b = p[i + 1];
            double dx = b.X - a.X, dy = b.Y - a.Y;
            double length2 = dx * dx + dy * dy;
            if (!(length2 > 0) || !WalkSimulation.AcceptsStep(a, b, Passage.Walk)) break;
            double t = ((feet.X - a.X) * dx + (feet.Y - a.Y) * dy) / length2;
            if (t >= 1 && i + 1 < end) continue;
            if (t < 0 || t > 1) break;
            var projected = new WorldPoint(a.X + t * dx, a.Y + t * dy, a.Z + t * (b.Z - a.Z));
            if (feet.HorizontalTo(projected) <= (verifiedManualWalk ? .85 : .65) &&
                Math.Abs(feet.Z - projected.Z) <= .28)
                _index = i;
            break;
        }
    }

    // A manual runner can already be on the exit of a tight turn. Only accept
    // the first metre of that adjacent run, on the same floor, with a clear
    // link to the corner and a clear forward step. Never cut through a barrier.
    private void RecoverWalkExit(WorldPoint feet, Func<WorldPoint,bool> clear)
    {
        int via = _index + 1;
        if (via >= _path.Segments.Count || _corner[_index] != via ||
            _path.Segments[_index] != Passage.Walk || _path.Segments[via] != Passage.Walk) return;
        var p = _path.Points;
        var corner = p[via];
        double gap = feet.DistanceTo(corner);
        if (gap <= ArrivalRadius || gap > LiveReach || Math.Abs(feet.Z-corner.Z) > .2 ||
            p[_index].BearingTo(corner,0) is not double yaw ||
            corner.BearingTo(p[via+1],yaw) is not double turn || Math.Abs(turn) is < 40 or > 100) return;
        for (int i = via; i < _corner[via] && i < via + 8; ++i)
        {
            var start = p[i];
            var end = p[i+1];
            if (!WalkSimulation.AcceptsStep(start,end,Passage.Walk) ||
                corner.DistanceTo(start) > LiveReach) return;
            double dx = end.X-start.X, dy = end.Y-start.Y;
            double t = ((feet.X-start.X)*dx + (feet.Y-start.Y)*dy)/(dx*dx+dy*dy);
            if (t >= 1) continue;
            if (!(t >= 0)) return;
            var projected = new WorldPoint(start.X+t*dx,start.Y+t*dy,start.Z+t*(end.Z-start.Z));
            if (feet.DistanceTo(projected) <= .28 && feet.DistanceTo(end) <= LiveReach &&
                clear(corner) && clear(end)) _index = i;
            return;
        }
    }

    private bool ReachedSample(WorldPoint feet, int last, bool atCorrectStand)
    {
        var a = _path.Points[_index];
        var b = _path.Points[_index + 1];
        double miss = feet.DistanceTo(b);
        // A candidate may be only one step inside interaction range. Until the game
        // confirms that stand, keep guiding to within the native query's 2 cm drift.
        if (_index + 1 == last) return miss <= (atCorrectStand ? ArrivalRadius : .02);
        const double tolerance = .28;
        if (miss <= tolerance) return true;
        // A frame may miss a dense sample. Only advance along the same straight run, within
        // the one-metre local recheck range and the ordinary 3D tolerance of the extended line.
        if (miss > 1 || _index + 1 >= _corner[_index]) return false;
        double dx = b.X - a.X, dy = b.Y - a.Y, dz = b.Z - a.Z;
        double past = (feet.X - b.X) * dx + (feet.Y - b.Y) * dy + (feet.Z - b.Z) * dz;
        return past > 0 && miss * miss - past * past / (dx * dx + dy * dy + dz * dz) <= tolerance * tolerance;
    }

    private RouteCue? TurnAt(int start, int corner)
    {
        var points = _path.Points;
        if (points[start].BearingTo(points[start + 1], 0) is not double yaw ||
            points[corner].BearingTo(points[corner + 1], yaw) is not double bend || Math.Abs(bend) < 40) return null;
        return bend < 0 ? RouteCue.Left : RouteCue.Right;
    }

    // Only a deliberate query looks past the next guide point. A manual passage ends
    // the current walking instructions because its landing needs a new route check.
    internal (RouteCue Cue, double Distance)? NextTurn()
    {
        if (State != RouteProgress.OnRoute || Remaining is not double metres) return null;
        for (int i = _index; i < _path.Segments.Count; i = _corner[i])
        {
            int at = _corner[i];
            if (at >= _path.Segments.Count || Manual(_path.Segments[i])) break;
            if (_path.Segments[i] == Passage.Walk && _path.Segments[at] == Passage.Walk &&
                TurnAt(i, at) is RouteCue direction)
                return (direction, metres - _remaining[at]);
        }
        return null;
    }

    private static bool Manual(Passage kind) => kind >= Passage.Jump;
    private static RouteCue Describe(Passage kind, double dz) => kind switch
    {
        Passage.Stairs when dz > 0 => RouteCue.StairsUp,
        Passage.Stairs when dz < 0 => RouteCue.StairsDown,
        Passage.Bridge => RouteCue.Bridge,
        Passage.Fork => RouteCue.Fork,
        Passage.Jump => RouteCue.Jump,
        Passage.Drop => RouteCue.Drop,
        Passage.Slide => RouteCue.Slide,
        Passage.Squeeze => RouteCue.Squeeze,
        Passage.Lift => RouteCue.Lift,
        Passage.Breakable => RouteCue.Breakable,
        _ => RouteCue.None
    };

    private void Suggest(RouteCue cue, int? at = null)
    {
        if (cue == RouteCue.None) return;
        int index = at ?? _index;
        if (_spokenIndex == index && _spoken == cue) return;
        _spoken = Cue = cue;
        _spokenIndex = index;
    }
}
