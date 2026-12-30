using System;
using b1;
using UnrealEngine.Runtime;
using WkAccess.Audio;

using WkAccess.Core.Exploration;
using WkAccess.Core.Input;
using WkAccess.Core.Navigation;
using WkAccess.Core.Runtime;
using WkAccess.Core.Settings;
using WkAccess.Core.Speech;
using WkAccess.Navigation;
using WkAccess.Speech;

namespace WkAccess.Exploration;

// Logical commands only. No keyboard, mouse or gamepad registration here.
internal enum ExplorationAction
{
    Details, Navigate, Refresh, Status,
    Location, Surroundings, Remote, Walk, Heading
}

internal sealed partial class ExplorationSession : IDisposable
{
    private readonly RouteContext _reader;
    private readonly GameRouteGuidance _guide;
    private readonly RuntimeDiagnostics _errors;
    private readonly WorldTargetReader _world;
    private readonly InteractionReader _interactions;
    private readonly GameInteractionAccess _access;
    private readonly RegionReader _regions;
    private readonly TerrainReader _terrain;
    private readonly CameraControl _camera;
    private readonly WalkPathQuery _query;
    private readonly SurfaceMap? _map;
    private readonly Func<bool> _allowed;
    private readonly OneShotDevice _sound;
    private NearbyTargets Targets => _world.Targets;
    private object? _route;
    private SpeechQuery? _progressQuery;
    private (WorldPoint Point, bool Sample) _queriedGuide;
    private NearbyId? _locked;
    private long _lastCueAt;
    private string? _lastCue;
    private bool _loading, _live, _disposed;
    private bool CanReadWorld => !_disposed && !_loading && global::WkAccess.Integration.Journey.WorldReady;
    private string? _unavailable;
    private const string Source = "navigation.route";

    public ExplorationSession(RouteContext reader, GameRouteGuidance guide, RouteAudio audio,
        RuntimeDiagnostics errors, Func<bool> allowed, Func<bool> allowsPresentation)
    {
        _reader = reader;
        _guide = guide;
        _errors = errors;
        _allowed = allowed;
        _world = new WorldTargetReader(reader, errors);
        _interactions = new InteractionReader(reader, errors, _world);
        _access = new GameInteractionAccess(reader, errors, _world);
        _regions = new RegionReader(reader, errors);
        _journey = new ShrineJourney(_regions, reader, errors, () => Stop(), allowsPresentation);
        _terrain = new TerrainReader(reader, errors, _world);
        try { _map = new SurfaceMap(System.IO.Path.Combine(audio.SoundsDirectory, "..", SurfaceMap.FileName)); }
        catch (Exception e) { errors.Fault("navigation.surfaces", e); }
        _query = new WalkPathQuery(_world, errors, _map);
        _camera = new CameraControl(errors, allowed);
        _sound = new OneShotDevice(audio);
        Targets.Invalidated += Lost;
    }

    // A confirm/close key can arrive before the next frame. Re-read the live
    // player, without ticking an old route, moving or consuming a menu request.
    internal bool PrepareInput(long now, RouteStartTrace? trace = null)
    {
        if (!CanReadWorld || !_reader.Ready || !FThreading.IsInGameThread() || !_allowed())
        { trace?.Mark("探索会话不可读"); return false; }
        if (_live && _world.Player != null && _reader.Stations.Visit != null) return true;
        Targets.Range = _reader.Choices["scan.radius"];
        Targets.IncludeAnimals = _reader.Choices.Enabled("scan.animals");
        _world.Tick(now);
        if (_world.Player == null) { trace?.Mark("缺少角色位置"); return false; }
        _reader.Stations.Ready(Targets.Scene);
        _live = true;
        return true;
    }

    internal bool BindTarget(AActor actor, RouteStartTrace? trace = null)
    {
        if (!_live || !_allowed() || !FThreading.IsInGameThread())
        { trace?.Mark("会话或输入状态已变化"); return false; }
        if (actor.IsDestroyed) { trace?.Mark("目标已销毁"); return false; }
        var target = _world.Observe(actor, trace: trace);
        if (target == null) return false;
        if (Targets.Select(target, Combat)) return true;
        trace?.Mark("角色未定位或目标登记已变化");
        return false;
    }

    internal double? SelectedWalkingDistance(AActor actor)
    {
        var t = Targets.Selected;
        if (!_live || t == null || !_world.TryGetActor(t.Id, out var current) || !ReferenceEquals(actor, current))
            return null;
        return t.Route.WalkingMetres;
    }

