using System.Collections.Generic;
using b1.EventDelDefine;   // 2026-10-12 §2.2：Del_UnitDead / Del_Void_Actor / Del_EnterInteractActiveArea / Del_Param_APawn
using WkAccess.A11y;
using WkAccess.A11y.UE;
using WkAccess.A11yMod;
using WkAccess.BM.Battle;

namespace WkAccess.BM.Navigation;

/// <summary>扫描的建筑、敌人、交互物各有一个锁定槽。剧情和收集由 F2 的 StationMenu 独立持有。</summary>
public static partial class NavMenu
{
    /// <summary>Selecting 为剧情与收集菜单。TeleportConfirm 只用于扫描锁的传送确认。</summary>
    public enum Mode { Idle, Selecting, TeleportConfirm }

    // 同一个模式也可能是途中重新打开的菜单，不能只比较模式值。
    static long _menuRevision;
    internal static long MenuRevision => System.Threading.Interlocked.Read(ref _menuRevision);
    static Mode _currentMode = Mode.Idle;
    public static Mode CurrentMode
    {
        get => _currentMode;
        private set { _currentMode = value; System.Threading.Interlocked.Increment(ref _menuRevision); }
    }

    static NavMenu()
    {
        // 导航结束时只处理原发起者，避免清掉同名的新锁。
        RouteFollower.Arrived += _ => QueueFollowEnd(arrived: true);

        // Boss 被击败 → 若正是当前锁定目标，就地收工（2026-09-19 王灵官：详见 OnBossDefeated）
        Battle.DefeatSpeaker.Defeated += OnBossDefeated;

        // 剧情把玩家挪走了（CG 里被演出送到下一站）→ 导航侧已自行停止，这里把锁槽也解开，
        // 免得锁槽一直挂着"已锁定"、下次短按上键还提示在导航（2026-09-19）
        RouteFollower.AutoStopped += _ => QueueFollowEnd(arrived: false);
    }

    static void QueueFollowEnd(bool arrived)
    {
        // FinishFollow 在通知返回后清空发起人。只在通知发生时取一次，不能等排队结束再读新导航。
        // 每次锁定都新建 NavPoint，即便同名、同坐标、同槽也不会复用旧引用。
        var owner = RouteFollower.CurrentOwner as NavPoint;
        if (owner == null) return;
        FThreading.RunOnGameThread(() =>
        {
            try
            {
                // 进入可锁定范围后，Y、部位选择和传送仍需要同一只敌人。
                if (arrived && (ReferenceEquals(owner, _interactLock) || ReferenceEquals(owner, _enemyLock))) return;
                UnlockSlot(owner);
            }
            catch { }
        });
    }

    /// <summary>原生击败事件只解除对应敌人锁，保留其他锁定槽。</summary>
    static void OnBossDefeated(string defeatedName)
    {
        FThreading.RunOnGameThread(() =>
        {
            try
            {
                if (NameHits(_enemyLock, defeatedName))
                {
                    A11yLog.Info($"[NavMenu] {defeatedName} 已击败：怪物锁收工");
                    AutoUnlock(_enemyLock, "目标已击败，导航结束");
                }
            }
            catch (Exception ex) { A11yLog.Warning($"[NavMenu] 击败收工异常: {ex.Message}"); }
        });
    }

    /// <summary>锁定目标名与击败名是不是同一个目标：归一化后整名相等，或去掉区域前缀（"·" 前）后相等
    /// （兼容"灰烬林-火燎一关" vs 单位名"火燎一关"、"王灵官" vs "王灵官·真身"）。</summary>
    static bool NameHits(NavPoint? t, string defeatedName)
    {
        if (t == null || string.IsNullOrEmpty(t.Name) || string.IsNullOrEmpty(defeatedName)) return false;
        var a = AreasData.NormalizeName(t.Name);
        var b = AreasData.NormalizeName(defeatedName);
        if (a == "" || b == "") return false;
        if (a == b) return true;
        int ia = a.LastIndexOf('·'), ib = b.LastIndexOf('·');
        if (ia >= 0 && a.Substring(ia + 1) == b) return true;
        if (ib >= 0 && b.Substring(ib + 1) == a) return true;
        return false;
    }

    public class NavPoint
    {
        public string Name = "";
        public float X, Y, Z;
        public AActor? Actor;   // 动态目标（怪物/Boss）实时跟踪用
        public int InteractCounterAtLock = -1;   // 交互物锁定时的交互计数（-1=非交互物锁定）
        public EBGUInteractUnitState? InteractStateAtLock;   // 锁定时的持久状态（null=未记录；2026-08-31 门解锁修复）
        /// <summary>重捕次数（2026-09-19 锁定自愈）：目标销毁后自动找同名的重捕了几次。
        /// 0 = 从没丢过。用在日志和"重捕上限"判断上。</summary>
        public int ReacquireCount;
        /// <summary>上次尝试重捕的时刻（TickCount）。节流用，别每 500ms 巡检都全量枚举。</summary>
        public int LastReacquireMs;
        /// <summary>丢了多少次（含"这次又丢了"）。到上限就不再重捕，免得永久卡着一个死目标。</summary>
        public int LostCount;
        /// <summary>AD659-61：只有本次主动扫描装槽时才建立；原生锁定不设置此字段。</summary>
        internal ScanLockIdentity? ScanOrigin;
    }

    /// <summary>最近锁定的那个槽（2026-09-19）：同时锁了多个时，短按上键优先报"刚锁的那个"。</summary>
    static NavPoint? _lastLockSlot;

    /// <summary>锁定机制最近一次"挂上目标"的时刻（UTC 毫秒；0 = 这次会话还没挂过）。
    /// <para>用途只有一个（2026-10-09 路标声呐，计划 §3.5）：<c>\</c>／手柄短按上键那一下要在
    /// "锁定的目标"与"声呐钉着的目标"这两根<b>同级</b>的钩子之间挑一个——用户口径"看谁后挂"。
    /// 声呐那边的时刻是 <c>WaypointSonar.MarkerAttachedAtMs</c>，<b>两边必须用同一个时钟</b>
    /// （Environment.TickCount 会绕圈，跨圈比较会翻车，所以都用 UTC 毫秒）。</para>
    /// <para>什么时候记：三个锁槽挂上／改挂那一下（<see cref="NoteLockAttached"/> 的三个调用点），
    /// 以及游戏原生锁定成功时，保证即使补槽失败也能比较声呐和锁定的先后顺序。</para></summary>
    public static long LastLockAttachedMs { get; private set; }

    /// <summary>记一次"刚挂上锁定"（见 <see cref="LastLockAttachedMs"/> 那段注释）。</summary>
    public static void NoteLockAttached() => LastLockAttachedMs = DateTime.UtcNow.Ticks / 10000;

    // ── 四个独立锁定槽（互不冲突：长按哪里锁定，就长按哪里解锁）──
    static NavPoint? _landmarkLock;   // 左键：坐标（土地庙/打坐等）
    internal static event Action<AActor?>? EnemyLockChanged;
    static NavPoint? _enemyLock;
    static void SetEnemyLock(NavPoint? value)
    {
        if (ReferenceEquals(_enemyLock, value)) return;
        _enemyLock = value;
        EnemyLockChanged?.Invoke(value?.Actor);
    }
    static NavPoint? _interactLock;   // 右键：交互物（原 LT，2026-08-21 迁移）

    // 2026-10-08 清理：IsEnemyLocked（只问"锁了没有"）全仓无人调，判定一律走 IsEnemyLockedOn；已删。

    /// <summary>怪物锁此刻锁着谁（null = 没锁）。回车锁定（<c>A11yMod/GameTargetLock</c>）用它判断
    /// "强行锁定这一半是不是已经在目标上"——原生锁定与强行锁定是两套独立的东西（2026-10-04）。</summary>
    public static AActor? LockedEnemyActor => _enemyLock?.Actor;

    /// <summary>这个目标是不是正被强行锁定（2026-10-04 回车兜底用）。</summary>
    public static bool IsEnemyLockedOn(AActor? actor)
        => actor != null && _enemyLock != null && ReferenceEquals(_enemyLock.Actor, actor);

    /// <summary>怪物锁"还活着、还能用"吗（2026-09-19 招云手势分流用）：锁在 + 目标没消失没判死 = true。
    /// 只在游戏线程刷新（PollLockedTarget 每 ~500ms 一次），其它线程只读这个结果
    /// —— UE 接口不能从轮询线程摸（同款教训见 InvisibleMonitor/RouteFollower）。</summary>
    public static volatile bool EnemyLockUsable;

    /// <summary>刷新 EnemyLockUsable（游戏线程）。锁的目标已消失/已判死 → false，
    /// 让"双击下键"从"怪物传送询问"让位给"招云"（不然打完一只小怪就飞不起来了）。</summary>
    static void RefreshEnemyLockUsable()
    {
        var t = _enemyLock;
        if (t == null) { EnemyLockUsable = false; return; }
        if (t.Actor == null) { EnemyLockUsable = true; return; }   // 静态坐标锁：没有活体可查，按能用算
        try
        {
            if (t.Actor.IsDestroyed) { EnemyLockUsable = false; return; }
            var bar = BGU_DataUtil.GetReadOnlyData<BUC_UnitBarInfoData>(t.Actor);
            EnemyLockUsable = !(bar != null && bar.IsDead);
        }
        catch { EnemyLockUsable = true; }
    }

    // ── 游戏原生锁的读口（2026-10-05）──────────────────────────
    // 直接用游戏自己的锁定键或跟随回锁时，可能只有原生锁。
    // 改法：这些只读入口改成"锁槽优先，三个槽都空就认游戏此刻锁着的那只"（NativeLockPoint）。
    // 只读、不装槽、不起导航：原生锁自己解了或目标没了，下一拍现读就是 null，不用记账。

    /// <summary>游戏自己（原生锁定）此刻锁着谁（null = 没锁）。UE 接口，只能在游戏线程调。</summary>
    public static AActor? NativeLockedActor()
    {
        try
        {
            var pawn = WkUtils.GetControlledPawn();
            return pawn == null ? null : BGUFunctionLibraryCS.GetUnitLockTargetActor(pawn);
        }
        catch (Exception ex) { A11yLog.Warning($"[NavMenu] 读游戏原生锁异常: {ex.Message}"); return null; }
    }

    /// <summary>游戏原生锁此刻锁着"玩家自己手动锁的那只"吗（游戏线程刷新，其它线程只读；下键短按分流用）。
    /// <para>为什么只认手动锁（<c>ELockTargetWayType.Manual</c>）：下键短按是手柄扫怪的主力键，
    /// 游戏自己挂的自动锁/技能锁要是也算数，那玩家在战斗里想扫怪时会一直被"报那只怪的方位"顶掉
    /// ——那是功能倒退。G / \ 那两个键盘键不做这个限制（都是玩家主动按的，报镜头锁着谁都有用）。</para></summary>
    public static volatile bool NativeManualLockPresent;

