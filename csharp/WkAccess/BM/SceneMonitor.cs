using WkAccess.A11y;
using WkAccess.A11y.UE;
using WkAccess.A11yMod;
using WkAccess.BM.Battle;
using WkAccess.BM.Navigation;
using WkAccess.BM.UI;

namespace WkAccess.BM;

/// <summary>
/// 场景检测驱动：订阅游戏事件、轮询 FSM 状态、驱动 GameState 更新。
/// </summary>
public static partial class SceneMonitor
{
    static BGW_EventCollection? _events;
    static BGW_GameLifeTimeMgr? _lifeTime;
    static bool _eventsSubscribed;
    static bool _gsgAvailable;

    /// <summary>已识别页面（HUD 常驻/背包系/已支持弹窗）。未在此列表的页面激活 → Info 日志（新弹窗排查，2026-08-10）。</summary>
    static readonly HashSet<EnPageID> _knownPages = new()
    {
        EnPageID.BattleMainCon, EnPageID.Story, EnPageID.Interact, EnPageID.BloodBarList,
        EnPageID.Death, EnPageID.Name, EnPageID.RoleMain, EnPageID.Background,
        EnPageID.EquipMain, EnPageID.BagMain, EnPageID.BlackOut, EnPageID.Confirm,
        EnPageID.ConfirmThree,   // 三选一确认（同一 UIConfirm 类，2026-09-30 起由 ConfirmSpeaker 朗读）
        EnPageID.ShaderCompilingConfirm, EnPageID.GMConfirm,   // 着色器编译确认 / GM 确认（同一族确认页）
        EnPageID.TalentMain, EnPageID.MapTips, EnPageID.Setting, EnPageID.TravelNotesMain,
        EnPageID.GuidePopbox, EnPageID.ShrineMain, EnPageID.EditionAward, EnPageID.LearnTalent,
        EnPageID.Shop, EnPageID.EquipShop,   // 土地庙商店/装备商店（2026-08-11 适配）
        EnPageID.SoulSkillCollect,           // 土地庙拾遗=精魂收集（2026-08-13 适配）
        EnPageID.NpcInteract,                // 申猴菜单（2026-08-13 适配）
        EnPageID.HuluStrength, EnPageID.WineStrength, EnPageID.SoakingMain, // 葫芦/酒升阶、泡制
        EnPageID.WeaponBuild, EnPageID.RoleWeaponBuild, // 兵器铸造/角色兵器铸造（2026-08-14 适配）
        EnPageID.EquipBuild,                    // 装备铸造=披挂强化（2026-09-10 盲写适配，用户当日解锁）
        EnPageID.Farm,                          // 种植（2026-09-10 适配，用户实机使用）
        EnPageID.SoulSkillStrength,             // 土地庙炼精=精魂强化（2026-08-16 适配）
        EnPageID.MedicineRecipe, EnPageID.Alchemy, // 炼丹-药方/炼丹主页（2026-08-18 适配）
        EnPageID.ChapterAward,                   // 通关结算/章节奖励（2026-08-14 适配）
        EnPageID.LearnLegacyTalent,              // 根器（2026-08-15 适配）
        EnPageID.NewGamePlusGuide,               // 二周目引导=「再入轮回」弹窗（2026-09-20 适配，主菜单）
        EnPageID.BossReChallengeMain,            // 复战（土地庙挑战菜单，2026-09-20）
        EnPageID.BossIterationsMain,             // 连战（同上）
        EnPageID.BossRushSettlement,             // 挑战结算屏
        EnPageID.BossIterationsAward,            // 连战奖励页
        EnPageID.CollectionMain,                 // 影神图（游记 → 影神图，Y 键读名字/诗/故事，2026-09-20）
    };

    /// <summary>本次会话里"未知页面"已经记过日志的页面号（2026-10-12）。原来每次激活都记一行，
    /// 同一页反复开关就是同一句话刷屏（实机新存档 12 分钟里 GuideNormal 记了 4 次、AnimShowBlock 5 次）——
    /// 排查"这是不是个没适配的弹窗"只需要第一次那条，之后静默。</summary>
    static readonly HashSet<EnPageID> _unknownPageLogged = new();

    // ── 公开 API ──

