using System;
using System.Collections.Generic;
using b1;
using B1UI;
using UnrealEngine.Engine;
using UnrealEngine.NavigationSystem;
using UnrealEngine.Runtime;
using WkAccess.Core.Navigation;
using WkAccess.Core.Exploration;
using WkAccess.Core.Runtime;

namespace WkAccess.Exploration;

/// <summary>
/// One game-thread search. Supply an actor origin and its ordinary approach radius, or an
/// independently verified ground anchor. An empty result is unknown, never proof of a closure.
/// </summary>
internal sealed partial class NativeWalkQuery
{
    // Numerical tolerances in cm. Neither enlarges an interaction's range.
    private const float Drift = 2f, Skin = 2f;
    private readonly AActor? _target;
    private readonly WorldPoint _position;
    private readonly double _radius;
    // Preview only. Never move the pawn to measure the second half of a shrine journey.
    private readonly WorldPoint? _arrivalFloor;
    private readonly RuntimeDiagnostics _errors;
    private readonly NativeWalkCandidates<Walk> _verified = new();
    private readonly List<WorldPoint[]> _results = new();
    private readonly Queue<FVector> _goals = new();
    private Body? _body;
    private Walk? _walk;
    private Goal _goal;
    private FVector _anchorFloor, _navStart;
    private bool _done;
    private readonly SurfaceMap? _map;
    internal readonly Dictionary<WorldPoint[],List<Passage>>? Survey;
    private SurfaceMap.Corridor? _search;
    private readonly List<(FVector Floor,FVector End)> _seats = new();
    private int _nextNative;
    internal int NativeAttempts { get; private set; }
    internal WorldPoint? BlockedOrigin { get; private set; }
    private int _noPath, _partial, _badEndpoints, _expanded;
    private string? _firstRejected;
    internal string RejectedPaths => Failure.Length == 0 || NativeAttempts == 0 ? "" :
        $"，原生无效{_noPath}、不完整{_partial}、端点不符{_badEndpoints}，地图展开{_expanded}，排除{Rejections}" +
        (_firstRejected == null ? "" : "，首次受阻" + _firstRejected);
    private int _manualRetries;
    private bool _planned;
    public string Planner {get;private set;} = "游戏导航";
    public string Failure {get;private set;} = "";
    internal bool RestartFromFeet { get; private set; }
    public int Rejections {get;private set;}
    private bool Fail(string reason) { Failure=reason; return Finish(false); }
    private bool _sampledSurfaces;

    public NativeWalkQuery(AActor? target, WorldPoint position, double radiusMetres, RuntimeDiagnostics errors,
        SurfaceMap? map = null, bool forGuidance = false, WorldPoint? arrivalFloor = null)
    {
        _target = target;
        _arrivalFloor = arrivalFloor;
        _position = position;
        _radius = radiusMetres * 100;
        _errors = errors;
        _map = map;
        if (forGuidance) Survey = new();
    }

    public IReadOnlyList<WorldPoint[]> Candidates => _done ? _results : Array.Empty<WorldPoint[]>();
    internal bool AwaitingSelection { get; private set; }

    internal static bool TryPlayerGround(out WorldPoint ground) => TryGuideFloor(out ground, out _);

    // Local to one Guide call. Do not store the body on the follower: live
    // movement, braking and the next frame each need their own fresh pose.
    internal interface IGuideFloor
    {
        bool Clear(WorldPoint next);
        WorldPoint? Reconnect(WorldPoint next);
        bool CheckBend(WorldPoint via, WorldPoint next);
        string Reason { get; }
        WalkBlock Obstruction { get; }
    }

    internal static bool TryGuideFloor(out WorldPoint ground, out IGuideFloor floor)
    {
        ground = default;
        floor = null!;
        if (!FThreading.IsInGameThread()) return false;
        try
        {
            if (Body.Read() is not { } player) return false;
            ground = Metres(player.Start.Floor);
            floor = player;
            return ground.Valid;
        }
        catch (Exception) { return false; }
    }

    // Revalidate only the next sampled step of an existing route. This never creates a route.
    internal static bool CheckAhead(WorldPoint next) => CheckAhead(next, out _);

    // Return the ground origin from the same collision check, not the centre of the player's capsule.
    internal static bool CheckAhead(WorldPoint next, out WorldPoint feet) => CheckAhead(next, out feet, out _, out _);

    internal static bool CheckAhead(WorldPoint next, out WorldPoint feet, out string reason, out WalkBlock obstruction)
        => CheckAhead(null, next, out feet, out reason, out obstruction);

