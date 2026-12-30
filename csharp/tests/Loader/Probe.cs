// Desktop .NET Framework host. Do not instantiate the mod, run its type initializer or invoke Init.
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Mono.Cecil;

internal static class Probe
{
    private static readonly string Loader = Path.GetFullPath("CSharpLoader");
    private static readonly string Mod = Path.Combine(Loader, "Mods", "WkAccess");
    private static string sdk;
    private static string gameBinary;
    private static Assembly gameData;
    private static readonly System.Collections.Generic.Dictionary<string, Assembly> SdkImages =
        new System.Collections.Generic.Dictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase);

    // The stripped reference assembly used for compilation cannot be loaded by the runtime.
    // A local, verified build may instead supply the embedded managed image. It stays in RAM.
    private static Assembly ReadGameData()
    {
        if (gameData != null) return gameData;
        using (var game = File.OpenRead(gameBinary))
        using (var hash = System.Security.Cryptography.SHA256.Create())
        {
            string digest = BitConverter.ToString(hash.ComputeHash(game)).Replace("-", "");
            if (digest != "CBA6127DF85FE6AEDF5A71B398F268C8A963C7B19582C3CAC087462518358E9A")
                throw new InvalidDataException("Expected the verified game build 21393610");
            game.Position = 420873824;
            using (var reader = new BinaryReader(game))
            {
                byte[] bytes = reader.ReadBytes(3836416);
                if (bytes.Length != 3836416) throw new EndOfStreamException();
                var data = Assembly.Load(bytes);
                if (data.GetName().Name != "GSE.ProtobufDB") throw new BadImageFormatException();
                return gameData = data;
            }
        }
    }

    private static Assembly Resolve(object sender, ResolveEventArgs request)
    {
        var name = new AssemblyName(request.Name).Name;
        if (name != Path.GetFileName(name)) return null;
        if (name == "GSE.ProtobufDB" && gameBinary != null) return ReadGameData();
        foreach (var folder in new[] { Mod, Loader, sdk })
        {
            string path = Path.Combine(folder, name + ".dll");
            // Load SDK modules without probing their directory for the stripped
            // GSE.ProtobufDB reference. Its runtime implementation is in the game.
            if (!File.Exists(path)) continue;
            if (folder != sdk || gameBinary == null) return Assembly.LoadFrom(path);
            Assembly image;
            if (!SdkImages.TryGetValue(name, out image))
                SdkImages[name] = image = Assembly.Load(File.ReadAllBytes(path));
            return image;
        }
        return null;
    }

    // The game embeds its framework and game assemblies. A desktop installation
    // can silently satisfy Cecil requests that fail before the mod constructor.
    private sealed class NoDiskReferences : IAssemblyResolver
    {
        public AssemblyDefinition Resolve(AssemblyNameReference name)
        {
            throw new AssemblyResolutionException(name);
        }

        public AssemblyDefinition Resolve(AssemblyNameReference name, ReaderParameters parameters)
        {
            return Resolve(name);
        }

        public void Dispose() { }
    }

    // Inspect IL without resolving game assemblies or depending on source files.
    // The perform component belongs to PlayerState, unlike most BPC input data.
    private static void CheckPlayerPerformance(ModuleDefinition module)
    {
        const string controller = "UnrealEngine.Engine.APlayerController";
        const string component = "b1.BPC_PlayerPerformData";
        var helper = module.GetType("WkAccess.BM.PlayerPerformance");
        var read = helper == null ? null : helper.Methods.SingleOrDefault(m =>
            m.IsStatic && m.Name == "Read" && m.Parameters.Count == 1 &&
            m.Parameters[0].ParameterType.FullName == controller &&
            m.ReturnType.FullName == "System.Nullable`1<System.Boolean>");
        if (read == null) throw new InvalidDataException("Expected nullable PlayerPerformance.Read(controller)");
        var missing = new System.Collections.Generic.HashSet<string>(new[] {
            "WkAccess.Navigation.CameraControl", "WkAccess.Exploration.RegionReader",
            "WkAccess.A11yMod.Assist.EffectProtection", "WkAccess.A11yMod.PartAim",
            "WkAccess.A11yMod.WeakPointAim" });
        bool fromState = false;
        foreach (var type in module.GetTypes())
        foreach (var method in type.Methods.Where(m => m.HasBody))
        foreach (var instruction in method.Body.Instructions)
        {
            if (instruction.OpCode.Code != Mono.Cecil.Cil.Code.Call &&
                instruction.OpCode.Code != Mono.Cecil.Cil.Code.Callvirt) continue;
            var call = (MethodReference)instruction.Operand;
            if (call.FullName == read.FullName) missing.Remove(type.FullName.Split('/')[0]);
            var get = call as GenericInstanceMethod;
            if (get == null || get.DeclaringType.FullName != "b1.BGU_DataUtil" ||
                !get.GenericArguments.Any(a => a.FullName == component)) continue;
            if (method != read || get.Name != "GetPlayerStateReadonlyData" ||
                get.Parameters.Count != 1 || get.Parameters[0].ParameterType.FullName != controller ||
                !get.GenericArguments.Select(a => a.FullName).SequenceEqual(new[] { "b1.IBPC_PlayerPerformData", component }))
                throw new InvalidDataException("Unexpected perform data access in " + method.FullName);
            fromState = true;
        }
        if (!fromState || missing.Count != 0)
            throw new InvalidDataException("Missing PlayerState read or callers: " + string.Join(", ", missing));
        Console.WriteLine("PlayerPerformance: 5 consumers use the shared PlayerState reader.");
    }

    // A native UI callback can fire before a new world is usable. Check the
    // first call, including in release builds where the branch is inverted.
    private static void CheckPageGuards(ModuleDefinition module)
    {
        foreach (var pair in new[] {
            "BM.SceneMonitor NotifyPageConstructed",
            "BM.UI.BagTabAnnouncer TryInit",
            "BM.UI.BagTabAnnouncer HandleTab",
            "BM.UI.BagSubTabAnnouncer NotifyPageBuilt",
            "BM.UI.BagSubTabAnnouncer OnWorkingTabChanged",
            "BM.UI.BagSubTabAnnouncer RebindOnBagTabEnter",
            "A11yMod.Patches.H_FocusEnter Postfix",
            "A11yMod.KeyFocusReclaim Try" })
        {
            var fields = pair.Split(' ');
            var method = module.GetType("WkAccess." + fields[0]).Methods.Single(m => m.Name == fields[1]);
            var first = method.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>().First();
            if (first.Name != "get_LoadingLocked" && first.Name != "get_Loading")
                throw new InvalidDataException("Loading check must precede UI access in " + pair);
        }
        var monitor = module.GetType("WkAccess.BM.SceneMonitor");
        var release = monitor.Methods.Single(m => m.Name == "TryReleaseLoading");
        var calls = release.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>();
        if (calls.Count(c => c.Name == "ResumePageInput") != 2 || !calls.Any(c => c.Name == "ResumeTitle"))
            throw new InvalidDataException("Missing title or world UI handoff");
        var bag = module.GetType("WkAccess.BM.UI.BagSubTabAnnouncer");
        var activation = bag.Methods.Single(m => m.Name == "OnAnyPageActivityChanged");
        if (!activation.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>()
            .Any(m => m.Name == "RebindOnBagTabEnter"))
            throw new InvalidDataException("Prebuilt inventory page cannot rebind on activation");
    }

    private static Assembly Open(bool develop)
    {
        string path = Path.Combine(Mod, "WkAccess.dll");

        // Restrict only the rewrite. The runtime still resolves types after the write.
        var parameters = new ReaderParameters { AssemblyResolver = new NoDiskReferences() };
        using (var definition = AssemblyDefinition.ReadAssembly(path, parameters))
        using (var stream = new MemoryStream())
        {
            CheckPlayerPerformance(definition.MainModule);
            CheckPageGuards(definition.MainModule);
            if (!develop) return Assembly.LoadFrom(path);
            var back = definition.MainModule.GetType("WkAccess.A11yMod.UIActionBack")
                .Methods.Single(m => m.Name == "BackOneLayer");
            var send = back.Body.Instructions.Single(i => i.Operand is MethodReference &&
                ((MethodReference)i.Operand).FullName.Contains("b1.FInputWidgetTracker::InputActionTrigger("));
            var value = send.Previous.Previous.Operand as FieldReference;
            if (value == null || value.FullName != "b1.FInputActionValue b1.FInputActionValue::True" ||
                send.Previous.Previous.OpCode.Code != Mono.Cecil.Cil.Code.Ldsfld)
                throw new InvalidDataException("Native Back requires the non-null pressed value");
            definition.Name.Name += "_LoaderCheck";
            definition.Write(stream);
            Console.WriteLine("Cecil rewrite without external assembly files passed");
            return Assembly.Load(stream.GetBuffer());
        }
    }

    private static string Constant(Type type, string field)
    {
        var value = type.GetField(field, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        if (value == null || !value.IsLiteral || value.FieldType != typeof(string))
            throw new MissingFieldException(type.FullName, field);
        return (string)value.GetRawConstantValue();
    }

    private static void CheckMenus(Assembly assembly)
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        var labels = (System.Collections.IDictionary)assembly.GetType("WkAccess.Integration.Catalog", true)
            .GetProperty("Labels", flags).GetValue(null, null);
        foreach (var key in new[] { "route.arrived", "interaction.hold", "story.paused", "painting.chapter.62" })
            if (!labels.Contains(key)) throw new InvalidDataException("Missing translation " + key);
        var registry = assembly.GetType("WkAccess.A11yMod.SettingsRegistry", true);
        // Rebuild the static menu tree twice. No user config is loaded and no action is invoked.
        for (int i = 0; i < 2; i++)
        {
            registry.GetMethod("Build", flags).Invoke(null, null);
            var groups = ((System.Collections.IEnumerable)registry.GetProperty("Groups", flags)
                .GetValue(null, null)).Cast<object>().ToArray();
            var names = groups.Select(g => (string)g.GetType().GetField("Name").GetValue(g)).ToArray();
            if (names.Distinct().Count() != names.Length ||
                names.Any(n => n.Contains("剧情站点") || n.Contains("收集目录") || n.Contains("宝箱概览")))
                throw new InvalidDataException("Duplicate F3 group " + string.Join(",", names));
            var keys = new System.Collections.Generic.HashSet<string>();
            int previews = 0;
            foreach (var group in groups)
            {
                string name = (string)group.GetType().GetField("Name").GetValue(group);
                var items = ((System.Collections.IEnumerable)group.GetType().GetMethod("AllSettings")
                    .Invoke(group, null)).Cast<object>().ToArray();
                if (name == "无敌模式" && items.Length != 15)
                    throw new InvalidDataException("Unexpected invincibility switch count " + items.Length);
                foreach (var item in items)
                {
                    string key = (string)item.GetType().GetField("Key").GetValue(item);
                    if (key != "" && !keys.Add(key)) throw new InvalidDataException("Duplicate setting " + key);
                    if (name == "无障碍提示音")
                    {
                        if (item.GetType().GetField("PreviewAction").GetValue(item) == null)
                            throw new InvalidDataException("No preview " + key);
                        previews++;
                    }
                }
            }
            if (!names.Contains("复查记录") || !names.Contains("无敌模式") || !names.Contains("游戏辅助") ||
                !names.Contains("读屏与性能") || previews < 4 || keys.Contains("battle.lockVitals"))
                throw new InvalidDataException("Unexpected F3 entries " + string.Join(",", names));
            if (i == 1) Console.WriteLine("F3: {0} groups, {1} unique keys, {2} previews", names.Length, keys.Count, previews);
        }
    }

    private static object Property(object item, string name)
    {
        return item.GetType().GetProperty(name, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance)
            .GetValue(item, null);
    }

    private static void CheckBindings(Assembly assembly)
    {
        const BindingFlags statics = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static;
        const BindingFlags instance = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance;
        var catalog = assembly.GetType("WkAccess.A11yMod.ModBindingCatalog", true);
        var holdRules = assembly.GetType("WkAccess.A11yMod.BindingHoldRules", true);
        var actions = ((System.Collections.IEnumerable)catalog.GetMethod("Build", statics)
            .Invoke(null, null)).Cast<object>().ToArray();
        var holds = ((System.Collections.IEnumerable)holdRules.GetMethod("BuildContinuousActions", statics)
            .Invoke(null, null)).Cast<object>().ToArray();
        var all = actions.Concat(holds).ToArray();
        var ids = all.Select(a => (string)Property(a, "Id")).ToArray();
        if (actions.Length != 47 || holds.Length != 8 || ids.Distinct().Count() != 55 ||
            ids.Intersect(new[] { "kb.item.wheelUp", "kb.item.wheelDown", "kb.sound.preview",
                "kb.speak.fps", "kb.fps.realtime" }).Any())
            throw new InvalidDataException("Unexpected action inventory " + ids.Length);

        // Use the shipped binding rules without starting the input system or opening the user's config.
        var keys = all.Where(a => (bool)Property(a, "SupportsKeyboard"))
            .ToDictionary(a => (string)Property(a, "Id"), a => Property(a, "DefaultKeyboard"));
        var bound = keys.Keys.Where(id => keys[id] != null).ToArray();
        if (keys.Count != 45 || bound.Length != 44 || keys["kb.menu.history"] != null)
            throw new InvalidDataException("Expected 44 of 45 keyboard defaults with history unassigned");
        var scene = assembly.GetType("WkAccess.A11yMod.BindingScene", true);
        var context = assembly.GetType("WkAccess.A11yMod.BindingContext", true);
        var chord = assembly.GetType("WkAccess.A11yMod.ModKeyChord", true);
        var allows = scene.GetMethod("Allows", statics);
        var matches = chord.GetMethod("Matches", instance);
        Func<string, string, bool> permitted = (id, page) =>
            (bool)allows.Invoke(null, new object[] { id, false, Enum.Parse(context, page) });
        Action<string, string, string> checkKey = (id, key, page) =>
        {
            if ((string)Property(keys[id], "Key") != key || !permitted(id, page) ||
                !(bool)matches.Invoke(keys[id], new object[] { false, false, false }))
                throw new InvalidDataException("Expected " + key + " for " + id + " in " + page);
        };
        checkKey("kb.route.details", "N", "World");
        checkKey("kb.route.face", "Apostrophe", "World");
        checkKey("kb.route.walk", "LeftBracket", "World");
        checkKey("kb.lock.partNext", "Comma", "World");
        checkKey("kb.route.ground", "Period", "World");
        checkKey("kb.route.nearby", "Slash", "World");
        checkKey("kb.speak.itemDesc", "N", "BagMain");
        checkKey("kb.speak.itemDesc", "N", "StoryMenu");
        checkKey("kb.ui.help", "F1", "NativeSettings");
        checkKey("kb.ui.help", "F1", "ModSettings");
        if (permitted("kb.speak.itemDesc", "World") || permitted("kb.route.details", "BagMain") ||
            permitted("kb.route.details", "StoryMenu") || permitted("kb.ui.help", "World") ||
            permitted("kb.ui.help", "ModSettings, ConfirmPage") ||
            (bool)matches.Invoke(keys["kb.route.nearby"], new object[] { true, false, false }))
            throw new InvalidDataException("Unexpected N, F1 or Shift+Slash dispatch");

        var samePage = scene.GetMethod("Overlaps", statics);
        var sameChord = chord.GetMethod("Overlaps", instance);
        for (int i = 0; i < bound.Length; ++i)
        for (int j = i + 1; j < bound.Length; ++j)
        {
            string first = bound[i], second = bound[j];
            if ((bool)samePage.Invoke(null, new object[] { first, second, false }) &&
                (bool)sameChord.Invoke(keys[first], new[] { keys[second] }))
                throw new InvalidDataException("Keyboard conflict: " + first + " and " + second);
        }
        Console.WriteLine("Actions: {0}, keyboard defaults: {1}/{2}, conflict-free pairs: {3}",
            ids.Length, bound.Length, keys.Count, bound.Length * (bound.Length - 1) / 2);
        CheckKeyboardUpgrade(assembly);
        CheckKeyboardDispatch(assembly, actions, context);
    }

    private static void CheckKeyboardDispatch(Assembly assembly, object[] actions, Type context)
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        var core = assembly.GetType("WkAccess.A11yMod.ModBindingCore", true);
        var claim = core.GetMethod("ClaimForDispatch", flags);
        var set = core.GetMethod("SetHandler", flags);
        var dispatch = core.GetMethod("DispatchKeyboard", flags);
        var keyboard = Enum.Parse(assembly.GetType("WkAccess.A11yMod.BindingDevice", true), "Keyboard");
        string received = null;
        int calls = 0;
        core.GetMethod("Start", flags).Invoke(null, null);
        try
        {
            foreach (var action in actions.Where(a => (bool)Property(a, "SupportsKeyboard")))
            {
                string id = (string)Property(action, "Id");
                claim.Invoke(null, new[] { id, keyboard });
                Func<bool, bool> handler = pad => { received = id; ++calls; return !pad; };
                set.Invoke(null, new object[] { id, handler });
            }
            Action<string, string, bool, bool, string> press = (key, page, shift, alt, expected) =>
            {
                received = null;
                calls = 0;
                bool used = (bool)dispatch.Invoke(null, new object[] { key, shift, false, alt, Enum.Parse(context, page) });
                if (received != expected || used != (expected != null) || calls != (used ? 1 : 0))
                    throw new InvalidDataException("Keyboard dispatch mismatch " + key + " in " + page + " -> " + received);
            };
            press("N", "World", false, false, "kb.route.details");
            press("N", "StoryMenu", false, false, "kb.speak.itemDesc");
            press("N", "BagMain", false, false, "kb.speak.itemDesc");
            press("F1", "StoryMenu", false, false, "kb.ui.help");
            press("F1", "World", false, false, null);
            press("F1", "ConfirmPage", false, false, null);
            press("F2", "ConfirmPage", false, false, null);
            press("F3", "ConfirmPage", false, false, null);
            press("F2", "World", false, false, "kb.menu.story");
            press("F3", "World", false, false, "kb.menu.settings");
            press("Apostrophe", "World", false, false, "kb.route.face");
            press("LeftBracket", "World", false, false, "kb.route.walk");
            press("LeftBracket", "StoryMenu", false, false, null);
            press("Comma", "World", false, false, "kb.lock.partNext");
            press("Period", "World", false, false, "kb.route.ground");
            press("Slash", "World", false, false, "kb.route.nearby");
            press("Slash", "World", true, false, null);
            press("Slash", "ModSettings", true, false, null);
            press("RightBracket", "World", false, false, "kb.speak.nextnode");
            press("Backslash", "World", false, false, "kb.speak.heading");
            press("Backslash", "World", true, false, "kb.speak.coords");
            press("Backslash", "World", false, true, "kb.beacon.toggle");
            press("Backslash", "World", true, true, null);
        }
        finally { core.GetMethod("Stop", flags).Invoke(null, null); }
    }

    // Only change this probe's in-memory fixture. Never load or save a player profile.
    private static void CheckKeyboardUpgrade(Assembly assembly)
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        var config = assembly.GetType("WkAccess.A11yMod.WkConfig", true).GetField("_values", flags);
        var core = assembly.GetType("WkAccess.A11yMod.ModBindingCore", true);
        var reload = core.GetMethod("Reload", flags);
        var get = core.GetMethod("GetLabel", flags);
        Func<string, string> label = id => (string)get.Invoke(null, new object[] { id, false });
        var previous = config.GetValue(null);
        var profile = new System.Collections.Generic.Dictionary<string, object>
        {
            { "key.kb.scan.interact", "LeftBracket" },
            { "key.kb.route.face", "" },
            { "key.kb.speak.itemDesc", "N" },
            { "key.kb.menu.history", "F1" }
        };
        try
        {
            config.SetValue(null, profile);
            reload.Invoke(null, null);
            if (label("kb.scan.interact") == null || label("kb.route.walk") != null ||
                label("kb.route.face") != null || label("kb.speak.itemDesc") == null ||
                label("kb.route.details") == null || label("kb.ui.help") != null ||
                label("kb.menu.history") == null || profile.Count != 4)
                throw new InvalidDataException("Imported keyboard overrides lost priority or affected a separate context");
        }
        finally
        {
            config.SetValue(null, previous);
            reload.Invoke(null, null);
        }
        if (label("kb.route.walk") == null || label("kb.route.face") == null ||
            label("kb.ui.help") == null || label("kb.menu.history") != null)
            throw new InvalidDataException("Clearing the temporary profile did not restore defaults");
    }

    private static void Check(string mode)
    {
        // Load only managed metadata. The resolver must remain absent for the Cecil rewrite.
        var assembly = Open(mode == "Develop");
        AppDomain.CurrentDomain.AssemblyResolve += Resolve;
        var loader = Assembly.LoadFrom(Path.Combine(Loader, "CSharpModBase.dll"));
        var contract = loader.GetType("CSharpModBase.ICSharpMod", true);
        var types = assembly.GetTypes();
        var entry = types.Single(t => !t.IsAbstract && contract.IsAssignableFrom(t));
        foreach (string removed in new[] { "WkAccess.A11yMod.KeyCapture", "WkAccess.A11yMod.AutoPath",
            "WkAccess.BM.Navigation.StoryData", "WkAccess.BM.UI.QuickItemSelectAnnouncer" })
            if (assembly.GetType(removed) != null) throw new InvalidDataException("Unexpected legacy class " + removed);
        CheckBindings(assembly);
        if (entry.FullName != "WkAccess.WkAccess" || !entry.IsPublic || entry.GetConstructor(Type.EmptyTypes) == null)
            throw new InvalidOperationException("Unexpected mod entry: " + entry.FullName);
        var methods = entry.GetInterfaceMap(contract).TargetMethods;
        foreach (string name in new[] { "Init", "DeInit", "get_Name", "get_Version" })
        {
            var method = methods.Single(m => m.Name == name);
            var expected = name.StartsWith("get_", StringComparison.Ordinal) ? typeof(string) : typeof(void);
            if (!method.IsPublic || method.IsStatic || method.ReturnType != expected ||
                method.GetParameters().Length != 0 || method.GetMethodBody() == null)
                throw new MissingMethodException(entry.FullName, name);
        }
        var info = assembly.GetType("WkAccess.BuildInfo", true);
        var version = Constant(info, "ModVersion");
        if (Constant(info, "ModName") != "WkAccess" || string.IsNullOrWhiteSpace(version))
            throw new InvalidOperationException("Invalid BuildInfo");

        var refs = assembly.GetReferencedAssemblies();
        if (refs.Any(r => r.Name.StartsWith("WkAccess.", StringComparison.Ordinal)))
            throw new InvalidOperationException("Unexpected second WkAccess assembly");
        int resolved = 0;
        foreach (var reference in refs)
        {
            if (reference.Name == "mscorlib" || reference.Name == "System" ||
                reference.Name.StartsWith("System.", StringComparison.Ordinal)) continue;
            var dependency = Assembly.Load(reference);
            if (reference.Name.StartsWith("NAudio.", StringComparison.Ordinal) &&
                !string.Equals(dependency.Location, Path.Combine(Mod, reference.Name + ".dll"), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Audio assembly not resolved from the mod directory: " + reference);
            resolved++;
        }

        string[] names = assembly.GetManifestResourceNames();
        foreach (var suffix in new[] { "zh-CN.json", "story-21393610.tsv", "transfers-21393610.tsv",
            "collection-facts-21393610.tsv", "collection-sources-21393610.tsv", "terrain-meshes-21393610.tsv" })
        {
            using (var resource = assembly.GetManifestResourceStream("WkAccess." + suffix))
                if (resource == null || resource.Length == 0) throw new InvalidDataException("Missing resource " + suffix);
        }
        CheckMenus(assembly);
        CheckExploration(assembly);
        CheckGameBindings(assembly);
        CheckRewards(assembly);
        CheckDodge(assembly);
        CheckStop(assembly);
        Console.WriteLine("{0}: {1} v{2}, ICSharpMod {3}, {4} types, {5} managed dependencies, {6} resources; no activation",
            mode, entry.FullName, version, loader.GetName().Version, types.Length, resolved, names.Length);
    }

    // Exercise shutdown last. No engine or native pointers exist in this process.
    private static void CheckStop(Assembly assembly)
    {
        const BindingFlags stat = BindingFlags.NonPublic | BindingFlags.Static;
        const BindingFlags inst = BindingFlags.NonPublic | BindingFlags.Instance;
        var monitor = assembly.GetType("WkAccess.BM.SceneMonitor", true);
        var frame = assembly.GetType("WkAccess.A11yMod.GameFrameTick", true);
        var events = monitor.GetField("_events", stat).FieldType;
        var settings = assembly.GetType("WkAccess.A11yMod.NativeGamepadSettings", true);
        var ui = settings.GetField("_view", stat).FieldType.Assembly;
        var keyboard = ui.GetType("B1UI.GSUI.VISettingKeyboard", true);
        var settingsPage = ui.GetType("B1UI.GSUI.UISetting", true);
        if (keyboard.GetMethod("AsTopping", Type.EmptyTypes) == null ||
            settingsPage.GetMethod("DoUIAsTopingImpl", inst | BindingFlags.DeclaredOnly) == null ||
            settingsPage.GetMethod("OnUITempHide", inst | BindingFlags.DeclaredOnly) == null ||
            settingsPage.GetMethod("OnUIPageDestructImpl", inst | BindingFlags.DeclaredOnly) == null ||
            settingsPage.GetField("SettingInput", inst) == null)
            throw new InvalidOperationException("Settings show or teardown hook changed");
        var dispose = events.GetField("Evt_PostPlayerInputDispose");
        var game = events.Assembly.GetType("b1.BGWGameInstanceCS", true);
        var stop = game.GetMethod("ReceiveShutdown_Implementation", inst | BindingFlags.DeclaredOnly,
            null, Type.EmptyTypes, null);
        if (dispose == null || dispose.FieldType.GetMethod("Invoke").GetParameters().Length != 0 ||
            stop == null || stop.ReturnType != typeof(void) || monitor.GetField("_fallbackTimer", stat) != null)
            throw new InvalidOperationException("Controller disposal or game shutdown contract changed");
        var barrier = monitor.GetField("Load", stat).GetValue(null);
        var gate = barrier.GetType();
        Action boot = () => monitor.GetMethod("PrepareBoot", stat).Invoke(null, null);
        Action ready = () => monitor.GetMethod("ModInitialized", stat).Invoke(null, null);
        Action shutdown = () => assembly.GetType("WkAccess.A11yMod.Patches.GameInstanceShutdownPatch", true)
            .GetMethod("Prefix", stat).Invoke(null, null);
        Func<long, bool> due = now => (bool)monitor.GetMethod("MaintenanceDue", stat).Invoke(null, new object[] { now });
        Func<int> generation = () => (int)gate.GetProperty("Generation", inst).GetValue(barrier);
        try
        {
            boot();
            if (due(5000)) throw new InvalidOperationException("Startup ran maintenance");
            var entries = (System.Collections.IList)frame.GetField("_entries", stat).GetValue(null);
            int before = entries.Count;
            foreach (var pair in new[] { "CombatTracker 3000", "SkillCdMonitor 1000" })
            {
                var spec = pair.Split(' ');
                var feature = assembly.GetType("WkAccess.BM.Battle." + spec[0], true);
                feature.GetMethod("TryInit").Invoke(null, null);
                feature.GetMethod("TryInit").Invoke(null, null);
                if (entries.Count != before + 1 ||
                    (int)entries[before].GetType().GetField("IntervalMs").GetValue(entries[before]) != int.Parse(spec[1]))
                    throw new InvalidOperationException("Duplicate or missing frame entry " + spec[0]);
                feature.GetMethod("Stop").Invoke(null, null);
                if (entries.Count != before) throw new InvalidOperationException("Frame entry retained " + spec[0]);
            }
            ready();
            if (!due(9000) || due(9000) || due(10999) || !due(11000))
                throw new InvalidOperationException("Wrong maintenance interval");
            gate.GetMethod("Reset", inst).Invoke(barrier, null);
            Action delayed = () => { throw new InvalidOperationException("Late callback during shutdown"); };
            frame.GetMethod("Once").Invoke(null, new object[] { "old page", 500, delayed });
            if (entries.Count != before + 1) throw new InvalidOperationException("Expected delayed page callback");
            shutdown();
            int stopped = generation();
            shutdown();
            ready();
            if (entries.Count != before || generation() != stopped || due(15000) || !(bool)monitor.GetProperty("LoadingLocked", stat).GetValue(null) ||
                (bool)monitor.GetField("_modReady", stat).GetValue(null) || frame.GetField("_session", stat).GetValue(null) != null)
                throw new InvalidOperationException("Old lifecycle resumed during shutdown");
            boot();
            ready();
            if (!due(1)) throw new InvalidOperationException("New lifecycle inherited old maintenance");
        }
        finally
        {
            boot();
            gate.GetMethod("Reset", inst).Invoke(barrier, null);
        }
        Console.WriteLine("Frame maintenance, controller disposal, shutdown and restart isolation passed.");
        Console.WriteLine("Native settings show/teardown, delayed callbacks and combat frame ownership passed.");
    }

    private static void CheckConfirmTravel(Assembly assembly, Type monitor)
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
        var dialog = assembly.GetType("WkAccess.BM.UI.ConfirmSpeaker", true);
        var pages = assembly.GetType("WkAccess.BM.GameState", true);
        var active = monitor.GetMethod("OnEvtUIActived", flags);
        var release = monitor.GetMethod("ReleasePageInput", flags);
        var handling = dialog.GetField("_handling", flags);
        var owner = dialog.GetField("_boundPageId", flags);
        var ticket = dialog.GetField("_watchTicket", flags);
        var binding = dialog.GetField("_binding", flags);
        var built = dialog.GetMethod("NotifyPageBuilt", flags);
        var deferred = dialog.GetField("_checkAfterLoading", flags);
        var blank = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(
            built.GetParameters()[0].ParameterType.Assembly.GetType("B1UI.GSUI.UIConfirm", true));
        deferred.SetValue(null, false);
        built.Invoke(null, new[] { blank });
        dialog.GetMethod("Tick", flags).Invoke(null, null);
        if (!(bool)deferred.GetValue(null) || (bool)handling.GetValue(null) ||
            binding.GetValue(null) != null || ticket.GetValue(null) != null ||
            (bool)dialog.GetField("_announced", flags).GetValue(null))
            throw new InvalidOperationException("Confirm constructed during loading was not deferred");
        foreach (int id in new[] { 27, 28, 86, 97 })
        {
            // Travel can start before UIConfirm requests BackLayer. No close is guaranteed.
            active.Invoke(null, new object[] { id, true });
            owner.SetValue(null, id);
            handling.SetValue(null, true);
            ticket.SetValue(null, new object());
            binding.SetValue(null, new object());
            release.Invoke(null, null);
            if ((bool)handling.GetValue(null) || (int)owner.GetValue(null) != -1 ||
                ticket.GetValue(null) != null || binding.GetValue(null) != null ||
                (bool)pages.GetMethod("IsPageOpen", flags).Invoke(null, new object[] { id }))
                throw new InvalidOperationException("Confirm survived map change: " + id);

            // A different dialog closing during loading must not dismiss the new one.
            active.Invoke(null, new object[] { id, true });
            owner.SetValue(null, id);
            handling.SetValue(null, true);
            active.Invoke(null, new object[] { id == 27 ? 28 : 27, false });
            if (!(bool)handling.GetValue(null)) throw new InvalidOperationException("Wrong dialog closed");
            active.Invoke(null, new object[] { id, false });
            if ((bool)handling.GetValue(null)) throw new InvalidOperationException("Missed close during loading");
        }
        Console.WriteLine("Confirm travel: missing close, wrong page and close under loading passed.");
    }

    private static void CheckLoading(Assembly assembly)
    {
        const BindingFlags inst = BindingFlags.NonPublic | BindingFlags.Instance;
        var type = assembly.GetType("WkAccess.BM.LoadBarrier", true);
        var gate = Activator.CreateInstance(type, true);
        Func<bool> begin = () => (bool)type.GetMethod("Begin", inst).Invoke(gate, null);
        Func<int> epoch = () => (int)type.GetProperty("Generation", inst).GetValue(gate);
        Action<string, bool> set = (name, value) => type.GetMethod(name, inst).Invoke(gate, new object[] { value });
        Func<int, bool, bool, object, object, bool> accept = (e, ready, menu, w, p) =>
            (bool)type.GetMethod("Accept", inst).Invoke(gate, new object[] { e, ready, menu, w, p });
        object world = new object(), pawn = new object(), other = new object();
        if (!begin() || accept(epoch(), false, true, null, null))
            throw new InvalidOperationException("Cold boot released before the mod");
        set("Screen", true);
        set("Pause", true);
        set("Pause", false);
        if (accept(epoch(), true, true, null, null))
            throw new InvalidOperationException("Resume released an open loading screen");
        set("Screen", false);
        if (!accept(epoch(), true, true, null, null) || !begin())
            throw new InvalidOperationException("Menu needs no pawn");
        set("Pause", true);
        set("Screen", true);
        set("Screen", false);
        if (accept(epoch(), true, true, null, null))
            throw new InvalidOperationException("Screen close released a paused game");
        set("Pause", false);
        int old = epoch();
        if (accept(old, true, false, world, null) || accept(old, true, false, world, pawn) ||
            begin() || accept(old, true, true, null, null) || accept(epoch(), true, false, world, pawn) ||
            accept(epoch(), true, false, world, other) || accept(epoch(), true, false, other, other) ||
            accept(epoch(), false, false, other, other) || accept(epoch(), true, false, other, other) ||
            !accept(epoch(), true, false, other, other) || accept(epoch(), true, false, other, other))
            throw new InvalidOperationException("Invalid, stale, interrupted or duplicate handover");
        const BindingFlags stat = BindingFlags.NonPublic | BindingFlags.Static;
        var monitor = assembly.GetType("WkAccess.BM.SceneMonitor", true);
        var frame = assembly.GetType("WkAccess.A11yMod.GameFrameTick", true);
        var input = assembly.GetType("WkAccess.A11yMod.BindingInput", true);
        var entries = (System.Collections.IList)frame.GetField("_entries", stat).GetValue(null);
        int before = entries.Count;
        Action callback = () => { throw new InvalidOperationException("Stale input dispatched"); };
        object[] args = { "test", 100, callback };
        frame.GetMethod("Once").Invoke(null, args);
        if (entries.Count != before + 1) throw new InvalidOperationException("Missing delayed callback");
        monitor.GetMethod("PrepareBoot", stat).Invoke(null, null);
        try
        {
            if (!(bool)input.GetProperty("Loading", stat).GetValue(null))
                throw new InvalidOperationException("Startup did not lock input");
            CheckConfirmTravel(assembly, monitor);
            var focus = assembly.GetType("WkAccess.A11yMod.Patches.H_FocusEnter", true);
            var pending = focus.GetField("_pending", stat);
            var tab = assembly.GetType("WkAccess.BM.UI.BagTabAnnouncer", true);
            var sub = assembly.GetType("WkAccess.BM.UI.BagSubTabAnnouncer", true);
            var page = sub.GetField("_page", stat);
            var opened = tab.GetField("_bagWasOpen", stat);
            assembly.GetType("WkAccess.A11yMod.Features.Page.PageComposition", true)
                .GetMethod("Install", stat).Invoke(null, null);
            page.SetValue(null, new object());
            opened.SetValue(null, true);
            focus.GetMethod("Postfix", stat).Invoke(null, new object[] { null });
            focus.GetMethod("Resume", stat).Invoke(null, null);
            if (!(bool)pending.GetValue(null))
                throw new InvalidOperationException("Focus recovered before handoff");
            monitor.GetMethod("ReleasePageInput", stat).Invoke(null, null);
            if (page.GetValue(null) != null || (bool)opened.GetValue(null) || (bool)pending.GetValue(null))
                throw new InvalidOperationException("UI state survived a second load");
            Console.WriteLine("Loading guards, deferred focus and inventory reset passed.");
            frame.GetMethod("CancelTransient", stat).Invoke(null, null);
            frame.GetMethod("Once").Invoke(null, args);
            frame.GetMethod("RegisterWindow").Invoke(null, new object[] { "test", 50, 900, callback });
            var keep = frame.GetMethod("Register").Invoke(null, args);
            if (entries.Count != before + 1 || !entries.Contains(keep))
                throw new InvalidOperationException("Transient callback or lost permanent registration");
            frame.GetMethod("Unregister").Invoke(null, new[] { keep });
        }
        finally { type.GetMethod("Reset", inst).Invoke(monitor.GetField("Load", stat).GetValue(null), null); }
        Console.WriteLine("Loading barrier: boot, pause, screen, title, generation, stable world and pawn passed.");
        Console.WriteLine("Loading input and transient callback isolation passed.");
    }

    // The SDK in this isolated process has no engine. Only run the frame
    // callback in states where it must not queue or call native code.
    private static void CheckExploration(Assembly assembly)
    {
        CheckLoading(assembly);
        if (assembly.GetReferencedAssemblies().Any(r => r.Name == "System.Runtime.Serialization"))
            throw new InvalidDataException("The game cannot initialize dataContractSerializer.");
        const BindingFlags stat = BindingFlags.NonPublic | BindingFlags.Static;
        const BindingFlags inst = BindingFlags.NonPublic | BindingFlags.Instance;
        var catalog = assembly.GetType("WkAccess.Integration.Catalog", true);
        var labels = (System.Collections.IDictionary)catalog.GetProperty("Labels", stat).GetValue(null);
        if (labels.Count < 1341 || (string)labels["route.checking"] != "正在核实路线" || !labels.Contains("story.chapter") ||
            (string)labels["story.incomplete"] != "未完成" || (string)labels["story.complete"] != "已完成" ||
            !labels.Contains("progress.unknown") || !labels.Contains("collect.noArea") ||
            labels.Contains("collect.filterAction") || labels.Contains("story.scope.full"))
            throw new InvalidDataException("Embedded UI and story labels unavailable.");
        var journey = assembly.GetType("WkAccess.Integration.Journey", true);
        journey.GetMethod("Start", stat).Invoke(null, new object[] { Mod });
        foreach (var field in new[] { "_frame", "_session", "_context", "_audio", "_atlas" })
            if (journey.GetField(field, stat).GetValue(null) == null)
                throw new InvalidOperationException("Journey.Start failed at " + field);
        var session = journey.GetField("_session", stat).GetValue(null);
        // The game SDK in this isolated process has no engine thread or world.
        // Before InGame the navigation callback must not even queue a UE operation.
        var scene = assembly.GetType("WkAccess.BM.GameState", true).GetField("_currentScene", stat);
        var previous = scene.GetValue(null);
        var tick = journey.GetMethod("Frame", stat);
        try
        {
            foreach (var phase in new[] { "Unknown", "Startup", "Loading", "LogIn", "MainMenu", "InGame" })
            {
                scene.SetValue(null, Enum.Parse(scene.FieldType, phase));
                tick.Invoke(null, null);
                if (journey.GetField("_queuedFrame", stat).GetValue(null) != null ||
                    (bool)journey.GetField("_hadWorld", stat).GetValue(null) ||
                    (bool)session.GetType().GetField("_live", inst).GetValue(session))
                    throw new InvalidOperationException("Navigation ran during " + phase);
            }
            var marker = journey.GetField("_hadWorld", stat);
            marker.SetValue(null, true);
            scene.SetValue(null, Enum.Parse(scene.FieldType, "Loading"));
            var travel = journey.GetMethod("Travel", stat);
            travel.Invoke(null, new object[] { true });
            tick.Invoke(null, null);
            travel.Invoke(null, new object[] { false });
            tick.Invoke(null, null);
            if (!(bool)marker.GetValue(null) || journey.GetField("_queuedFrame", stat).GetValue(null) != null)
                throw new InvalidOperationException("Loading consumed the previous scene");
            marker.SetValue(null, false);
        }
        finally { scene.SetValue(null, previous); }
        Console.WriteLine("Navigation idle in six pre-world scenes.");
        if (session.GetType().GetField("_map", inst).GetValue(session) == null)
            throw new InvalidDataException("Missing navigation surface");
        var audio = journey.GetField("_audio", stat).GetValue(null);
        if (((System.Collections.IDictionary)audio.GetType().GetField("_clips", inst).GetValue(audio)).Count != 4)
            throw new InvalidDataException("Missing route sound");
        var context = journey.GetField("_context", stat).GetValue(null);
        var stations = context.GetType().GetField("Stations", inst).GetValue(context);
        stations.GetType().GetMethod("Ready").Invoke(stations, new object[] { 1L });
        var menuType = assembly.GetType("WkAccess.Integration.StationMenu", true);
        var menu = menuType.GetConstructors(inst).Single().Invoke(new object[] {
            stations, null, null, new Func<object>(() => null), null, new Action(() => { }) });
        if ((string)menuType.GetProperty("Current", inst).GetValue(menu) != "剧情站点")
            throw new InvalidDataException("Cannot enter F2.");
        var handle = menuType.GetMethod("Handle", inst);
        var action = handle.GetParameters()[0].ParameterType;
        foreach (var page in new[] { "剧情站点", "收集目录", "画卷图说" })
        {
            if ((string)menuType.GetProperty("Current", inst).GetValue(menu) != page)
                throw new InvalidDataException("Unexpected F2 section " + page);
            Func<string, string> read = operation =>
            {
                var args = new object[] { Enum.Parse(action, operation), false };
                string speech = (string)handle.Invoke(menu, args);
                if ((bool)args[1] || string.IsNullOrWhiteSpace(speech))
                    throw new InvalidDataException("F2 " + page + ": " + operation);
                return speech;
            };
            string first = read("Confirm");
            if (page != "画卷图说" && (!first.StartsWith("未完成", StringComparison.Ordinal) ||
                !first.Contains("状态未知") || !read("Next").StartsWith("已完成", StringComparison.Ordinal) ||
                read("Next") != first))
                throw new InvalidDataException("Unexpected F2 status picker in " + page);
            if (read("Back") != page)
                throw new InvalidDataException("F2 did not restore section " + page);
            read("Next");
        }
        Console.WriteLine("Exploration started: {0} labels, map, atlas, navigation frame and 4 route sounds.", labels.Count);
    }

    private static void CheckGameBindings(Assembly mod)
    {
        const BindingFlags stat = BindingFlags.NonPublic | BindingFlags.Static;
        string[] bindings = {
            "A11yMod.NativeUI.PresentationPages Words",
            "Exploration.TerrainReader Region MapLayer",
            "Exploration.AtlasReader AreaConfig AreaDesc AtlasConfig",
            "Exploration.WorldTargetReaderData Shrine Group Enemy Unit LockRule Destruction Parkour",
            "Exploration.ShrineJourney Transfer Effect Data SelectShrine",
            "Exploration.NativeActionPermission Move Interact"
        };
        int count = 0;
        foreach (string binding in bindings)
        {
            string[] fields = binding.Split(' ');
            Type type = mod.GetType("WkAccess." + fields[0], true);
            foreach (string name in fields.Skip(1))
            {
                var field = type.GetField(name, stat);
                if (field == null || field.GetValue(null) == null) throw new MissingMemberException(type.FullName, name);
                count++;
            }
        }
        Console.WriteLine("F2 story menu and {0} UI, navigation and map bindings ready.", count);
    }

    // Exercise the supplied assembly in this isolated desktop process. No game
    // instance is created and no game input, combat or movement method is called.
    private static void CheckDodge(Assembly mod)
    {
        using (var stream = mod.GetManifestResourceStream("WkAccess.PerfectDodgeV2.4.dll"))
        using (var hash = System.Security.Cryptography.SHA256.Create())
            if (stream == null || BitConverter.ToString(hash.ComputeHash(stream)).Replace("-", "") !=
                "C7E097E91AF935F236DEBEFC7C5C97E26C4E5F33F611801409B16AB5F9D48666")
                throw new InvalidDataException("PerfectDodgeV2.4 payload changed");
        if (mod.GetType("WkAccess.A11yMod.Assist.LiveDodgeWindow") != null)
            throw new InvalidDataException("Old dodge controller is present");
        var type = mod.GetType("WkAccess.A11yMod.Assist.PerfectDodge", true);
        const BindingFlags stat = BindingFlags.NonPublic | BindingFlags.Static;
        const BindingFlags inst = BindingFlags.NonPublic | BindingFlags.Instance;
        var original = (Type)type.GetMethod("LoadModule", stat).Invoke(null, null);
        Func<string, object> read = name => original.GetField(name).GetValue(null);
        var active = type.GetField("_hooks", inst);
        var harmony = active.FieldType;
        string owner = (string)type.GetField("Owner", stat).GetRawConstantValue();
        var any = harmony.GetMethod("HasAnyPatches", new[] { typeof(string) });
        using (var bridge = (IDisposable)Activator.CreateInstance(type, true))
        {
            var prepare = type.GetMethod("Prepare", inst);
            prepare.Invoke(bridge, null);
            var installed = active.GetValue(bridge);
            if (installed == null || (bool)read("IsInGame") || (bool)read("AutoDodgeOnAttack"))
                throw new InvalidDataException("Dodge active during preload");
            for (int round = 0; round < 2; round++)
            {
                prepare.Invoke(bridge, null);
                var refresh = type.GetMethod("Refresh", inst);
                refresh.Invoke(bridge, null);
                var before = active.GetValue(bridge);
                refresh.Invoke(bridge, null);
                if (!object.ReferenceEquals(before, installed) || !object.ReferenceEquals(before, active.GetValue(bridge)))
                    throw new InvalidDataException("Repeated dodge refresh");
                var methods = ((System.Collections.IEnumerable)harmony.GetMethod("GetPatchedMethods")
                    .Invoke(before, null)).Cast<MethodBase>().Select(m => m.Name).OrderBy(n => n).ToArray();
                var expected = new[] { "get_PreciseDodgeTolerantTimeSeconds", "InPreciseDodgeWindow",
                    "InputActionTrigger", "OnHandleNormalDamageEffect", "Invoke" };
                if (!methods.SequenceEqual(expected.OrderBy(n => n)) || !(bool)read("AutoDodgeOnAttack") ||
                    (bool)read("EnableHotkey") || (int)read("HotkeyVirtualKey") != 0 ||
                    (bool)read("AlwaysPerfectDodge") || !(bool)read("ExcludeForwardDodge") ||
                    (float)read("ExtendedWindowSeconds") != 1f)
                    throw new InvalidDataException("Unexpected patch or toggle state");
                if (!(bool)read("IsInGame") || !(bool)read("AutoDodgeOnAttack"))
                    throw new InvalidDataException("Dodge activation failed");
                original.GetField("IsHitPending").SetValue(null, true);
                type.GetMethod("Clear", inst).Invoke(bridge, null);
                if (!(bool)any.Invoke(null, new object[] { owner }) || (bool)read("IsInGame") ||
                    (bool)read("AutoDodgeOnAttack") || (bool)read("IsHitPending"))
                    throw new InvalidDataException("Dodge remounted or active during loading");
            }
        }
        if ((bool)any.Invoke(null, new object[] { owner }))
            throw new InvalidDataException("Dodge hooks left after unload");
        Console.WriteLine("PerfectDodge 2.4: 5 gameplay hooks, no tick patch, 2 enable/disable cycles passed.");
    }

    // Exercise the release implementation with the local game's protobuf types,
    // without creating a player, patching methods or granting inventory.
    private static void CheckRewards(Assembly assembly)
    {
        var reward = assembly.GetType("WkAccess.A11yMod.Assist.GameRewards", true);
        var method = reward.GetMethod("Guaranteed", BindingFlags.Static | BindingFlags.NonPublic);
        var ruleType = method.ReturnType;
        var itemType = ruleType.Assembly.GetType("ResB1.DropItemOne", true);
        var rpc = reward.GetMethod("Begin", BindingFlags.Static | BindingFlags.NonPublic)
            .GetParameters()[0].ParameterType;
        var drop = rpc.Assembly.GetType("b1.DropUtil", true);
        foreach (string spec in new[] { "HandleBagDropUnitAwardReq 3", "HandleBagDropCollectionAwardReq 3",
            "HandleBagCommDropReq 3", "AppendBuffAdditionDrop 2", "CalcRandonAwardList 2" })
        {
            var parts = spec.Split(' ');
            var owner = parts[0] == "CalcRandonAwardList" ? drop : rpc;
            var target = owner.GetMethod(parts[0], BindingFlags.Public | BindingFlags.NonPublic |
                BindingFlags.Static | BindingFlags.Instance);
            if (target == null || target.GetParameters().Length != int.Parse(parts[1]))
                throw new MissingMethodException(owner.FullName, parts[0]);
        }

        string path = Environment.GetEnvironmentVariable("WK_TEST_DROP_ROWS");
        var lines = string.IsNullOrEmpty(path) ? new[] { "8101\t6012\t3\t500\t500\t1\t1",
            "952042\t3003\t0\t10000\t500\t1\t1" } : File.ReadAllLines(path);
        if (!string.IsNullOrEmpty(path) && lines.Length != 48) throw new InvalidDataException("Drop table incomplete");
        foreach (var line in lines)
        {
            var row = line.Split('\t').Select(int.Parse).ToArray();
            var input = Activator.CreateInstance(ruleType);
            var item = Activator.CreateInstance(itemType);
            ruleType.GetProperty("DropId").SetValue(input, row[0]);
            itemType.GetProperty("ItemId").SetValue(item, row[1]);
            var roll = ruleType.GetProperty("RollType");
            roll.SetValue(input, Enum.ToObject(roll.PropertyType, row[2]));
            ruleType.GetProperty("GroupDropRate").SetValue(input, row[3]);
            itemType.GetProperty("Rate").SetValue(item, row[4]);
            itemType.GetProperty("MinNum").SetValue(item, row[5]);
            itemType.GetProperty("MaxNum").SetValue(item, row[6]);
            var items = ruleType.GetProperty("RandDrop");
            var original = (System.Collections.IList)items.GetValue(input);
            original.Add(item);
            var copy = method.Invoke(null, new[] { input });
            if (copy == null || (int)ruleType.GetProperty("GroupDropRate").GetValue(copy) != 10000 ||
                (int)itemType.GetProperty("Rate").GetValue(((System.Collections.IList)items.GetValue(copy))[0]) != 10000 ||
                (int)ruleType.GetProperty("GroupDropRate").GetValue(input) != row[3] ||
                (int)itemType.GetProperty("Rate").GetValue(item) != row[4])
                throw new InvalidDataException("Unverified rare drop " + row[0]);
            original.Add(item);
            if (method.Invoke(null, new[] { input }) != null) throw new InvalidDataException("Modified mixed pool");
        }
        Console.WriteLine("Rewards: 5 methods, {0} native rolls, original and mixed pools preserved.", lines.Length);
    }

    public static int Main(string[] args)
    {
        try
        {
            if ((args.Length != 2 && args.Length != 3) || (args[0] != "Develop" && args[0] != "Direct"))
                throw new ArgumentException("Expected Direct or Develop plus the game SDK directory");
            sdk = Path.GetFullPath(args[1]);
            gameBinary = args.Length == 3 ? Path.GetFullPath(args[2]) : null;
            Check(args[0]);
            return 0;
        }
        catch (Exception ex)
        {
            var failure = ex.GetBaseException();
            Console.Error.WriteLine(failure);
            var types = failure as ReflectionTypeLoadException;
            if (types != null)
                foreach (string message in types.LoaderExceptions.Select(e => e.Message).Distinct())
                    Console.Error.WriteLine(message);
            return 1;
        }
    }
}
