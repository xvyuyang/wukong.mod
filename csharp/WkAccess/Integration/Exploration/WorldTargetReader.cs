using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using b1;
using B1UI;
using UnrealEngine.Engine;
using UnrealEngine.Runtime;
using WkAccess.Core.Exploration;


using WkAccess.Core.Settings;
using WkAccess.Core.Navigation;
using WkAccess.Core.Runtime;
using WkAccess.Core.Speech;
using WkAccess.Speech;

namespace WkAccess.Exploration;

internal sealed class WorldTargetReader : IDisposable
{
    private sealed class Entry
    {
        public readonly NearbyId Id;
        public readonly AActor Actor;
        public Entry(NearbyId id, AActor actor) => (Id, Actor) = (id, actor);
    }
    private readonly RouteContext _reader;
    private readonly RuntimeDiagnostics _errors;
    private readonly Action<NearbyTarget> _refresh;
    private readonly Dictionary<NearbyId, Entry> _live = new();
    private readonly ConditionalWeakTable<AActor, Entry> _instances = new();
    private BUS_GSEventCollection? _events;
    private UWorld? _world;
    private long _generation, _nextRefresh, _nextPrune;
    private bool _disposed;

    internal void Relocated() => _nextRefresh = _nextPrune = 0;
    // Called on the existing best-interaction edge. Do not read or keep
    // an actor from this callback. Resolve the active target again next tick.
    internal bool RefreshIfNavigation(AActor actor)
    {
        if (Targets.Navigation is not { } target || !_live.TryGetValue(target.Id, out var entry) ||
            !ReferenceEquals(entry.Actor, actor)) return false;
        _nextRefresh = 0;
        return true;
    }
    private SpeechQuery? _speech;
    private NearbyId? _spoken;
    private const string Source = "exploration.nearby";
    internal APawn? Pawn { get; private set; }
    internal APlayerController? Controller { get; private set; }
    public WorldPoint? Player { get; private set; }
    public NearbyTargets Targets { get; } = new();


    public WorldTargetReader(RouteContext reader, RuntimeDiagnostics errors)
    {
        _reader = reader;
        _errors = errors;
        _refresh = Refresh;
        Targets.Invalidated += Remove;
    }

    private static WorldPoint Location(AActor actor)
    {
        var p = actor.GetActorLocation();
        return WorldPoint.FromCentimetres(p.X, p.Y, p.Z);
    }

    public void Tick(long now)
    {
        if (_disposed || !FThreading.IsInGameThread()) return;
        try
        {
            var context = GSG.Context;
            var controller = context == null || context.IsDestroyed ? null :
                UGSE_EngineFuncLib.GetFirstLocalPlayerController(context);
            var pawn = controller == null || controller.IsDestroyed ? null : controller.GetControlledPawn();
            if (pawn == null || pawn.IsDestroyed || pawn.World == null || pawn.World.IsDestroyed)
            {
                if (Pawn != null) Clear();
                return;
            }
            if (!ReferenceEquals(pawn, Pawn) || !ReferenceEquals(_world, pawn.World) ||
                !ReferenceEquals(controller, Controller))
            {
                Clear();
                Controller = controller;
                Pawn = pawn;
                _world = pawn.World;
            }
            if (_events == null && BUS_EventCollectionCS.Get(pawn) is { } events)
            {
                _events = events;
                events.Evt_EnterInteractiveArea += AreaChanged;
                events.Evt_LeaveInteractiveArea += AreaChanged;
                events.Evt_PlayerCollectedV2 += Collected;
            }
            var point = Location(pawn);
            if (!point.Valid) { Clear(); return; }
            Player = point;
            Targets.SetPlayer(point);
            if (now >= _nextRefresh)
            {
                _nextRefresh = now + global::WkAccess.Core.Runtime.ReadRequests.BackgroundInterval;
                Targets.RefreshTracked(_refresh);
            }
            // The upstream scanner owns the candidate list. Only revisit objects
            // actually used by an interaction, selection or navigation request.
            if (now >= _nextPrune)
            {
                _nextPrune = now + 2000;
                if (_live.Count > 0)
                {
                    List<NearbyId>? lost = null;
                    foreach (var entry in _live.Values)
                        if (entry.Actor.IsDestroyed || entry.Actor.IsActorBeingDestroyed() ||
                            !ReferenceEquals(entry.Actor.World, _world))
                            (lost ??= new List<NearbyId>()).Add(entry.Id);
                    if (lost != null) foreach (var id in lost) Unloaded(id);
                }
            }
            if (_spoken is { } spoken && Targets.Selected?.Id != spoken) CancelSpeech();

        }
        catch (Exception error)
        {
            _errors.Fault("exploration.scan", error);
        }
    }