    internal void Interrupt() => CancelDirections();
    internal void TakeOver()
    {
        _camera.TakeOver();
        StopWalk(true);
        StopFlight();
        _autoJourney = false;
        _autoLeg = null;
    }
    internal bool Probe() => _live && _allowed() && _terrain.QueryAhead();
    internal bool Walking => _walkRoute != null || _cruise != null || _autoJourney;
    private bool Combat => _world.Pawn is { IsDestroyed: false } player &&
        BGUFunctionLibraryCS.BGUIsUnitInBattle(player);
    private double Yaw => _world.Controller?.PlayerCameraManager is { IsDestroyed: false } camera
        ? camera.GetCameraRotation().Yaw : double.NaN;

    internal bool Navigating => _waitingLocal != null || _route != null || _segments != null || _journey.PendingTargetId != null ||
        _search != null || _direct != null || _walkRoute != null;

    internal bool OwnsController(object? controller) => controller is not null && ReferenceEquals(controller, _world.Controller);

    internal bool CanCollect => _live && !TeleportActive && _access.CanCollect;

    internal void ManualView(RouteAction action)
    {
        if (_disposed || !_live || TeleportActive || !_allowed() || !FThreading.IsInGameThread() ||
            _world.Player is not WorldPoint player) return;
        WorldPoint? position = null;
        if (action == RouteAction.FaceTarget)
        {
            if (Targets.Selected is not { } target ||
                !_world.TryGetActor(target.Id,out var actor) || actor == null) return;
            var p=actor.GetActorLocation();
            position=WorldPoint.FromCentimetres(p.X,p.Y,p.Z);
            _world.Describe(Combat);
        }
        _autoJourney = false;
        _autoLeg = null;
        StopWalk(true);
        StopFlight();
        _camera.Aim(action==RouteAction.LookUp ? 6 : action==RouteAction.LookDown ? -6 : 0,
            action==RouteAction.LookRight ? 12 : action==RouteAction.LookLeft ? -12 : 0,
            action==RouteAction.Recenter,position,player);
    }

    private bool ArmMovement(NearbyTarget? target)
    {
        // A spoken refusal also returns true. Only an active movement controller
        // is allowed to carry automatic movement across a verified transfer.
        bool handled = OnCloud() ? RequestFlight(target) : RequestWalk(target);
        _autoJourney = _segments != null && (_walkRoute != null || _cruise != null);
        return handled;
    }