    private static bool CheckAhead(Body? frame, WorldPoint next, out WorldPoint feet, out string reason, out WalkBlock obstruction)
    {
        feet = default;
        obstruction = WalkBlock.None;
        reason = "引导点或线程无效";
        if (!next.Valid || !FThreading.IsInGameThread()) return false;
        try
        {
            reason = "脚下支撑或角色碰撞未确认";
            if ((frame ?? Body.Read()) is not { } body || body.World.IsDestroyed || body.Player.IsDestroyed) return false;
            reason = "导航网格更新中";
            if (UNavigationSystemV1.IsNavigationBeingBuiltOrLocked(body.World)) return false;
            var end = new FVector(next.X * 100, next.Y * 100, next.Z * 100);
            var from = body.Start.Floor;
            double length = FVector.Dist(from, end);
            double samples = Math.Ceiling(length / Math.Min(body.Radius, body.Step));
            reason = "超出单次复核范围";
            if (!(length <= RouteFollower.LiveReach * 100 && samples <= 8)) return false;
            reason = "导航网格投影或通行射线未通过";
            if (!body.NavClear(from,end)) return false;
            var previous = body.Start;
            for (int i = 1; i <= samples; ++i)
            {
                var point = from + (end - from) * (i / samples);
                if (!body.TrySafeStep(previous, point, out var pose))
                {
                    obstruction = body.StepBlock;
                    reason = $"前方第{i}/{samples}个采样，{body.StepFailure}";
                    return false;
                }
                previous = pose;
            }
            reason = "实际地面偏离规划地面";
            if (!(FVector.Dist(previous.Floor, end) <= Drift)) return false;
            feet = Metres(from);
            reason = "";
            return feet.Valid;
        }
        catch (Exception error) { reason = "通行检查异常 " + error.GetType().Name; return false; }
    }

    // Only the same pending query may be adopted after a repair. Use the
    // stricter origin tolerance of a fresh measurement even for a moving pawn.
    internal bool CanResume(AActor actor, WorldPoint position, double radiusMetres)
    {
        if (_done || _body == null || !ReferenceEquals(actor, _target) || _radius != radiusMetres * 100 ||
            _position.DistanceTo(position) != 0 || !FThreading.IsInGameThread()) return false;
        try { return Current(_body, exactStart:true); }
        catch (Exception error) { _errors.Fault("navigation.repair", error); return false; }
    }

