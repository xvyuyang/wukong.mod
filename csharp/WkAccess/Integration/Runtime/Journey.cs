using WkAccess.A11y;
using WkAccess.A11yMod;
using WkAccess.BM;
using WkAccess.BM.Navigation;
using WkAccess.BM.UI;
using WkAccess.Core.Input;
using WkAccess.Core.Runtime;
using WkAccess.Exploration;
using WkAccess.Navigation;
using WkAccess.Audio;
using WkAccess.Speech;

namespace WkAccess.Integration;

// All scene objects are consumed on the game's frame callback. This does not
// own a keyboard listener, frame pump, mod loader, speech thread or timer.
internal static class Journey
{
    static GameFrameTick.Entry? _frame;
    static RouteContext? _context;
    static ExplorationSession? _session;
    static AtlasReader? _atlas;
    static RouteAudio? _audio;
    internal static void Preview(Core.Settings.VolumeGroup group) => _audio?.Play(group, AudioLane.Preview);
    static Action? _afterTeleport;
    static volatile bool _loading, _resetPending;
    static long _generation;
    static bool _mapOpen;
    static volatile bool _hadWorld;
    static long _nextMapRead;
    static object? _queuedFrame;

    internal static bool TrackingGuid(string guid) => _session?.TrackingGuid(guid) == true;
    internal static bool OwnsController(APlayerController? player) => _session?.OwnsController(player) == true;
    internal static bool Active => _session?.Navigating == true;
    internal static void Start(string dir)
    {
        Stop();
        try
        {
            var errors = new RuntimeDiagnostics((name, ex) => A11yLog.Warning(name + " " + ex));
            var context = _context = new RouteContext();
            _audio = new RouteAudio(dir);
            _session = new ExplorationSession(context, new GameRouteGuidance(context), _audio,
                errors, Allowed, Visible);
            _atlas = new AtlasReader(context, errors);
            _frame = GameFrameTick.Register("探索与导航", 1, Frame);
            A11yLog.Info($"[Journey] 已启动探索、导航和行旅图，中文文本 {Catalog.Labels.Count} 条");
        }
        catch (Exception ex)
        {
            A11yLog.Error("探索初始化失败 " + ex);
            Stop();
        }
    }

    // InGame can precede a usable pawn. Check managed state before consulting
    // FThreading, UIMgr, actor validity or any other native property.
    static bool Playable => !_loading && SceneMonitor.WorldReady;
    internal static bool WorldReady => !_resetPending && Playable;
    internal static void InteractionSelected(AActor actor)
    {
        if (WorldReady && FThreading.IsInGameThread()) _session?.InteractionSelected(actor);
    }
    static bool Visible() => WorldReady && GameWindow.IsForeground() &&
        !SettingsMenu.IsOpen && !ReviewMode.IsOpen && !PageHelpAction.IsOpen && !PlayerAttrMenu.IsOpen &&
        !CgSpeaker.IsInCg && NavMenu.CurrentMode == NavMenu.Mode.Idle;
    static bool Allowed() => CheckInput(null);

    static bool CheckInput(RouteStartTrace? trace)
    {
        if (!Visible()) { trace?.Mark("前台、菜单或过场限制"); return false; }
        if (GameState.IsTutorialMap) { trace?.Mark("教学场景"); return false; }
        if (MenuGate.CanOpenInBattle(out var why)) return true;
        trace?.Mark(why);
        return false;
    }

    private static TimeSpan GameDelta()
    {
        var instance = BGWGameInstanceCS.Get(null);
        if (instance == null || instance.IsDestroyed || !instance.InitGameInstObjDone ||
            instance.IsInLoading() || UGameplayStatics.IsGamePaused(instance))
            return TimeSpan.Zero;
        var pause = BGW_PauseGameMgr.Get(instance);
        if (pause == null || pause.IsBattlePaused) return TimeSpan.Zero;
        var delta = UGameplayStatics.GetWorldDeltaSeconds(instance);
        return delta > 0 && !float.IsInfinity(delta) ? TimeSpan.FromSeconds(delta) : TimeSpan.Zero;
    }

    static void InvalidateFrame()
    {
        System.Threading.Interlocked.Increment(ref _generation);
        System.Threading.Interlocked.Exchange(ref _queuedFrame, null);
    }

    // A loading screen can arrive before PreLoadMap or without a map change.
    // The frame pump itself is suspended at this point. Touch no engine objects.
    internal static void SuspendWorld()
    {
        if (!_hadWorld || _loading || _resetPending) return;
        _resetPending = true;
        InvalidateFrame();
    }

    static void ResetMap()
    {
        _mapOpen = false;
        _nextMapRead = 0;
        _afterTeleport = null;
        _atlas?.Clear();
        RouteFollower.ReleaseOwner();
        _session?.Travel(false);
        NavMenu.ExitMenuOnUiOpen("地图切换");
    }