    /// <summary>尝试从 GameInstance 上下文初始化事件订阅。</summary>
    public static void TryInit(UObject context)
    {
        if (_eventsSubscribed && _lifeTime != null) return;
        try
        {
            _lifeTime = BGW_GameLifeTimeMgr.Get(context);
            if (_eventsSubscribed) return;
            _events = BGW_EventCollection.Get(context);

            if (_events != null)
            {
                SubscribeEvents();
                _eventsSubscribed = true;
                A11yLog.Debug("[SceneMonitor] ✅ BGW_EventCollection 事件订阅完成");
                if (WorldReady)
                {
                    NativeLockObserver.OnSceneReady();
                    StatusOnset.TryInit(context);
                }
            }
        }
        catch (Exception ex)
        {
            A11yLog.Warning($"[SceneMonitor] Init 暂不可用: {ex.Message}");
        }
    }

    /// <summary>尝试初始化 GSG（B1UI_GSE.Script 加载后调用）。</summary>
    public static void TryInitGSG()
    {
        if (_gsgAvailable) return;
        try
        {
            var ctx = GSG.Context;
            _gsgAvailable = true;
            A11yLog.Debug("[SceneMonitor] ✅ GSG (B1UI_GSE.Script) 可用");
        }
        catch
        {
            // GSG 尚未加载
        }
    }

    /// <summary>重置订阅。场景维护由游戏帧驱动。</summary>
    public static void Start()
    {
        ResetSubscribeGates();
        _lastFsmCheck = DateTime.MinValue;
        _fsmHookHits = 0;
        PopupSpeaker.Start();   // 弹窗朗读（2026-10-10 起事件驱动：五页订 prop + 页面激活窗口表）
    }

    /// <summary>清理资源（Mod 卸载时调用）。</summary>
    public static void Stop()
    {
        _modReady = false;
        if (!ShuttingDown) Load.Reset();
        PopupSpeaker.Stop();   // 停弹窗朗读（退订全部 prop + 停那几支按需表，2026-10-10 起无高频轮询）
        _eventsSubscribed = false;
        UnsubscribeEvents();
        _events = null;
        _lifeTime = null;
        GameState.Clear();
        // 第59项：卸载即丢掉自动建筑范围的整张图测量缓存；下次启动只能重新按当前图读取。
        MapBoundsProvider.InvalidateMapCache();
    }

    // ── 内部 ──

    static void UpdateScene(GameState.GameScene newScene)
    {
        bool enteredGame = !GameState.InGameScene && newScene == GameState.GameScene.InGame;
        bool leftGame = GameState.InGameScene && newScene != GameState.GameScene.InGame;
        if (enteredGame || leftGame || newScene == GameState.GameScene.Loading && !LoadingLocked)
            BeginLoading("场景切换");
        GameState.SetScene(newScene);
        MouseHoldKeys.RecheckGates();   // 出游戏内 → 正替玩家按着的鼠标键立刻补松开（§四.7·7.2）
        RightSideKeys.RecheckGates();   // 同上：正替玩家按着的左Shift/左Ctrl立刻补松开（2026-12-14）

        if (!LoadingLocked && newScene is (GameState.GameScene.MainMenu or GameState.GameScene.InGame))
        {
            TryInitGSG();
        }
        if (GameState.TitleOrStartup && LoadingLocked) TryReleaseLoading();
    }

    // ── 事件订阅 ──