    // A budget unit starts one native path OR checks one short section. Never post UE objects
    // to the speech thread. The caller also owns scene/revision cancellation, including travel.
    public bool Step(int budget, bool autoWalk = false, bool preparing = false)
    {
        if (_done) return true;
        if (budget <= 0 || !FThreading.IsInGameThread()) return false;
        try
        {
            if (_body == null)
            {
                if (!(_radius >= 0 && _radius <= float.MaxValue) || (_target is not null && _radius == 0) ||
                    !_position.Valid) return Fail("目标坐标或交互半径无效");
                if (Body.Read() is not { } body) return Fail("未取得角色站位、地面或碰撞通道");
                if (!body.MeasureFrom(_arrivalFloor)) return Fail("无法核实土地庙落点");
                if (!ReadGoal(body, out _goal)) return Fail("目标状态或交互数据不符");
                if (!Prepare(body)) return Fail(AwaitingSelection ? "等待游戏选中交互目标" :
                    Failure.Length>0 ? Failure : "无法确定起点或终点地面");
                _body = body;
                // A zero-distance result depends on this frame's interaction selection or sightline.
                if (_results.Count != 0) return Finish(Current(body));
                --budget;
            }
            else if (preparing && _nextNative > 0 && _walk == null) return false;
            else if (!Current(_body, allowMovingStart: !autoWalk, exactStart: preparing)) return Finish(false);

            var b = _body;
            bool beganPath = false;
            while (budget-- > 0)
            {
                if (_walk == null)
                {
                    // During deceleration only try the first native approach.
                    // The full comparison and final live checks wait for rest.
                    if (preparing && _nextNative > 0) return false;
                    if (_search != null)
                    {
                        bool complete = _search.Advance(48);
                        _expanded = _search.Expanded;
                        if (!complete) return false;
                        if (_search.Proposal is { Length: > 1 } points)
                        {
                            var corners = Array.ConvertAll(points, p => new FVector(p.X*100, p.Y*100, p.Z*100));
                            _walk = new Walk(b.Start, null, corners, Survey != null, _search);
                        }
                        else _search = null;
                        return false;
                    }
                    if (_goals.Count != 0)
                    {
                        // Native proposals, including the first approach from the player's side,
                        // and the whole connected surface are both considered before guidance.
                        var seed = _goals.Dequeue();
                        if (!TrySeat(b,seed,out var seat,out var nav)) continue;
                        if (_seats.Exists(item => FVector.Dist(item.Floor,seat.Floor)<5)) continue;
                        _seats.Add((seat.Floor,nav));
                        continue;
                    }
                    if (!_sampledSurfaces && _map != null && _target != null && _goal.Range > 0)
                    {
                        _sampledSurfaces=true;
                        foreach (var seat in _map.Approaches(BGUFuncLibMap.GetCurLevelId(b.Player),
                            Metres(_anchorFloor), Math.Min(8,_goal.Range/100), b.Step/100d, Metres(b.Start.Floor),
                            Math.Atan2(_goal.Forward.Y,_goal.Forward.X), _goal.Cone/2))
                            _goals.Enqueue(new FVector(seat.X*100,seat.Y*100,seat.Z*100));
                        if (_goals.Count!=0) return false;
                    }
                    // Collect the complete set before testing any winner. An interactable
                    // can have a closer open side than its first radial sample.
                    if (_nextNative == 0 && _seats.Count > 1)
                    {
                        _seats.Sort((a,z) => FVector.Dist2D(b.Start.Floor,a.Floor)
                            .CompareTo(FVector.Dist2D(b.Start.Floor,z.Floor)));
                    }
                    bool guidance = Survey != null && _arrivalFloor == null && _target != null;
                    if (!_planned && _map != null && _verified.NeedsSurface(guidance, _nextNative, _seats.Count))
                    {
                        if (beganPath) return false;
                        _planned=true;
                        int level = BGUFuncLibMap.GetCurLevelId(b.Player);
                        var origin = Metres(b.Start.Floor);
                        var goals = _seats.ConvertAll(item=>Metres(item.Floor));
                        _search = guidance ? _map.PlanLive(level, origin, goals, b.JumpModel(), b.Radius/100d)
                            : _map.Plan(level, origin, goals, b.JumpModel());
                        if (_search!=null) return false;
                    }
                    if (_nextNative < _seats.Count)
                    {
                        var item = _seats[_nextNative];
                        double bound = Math.Max(0,FVector.Dist2D(b.Start.Floor,item.Floor)-Drift);
                        if (!WorldPoint.Finite(bound)) { ++_nextNative; continue; }
                        if (_verified.CanImprove(bound))
                        {
                            // A call to FindPath is synchronous. Limit it to one
                            // per step and spend only the unused budget on sampling.
                            if (beganPath) return false;
                            beganPath = true;
                            ++_nextNative;
                            ++NativeAttempts;
                            _walk = Begin(b,item.Floor,item.End);
                            if (!guidance) return false;
                            continue;
                        }
                        // Sorted by this same horizontal lower bound. Later seats
                        // cannot improve a fully verified walking route either.
                        _nextNative = _seats.Count;
                    }
                    if (_verified.Count != 0) return Finish(Current(b, allowMovingStart: !autoWalk));
                    if (_seats.Count != 0 && _firstRejected != null)
                        BlockedOrigin = Metres(b.Start.Floor);
                    return Fail(_seats.Count==0 ? "没有满足交互、视线和落脚要求的站位" : "候选通道均未通过通行检查");
                }
                if (!_walk.Advance(b))
                {
                    _firstRejected ??= _walk.Rejection;
                    // Exclude the failed connection, even inside a polygon.
                    if (_search != null)
                    {
                        Rejections++;
                        if (!_search.Reject(_walk.Edge)) _search=null;
                    }
                    _walk=null;
                    continue;
                }
                if (!_walk.Complete) continue;
                if (InRange(b, _walk.Last) && _walk.StillValid())
                {
                    bool manual = _walk.HasJump || autoWalk && _walk.UnsafeEdge >= 0;
                    _verified.Add(_walk, manual, _walk.LengthCm);
                    // Continuing to price every other side of a gate while the
                    // player walks away can invalidate every successful search.
                    // Previews and shrine comparisons still compare all candidates.
                    if (!manual && !autoWalk && Survey != null && _arrivalFloor == null && _target != null &&
                        FVector.Dist2D(b.Player.GetActorLocation(), b.Start.Centre + b.OriginOffset) > 30)
                        return Finish(Current(b, allowMovingStart: true));
                    // The surface search already exhausts walking alternatives before
                    // proposing a jump. A steep segment can still defeat automatic input.
                    if (manual && !_walk.HasJump && _search != null && _manualRetries < 4 &&
                        _search.Reject(_walk.UnsafeEdge))
                    {
                        ++_manualRetries;
                        ++Rejections;
                    }
                    else _search=null;
                }
                else if (_search!=null)
                {
                    Rejections++;
                    if (!_search.Reject(_walk.Edge-1,true)) _search=null;
                }
                _walk=null;
            }
            return false;
        }
        catch (Exception error)
        {
            _errors.Fault("navigation.walk", error);
            return Finish(false);
        }
    }

    private bool Finish(bool valid)
    {
        if (!valid) _results.Clear();
        else if (_body is { } body &&
            _verified.Best(walk => walk.StillValid() && InRange(body, walk.Last)) is { } candidate)
        {
            var points = candidate.Points.ToArray();
            _results.Add(points);
            if (candidate.Tags != null) Survey!.Add(points,candidate.Tags);
            Planner = candidate.FromSurface ? "多入口搜索" : "游戏导航";
        }
        _body = null;
        _walk = null;
        _verified.Clear();
        _goals.Clear();
        _seats.Clear();
        _search = null;
        _sightIgnore.Clear();
        return _done = true;
    }