    internal bool Execute(ExplorationAction action, RouteStartTrace? trace = null)
    {
        if (!CanReadWorld || !_live || !FThreading.IsInGameThread() || !_allowed() ||
            _reader.Labels is not { } text || _world.Player is not WorldPoint player)
        { trace?.Mark("会话、输入或角色已变化"); return false; }
        var target = Targets.Navigation;
        if (_repeats.Held && action is ExplorationAction.Heading or ExplorationAction.Status or ExplorationAction.Walk)
            return Say("route.loop");
        // A refresh retains the preceding row until the new selection has been resolved.
        var selected = Targets.Selected;
        switch (action)
        {
            case ExplorationAction.Walk:
                if (_waitingLocal != null) return RefuseWalk("等待目标重新加载");
                // Never start an old route after the player has just selected a different object.
                if (!Navigating && selected == null)
                    return RefuseWalk("未选择目标");

                return ArmMovement(selected);
            case ExplorationAction.Details: return _world.Describe(Combat);
            case ExplorationAction.Location: return _terrain.Query(detailed: true, facing: true);
            case ExplorationAction.Surroundings: return _terrain.Surroundings();
            case ExplorationAction.Remote:
                return Say("remote." + (selected == null ? RemoteCollectionResult.Unavailable :
                    _access.RequestRemote(selected.Id)));
            case ExplorationAction.Navigate:
                // The lock action already owns the spoken result.
                if (selected == null) { trace?.Mark("无选中目标"); return false; }
                if (!_world.TryGetActor(selected.Id, out _, trace)) return false;
                CancelDirections();
                if (StartWalking(selected)) return true;
                trace?.Mark("创建路线时目标已移除");
                return false;
        }
        bool heading = action == ExplorationAction.Heading;
        if (heading || action == ExplorationAction.Status) CancelProgress();
        if (heading && (_route == null || target == null)) return Say("route.noGuide");
        if (_waitingLocal is { } last)
        {
            if (action == ExplorationAction.Refresh) { _resolveAt = 0; ForgetOldPath(); }
            return Say(_atLastStand ? "route.lastStand" : "route.missing", last.Name);
        }
        if (_segments is { } trip && (_route == null || target == null))
        {
            if (action == ExplorationAction.Refresh)
            {
                if (_journey.Phase is not (ShrinePhase.Idle or ShrinePhase.Paused))
                    return Say("journey.status", trip.Station.Name,
                        _waitingFor == null ? text["journey.wait"] : LegName(_waitingFor));
                RefreshJourney();
                return Say("journey.retry", trip.Station.Name);
            }
            if (action == ExplorationAction.Status) return Say("journey.status", trip.Station.Name,
                _waitingFor == null ? text["journey.wait"] : LegName(_waitingFor));
        }
        if (_route == null || target == null) return Say("route.none");
        switch (action)
        {
            case ExplorationAction.Refresh:
                _repeats = default;
                bool checking = _query.Checking(target);
                _spokenRoute = null;
                if (!checking) Withdraw();
                _camera.Refresh(_route, _reader.Choices?.Enabled("route.camera") == true);
                return checking ? Say("route.checking") : Say("journey.retry", target.Name);
            case ExplorationAction.Heading:
            case ExplorationAction.Status:
                if (OnCloud()) return heading ? Say("route.noGuide") : QueryFlight();
                if (!Combat && !TeleportActive && !_combatPaused && !_warnedUnsafe && _query.Current(target) &&
                    _query.Follower is { JumpLanding: WorldPoint landing } jumping &&
                    NativeWalkQuery.TryPlayerGround(out var launch) && NativeWalkQuery.CheckJump(landing))
                    return RouteNotice(jumping, launch, heading ? null : target.Name, true);
                if (!Combat && !TeleportActive && !_combatPaused && !_warnedUnsafe &&
                    _query.Follower is { Next: WorldPoint point, NextSample: WorldPoint stepPoint } follower &&
                    _query.Current(target) && NativeWalkQuery.CheckAhead(stepPoint, out var feet))
                {
                    var directions = new DirectionText(text);
                    string? line = heading ? directions.Heading(follower, feet, Yaw)
                        : directions.Progress(follower, target.Name, player, Yaw, target.Position, IsIntermediateLeg);
                    if (line != null)
                    {
                        _queriedGuide = (heading ? stepPoint : point, heading);
                        var request = _progressQuery = new SpeechQuery();
                        return _reader.Post(s => request.Deliver(s, "navigation.progress", line));
                    }
                }
                // Direct bearing is informational only. Never feed it into steering, a
                // beacon or automatic walking, even when the target appears straight ahead.
                if (!_world.TryGetActor(target.Id, out _) || target != Targets.Navigation) return Say("route.noGuide");
                var bearing = new DirectionText(text).Direct(player, target.Position, Yaw);
                if (bearing == null) return Say("route.noGuide");
                string state = text[_combatPaused || Combat ? "route.combatPause" :
                    _warnedUnsafe ? "route.hold" : target.Route.Revision.HasValue ? target.UnavailableKey : "route.checking"];
                return Say("route.pendingStatus", target.Name, bearing, state);
            default: return false;
        }
    }

    internal void ReturnToTitle()
    {
        _regions.Clear();
        CancelDirections();
        _retiredSource = null;
    }

    // This query never arms the separate, explicitly requested walking command.
    internal void InteractionSelected(UnrealEngine.Engine.AActor actor)
    {
        if (_live && _route != null && Targets.Navigation is { } target && _world.RefreshIfNavigation(actor))
            _query.InteractionSelected(target.Id);
    }