    static void SubscribeEvents()
    {
        if (_events == null) return;
        UnsubscribeEvents();

        _events.Evt_PreLoadMap += OnEvtPreLoadMap;
        _events.Evt_PostLoadingScreenOpen += ScreenOpened;
        _events.Evt_PostLoadingScreenClose += ScreenClosed;
        _events.Evt_PostLoadMapWithWorld += OnEvtPostLoadMapWithWorld;
        _events.Evt_OnSeamlessTravelStart += OnEvtSeamlessTravelStart;
        _events.Evt_PostSeamlessTravel += OnEvtPostSeamlessTravel;
        _events.Evt_OpenLevelFinished += OnEvtOpenLevelFinished;
        _events.Evt_leavingMap += OnEvtLeavingMap;
        _events.Evt_OnCurrentLevelChanged += OnEvtCurrentLevelChanged;

        _events.Evt_LoadingBeginFadeAway += OnEvtLoadingBeginFadeAway;
        _events.Evt_OnLoadingStepFinish += OnEvtLoadingStepFinish;

        _events.Evt_OnTeleportFinished += OnEvtTeleportFinished;

        _events.Evt_OnPlayerPostLogin += OnEvtPlayerPostLogin;
        _events.Evt_PlayerControllerBeginPlay += OnEvtPlayerControllerBeginPlay;
        _events.Evt_PlayerControllerEndPlay += OnEvtPlayerControllerEndPlay;
        _events.Evt_PostPlayerInputDispose += OnEvtPlayerControllerEndPlay;
        _events.Evt_PlayerDelayBeginPlayFinished += OnEvtPlayerDelayBeginPlayFinished;

        _events.Evt_ClearAllGameData += OnEvtClearAllGameData;
        _events.Evt_NextChapterTravelBegin += OnEvtNextChapterTravelBegin;
        _events.Evt_RefreshLevelInfo += OnEvtRefreshLevelInfo;

        _events.Evt_UIActived += OnEvtUIActived;

        // 输入态变化（2026-10-10 §四.5·5.4）：门自动退出的判据第 4 条就是它 → 拿来当触发点
        _events.Evt_SetInputMode += OnEvtSetInputMode;
        _events.Evt_ResetInputMode += OnEvtResetInputMode;

        _events.Evt_SetGamePause += OnEvtSetGamePause;

        // 订阅类播报器的"订游戏 prop"（服务级单例；换实例时 TryInit 内部自会重订）
        BagTabAnnouncer.TryInit();   // 一级页签 DSRoleMain.WorkingTab（2026-10-10 §四.5·5.1）
    }

    static void UnsubscribeEvents()
    {
        if (_events == null) return;

        _events.Evt_PreLoadMap -= OnEvtPreLoadMap;
        _events.Evt_PostLoadingScreenOpen -= ScreenOpened;
        _events.Evt_PostLoadingScreenClose -= ScreenClosed;
        _events.Evt_PostLoadMapWithWorld -= OnEvtPostLoadMapWithWorld;
        _events.Evt_OnSeamlessTravelStart -= OnEvtSeamlessTravelStart;
        _events.Evt_PostSeamlessTravel -= OnEvtPostSeamlessTravel;
        _events.Evt_OpenLevelFinished -= OnEvtOpenLevelFinished;
        _events.Evt_leavingMap -= OnEvtLeavingMap;
        _events.Evt_OnCurrentLevelChanged -= OnEvtCurrentLevelChanged;
        _events.Evt_LoadingBeginFadeAway -= OnEvtLoadingBeginFadeAway;
        _events.Evt_OnLoadingStepFinish -= OnEvtLoadingStepFinish;
        _events.Evt_OnTeleportFinished -= OnEvtTeleportFinished;
        _events.Evt_OnPlayerPostLogin -= OnEvtPlayerPostLogin;
        _events.Evt_PlayerControllerBeginPlay -= OnEvtPlayerControllerBeginPlay;
        _events.Evt_PlayerControllerEndPlay -= OnEvtPlayerControllerEndPlay;
        _events.Evt_PostPlayerInputDispose -= OnEvtPlayerControllerEndPlay;
        _events.Evt_PlayerDelayBeginPlayFinished -= OnEvtPlayerDelayBeginPlayFinished;
        _events.Evt_ClearAllGameData -= OnEvtClearAllGameData;
        _events.Evt_NextChapterTravelBegin -= OnEvtNextChapterTravelBegin;
        _events.Evt_RefreshLevelInfo -= OnEvtRefreshLevelInfo;
        _events.Evt_UIActived -= OnEvtUIActived;
        _events.Evt_SetInputMode -= OnEvtSetInputMode;
        _events.Evt_ResetInputMode -= OnEvtResetInputMode;
        _events.Evt_SetGamePause -= OnEvtSetGamePause;
    }

    // ── 事件处理器 ──