    private static WorldPoint Metres(FVector v) => WorldPoint.FromCentimetres(v.X, v.Y, v.Z);
    private static FVector Up(double cm) => new(0, 0, cm);
    private static bool Positive(float n) => n > 0 && !float.IsInfinity(n);

    private readonly struct Pose
    {
        public readonly FVector Floor, Centre;
        public readonly TerrainSite Site;
        public Pose(FVector floor, FVector centre) : this(floor, centre, TerrainSite.None) { }
        public Pose(FVector floor, FVector centre, TerrainSite site) =>
            (Floor, Centre, Site) = (floor, centre, site);
    }

    private sealed partial class Body
    {
        public readonly APlayerController Controller;
        public readonly ACharacter Player;
        public readonly UWorld World;
        private readonly UCapsuleComponent _capsule;
        private readonly UCharacterMovementComponent _movement;
        public readonly List<AActor> Ignore;
        public readonly float Radius, Half, Step, MinNormal;
        public readonly FVector OriginOffset;
        public Pose Start { get; private set; }
        private Pose _actual;

        internal bool MeasureFrom(WorldPoint? floor)
        {
            if (floor is not WorldPoint p) return true;
            if (!p.Valid || !Stand(new FVector(p.X*100,p.Y*100,p.Z*100),out var landing) ||
                !SupportedSeat(this,landing)) return false;
            Start = landing;
            return true;
        }

        private Body(APlayerController controller, ACharacter player, UCapsuleComponent capsule,
            UCharacterMovementComponent movement)
        {
            Controller = controller;
            Player = player;
            World = player.World;
            _capsule = capsule;
            _movement = movement;
            Ignore = new List<AActor> { player };
            Radius = capsule.GetScaledCapsuleRadius();
            Half = capsule.GetScaledCapsuleHalfHeight();
            Step = movement.MaxStepHeight;
            MinNormal = movement.GetWalkableFloorZ();
            OriginOffset = player.GetActorLocation() - capsule.GetWorldLocation();
        }

        private static APlayerController? Local()
        {
            var context = GSG.Context;
            if (context == null || context.IsDestroyed) return null;
            var controller = UGSE_EngineFuncLib.GetFirstLocalPlayerController(context);
            return controller == null || controller.IsDestroyed ? null : controller;
        }

        public static Body? Read(bool requireGrounded = true)
        {
            if (Local() is not { } controller || controller.GetControlledPawn() is not ACharacter player ||
                player.IsDestroyed || player.IsActorBeingDestroyed() ||
                player.CapsuleComponent is not { IsDestroyed: false } capsule ||
                player.CharacterMovement is not { IsDestroyed: false } movement) return null;
            var b = new Body(controller, player, capsule, movement);
            if (b.World == null || b.World.IsDestroyed ||
                !Positive(b.Radius) || !Positive(b.Half) || b.Half < b.Radius || !Positive(b.Step) ||
                !(b.MinNormal > 0 && b.MinNormal <= 1) || b.OriginOffset.ContainsNaN() ||
                !(capsule.GetUpVector().Z > 0.999f) || !b.CollisionReady()) return null;
            if (requireGrounded)
            {
                if (!b.Grounded(out var start)) return null;
                b.Start = b._actual = start;
            }
            return b;
        }

        public bool SameBody() =>
            !Controller.IsDestroyed && ReferenceEquals(Controller, Local()) &&
            !Player.IsDestroyed && !Player.IsActorBeingDestroyed() &&
            ReferenceEquals(Player, Controller.GetControlledPawn()) &&
            !World.IsDestroyed && ReferenceEquals(Player.World, World) &&
            !_capsule.IsDestroyed && ReferenceEquals(_capsule, Player.CapsuleComponent) &&
            !_movement.IsDestroyed && ReferenceEquals(_movement, Player.CharacterMovement) &&
            Radius == _capsule.GetScaledCapsuleRadius() &&
            Half == _capsule.GetScaledCapsuleHalfHeight() && Step == _movement.MaxStepHeight &&
            MinNormal == _movement.GetWalkableFloorZ();

        public bool LivePose(out Pose now) => Grounded(out now) &&
            FVector.Dist(Player.GetActorLocation(), now.Centre + OriginOffset) <= Drift;

        public bool NearStart(Pose now, bool active, bool allowMovingStart) => WalkClearance.OriginFits(
            Math.Max(FVector.Dist2D(_actual.Centre, now.Centre), FVector.Dist2D(_actual.Floor, now.Floor)),
            Math.Max(Math.Abs(_actual.Centre.Z-now.Centre.Z), Math.Abs(_actual.Floor.Z-now.Floor.Z)),
            active, allowMovingStart, Drift);

