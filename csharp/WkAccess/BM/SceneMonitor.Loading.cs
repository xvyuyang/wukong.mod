using B1UI;
using b1.Plugins.AsyncLoadingScreen;
using WkAccess.A11y;
using WkAccess.A11yMod;
using WkAccess.A11yMod.Patches;
using WkAccess.BM.Battle;
using WkAccess.BM.Navigation;
using WkAccess.BM.UI;

namespace WkAccess.BM;

public static partial class SceneMonitor
{
    private static readonly LoadBarrier Load = new();
    private static bool _modReady, _handoverFailed;
    private static bool _controllerEnded;
    private static volatile bool _shuttingDown;
    internal static bool ShuttingDown => _shuttingDown;
    internal static bool LoadingLocked => ShuttingDown || Load.Locked;
    internal static bool WorldReady => _modReady && GameState.IsInGame;
    internal static void PrepareBoot()
    {
        _modReady = false;
        H_FocusEnter.ForgetPending();
        _shuttingDown = _controllerEnded = false;
        _nextMaintenance = 0;
        _handoverFailed = false;
        Load.Reset();
        Load.Begin();
    }
    internal static void ModInitialized()
    {
        if (!ShuttingDown) _modReady = true;
    }

    // Invalidate managed work and release held controls without probing the
    // world or traversing the old UI tree.
    internal static void BeginShutdown()
    {
        if (ShuttingDown) return;
        _shuttingDown = true;
        _modReady = false;
        Load.Begin();
        ReleasePageInput();
        GameFrameTick.StopPump();
        GameFrameTick.CancelTransient();
        CameraTurnKeys.BeginLoading();
        BindingHold.Cancel();
        global::WkAccess.Integration.Journey.SuspendWorld();
        A11yLog.Info("[加载保护] 游戏退出，停止场景维护和每帧任务");
    }

    private static void BeginLoading(string reason)
    {
        if (ShuttingDown || !Load.Begin()) return;
        _handoverFailed = false;
        ReleasePageInput();
        global::WkAccess.Integration.Journey.SuspendWorld();
        A11yLog.Info("[加载保护] 暂停模组输入、播报和世界更新，" + reason);
        Guard("清除待播内容", A11yTolk.OnLoadingStarted);
        Guard("断开旧弹窗", PopupSpeaker.BeginLoading);
        Guard("清空战斗目标", CombatTracker.ResetFight);
        Guard("断开技能订阅", SkillCdMonitor.LeaveWorld);
        Guard("释放按键", BindingInput.BeginLoading);
        GameFrameTick.CancelTransient();
        Guard("解除战斗辅助", CombatAssists.Leave);
        Guard("清除交互候选", InteractTracker.Stop);
        InteractMonitor.OnBestInteractChanged(null);
    }

    private static void ReleasePageInput()
    {
        H_FocusEnter.ForgetPending();
        Guard("释放旧确认框", ConfirmSpeaker.BeginLoading);
        Guard("断开行囊分类", BagSubTabAnnouncer.Unbind);
        Guard("断开角色页签", BagTabAnnouncer.Unbind);
    }

    private static void ResumePageInput()
    {
        Guard("核对输入页面", EnvironmentScanSpeaker.RecheckInputPages);
        Guard("恢复确认框", ConfirmSpeaker.EndLoading);
        Guard("恢复角色页签", BagTabAnnouncer.TryInit);
        Guard("恢复当前焦点", H_FocusEnter.Resume);
    }

    private static void Guard(string name, Action action)
    {
        try { action(); }
        catch (Exception ex) { A11yLog.Warning($"[加载保护] {name}失败 {ex.Message}"); }
    }

    private static void ScreenOpened()
    {
        Load.Screen(true);
        BeginLoading("加载屏打开");
    }

    private static void ScreenClosed()
    {
        Load.Screen(false);
        if (GameState.AtTitle) TryReleaseLoading();
    }

    // Called after the native input tick. Do not use a timer or the pause release
    // as proof that a new character is ready, and never enter from a worker.
    internal static void TryReleaseLoading()
    {
        if (ShuttingDown || !Load.Locked || !_modReady || Load.WaitingForScreen || !FThreading.IsInGameThread()) return;
        int generation = Load.Generation;
        try
        {
            if (!GameState.TitleOrStartup && !GameState.InGameScene) return;
            // IsInLoading() alone can be false while the movie thread is still
            // active. Match the game's own input gate before looking up a pawn.
            var instance = BGWGameInstanceCS.Get(null);
            if (instance == null || instance.IsDestroyed || !instance.InitGameInstObjDone ||
                instance.GetCurLoadingScreenState() != EGSLoadingScreenState.Idle)
            {
                Load.ForgetPlayer();
                return;
            }
            if (GameState.TitleOrStartup)
            {
                if (Load.Accept(generation, _modReady, true, null, null))
                {
                    TryInitGSG();
                    Guard("恢复界面事件", PopupSpeaker.EndLoading);
                    GamepadScheme.RefreshNow();
                    ResumePageInput();
                    StartupAccessAnnouncer.ResumeTitle();
                    A11yLog.Info("[加载保护] 已交还标题和菜单操作");
                }
                return;
            }
            if (UGameplayStatics.IsGamePaused(instance) ||
                BGW_PauseGameMgr.Get(instance)?.IsBattlePaused != false ||
                GSG.Context is not { IsDestroyed:false } context || !GSG.IsPlayerReady() ||
                UGSE_EngineFuncLib.GetFirstLocalPlayerController(context) is not { IsDestroyed:false } pc ||
                pc.GetControlledPawn() is not { IsDestroyed:false } player || player.IsActorBeingDestroyed() ||
                !player.IsLocallyControlled() || player.World is not { IsDestroyed:false } world ||
                !ReferenceEquals(world, pc.World))
            {
                Load.ForgetPlayer();
                return;
            }
            if (!Load.Accept(generation, _modReady, false, world, player)) return;
            _controllerEnded = false;
            global::WkAccess.Integration.Journey.Travel(false);
            TryInitGSG();
            TryBackfillMapName();
            Guard("恢复界面事件", PopupSpeaker.EndLoading);
            ResumePageInput();
            A11yLog.Info("[加载保护] 世界和本地角色已稳定，恢复游戏内辅助");
            ResetSubscribeGates();
            WorldEntityScanner.InvalidateCache();
            GamepadScheme.RefreshNow();
            Guard("异常状态", () => StatusOnset.TryInit(world));
            Guard("战斗辅助", CombatAssists.Refresh);
            Guard("棍式", PlayerStanceFacts.OnSceneReady);
            Guard("锁定", NativeLockObserver.OnSceneReady);
            Guard("跟锁", FollowLock.OnSceneReady);
            Guard("土地庙", RebirthPointLibrary.NotifySceneReady);
            Guard("技能恢复", SkillCdMonitor.ResumeAfterSceneChange);
            Guard("过场订阅", RebindCgOnNewWorld);
            Guard("经验事件", SoundHintSpeaker.OnPlayerReady);
            Guard("剧情状态", StoryMediaSignals.NotifyEnteredGame);
        }
        catch (Exception ex)
        {
            Load.ForgetPlayer();
            if (!_handoverFailed) A11yLog.Warning("[加载保护] 等待游戏世界 " + ex.Message);
            _handoverFailed = true;
        }
    }
}