    internal static void Travel(bool loading)
    {
        if (_context == null) return;
        // Do not dispatch into a world that is being torn down. Keep the
        // transfer ledger alive for the game's request/finish notifications.
        SuspendWorld();
        _loading = loading;
    }

    static void Frame()
    {
        var session = _session;
        // SceneMonitor owns the transition into play. During boot there is no
        // player world to poll, even if the engine has started ticking the UI.
        if (session == null || _loading) return;
        if (!Playable && !(_hadWorld && GameState.AtTitle && !SceneMonitor.LoadingLocked))
        {
            // Some loading screens have no paired map callbacks. Forget local
            // actors on the next valid game frame, before allowing any input.
            SuspendWorld();
            return;
        }
        // When the upstream frame hook is unavailable, the existing fallback
        // pump runs on a worker. Queue at most one callback. A real game frame
        // or a scene change invalidates that callback before reading any actors.
        if (!FThreading.IsInGameThread())
        {
            if (System.Threading.Volatile.Read(ref _queuedFrame) != null) return;
            var ticket = new object();
            if (System.Threading.Interlocked.CompareExchange(ref _queuedFrame, ticket, null) != null) return;
            try
            {
                FThreading.RunOnGameThread(() =>
                {
                    if (System.Threading.Interlocked.CompareExchange(ref _queuedFrame, null, ticket) != ticket ||
                        !ReferenceEquals(session, _session) || !FThreading.IsInGameThread()) return;
                    try { Frame(); }
                    catch (Exception e) { A11yLog.Warning("导航更新失败 " + e.Message); }
                });
            }
            catch
            {
                System.Threading.Interlocked.CompareExchange(ref _queuedFrame, null, ticket);
                throw;
            }
            return;
        }
        System.Threading.Interlocked.Exchange(ref _queuedFrame, null);
        // Keep the world marker across a map load. Only a return to the title
        // screen ends the old session; a shrine transfer needs its destination.
        if (GameState.AtTitle)
        {
            InvalidateFrame();
            ResetMap();
            session.ReturnToTitle();
            _hadWorld = _resetPending = false;
            return;
        }
        if (!Playable) return;
        if (_resetPending)
        {
            ResetMap();
            _resetPending = false;
        }
        _hadWorld = true;
        long now = MonotonicClock.SharedNow;
        bool visible = Visible();
        var delta = visible ? GameDelta().TotalSeconds : 0;
        bool map = visible && GSG.UIMgr?.GetStackTopUIPage() is UIMap;
        if (map != _mapOpen || map && now >= _nextMapRead)
        {
            _atlas?.Tick(map);
            _nextMapRead = now + 125;
        }
        _mapOpen = map;
        bool before = Active;
        session.Tick(now, delta);
        if (!WorldReady) return;
        session.TickTeleport(now, delta > 0 && Allowed());
        if (!session.TeleportActive) _afterTeleport = null;
        if (before && !Active) RouteFollower.Finished(false);
    }

    static bool CanReadMap() => _mapOpen && Visible() && FThreading.IsInGameThread() && GSG.UIMgr?.GetStackTopUIPage() is UIMap;
    internal static bool DescribeMap() => CanReadMap() && _atlas?.Describe() == true;
    internal static bool NavigateMap() => CanReadMap() && _atlas?.Navigate() == true;
    internal static bool Initialized => _session != null && _frame != null;

    private static ExplorationSession? ForInput(RouteStartTrace? trace = null)
    {
        var s = _session;
        if (s == null) { trace?.Mark("探索会话未创建"); return null; }
        if (!WorldReady) { trace?.Mark("世界未就绪"); return null; }
        if (!FThreading.IsInGameThread()) { trace?.Mark("非游戏线程"); return null; }
        if (!CheckInput(trace)) return null;
        if (GameDelta() <= TimeSpan.Zero) { trace?.Mark("游戏暂停、加载或时间未推进"); return null; }
        _hadWorld = true;
        return s.PrepareInput(MonotonicClock.SharedNow, trace) ? s : null;
    }

    internal static StationMenu? OpenMenu()
    {
        if (ForInput() is not { } session || _context?.Stations is not { Visit: not null } commands)
            return null;
        // A missing optional snapshot must not hide all three sections of F2.
        IReadOnlyDictionary<int,string>? discovered = null;
        Core.Exploration.CollectionFacts? snapshot = null;
        try { discovered = StationSearch.Discovered(); }
        catch (Exception ex) { A11yLog.Warning("[F2] 土地庙列表暂不可读 " + ex); }
        try { snapshot = CollectionReader.Read(discovered); }
        catch (Exception ex) { A11yLog.Warning("[F2] 收集进度暂不可读 " + ex); }
        return new StationMenu(commands, discovered, snapshot,
            () => session.MenuRoute, session.LocalRouteName, RouteFollower.Stop);
    }

