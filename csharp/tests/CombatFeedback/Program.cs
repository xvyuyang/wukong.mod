using b1;
using WkAccess.A11yMod;
using WkAccess.A11yMod.Features.Item;

int checks = 0;
void Check(bool ok, string message)
{
    if (!ok) throw new InvalidOperationException(message);
    checks++;
}

// A release or a repeat crossing the loading screen must not become a tap.
var loadingKeys = new LoadingKeyFilter<string>();
loadingKeys.Block("Enter");
Check(loadingKeys.Ignore("J", true, true) && loadingKeys.Ignore("J", false, true) &&
      !loadingKeys.Ignore("J", true, false), "加载中按下又松开的键应在下一次新按下恢复");
Check(loadingKeys.Ignore("Enter", true, false) && loadingKeys.Ignore("Enter", false, false) &&
      !loadingKeys.Ignore("Enter", true, false), "加载前已按住的确认键出现补发或永久失效");
Check(loadingKeys.Ignore("DPadUp", true, true) && loadingKeys.Ignore("DPadUp", true, false) &&
      !loadingKeys.Ignore("DPadRight", true, false) && loadingKeys.Ignore("DPadUp", false, false) &&
      !loadingKeys.Ignore("DPadUp", true, false), "手柄跨图连续按住触发操作或误吞其他键");
Check(loadingKeys.Ignore("Y", false, true), "加载中未记录的松开沿触发了操作");

// 通过产品的配置解码、场景控制与按键调度验证槽位。测试替身只记录最终送入游戏的槽号。
ModBindingCore.RegisterHoldActions();
ModBindingCore.Start();
QuickSlotAction.RegisterBindings();
void Use(string key, int? slot, bool shift = true, bool ctrl = false, bool alt = false,
    BindingContext scene = BindingContext.World)
{
    QuickSlotAction.Used.Clear();
    bool handled = ModBindingCore.DispatchKeyboard(key, shift, ctrl, alt, scene);
    Check(handled == slot.HasValue &&
        (slot == null ? QuickSlotAction.Used.Count == 0 : QuickSlotAction.Used.SequenceEqual(new[] { slot.Value })),
        $"按键 {key} Shift={shift} Ctrl={ctrl} Alt={alt} 场景={scene}，预期槽 {slot}");
}

var digits = new[] { "One", "Two", "Three", "Four" };
var positions = new[] { 3, 0, 1, 2 };
void Defaults()
{
    for (int i = 0; i < digits.Length; i++)
    {
        string key = digits[i];
        Use(key, positions[i]);
        Use(key, null, shift: false);
        Use(key, null, ctrl: true);
        Use(key, null, alt: true);
        Use(key, null, scene: BindingContext.Inventory);
        Use(key, null, scene: BindingContext.ModSettings);
        Use(key, null, scene: BindingContext.Review);
        Use("NumPad" + key, null);
    }
}