    /// <summary>刷新 NativeManualLockPresent（游戏线程，跟锁定巡检 ~500ms 一拍）。</summary>
    static void RefreshNativeLockPresence()
    {
        try
        {
            var a = NativeLockedActor();
            NativeManualLockPresent = a != null && !a.IsDestroyed && IsNativeLockManual();
        }
        catch { NativeManualLockPresent = false; }
    }

    /// <summary>游戏那把锁是不是"手动锁"（玩家/我们锁的），与 <c>GameTargetLock.HasManualLock</c> 同口径。
    /// 自动锁/技能锁状态下游戏那个锁定开关不好惹（再调一下会去锁它自己挑的目标），所以只读它的类型。</summary>
    static bool IsNativeLockManual()
    {
        try
        {
            var pawn = WkUtils.GetControlledPawn();
            var info = pawn == null ? null : BGUFunctionLibraryCS.BGUGetTargetInfo(pawn);
            return info != null && info.LockTargetActor != null && info.LockTargetWayType == ELockTargetWayType.Manual;
        }
        catch { return false; }
    }

    /// <summary>下键短按该走"播报锁定目标"还是"扫怪"：怪物槽锁着 → 播报；
    /// 槽空但游戏**手动原生锁**着 → 也播报（2026-10-05 用户要求"手柄也这么改"）。
    /// 读的是游戏线程刷好的标志，轮询线程上不碰 UE 接口。</summary>
    public static bool HasEnemyLockOrNative => _enemyLock != null || NativeManualLockPresent;

    /// <summary>是否已锁定建筑（左键双击传送询问入口判断用，08.22.5）。</summary>
    public static bool IsLandmarkLocked => _landmarkLock != null;

    /// <summary>是否已锁定交互物（右键双击传送询问入口判断用，08.22.5）。</summary>
    public static bool IsInteractLocked => _interactLock != null;

    // ── XInputPoller 事件入口（均已在游戏线程）─────────────────

    /// <summary>教学序章地图（打二郎神）：导航全部静默透传，不干扰教学引导。</summary>
    static bool TutorialBlocked()
    {
        if (!GameState.IsTutorialMap) return false;
        A11yLog.Debug("[NavMenu] 守卫: 教学序章地图，导航静默");
        return true;
    }

    /// <summary>长按左光标（只管建筑锁）：菜单/传送确认中→忽略（菜单只有上键长按能退出）；
    /// 建筑已锁定→解锁（仅当导航由建筑锁发起才停，不误伤别人导航）；否则锁定刚播报的建筑（土地庙/打坐点）。</summary>
    public static void OnLeftLongPress()
    {
        if (TutorialBlocked()) return;
        if (CurrentMode != Mode.Idle) return;   // 仅空闲态可锁定（Selecting/TeleportConfirm 装聋，2026-08-23 防传送确认中误触发）
        if (_landmarkLock != null)
        {
            RouteFollower.StopIfOwner(_landmarkLock);
            _landmarkLock = null;
            Speak("已解锁");
            return;
        }
        LockBuilding();
    }

    /// <summary>将当前扫描目标装入交互锁槽。
    /// 记录交互计数 + 持久状态快照（开箱/拾取后计数或状态变化 → PollLockedTarget 自动解锁，2026-08-31）。
    /// 已有旧锁先收自己那趟导航（StopIfOwner，不误停别人发起的）。</summary>
    static void ApplyInteractLock(NavPoint t, AActor? actor)
    {
        if (_interactLock != null)
        {
            RouteFollower.StopIfOwner(_interactLock);
            _interactLock = null;
        }
        _interactLock = t;
        _lastLockSlot = t;
        NoteLockAttached();   // 锁定挂上时刻（路标声呐"后挂优先"比较用，2026-10-09）
        try
        {
            var idata = BGU_DataUtil.GetReadOnlyData<BUC_InteractData>(actor);
            if (idata != null)
            {
                t.InteractCounterAtLock = idata.InteractCounter;
                t.InteractStateAtLock = idata.InteractUnitStatePersistent;
            }
        }
        catch { }
    }

    // F3 接手时只收回菜单和未确认的传送，不动已经锁定的目标或正在执行的传送。
    internal static void HandOffToSettings()
    {
        if (CurrentMode != Mode.Idle) Exit("");
    }

    /// <summary>退出菜单（可带提示语）。也清空锁定点传送目标（2026-08-23：开背包等公共清理路径）。</summary>
    static void Exit(string msg)
    {
        ExitMenuState();
        _teleportPending = null;
        if (!string.IsNullOrEmpty(msg)) Speak(msg);
    }

    /// <summary>页面切换后自动退出剧情菜单（原"输入型页面打开时自动退出"，2026-08-11）。
    /// 场景：呼出菜单后开背包/修行页，菜单若不退出，摇杆会继续翻站。
    /// 2026-08-18：传送确认态同样退出（确认状态回到空闲，防误触发）。
    /// <para>2026-10-05 判据放宽：从"mod 那份输入页面清单"扩到"任何非战斗主页面"
    /// （入口在 <see cref="A11yMod.MenuGate.OnGateMaybeChanged"/>，用的是那道呼出闸的反面——
    /// 大地图/拍照/炼丹那类清单外的页面从此也会让菜单自动退出；2026-10-10 §四.5·5.4 之前
    /// 由 <c>MenuGate.PollAutoExit</c> 每 ~100ms 巡一遍，那支巡检已删，改事件触发 + 一次性 200ms 确认）。
    /// <paramref name="why"/> 只进日志，默认值保持手柄那一拍原来那句说法。</para></summary>
    public static void ExitMenuOnUiOpen(string why = "输入型页面打开")
    {
        if (CurrentMode == Mode.Selecting)
        {
            A11yLog.Info($"[NavMenu] {why}，剧情菜单自动退出");
            Exit("");
        }
        else if (CurrentMode == Mode.TeleportConfirm)
        {
            A11yLog.Info($"[NavMenu] {why}，传送确认自动退出");
            Exit("已取消");
        }
    }

    // 2026-10-07：原 <c>OnCombatStarted()</c>（战斗一开始就退掉剧情菜单/传送确认）**已删除**——
    // 盲人玩家反馈"不要战斗闸门"，战斗中四个十字键都能按了，菜单留着也能操作，没人再需要替玩家退菜单。
    // 想恢复旧行为：照 git 历史里 2026-10-07 之前那版把那个方法加回来，并在 CombatGate.SetActive 里调用。

    // ── 回车统一入口（2026-10-04 用户要求：锁定都放到回车上）────────────────
    //
    // 用户原话："alt+u/i/o 是锁定建筑/怪物/交互物，我现在想直接统一入口，都放到回车上。比如我在跑图的时候，
    // 按 u 键扫到一个建筑，直接按回车就能锁定上，用的是强行锁定的模块；如果是按 i 键扫到一个怪物，
    // 那就是优先原生锁定，不行就强行锁定；如果是 o 键扫到的交互物，也是强行锁定模块。"
    //
    // 所以回车按"最后扫到的是哪一类"分发（EnvironmentScanner.LastSpokenKind，分发在
    // KeyboardHotkeys.LockScannedTarget）：怪物那一半在 A11yMod/GameTargetLock.cs（原生优先 + 强行兜底），
    // 建筑/交互物这两半就是这里 —— 它们本来就只有"强行锁定"一种，用的还是左/右十字长按那同一套锁槽。
    // （用户当天二次追加："那个 alt+u/i/o 不要了"→ 键盘上那三个 Alt 锁定键当晚删除，
    //  NavMenu 这边只有手柄长按还在调 OnLeftLongPress/OnInteractLongPress，本节的入口就只剩回车。）
    //
    // 与手柄长按那一套的两点差别（有意）：
    //   ①语义是"锁的是刚扫到的那个"：已经锁着它才解锁，锁着别的就**直接换成它**
    //     （长按那套是纯开关：有锁就解，不看锁的是谁）；
    //   ②播报只留结果（"强行锁定成功"/"已解锁"，与回车锁怪那一套一个口径），
    //     不像长按那样念"已锁定，XX"——名字刚扫描时已经念过了。

    /// <summary>回车：锁定/解锁"刚扫到的建筑"（<see cref="EnvironmentScanner.LastSpokenBuilding"/>）。
    /// 守卫与长按一致：教学序章地图、菜单/传送确认中（非 Idle）→ 装聋。</summary>
    public static void ToggleScannedBuilding()
    {
        if (TutorialBlocked()) return;
        if (CurrentMode != Mode.Idle)
        {
            A11yLog.Info($"[NavMenu] 回车锁建筑忽略：当前非空闲态（{CurrentMode}）");
            return;
        }
        var t = EnvironmentScanner.LastSpokenBuilding;
        if (t == null)
        {
            Speak(BindingPrompts.MissingBuildingTarget());
            return;
        }
        if (IsLockedOn(_landmarkLock, t))
        {
            RouteFollower.StopIfOwner(_landmarkLock);
            _landmarkLock = null;
            A11yLog.Info($"[NavMenu] 回车解锁建筑: {t.Name}");
            Speak("已解锁");
            return;
        }
        if (LockBuilding(speak: false))
        {
            // 留一行 Info：回车那条路的"锁上了哪座建筑"在日志里必须查得到
            // （共享的 LockBuilding 只留 Debug，文件里最低级别是 Info）
            A11yLog.Info($"[NavMenu] 回车锁定建筑: {t.Name}");
            Speak(ReferenceEquals(RouteFollower.CurrentOwner, _landmarkLock) && _landmarkLock != null
                ? "强行锁定成功" : "已锁定，导航未启动");
        }
        else Speak(Integration.Catalog.Labels["route.rescan"]);
    }

    /// <summary>回车：锁定/解锁"刚扫到的可交互物"（<see cref="EnvironmentScanner.LastSpokenInteract"/>）。
    /// 与 <see cref="ToggleScannedBuilding"/> 同款（含"锁着别的就换成它"与只报结果）。</summary>
    public static void ToggleScannedInteract()
    {
        if (TutorialBlocked()) return;
        if (CurrentMode != Mode.Idle)
        {
            A11yLog.Info($"[NavMenu] 回车锁交互物忽略：当前非空闲态（{CurrentMode}）");
            return;
        }
        var t = EnvironmentScanner.LastSpokenInteract;
        if (t == null)
        {
            Speak(BindingPrompts.MissingInteractTarget());
            return;
        }
        if (IsLockedOn(_interactLock, t))
        {
            RouteFollower.StopIfOwner(_interactLock);
            _interactLock = null;
            A11yLog.Info($"[NavMenu] 回车解锁交互物: {t.Name}");
            Speak("已解锁");
            return;
        }
        if (LockInteract(speak: false))
        {
            A11yLog.Info($"[NavMenu] 回车锁定交互物: {t.Name}");
            Speak(ReferenceEquals(RouteFollower.CurrentOwner, _interactLock) && _interactLock != null
                ? "强行锁定成功" : "已锁定，导航未启动");
        }
        else
        {
            // 到这里的失败只有一种：扫描到的那一刻还在、装锁那一刻已经消失了（LockInteract 里判的）
            A11yLog.Info($"[NavMenu] 回车锁交互物失败: {t.Name} 已消失");
            Speak(Integration.Catalog.Labels["route.rescan"]);
        }
    }

