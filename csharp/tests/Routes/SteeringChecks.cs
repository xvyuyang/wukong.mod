using WkAccess.Core.Exploration;
using WkAccess.Core.Navigation;
using WkAccess.Core.Input;
using static WkAccess.Checks.GestureChecks;

namespace WkAccess.Checks;

// A synthetic corridor of the logged length, not a reconstruction of a native
// path. Move only by the yaw from the previous frame and the requested speed.
internal static class SteeringChecks
{
    internal static void Run()
    {
        var line = Enumerable.Range(0, 84).Select(i => new WorldPoint(Math.Min(i * .4,32.9),0,0)).ToArray();
        var path = RoutePlanner.Native(51, new[] { line });
        int count = 0;
        foreach (int hz in new[] { 30, 60, 120 })
        foreach (double yaw in new[] { -179d, -90, 0, 90, 180 })
        foreach (double speed in new[] { 3d, 6 })
        {
            Travel(path, hz, yaw, speed, new WorldPoint(0,.7,0), false);
            Travel(path, hz, yaw, speed, default, true);
            count += 2;
        }
        var corner = Enumerable.Range(0,41).Select(i => i < 20 ? new WorldPoint(i*.4,0,0) :
            new WorldPoint(8,(i-20)*.4,0)).ToArray();
        var bend = RoutePlanner.Native(51,new[] { corner });
        foreach (int hz in new[] { 30, 60, 120 })
        {
            Travel(bend, hz, 180, 5, default, true);
            Travel(bend, hz, 0, 5, default, false);
        }
        var cue = new RouteFollower(bend);
        var near = new WorldPoint(7.25,0,0);
        // Start within the allowed query displacement for this corner test.
        cue.Update(new WorldPoint(4,0,0),false,true,20,_=>true);
        cue.Update(near,false,true,30,_=>true);
        cue.AimAlongRun(near,_=>true,true);
        Require(cue.NextSample is { X: <= 8, Y: 0 }, "lookahead cut a corner");
        var guard = new RouteFollower(path);
        var side = new WorldPoint(4,.7,0);
        guard.Update(side,false,true,40,_=>true,_=>null);
        var original = guard.NextSample;
        guard.AimAlongRun(side,_=>false,true);
        Require(original is { X: >4 } && guard.NextSample?.X == original.Value.X,
            "blocked preview stole the previous verified sample");
        guard.AimAlongRun(side,_=>true,true);
        Require(guard.NextSample is WorldPoint ahead && ahead.X > 4.7 &&
            ahead.DistanceTo(side) <= RouteFollower.LiveReach, "steering led back to the old origin");
        Console.WriteLine($"Steering: {count} straight runs and 6 corners reached the interaction radius.");
        BlockedShortcut();
        TightTurn();
        RepeatedFailures();
        SideApproach(path, bend);
        GateRecovery();
        Gate();
    }

    private static void TightTurn()
    {
        // Synthetic tight bend from the original 10-second orbit reproduction.
        var points = new List<WorldPoint> { default, new(.275,0,0), new(.55,0,0) };
        for (int j=1;j<=30;j++) points.Add(new(.55,.35*j,0));
        var path = RoutePlanner.Native(51,new[] {points.ToArray()});
        foreach (int hz in new[] {30,60,120}) Travel(path,hz,-116.6,5,default,false);
        foreach (var mode in new[] {"clear","wall","another floor","no exit","automatic"})
        {
            var f = new RouteFollower(path);
            var feet = new WorldPoint(.55,.55,mode=="another floor"?1:0);
            bool Clear(WorldPoint p) => mode switch {
                "wall" => p.Y > 0,
                "no exit" => p.Y == 0,
                _ => true
            };
            f.Update(default,false,true,0,_=>true);
            f.Update(feet,false,true,10,Clear,mode=="automatic"?null:_=>null);
            Require((f.CurrentPoint>1)==(mode=="clear"),"invalid exit recovery "+mode);
        }

        // No distinct exit to join. Do not keep steering around the same point.
        var loop = new RouteFollower(RoutePlanner.Native(51,new[] {new[] {new WorldPoint(-.6,0,0),default}}));
        for (int n=0;n<=36 && !loop.Replan;n++)
        {
            double angle=n*Math.PI/18;
            loop.Update(new(.6*Math.Cos(angle),.6*Math.Sin(angle),0),false,true,n*16,_=>true,_=>null);
        }
        Require(loop.Replan && loop.Circling && loop.NextSample==null && loop.Next==null,
            "manual orbit retained a cue");
    }

