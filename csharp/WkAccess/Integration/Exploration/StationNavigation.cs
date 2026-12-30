using System;
using WkAccess.Core.Exploration;
using WkAccess.Core.Settings;
using WkAccess.Core.Speech;

namespace WkAccess.Exploration;

internal sealed partial class ExplorationSession
{
    private readonly ShrineJourney _journey;
    private ShrinePhase _previousPhase;
    private bool _stationAnchor, _autoJourney, _comparedLocal;
    private object? _autoLeg;
    private StationSearch? _search;
    private long _searchRevision, _nextLanding;

    // A route lookup or a one-off teleport alone must not enable cancellation.
    internal object? MenuRoute => (object?)_segments ?? _waitingLocal ?? _route;
    internal string? LocalRouteName => _waitingLocal?.Name ?? Targets.Navigation?.Name;

    private void CancelDirections()
    {
        global::WkAccess.BM.Navigation.RouteFollower.ReleaseOwner();
        EndJourney();
        _direct = null;
        _search = null;
        _journey.Cancel();
        Stop();
    }

    private bool StartWalking(NearbyTarget target, bool anchor = false)
    {
        if (!Targets.StartNavigation(target.Id)) return false;

        _repeats = default;
        _stationAnchor = anchor;
        _locked = target.Id;
        _trackedLocal = _segments == null && !anchor ? CaptureLocal(target) : null;
        _route = _guide.BeginRoute();
        _camera.Begin(_route);
        if (_autoJourney && _segments != null) _autoLeg = _route;
        Sound(global::WkAccess.Core.Settings.VolumeGroup.RouteStart);
        return true;
    }

    private NearbyTarget? ResolveStation(int map, int id)
    {
        if (map != StationSearch.Map || StationSearch.Registered(_world, id) is not { } actor) return null;
        var station = _world.Observe(actor, registeredStation: true);
        return station is { Kind: NearbyKind.Shrine, InteractionMetres: > 0 } ? station : null;
    }

    private void UpdateStations(long now, RouteOptions choices, bool combat)
    {
        var commands = _reader.Stations;
        if (commands == null) return;
        commands.Ready(Targets.Scene);
        var preference = ShrineSearch.Preference(choices["route.preference"]);
        try
        {
            if (_journey.Phase != _previousPhase)
            {
                _previousPhase = _journey.Phase;
                if (_previousPhase == ShrinePhase.Paused) Announce("story.paused");
                if (_previousPhase == ShrinePhase.CheckTarget)
                {
                    _nextLanding = now;
                    Announce("story.wait");
                }
            }
            if (commands.Take(Targets.Scene) is { } request)
            {
                if (request.Operation == StoryOperation.Query && (_search != null || _direct != null))
                    Say("route.checking");
                else RequestStation(request, preference);
            }
            if (_journey.Phase == ShrinePhase.CheckTarget && now >= _nextLanding)
            {
                _nextLanding = now + global::WkAccess.Core.Runtime.ReadRequests.BackgroundInterval;
                ResumeStation();
            }
            UpdateJourney(now, preference, combat);
            if (combat && _segments != null) return;
            DirectTick(preference);
            if (_search is { } search && search.Step(preference, _journey))
            {
                _search = null;
                if (search.Changed) Say("story.changed");
                else FinishSearch(search);
            }
        }
        catch (Exception error)
        {
            _errors.Fault("story.route", error);
            _direct = null;
            _search = null;
            if (_segments != null) { _tries = 0; Stop(); }
            Say("story.unverified");
        }
    }