    /// <summary>锁槽是不是正锁着这个扫描目标（回车"再按一次 = 解锁"判断用）。
    /// <para>扫描每次都新建 <see cref="ScanTarget"/> 对象，所以不能比对象：有活体就比 Actor 引用
    /// （与 <see cref="IsEnemyLockedOn"/> 同一口径）；静态坐标目标（Actor 为空）比名字 + 坐标
    /// （1 米内算同一个点——同名土地庙在扫描半径里可能出现两座）。</para></summary>
    static bool IsLockedOn(NavPoint? slot, ScanTarget t)
    {
        if (slot == null) return false;
        if (t.Actor != null) return ReferenceEquals(slot.Actor, t.Actor);
        if (slot.Actor != null) return false;
        if (slot.Name != t.Name) return false;
        float dx = slot.X - t.Position.X, dy = slot.Y - t.Position.Y, dz = slot.Z - t.Position.Z;
        return dx * dx + dy * dy + dz * dz <= 100f * 100f;
    }

    /// <summary>锁定刚播报的建筑（长按左十字 / 回车共用）。<paramref name="speak"/> = false 时由调用方出声
    /// （回车那边要的是"先装锁、后出声"，且只说一句结果）。
    /// 返回 true = 锁装上了。</summary>
    static bool LockBuilding(bool speak = true)
    {
        var t = EnvironmentScanner.LastSpokenBuilding;
        if (t == null)
        {
            if (speak) Speak("没有可锁定的建筑");
            return false;
        }
        if (t.Actor == null || !EnvironmentScanner.VisibleTarget(t.Actor))
        {
            if (speak) Speak(Integration.Catalog.Labels["route.rescan"]);
            return false;
        }
        _landmarkLock = new NavPoint
        {
            Name = t.Name,
            X = t.Position.X,
            Y = t.Position.Y,
            Z = t.Position.Z,
            Actor = t.Actor,
            ScanOrigin = ScanLockIdentity.Capture(ScanLockOrigin.Building, t.Name, t.Actor),
        };
        _lastLockSlot = _landmarkLock;
        NoteLockAttached();   // 锁定挂上时刻（路标声呐"后挂优先"比较用，2026-10-09）
        A11yLog.Debug($"[NavMenu] 锁定建筑: {t.Name}");
        if (speak) Speak($"已锁定，{t.Name}");
        // 锁定即启动 AI 完整跟随（弯道/进度/偏离/到达，起步播全长），owner=建筑锁（只有左键长按能停）
        StealNavigation(_landmarkLock);   // 导航归别人 → 撕旧票（锁与导航一一对应）
        RouteFollower.StartFollowTo(_landmarkLock);
        if (speak && !ReferenceEquals(RouteFollower.CurrentOwner, _landmarkLock)) Speak("已锁定，导航未启动");
        return true;
    }

    /// <summary>长按下光标（只管怪物锁）：菜单/传送确认中→忽略；否则把"刚扫到的怪"锁上
    /// （2026-08-17 用户要求：怪物锁由仅追踪播报改为锁定即导航）。
    ///
    /// <para>与键盘回车共用 <see cref="GameTargetLock.LockScannedEnemy"/>。原生锁成功也补挂带路锁槽，
    /// 已有手动原生锁时只补槽。同一目标已有锁槽时，再按解除槽和对应的手动原生锁。</para></summary>
    public static void OnDownLongPress()
    {
        if (TutorialBlocked()) return;
        if (CurrentMode != Mode.Idle) return;   // 仅空闲态可锁定（Selecting/TeleportConfirm 装聋，2026-08-23 补防传送确认中误锁怪）
        if (EnvironmentScanner.LastSpokenEnemy == null)
        {
            // 手柄这条路的说法（那套里那句"先按 I 扫一个怪"是键盘口径，不能照搬给手柄）
            Speak("请先短按选择目标");
            return;
        }
        GameTargetLock.LockScannedEnemy(gamepad: true);
    }

    /// <summary>长按右十字（只管交互锁）：菜单/传送确认中→忽略；交互物已锁定→解锁（仅当导航由交互锁发起才停）；否则锁定刚播报的交互物。</summary>
    public static void OnInteractLongPress()
    {
        if (TutorialBlocked()) return;
        if (CurrentMode != Mode.Idle) return;   // 仅空闲态可锁定（Selecting/TeleportConfirm 装聋，2026-08-23 防传送确认中误触发）
        if (_interactLock != null)
        {
            RouteFollower.StopIfOwner(_interactLock);
            _interactLock = null;
            Speak("已解锁");
            return;
        }
        LockInteract();
    }

    /// <summary>锁定刚播报的怪物/Boss（长按下键 + 回车兜底都走这里），2026-08-17 起锁定即导航：
    /// 敌人进入游戏允许的镜头锁定距离并通过视线复核后结束引导，保留追踪。
    /// <paramref name="speak"/> = false 时由调用方负责出声（回车兜底只要一句结果"强行锁定成功"，
    /// 过程不啰嗦，见 <see cref="ForceLockEnemy"/>）。
    /// 返回 true = 锁装上了。</summary>
    static bool LockEnemy(bool speak = true)
    {
        var t = EnvironmentScanner.LastSpokenEnemy;
        if (t == null)
        {
            if (speak) Speak("请先短按选择目标");
            return false;
        }
        var actor = t.Actor;
        if (actor != null && actor.IsDestroyed)
        {
            if (speak) Speak("目标已消失");
            return false;
        }
        var point = new NavPoint
        {
            Name = t.Name,
            X = t.Position.X, Y = t.Position.Y, Z = t.Position.Z,
            Actor = actor,
            ScanOrigin = ScanLockIdentity.Capture(ScanLockOrigin.Enemy, t.Name, actor),
        };
        SetEnemyLock(point);
        _lastLockSlot = point;
        NoteLockAttached();   // 锁定挂上时刻（路标声呐"后挂优先"比较用，2026-10-09）
        A11yLog.Debug($"[NavMenu] 锁定怪物: {point.Name}");
        if (speak) Speak("已锁定");
        // 2026-08-17 用户要求：怪物锁改为锁定即导航（原仅追踪播报）。
        // 锁定即启动 AI 完整跟随（弯道/进度/偏离/到达，起步播全长），owner=怪物锁（只有下键长按能停）
        StealNavigation(point);   // 导航归别人 → 撕旧票（锁与导航一一对应）
        RouteFollower.StartFollowTo(point);
        if (speak && !ReferenceEquals(RouteFollower.CurrentOwner, point)) Speak("已锁定，导航未启动");
        return true;
    }

    /// <summary>强行锁定"刚扫到的怪"（2026-10-04 用户想法：回车锁怪的第二半）。
    /// 动作与长按下键**完全同一套**（装怪物槽 + 立刻发起 AI 完整跟随导航），
    /// 唯一的区别是**不做开关语义**：已经锁着这只也照样重装，不会变成"解锁"
    /// ——长按下键那套是开关（<see cref="OnDownLongPress"/>），回车兜底要的是"无论如何给老子锁上"。
    /// 守卫与手柄一致：教学序章地图、mod 的门开着 → 直接拒绝（返回 false）。
    /// <para><paramref name="speak"/> 默认 false：调用方（<c>GameTargetLock</c>）自己说结果那一句
    /// （2026-10-04 用户要求播报只留"原生锁定成功/强行锁定成功"，过程全进日志）。
    /// 装完锁后导航的起步播报是**排队式**（<c>interrupt: false</c>），不会掐掉结果那一句。</para></summary>
    public static bool ForceLockEnemy(bool speak = false)
    {
        if (TutorialBlocked()) return false;
        if (CurrentMode != Mode.Idle) return false;
        return LockEnemy(speak);
    }

    /// <summary>解除怪物锁（长按下键与回车兜底共用一支；只停"怪物锁自己发起的导航"——不误伤别的槽，
    /// 这条规矩是 2026-08-17 定的）。返回 true = 原本确实锁着（调用方据此决定播报）。</summary>
    public static bool UnlockEnemy()
    {
        if (_enemyLock == null) return false;
        RouteFollower.StopIfOwner(_enemyLock);
        SetEnemyLock(null);
        return true;
    }

    /// <summary>锁定刚播报的交互物（长按右十字 / 回车共用）。<paramref name="speak"/> = false 时由调用方出声
    /// （回车那边只要一句结果）。返回 true = 锁装上了。</summary>
    static bool LockInteract(bool speak = true)
    {
        var t = EnvironmentScanner.LastSpokenInteract;
        if (t == null)
        {
            if (speak) Speak("请先短按选择目标");
            return false;
        }
        var actor = t.Actor;
        if (actor == null || !EnvironmentScanner.VisibleTarget(actor))
        {
            if (speak) Speak(Integration.Catalog.Labels["route.rescan"]);
            return false;
        }
        var lockPoint = new NavPoint
        {
            Name = t.Name,
            X = t.Position.X, Y = t.Position.Y, Z = t.Position.Z,
            Actor = actor,
            ScanOrigin = ScanLockIdentity.Capture(ScanLockOrigin.Interact, t.Name, actor),
        };
        // 记录锁定时的交互计数 + 持久状态快照：打开/拾取后计数或状态变化 → 自动解锁
        // （状态快照 2026-08-31：门/机关等"计数不变、本体不动"的交互物靠状态变化识别）
        ApplyInteractLock(lockPoint, actor);
        A11yLog.Debug($"[NavMenu] 锁定交互物: {lockPoint.Name} (InteractCounter={lockPoint.InteractCounterAtLock} 状态={lockPoint.InteractStateAtLock?.ToString() ?? "null"})");
        if (speak) Speak("已锁定");
        // 锁定即启动 AI 完整跟随（弯道/进度/偏离/到达，起步播全长），owner=交互锁（只有右键长按能停）
        StealNavigation(lockPoint);   // 导航归别人 → 撕旧票（锁与导航一一对应）
        RouteFollower.StartFollowTo(lockPoint);
        if (speak && !ReferenceEquals(RouteFollower.CurrentOwner, lockPoint)) Speak("已锁定，导航未启动");
        return true;
    }

    public static void PollLockedTarget()
    {
        try
        {
            if (!_eventDriven) TryInitLockEvents();

            if (!_eventDriven)
            {
                // 事件订不上（玩家 pawn / 事件集没就绪）：老路径原样兜底（≈500ms 一趟全量判据）
                PollAllSlots();
                return;
            }

            SyncTargetSubs();   // 每拍纯引用比对（零 UE 调用）：槽换了/清了就换订/退订

            long now = Environment.TickCount;
            if (now - _lastSlowMs < SLOW_INTERVAL_MS) return;   // 1 秒慢表：其余判据全归事件
            _lastSlowMs = now;
            SlowCheck();
        }
        catch (Exception ex)
        {
            A11yLog.Warning($"[NavMenu] 锁定巡检异常: {ex.Message}");
        }
    }