    private static void RepeatedFailures()
    {
        var guard = new RouteRepeatGuard();
        // Measured positions at consecutive rejected first segments, 22:02:45–52.
        WorldPoint a=new(-601.01,210.52,-21.28), b=new(-599.86,209.66,-21.48);
        WorldPoint c=new(-601.00,210.51,-21.28), d=new(-599.91,209.69,-21.47);
        Require(!guard.Reject(a,false) && !guard.Reject(b,false) && !guard.Reject(c,false) &&
            guard.Reject(d,false) && guard.Held,"alternating obstruction did not pause");
        guard=default;
        Require(!guard.Held && !guard.Reject(a,false) && !guard.Reject(b,false) &&
            !guard.Reject(c,false) && !guard.Reject(new(d.X,d.Y,d.Z+3),false),"merged different floors");
        guard=default;
        Require(!guard.Reject(a,false) && !guard.Reject(c,false),"first retry blocked");
        guard.Progress(new(a.X+10,a.Y,a.Z));
        Require(!guard.Reject(a,false) && !guard.Reject(c,false) && guard.Reject(a,false),
            "stale failure or unbounded retry");
        guard=default;
        Require(guard.Reject(b,true) && guard.Held,"orbit not held");
        Console.WriteLine("Tight bend, blocked exit, orbit, repeated obstruction and logged A-B-A-B passed.");
    }

    private static void GateRecovery()
    {
        // Map 24, gate 2033, 21:25. Only the feet and two adjacent samples
        // were logged. Inject a blocked step on each geometry, including the
        // two places where the actual rejection was farther along during braking.
        Check(3361, new(-453.34,-549.36,-3.95), new(-453.16,-549.47,-3.92), new(-452.69,-549.75,-3.88));
        Check(11143,new(-443.84,-554.98,-3.83), new(-443.65,-555.13,-3.80), new(-443.21,-555.48,-3.85));
        Check(23646,new(-441.43,-557.97,-3.75), new(-441.22,-558.10,-3.72), new(-440.79,-558.34,-3.67));
        Console.WriteLine("Gate recovery: 3 logged local geometries with simulated obstructions and replacement paths passed.");

        static void Check(long ms, WorldPoint feet, WorldPoint via, WorldPoint next)
        {
            var command = new object();
            var walk = new WalkSimulation();
            double dx = next.X - via.X, dy = next.Y - via.Y;
            var start = new WorldPoint(via.X - dx,via.Y - dy,via.Z);
            var old = RoutePlanner.Native(61,new[] { new[] { start, via, next } });
            var guide = new RouteFollower(old);
            int checks = 0;
            bool BlockNext(WorldPoint p)
            {
                if (p.DistanceTo(next) != 0) return true;
                ++checks;
                return false;
            }
            Require(guide.Update(feet,false,true,ms,BlockNext) == RouteProgress.Unknown &&
                checks == 1 && guide.UnsafeStep && guide.NextSample == null, $"gate probe skipped at {ms}");
            Require(walk.Start(old,command) &&
                walk.Sample(command,61,ms,feet,feet.BearingTo(next,0)!.Value,0,false,BlockNext) == WalkDecision.Stopped &&
                checks == 2 && !walk.Active, $"gate motion crossed a blocked sample at {ms}");

            var repair = new WalkRepair();
            Require(repair.Begin(ms,feet,.3) && repair.Observe(ms+90,via,false) && repair.Waiting &&
                repair.Observe(ms+180,via,false) && repair.Observe(ms+270,via,true) && repair.Waiting &&
                repair.Observe(ms+310,via,true) && !repair.Waiting, $"gate did not wait for rest at {ms}");
            Require(walk.Sample(command,61,ms+320,via,0,0,false,_=>true) == WalkDecision.Stopped,
                "settling alone resurrected the old route");

            // Synthetic detour to the same local endpoint. Retain the command
            // identity but replace both followers and the route revision.
            var side = new WorldPoint(via.X+.5*dx-.4*dy,via.Y+.5*dy+.4*dx,(via.Z+next.Z)*.5);
            var replacement = RoutePlanner.Native(62,new[] { new[] { via, side, next } });
            guide = new RouteFollower(replacement);
            Require(walk.Start(replacement,command), "verified replacement rejected");
            WalkDecision Step(int elapsed, WorldPoint at, WorldPoint aim, bool usable = false)
            {
                bool Clear(WorldPoint p) => at.DistanceTo(p) <= RouteFollower.LiveReach &&
                    !(at.DistanceTo(via) == 0 && p.DistanceTo(next) == 0);
                var state = guide.Update(at,usable,true,ms+elapsed,Clear);
                Require(state == (usable ? RouteProgress.VerifiedArrival : RouteProgress.OnRoute),
                    $"gate guidance diverged at {ms}+{elapsed}");
                return walk.Sample(command,62,ms+elapsed,at,at.BearingTo(aim,0) ?? 0,0,usable,Clear,guide);
            }
            Require(Step(400,via,side) == WalkDecision.Forward && Step(500,side,next) == WalkDecision.Forward,
                "verified detour did not restart forward guidance");
            var near = new WorldPoint(next.X-.2*dx,next.Y-.2*dy,next.Z);
            Require(Step(600,near,next) == WalkDecision.Forward && Step(650,near,next,true) == WalkDecision.Arrived &&
                !walk.Active, "gate arrival must wait for the matching interaction");
        }
    }