    static void OnEvtPreLoadMap(string mapName)
    {
        if (ShuttingDown) return;
        BeginLoading("载入地图");
        global::WkAccess.Integration.Journey.Travel(true);
        NativeLockObserver.OnLeaving();
        PlayerStanceFacts.Reset("换图前");   // AD659-42：旧图成功事件订阅/基线立即作废
        global::WkAccess.A11yMod.Patches.StanceGestureGate.Cancel("换图前");   // 换图也清半截棍式手势
        CombatGate.Reset();   // 战斗闸门跨图复位（2026-08-21）：防交战标志残留导致按键长期禁用
        ResetSubscribeGates();   // 2026-10-12 §0.3：换图放行一次订阅对账（原来每 2 秒无条件重试）
        CgSpeaker.OnSceneChanged("切场景");   // CG：退订旧图的事件集 + 状态复位（2026-09-20：电影事件集随 GameState
                                              // 重建，不退订就永远攥着旧图那张哑巴集子 → CG 进闸门全瞎，详见 CgSpeaker 类注释）
        PopupSpeaker.ResetGourdBaseline();   // 切图作废葫芦基线（2026-09-09）：换角色属性未就绪会读到垃圾饮数误报
        GameState.SetMapName(mapName);
        WorldEntityScanner.InvalidateCache();   // 世界枚举场景缓存失效（2026-08-27）
        MapBoundsProvider.BeginMapChange(); // 第59项：换图（含同编号重载）先作废旧图自动半径；下次现有读取入口才解析
        FollowLock.Reset();                     // 跟随锁定怪物：旧图的 pawn/单位订阅与目标全部作废（2026-10-27）
        A11yLog.Debug($"[SceneMonitor] 📍 PreLoadMap: {mapName}");
        UpdateScene(GameState.GameScene.Loading);
    }

    /// <summary>新世界就绪后立刻补挂 CG 电影事件订阅（2026-09-20 浮屠塔实机修复配套）：
    /// CG 事件集挂在 GameState 上（随地图重建），而 OnTick 兜底通道有 ~2 秒周期——
    /// 只靠兜底的话，落地就放的那段过场（如 00:54 那种在加载画面里放的）会漏掉开始事件。
    /// 这里立刻重订一次；取不到集子（世界还没就绪）不影响，OnTick 照旧兜底。</summary>
    static void RebindCgOnNewWorld()
    {
        try
        {
            var world = WkUtils.GetWorld();
            if (world != null) CgSpeaker.TryInit(world);
        }
        catch (Exception ex) { A11yLog.Warning($"[SceneMonitor] CG 新世界重订异常: {ex.Message}"); }
    }

    static void OnEvtPostLoadMapWithWorld()
    {
        global::WkAccess.Integration.Journey.Travel(false);
        if (LoadingLocked) return;
        A11yLog.Debug("[SceneMonitor] ✅ PostLoadMapWithWorld — 世界加载完成");
        CombatAssists.Refresh();
        PlayerStanceFacts.OnSceneReady();   // AD659-42：只借已有场景就绪事件一次现读/重订，不建轮询
        ResetSubscribeGates();   // 2026-10-12 §0.3：新世界放行一次订阅对账（事件集可能换了对象）
        RebirthPointLibrary.NotifySceneReady();   // 进图即收集土地庙（2026-08-21 性能优化：不再每 2 秒全图扫）
#if !WKA_STABLE
        InvisibleMonitor.ResumeAfterSceneChange();   // 隐身状态过场被清，切场景即时重设（2026-08-27；正式版无隐身，不编译）
#endif
        SkillCdMonitor.ResumeAfterSceneChange();     // 技能无冷却状态同理（2026-09-24）
        NativeLockObserver.OnSceneReady();
        FollowLock.OnSceneReady();                   // 跟随锁定怪物：新世界重订锁定事件（2026-10-27）
        WorldEntityScanner.InvalidateCache();   // 2026-08-27
        RebindCgOnNewWorld();   // CG 事件集随新世界重订（2026-09-20）
    }

    static void OnEvtSeamlessTravelStart(string travelUrl)
    {
        if (ShuttingDown) return;
        BeginLoading("无缝切图");
        global::WkAccess.Integration.Journey.Travel(true);
        UpdateScene(GameState.GameScene.Loading);
        NativeLockObserver.OnLeaving();
        PlayerStanceFacts.Reset("无缝旅行前");
        global::WkAccess.A11yMod.Patches.StanceGestureGate.Cancel("无缝旅行前");
        A11yLog.Debug($"[SceneMonitor] 🔄 SeamlessTravelStart: {travelUrl}");
    }