    private void AreaChanged(AActor actor)
    {
        if (!_disposed && global::WkAccess.Integration.Journey.WorldReady && FThreading.IsInGameThread()) Observe(actor);
    }

    internal NearbyId? StreamingLoss { get; private set; }

    private void Unloaded(NearbyId id)
    {
        StreamingLoss = id;
        try { Targets.Remove(id); }
        finally { StreamingLoss = null; }
    }

    private void Collected(AActor actor)
    {
        if (!_disposed && global::WkAccess.Integration.Journey.WorldReady && FThreading.IsInGameThread() &&
            actor != null && _instances.TryGetValue(actor, out var entry))
            Targets.Remove(entry.Id);
    }

    private void Remove(NearbyId id)
    {
        if (_live.TryGetValue(id, out var entry))
        {
            _instances.Remove(entry.Actor);
            _live.Remove(id);
        }
        if (_spoken == id) CancelSpeech();
    }

    internal NearbyTarget? Observe(AActor actor, bool registeredStation = false, RouteStartTrace? trace = null)
    {
        if (ReferenceEquals(actor, null) || Player is not WorldPoint player || Pawn == null ||
            _reader.Labels is not { } text || ReferenceEquals(actor, Pawn))
        { trace?.Mark("目标或角色上下文无效"); return null; }
        _instances.TryGetValue(actor, out var previous);
        try
        {
            if (actor.IsDestroyed || actor.IsActorBeingDestroyed() || !ReferenceEquals(actor.World, _world))
            {
                trace?.Mark("目标正在销毁或不在当前世界");
                if (previous != null) Unloaded(previous.Id);
                return null;
            }
            var point = Location(actor);
            if (actor.Hidden)
            {
                trace?.Mark("目标隐藏");
                if (previous != null && actor is BGUCharacterCS unit && BGUFunctionLibraryCS.BGUIsUnitDead(unit))
                    Targets.Remove(previous.Id);
                else if (previous != null) Unloaded(previous.Id);
                return null;
            }
            if (!point.Valid) trace?.Mark("目标位置无效");
            else if (!registeredStation && point.DistanceTo(player) > Targets.Range &&
                (previous == null || !Targets.Pinned(previous.Id)))
                trace?.Mark($"超出范围 {point.DistanceTo(player):F1}/{Targets.Range:F1}米");
            else if (WorldTargetReaderData.Describe(actor, Pawn, text, out var category, out var kind, out var name,
                    out var distance, out var available, out var details, out var missingItem, trace))
            {
                var id = previous?.Id ?? new NearbyId(Targets.Scene, actor.GetPathName(), ++_generation);
                var target = Targets.Observe(id, name, point, category, kind, distance, available, details, missingItem);
                if (target == null) { trace?.Mark("目标名称、标识或代次无效"); return null; }
                if (previous == null)
                {
                    previous = new Entry(id, actor);
                    _instances.Add(actor, previous);
                    _live.Add(id, previous);
                }
                return target;
            }
            if (previous != null) Targets.Remove(previous.Id);
            return null;
        }
        catch (Exception error)
        {
            if (previous != null) Targets.Remove(previous.Id);
            trace?.Mark("读取异常 " + error.GetType().Name);
            _errors.Fault("exploration.actor", error);
            return null;
        }
    }