        private bool Grounded(out Pose pose)
        {
            pose = default;
            var centre = _capsule.GetWorldLocation();
            if (centre.ContainsNaN() || !_movement.IsMovingOnGround() || !_capsule.IsQueryCollisionEnabled() ||
                !(_capsule.GetUpVector().Z > 0.999f) ||
                !Floor(centre - Up(Half), Step, Ignore, out var foot)) return false;
            if (FVector.Dist(centre, foot.Centre) > Step) return false;
            // CharacterMovement's current contact is authoritative at the actual pawn.
            // Still measure simulated poses and stale or displaced contacts separately.
            var support = _movement.CurrentFloor;
            var contact = support.HitResult.ImpactPoint;
            if (!(support.BlockingHit && support.WalkableFloor && Walkable(support.HitResult) &&
                TerrainEvidence.IsContact(WorldPoint.FromCentimetres(contact.X,contact.Y,contact.Z),
                    Metres(centre),Radius/100d,Half/100d,Step/100d)) && !Supported(centre)) return false;
            pose = new Pose(foot.Floor, centre);
            return true;
        }

        private bool Supported(FVector centre)
        {
            _movement.FindFloor(centre, out var result);
            return result.BlockingHit && result.WalkableFloor && Walkable(result.HitResult);
        }

        private bool Walkable(FHitResult hit) => hit.BlockingHit && !hit.StartPenetrating &&
            hit.ImpactNormal.Z >= MinNormal && hit.ImpactNormal.Z <= 1.0001 && _movement.IsWalkable(hit);

        public bool Floor(FVector seed, double down, List<AActor> ignore, out Pose pose, bool survey = false)
        {
            pose = default;
            if (seed.ContainsNaN() || !Line(seed + Up(Step), seed - Up(down), ignore, out var hit) ||
                !Walkable(hit)) return false;
            var p = new FVector(hit.ImpactPoint.X, hit.ImpactPoint.Y, hit.ImpactPoint.Z);
            // The lower hemisphere is tangent to the slope, not directly above its contact point.
            var centre = p + Up(Half + Radius * (1 / hit.ImpactNormal.Z - 1) + Skin);
            if (p.ContainsNaN() || centre.ContainsNaN() || FVector.Dist2D(seed, p) > Drift ||
                p.Z - seed.Z > Step || seed.Z - p.Z > down) return false;
            pose = new Pose(p, centre, survey ? TerrainMesh(hit) : TerrainSite.None);
            return true;
        }

        public bool Stand(FVector seed, out Pose pose, bool survey = false) =>
            Floor(seed, Step, Ignore, out pose, survey) && Supported(pose.Centre);

        public bool NavClear(FVector from, FVector to) =>
            Project(from, out var a) && Project(to, out var b) &&
            !UNavigationSystemV1.NavigationRaycast(World, a, b, out _, default, Controller);

        public bool Project(FVector floor, out FVector nav)
        {
            float xy = Radius / 2;
            return UNavigationSystemV1.ProjectPointToNavigation(World, floor, out nav, null, default,
                new FVector(xy, xy, Step)) && Near(floor, nav);
        }

        public bool Near(FVector floor, FVector nav) => !nav.ContainsNaN() &&
            FVector.Dist2D(nav, floor) <= Radius / 2 && Math.Abs(nav.Z - floor.Z) <= Step;
    }

    private readonly struct Goal
    {
        public readonly FVector Anchor, Forward;
        public readonly double Range, Cone;

        public Goal(FVector anchor, FVector forward, double range, double cone) =>
            (Anchor, Forward, Range, Cone) = (anchor, forward, range, cone);

        public bool Matches(Goal other) => FVector.Dist(Anchor, other.Anchor) <= Drift &&
            Range == other.Range && Cone == other.Cone &&
            (Cone >= 360 || FVector.Dist(Forward, other.Forward) < 0.001f);
    }