    static void OnEvtPostSeamlessTravel()
    {
        global::WkAccess.Integration.Journey.Travel(false);
        ApplyFsmScene();
        if (LoadingLocked) return;
        A11yLog.Debug("[SceneMonitor] ✅ PostSeamlessTravel — 无缝过渡完成");
        CombatAssists.Refresh();
        PlayerStanceFacts.OnSceneReady();
        ResetSubscribeGates();   // 2026-10-12 §0.3：同上
        RebirthPointLibrary.NotifySceneReady();   // 无缝过渡落地后重扫土地庙（2026-08-21）
#if !WKA_STABLE
        InvisibleMonitor.ResumeAfterSceneChange();   // 2026-08-27（正式版无隐身，不编译）
#endif
        SkillCdMonitor.ResumeAfterSceneChange();     // 技能无冷却同理（2026-09-24）
        NativeLockObserver.OnSceneReady();
        FollowLock.OnSceneReady();                   // 跟随锁定怪物：新世界重订锁定事件（2026-10-27）
        WorldEntityScanner.InvalidateCache();   // 2026-08-27
        RebindCgOnNewWorld();   // CG 事件集随新世界重订（2026-09-20）
    }

    static void OnEvtOpenLevelFinished()
    {
        if (LoadingLocked) return;
        A11yLog.Debug("[SceneMonitor] ✅ OpenLevelFinished");
        CombatAssists.Refresh();
        PlayerStanceFacts.OnSceneReady();
        ResetSubscribeGates();   // 2026-10-12 §0.3：同上
        RebirthPointLibrary.NotifySceneReady();   // OpenLevel 完成后重扫土地庙（2026-08-21）
#if !WKA_STABLE
        InvisibleMonitor.ResumeAfterSceneChange();   // 2026-08-27（正式版无隐身，不编译）
#endif
        SkillCdMonitor.ResumeAfterSceneChange();     // 技能无冷却同理（2026-09-24）
        NativeLockObserver.OnSceneReady();
        FollowLock.OnSceneReady();                   // 跟随锁定怪物：新世界重订锁定事件（2026-10-27）
        WorldEntityScanner.InvalidateCache();   // 2026-08-27
        RebindCgOnNewWorld();   // CG 事件集随新世界重订（2026-09-20）
    }

    static void OnEvtLeavingMap()
    {
        if (ShuttingDown) return;
        BeginLoading("离开地图");
        UpdateScene(GameState.GameScene.Loading);
        NativeLockObserver.OnLeaving();
        PlayerStanceFacts.Reset("离开地图");
        global::WkAccess.A11yMod.Patches.StanceGestureGate.Cancel("离开地图");
        A11yLog.Debug("[SceneMonitor] 👋 LeavingMap");
    }

    static void OnEvtCurrentLevelChanged(int levelId)
    {
        GameState.SetCurrentLevel(levelId);
        MapBoundsProvider.LevelReady();
        A11yLog.Debug($"[SceneMonitor] 🏷️ CurrentLevelChanged -> LevelID={levelId}");
    }

    static void OnEvtLoadingBeginFadeAway()
        => A11yLog.Debug("[SceneMonitor] 🔽 LoadingBeginFadeAway — 加载画面淡出");

    static void OnEvtLoadingStepFinish()
        => A11yLog.Debug("[SceneMonitor] 👣 LoadingStepFinish");

    static void OnEvtTeleportFinished()
    {
        if (LoadingLocked) return;
        A11yLog.Debug("[SceneMonitor] ⚡ TeleportFinished");
        CombatAssists.Refresh();
        PlayerStanceFacts.OnSceneReady();
        ResetSubscribeGates();   // 2026-10-12 §0.3：同上
        RebirthPointLibrary.NotifySceneReady();   // 传送落地后重扫土地庙（2026-08-21）
#if !WKA_STABLE
        InvisibleMonitor.ResumeAfterSceneChange();   // 2026-08-27（正式版无隐身，不编译）
#endif
        SkillCdMonitor.ResumeAfterSceneChange();     // 技能无冷却同理（2026-09-24）
        NativeLockObserver.OnSceneReady();
        FollowLock.OnSceneReady();                   // 跟随锁定怪物：传送落地重订锁定事件（2026-10-27）
        WorldEntityScanner.InvalidateCache();   // 2026-08-27
    }

