using System;
using System.Diagnostics;
using WkAccess.Core.Exploration;
using WkAccess.Core.Navigation;
using WkAccess.Core.Runtime;

namespace WkAccess.Exploration;

/// <summary>Only the game thread touches native paths. Give navigation priority over background ordering.</summary>
internal sealed class WalkPathQuery
{
    private readonly WorldTargetReader _world;
    private readonly RuntimeDiagnostics _errors;
    private readonly NearbyTargets _targets;
    private readonly SurfaceMap? _map;
    private NativeWalkQuery? _work;
    private NearbyRouteRequest _request;
    private bool _following;
    private RouteRetry _retry;
    private long _startedAt, _spent, _peak;
    private int _frames;
    private long _previewAfter;
    private NearbyRouteRequest _path;
    private double? _range;
    public RouteFollower? Follower { get; private set; }
    public RouteResult? CurrentPath { get; private set; }
    public bool Failed { get; private set; }
    public bool OriginMoved { get; private set; }
    internal WorldPoint? BlockedThisStep { get; private set; }
    internal void InteractionSelected(NearbyId goal)
    {
        if (Failed) _retry.Selected(goal);
    }
    public bool Checking(NearbyTarget target) => _work != null && _following &&
        _request.Id == target.Id && _targets.IsPending(_request);
    private string? _lastNote;
    private long _nextDiagnostic;
    private bool _lastWasBraking;
    internal void TraceChange(long now, string reason, RouteFollower? path = null, WorldPoint? feet = null,
        bool braking = false)
    {
        // A one-frame release and a later loss of the route are separate events.
        if (now < _nextDiagnostic && (braking || !_lastWasBraking)) return;
        _lastWasBraking = braking;
        _nextDiagnostic = now + 1000;
        if (path != null && feet is WorldPoint point && CurrentPath is { } route &&
            path.CurrentPoint + 1 < route.Points.Count)
        {
            var here = route.Points[path.CurrentPoint];
            var next = route.Points[path.CurrentPoint + 1];
            reason += $"，第{path.CurrentPoint + 1}段，距下点{point.DistanceTo(next):0.00}米，高差{next.Z - point.Z:0.00}米";
            reason += $"，脚下({point.X:F2},{point.Y:F2},{point.Z:F2})，相邻点({here.X:F2},{here.Y:F2},{here.Z:F2})→({next.X:F2},{next.Y:F2},{next.Z:F2})";
        }
        global::WkAccess.A11y.A11yLog.Info("[路线跟随] " + reason);
    }
    private string Timing(NativeWalkQuery query)
    {
        double ms = 1000d / Stopwatch.Frequency;
        return $"，查询{(Stopwatch.GetTimestamp()-_startedAt)*ms:0.#}毫秒/{_frames}帧，逐帧计算合计{_spent*ms:0.##}毫秒，峰值{_peak*ms:0.##}毫秒，原生候选{query.NativeAttempts}";
    }
    private void Note(string message, NativeWalkQuery? query = null)
    {
        if (message==_lastNote) return;
        _lastNote=message;
        global::WkAccess.A11y.A11yLog.Info("[路线核实] "+message+(query == null ? "" : Timing(query) + query.RejectedPaths));
    }

    public WalkPathQuery(WorldTargetReader world, RuntimeDiagnostics errors, SurfaceMap? map)
    {
        _world = world;
        _errors = errors;
        _targets = world.Targets;
        _map = map;
    }

    public void Invalidate(bool keepRetry = false)
    {
        if (Follower != null) _targets.WithdrawProgress(_path);
        Follower = null;
        CurrentPath = null;
        Failed = false;
        OriginMoved = false;
        if (!keepRetry) _retry = default;
        if (_work != null) _targets.CancelRoute(_request);
        _work = null;
    }

    public bool Tracks(NearbyTarget t) => Follower != null && _path.Id == t.Id;
    public bool Current(NearbyTarget t) => _targets.Following(_path) && Tracks(t) &&
        _path.Position.DistanceTo(t.Position) < .25 && _range == t.InteractionMetres;

    // Called only after confirming the next ground sample for this frame.
    public void ReportProgress(NearbyTarget target)
    {
        if (Current(target) && Follower?.Remaining is double remaining)
            _targets.ReportProgress(_path, remaining);
    }