Defaults();
WkConfig.Data["key.kb.item.wheelUp"] = "PageUp";
WkConfig.Data["key.kb.item.wheelDown"] = "PageDown";
WkConfig.Data["key.kb.speak.status"] = "H";
ModBindingCore.Reload();
QuickSlotAction.RegisterBindings();
Defaults();
Use("PageUp", null, shift: false);
Use("PageDown", null, shift: false);
WkConfig.Data["key.kb.item.left"] = "Eight";
WkConfig.Data["key.kb.item.left.shift"] = false;
WkConfig.Data["key.kb.item.up"] = "";
WkConfig.Data["key.kb.item.right"] = "Corrupt";
ModBindingCore.Reload();
Use("One", null);
Use("Eight", 3, shift: false);
Use("Eight", null);
Use("Two", null);
Use("Three", 1);
Use("Four", 2);
QuickSlotAction._mounted = false;
Use("Four", null);
// 上游键位独立分发。保持同一场景单次按键最多触发一个动作。
WkConfig.Data.Clear();
ModBindingCore.Reload();
var fired = new List<string>();
foreach (string action in new[] { "kb.speak.status", "kb.speak.staminaEnergy",
    "kb.speak.vigorFabao", "kb.ui.playerAttr", "kb.speak.itemDesc", "kb.speak.vitals", "kb.lock.teleport", "kb.world.lock" })
{
    Check(ModBindingCore.ClaimForDispatch(action, BindingDevice.Keyboard), "登记 " + action);
    ModBindingCore.SetHandler(action, pad => { fired.Add(action); return true; });
}
void CheckKey(string key, string? action, bool shift = false, bool alt = false,
    BindingContext scene = BindingContext.World)
{
    fired.Clear();
    bool result = ModBindingCore.DispatchKeyboard(key, shift, false, alt, scene);
    Check(result == (action != null) && (action == null ? fired.Count == 0 : fired.SequenceEqual(new[] { action })),
        $"{key} 场景 {scene} 预期 {action}");
}
const BindingContext details = BindingContext.NativeDetail;
foreach (EnPageID page in Enum.GetValues<EnPageID>())
foreach (bool inGame in new[] { false, true })
foreach (bool focus in new[] { false, true })
{
    bool active = page switch
    {
        EnPageID.Archives or EnPageID.PastMemory or EnPageID.SoundtrackV2 => focus,
        EnPageID.GuideMain or EnPageID.RoleMeditationPointMain or EnPageID.TakePhoto => focus && inGame,
        EnPageID.MusicExport => true,
        EnPageID.Map or EnPageID.ChapterAward or EnPageID.BossRushSettlement
            or EnPageID.BossReChallengeMain or EnPageID.BossIterationsMain => inGame,
        _ => false
    };
    var context = BindingScene.DetailContext(page, inGame, focus);
    Check(context == (active ? details : BindingContext.None), $"详情场景 {page} world={inGame} focus={focus}");
    CheckKey("N", active ? "kb.speak.itemDesc" : null, scene: context);
}
foreach (var pad in new[] { false, true })
{
    foreach (var action in ModBindingCore.Actions)
        Check(BindingScene.Allows(action.Id, pad, details) == (action.Id == "kb.speak.itemDesc"),
            "只读详情排除其他动作 " + action.Id);
    foreach (var blocked in new[] { BindingContext.ConfirmPage, BindingContext.ReadOnlyTable })
        Check(!BindingScene.Allows("kb.speak.itemDesc", pad, details | blocked), "弹窗优先");
}
Check(ModBindingCore.ClaimForDispatch("kb.speak.itemDesc", BindingDevice.Gamepad), "手柄详情已登记");
fired.Clear();
ModBindingCore.OnGamepadButton("Y", true, 100, details);
ModBindingCore.OnGamepadButton("Y", false, 145, details);
Check(fired.SequenceEqual(new[] { "kb.speak.itemDesc" }), "手柄 Y 查询只读详情一次");
fired.Clear();
ModBindingCore.OnGamepadButton("Y", true, 200, details);
ModBindingCore.OnGamepadButton("Y", false, 260, BindingContext.ConfirmPage);
Check(fired.Count == 0, "手柄按下后出现确认页，不能将详情动作送入弹窗");
CheckKey("N", null);
CheckKey("N", "kb.speak.itemDesc", scene: BindingContext.StoryMenu);
CheckKey("N", "kb.speak.itemDesc", scene: BindingContext.BagMain);
CheckKey("H","kb.speak.status");
CheckKey("H","kb.speak.staminaEnergy",shift:true);
CheckKey("H","kb.speak.vigorFabao",alt:true);
CheckKey("H",null,scene:BindingContext.ConfirmPage);
CheckKey("L","kb.ui.playerAttr",scene:BindingContext.EquipMain);
CheckKey("L",null);
CheckKey("Y","kb.speak.vitals");
CheckKey("Enter","kb.world.lock");
CheckKey("Enter","kb.lock.teleport",shift:true);
CheckKey("Enter",null,shift:true,scene:BindingContext.ModSettings);
var directions = new[] { ("Up", "kb.menu.story"), ("Left", "kb.scan.building"), ("Right", "kb.scan.interact") };
foreach (var (_, id) in directions)
{
    Check(ModBindingCore.ClaimForDispatch(id, BindingDevice.Gamepad), id);
    ModBindingCore.SetHandler(id, pad => { fired.Add(id); return true; });
}
long time = 1000;
foreach (var scene in new[] { BindingContext.World, BindingContext.ConfirmPage, BindingContext.World })
{
    foreach (var (button, id) in directions)
    {
        fired.Clear();
        ModBindingCore.OnGamepadButton(button, true, time, scene);
        time += button == "Up" ? 600 : 80;
        ModBindingCore.OnGamepadHeartbeat(time, scene);
        ModBindingCore.OnGamepadButton(button, false, time + 1, scene);
        Check(scene == BindingContext.World ? fired.SequenceEqual(new[] { id }) : fired.Count == 0,
            $"Unexpected D-pad action: {button} in {scene}");
        time += 1000;
    }
}
Check(!ModBindingCore.Actions.Any(x => x.DefaultKeyboard?.Key is "E" or "G"), "E 仅由固定确认入口分发，G 不再绑定重复动作");
ModBindingCore.Stop();