    // ════════════════ 锁定目标巡检：事件主干 + 1 秒慢表（2026-10-12 性能改造 §2.2）════════════
    // 替掉什么：原来只有一支 ≈500ms 的巡检（XInputPoller 每 15 拍 → PollLockedTarget），判据全是
    // "再查一遍"（销毁 / 交互组件没了 / 交互计数 / 持久状态 / 挪走 50 米）。
    // 现在：锁定那一刻起给目标挂"没了就叫我"的事件，事件一到当场解锁；换不掉的判据留给 1 秒慢表
    // （XInputPoller 那一行本次不动，慢表仍由它驱动，只是节流到 1 秒）。
    // 订了什么（反编译实锤见各订阅点注释）：
    //   · 怪物槽 → 目标**自己**事件集上的 Evt_UnitDead（死亡即解锁）；
    //   · 交互物槽 → 目标自己事件集上的 Evt_TriggerFinishInteract（被开/被交互完成）+
    //     目标 BUC_InteractData.OnInteractUnitStatePersistentChg（门/机关/宝箱的持久状态变化）；
    //   · 玩家 pawn 事件集上的 Evt_LeaveActiveArea（交互物走远出可交互区、或交互组件销毁）；
    //   · 玩家集子上的 Evt_BPS_OnControlledPawnChange（换人/变身 → 玩家级订阅重挂）。
    // 换不掉的（留 1 秒慢表）：RefreshEnemyLockUsable（招云手势分流）、RefreshNativeLockPresence
    //   （下键短按分流）、目标销毁 → 怪先"重捕同名怪"（锁定自愈，凤翅将军换壳）其余就地解锁、
    //   采集物/宝箱被挪走 50 米。
    // 坑（2026-10-12 用反编译器实核，见报告）：引擎侧 AActor.OnDestroyed <b>挂不上 mod 的托管处理器</b>——
    //   ① 它是**只读属性**（get 返回缓存的 FActorDestroyedSignature，无 setter，写不了 `+=`）；
    //   ② 唯一入口 FDelegateBase<T>.Bind(handler) 里 LookupTable.GetFunctionAddress 要求
    //      `del.Target as UObject` + FindFunction（即处理器必须是某个 UObject 上的原生 UFunction），
    //      mod 的静态类不是；兜底的 BindHook 只对游戏自己
    //      RegisterUIDelegateConvertor<Signature,Wrapper> 开过口的委托类型生效（b1\BGW_ScriptMgr.cs:70-95，
    //      全仓没有调用点）。
    //   ⇒ "被销毁但没死"（换图清场 / OnlyDestroyUnit）仍由慢表兜（≤1 秒）。
    //   要即时就只有一条路：在 A11yMod\Patches\ 里给 AActor.OnDestroyed/OnEndPlay 挂一个 Harmony 后置
    //   把"某 actor 没了"广播出来（那是别的文件的活，本次未做）。

    /// <summary>锁定巡检是否已改事件主干（给 SceneMonitor 那支 2 秒心跳做闸用）。</summary>
    public static bool EventDriven => _eventDriven;
    static bool _eventDriven;
    static bool _firstEventLogged;
    /// <summary>慢表间隔（毫秒）：事件主干接管后，那一拍 1 秒才真跑一次判据。</summary>
    const int SLOW_INTERVAL_MS = 1000;
    static long _lastSlowMs;

    /// <summary>一个锁槽的"目标级"订阅（怪物槽 / 交互物槽各一份；按 actor 引用比对自动换订）。
    /// 委托存字段里是为了退订时能还回同一个实例。</summary>
    sealed class SlotSub
    {
        public AActor? Actor;
        public BUS_GSEventCollection? Col;
        /// <summary>怪：单位级 Evt_UnitDead（声明 BUS_EventCollectionCS.cs:281）。</summary>
        public Del_UnitDead? OnDead;
        /// <summary>交互物：单位级 Evt_TriggerFinishInteract（声明 BUS_EventCollectionCS.cs:840）。</summary>
        public Del_Void_Actor? OnFinishInteract;
        /// <summary>交互物：BUC_InteractData 的持久状态变化（声明 BUC_InteractData.cs:233，
        /// 官方订阅范式 BIS_PersistentECSDataSystem.cs:83-87）。</summary>
        public BUC_InteractData? Data;
        public Action<EBGUInteractUnitState, EBGUInteractUnitState>? OnStateChg;
    }
    static readonly SlotSub _enemySub = new();
    static readonly SlotSub _interactSub = new();

    // 玩家 pawn 级订阅（交互物"走远/组件销毁"那一条）
    static BUS_GSEventCollection? _playerPawnCol;
    static AActor? _subPawn;
    static Del_EnterInteractActiveArea? _onLeaveActiveArea;
    static BPS_GSEventCollection? _playerCol;
    static Del_Param_APawn? _onPawnChange;

    /// <summary>老巡检那一趟（全量判据）：既是"事件订不上"的兜底路径，也是"订上那一刻立刻按老办法跑一次"。</summary>
    static void PollAllSlots()
    {
        RefreshEnemyLockUsable();    // 招云手势分流用（2026-09-19）：怪物锁是否还活着可用
        RefreshNativeLockPresence(); // 原生锁标志（2026-10-05）：下键短按分流用
        PollSlot(_landmarkLock, kind: "坐标");
        PollSlot(_enemyLock, kind: "怪物");
        PollSlot(_interactLock, kind: "交互物");
    }

    /// <summary>补订事件（幂等；订不上就整支走老路径）。订上那一刻立刻按老办法跑一趟全量巡检
    /// （老巡检能发现的问题这一拍就处理掉，不必等第一发事件）。</summary>
    static void TryInitLockEvents()
    {
        if (_eventDriven) return;
        try
        {
            var pawn = WkUtils.GetControlledPawn();
            if (pawn == null || pawn.IsDestroyed) return;
            var pawnCol = BUS_EventCollectionCS.Get(pawn);
            if (pawnCol == null) return;   // 玩家事件集没就绪：下一拍再试（老路径兜着）

            _onLeaveActiveArea ??= OnPlayerLeaveActiveArea;
            pawnCol.Evt_LeaveActiveArea += _onLeaveActiveArea;   // 只能 +=（官方 Delegate.Combine）
            _playerPawnCol = pawnCol;
            _subPawn = pawn;
            SubscribePawnChange();
            _eventDriven = true;
            A11yLog.Info("[NavMenu] ✅ 已订阅 Evt_LeaveActiveArea（玩家 pawn 事件集：交互物走远/组件销毁当场解锁）");
            PollAllSlots();   // 订上那一刻立刻按老办法跑一次
        }
        catch (Exception ex)
        {
            A11yLog.Warning($"[NavMenu] 锁定事件订阅失败（≈500ms 老巡检照跑）: {ex.Message}");
        }
    }

    /// <summary>订玩家集子上的"换 pawn"通知（声明 BPS_EventCollectionCS.cs:102，发点
    /// BGUFuncLibPlayer.cs:43/72）：换人/变身当拍把玩家级那条订阅搬到新 pawn 的集子上。</summary>
    static void SubscribePawnChange()
    {
        try
        {
            var world = WkUtils.GetWorld();
            if (world == null) return;
            var col = BPS_EventCollectionCS.GetLocal(world);
            if (col == null) return;
            _onPawnChange ??= OnControlledPawnChange;
            col.Evt_BPS_OnControlledPawnChange += _onPawnChange;   // 只能 +=
            _playerCol = col;
        }
        catch (Exception ex)
        {
            A11yLog.Warning($"[NavMenu] 换 pawn 订阅失败（交互物列表事件跟着老 pawn，慢表兜底）: {ex.Message}");
        }
    }

    /// <summary>换人/变身：把玩家 pawn 级订阅重挂到新 pawn（目标级订阅由 SyncTargetSubs 每拍比对自动跟）。</summary>
    static void OnControlledPawnChange(APawn pawn)
    {
        try
        {
            var actor = pawn as AActor;
            if (actor == null || actor.IsDestroyed || ReferenceEquals(actor, _subPawn)) return;
            try
            {
                if (_playerPawnCol != null && _onLeaveActiveArea != null)
                    _playerPawnCol.Evt_LeaveActiveArea -= _onLeaveActiveArea;
            }
            catch { }
            _playerPawnCol = null;
            _subPawn = null;
            var col = BUS_EventCollectionCS.Get(actor);
            if (col == null) return;
            _onLeaveActiveArea ??= OnPlayerLeaveActiveArea;
            col.Evt_LeaveActiveArea += _onLeaveActiveArea;
            _playerPawnCol = col;
            _subPawn = actor;
            A11yLog.Info("[NavMenu] 🔄 操控 pawn 变了：Evt_LeaveActiveArea 已重挂到新 pawn");
        }
        catch (Exception ex)
        {
            A11yLog.Warning($"[NavMenu] 换 pawn 重挂异常: {ex.Message}");
        }
    }

    /// <summary>按当前锁槽同步"目标级"订阅（每拍纯引用比对，零 UE 调用；只在真换目标时才碰 UE 接口）。</summary>
    static void SyncTargetSubs()
    {
        SyncEnemySub(_enemyLock);
        SyncInteractSub(_interactLock);
    }

    /// <summary>玩家 pawn 级订阅的安全网：只在 1 秒慢表那一拍问 UE（换 pawn 的即时路径是那条事件）。
    /// 换 pawn <b>或集子实例被换掉</b>（回主菜单再进游戏那种）都要重挂，所以这里连集子一起比对。</summary>
    static void SlowRebindPlayerPawn()
    {
        try
        {
            var pawn = WkUtils.GetControlledPawn();
            if (pawn == null || pawn.IsDestroyed) return;
            var col = BUS_EventCollectionCS.Get(pawn);
            if (col == null) return;
            if (ReferenceEquals(pawn, _subPawn) && ReferenceEquals(col, _playerPawnCol)) return;   // 同 pawn 同集子：不动
            try
            {
                if (_playerPawnCol != null && _onLeaveActiveArea != null)
                    _playerPawnCol.Evt_LeaveActiveArea -= _onLeaveActiveArea;
            }
            catch { }
            _onLeaveActiveArea ??= OnPlayerLeaveActiveArea;
            col.Evt_LeaveActiveArea += _onLeaveActiveArea;
            _playerPawnCol = col;
            _subPawn = pawn;
        }
        catch { }
    }

    /// <summary>怪物槽：订目标自己事件集上的 Evt_UnitDead（声明 BUS_EventCollectionCS.cs:281，
    /// 发点在**被打者自己**的集合上，见 BUS_BeAttackedComp.cs:209/223；订阅范式 BUS_DeadComp.cs:99）。</summary>
    static void SyncEnemySub(NavPoint? t)
    {
        var actor = t?.Actor;
        var s = _enemySub;
        if (ReferenceEquals(s.Actor, actor)) return;   // 没换（含两边都为空）
        UnhookSlotSub(s);
        if (actor == null || actor.IsDestroyed) return;
        try
        {
            var col = BUS_EventCollectionCS.Get(actor);
            if (col == null) return;
            s.OnDead = (attacker, reason, dmgId, stiff, am, req, isDot, abnormal) => OnLockedUnitDead(reason.ToString());
            col.Evt_UnitDead += s.OnDead;   // 只能 +=（官方 Delegate.Combine）
            s.Col = col;
            s.Actor = actor;
            A11yLog.Info($"[NavMenu] ✅ 已订阅 Evt_UnitDead（怪物槽目标 {t!.Name}：死了当场解锁）");
        }
        catch (Exception ex)
        {
            A11yLog.Warning($"[NavMenu] 怪物槽订阅失败（1 秒慢表照跑）: {ex.Message}");
        }
    }