    static void OnEvtPlayerPostLogin()
    {
        if (LoadingLocked) return;
        NativeLockObserver.OnSceneReady();
        CombatAssists.Refresh();
        PlayerStanceFacts.OnSceneReady();
        A11yLog.Debug("[SceneMonitor] 🧑 PlayerPostLogin");
        // 2026-10-12 性能改造 §3.5：登录完成 → 重订经验绑定（替掉 2 秒表上那支周期维护）
        try { SoundHintSpeaker.OnPlayerReady(); } catch (Exception ex) { A11yLog.Warning($"[SceneMonitor] SoundHint 登录重订异常: {ex.Message}"); }
    }

    static void OnEvtPlayerControllerBeginPlay(BGP_PlayerControllerCS controller)
        => A11yLog.Debug("[SceneMonitor] 🎮 PlayerControllerBeginPlay");

    static void OnEvtPlayerControllerEndPlay()
    {
        if (ShuttingDown || _controllerEnded) return;
        if (FGlobals.IsRequestingExit || FGlobals.ExitPurge)
        {
            BeginShutdown();
            return;
        }
        _controllerEnded = true;
        if (GameState.InGameScene) BeginLoading("玩家控制器结束");
        NativeLockObserver.OnLeaving();
        PlayerStanceFacts.Reset("玩家控制器结束");
        global::WkAccess.A11yMod.Patches.StanceGestureGate.Cancel("玩家控制器结束");
        A11yLog.Debug("[SceneMonitor] 🎮 PlayerControllerEndPlay");
        // 旧玩家角色销毁 → 属性作废：死亡复活/传送换 pawn 同款垃圾读数窗口，
        // 作废葫芦基线防误报（2026-09-09，与 PreLoadMap 复位互补——本事件覆盖不切图的换 pawn）
        PopupSpeaker.ResetGourdBaseline();
    }

    static void OnEvtPlayerDelayBeginPlayFinished()
    {
        if (LoadingLocked) return;
        A11yLog.Debug("[SceneMonitor] ⏳ PlayerDelayBeginPlayFinished");
        CombatAssists.Refresh();
        PlayerStanceFacts.OnSceneReady();
        // 跟随锁定怪物（2026-10-27）：这一拍玩家角色必定真的起来了，拿不到 pawn 时这里是最后一道
        // "事件驱动"的补订机会（本功能全程没有定时器，不能靠轮询等 pawn 就绪）。
        NativeLockObserver.OnSceneReady();
        FollowLock.OnSceneReady();
    }

    static void OnEvtClearAllGameData()
    {
        if (ShuttingDown) return;
        if (GameState.InGameScene) BeginLoading("清除游戏数据");
        NativeLockObserver.OnLeaving();
        PlayerStanceFacts.Reset("清空游戏数据");
        global::WkAccess.A11yMod.Patches.StanceGestureGate.Cancel("清空游戏数据");
        A11yLog.Debug("[SceneMonitor] 🗑️ ClearAllGameData");
    }

    static void OnEvtNextChapterTravelBegin(int chapterId)
    {
        if (ShuttingDown) return;
        BeginLoading("章节切换");
        NativeLockObserver.OnLeaving();
        GameState.SetChapter(chapterId);
        A11yLog.Warning($"[SceneMonitor] 📖 NextChapterTravelBegin: Chapter={chapterId}（已存入 GameState）");
    }

    static void OnEvtRefreshLevelInfo()
        => A11yLog.Debug("[SceneMonitor] 🔄 RefreshLevelInfo");