    private static void SideApproach(RouteResult path, RouteResult bend)
    {
        var side = new WorldPoint(.1,.7,0);
        var shortStep = new WorldPoint(.8,.5,0);
        var guide = new RouteFollower(path);
        WorldPoint? seen = null;
        WorldPoint? Rejoin(WorldPoint anchor) { seen = anchor; return shortStep; }
        Require(guide.Update(side,false,true,100,p=>p.Y > 0,Rejoin) == RouteProgress.OnRoute &&
            seen is { X: > 1 and <= 3.1 } && guide.CurrentPoint == 0 &&
            guide.NextSample?.DistanceTo(shortStep) == 0, "rejected side step lost a measured forward approach");
        Require(guide.Update(side,false,true,101,_=>false,Rejoin) == RouteProgress.Unknown &&
            guide.UnsafeStep && !guide.NextSample.HasValue, "used a stale forward approach");
        var denied = new RouteFollower(path);
        denied.Update(side,false,true,100,p=>p.Y > 0,_=>null);
        Require(denied.UnsafeStep && denied.Replan && !denied.NextSample.HasValue,
            "an unverified corridor bypassed a failed side step");
        var blocked = new RouteFollower(path);
        blocked.Update(default,false,true,100,_=>false,_=>throw new Exception("crossed a blocked straight line"));
        Require(blocked.UnsafeStep, "forward obstacle was ignored");
        var turning = new RouteFollower(bend);
        turning.Update(new WorldPoint(4,0,0),false,true,100,_=>true);
        turning.Update(new WorldPoint(7.7,.7,0),false,true,120,_=>false,
            _=>throw new Exception("rejoined beyond the corner"));
        Require(turning.UnsafeStep && !turning.NextSample.HasValue, "lost a blocked turn");
    }