    public void Tick(long now, double delta)
    {
        if (!CanReadWorld || !FThreading.IsInGameThread()) return;
        if (!_reader.Ready || _reader.Choices is not { } choices)
        {
            if (_live) Pause();
            _journey.InterruptOpening();
            return;
        }
        try
        {
            _regions.Tick(now);
            bool control = delta > 0 && _allowed();
            _journey.Tick(now, control);
            if (!CanReadWorld) return; // a shrine request may have started a load
            if (!control)
            {
                if (_live) Pause();
                return;
            }
            _live = true;
            Targets.Range = choices["scan.radius"];
            Targets.IncludeAnimals = choices.Enabled("scan.animals");
            _world.Tick(now);
            ReleaseRetiredSource();
            _terrain.Tick(now, _route != null && _query.Follower != null && !Combat && !_passagePaused);
            _access.SimpleEnabled = choices.Enabled("interaction.easy");
            _access.RemoteMetres = choices["interaction.range"];
            _access.Tick(now);
            _interactions.Tick(now);
            if (_world.Player is not WorldPoint player)
            {
                if (_direct != null || _search != null) RetryJourney();
                _direct = null;
                _search = null;
                Withdraw();
                _guide.Hold();
                _reader.Stations?.Invalidate();
                return;
            }
            bool combat = Combat;
            UpdateStations(now, choices, combat);
            if (!CanReadWorld || TeleportActive) return;
            if (_waitingLocal is { } waiting)
            {
                if (combat || OnCloud()) { ForgetOldPath(); return; }
                ResumeLocal(waiting, now, choices);
                return;
            }
            if (combat && _route != null)
            {
                if (!_combatPaused)
                {
                    _combatPaused = true;
                    _camera.SetCombat(_route, true);
                    Withdraw();
                    _guide.Hold();
                    _sound.Stop();
                    Say("route.combatPause");
                }
                return;
            }
            if (_combatPaused && _route != null)
            {
                // Rebuild from the post-fight position. Only Guide can supply a new checked point.
                Withdraw();
                _camera.SetCombat(_route, false);
            }
            _combatPaused = false;
            if (_segments != null && _restoreControl && _route != null) return;
            if (_repeats.Held) return;
            if (_autoLeg != null && _autoLeg == _route && Targets.Navigation is { } automatic)
            {
                _autoLeg = null;
                if (!_world.CanUse(automatic.Id))
                {
                    ArmMovement(automatic);
                }
            }
            if (_route != null && FlightFrame(now, delta)) return;
            if (_route != null && WaitForPassage()) return;
            if (_route != null && TryFinishInteraction()) return;
            if (_walkRoute != null && !WalkFrame(now, delta)) StopWalk(true);
            if (_repair.Waiting) return;
            if (_route != null && WaitForNavigation(now, _route)) return;
            var prepared = _preparing;
            _preparing = null;
            _query.Tick(now, _walkRoute != null, prepared);
            if (_walkRoute != null && _query.OriginMoved)
            {
                if (!NativeWalkQuery.TryPlayerGround(out var at) || !RepairWalk(now, at)) StopWalk(true);
                return;
            }
            if (_route != null && Targets.Navigation is { } goal)
                Guide(now, delta, goal, _route, player, choices);
        }
        catch (Exception error)
        {
            _errors.Fault("exploration.frame", error);
            Pause();
        }
    }

    private RouteFollower? _jumpNotice, _warnedGap;
    private object? _spokenRoute;
    private WorldPoint? _checkedLanding;
    private WorldPoint _checkedTakeoff;
    private long _jumpCheckedAt;
    private bool _combatPaused;
    private bool _warnedUnsafe;
    private RouteRepeatGuard _repeats;
    private long? _floorMissingSince;
    private string _probeReason = "";
    private WalkBlock _probeBlock;
    private bool CheckRouteStep(WorldPoint next) => NativeWalkQuery.CheckAhead(next, out _, out _probeReason, out _probeBlock);
    private bool IsIntermediateLeg => _objective?.Kind == ObjectiveKind.Passage ||
        _journey.Phase == ShrinePhase.Approach;

    private bool RouteNotice(RouteFollower follow, WorldPoint feet, string? target, bool jump, string? edge = null)
    {
        if (target == null && !jump && edge == null) return false;
        bool sent = false;
        _reader.Post(session =>
        {
            if (!session.Ready || session.Menu.IsOpen) return;
            if (session.Directions.RouteNotice(follow, feet, Yaw, IsIntermediateLeg, target, jump, edge) is not { } line) return;
            session.Queue.Enqueue(edge == null ? SpeechPriority.Action : SpeechPriority.Urgent, Source, line);
            sent = true;
        });
        return sent;
    }
    private void HoldRepeatedRoute(long now, WorldPoint feet, RouteFollower? follow)
    {
        _query.TraceChange(now, follow?.Circling == true ? "绕同一引导点，暂停引导" : "重复受阻或折返，暂停引导", follow, feet);
        _autoJourney = false;
        _autoLeg = null;
        Withdraw();
        _sound.Stop();
        Post(SpeechPriority.Urgent, "route.loop", Array.Empty<object>());
    }