    private void RequestStation(StoryRequest request, ShrinePreference preference)
    {
        var station = request.Station;
        JourneyLog($"F2 请求={request.Operation}，站点={station.Id}，目标={station.Name}，目标地图={station.Objective?.Level ?? station.MapId}");
        if (request.Operation == StoryOperation.Cancel)
        {
            CancelDirections();
            Say("route.cancel");
            return;
        }
        bool query = request.Operation == StoryOperation.Query;
        if (!station.CanRoute) { Say("story.noObjective"); return; }
        if (!ShrineJourney.Identity(out string save, out int cycle)) { Say("story.unverified"); return; }
        var trip = new MapJourney(station, save, cycle);
        int map = StationSearch.Map;
        if (request.Operation == StoryOperation.Teleport)
        {
            if (Combat || map != trip.FinalMap || TeleportActive)
            { TeleportNotice("unverified"); return; }
            // A pending segment must never consume or defer this explicit request.
            CancelDirections();
            if (station.Objective is { } destinationGoal)
                _direct = new DirectRequest(destinationGoal, false, Targets.Scene, request);
            else if (station.HasAnchor && StationSearch.Registered(_world, station.ShrineId) is { } shrine &&
                _world.Observe(shrine, registeredStation:true) is { } shrineTarget)
                TeleportStation(request, shrineTarget, shrine);
            else TeleportNotice("unverified");
            return;
        }
        if (query && map != trip.FinalMap)
        {
            ReadPassage(trip, map);
            var leg = trip.Next(map, false, true, out var gate);
            if (gate != null) _direct = new DirectRequest(gate, false, Targets.Scene);
            else if (leg == JourneyLeg.Transfer)
            {
                var allowed = preference == ShrinePreference.WalkOnly ? null : _regions.ReadDestinations();
                if (trip.Crossing(map,allowed,preference,out var point) is { } entry)
                    _direct = new DirectRequest(entry,false,Targets.Scene);
                else if (point!=null)
                    _search = new StationSearch(_world,_errors,_map,request,point,++_searchRevision,preference,allowed);
                else Say("journey.query", station.Name);
            }
            else Say("journey.query", station.Name);
            return;
        }
        if (query && station.Objective is { } goal)
        {
            _direct = new DirectRequest(goal, false, Targets.Scene);
            return;
        }
        if (!query)
        {
            CancelDirections();
            _segments = trip;
            _autoJourney = request.Operation == StoryOperation.AutoWalk;
            WatchJourney();
            RetryJourney();
            return;
        }
        if (!station.HasAnchor || RegionReader.Point(station.ShrineId) is not { } destination ||
            destination.MapId != station.MapId)
        {
            Say("story.noAnchor");
            return;
        }
        _search = new StationSearch(_world, _errors, _map, request, destination, ++_searchRevision, preference,
            preference == ShrinePreference.WalkOnly ? null : _regions.ReadDestinations());
        Say("story.check", destination.Name);
    }

    private void FinishSearch(StationSearch search)
    {
        if (_reader.Labels is not { } labels) return;
        var destination = search.Destination;
        var plan = search.Finish(_regions.ReadDestinations(), _journey);
        string anchor = string.Format(labels["story.anchor"], destination.AreaName, destination.Name);
        if (search.Request.Operation == StoryOperation.Query)
        {
            SpeakRoute(anchor + "\n" + plan.Describe(labels));
            return;
        }
        Depart(destination, plan);
    }

    private void Depart(TravelPoint destination, ShrineRoute plan)
    {
        if (_reader.Labels is not { } labels || _segments == null) return;
        string anchor = string.Format(labels["story.anchor"], destination.AreaName, destination.Name);
        _tries = 0;
        if (plan.Start is not { } first || plan.End?.Point.Id != destination.Id)
        {
            Say(plan.Restricted ? "shrine.restricted" : "story.noDeparture");
            return;
        }
        var source = ResolveStation(first.Point.MapId, first.Point.Id);
        if (source == null || (first.Walk.WalkingMetres == 0 && !_world.CanUse(source.Id)))
        {
            Say("story.changed");
            return;
        }
        if (_journey.Phase is not (ShrinePhase.Idle or ShrinePhase.Paused)) _journey.Cancel();
        if (!_journey.Begin(_segments.Station.Id, destination.MapId, plan))
        {
            Say("story.unverified");
            return;
        }
        if (_journey.Phase == ShrinePhase.Approach && !StartWalking(source))
        {
            _journey.Cancel();
            Say("story.changed");
            return;
        }
        SpeakRoute(anchor + "\n" + plan.Describe(labels));
    }

    private void SpeakRoute(string line) => _reader.Post(session =>
    {
        if (!session.Menu.IsOpen) session.Queue.Enqueue(SpeechPriority.Action, Source, line);
    });

    private void ResumeStation()
    {
        // Never keep the previous pawn, object path or scan row across travel.
        string? id = _journey.PendingTargetId;
        int map = _journey.TargetMapId;
        if (id == null || _segments is not { } trip || trip.Station.Id != id || !trip.AcceptsLandingMap(map))
        {
            _journey.Recheck(null, invalid: true);
            return;
        }
        if (_journey.Recheck(id) is not { } request || request.MapId != map || request.Goal.Id != id) return;
        Stop();
        RetryJourney();
    }
}