    /// <summary>交互物槽：订目标自己事件集上的 Evt_TriggerFinishInteract（声明 BUS_EventCollectionCS.cs:840，
    /// 发点 InteractStepAction.cs:208，载荷=玩家）+ 目标 BUC_InteractData 的持久状态变化
    /// （声明 BUC_InteractData.cs:233，setter 发起点 :60-65 → :318-322；官方订阅 BIS_PersistentECSDataSystem.cs:83-87）。
    /// 组件读不到时只订前者（老口径：挂上时就没组件的目标不拿"组件没了"当判据）。</summary>
    static void SyncInteractSub(NavPoint? t)
    {
        var actor = t?.Actor;
        var s = _interactSub;
        if (ReferenceEquals(s.Actor, actor)) return;
        UnhookSlotSub(s);
        if (actor == null || actor.IsDestroyed) return;
        try
        {
            var col = BUS_EventCollectionCS.Get(actor);
            if (col != null)
            {
                s.OnFinishInteract = OnLockedInteractFinished;
                col.Evt_TriggerFinishInteract += s.OnFinishInteract;   // 只能 +=
                s.Col = col;
            }
            var data = BGU_DataUtil.GetReadOnlyData<BUC_InteractData>(actor);
            if (data != null)
            {
                s.OnStateChg = OnLockedInteractStateChanged;
                data.OnInteractUnitStatePersistentChg += s.OnStateChg;   // 这是 C# event：+= / -= 都行
                s.Data = data;
            }
            s.Actor = actor;
            if (col != null || data != null)
                A11yLog.Info($"[NavMenu] ✅ 已订阅交互物事件（{t!.Name}：Evt_TriggerFinishInteract"
                             + (data != null ? " + 持久状态变化" : "（无 BUC_InteractData 组件）") + "）");
        }
        catch (Exception ex)
        {
            A11yLog.Warning($"[NavMenu] 交互物槽订阅失败（1 秒慢表照跑）: {ex.Message}");
        }
    }

    /// <summary>退一个槽的订阅（换订/解锁/停机都走它）。</summary>
    static void UnhookSlotSub(SlotSub s)
    {
        try
        {
            if (s.Col != null)
            {
                if (s.OnDead != null) s.Col.Evt_UnitDead -= s.OnDead;
                if (s.OnFinishInteract != null) s.Col.Evt_TriggerFinishInteract -= s.OnFinishInteract;
            }
            if (s.Data != null && s.OnStateChg != null)
                s.Data.OnInteractUnitStatePersistentChg -= s.OnStateChg;
        }
        catch { }
        s.Col = null;
        s.Data = null;
        s.OnDead = null;
        s.OnFinishInteract = null;
        s.OnStateChg = null;
        s.Actor = null;
    }

    /// <summary>1 秒慢表：只剩换不掉的判据（其余全归事件主干）。</summary>
    static void SlowCheck()
    {
        RefreshEnemyLockUsable();     // 招云手势分流：换不掉（锁槽状态 + 血条标志）
        RefreshNativeLockPresence();  // 下键短按分流：换不掉（游戏原生锁）
        SlowRebindPlayerPawn();       // 玩家级订阅的安全网（换 pawn 的即时路径是那条事件）

        // 目标销毁 → 怪先试"重捕同名怪"（锁定自愈：凤翅将军换壳，2026-09-19），其余就地解锁。
        // 这一条留在慢表是因为引擎侧 AActor.OnDestroyed 挂不上托管处理器（三条实核见本区段顶部注释），
        // 1 秒内兜住。
        SlowCheckDestroyed(_landmarkLock, isEnemySlot: false);
        SlowCheckDestroyed(_enemyLock, isEnemySlot: true);
        SlowCheckDestroyed(_interactLock, isEnemySlot: false);

        // 采集物/宝箱：被采集/打开后 actor 移到远处（偏离锁定点 >50 米），其余信号不变——老口径照搬
        SlowCheckInteractMoved(_interactLock);
    }

    // Streaming recovery is owned by the active route. A missing actor cannot
    // cancel it through a second, slower slot check in the same scene.
    static bool RouteOwnsRecovery(NavPoint point) =>
        ReferenceEquals(RouteFollower.CurrentOwner, point) && point.ScanOrigin is { ActorGuid.Length: > 0 } token &&
        global::WkAccess.Integration.Journey.TrackingGuid(token.ActorGuid);

    internal static bool RestoreRouteOwner(AActor actor, string guid)
    {
        var owner = RouteFollower.CurrentOwner;
        if (owner == null) return true;
        if (owner.ScanOrigin is not { } old || old.ActorGuid != guid ||
            !ReferenceEquals(old.Pawn, WkUtils.GetControlledPawn()) || !ReferenceEquals(old.World, actor.World) ||
            old.LevelId != GameState.CurrentLevelId || old.MapName != GameState.CurrentMapName) return false;
        var next = ScanLockIdentity.Capture(old.Origin, owner.Name, actor);
        if (next.ActorGuid != guid || old.HasInteractiveUnitId &&
            (!next.HasInteractiveUnitId || old.InteractiveUnitId != next.InteractiveUnitId) ||
            old.Origin == ScanLockOrigin.Enemy && (old.EnemyResource <= 0 || old.EnemyResource != next.EnemyResource))
            return false;
        var position = actor.GetActorLocation();
        if (position.ContainsNaN()) return false;
        owner.Actor = actor;
        owner.ScanOrigin = next;
        owner.X = position.X; owner.Y = position.Y; owner.Z = position.Z;
        if (ReferenceEquals(owner, _enemyLock)) EnemyLockChanged?.Invoke(actor);
        return true;
    }

    static void SlowCheckDestroyed(NavPoint? t, bool isEnemySlot)
    {
        var actor = t?.Actor;
        if (t == null || actor == null) return;   // 静态坐标目标：无自动解锁（老口径）
        try
        {
            if (!actor.IsDestroyed) return;
            if (RouteOwnsRecovery(t) || isEnemySlot && TryReacquireEnemy(t)) return;
            AutoUnlock(t, $"{t.Name}已消失");
        }
        catch { }
    }

    /// <summary>交互物"被挪走 50 米"（宝箱/采集物被开走后 actor 被藏到远处）。
    /// 组件没了 / 计数变了 / 持久状态变了那三条已经改事件，这里不再重复判。</summary>
    static void SlowCheckInteractMoved(NavPoint? t)
    {
        var actor = t?.Actor;
        if (t == null || actor == null) return;
        try
        {
            if (actor.IsDestroyed) return;   // 销毁那条在上面管
            var idata = BGU_DataUtil.GetReadOnlyData<BUC_InteractData>(actor);
            if (idata == null) return;       // 组件没了：Evt_TriggerFinishInteract 已覆盖
            var type = idata.InteractiveUnitCommDesc?.InteractType;
            if (type == EInteractType.Collection || type == EInteractType.StandardObj || type == EInteractType.StrangeBox)
            {
                var p = actor.GetActorLocation();
                double dx = p.X - t.X, dy = p.Y - t.Y;
                if (System.Math.Sqrt(dx * dx + dy * dy) / 100.0 > 50.0)
                {
                    A11yLog.Info($"[NavMenu] 交互物自动解锁: {t.Name}（已被挪走 >50 米）");
                    AutoUnlock(t, "已解锁");
                }
            }
        }
        catch { }
    }

    /// <summary>怪死了（目标自己集子上的 Evt_UnitDead）。
    /// <para>口径：<b>不算 "OnlyDestroyUnit"</b>——那一条是"销毁但没死"（换图清场 / 凤翅将军换壳，
    /// 发点见 BGW_CricketBattleMgr.cs:450、BIS_ResetActorManager.cs:394），
    /// 前者交给慢表的"销毁→解锁"，后者交给慢表的"重捕同名怪"（锁定自愈，2026-09-19），这里不抢。
    /// 为什么用字符串比而不是 <c>EDeadReason.OnlyDestroyUnit</c>：该枚举的声明不在现有反编译产物里
    /// （BtlSvr.Main 只导出到一个文件），名字空间核实不到；成员名有发点实锤，故按名字比对
    /// （lambda 的形参类型由 Del_UnitDead 推出，不写枚举类型名）。</para></summary>
    static void OnLockedUnitDead(string reason)
    {
        NoteFirstLockEvent("Evt_UnitDead");
        // 用 Contains 而不是整串相等：这个枚举的 C# 侧 ToString 格式没法离线核实（声明不在反编译产物里），
        // 万一它带类型前缀（"EDeadReason.OnlyDestroyUnit" 之类），整串比对会失手 → 蟋蟀换壳那一拍
        // 会把锁放掉（锁定自愈白做）。Contains 不会误伤别的死因（没有第二个死因含这个名字）。
        if (reason.Contains("OnlyDestroyUnit")) return;
        var t = _enemyLock;
        if (t?.Actor == null) return;
        if (!ReferenceEquals(t.Actor, _enemySub.Actor)) return;   // 迟到的老订阅回调不许误杀新锁
        A11yLog.Info($"[NavMenu] 怪物锁自动解锁: {t.Name} 已死亡（{reason}）");
        EnemyLockUsable = false;   // 招云手势分流标志当场落地，不必等慢表
        AutoUnlock(t, "目标已击败，导航结束");
    }

    /// <summary>交互完成（目标自己集子上的 Evt_TriggerFinishInteract，载荷=玩家）。</summary>
    static void OnLockedInteractFinished(AActor player)
    {
        NoteFirstLockEvent("Evt_TriggerFinishInteract");
        var t = _interactLock;
        if (t?.Actor == null) return;
        if (!ReferenceEquals(t.Actor, _interactSub.Actor)) return;
        var idata = _interactSub.Data;
        A11yLog.Info($"[NavMenu] 交互物自动解锁: {t.Name}（交互完成事件，类型={idata?.InteractiveUnitCommDesc?.InteractType}）");
        AutoUnlock(t, "已解锁");
    }

    /// <summary>交互物持久状态变了（开门/机关触发/收集完成）。老口径：与锁定那一刻的快照不同即解锁。</summary>
    static void OnLockedInteractStateChanged(EBGUInteractUnitState oldValue, EBGUInteractUnitState newValue)
    {
        NoteFirstLockEvent("BUC_InteractData.OnInteractUnitStatePersistentChg");
        var t = _interactLock;
        if (t?.Actor == null) return;
        if (!ReferenceEquals(t.Actor, _interactSub.Actor)) return;
        A11yLog.Info($"[NavMenu] 交互物自动解锁: {t.Name}（持久状态 {oldValue}→{newValue}）");
        AutoUnlock(t, "已解锁");
    }

