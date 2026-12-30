using WkAccess.Core.Navigation;

namespace WkAccess.Core.Exploration;

// Retained across replacement paths for this leg only. Record actual rejected
// positions, never every plan or the number of frames spent standing still.
internal struct RouteRepeatGuard
{
    private WorldPoint? _first, _second, _last;
    internal bool Held { get; private set; }

    internal void Progress(WorldPoint feet)
    {
        if (!Held && _last is WorldPoint previous && previous.DistanceTo(feet) > RouteFollower.SearchDrift)
            this = default;
    }

    internal bool Reject(WorldPoint feet, bool circling)
    {
        if (Held) return true;
        Progress(feet);
        // Four failures alternating between two spots, or three at one spot.
        // Measure in 3D so overlapping floors cannot complete a pair.
        if (circling || (_second is WorldPoint b && _last is WorldPoint c &&
            b.DistanceTo(feet) <= .45 && (c.DistanceTo(feet) <= .45 ||
            (_first is WorldPoint a && a.DistanceTo(c) <= .45 && b.DistanceTo(c) >= .8))))
            return Held = true;
        (_first, _second, _last) = (_second, _last, feet);
        return false;
    }
}

// Only an active route owns this state. No timer, scan or actor reference.
internal struct RouteRetry
{
    private NearbyId? _goal;
    private long _since;
    private WorldPoint? _failedAt;
    private bool _failed, _wasUsable;

    internal void Started(NearbyId goal, long now)
    {
        this = default;
        _goal = goal;
        _since = now;
    }

    internal void Failed(long now, WorldPoint? player, bool usable)
    {
        _failed = true;
        _since = now;
        _failedAt = player;
        _wasUsable = usable;
    }

    internal void Selected(NearbyId goal)
    {
        if (_failed && _goal == goal) this = default;
    }

    internal readonly bool Ready(NearbyId goal, long now, WorldPoint? player, bool usable)
    {
        if (_goal != goal || now < _since) return true;
        long elapsed = now - _since;
        // Moving beyond the old query origin or an adjacent segment isn't a path
        // failure. Bound rapid restarts from the START of the previous query.
        if (!_failed) return elapsed >= 100;
        // A real interaction edge may wake one new query. The native selection,
        // level, support, range, cone and line of sight still have to pass.
        if (usable && !_wasUsable) return true;
        if (elapsed >= 900) return true;
        return elapsed >= 300 && _failedAt is WorldPoint from && from.Valid &&
            player is WorldPoint at && at.Valid && from.HorizontalTo(at) >= .5;
    }
}