float? Value(int id) => id switch
{
    151 => 350, 1 => 500, 152 => 80, 2 => 120, 158 => 60, 8 => 100,
    188 => 40, 11 => 100, 201 => 20, 16 => 100, 202 => 75, 17 => 100,
    186 => 0, 36 => 5, 191 or 39 => throw new InvalidOperationException("状态摘要不能朗读原始棍势值"),
    _ => null
};
Check(PlayerSummary.Compose(PlayerStatusGroup.Main, Value, 2, "火焚；魔音", "02:15", true, true) ==
    "生命350/500；法力80/120；棍势2段；葫芦0次；火焚；魔音；剩余02:15", "H 只读主组、段数、异常及挑战");
Check(PlayerSummary.Compose(PlayerStatusGroup.Main, _ => null, 0) == "棍势0段", "零段");
Check(PlayerSummary.Compose(PlayerStatusGroup.Main, _ => null) == "", "未知属性静默");
Check(PlayerSummary.Compose(PlayerStatusGroup.Stamina, Value, 3, "火焚", "02:15") == "气力60/100；神力40/100", "Shift+H 气力神力");
Check(PlayerSummary.Compose(PlayerStatusGroup.Equipment, Value) == "", "未装备静默");
Check(PlayerSummary.Compose(PlayerStatusGroup.Equipment, Value, vessel:true, spirit:true) ==
    "法宝元气20/100；化身元气75/100", "Alt+H 装备资源");
Check(!new PlayerMeter(float.NaN, 100).Valid && !new PlayerMeter(100, 0).Valid, "无效值不读");
Check(QuickItemResultPolicy.UseText(" 益气膏 ", 3) == "益气膏；3", "成功用药实际数量");
Check(QuickItemResultPolicy.UseText("益气膏", 0) == "益气膏；0", "用完");
Check(QuickItemResultPolicy.UseText("", 1) == null && QuickItemResultPolicy.UseText("益气膏", -1) == null, "未知名称或未知余量静默");
Check(!AilmentReading.Active(true,true,false,false,AilmentDisplay.Meter), "积累不读");
Check(AilmentReading.Active(true,true,true,true,AilmentDisplay.Icon), "生效异常");
Check(AilmentReading.Environment(463,false) == null && AilmentReading.Environment(463,true) == EnvironmentalEffect.Lava, "熔岩须核对地表");
Check(AilmentReading.Environment(500598,false) == EnvironmentalEffect.GoldenField, "金光阵");
Check(AilmentReading.Environment(301929,false) == EnvironmentalEffect.Pagoda, "魔音");
Check(AilmentReading.WithTime(CombatText.Labels,"魔音",.5f) == "魔音；不足1秒", "不足一秒");