    /// <summary>离开交互区和卸载组件都会触发。可恢复的导航由同一目标的身份核实接管。</summary>
    static void OnPlayerLeaveActiveArea(AActor unit, EInteractType type)
    {
        NoteFirstLockEvent("Evt_LeaveActiveArea");
        var t = _interactLock;
        if (t?.Actor == null || unit == null) return;
        if (!ReferenceEquals(t.Actor, unit)) return;
        if (RouteOwnsRecovery(t)) return;
        A11yLog.Info($"[NavMenu] 交互物自动解锁: {t.Name}（离开可交互区/交互组件销毁，类型={type}）");
        AutoUnlock(t, "已解锁");
    }

    /// <summary>第一次真收到事件留一行 Info（订阅成功 ≠ 事件真在来；只一行）。</summary>
    static void NoteFirstLockEvent(string name)
    {
        if (_firstEventLogged) return;
        _firstEventLogged = true;
        A11yLog.Info($"[NavMenu] 📣 首次收到 {name}：锁定目标改事件驱动，1 秒慢表只剩换不掉的判据");
    }

    /// <summary>热重载/卸载退订（2026-10-12 §2.2）。
    /// 由 <c>ModMain.DeInit()</c> 调用。</summary>
    public static void Stop()
    {
        if (CurrentMode != Mode.Idle) Exit("");
        EnvironmentScanSpeaker.SpeechGen++;   // 作废 300ms 延迟播报
        UnhookSlotSub(_enemySub);
        UnhookSlotSub(_interactSub);
        try
        {
            if (_playerPawnCol != null && _onLeaveActiveArea != null)
                _playerPawnCol.Evt_LeaveActiveArea -= _onLeaveActiveArea;
            if (_playerCol != null && _onPawnChange != null)
                _playerCol.Evt_BPS_OnControlledPawnChange -= _onPawnChange;
        }
        catch { }
        _playerPawnCol = null;
        _playerCol = null;
        _onLeaveActiveArea = null;
        _onPawnChange = null;
        _subPawn = null;
        _eventDriven = false;
        _firstEventLogged = false;
        _lastSlowMs = 0;
    }

    // ── 锁定怪实时位置雷达：2026-09-22 加，2026-10-08 撤 ────────────────────
    // 撤掉的是"战斗中每 3 秒自动念一次锁定目标"这一路（TickEnemyTracker + AnnounceEnemyLive
    // + 两个字段和一个间隔常量 + 本地估时函数 EstimateSpeechMs），以及 LockEnemy 里给它起拍的那一行。
    // 为什么撤（用户 2026-10-08 需求）：它绑在 <c>_enemyLock</c> 锁槽上，而锁槽就是"锁定即导航"
    // 那一套的门票——只想听方位/距离也得先锁一只怪，一锁上 RouteFollower 立刻开始带路导航，
    // 不值当；怪被销毁重建时锁还会断，雷达跟着哑。
    // **按键那一路一行没动**：\（<see cref="OnUpShortPress"/>）、Y（<see cref="SpeakLockVitals"/>，
    // 2026-10-15 由 G 挪到 Y——G 撞游戏的召唤筋斗云/上下坐骑）、
    // 手柄短按上键/下键（<see cref="SpeakCurrentLockLive"/> / <see cref="SpeakEnemyLocked"/>）
    // 照旧按需念方位/距离/血量；<see cref="SpeakTarget"/> 与 <see cref="PollLockedTarget"/> 的
    // 巡检/自动解锁也原样保留。
    // 那个需求改由「战斗追踪」承担（设置菜单 → 战斗辅助 → 战斗追踪，2026-10-08 当天做好，
    // 见 BM\Battle\CombatTracker.cs）：只读扫战场、不装锁槽、不起导航。

    static void PollSlot(NavPoint? t, string kind)
    {
        if (t == null || t.Actor == null) return;   // 静态坐标目标：无自动解锁
        try
        {
            var actor = t.Actor;
            if (actor.IsDestroyed)
            {
                // 锁定自愈（2026-09-19）：目标销毁 ≠ 它走了。凤翅将军（巨型蟋蟀）飞到第三个点会
                // 销毁重建，一重建锁定就断——而它一圈要 45 秒，锁不住就没法"长按锁定跟一圈"。
                // 先试着重捕同名活体，捕到就悄悄换壳继续锁，不播报不打断。
                if (RouteOwnsRecovery(t) || kind == "怪物" && TryReacquireEnemy(t)) return;
                AutoUnlock(t, $"{t.Name}已消失");
                return;
            }
            // 2026-08-10：不再用血条"死"做自动解锁——该信号不可靠（玩家死亡重置/战前状态都会标"死"，
            // 实测广智战前即标死，会导致锁定被 500ms 自动解除）。玩家自己掌握进度。
            // 仅交互物槽保留"被交互/被捡走"判定（右键锁定，拾取类物品用）。
            if (kind == "交互物")
            {
                // "被交互/被捡走"判定只对右键交互物槽生效（2026-08-09 修复：
                // 土地庙/Boss 槽误套用会因无交互数据组件被 0.5 秒自动解锁）
                var idata = BGU_DataUtil.GetReadOnlyData<BUC_InteractData>(actor);
                bool interacted = false;
                if (idata == null)
                {
                    // 交互物：被交互后数据组件消失（拾取类可能直接销毁，已在上方 IsDestroyed 覆盖）
                    interacted = true;
                }
                else if (t.InteractCounterAtLock >= 0 && idata.InteractCounter != t.InteractCounterAtLock)
                {
                    // 宝箱/常驻类：打开后组件还在，靠交互计数变化识别
                    interacted = true;
                }
                else if (t.InteractStateAtLock.HasValue
                         && idata.InteractUnitStatePersistent != t.InteractStateAtLock.Value)
                {
                    // 门/机关/佛目珠等：计数不变、本体不动，但持久状态变了（开门/机关触发/收集）。
                    // 对全部交互物生效，不加类型限制（2026-08-31 门解锁修复，实测确认状态变化链路）
                    interacted = true;
                }
                else
                {
                    // 采集物/宝箱：被采集/打开后 Actor 被隐藏到远处（位置偏离锁定点），其余信号不变
                    var type = idata.InteractiveUnitCommDesc?.InteractType;
                    if (type is EInteractType.Collection or EInteractType.StandardObj or EInteractType.StrangeBox)
                    {
                        var p = actor.GetActorLocation();
                        double dx = p.X - t.X, dy = p.Y - t.Y;
                        if (System.Math.Sqrt(dx * dx + dy * dy) / 100.0 > 50.0) interacted = true;
                    }
                }
                if (interacted)
                {
                    A11yLog.Info($"[NavMenu] 交互物自动解锁: {t.Name} (类型={(idata?.InteractiveUnitCommDesc?.InteractType).ToString()})");
                    AutoUnlock(t, "已解锁");
                }
            }
        }
        catch { }
    }

    /// <summary>自动解锁：清锁定槽 + 仅当导航由该锁发起才停止（2026-08-09 修复：解锁后导航空跑；
    /// 2026-08-10 改 owner 引用判定：不误停别人发起的导航）。</summary>
    static void AutoUnlock(NavPoint? t, string msg)
    {
        RouteFollower.StopIfOwner(t);
        UnlockSlot(t);
        Speak(msg, interrupt: false);   // 排队，不打断"获得物品"播报
    }

    // ── 锁定自愈（2026-09-19）───────────────────────────────────────────────

    /// <summary>重捕节流（毫秒）：两次尝试之间至少隔这么久，别让 500ms 的巡检每次都全量枚举。
    /// 最坏情况（目标一直捕不到）也只多花 2 秒才自动解锁，人感觉不出来。</summary>
    const int ReacquireIntervalMs = 2000;

    /// <summary>重捕总次数上限：兜底，防止"目标反复销毁重建"时无限重捕。
    /// 蟋蟀一圈最多销毁一次，给 20 次足够跑完十几圈。</summary>
    const int ReacquireMax = 20;

    /// <summary>目标销毁后，重新找一只同名的活体把锁接过去（静默：不播报、不打断导航）。
    /// 判据：世界全量枚举里，单位名归一化后完全相等（蟋蟀击杀点 → 蟋蟀击杀点）。
    /// 找不到 / 节流中 / 超上限 → false，交回给 AutoUnlock 走正常解锁。</summary>
    static bool TryReacquireEnemy(NavPoint t)
    {
        try
        {
            if (t.ReacquireCount >= ReacquireMax) return false;

            long now = Environment.TickCount;
            if (t.LastReacquireMs != 0 && now - t.LastReacquireMs < ReacquireIntervalMs) return true;   // 节流中：先不解锁，等下一轮
            t.LastReacquireMs = (int)now;

            // 只恢复同一游戏实体。名称相同不能证明是之前锁定的那一个。
            if (t.ScanOrigin is not { Origin: ScanLockOrigin.Enemy, ActorGuid.Length: > 0,
                EnemyResource: > 0, Pawn: APawn pawn } token || pawn.IsDestroyed ||
                !ReferenceEquals(pawn, WkUtils.GetControlledPawn()) || !ReferenceEquals(token.World, pawn.World) ||
                !ReferenceEquals(token.World, WkUtils.GetWorld()) || token.LevelId != GameState.CurrentLevelId ||
                token.MapName != GameState.CurrentMapName ||
                BGU_DataUtil.GetActorByGuid(pawn, token.ActorGuid) is not BGUCharacterCS found || found.IsDestroyed ||
                found.Hidden || !ReferenceEquals(token.World, found.World) ||
                BGU_DataUtil.GetActorGuid(found) != token.ActorGuid || found.GetResID() != token.EnemyResource ||
                !WorldEntityScanner.IsHostileAlive(pawn, found)) return false;

            var p = found.GetActorLocation();
            if (p.ContainsNaN()) return false;
            t.ScanOrigin = ScanLockIdentity.Capture(ScanLockOrigin.Enemy, t.Name, found);
            t.Actor = found;
            if (ReferenceEquals(t, _enemyLock)) EnemyLockChanged?.Invoke(found);
            t.X = p.X; t.Y = p.Y; t.Z = p.Z;
            t.ReacquireCount++;
            t.LostCount++;

            // 静默换壳：不播报、不启动导航——玩家只是要"锁还在"，不需要每次都被打断
            A11yLog.Info($"[NavMenu] 🔄 锁定自愈: {t.Name} 换壳成功（第 {t.ReacquireCount} 次），新位置=({p.X / 100:F0},{p.Y / 100:F0},{p.Z / 100:F0})");
            return true;
        }
        catch (Exception ex)
        {
            A11yLog.Warning($"[NavMenu] 锁定自愈异常: {ex.Message}");
            return false;
        }
    }

    /// <summary>按引用解锁对应锁定槽（三个槽互不干扰）。</summary>
    static void UnlockSlot(NavPoint? t)
    {
        if (t == null) return;
        if (_landmarkLock == t) _landmarkLock = null;
        if (_enemyLock == t) SetEnemyLock(null);
        if (_interactLock == t) _interactLock = null;
        if (ReferenceEquals(_lastLockSlot, t)) _lastLockSlot = null;
    }

