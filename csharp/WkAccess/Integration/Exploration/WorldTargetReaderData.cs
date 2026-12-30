using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using b1;
using WkAccess.Core.Exploration;
using WkAccess.Core.Interface;
using UnrealEngine.Engine;

namespace WkAccess.Exploration;

// GSE.ProtobufDB is embedded in the game. Resolve its published properties without a second copy.
internal static class WorldTargetReaderData
{
    private static readonly Dictionary<(Type, string), PropertyInfo?> Properties = new();
    private static readonly MethodInfo? Shrine = Lookup(typeof(BGW_GameDB), "GetRebirthPointDesc");
    private static readonly MethodInfo? Group = Lookup(typeof(BGW_GameDB), "GetCollectionSpawnGroupDescByID");
    private static readonly MethodInfo? Enemy = Lookup(typeof(BGW_GameDB), "GetUnitBattleInfoExtendDesc");
    private static readonly MethodInfo? Unit = Lookup(typeof(BGW_GameDB), "GetB2DUnitCommDesc");
    private static readonly MethodInfo? LockRule = Lookup(typeof(BGW_GameDB), "GetUnitCommDesc");
    private static readonly Func<AActor,object>? Destruction = ComponentReader("b1.BUC_DestructibleData");
    private static readonly Func<AActor,object>? Parkour = ComponentReader("b1.BUC_ParkourMoveData");
    internal static bool OutsideParkour(AActor player) => Value(Parkour?.Invoke(player),"IsPakourMoving") is false;
    private static MethodInfo? Lookup(Type type, string name) => type.GetMethod(name, new[] { typeof(int) });
    internal static object? GroupFor(int id) => id <= 0 ? null : Group?.Invoke(null, new object[] { id });

    private static Func<AActor,object>? ComponentReader(string name)
    {
        var type = typeof(BUC_InteractData).Assembly.GetType(name);
        if (type == null) return null;
        var method = typeof(BGU_DataUtil).GetMethods(BindingFlags.Static | BindingFlags.Public)
            .FirstOrDefault(m => m.Name == "GetReadOnlyData" && m.IsGenericMethodDefinition &&
                m.GetGenericArguments().Length == 1 && m.GetParameters().Length == 1 &&
                m.GetParameters()[0].ParameterType == typeof(AActor));
        return method==null ? null : (Func<AActor,object>)method.MakeGenericMethod(type).CreateDelegate(typeof(Func<AActor,object>));
    }

    internal static object? Value(object? instance, string field)
    {
        if (instance == null) return null;
        var key = (instance.GetType(), field);
        if (!Properties.TryGetValue(key, out var property))
            Properties[key] = property = key.Item1.GetProperty(field);
        return property?.GetValue(instance);
    }

    internal static string Word(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string value = FocusReader.Plain(OwnedGameText.Localize(raw!));
        if (value.Length == 0 && raw!.Any(c => c >= '\u3400' && c <= '\u9fff')) value = FocusReader.Plain(raw);
        return value.Contains("测试") || value.Contains("占位") || value.Contains("空交互物") ? "" : value;
    }

    private static string Name(MethodInfo? lookup, int id, string property = "Name") =>
        id > 0 ? Word(Value(lookup?.Invoke(null, new object[] { id }), property) as string) : "";

    internal static string EnemyName(BGUCharacterCS character)
    {
        string name = Name(Enemy, BGU_DataUtil.GetFinalBattleInfoExtendID(character), "UnitName");
        return name.Length > 0 ? name : Name(Unit, character.GetResID());
    }

    internal static bool MatchesSpirit(BGUCharacterCS character, int extendId, MapObjective goal)
    {
        var record = Enemy?.Invoke(null, new object[] { extendId });
        if (Value(record, "VigourDropId") is not int rule) return false;
        var drop = BGU_DataUtil.GetReadOnlyData<BUC_VigourDropperData>(character);
        return goal.MatchesSpirit(extendId, rule, drop?.NeedManuallyEnableVigourDrop, drop?.CanDropVigourItem);
    }

    // InteractStepInput.StepBegin chooses the last special action, otherwise the first.
    internal static object? CurrentAction(BUC_InteractData data)
    {
        if (Value(data, "ActionList") is not IList actions || actions.Count == 0) return null;
        object? action = actions[0];
        foreach (var candidate in actions)
            if (Value(candidate, "InteractAction") is object kind && Convert.ToInt32(kind) == 10) action = candidate;
        return action;
    }