    private bool ReadGoal(Body body, out Goal goal)
    {
        goal = default;
        var given = new FVector(_position.X * 100, _position.Y * 100, _position.Z * 100);
        if (given.ContainsNaN()) return false;
        if (_target is null)
        {
            goal = new Goal(given, default, _radius, 360);
            return true;
        }
        if (_target.IsDestroyed || _target.IsActorBeingDestroyed() || ReferenceEquals(_target, body.Player) ||
            !ReferenceEquals(_target.World, body.World) || _target.GetRootComponent() is not { IsDestroyed: false })
            return false;
        var origin = _target.GetActorLocation();
        if (origin.ContainsNaN() || FVector.Dist(origin, given) > Drift) return false;
        if (_target is BGUDroppableDestructionActorBase or BGUDestructibleActorBase)
        {
            if (!WorldTargetReaderData.BreakableStand(_target,body.Player,out var reach)) return false;
            goal = new Goal(origin,default,Math.Min(reach,_radius),360);
            return true;
        }
        var data = BGU_DataUtil.GetReadOnlyData<BUC_InteractData>(_target);
        if (data == null || _target is BGUCharacterCS enemy && BGUFunctionLibraryCS.BGUIsEnemyTeam(body.Player,enemy))
        {
            // Only an independently measured approach radius may be supplied for non-interactables.
            if (_target is BGUCharacterCS unit && BGUFunctionLibraryCS.BGUIsUnitDead(unit)) return false;
            goal = new Goal(origin, default, _radius, 360);
            return true;
        }
        var descriptor = WorldTargetReaderData.Value(data, "InteractiveUnitCommDesc");
        if (data.InteractiveUnitID <= 0 || data.ItemRequireCondition ||
            WorldTargetReaderData.Value(data, "InteractUnitState")?.ToString() != "BeforeActive" ||
            data.QAInteractRangeAnchor is not { IsDestroyed: false } anchor ||
            WorldTargetReaderData.Value(descriptor, "InteractDistance") is not float range || !Positive(range) ||
            WorldTargetReaderData.Value(descriptor, "InteractAngle") is not float angle || !(angle > 0 && angle <= 360) ||
            !Positive(data.TrueActivableDistance) || _radius <= 0) return false;
        var forward = _target.GetActorForwardVector();
        var position = anchor.GetWorldLocation();
        if (position.ContainsNaN() || forward.ContainsNaN() || !(forward.Size() > 0.99f)) return false;
        goal = new Goal(position, forward, Math.Min(_radius, Math.Min(range, data.TrueActivableDistance)), angle);
        return true;
    }

    private readonly List<AActor> _sightIgnore = new();

    // Only active guidance can reconnect at the player's current feet. A live
    // CheckAhead is required before the first cue, camera rotation or movement.
    private bool Current(Body b, bool allowMovingStart = false, bool exactStart = false)
    {
        if (!b.SameBody()) Failure = "角色、地图或移动参数已变化";
        else if (!b.CollisionReady()) Failure = "角色碰撞通道已变化";
        else if (!b.LivePose(out var feet)) Failure = "脚下站位未确认";
        else if (UNavigationSystemV1.IsNavigationBeingBuiltOrLocked(b.World)) Failure = "导航网格更新中";
        else if (!ReadGoal(b, out var now) || !_goal.Matches(now)) Failure = "目标或交互条件已变化";
        else
        {
            // The old origin is only a search seed. For manual guidance the follower
            // must reconnect to the live floor before publishing any route cues.
            // Keep exact measurements for previews, arrivals and teleport checks.
            bool active = !exactStart && Survey != null && !_arrivalFloor.HasValue && _target != null && _results.Count == 0;
            if (b.NearStart(feet, active, allowMovingStart)) return true;
            RestartFromFeet = active;
            Failure = "超出起点复核范围";
        }
        return false;
    }