    static void OnEvtUIActived(int pageId, bool active)
    {
        if (LoadingLocked)
        {
            GameState.SetPageActive(pageId, active);
            if (!active) ConfirmSpeaker.NotifyPageClosed((EnPageID)pageId);
            return;
        }
        if (active)
        {
            if (!_knownPages.Contains((EnPageID)pageId))
            {
                if (_unknownPageLogged.Add((EnPageID)pageId))   // 同一个未知页只记第一次（2026-10-12）
                    A11yLog.Info($"[SceneMonitor] 🔔 未知页面激活: {(EnPageID)pageId} (ID={pageId}) ← 新弹窗候选");
            }
            else
                A11yLog.Debug($"[SceneMonitor] 📄 UI打开: {(EnPageID)pageId} (ID={pageId})");
            PageHintDetector.NotifyPageActivated((EnPageID)pageId);
            LearnTalentAnnouncer.NotifyPageActivated((EnPageID)pageId);
            GuidePopboxSpeaker.NotifyPageActivated((EnPageID)pageId);   // 弹窗引导自动朗读（2026-08-10）
            PopupSpeaker.NotifyPageActivated((EnPageID)pageId);         // 教学/技能习得弹窗朗读（2026-08-10）
            // 版本谢礼页：2026-10-08 五改后不再靠这个事件启动（改为 EditionAwardPatch 挂构造钩子），
            // 故此处不再调用 EditionAwardSpeaker.NotifyPageActivated。
            ShopAnnouncer.NotifyPageActivated((EnPageID)pageId);        // 土地庙商店朗读（2026-08-11）
            SoulCollectAnnouncer.NotifyPageActivated((EnPageID)pageId); // 土地庙拾遗=精魂收集朗读（2026-08-13）
            WeaponBuildAnnouncer.NotifyPageActivated((EnPageID)pageId); // 兵器铸造朗读（2026-08-14）
            EquipBuildAnnouncer.NotifyPageActivated((EnPageID)pageId); // 装备铸造=披挂强化朗读（2026-09-10）
            FarmAnnouncer.NotifyPageActivated((EnPageID)pageId); // 种植朗读（2026-09-10）
            SoulSkillStrengthAnnouncer.NotifyPageActivated((EnPageID)pageId); // 土地庙炼精=精魂强化朗读（2026-08-16）
            AlchemyAnnouncer.NotifyPageActivated((EnPageID)pageId); // 炼丹-药方/炼丹主页朗读（2026-08-18）
            ChapterAwardAnnouncer.NotifyPageActivated((EnPageID)pageId); // 通关结算/章节奖励朗读（2026-08-14）
            BossRushSettlementAnnouncer.NotifyPageActivated((EnPageID)pageId); // Boss挑战结算（复战/连战，2026-10-08）
            BenchMarkPage.NotifyPageActivated((EnPageID)pageId); // 性能测试结果页（页 74，2026-12-07）
            LearnLegacyTalentAnnouncer.NotifyPageActivated((EnPageID)pageId); // 根器朗读（2026-08-15）
            ConfirmSpeaker.NotifyPageActivated((EnPageID)pageId);       // 通用确认弹窗朗读（2026-09-30）
            LoginNoticeAnnouncer.NotifyPageActivated((EnPageID)pageId); // 登录公告页「存档标记」那屏（首次启动流程，2026-11-28）
            if ((EnPageID)pageId == EnPageID.TravelNotesMain)
            {
                EnemyTracker.CaptureB2DFromUI();
            }
        }
        else
        {
            // 关页（2026-10-10 事件化改造）：订阅型播报器在这里退订/停表——原来靠各自的
            // 100/200ms 表发现"顶页不是本页"再收摊，那几支表已删，关闭通知必须走这条路。
            ShopAnnouncer.NotifyPageClosed((EnPageID)pageId);
            FarmAnnouncer.NotifyPageClosed((EnPageID)pageId);
            AlchemyAnnouncer.NotifyPageClosed((EnPageID)pageId);
            GuidePopboxSpeaker.NotifyPageClosed((EnPageID)pageId);
            RecheckPageShowing(pageId);   // 关页定向复查（§四.6·6.4，替掉原来 3 秒一遍的顶页巡检）
            PopupSpeaker.NotifyPageClosed((EnPageID)pageId);   // 掉落"横幅消失才念"的最准触发点（§四.6·6.1）
            // 确认弹窗题面/选项退订（§四.6·6.6）。⚠ 2026-10-12 修：这一句原来放在下面 SetPageActive
            // 之后、if/else 之外，于是**页面激活时也会被叫一次**，把刚在构造钩子里订上的题面 prop 与
            // 三个选项按钮**当拍全退掉**（事件通道名存实亡）。挪进关页分支，与其它订阅型播报器一致。
            ConfirmSpeaker.NotifyPageClosed((EnPageID)pageId);
            BenchMarkPage.NotifyPageClosed((EnPageID)pageId);   // 性能测试结果页（2026-12-07）
        }
        GameState.SetPageActive(pageId, active);
        if (pageId == (int)EnPageID.BattleMainCon && active ||
            pageId == (int)EnPageID.EquipMain && !active) CombatAssists.Refresh();
        StoryEvents.PageChanged((EnPageID)pageId, active);   // AD659-36/37：页面账更新后转发原生页面事实
        if (pageId == (int)EnPageID.Story) SubtitleSpeaker.PageChanged(active);
        // 击败横幅占用闸（2026-10-17）：页面 24 收起 = "横幅从屏幕上没了"的游戏事件。
        // 只在"拿不到哨子回执"的退化路线上当放行判据（哨子可用时以哨子为准），
        // 但订阅点放这里——页面开/关只有这一条总入口，以后别的模块要用也不必再各订一份。
        BannerHold.NotifyPageActive((EnPageID)pageId, active);
        // 页面账更新之后再通知（必须在 SetPageActive 之后，否则关闭那一拍账还认为开着）：
        // 一级页签的"离开背包复位 / 再进背包同分类补播一次"靠这句（2026-10-10 §四.5·5.1）
        BagTabAnnouncer.OnAnyPageActivityChanged();
        BagSubTabAnnouncer.OnAnyPageActivityChanged(active && pageId == (int)EnPageID.BagMain);
        MouseHoldKeys.RecheckGates();   // 输入型页面开/关 → J/K 按着的那一下立刻补松开（§四.7·7.2）
        RightSideKeys.RecheckGates();   // 同上：右侧键注入的左Shift/左Ctrl（2026-12-14）
        MenuGate.OnGateMaybeChanged();   // 页面开/关 → 门该不该自动退（§四.5·5.4）
    }