    public static string Requirements(BUC_InteractData data)
    {
        if (Value(CurrentAction(data), "InteractCondition") is not IEnumerable conditions) return "";
        var names = new List<string>();
        foreach (var condition in conditions)
        {
            if (Value(condition, "ConditionItemID") is not int id) continue;
            var name = Word(GameDBRuntime.GetItemDesc(id)?.Name);
            if (name.Length == 0) continue;
            if (Value(condition, "ConditionItemNum") is int count && count > 1) name += " × " + count;
            names.Add(name);
        }
        return string.Join("、", names);
    }

    internal static bool Focused(BUC_InteractData data) => !data.ItemRequireCondition && data.bIsInteractTarget &&
        data.InteractUIState == EInteractUIState.Interactable && data.InteractConstraint == EInteractConstraint.None;

    internal static bool HasJarReward(AActor actor) =>
        Value(Destruction?.Invoke(actor),"DestructionDropInfoID") is int drop && CollectionEvidence.IsJarReward(drop);

    // A breakable has no interact prompt. Stop beside the solid bounds, leaving a
    // full capsule's clearance for the player. This never promises a hit or attacks.
    internal static bool BreakableStand(AActor actor, AActor player, out double cm)
    {
        cm = 0;
        if (player is not ACharacter { CapsuleComponent: { IsDestroyed:false } capsule } ||
            actor is not (BGUDroppableDestructionActorBase or BGUDestructibleActorBase)) return false;
        var data = Destruction?.Invoke(actor);
        if (Value(data,"IsDestroyed") is not false || Value(data,"IsActive") is not true) return false;
        actor.GetActorBounds(true,out var centre,out var extent,false);
        var origin=actor.GetActorLocation();
        var radius=capsule.GetScaledCapsuleRadius();
        if (centre.ContainsNaN() || extent.ContainsNaN() || origin.ContainsNaN() ||
            !(radius>0 && extent.X>0 && extent.Y>0 && extent.Z>0) ||
            Math.Abs(origin.X-centre.X)>extent.X || Math.Abs(origin.Y-centre.Y)>extent.Y) return false;
        double x=extent.X+Math.Abs(origin.X-centre.X), y=extent.Y+Math.Abs(origin.Y-centre.Y);
        double z=capsule.GetScaledCapsuleHalfHeight()+centre.Z-extent.Z-origin.Z;
        double reach=Math.Sqrt(x*x+y*y)+2*radius;
        cm=Math.Sqrt(reach*reach+z*z);
        return cm>0 && cm<=float.MaxValue;
    }