    private bool Prepare(Body b)
    {
        if (UNavigationSystemV1.IsNavigationBeingBuiltOrLocked(b.World)) { Failure="地图导航正在更新"; return false; }
        // Exclude the object only for the floor directly below its anchor and the approach
        // sightline. It still collides with all standing checks and every body sweep.
        _sightIgnore.Add(b.Player);
        if (_target is { } target) _sightIgnore.Add(target);
        var seed = _goal.Anchor;
        double down = _target is null ? b.Step : b.Half + b.Step;
        if (_target is BGUCharacterCS enemyBody && BGUFunctionLibraryCS.BGUIsEnemyTeam(b.Player, enemyBody))
        {
            // Large bosses have their own capsule height. The player's half-height
            // cannot establish the floor under an enemy, nor the level below a bridge.
            if (enemyBody.CapsuleComponent is not { IsDestroyed: false } capsule ||
                enemyBody.CharacterMovement is not { IsDestroyed: false } movement || !movement.IsMovingOnGround() ||
                !(capsule.GetUpVector().Z > .999f) || !Positive(capsule.GetScaledCapsuleHalfHeight()))
            { Failure = "敌人脚下支撑未确认"; return false; }
            seed = capsule.GetWorldLocation() - Up(capsule.GetScaledCapsuleHalfHeight());
            down = b.Step;
        }
        if (!b.Floor(seed, down, _sightIgnore, out var basePose))
        { Failure = "目标所在层地面未确认"; return false; }
        _anchorFloor = basePose.Floor;
        if (_target is null && Math.Abs(_anchorFloor.Z - _goal.Anchor.Z) > Drift) return false;
        if (InRange(b, b.Start))
        {
            // BPS_PlayerInteractComp also checks viewport, facing and nearer interactables.
            // Never publish a zero-metre walk while the game has selected another actor.
            if (_arrivalFloor.HasValue) return false; // Proximity does not establish an active interaction.
            if (_target is BGUCharacterCS enemy && BGUFunctionLibraryCS.BGUIsEnemyTeam(b.Player, enemy))
            {
                if (!global::WkAccess.A11yMod.TargetVisibility.Clear(b.Player, b.Controller, enemy)) return false;
            }
            else if (_target != null && _target is not (BGUDroppableDestructionActorBase or BGUDestructibleActorBase)
                && !WorldTargetReader.SelectedForInteraction(b.Controller, _target))
            {
                AwaitingSelection = true;
                return false;
            }
            var here = new[] { Metres(b.Start.Floor) };
            _results.Add(here);
            Survey?.Add(here,new List<Passage>());
            return true;
        }
        if (!b.Project(b.Start.Floor, out _navStart)) { Failure="无法将脚下地面投射到导航网格"; return false; }
        if (_goal.Range > 0)
        {
            var approach = _goal.Cone < 360 ? _goal.Forward : b.Start.Floor - _anchorFloor;
            var angle = Math.Atan2(approach.Y, approach.X);
            // InteractDistance is a sphere about the live anchor. Estimate the usable horizontal
            // radius at this elevation, then check the real three-dimensional distance at each seat.
            double dz = _target is null ? 0 : basePose.Centre.Z + b.OriginOffset.Z - _goal.Anchor.Z;
            double ring = Math.Sqrt(Math.Max(0, _goal.Range * _goal.Range - dz * dz)) * 0.9;
            if (ring > Drift)
                for (int i = 0; i < 8; i++)
                {
                    double direction = angle + i * (Math.PI / 4);
                    _goals.Enqueue(_anchorFloor + new FVector(ring * Math.Cos(direction), ring * Math.Sin(direction), 0));
                }
        }
        _goals.Enqueue(_anchorFloor);
        return true;
    }

    internal static bool AtBreakable(AActor actor)
    {
        if (Body.Read() is not { } body ||
            !WorldTargetReaderData.BreakableStand(actor,body.Player,out var reach)) return false;
        var anchor=actor.GetActorLocation();
        if (FVector.Dist(body.Start.Centre+body.OriginOffset,anchor)>reach) return false;
        var ignore=new List<AActor>{body.Player,actor};
        if (!body.Floor(anchor,body.Half+body.Step,ignore,out var floor) ||
            Math.Abs(body.Start.Floor.Z-floor.Floor.Z)>body.Step) return false;
        var aim = new FVector(anchor.X,anchor.Y,Math.Max(anchor.Z,floor.Floor.Z+Skin));
        return !body.Line(body.Start.Centre,aim,ignore,out var hit) && !hit.BlockingHit && !hit.StartPenetrating;
    }

    private bool InRange(Body body, Pose seat)
    {
        if (Math.Abs(seat.Floor.Z - _anchorFloor.Z) > body.Step) return false;
        var delta = (_target is null ? seat.Floor : seat.Centre + body.OriginOffset) - _goal.Anchor;
        if (_goal.Range == 0)
        {
            if (FVector.Dist(seat.Floor, _anchorFloor) > Drift) return false;
        }
        else if (!(delta.Size() <= _goal.Range)) return false;
        if (_goal.Cone < 360 && (delta.Size() <= 0 ||
            FVector.DotProduct(delta, _goal.Forward) < delta.Size() * Math.Cos(_goal.Cone * Math.PI / 360)))
            return false;
        var aim = new FVector(_goal.Anchor.X, _goal.Anchor.Y, Math.Max(_goal.Anchor.Z, _anchorFloor.Z + Skin));
        return !body.Line(seat.Centre, aim, _sightIgnore, out var hit) &&
            !hit.BlockingHit && !hit.StartPenetrating;
    }

    private bool TrySeat(Body body,FVector candidate,out Pose seat,out FVector end)
    {
        end=default;
        return body.Stand(candidate,out seat) && InRange(body,seat) &&
            body.Clear(seat.Centre,seat.Centre+Up(Skin)) && body.Project(seat.Floor,out end);
    }

    private Walk? Begin(Body body, FVector floor, FVector end)
    {
        var path = UNavigationSystemV1.FindPathToLocationSynchronously(body.World, _navStart, end, body.Player, default);
        if (path == null || path.IsDestroyed || !path.IsValid()) { ++_noPath; return null; }
        if (path.IsPartial()) { ++_partial; return null; }
        var points = path.PathPoints;
        if (points.Count < 2 || !body.Near(body.Start.Floor, points[0]) ||
            !body.Near(floor, points[points.Count - 1])) { ++_badEndpoints; return null; }
        var corners = new FVector[points.Count + 1];
        for (int i = 0; i < points.Count; ++i)
        {
            var p = points[i];
            if (p.ContainsNaN()) { ++_noPath; return null; }
            corners[i] = p;
        }
        // Both the source connector and the final connector must pass the same checks as the route.
        corners[corners.Length - 1] = floor;
        // Every segment must reach its corner horizontally (within the line trace
        // tolerance). Skip expensive sweeps only if even that lower bound loses.
        double bound = 0;
        var previous = body.Start.Floor;
        foreach (var point in corners)
        {
            bound += Math.Max(0, FVector.Dist2D(previous,point)-2*Drift);
            previous = point;
        }
        if (!_verified.CanImprove(bound)) return null;
        return new Walk(body.Start, path, corners, Survey != null);
    }