    private void Refresh(NearbyTarget? target)
    {
        if (target != null && _live.TryGetValue(target.Id, out var entry)) Observe(entry.Actor);
    }

    public bool TryGetActor(NearbyId id, out AActor? actor, RouteStartTrace? trace = null)
    {
        actor = null;
        if (_disposed || !FThreading.IsInGameThread() || id.Scene != Targets.Scene ||
            !_live.TryGetValue(id, out var entry))
        { trace?.Mark("目标已离开本场景或登记消失"); return false; }
        trace?.Mark("目标实例已变化");
        if (Observe(entry.Actor, trace: trace)?.Id != id) return false;
        actor = entry.Actor;
        return true;
    }

    internal BPC_PlayerInteractData? ReadSelection() => ReadSelection(Controller);

    private static BPC_PlayerInteractData? ReadSelection(APlayerController? controller)
    {
        var state = controller?.PlayerState;
        return state == null || state.IsDestroyed ? null : BGU_DataUtil.GetUnPersistentReadOnlyData<BPC_PlayerInteractData>(state);
    }

    public bool CanUse(NearbyId id) => TryGetActor(id,out var actor) && actor!=null &&
        Targets.Find(id) is { } target && IsCurrentInteraction(actor,target);

    internal bool IsCurrentInteraction(AActor actor, NearbyTarget target) =>
        target.IsInteractable && SelectedForInteraction(Controller, actor);

    internal static bool SelectedForInteraction(APlayerController? controller, AActor actor)
    {
        if (BGU_DataUtil.GetReadOnlyData<BUC_InteractData>(actor) is not { bIsInteracting:false } data ||
            !WorldTargetReaderData.Focused(data)) return false;
        var selection = ReadSelection(controller);
        return selection != null && !selection.IsInInteraction() &&
            ReferenceEquals(selection.BestInteractEntityRef?.Actor(), actor);
    }

    public bool Describe(bool combat = false)
    {
        if (_disposed || !FThreading.IsInGameThread()) return false;
        Refresh(Targets.Selected);
        return Targets.Selected != null && Announce(Targets.Selected, combat, true);
    }

    private bool Announce(NearbyTarget? target, bool combat, bool details = false)
    {
        if (Player is not WorldPoint player || _reader.Labels is not { } labels) return false;
        if (target == null) return Speak(null, labels["nearby.empty"]);
        string label = NearbyTargets.Label(labels, new DirectionText(labels), player, target, combat);
        if (details && target.Details.Length != 0) label += labels["speech.fieldSeparator"] + target.Details;
        if (!Speak(target.Id, label)) return false;
        return true;
    }

    private bool Speak(NearbyId? id, string message)
    {

        _speech?.Cancel();
        _spoken = id;
        var token = _speech = new SpeechQuery();
        return _reader.Post(session => token.Deliver(session, Source, message));
    }

    private void CancelSpeech()
    {

        if (_speech == null) return;
        _speech.Cancel();
        _speech = null;
        _spoken = null;
        _reader.Post(session => session.Queue.Cancel(Source));
    }

    private void ResetTracking()
    {
        Player = null;
        _nextRefresh = _nextPrune = 0;
        CancelSpeech();
    }

    public void Pause()
    {
        ResetTracking();
        Targets.PauseTracking();
    }

    public void Clear()
    {
        if (_events != null)
        {
            _events.Evt_EnterInteractiveArea -= AreaChanged;
            _events.Evt_LeaveInteractiveArea -= AreaChanged;
            _events.Evt_PlayerCollectedV2 -= Collected;
            _events = null;
        }
        ResetTracking();
        _world = null;
        Pawn = null;
        Controller = null;
        Targets.Clear();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Clear();
        Targets.Invalidated -= Remove;


    }
}