    private void Start(NearbyRouteRequest request, bool following, NativeWalkQuery? prepared = null)
    {
        _request = request;
        _following = following;
        if (_world.TryGetActor(request.Id, out var actor) && actor != null &&
            _targets.Find(request.Id) is { } item && _targets.IsPending(request))
        {
            // Without a verified radius, do not guess that a nearby location is a usable approach.
            if (item.InteractionMetres is double radius && radius > 0)
            {
                if (prepared != null && prepared.CanResume(actor,request.Position,radius))
                {
                    _work = prepared;
                    global::WkAccess.A11y.A11yLog.Info("[自动寻路] 已核对原点，继续减速期间的候选查询");
                }
                else _work = new NativeWalkQuery(actor, request.Position, radius, _errors, following ? _map : null, following);
                return;
            }
        }
        if (_targets.ApplyRoute(request.Id, RouteDistance.Unknown(request.Revision)) && following)
        {
            Failed = true;
            Note("目标未加载或缺少交互半径");
        }
    }

    public void Tick(long now, bool autoWalk, NativeWalkQuery? prepared)
    {
        BlockedThisStep = null;
        OriginMoved = false;
        // Don't start a second search on every half-metre stride. Allow the selected
        // object to be measured once the character has stopped moving.
        if (_targets.Navigation == null && (_work != null || _targets.Preview != null) &&
            (_world.Pawn is not { IsDestroyed: false } pawn || !(pawn.GetVelocity().Size() <= 15)))
            _previewAfter = now + 350;
        if (_work != null && !_following &&
            (now < _previewAfter || _targets.Preview?.Id != _request.Id))
        {
            _targets.CancelRoute(_request);
            _work = null;
        }
        if (_work != null && !_targets.IsPending(_request))
        {
            if (_following) TraceChange(now, "查询已撤销或目标已更新");
            _work = null;
        }
        var goal = _targets.Navigation;
        if (Follower != null && (goal == null || !Current(goal)))
        {
            TraceChange(now, "当前目标、交互条件或路线版本已变化");
            Invalidate();
        }
        if (goal is { MissingItem: false } && Follower == null && (_work == null || !_following) &&
            _retry.Ready(goal.Id, now, _world.Player, goal.IsInteractable))
        {
            Invalidate();
            _startedAt = Stopwatch.GetTimestamp();
            _peak = _spent = 0;
            _frames = 0;
            _retry.Started(goal.Id, now);
            if (_targets.TakeRoute(goal.Id, true) is { } selected) Start(selected, true, autoWalk ? prepared : null);
            if (Failed) _retry.Failed(now, _world.Player, goal.IsInteractable);
        }
        if (_work == null && now >= _previewAfter && _targets.Preview is { } item &&
            _targets.TakeRoute(item.Id) is { } background) Start(background, false);
        if (_work == null) return;
        var query = _work;
        long start = _following ? Stopwatch.GetTimestamp() : 0;
        bool done = query.Step(_following ? 12 : 5, _following && autoWalk);
        if (_work != query) return;
        if (_following)
        {
            ++_frames;
            long elapsed = Stopwatch.GetTimestamp() - start;
            _spent += elapsed;
            _peak = Math.Max(_peak, elapsed);
        }
        if (!done) return;
        _work = null;
        if (!_targets.IsPending(_request)) return;
        if (_following && query.RestartFromFeet)
        {
            OriginMoved = autoWalk;
            TraceChange(now, (autoWalk ? "查路期间站位变化，撤回旧起点" : "查路期间已走出起点范围，从脚下重算") + Timing(query));
            _targets.CancelRoute(_request);
            // A moving manual guide can start again on the next eligible frame.
            return;
        }
        var result = RoutePlanner.Native(_request.Revision, query.Candidates, query.Survey);
        if (!_targets.ApplyRoute(_request.Id, result.Distance, query.AwaitingSelection) || !_following ||
            goal == null || goal.Id != _request.Id) return;
        if (goal.Route.State == RouteState.Reachable)
        {
            Note($"{goal.Name}，{query.Planner}，总长{result.Distance.WalkingMetres:0.#}米，排除路段{query.Rejections}，含手动动作={result.HasRisk}", query);
            Follower = new RouteFollower(result);
            CurrentPath = result;
            _path = _request;
            _range = goal.InteractionMetres;
        }
        else
        {
            Note(goal.Name+"，"+(query.Failure.Length==0 ? "路线或站位复核失败" : query.Failure), query);
            BlockedThisStep = query.BlockedOrigin;
            Failed = true;
            _retry.Failed(now, _world.Player, goal.IsInteractable);
        }
    }
}