    /// <summary>键盘 Alt+Enter：把三个锁定槽 + 游戏的原生锁定一次性全解开
    /// （2026-10-03 用户键位表；2026-10-05 追加后半——用户实测"用游戏原生锁定锁上的怪，
    /// 按 Alt+回车 却报没有锁定目标"，要求"Alt+回车能解除所有的锁定目标，包括游戏的原生锁定"）。
    /// <para>与单键解锁同一套规矩：先 <see cref="RouteFollower.StopIfOwner"/>——只停"这个锁自己发起的导航"，
    /// 不误伤别人（这条规则是 2026-08-17 定的，Alt+Enter 不该破例）。最后兜一道
    /// "导航还在跑但已经没有任何锁持有它" → 也停掉，免得留下一个谁都关不掉的导航。</para>
    /// <para>游戏那把原生锁交给 <see cref="GameTargetLock.ReleaseNativeManualLock"/>（为什么不是顺手再调
    /// 一次玩家那个锁定开关，见那边的注释）：解掉了就算一个名额，和三个锁槽一起数进"共N个"。</para>
    /// <para>播报：mod 三个槽一个都没锁、游戏那边也没锁着 → 直说"没有锁定的目标"——按了键必须有回音；
    /// 游戏那把锁解不掉的两种情况（自动锁/技能锁、信号没生效）单独补一句实情
    /// ——不补的话"已全部解锁"就是句假话，跟这次要修的病一个性质。</para>
    /// <para>传送确认框开着时顺手把框关掉（锁都没了，确认下去会往一个已经解锁的目标跳）。</para></summary>
    public static void UnlockAll()
    {
        if (TutorialBlocked()) return;
        try
        {
            // 2026-10-28：锁全解了，就把"强行锁定之后替玩家转镜头 / 还没做的两次原生重试"一起收掉
            // ——不收的话镜头还往那只怪转，转完还会把原生锁重新挂回去（刚说完"已全部解锁"又自己锁上）。
            CameraTurnKeys.CancelSeek("Alt+回车 解锁全部");
            int n = 0;
            var slots = new[] { _enemyLock, _landmarkLock, _interactLock };
            foreach (var t in slots)
            {
                if (t == null) continue;
                RouteFollower.StopIfOwner(t);
                n++;
            }
            SetEnemyLock(null);
            _landmarkLock = null;
            _interactLock = null;
            _lastLockSlot = null;
            if (RouteFollower.IsFollowing)
            {
                RouteFollower.Stop();
                A11yLog.Info("[NavMenu] Alt+Enter 解锁全部：导航还在跑但已无锁持有，一并停掉");
            }
            if (CurrentMode == Mode.TeleportConfirm) ExitTeleportConfirm();

            // 直接使用游戏锁定键时可能只有原生锁。
            // 以前这里只数三个槽、数出 0 就报"没有锁定的目标"——锁明明还在，用户听到的是句假话。
            var native = GameTargetLock.ReleaseNativeManualLock("Alt+Enter 解锁全部");
            if (native == GameTargetLock.NativeUnlock.Released)
                NativeManualLockPresent = false;   // 手柄下键短按的分流标志，不用等下一拍巡检

            int total = n + (native == GameTargetLock.NativeUnlock.Released ? 1 : 0);
            string? extra =
                native == GameTargetLock.NativeUnlock.NotManual ? "游戏自己锁的，解不掉"
                : native == GameTargetLock.NativeUnlock.Failed ? "游戏那把锁没解开"
                : null;
            A11yLog.Info($"[NavMenu] Alt+Enter 解锁全部：mod 锁槽 {n} 个，游戏原生锁={native}，合计 {total} 个");
            if (total > 0)
                Speak(extra == null ? $"已全部解锁，共{total}个" : $"已全部解锁，共{total}个，{extra}", true);
            else
                Speak(extra ?? "没有锁定的目标", true);
        }
        catch (Exception ex) { A11yLog.Warning($"[NavMenu] Alt+Enter 解锁全部异常: {ex.Message}"); }
    }

    /// <summary>抢导航前撕旧票（2026-08-10）：当前导航归别人的锁 → 旧锁当场自动解除。
    /// 规则：导航归谁，锁就跟谁——锁与导航严格一一对应，导航被新锁抢走时旧锁不再挂空。
    /// 三个锁定槽（建筑/交互/剧情/怪物）均可发起导航，均会被撕票/被撕（2026-08-17 怪物槽加入）。</summary>
    static void StealNavigation(NavPoint? newOwner)
    {
        var old = RouteFollower.CurrentOwner as NavPoint;
        if (old != null && !ReferenceEquals(old, newOwner)) UnlockSlot(old);
    }

    /// <summary>短按左光标：菜单中→重播当前项；其余情况→建筑扫描（土地庙/打坐点，锁定与否都可用，
    /// 2026-08-10 定稿：锁定后原"方向引导/目标播报"分支移除，扫建筑功能不随锁定状态丢失）。
    /// 导航中的方向引导走短按上键；目标方位距离由导航自动播报。</summary>
    public static void OnShortPress()
    {
        if (CurrentMode == Mode.Selecting)
        {
            SpeakCurrent();
            return;
        }
        EnvironmentScanSpeaker.OnBuildingScanKey();
    }

    /// <summary>锁定中短按下键（2026-08-17 怪物锁改导航后，与交互锁同款）：
    /// 导航由怪物锁发起 → 方向引导；否则（锁在但导航被切走/无导航）→ 播报锁定目标方位血量。
    /// <para>2026-10-05：槽空但游戏原生锁着时也走播报（<see cref="NativeLockPoint"/>）——
    /// 以前那种情况直接掉到"扫怪"，用户按一下想听这只怪在哪、结果又扫了一遍。</para></summary>
    public static void SpeakEnemyLocked()
    {
        // 2026-11-07 修（用户实机：短下念的是行什，长下却报「炎赫赫已经没了」）：
        // 短下报的是「现在锁着谁」（锁槽优先，槽空认游戏原生锁），长下锁的是「刚扫到谁」——
        // 两个变量以前不通气，而这一支**并不重扫**，于是长按会拿更早那条老记录去锁。
        // 现在：报的是哪只，就把它记进「刚扫到的怪」，长按跟耳朵走。只记活着的（静态点不记）。
        var t = _enemyLock ?? NativeLockPoint("手柄短按下键");
        if (t?.Actor != null && !t.Actor.IsDestroyed)
            EnvironmentScanner.NoteEnemySpoken(t.Actor, t.Name);
        if (_enemyLock != null && RouteFollower.CurrentOwner == _enemyLock)
        {
            RouteFollower.SpeakHeadingGuide();
            return;
        }
        SpeakTarget(t);
    }

    /// <summary>锁定中短按右键（2026-08-30 方案二）：导航中→方向引导；到达/无导航→播报锁定交互物实时方位距离。
    /// </summary>
    public static void SpeakInteractLocked()
    {
        if (_interactLock != null && RouteFollower.CurrentOwner == _interactLock)
            RouteFollower.SpeakHeadingGuide();
        else
            SpeakTarget(_interactLock);
    }
    // （2026-08-23）SpeakInteractLocked 曾移除：锁定中短按右键恢复"交互物扫描"，导航方向引导统一走短按上键。
    // 2026-08-30 方案二重新启用：导航到达后交互锁保留，短按右键 = 复读锁定宝箱实时方位/距离，
    // 不再走扫描循环（XInputPoller 锁定时分流到本方法）。

    /// <summary>键盘 Y：只念锁定目标的血量（2026-10-03 用户键位表；**2026-10-15 由 `G` 挪到 `Y`**
    /// ——玩家反馈 `G` 撞游戏的"召唤筋斗云/上下坐骑"，见 `KeyBindings.RegisterAll` 那一段）。
    /// 血量口径与 <see cref="SpeakTarget"/> 那条实时播报路一字不差（血条被游戏点亮时用血条字段，
    /// 第六章花果山那类没点亮的走属性 Hp/HpMax）；锁的是静态目标（土地庙）没有活体就直说
    /// "没有血量"，读不到就直说"读不到"——按了键必须有回音，静默会被当成键坏了。
    /// 一个锁都没有时那句由 <see cref="Speak"/> 出声。
    /// <para>2026-10-05 修：三个锁槽都空时改认**游戏原生锁**（<see cref="NativeLockPoint"/>）——
    /// 直接使用游戏锁定键也能查询血量。
    /// 口径上"你自己装的槽"优先于"游戏锁的那只"：两个都锁着且不是同一只时，报你要求装的那只。</para>
    /// <para>为什么和"\"（短按上键那套）分开：上键那套是方位+距离为主（导航中还是路线引导），
    /// Y 只管血条这一个数，打 Boss 时要的是"还剩多少"，不该夹带方位词。</para></summary>
    public static void SpeakLockVitals()
    {
        try
        {
            var target = _enemyLock ?? NativeLockPoint("Y 键敌人信息");
            if (target?.Actor is BGUCharacterCS enemy)
                global::WkAccess.A11yMod.CombatFeedbackSession.SpeakEnemy(enemy, target.Name);
        }
        catch (Exception ex) { A11yLog.Warning($"[NavMenu] Y 键血量播报异常: {ex.Message}"); }
    }

    /// <summary>导航期间只报声呐当前使用的已核实引导点。导航外优先查询路标，再查锁定目标。</summary>
    public static void OnUpShortPress()
    {
        if (RouteFollower.IsFollowing)
        {
            RouteFollower.SpeakHeadingGuide();
            return;
        }
        if (TrySpeakSonarMarker()) return;
        SpeakCurrentLockLive();
    }

    /// <summary>查询路线节点、转弯和剩余路程。导航外只查询锁定目标。</summary>
    public static void OnNextNodeKey()
    {
        if (RouteFollower.IsFollowing)
        {
            RouteFollower.SpeakProgress();
            return;
        }
        SpeakCurrentLockLive();
    }

    /// <summary>这一下该不该报"路标声呐钉着的那个"（2026-10-09 用户口径，计划 §3.5）。是 → 已经报完（返回 true）。
    ///
    /// <para><b>两根同级钩子谁后挂谁说话</b>：比较声呐最后挂上／改钉的时刻
    /// （<c>WaypointSonar.MarkerAttachedAtMs</c>）与锁定最后挂上的时刻（<see cref="LastLockAttachedMs"/>），
    /// 取新的那根。先锁 B 导航着、后来给 A 挂声呐 → 报 A（路线朝向这一下让位）；先挂声呐再锁 B → 报 B（老口径）。
    /// 声呐目标没了（自动解除）→ <c>CurrentMarkerPoint()</c> 返回 null，自然回落到锁定那根。</para>
    ///
    /// <para><b>声呐那一支是只读快照</b>：不装锁槽、不起导航、不参与"再按一次=解锁"、
    /// 不动游戏锁定状态——与"游戏原生锁"那条（<see cref="NativeLockPoint"/>）同款，
    /// 于是念的口径（<see cref="SpeakTarget"/>）与锁定目标<b>一字不差</b>。</para>
    ///
    /// <para><b>两条各跑各的</b>：这里只是"按键报谁"的分支——锁定那条的路线导航照旧跑、
    /// 声呐照旧响，互不停、互不改任何状态（不是"挂声呐就把导航顶掉"）。</para></summary>
    static bool TrySpeakSonarMarker()
    {
        var p = WaypointSonar.CurrentMarkerPoint();
        if (p == null) return false;                                              // 没钉着：老口径
        if (WaypointSonar.MarkerAttachedAtMs <= LastLockAttachedMs) return false; // 锁定是后挂的：老口径报锁定
        SpeakTarget(p);
        return true;
    }