    private void Guide(long now, double delta, NearbyTarget target, object route, WorldPoint player, RouteOptions options)
    {
        if (_objective != null && (!_world.TryGetActor(target.Id,out var actor) || actor == null ||
            _objective == null || !MatchesObjective(_objective,actor)))
        {
            if (_route == route) LoseLeg();
            return;
        }
        if (_trackedLocal != null && _query.CurrentPath is { } path && _query.Current(target))
            _trackedLocal.Remember(path);
        var follow = _query.Follower;
        // Count only a completed, rejected search, never a waiting frame,
        // an unavailable interaction or a query invalidated by movement.
        if (_query.BlockedThisStep is WorldPoint blocked && _repeats.Reject(blocked, false))
        {
            HoldRepeatedRoute(now, blocked, null);
            return;
        }
        if (follow == null || !NativeWalkQuery.TryGuideFloor(out var feet, out var floor))
        {
            if (_walkRoute != null && (target.MissingItem || _walking.Active || _query.Failed || follow != null)) StopWalk(true);
            CancelProgress();
            _guide.Suspend();
            if (_walkRoute != null || options.Enabled("route.camera")) _camera.WatchManualInput(route, _world.Controller);
            _camera.Tick(route, player, null, delta, false);
            if (follow != null)
            {
                // Keep only the path geometry through a brief movement-component gap.
                // There is no steering, beacon or automatic input without a fresh floor.
                _floorMissingSince ??= now;
                follow.Suspend();
                _query.TraceChange(now, "暂时无法核实脚下站位，暂停引导");
                if (now - _floorMissingSince.Value >= 300) _query.Invalidate();
            }
            else _floorMissingSince = null;
            if (target.Route.Revision.HasValue && target.Route.State != RouteState.Reachable &&
                _unavailable != target.UnavailableKey)
            {
                _unavailable = target.UnavailableKey;
                Announce(_unavailable);
            }
            if (!_failCue && !target.MissingItem && (_query.Failed || target.Route.State == RouteState.Blocked))
            {
                _failCue = true;
                Sound(VolumeGroup.RouteFail);
            }
            return;
        }
        _floorMissingSince = null;
        _unavailable = null;
        _failCue = false;
        if (_walkRoute != null && (!_world.TryGetActor(target.Id,out _) || !_query.Current(target)))
        {
            if (_route == route && TryFinishInteraction()) return;
            StopWalk(true);
            if (_route==route) Withdraw();
            return;
        }
        bool enemy = target.Kind == NearbyKind.Enemy;
        bool usable = enemy ? target.InteractionMetres is double range &&
            player.DistanceTo(target.Position) <= range && _world.TryGetActor(target.Id,out var live) &&
            live is BGUCharacterCS unit && _world.Pawn is { } pawn && _world.Controller is { } controller &&
            global::WkAccess.A11yMod.TargetVisibility.Clear(pawn,controller,unit) :
            target.Kind == NearbyKind.Breakable ? target.InteractionMetres is double reach &&
            player.DistanceTo(target.Position)<=reach && _world.TryGetActor(target.Id,out var jar) &&
            jar!=null && NativeWalkQuery.AtBreakable(jar) :
            target.IsInteractable && _world.CanUse(target.Id);
        if (_route != route || Targets.Navigation != target) return;
        Func<WorldPoint,bool> clear = floor.Clear;
        var state = follow.Update(feet, usable, _query.Current(target), now, clear,
            _walkRoute == null ? floor.Reconnect : null,
            _walkRoute == null ? floor.CheckBend : null);
        if (state == RouteProgress.OnRoute)
            follow.AimAlongRun(feet, clear, manualWalk: _walkRoute == null);
        // The player's actual velocity may point away from a nearby planned jump.
        // Stop automatic movement at every measured edge, including the planned gap.
        string? gapWarning = null;
        if (_world.Pawn is { } moving && NativeWalkQuery.ProbeAhead(moving, true) is
            { Kind: AheadKind.Drop or AheadKind.MissingSupport } risk)
        {
            _autoJourney = false;
            StopWalk();
            if (!follow.OnPlannedGap(feet, risk.Edge))
            {
                _query.TraceChange(now, "行进方向探测到落差或缺少支撑", follow, feet);
                Withdraw();
                _guide.Hold();
                _sound.Stop();
                if (!_warnedUnsafe && _reader.Labels is { } labels)
                    _warnedUnsafe = Post(SpeechPriority.Urgent,"route.edge",new object[] {risk.Describe(labels)});
                return;
            }
            if (!ReferenceEquals(_warnedGap, follow) && _reader.Labels is { } words)
                gapWarning = string.Format(words["route.edge"], risk.Describe(words));
        }
        if (_progressQuery != null && ((_queriedGuide.Sample ? follow.NextSample : follow.Next) is not WorldPoint current ||
            _queriedGuide.Point.DistanceTo(current) != 0)) CancelProgress();
        if (state == RouteProgress.VerifiedArrival)
        {
            FinishArrival(route, target, enemy, player);
            return;
        }
        var newTarget = ReferenceEquals(_spokenRoute, route) ? null : target.Name;
        if (follow.JumpLanding is WorldPoint landing)
        {
            _autoJourney = false;
            StopWalk();
            _guide.Suspend();
            bool first=_checkedLanding is not WorldPoint old || old.DistanceTo(landing)>.01;
            if (first || feet.DistanceTo(_checkedTakeoff)>.02 || now-_jumpCheckedAt>=200 || now<_jumpCheckedAt)
            {
                if (!NativeWalkQuery.CheckJump(landing))
                {
                    Withdraw();
                    if (!_warnedUnsafe) _warnedUnsafe=Say("route.hold");
                    return;
                }
                _checkedLanding=landing;
                _checkedTakeoff=feet;
                _jumpCheckedAt=now;
            }
            _warnedUnsafe = false;
            if (RouteNotice(follow, feet, newTarget, first || gapWarning != null, gapWarning))
            {
                _spokenRoute = route;
                if (gapWarning != null) _warnedGap = follow;
            }
            _camera.Tick(route,feet,landing,delta,options.Enabled("route.camera"));
            return;
        }
        bool jumpSoon = follow.ToJump.HasValue && !ReferenceEquals(_jumpNotice, follow);
        if (follow.Next != null && RouteNotice(follow, feet, newTarget, jumpSoon, gapWarning))
        {
            _spokenRoute = route;
            if (jumpSoon) _jumpNotice = follow;
            if (gapWarning != null) _warnedGap = follow;
        }
        if (!follow.ApproachingTurn) _guide.Turn(null);
        if (follow.Cue is RouteCue.Left or RouteCue.Right)
        {
            // The follower identifies each corner, including consecutive turns in one direction.
            _guide.Turn(_reader.Labels?["route.cue." + follow.Cue]);
            Sound(VolumeGroup.Turn);
        }
        else if (follow.Cue is not (RouteCue.None or RouteCue.Jump or RouteCue.Bridge))
        {
            string key = "route.cue." + follow.Cue;
            if (_lastCue != key || now - _lastCueAt >= 5000)
            {
                Announce(key);
                _lastCue = key;
                _lastCueAt = now;
            }
        }
        if (follow.Replan)
        {
            if (_walkRoute != null && _walking.CanRejoin(now,feet) && follow.DeferContact(now, floor.Obstruction))
            {
                // No new input, turn or tone until the contact is remeasured.
                CancelProgress();
                _guide.Suspend();
                _camera.Tick(route,feet,null,delta,false);
                _query.TraceChange(now, "收回输入，下一帧复测原受阻点，" + floor.Reason, follow, feet, true);
                return;
            }
            if (_repeats.Reject(feet, follow.Circling))
            {
                HoldRepeatedRoute(now, feet, follow);
                return;
            }
            _query.TraceChange(now, follow.UnsafeStep ? floor.Reason :
                state == RouteProgress.ClearlyOffRoute ? "偏离路线" : "当前位置未接回相邻路段", follow, feet);
            if (WalkRepair.CanRetry(follow.UnsafeStep, floor.Obstruction) && RepairWalk(now,feet)) return;
            if (_walkRoute != null) StopWalk(true);
            Withdraw(keepRetry: !follow.UnsafeStep && _walkRoute == null);
            if (follow.UnsafeStep)
            {
                _guide.Hold();
                _sound.Stop();
                if (!_warnedUnsafe)
                    _warnedUnsafe = Post(SpeechPriority.Urgent,"route.hold",Array.Empty<object>());
            }
            return;
        }
        if (follow.Next is not WorldPoint next)
        {
            StopWalk(true);
            _guide.Suspend();
            _camera.Tick(route, player, null, delta, false);
            return;
        }

        _warnedUnsafe = false;
        _repeats.Progress(feet);
        _query.ReportProgress(target);
        var steer = follow.NextSample ?? next;
        _guide.Follow(feet, steer, follow.Grade, Yaw, options.Enabled("route.sonar"));
        _camera.Tick(route, feet, steer, delta, _walkRoute != null || options.Enabled("route.camera"));
        if (_walkRoute != null) WalkStep(route,target,feet,now,delta,usable);
    }