    /// <summary>输入态变化（2026-10-10 §四.5·5.4）：门自动退出的第 4 条判据就是它，
    /// 拿它当触发点——原来这件事每 100ms 巡检一次，现在一次投递都不产生。</summary>
    static void OnEvtSetInputMode(EGSInputMode mode, EGSInputModeChangeReason reason)
    {
        A11yLog.Debug($"[SceneMonitor] 🎮 SetInputMode: {mode}（{reason}）");
        MenuGate.OnGateMaybeChanged();
        StoryEvents.Recheck();   // 操作权/界面模式变化后核对交还；无周期追查
    }

    /// <summary>输入态被重置（同上）。</summary>
    static void OnEvtResetInputMode(EGSInputMode mode)
    {
        A11yLog.Debug($"[SceneMonitor] 🎮 ResetInputMode: {mode}");
        MenuGate.OnGateMaybeChanged();
        StoryEvents.Recheck();
    }

    static void OnEvtSetGamePause(EPauseEvent pauseEvent, bool isPaused)
    {
        if (pauseEvent == EPauseEvent.LoadingScreen)
        {
            Load.Pause(isPaused);
            if (isPaused) BeginLoading("加载暂停");
            else if (GameState.TitleOrStartup) TryReleaseLoading();
            A11yLog.Info($"[加载保护] 游戏加载暂停={(isPaused ? "开始" : "结束")}");
            return;
        }
        if (LoadingLocked) return;
        StoryMediaSignals.NotifyChapterPauseChanged(isPaused);   // AD659-37：只转发游戏暂停事实
        if (!isPaused) StoryEvents.Recheck();                      // AD659-36：暂停解除后只作一次交还核对
        // 2026-09-18：原来这里靠 UIAndBattleInput 瞬时暂停脉冲判"进 CG"（3-5ms 恢复，探针实锤 2026-08-10）。
        // 该判定已全面废弃——CG 状态改由游戏电影实例状态机的事件驱动（CgSpeaker 订阅
        // Evt_NotifyMovieBegin / Evt_NotifyMovieEnd），既有开始也有结束，不再需要这个粗糙的脉冲。
        // 此处只保留日志（这行还能当"CG 前后"的时间戳线索用）。
        A11yLog.Info($"[SceneMonitor] ⏸️ SetGamePause: {pauseEvent} -> {(isPaused ? "暂停" : "恢复")}");

    }
}