    /// <summary>播报当前锁定目标"此刻"的方位/距离（复用各锁定槽短按时的同款播报）。
    /// <para>2026-10-05：锁槽全空时认游戏原生锁（<see cref="NativeLockPoint"/>）——
    /// 键盘回车的原生锁以前在这里也会被念成"未在导航中"。</para></summary>
    public static void SpeakCurrentLockLive()
    {
        var t = CurrentLock() ?? NativeLockPoint("\\ 锁定目标朝向");
        if (t == null)
        {
            Speak("未在导航中", true);
            return;
        }
        // 日志留坐标：排查"报的距离不对"时能直接对账（用户听不到坐标，纯给开发看）
        try
        {
            var ppos = WkUtils.GetControlledPawn()?.GetActorLocation();
            if (ppos != null)
            {
                double dx = t.X - ppos.Value.X, dy = t.Y - ppos.Value.Y;
                A11yLog.Info($"[NavMenu] 上键实时播报: {t.Name} @ ({t.X:F0},{t.Y:F0},{t.Z:F0})"
                             + $" 距 {System.Math.Sqrt(dx * dx + dy * dy) / 100.0:F0}m 活体={(t.Actor != null && !t.Actor.IsDestroyed)}");
            }
        }
        catch { }
        SpeakTarget(t);
    }

    /// <summary>当前锁定槽：优先"最近锁定的那个"（还锁着才算），否则按怪物/建筑/交互顺序取第一个。</summary>
    static NavPoint? CurrentLock()
    {
        if (_lastLockSlot != null &&
            (ReferenceEquals(_lastLockSlot, _enemyLock) ||
             ReferenceEquals(_lastLockSlot, _landmarkLock) || ReferenceEquals(_lastLockSlot, _interactLock)))
            return _lastLockSlot;
        return _enemyLock ?? _landmarkLock ?? _interactLock;
    }

    /// <summary>游戏原生锁那只怪，临时包成一个 NavPoint 给"只读播报"用（2026-10-05）。
    /// <para><b>什么时候用</b>：三个锁槽全空、但游戏自己锁着人（例如直接使用游戏锁定键，
    /// 见 <see cref="NativeLockedActor"/> 那段注释）。G（血量）、\（朝向）、手柄短按下键都走它。</para>
    /// <para><b>它不是什么</b>：不装槽、不起导航、不进巡检、不参与"再按一次=解锁"——
    /// 是个一次性的只读快照（名字 + Actor，坐标由 <see cref="SpeakTarget"/> 现取）。所以原生锁
    /// 被游戏自己放掉、怪死了、换锁了，下一次按键现读就是 null 或新目标，**没有状态要维护**。</para>
    /// <para><paramref name="why"/> = 哪个入口来的，只进日志：日志里那句带上"锁定方式"
    /// （Manual/自动锁/技能锁），排查"Y 报的到底是不是我锁的那只"时一眼能看出来。
    /// 游戏没锁人 / 锁的那只已经没了 → null（调用方照旧报"没有锁定目标"）。</para></summary>
    static NavPoint? NativeLockPoint(string why)
    {
        try
        {
            var actor = NativeLockedActor();
            if (actor == null || actor.IsDestroyed) return null;
            string name = NameOfNativeTarget(actor);
            string way = "?";
            try
            {
                var pawn = WkUtils.GetControlledPawn();
                var info = pawn == null ? null : BGUFunctionLibraryCS.BGUGetTargetInfo(pawn);
                if (info != null) way = info.LockTargetWayType.ToString();
            }
            catch { }
            var p = actor.GetActorLocation();
            A11yLog.Info($"[NavMenu] {why}：mod 锁槽空着，改认游戏原生锁（{name}，锁定方式={way}）");
            return new NavPoint { Name = name, Actor = actor, X = p.X, Y = p.Y, Z = p.Z };
        }
        catch (Exception ex)
        {
            A11yLog.Warning($"[NavMenu] {why}：读游戏原生锁异常: {ex.Message}");
            return null;
        }
    }

    /// <summary>原生锁那一只念什么名字：正好是刚扫到的那只 → 直接用扫描时定好的名字（最准、也最省）；
    /// 否则现查（与扫描同一口径：影神图卡表 → 交互真名 → 地图登记点兜底，见
    /// <see cref="EnvironmentScanner.ResolveUnitName"/>）。查不出来照实念"目标"。</summary>
    static string NameOfNativeTarget(AActor actor)
    {
        var scanned = EnvironmentScanner.LastSpokenEnemy;
        if (scanned?.Actor != null && ReferenceEquals(scanned.Actor, actor) && !string.IsNullOrWhiteSpace(scanned.Name))
            return scanned.Name;
        try { return EnvironmentScanner.ResolveUnitName(actor, out _); }
        catch { return "目标"; }
    }

    /// <summary>导航播报：锁定目标的方向/距离/血量（近距 HRTF 叮）。各锁定槽短按各自键调用。</summary>
    static void SpeakTarget(NavPoint? target)
    {
        if (target == null) return;
        var playerPawn = WkUtils.GetControlledPawn();
        var playerPos = playerPawn?.GetActorLocation();
        if (playerPos == null)
        {
            Speak("无法获取玩家位置");
            return;
        }

        // 动态目标（怪物/Boss）：实时取位置，死亡/消失则提示（解锁由 PollLockedTarget 巡检处理）
        double tx = target.X, ty = target.Y, tz = target.Z;
        float hpPct = -1f;
        if (target.Actor != null)
        {
            if (target.Actor.IsDestroyed)
            {
                Speak("目标已消失");
                return;
            }
            var bar = BGU_DataUtil.GetReadOnlyData<BUC_UnitBarInfoData>(target.Actor);
            if (bar != null)
            {
                if (bar.IsDead)
                {
                    Speak("目标已被击败");
                    return;
                }
                hpPct = bar.BloodBarPercent * 100f;
            }
            var p = target.Actor.GetActorLocation();
            tx = p.X; ty = p.Y; tz = p.Z;
        }

        double dx = tx - playerPos.Value.X;
        double dy = ty - playerPos.Value.Y;
        double dist = System.Math.Sqrt(dx * dx + dy * dy) / 100.0;
        double az = CalcAzimuth(playerPos.Value, (float)tx, (float)ty);
        var dir = EnvironmentScanner.AzimuthToWord(az);
        // 第 54 项：仅最终念出的数字可由大型 Boss 身体估距替换；下面的方位、中心高差、近距叮声门槛和
        // PlayNearBeep 传的 dist 仍是原水平中心距离/原坐标，不改锁定、声呐、导航或传送。失败原样回 dist。
        double spokenDist = dist;
        if (target.Actor != null && playerPawn != null)
        {
            try { spokenDist = BossDistance.ForSpeech(playerPawn, target.Actor, dist); }
            catch { spokenDist = dist; }
        }
        var text = EnvironmentScanner.FormatAliveTarget(target.Name, hpPct, dir, spokenDist);

        // 高差提示（2026-09-26）：这里的"距离"是平面的（dx/dy，见上面日志那行），
        // 叠层地图上"右方 2 米"可能实际是正上方 20 米——盘丝洞-底层实测就是这样：
        // 用户按上键听到"底层土地庙，右方，2 米"，走过去人却在土地庙的正上方/正下方。
        double dzM = (tz - playerPos.Value.Z) / 100.0;
        if (System.Math.Abs(dzM) >= 3.0)
            text += $"，目标在你正{(dzM > 0 ? "上方" : "下方")}约{System.Math.Abs(dzM):F0}米";

        // 近距播 HRTF 方位"叮"（靠近目标时听声辩位；远处只播报文字）
        if (SpatialBeep.IsReady && dist < 100)
        {
            PlayNearBeep(new FVector((float)tx, (float)ty, (float)tz), az, dist);
        }

        // 停顿后播报文字（游戏线程）。捕获代际：双击会递增 SpeechGen 作废（防与传送询问打架，2026-08-30）
        int gen = EnvironmentScanSpeaker.SpeechGen;
        System.Threading.Tasks.Task.Run(async () =>
        {
            try
            {
                await System.Threading.Tasks.Task.Delay(300);
                if (gen != EnvironmentScanSpeaker.SpeechGen) return;
                FThreading.RunOnGameThread(() => Speak(text));
            }
            catch { }
        });
    }

    /// <summary>近距离提示音使用当前目标在镜头中的方位，最多跟随 900 毫秒。</summary>
    internal static void PlayNearBeep(FVector targetPos, double az, double dist)
    {
        int gen = EnvironmentScanSpeaker.SpeechGen;   // 捕获代际（2026-08-30：双击取消后旧循环不再盘方向）
        // 第41项：近距提示被单项关闭或音量为0时 PlayRadar 返回 false；不再登记一轮只改写 _provider 的空跟随。
        if (!SpatialBeep.PlayRadar(az, dist)) return;
        // 2026-10-12 性能改造 §4.4：原来是 Task.Run 里一支"900 毫秒 / 每 50ms"的循环，
        // 每一拍还要投一趟游戏线程——现在登记到游戏每帧泵上按 50ms 节流（本来就在游戏线程上），
        // 窗口 900 毫秒到点自动摘表。代际判据原样保留（旧叮不许劫持新方位）。
        GameFrameTick.RegisterWindow("[近距叮声] 方位跟随（50ms，窗口 900ms）", 50, 900, () =>
        {
            if (gen != EnvironmentScanSpeaker.SpeechGen) return;
            double a = EnvironmentScanner.RecalcAzimuth(targetPos);
            SpatialBeep.UpdateAzimuth(a, dist);
        });
    }

    static double CalcAzimuth(FVector playerPos, float tx, float ty)
    {
        double dx = tx - playerPos.X;
        double dy = ty - playerPos.Y;
        double az = System.Math.Atan2(dy, dx) * 180.0 / System.Math.PI;
        double yaw = PathGuidance.GetPlayerYaw();   // 统一方向基准（2026-08-21 合并三处重复实现）
        double rel = az - yaw;
        rel = ((rel % 360) + 360) % 360;
        return rel;
    }

    static void Speak(string text, bool interrupt = true)
    {
        try
        {
            A11yTolk.Speak(text, interrupt: interrupt);
        }
        catch (System.Exception ex)
        {
            A11yLog.Error($"[NavMenu] 播报异常: {ex.Message}");
        }
    }
}