    public static bool Describe(AActor actor, AActor player, IReadOnlyDictionary<string, string> text,
        out NearbyCategory category, out NearbyKind kind, out string name, out double? distance,
        out bool available, out string details, out bool missingItem, RouteStartTrace? trace = null)
    {
        trace?.Mark("目标类别或当前状态不支持导航");
        category = NearbyCategory.Interaction;
        kind = NearbyKind.Other;
        name = details = "";
        distance = null;
        available = missingItem = false;
        if (actor is BGUFXAnimalActor)
        {
            var animal = BGU_DataUtil.GetUnPersistentReadOnlyData<BUC_FXAnimalCommData>(actor);
            if (animal == null || animal.Phase == EFXAnimalPhase.Disappear) return false;
            category = NearbyCategory.Enemy;
            kind = NearbyKind.Animal;
            name = text["nearby.animal"];
            return true;
        }
        if (actor is BGUDroppableDestructionActorBase or BGUDestructibleActorBase)
        {
            var data = Destruction?.Invoke(actor);
            if (Value(data, "IsDestroyed") is not false || Value(data, "IsActive") is not true) return false;
            kind = NearbyKind.Breakable;
            name = text["nearby.breakable"];
            if (BreakableStand(actor,player,out double reach)) distance=reach/100;
            return true;
        }
        if (actor is BGUCharacterCS character)
        {
            if (BGUFunctionLibraryCS.BGUIsUnitDead(character)) return false;
            if (BGUFunctionLibraryCS.BGUIsEnemyTeam(player, character))
            {
                category = NearbyCategory.Enemy;
                kind = NearbyKind.Enemy;
                name = EnemyName(character);
                // The goal is only to reach observation range, never to initiate an attack.
                if (Value(LockRule?.Invoke(null, new object[] { character.GetResID() }),"CameraLockDist")
                    is float limit && limit>0 && limit<float.PositiveInfinity)
                    distance=limit/100d;
                if (name.Length == 0) name = text["nearby.enemy"];
                return true;
            }
        }
        var interaction = BGU_DataUtil.GetReadOnlyData<BUC_InteractData>(actor);
        var descriptor = Value(interaction, "InteractiveUnitCommDesc");
        if (interaction == null) { trace?.Mark("无交互数据"); return false; }
        if (descriptor == null) { trace?.Mark("无交互配置"); return false; }
        if (interaction.InteractiveUnitID <= 0) { trace?.Mark("交互编号无效"); return false; }
        var state = Value(interaction, "InteractUnitState")?.ToString();
        if (state != "BeforeActive")
        {
            trace?.Mark($"交互状态={state ?? "未读取"}，要求=BeforeActive");
            return false;
        }
        var type = Value(descriptor, "InteractType")?.ToString();
        if (type is null or "None" or "EnumMax" or "NotForPlayer")
        { trace?.Mark($"交互类型={type ?? "未读取"}"); return false; }
        details = Word(interaction.InteractTipOverride);
        if (Value(descriptor, "InteractDistance") is float cm && cm > 0 && !float.IsInfinity(cm)) distance = cm / 100d;
        // BUS_InteractCompImpl.UpdateItemRequireCondition refreshes this flag from the
        // inventory. InterActivePreCheckInvisable refuses the actor at every stand while set.
        missingItem = interaction.ItemRequireCondition;
        available = Focused(interaction);
        switch (type)
        {
            case "RebirthPoint":
                kind = NearbyKind.Shrine;
                category = NearbyCategory.Building;
                var shrine = BGU_DataUtil.GetReadOnlyData<BUC_RebirthPointData>(actor);
                name = Name(Shrine, shrine?.RebirthPointConfigID ?? 0);
                if (name.Length == 0) name = text["nearby.shrine"];
                break;
            case "Collection":
                var harvest = BGU_DataUtil.GetReadOnlyData<BUC_CollectionData>(actor);
                if (actor is BGUCollectionBase && (harvest == null || !harvest.IsRandomed || harvest.BeCollected ||
                    harvest.NeedDestroy || harvest.NeedHidden || harvest.UnitEnterBattle)) return false;
                if (harvest != null)
                {
                    name = Name(Group, harvest.GroupId, "GroupName");
                    if (harvest.GroupId > 0 && harvest.TaskId == 0 && !harvest.NeedReBirthMonster &&
                        !harvest.bTamerSpawned && !harvest.bInPendingSpawnTamer &&
                        Value(harvest, "CollectiontType")?.ToString() == "Item") kind = NearbyKind.Herb;
                }
                break;
            case "DropItem":
                var drop = BGU_DataUtil.GetReadOnlyData<BUC_DropItemData>(actor);
                if (drop != null)
                {
                    if (drop.State is BUS_DropItemLogicComp.DropItemState.Picked or
                        BUS_DropItemLogicComp.DropItemState.Picking or BUS_DropItemLogicComp.DropItemState.Following)
                        return false;
                    if (drop.ItemResID > 0) name = Word(GameDBRuntime.GetItemDesc(drop.ItemResID)?.Name);
                }
                kind = NearbyKind.Pickup;
                break;
            case "MeditationPoint":
                category = NearbyCategory.Building;
                kind = NearbyKind.Meditation;
                break;
            case "TaskNpc": kind = NearbyKind.Npc; break;
            case "StrangeBox": kind = NearbyKind.Chest; break;
            case "StandardObj":
                // StandardObj also covers doors, bells and passages. Only classify verified treasure rows.
                kind = interaction.InteractiveUnitID is >= 9001 and <= 9008 or 9027 or 7027 or 7030 or 7031
                    ? NearbyKind.Chest : NearbyKind.Mechanism;
                break;
        }
        if (name.Length == 0) name = Word(Value(descriptor, "Name") as string);
        if (name.Length == 0) name = text[type == "Collection" ? "nearby.collect" :
            kind == NearbyKind.Pickup ? "nearby.pickup" : "nearby.interaction"];
        return true;
    }
}