    private void Sound(VolumeGroup group)
    {
        _sound.PlayOnce(group);
    }

    private bool Say(string key, params object[] args) => Post(SpeechPriority.Action, key, args);
    private void Announce(string key, params object[] args) => Post(SpeechPriority.Ambient, key, args);
    private bool Post(SpeechPriority priority, string key, object[] args)
    {
        if (_reader.Labels is not { } text) return false;
        string words = string.Format(text[key], args);
        return _reader.Post(session =>
        {
            if (!session.Menu.IsOpen) session.Queue.Enqueue(priority, Source, words);
        });
    }

    private void Lost(NearbyId id)
    {
        if (id != _locked) return;
        if (_segments == null && _world.StreamingLoss == id && _trackedLocal is { } memory &&
            memory.Id == id && Targets.Scene == id.Scene)
        {
            Stop();
            _waitingLocal = memory;
            _resolveAt = 0;
            Say("route.missing", memory.Name);
            return;
        }
        LoseLeg();
    }

    private void CancelProgress()
    {
        if (_progressQuery == null) return;
        _progressQuery.Cancel();
        _progressQuery = null;
        _reader.Post(s => s.Queue.Cancel("navigation.progress"));
    }

    private void Withdraw(bool keepRetry = false)
    {
        _meshSince = null;
        _floorMissingSince = null;
        StopWalk();
        StopFlight();
        CancelProgress();
        _query.Invalidate(keepRetry);
        _checkedLanding=null;
        _warnedGap=_jumpNotice=null;
        _guide.Suspend();
        if (_route != null) _camera.Tick(_route, default, null, 0, false);
    }