    private static void BlockedShortcut()
    {
        // Synthetic bend with the logged 77 cm gap and 5 cm rise. A blocked
        // diagonal is distinct from either original leg being blocked.
        var via = new WorldPoint(.4,0,0);
        var exit = new WorldPoint(.787,.1,.05);
        var feet = new WorldPoint(.025,0,0);
        var near = new WorldPoint(.2,0,0);
        var points = new[] { default(WorldPoint), via, exit };
        var path = RoutePlanner.Native(52, new[] { points });
        int bends = 0;
        bool Both(WorldPoint corner, WorldPoint next)
        {
            ++bends;
            return corner.DistanceTo(via) == 0 && next.DistanceTo(exit) == 0;
        }
        bool NoShortcut(WorldPoint p) => p.DistanceTo(via) == 0;
        var guide = new RouteFollower(path);
        guide.Update(default,false,true,0,NoShortcut);
        foreach (var at in new[] { feet, near })
        {
            Require(guide.Update(at,false,true,50+bends,NoShortcut,_=>null,Both) == RouteProgress.OnRoute &&
                !guide.Replan && !guide.UnsafeStep && guide.CurrentPoint == 0,
                "manual bend could not keep the original two clear legs");
            guide.AimAlongRun(at,_=>throw new Exception("lookahead replaced the verified bend"),true);
            Require(guide.NextSample?.DistanceTo(via) == 0 && guide.Next?.DistanceTo(via) == 0 &&
                guide.ToNext == at.DistanceTo(via) && guide.Remaining == at.DistanceTo(via) + via.DistanceTo(exit) &&
                !guide.PlainWalk, "manual bend skipped a corner or authorised movement");
        }
        Require(bends == 2 && guide.Update(via,false,true,80,_=>true,_=>null,Both) == RouteProgress.OnRoute &&
            guide.CurrentPoint == 1 && guide.NextSample?.DistanceTo(exit) == 0 && bends == 2,
            "clear exit kept an old bend");
        // A later failure at this index must not send the player backwards.
        guide.Update(new WorldPoint(.43,0,0),false,true,200,_=>false,_=>null,Both);
        Require(guide.UnsafeStep && guide.NextSample == null && bends == 2, "reused an earlier bend");

        var blocked = new RouteFollower(path);
        blocked.Update(near,false,true,10,NoShortcut,_=>null,Both);
        blocked.Update(near,false,true,11,NoShortcut,_=>null,(_,_)=>false);
        Require(blocked.UnsafeStep && blocked.Replan && blocked.NextSample == null && blocked.Next == null,
            "a changed or unconfirmed leg retained a cue");
        bool Forbidden(WorldPoint a, WorldPoint b) => throw new Exception("invalid bend retry");
        var automatic = new RouteFollower(path);
        automatic.Update(near,false,true,20,NoShortcut,null,Forbidden);
        Require(automatic.UnsafeStep && automatic.NextSample == null, "automatic walk used manual recovery");
        var straight = new RouteFollower(RoutePlanner.Native(52,new[] {new[] {default(WorldPoint),via,new(.8,0,0)}}));
        straight.Update(near,false,true,20,NoShortcut,_=>null,Forbidden);
        Require(straight.UnsafeStep && straight.NextSample == null, "resampled the same blocked line");
        var passed = new RouteFollower(path);
        passed.Update(new WorldPoint(.44,0,0),false,true,20,NoShortcut,_=>null,Forbidden);
        Require(passed.UnsafeStep && passed.NextSample == null, "steered back to a passed corner");
        foreach (var kind in new[] { Passage.Bridge, Passage.Stairs, Passage.Jump, Passage.Drop })
        {
            var marked = new RouteFollower(new RouteResult(52,.8,points,new[] { kind, Passage.Walk }));
            marked.Update(near,false,true,20,NoShortcut,_=>null,Forbidden);
            Require(marked.Replan && marked.NextSample == null, "manual recovery crossed a passage boundary");
        }
    }

    private static void Gate()
    {
        using var map = new SurfaceMap(Path.Combine(AppContext.BaseDirectory,
            "../../../../../WkAccess/surface-21393610.wkm"));
        var shrine = WorldPoint.FromCentimetres(-46896.258,-53832.715,-387.39014);
        var door = WorldPoint.FromCentimetres(-43694.953,-56049.312,-380);
        var start = map.Approaches(24,shrine,1.5,.45,shrine)[0];
        var search = map.Plan(24,start,map.Approaches(24,door,3,.45,start))
            ?? throw new Exception("Gate projection failed");
        for (int attempt = 1; attempt <= 3; ++attempt)
        {
            while (!search.Advance(48))
                if (search.Expanded > 50000) throw new Exception("Gate search exhausted");
            var raw = search.Proposal ?? throw new Exception("Gate proposal unavailable");
            var samples = new List<WorldPoint> { raw[0] };
            for (int i=1; i<raw.Length; ++i)
            {
                if (search.IsJump(i)) throw new Exception("Unexpected manual step");
                var a = raw[i-1];
                var b = raw[i];
                int n = (int)Math.Ceiling(a.DistanceTo(b)/.35);
                for (int j=1; j<=n; ++j)
                    samples.Add(new(a.X+(b.X-a.X)*j/n,a.Y+(b.Y-a.Y)*j/n,a.Z+(b.Z-a.Z)*j/n));
            }
            var route = RoutePlanner.Native(51,new[] { samples.ToArray() });
            double yaw = start.BearingTo(samples[1],0)!.Value;
            Travel(route,60,yaw+180,5,start,true,map);
            Travel(route,60,yaw,5,start,false,map);
            Console.WriteLine($"Gate geometry {attempt}: {route.Distance.WalkingMetres:F2} m, W and automatic steering passed.");
            if (attempt < 3 && !search.Reject(raw.Length/2)) throw new Exception("No alternate path");
        }
    }