string[] parts = { "head", "left", "right" };
Check(PartAimRules.Next(parts, "right", 1, false, true, _ => true) == "head", "部位循环");
Check(PartAimRules.Next(parts, "head", 1, false, true, key => key != "left") == "right", "跳过无效部位");
Check(PartAimRules.Next(parts, "right", 1, true, true, _ => true) == null, "玩家接管");
Check(PartAimRules.Current(false,"CAMERA_LOCK","") && PartAimRules.Current(false,"CAMERA_LOCK",null),
    "原生主体锁点名为空仍可使用辅助部位");
Check(!PartAimRules.Current(true,"CAMERA_LOCK","") && !PartAimRules.Current(true,"CAMERA_LOCK_HANDL","CAMERA_LOCK_HANDR") &&
    !PartAimRules.Current(false,"CAMERA_LOCK_HANDL",""), "禁止错误套接字沿用辅助瞄准");
Check(PartAimRules.Current(true,"CAMERA_LOCK_HANDL","CAMERA_LOCK_HANDL"), "骨骼锁点严格对应");
Check(WeakPartVitalRules.Name(6001,"CAMERA_LOCK_HANDL") == "part.leftPincer", "蝜蝂左钳");
Check(WeakPartVitalRules.Percent(100,new float[] { 5000,5000 },1,15,false) == 65, "分阶段耐久");
Check(WeakPartVitalRules.Percent(100,new float[] { 5000,5000 },1,60,false) == null, "异常耐久不读");
Check(WeakPointRules.Describe(CombatText.Labels, "part.pot|3", 91) == "香炉3；91%", "香炉序号与耐久");
Check(WeakPointRules.Describe(CombatText.Labels, "part.crystal.left|4", null) == "左手水晶4", "无独立血量");
Check(WeakPointRules.ActivePot(390111) == 2 && WeakPointRules.ActivePot(390122) == 3, "香炉阶段");
int Rank(int rule, int part, StrikeKind strike = StrikeKind.Heavy, bool rebound = false) =>
    WeakPointRules.Rank(rule,part,true,true,50,true,0,rebound,strike,true);
Check(Rank(470701,1,StrikeKind.Light) == 0 && Rank(470701,1) > 0, "犀角重击");
Check(Rank(500101,0) > Rank(500102,0), "仅首次黑手道人战提高副手优先级");
Check(Rank(500101,0,rebound:true) == 0, "避免弹刀");
Check(WeakPointRules.Strike(1,true) == StrikeKind.Unknown && WeakPointRules.Strike(8,true) == StrikeKind.Unknown,
    "受击与蓄力起手不判为攻击");
Check(WeakPointRules.Strike(0,true) == StrikeKind.Light && WeakPointRules.Strike(0,false,true) == StrikeKind.Light &&
    WeakPointRules.Strike(9,false) == StrikeKind.Heavy, "近战连招、近战转向及蓄力释放");
Check(WeakPointRules.Rank(500101,0,true,true,1,true,0,false,StrikeKind.Light,null) == 0 &&
    WeakPointRules.Rank(500101,0,true,true,1,true,0,false,StrikeKind.Light,true) > 0,
    "断臂最后一点耐久需有实际破坏依据");
Check(!WeakPointRules.CanFinish(100,120,true)!.Value && WeakPointRules.CanFinish(100,null,false) == null, "禁止破坏和未知破坏能力");
var range = new PartRange(7,300,40);
Check(WeakPointRules.InReach(null,500,80) && !WeakPointRules.InReach(default(PartRange),20,5),
    "手动可预选，出招时未知范围禁止切换");
Check(WeakPointRules.InReach(range,300,40) && !WeakPointRules.InReach(range,301,40) &&
    !WeakPointRules.InReach(range,300,-41), "自动选点同时检查射程和高差");
var cue = new AttackRangeCue();
Check(cue.Entered("hand",range,300,10) && !cue.Entered("hand",range,290,10), "进入范围只响一次");
Check(!cue.Entered("hand",range,300,90) && cue.Entered("hand",range,250,10), "过高退出，再次进入提示");
Check(range.Check(double.NaN,0) == PartReach.Unknown && range.Check(400,0) == PartReach.Outside, "未知距离与超出射程");
Console.WriteLine($"CombatFeedback {checks} checks passed");