    private void Stop(bool arrived = false)
    {
        _repeats = default;
        _failCue = _atLastStand = false;
        _trackedLocal = _waitingLocal = null;
        _oldQuery = null;
        _oldPath = null;
        _autoLeg = null;
        _objective = null;
        _combatPaused = _passagePaused = false;
        _stationAnchor = false;
        Targets.StopNavigation();
        _locked = null;
        _route = null;
        _spokenRoute = null;
        _warnedUnsafe = false;
        _unavailable = null;
        _lastCue = null;
        _camera.Reset();
        Withdraw();
        _sound.Stop();
        if (!arrived) _guide.ResetRoute();
        _reader.Post(s => s.Queue.Cancel(Source));
    }

    private void Pause()
    {
        if (_waitingFor != null) JourneyWake();
        if (_direct != null || _search != null) RetryJourney();
        _direct = null;
        _live = false;
        _anchorComparison = null;
        if (_walkRoute != null || _cruise != null || _autoLeg != null) _autoJourney = false;
        _autoLeg = null;
        _search = null;
        Withdraw();

        if (_waitingLocal != null) ForgetOldPath();
        _world.Pause();
        _sound.Stop();
        _interactions.Clear();
        _terrain.Pause();
        _access.Clear();
        _reader.Post(s => s.Queue.Cancel(Source));
    }

    public void Travel(bool loading)
    {
        _loading = loading;
        _teleportNow = -1;
        ClearTeleport();
        _reader.Stations?.Invalidate();
        // Only the game's acknowledged transfer can span a loading screen.
        // An open shrine list or an unsubmitted choice cannot authorize a new map.
        if (!loading && _journey.Phase is ShrinePhase.Approach or ShrinePhase.CheckList or ShrinePhase.Manual)
            _journey.Cancel();
        _journey.Travel(loading);
        RetryJourney();
        Stop();
        Pause();
        _terrain.Clear();
        _world.Clear();
        _regions.Suspend();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        EndJourney();
        Targets.Invalidated -= Lost;
        Travel(true);
        _journey.Dispose();
        _interactions.Dispose();
        _access.Dispose();
        _world.Dispose();
        _map?.Dispose();
        _regions.Dispose();
        _terrain.Dispose();
        _sound.Dispose();
    }
}