    private static void Travel(RouteResult path, int hz, double yaw, double speed, WorldPoint feet, bool automatic,
        SurfaceMap? map = null)
    {
        var f = new RouteFollower(path);
        var camera = new CameraFollow();
        var walk = new WalkSimulation();
        camera.Begin(path);
        if (automatic) Require(walk.Start(path,path),"automatic walk did not arm");
        var end = path.Points[^1];
        bool Clear(WorldPoint p) => feet.DistanceTo(p) <= 1.0000001 && (map == null ? p.Z == 0 :
            map.TestFloor(24,p) is double z && Math.Abs(z-p.Z) < .35);
        WorldPoint? Connect(WorldPoint p)
        {
            double d = feet.DistanceTo(p);
            if (d <= 0 || d > RouteFollower.SearchDrift) return null;
            double t = Math.Min(.85/d,1);
            return new WorldPoint(feet.X+(p.X-feet.X)*t,feet.Y+(p.Y-feet.Y)*t,feet.Z+(p.Z-feet.Z)*t);
        }
        var label = $"auto={automatic}, {hz} Hz, yaw={yaw}, speed={speed}";
        double? previousPulse = null;
        double quiet = 0;
        for (int n = 0; n < 20 * hz; ++n)
        {
            quiet += 1d/hz;
            long ms = 100 + n*1000/hz;
            bool reachable = feet.DistanceTo(end) <= .35;
            var state = f.Update(feet,reachable,true,ms,Clear,automatic ? null : Connect);
            if (state == RouteProgress.VerifiedArrival)
            {
                Require(reachable, "false arrival " + label);
                return;
            }
            if (state != RouteProgress.OnRoute)
                throw new Exception($"lost route {label} at ({feet.X:F2},{feet.Y:F2}) step {f.CurrentPoint}, yaw {yaw:F1}");
            f.AimAlongRun(feet,Clear,!automatic);
            double turn = camera.Tick(path,feet,f.NextSample,yaw,yaw,1d/hz,true,true,false) ?? 0;
            var decision = automatic ? walk.Sample(path,51,ms,feet,yaw,WalkHazard.None,false,Clear,f) : WalkDecision.Forward;
            if (decision == WalkDecision.Forward)
            {
                if (automatic && previousPulse is double prior && !WalkClearance.TurnReady(prior,yaw,quiet,.3))
                {
                    yaw += turn;
                    continue;
                }
                previousPulse = yaw;
                quiet = 0;
                double rad = yaw*Math.PI/180;
                var p = new WorldPoint(feet.X+Math.Cos(rad)*speed/hz,feet.Y+Math.Sin(rad)*speed/hz,feet.Z);
                double z = map == null ? 0 : map.TestFloor(24,p) ??
                    throw new Exception($"missing floor {label} at ({p.X:F2},{p.Y:F2}) step {f.CurrentPoint}");
                feet = new WorldPoint(p.X,p.Y,z);
            }
            else if (decision is not (WalkDecision.TurnLeft or WalkDecision.TurnRight))
                throw new Exception($"{decision} {label} at ({feet.X:F2},{feet.Y:F2}), yaw {yaw:F1}");
            yaw += turn;
        }
        throw new Exception($"turn loop {label} near ({feet.X:F2},{feet.Y:F2})");
    }
}