    static AActor? Selected => EnvironmentScanner.LastSpokenKind switch
    {
        ScanKind.Enemy => EnvironmentScanner.LastSpokenEnemy?.Actor,
        ScanKind.Building => EnvironmentScanner.LastSpokenBuilding?.Actor,
        ScanKind.Interact => EnvironmentScanner.LastSpokenInteract?.Actor,
        _ => null
    };

    internal static bool Run(string action)
    {
        if (ForInput() is not { } s) return false;
        if (action == "kb.route.ground") return s.Probe();
        if (action == "kb.route.nearby") return s.Execute(ExplorationAction.Surroundings);
        if (action == "kb.route.walk" && s.Walking) { s.TakeOver(); return true; }
        if (action == "kb.route.walk" && Active) return s.Execute(ExplorationAction.Walk);
        if ((Selected ?? NavMenu.CurrentActor) is not { } actor || !s.BindTarget(actor))
        { A11yTolk.Speak("未找到目标",true); return false; }
        if (action == "kb.route.walk") return s.Execute(ExplorationAction.Walk);
        if (action == "kb.route.details") return s.Execute(ExplorationAction.Details);
        if (action == "kb.route.face") { s.ManualView(RouteAction.FaceTarget); return true; }
        return false;
    }

    internal static void Scan(AActor? actor)
    {
        if (WorldReady && FThreading.IsInGameThread() && actor is { IsDestroyed: false })
            _session?.BindTarget(actor);
    }

    internal static double? WalkingDistance(AActor? actor) =>
        WorldReady && FThreading.IsInGameThread() && actor is { IsDestroyed: false }
            ? _session?.SelectedWalkingDistance(actor) : null;

    internal static bool Location() => ForInput()?.Execute(ExplorationAction.Location) == true;
    internal static bool Begin(AActor? actor, RouteStartTrace? trace = null)
    {
        if (actor == null || ForInput(trace) is not { } s) return false;
        if (trace != null) trace.Phase = "绑定目标";
        if (!s.BindTarget(actor, trace)) return false;
        if (trace != null) trace.Phase = "复核目标";
        if (!s.Execute(ExplorationAction.Navigate, trace)) return false;
        if (s.Navigating) return true;
        trace?.Mark("启动后未持有路线");
        return false;
    }
    internal static bool Remote(AActor actor) => ForInput() is { } s &&
        s.BindTarget(actor) && s.CanCollect && s.Execute(ExplorationAction.Remote);
    internal static bool Teleport(AActor actor, Core.Exploration.ScanLockCheck checkLock)
    {
        if (ForInput() is not { } s || s.TeleportActive || !s.BindTarget(actor)) return false;
        _afterTeleport = NavMenu.CaptureTeleportCleanup();
        bool accepted = s.TeleportSelected(MonotonicClock.SharedNow, checkLock);
        if (!s.TeleportActive) _afterTeleport = null;
        return accepted;
    }
    internal static void Teleported()
    {
        var cleanup = _afterTeleport;
        _afterTeleport = null;
        cleanup?.Invoke();
    }
    internal static void Arrival(string name, bool enemy)
    {
        SpeechHistory.AddExploration(enemy ? string.Format(Catalog.Labels["route.enemyRange"],name) : "已抵达，" + name);
        RouteFollower.Finished(true);
    }
    internal static void Refresh()
    {
        var session = ForInput();
        bool handled = session?.Execute(ExplorationAction.Refresh) == true;
        A11yLog.Info("[分段导航] 主动重询结果 " + (session == null ? "场景未就绪" : handled ? "已处理" : "未受理"));
    }
    internal static void Status() => ForInput()?.Execute(ExplorationAction.Status);
    internal static void Heading() => ForInput()?.Execute(ExplorationAction.Heading);
    internal static void TakeOver()
    {
        if (WorldReady && FThreading.IsInGameThread()) _session?.TakeOver();
    }
    internal static void Cancel()
    {
        if (_session == null || !WorldReady) return;
        var current = _session;
        long generation = _generation;
        if (FThreading.IsInGameThread()) current.Interrupt();
        else FThreading.RunOnGameThread(() =>
        {
            if (WorldReady && ReferenceEquals(current, _session) && generation == _generation &&
                FThreading.IsInGameThread()) current.Interrupt();
        });
    }
    internal static void Stop()
    {
        GameFrameTick.Unregister(_frame);
        _frame = null;
        InvalidateFrame();
        if (_context != null) _context.Stopped = true;
        _atlas?.Dispose();
        _session?.Dispose();
        _session = null;
        _atlas = null;
        _audio = null;
        _context = null;
        _afterTeleport = null;
        _mapOpen = _loading = _hadWorld = _resetPending = false;
    }
}