    private sealed class Walk
    {
        private readonly UNavigationPath? _path;
        private readonly SurfaceMap.Corridor? _corridor;
        private readonly FVector[] _corners;
        private int _corner, _sample, _count;
        private FVector _from;
        public readonly List<WorldPoint> Points = new();
        public Pose Last { get; private set; }
        public int Edge => _corner;
        public int UnsafeEdge { get; private set; } = -1;
        public double LengthCm { get; private set; }
        public bool HasJump { get; private set; }
        public bool FromSurface => _corridor != null;
        public bool Complete => _corner == _corners.Length;
        public string Rejection => $"{(FromSurface ? "地图" : "原生")}第{_corner+1}段，已测{LengthCm/100:0.#}米，{_reason}";
        private string _reason = "";

        public readonly List<Passage>? Tags;

        public Walk(Pose start, UNavigationPath? path, FVector[] corners, bool survey, SurfaceMap.Corridor? corridor=null)
        {
            if (survey) Tags = new();
            _path = path;
            _corridor=corridor;
            if (ReferenceEquals(path,null)) _corner=1; // Corridor begins at the exact standing point.
            _corners = corners;
            Last = start;
            Points.Add(Metres(start.Floor));
        }

        public bool StillValid()
        {
            if (ReferenceEquals(_path, null)) return true; // Each extracted edge also underwent a live nav ray.
            if (_path.IsDestroyed || !_path.IsValid() || _path.IsPartial()) return false;
            var live = _path.PathPoints;
            if (live.Count != _corners.Length - 1) return false;
            for (int i = 0; i < live.Count; ++i)
                if (!(FVector.Dist(live[i], _corners[i]) <= Drift)) return false;
            return true;
        }

        public bool Advance(Body b)
        {
            var end = _corners[_corner];
            if (_corridor?.IsJump(_corner)==true)
            {
                _reason = "跳跃弧线或落脚区域未确认";
                if (!b.CanCross(Last,end,out var landed)) return false;
                HasJump=true;
                LengthCm+=FVector.Dist(Last.Floor,landed.Floor);
                Last=landed;
                Points.Add(Metres(landed.Floor));
                Tags?.Add(Passage.Jump);
                ++_corner;
                return true;
            }
            if (_sample == 0)
            {
                _from = _corner == 0 || _corridor!=null ? Last.Floor : _corners[_corner - 1];
                double length = FVector.Dist(_from, end);
                double count = Math.Ceiling(length / Math.Min(b.Radius, b.Step));
                _reason = "采样长度无效";
                if (!(count >= 0 && count < int.MaxValue)) return false;
                _count = Math.Max(1, (int)count);
                // Require a continuous navigation surface on each native edge, not an off-mesh link.
                _reason = "导航投影或通行射线未通过";
                if (ReferenceEquals(_path, null) && length > 0 && !b.NavClear(_from, end)) return false;
                if (!ReferenceEquals(_path,null) && _corner > 0 && _corner < _corners.Length - 1 && length > Drift &&
                    UNavigationSystemV1.NavigationRaycast(b.World, _from, end, out _, default, b.Controller))
                    return false;
            }
            var sample = _from + (end - _from) * (++_sample / (double)_count);
            if (!b.TrySafeStep(Last, sample, out var next, Tags != null))
            {
                _reason = b.StepFailure;
                return false;
            }
            double distance=FVector.Dist(Last.Floor, next.Floor);
            if (distance > 0)
            {
                LengthCm+=distance;
                var kind=next.Site switch
                {
                    TerrainSite.Stairs or TerrainSite.BridgeSteps => Passage.Stairs,
                    TerrainSite.Bridge or TerrainSite.StoneBridge or TerrainSite.SuspensionBridge or
                        TerrainSite.Log or TerrainSite.Wood => Passage.Bridge,
                    _ => Passage.Walk
                };
                var point=Metres(next.Floor);
                if (UnsafeEdge<0 && !WalkSimulation.AcceptsStep(Points[Points.Count-1],point,kind))
                    UnsafeEdge=_corner;
                Points.Add(point);
                Tags?.Add(kind);
            }
            Last = next;
            if (_sample == _count)
            {
                ++_corner;
                _sample = 0;
            }
            return true;
        }
    }
}
