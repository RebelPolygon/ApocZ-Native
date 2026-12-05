using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;

namespace ApocZ.Installer;

/// <summary>
/// Rewrites the game's Xbox 360 (.NET Compact Framework + XNA 4.0) assemblies so they run on
/// modern .NET with FNA. Works on the user's own copy at install time; nothing of the game is
/// stored in this project.
/// </summary>
public sealed partial class Relinker
{
    // Public key token of the desktop .NET Framework BCL ("b77a5c561934e089").
    static readonly byte[] EcmaToken = [0xb7, 0x7a, 0x5c, 0x56, 0x19, 0x34, 0xe0, 0x89];
    static readonly HashSet<string> BclAssemblies = ["mscorlib", "System", "System.Core", "System.Xml", "System.Xml.Linq"];

    readonly string _runtimeDir;   // where FNA.dll, ApocZ.Net.dll and ApocZ.Compat.dll live
    readonly Action<string> _log;
    readonly ModuleDefinition _fna, _net, _compat;
    readonly DefaultAssemblyResolver _resolver = new();

    public Relinker(string runtimeDir, Action<string> log)
    {
        _runtimeDir = runtimeDir;
        _log = log;
        _resolver.AddSearchDirectory(runtimeDir);
        _resolver.AddSearchDirectory(Path.GetDirectoryName(typeof(object).Assembly.Location)!);
        var rp = new ReaderParameters { AssemblyResolver = _resolver };
        _fna = ModuleDefinition.ReadModule(Path.Combine(runtimeDir, "FNA.dll"), rp);
        _net = ModuleDefinition.ReadModule(Path.Combine(runtimeDir, "ApocZ.Net.dll"), rp);
        _compat = ModuleDefinition.ReadModule(Path.Combine(runtimeDir, "ApocZ.Compat.dll"), rp);
    }

    /// <summary>Relinks every .exe/.dll in <paramref name="inputDir"/> into <paramref name="outputDir"/>.
    /// Returns the number of references that still don't resolve (0 = clean).</summary>
    public int RelinkAll(string inputDir, string outputDir)
    {
        Directory.CreateDirectory(outputDir);
        _resolver.AddSearchDirectory(outputDir);
        _resolver.AddSearchDirectory(inputDir);   // the game's own assemblies, before each is relinked (e.g. to tell structs)
        var inputs = Directory.EnumerateFiles(inputDir)
            .Where(f => f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .ToList();

        foreach (var file in inputs)
        {
            using var module = ModuleDefinition.ReadModule(file, new ReaderParameters { AssemblyResolver = _resolver });
            Relink(module);
            module.Write(Path.Combine(outputDir, Path.GetFileName(file)));
        }

        int unresolved = 0;
        foreach (var file in inputs)
        {
            using var module = ModuleDefinition.ReadModule(Path.Combine(outputDir, Path.GetFileName(file)),
                                                           new ReaderParameters { AssemblyResolver = _resolver });
            unresolved += Verify(module);
        }
        // The resolver keeps the assemblies it loaded open; Windows can't delete open files, and the installer deletes
        // its temporary folder (which holds the game's original assemblies) next.
        _resolver.Dispose();
        return unresolved;
    }

    void Relink(ModuleDefinition module)
    {
        _log($"Relinking {module.Name}");
        module.RuntimeVersion = "v4.0.30319";
        module.Attributes = ModuleAttributes.ILOnly;
        module.Architecture = TargetArchitecture.I386; // with ILOnly and no 32BITREQUIRED this is AnyCPU
        module.Assembly.Name.PublicKey = [];
        module.Assembly.Name.HasPublicKey = false;

        RetargetReferences(module);
        PatchCalls(module);
        PatchBigEndianReaders(module);
        PatchGameCreatedHook(module);
        PatchErrorScreenHook(module);
        PatchEndDraw(module);
        PatchMenuWaits(module);
        PatchPlayerLoaded(module);
        PatchPlayerInput(module);
        PatchPauseBackgrounds(module);
        PatchMouseMenus(module);
        PatchCharacterScreen(module);
        PatchShadowFrustum(module);
        PatchShadows(module);      // Relinker.Shadows.cs
        PatchMenuPose(module);
        PatchSettingsEntries(module);
        PatchTents(module);
        PatchTentDeploy(module);
        PatchTentMigration(module); // Relinker.TentMigration.cs
        PatchMultiplayerLabel(module);
        PatchJoinDownload(module);
        PatchRemoteMotion(module);
        PatchAddressEntry(module);
        PatchAmmo(module);
        PatchVehicleExit(module);
        PatchPackedVectors(module);
        PatchPassengers(module);
        PatchIdleWaits(module);
        PatchFrameRate(module);    // Relinker.FrameRate.cs
        PatchResolution(module);
        PatchInterpolation(module); // Relinker.Interpolation.cs
        PatchTextureFiltering(module); // Relinker.TextureFiltering.cs
        PatchFieldOfView(module);  // Relinker.FieldOfView.cs
        PatchHud(module);          // Relinker.Hud.cs
        PatchPerformance(module);   // Relinker.Performance.cs
    }

    /// <summary>
    /// The simulation loop (LevelBaseMenu.UpdateThreadNew) and the ragdoll loop (LevelGame.UpdateThreadPhysics)
    /// spin on `continue` while they have nothing to do. Those `continue` branches are pointed at a small stub
    /// that waits (XboxThread.IdleUntil...) before re-checking the loop condition; the normal path is untouched.
    /// The ragdoll loop's wake-up is signalled where the simulation sets Ragdoll.UpdateToggle = true.
    /// </summary>
    void PatchIdleWaits(ModuleDefinition module)
    {
        var thread = _compat.GetType("ApocZ.Compat.XboxThread");
        MethodReference Compat(string name) => module.ImportReference(thread.Methods.Single(m => m.Name == name));

        var sim = module.GetType("EGEngine.LevelBaseMenu")?.Methods.SingleOrDefault(m => m.Name == "UpdateThreadNew");
        if (sim != null)
            PatchSpinLoop(sim, "UpdateThreadRunning", i => i.Operand is MethodReference { Name: "RunScheduleLevelLoad" } or FieldReference { Name: "LoadLevelScheduled" },
                Compat("IdleUntilFrameDrawn"));

        var physics = module.GetType("GameEngine.LevelGame")?.Methods.SingleOrDefault(m => m.Name == "UpdateThreadPhysics");
        if (physics != null)
            PatchSpinLoop(physics, "UpdateThreadRunning", i => i.OpCode == OpCodes.Stsfld && i.Operand is FieldReference { Name: "UpdateToggle" },
                Compat("IdleUntilSimStepped"));

        // Wake the ragdoll loop wherever the simulation requests a ragdoll step.
        foreach (var method in AllMethods(module).Where(m => m.HasBody))
        {
            var sets = method.Body.Instructions.Where(i => i.OpCode == OpCodes.Stsfld && i.Operand is FieldReference { Name: "UpdateToggle", DeclaringType.Name: "Ragdoll" }
                && i.Previous?.OpCode == OpCodes.Ldc_I4_1).ToList();
            foreach (var set in sets)
                method.Body.GetILProcessor().InsertAfter(set, Instruction.Create(OpCodes.Call, Compat("SignalSimStepped")));
            if (sets.Count > 0) _log($"  {method.DeclaringType.Name}.{method.Name}: wakes the ragdoll thread");
        }
    }

    /// <summary>In a `while (flag) { if (...) continue; ... }` loop, sends the `continue` branches that come
    /// before the first instruction matching <paramref name="bodyStart"/> through `call idle` first.</summary>
    void PatchSpinLoop(MethodDefinition method, string loopFlag, Func<Instruction, bool> bodyStart, MethodReference idle)
    {
        var body = method.Body;
        body.SimplifyMacros();
        var code = body.Instructions;
        // C# compiles `while` as: br COND; BODY...; COND: (test loopFlag ...) branch back to BODY.
        // Find that entry jump: a forward `br` whose target reads loopFlag within a few instructions.
        var entry = code.FirstOrDefault(i => i.OpCode == OpCodes.Br && i.Operand is Instruction t && code.IndexOf(t) > code.IndexOf(i)
            && code.Skip(code.IndexOf(t)).Take(4).Any(x => x.OpCode == OpCodes.Ldsfld && x.Operand is FieldReference f && f.Name == loopFlag));
        var stop = code.FirstOrDefault(bodyStart);
        if (entry == null || stop == null || code.IndexOf(stop) < code.IndexOf(entry))
        {
            _log($"  WARNING: {method.DeclaringType.Name}.{method.Name} has changed shape; it still busy-waits");
            body.OptimizeMacros();
            return;
        }
        var condStart = (Instruction)entry.Operand;
        int from = code.IndexOf(entry) + 1, to = code.IndexOf(stop);
        var continues = code.Skip(from).Take(to - from).Where(i => i.Operand == condStart && i.OpCode.FlowControl is FlowControl.Branch or FlowControl.Cond_Branch).ToList();
        if (continues.Count == 0)
        {
            _log($"  WARNING: {method.DeclaringType.Name}.{method.Name}: no idle branch found; it still busy-waits");
            body.OptimizeMacros();
            return;
        }
        // Stub just before the condition, jumped over by code that falls through into it.
        var il = body.GetILProcessor();
        var stub = il.Create(OpCodes.Call, idle);
        var skip = il.Create(OpCodes.Br, condStart);
        il.InsertBefore(condStart, skip);
        il.InsertBefore(condStart, stub);
        foreach (var c in continues) c.Operand = stub;
        body.OptimizeMacros();
        _log($"  {method.DeclaringType.Name}.{method.Name}: waits instead of spinning ({continues.Count} branch{(continues.Count == 1 ? "" : "es")})");
    }

    /// <summary>A "Settings" entry in the main menu and the pause menu: PcInput.AddSettingsEntry(this) at the end of
    /// MainMenu.SetupMenuEntries and ExploreMapMenu.SetupMenus, after the game has built its own list.</summary>
    void PatchSettingsEntries(ModuleDefinition module)
    {
        var add = module.ImportReference(_compat.GetType("ApocZ.Compat.PcInput").Methods.Single(m => m.Name == "AddSettingsEntry"));
        foreach (var (type, name) in new[] { ("EGEngine.MainMenu", "SetupMenuEntries"), ("EGEngine.ExploreMapMenu", "SetupMenus") })
        {
            var method = module.GetType(type)?.Methods.SingleOrDefault(m => m.Name == name && m.Parameters.Count == 0);
            if (method == null) continue;
            InsertBeforeReturns(method, il => [il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Call, add)]);
            _log($"  {type}.{name}: adds the Settings entry");
        }
    }

    /// <summary>Set Character's model: its animation is advanced on the update thread and drawn on the main thread
    /// from the same skin matrices. Publish a copy after each update and draw that (see ApocZ.Compat.MenuPose).</summary>
    void PatchMenuPose(ModuleDefinition module)
    {
        var update = module.GetType("EGEngine.SetCharacterMenu")?.Methods.SingleOrDefault(m => m.Name == "Update" && m.Parameters.Count == 1);
        var draw = module.GetType("EGEngine.PlayerBase")?.Methods.SingleOrDefault(m => m.Name == "DrawMenuPlayer");
        if (update == null || draw == null) return;
        var pose = _compat.GetType("ApocZ.Compat.MenuPose");
        var animUpdate = update.Body.Instructions.Where(i => i.OpCode.Code is Code.Call or Code.Callvirt
            && i.Operand is MethodReference { Name: "Update", DeclaringType.Name: "Animation" } m && m.Parameters.Count == 4).ToList();
        var reads = draw.Body.Instructions.Where(i => i.OpCode.Code is Code.Call or Code.Callvirt
            && i.Operand is MethodReference { Name: "GetSkinTransforms", DeclaringType.Name: "Animation" }).ToList();
        if (animUpdate.Count != 1 || reads.Count == 0)
        {
            _log("  WARNING: Set Character has changed shape; its model may flicker at high frame rates");
            return;
        }
        // After `playerBase.cPlayer.Update(...)`: publish playerBase.cPlayer.GetSkinTransforms(0). The Animation instance
        // is re-read the same way the call's receiver was loaded (it's `ldloc playerBase; ldfld cPlayer`).
        var call = animUpdate[0];
        var getSkin = module.ImportReference(reads[0].Operand as MethodReference);
        var receiver = FindReceiverLoad(call, 4);
        if (receiver is not { Count: > 0 })
        {
            _log("  WARNING: Set Character: couldn't find the animated player; its model may flicker at high frame rates");
            return;
        }
        var il = update.Body.GetILProcessor();
        var after = call;
        foreach (var ins in receiver.Select(r => Clone(il, r))
            .Append(il.Create(OpCodes.Ldc_I4_0)).Append(il.Create(OpCodes.Callvirt, getSkin))
            .Append(il.Create(OpCodes.Call, module.ImportReference(pose.Methods.Single(m => m.Name == "Publish")))))
        {
            il.InsertAfter(after, ins);
            after = ins;
        }
        var read = module.ImportReference(pose.Methods.Single(m => m.Name == "Read"));
        var dil = draw.Body.GetILProcessor();
        foreach (var r in reads) dil.InsertAfter(r, dil.Create(OpCodes.Call, read));
        _log($"  Set Character: model pose double-buffered between update and draw ({reads.Count} reads)");
    }

    /// <summary>The `ldloc x; ldfld cPlayer` (or ldarg/ldsfld) chain that loads the receiver of a call on cPlayer:
    /// the nearest `ldfld cPlayer` before the call and the load in front of it.</summary>
    static List<Instruction>? FindReceiverLoad(Instruction call, int args)
    {
        var field = call.Previous;
        while (field != null && !(field.OpCode.Code == Code.Ldfld && field.Operand is FieldReference { Name: "cPlayer" })) field = field.Previous;
        var owner = field?.Previous;
        if (owner == null || !(owner.OpCode.Code is Code.Ldloc or Code.Ldloc_S or Code.Ldloc_0 or Code.Ldloc_1 or Code.Ldloc_2
            or Code.Ldloc_3 or Code.Ldarg_0 or Code.Ldarg or Code.Ldarg_S)) return null;
        return [owner, field!];
    }

    static Instruction Clone(ILProcessor il, Instruction i) => i.Operand switch
    {
        null => il.Create(i.OpCode),
        VariableDefinition v => il.Create(i.OpCode, v),
        ParameterDefinition p => il.Create(i.OpCode, p),
        FieldReference f => il.Create(i.OpCode, f),
        _ => throw new NotSupportedException($"clone {i}"),
    };

    /// <summary>
    /// The sun's shadow maps put their near plane only 9375 units sunward of the player (zNear = 0.25 x the
    /// 12500-unit light distance). With a low sun, hills and trees uphill toward it are further away than
    /// that, so the near (500-unit) cascade clips them while the far cascade still has them: a sharp circle
    /// of lit ground around the player. The Xbox version very likely had the same flaw. Moving the near
    /// plane behind the light (-0.5 x 12500) keeps those occluders. Casters store distance to the light
    /// rather than projected depth, so only clipping changes; at midday the maps are identical.
    /// </summary>
    void PatchShadowFrustum(ModuleDefinition module)
    {
        var method = module.GetType("EGEngine.PlayerBase")?.Methods.SingleOrDefault(m => m.Name == "CalculateLightMatrices");
        if (method == null) return;
        var near = method.Body.Instructions.Where(i => i.OpCode == OpCodes.Ldc_R4 && (float)i.Operand == 0.25f).ToList();
        if (near.Count != 1)
        {
            _log("  WARNING: PlayerBase.CalculateLightMatrices has changed shape; the shadow fix is not applied");
            return;
        }
        near[0].Operand = -0.5f;
        _log("  PlayerBase.CalculateLightMatrices: shadow near plane moved behind the light (low-sun shadow circle)");
    }

    /// <summary>Set Character: mouse hook at the start of its Update, the player's name as its title; and
    /// the wheel on the update notes and Survival Guide pages.</summary>
    void PatchCharacterScreen(ModuleDefinition module)
    {
        var pc = _compat.GetType("ApocZ.Compat.PcInput");
        MethodReference Hook(string name) => module.ImportReference(pc.Methods.Single(m => m.Name == name));
        void CallAtStart(string type, string hook)
        {
            var update = module.GetType(type)?.Methods.SingleOrDefault(m => m.Name == "Update" && m.Parameters.Count == 1);
            if (update == null) return;
            var il = update.Body.GetILProcessor();
            var first = update.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Call, Hook(hook)));
            _log($"  {type}.Update: calls PcInput.{hook}");
        }
        CallAtStart("EGEngine.SetCharacterMenu", "SetCharacterMouse");
        CallAtStart("EGEngine.UpdateNotesMenu", "TextPageMouse");
        CallAtStart("EGEngine.SurvivalGuideMenu", "TextPageMouse");
        CallAtStart("EGEngine.OtherGamesMenu", "OtherGamesMouse");
        CallAtStart("EGEngine.XBoxLiveMenu", "MultiplayerMenu");
        var confirm = module.GetType("EGEngine.ConfirmMessage")?.Methods.SingleOrDefault(m => m.Name == "Update" && m.Parameters.Count == 1 && m.IsStatic);
        if (confirm != null)
        {
            var il = confirm.Body.GetILProcessor();
            il.InsertBefore(confirm.Body.Instructions[0], il.Create(OpCodes.Call, Hook("ConfirmMouse")));
            _log("  ConfirmMessage.Update: calls PcInput.ConfirmMouse");
        }

        var draw = module.GetType("EGEngine.SetCharacterMenu")?.Methods.SingleOrDefault(m => m.Name == "Draw" && m.Parameters.Count == 0);
        var title = draw?.Body.Instructions.FirstOrDefault(i => i.OpCode == OpCodes.Ldstr && (string)i.Operand == "Set Character");
        if (title != null)
        {
            title.OpCode = OpCodes.Call;
            title.Operand = module.ImportReference(_compat.GetType("ApocZ.Compat.NameEditor").Methods.Single(m => m.Name == "Title"));
            _log("  SetCharacterMenu.Draw: title shows the player's name");
        }
        else if (draw != null) _log("  WARNING: SetCharacterMenu.Draw has changed shape; its title is unchanged");
    }

    /// <summary>Mouse in menus: PcInput.MenuMouse(this) at the start of Menu.HandleInput, and
    /// PcInput.InventoryMouse(this, qIndex) at the start of InventoryCls.Update(eTime, qIndex, player).</summary>
    void PatchMouseMenus(ModuleDefinition module)
    {
        var pc = _compat.GetType("ApocZ.Compat.PcInput");
        var handle = module.GetType("EGEngine.Menu")?.Methods.SingleOrDefault(m => m.Name == "HandleInput" && m.Parameters.Count == 0);
        if (handle != null)
        {
            var il = handle.Body.GetILProcessor();
            var first = handle.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Call, module.ImportReference(pc.Methods.Single(m => m.Name == "MenuMouse"))));
            _log("  Menu.HandleInput: calls PcInput.MenuMouse");
        }
        var update = module.GetType("EGEngine.InventoryCls")?.Methods.SingleOrDefault(m => m.Name == "Update" && m.Parameters.Count == 3);
        if (update != null)
        {
            var il = update.Body.GetILProcessor();
            var first = update.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_2));
            il.InsertBefore(first, il.Create(OpCodes.Call, module.ImportReference(pc.Methods.Single(m => m.Name == "InventoryMouse"))));
            _log("  InventoryCls.Update: calls PcInput.InventoryMouse");
        }
    }

    /// <summary>The pause menu and its sub-menus draw a dark box and the faded title art over the title-safe
    /// area (80% of the screen). Make those two draws cover the whole view: in each menu's Draw, the safe-area
    /// reads from the `texBlack` draw through the next sprite draw use XboxViewport.FullArea instead.</summary>
    void PatchPauseBackgrounds(ModuleDefinition module)
    {
        string[] menus = ["EGEngine.ExploreMapMenu", "EGEngine.ControllerMenu", "EGEngine.AudioVideoMenu", "EGEngine.PlayersMenu"];
        foreach (var name in menus)
        {
            var draw = module.GetType(name)?.Methods.SingleOrDefault(m => m.Name == "Draw" && m.Parameters.Count == 0);
            if (draw == null) continue;
            var code = draw.Body.Instructions;
            int start = code.ToList().FindIndex(i => i.OpCode == OpCodes.Ldsfld && i.Operand is FieldReference { Name: "texBlack" });
            if (start < 0) { _log($"  WARNING: {name}.Draw has changed shape; its background stays in the safe area"); continue; }
            int draws = 0, replaced = 0;
            for (int i = start; i < code.Count && draws < 2; i++)
            {
                if (code[i].Operand is not MethodReference m) continue;
                if (m.Name == "Draw" && m.DeclaringType.Name.EndsWith("SpriteBatch")) draws++;   // the game draws through Menu.sbSpriteBatch
                else if (m.Name == "TitleSafeArea" && m.DeclaringType.FullName == "ApocZ.Compat.XboxViewport")
                {
                    code[i].Operand = module.ImportReference(_compat.GetType("ApocZ.Compat.XboxViewport").Methods.Single(x => x.Name == "FullArea"));
                    replaced++;
                }
            }
            _log($"  {name}.Draw: background covers the whole view ({replaced} reads)");
        }
    }

    /// <summary>After `UpdateInput(step, qIndex, ref yaw, ref pitch)` in PlayerBase.Update, calls
    /// PcInput.AfterPlayerInput(this, ref yaw, ref pitch): mouse look, hold-to-sprint, weapon slots.</summary>
    void PatchPlayerInput(ModuleDefinition module)
    {
        var update = module.GetType("EGEngine.PlayerBase")?.Methods.SingleOrDefault(m => m.Name == "Update" && m.Parameters.Count == 2);
        if (update == null) return;
        var call = update.Body.Instructions.SingleOrDefault(i => i.OpCode == OpCodes.Call && i.Operand is MethodReference { Name: "UpdateInput" });
        if (call?.Previous is not { OpCode.Code: Code.Ldloca or Code.Ldloca_S, Operand: VariableDefinition pitch } ||
            call.Previous.Previous is not { OpCode.Code: Code.Ldloca or Code.Ldloca_S, Operand: VariableDefinition yaw })
        {
            _log("  WARNING: PlayerBase.Update has changed shape; mouse look is not hooked");
            return;
        }
        var hook = module.ImportReference(_compat.GetType("ApocZ.Compat.PcInput").Methods.Single(m => m.Name == "AfterPlayerInput"));
        var il = update.Body.GetILProcessor();
        Instruction[] code = [il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldloca, yaw), il.Create(OpCodes.Ldloca, pitch), il.Create(OpCodes.Call, hook)];
        var after = call;
        foreach (var ins in code) { il.InsertAfter(after, ins); after = ins; }
        _log("  PlayerBase.Update: calls PcInput.AfterPlayerInput after UpdateInput");
    }

    /// <summary>Calls ProfileHooks.OnPlayerLoaded(this, index) at the end of PlayerBase.LoadContent(int),
    /// so the saved character is applied when the player is set up.</summary>
    void PatchPlayerLoaded(ModuleDefinition module)
    {
        var method = module.GetType("EGEngine.PlayerBase")?.Methods.SingleOrDefault(m => m.Name == "LoadContent" && m.Parameters.Count == 1);
        if (method == null) return;
        var hook = module.ImportReference(_compat.GetType("ApocZ.Compat.ProfileHooks").Methods.Single(m => m.Name == "OnPlayerLoaded"));
        InsertBeforeReturns(method, il => [il.Create(OpCodes.Ldarg_0), il.Create(OpCodes.Ldarg_1), il.Create(OpCodes.Call, hook)]);
        _log("  PlayerBase.LoadContent: calls ProfileHooks.OnPlayerLoaded");
    }

    /// <summary>Inserts instructions before every `ret`, retargeting branches and handler ends that
    /// pointed at the ret so they run the inserted code too.</summary>
    static void InsertBeforeReturns(MethodDefinition method, Func<ILProcessor, Instruction[]> make)
    {
        var il = method.Body.GetILProcessor();
        foreach (var ret in method.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToList())
        {
            var code = make(il);
            foreach (var ins in code) il.InsertBefore(ret, ins);
            var first = code[0];
            foreach (var i in method.Body.Instructions.Where(i => i.Operand == ret && !code.Contains(i))) i.Operand = first;
            foreach (var i in method.Body.Instructions.Where(i => i.Operand is Instruction[] targets && targets.Contains(ret)))
                i.Operand = ((Instruction[])i.Operand).Select(t => t == ret ? first : t).ToArray();
            foreach (var h in method.Body.ExceptionHandlers)
            {
                if (h.HandlerEnd == ret) h.HandlerEnd = first;
                if (h.TryEnd == ret) h.TryEnd = first;
            }
        }
    }

    /// <summary>The main menu's "XBox Live" entry becomes "Multiplayer": there's no Xbox Live here, and it will lead to
    /// LAN play. (The trial-mode variant of the entry is never shown.)</summary>
    void PatchMultiplayerLabel(ModuleDefinition module)
    {
        var menu = module.GetType("EGEngine.MainMenu");
        if (menu == null) return;
        var label = menu.Methods.Where(m => m.HasBody).SelectMany(m => m.Body.Instructions)
            .Where(i => i.OpCode == OpCodes.Ldstr && (string)i.Operand == "XBox Live").ToList();
        foreach (var i in label) i.Operand = "Multiplayer";
        _log(label.Count == 1 ? "  main menu: \"XBox Live\" is now \"Multiplayer\""
                              : $"  WARNING: found {label.Count} \"XBox Live\" menu labels; not renamed as expected");
    }

    /// <summary>The main and Xbox Live menus set a 4-second "JumpServerWaitTimer" every time they open,
    /// ignoring input and showing a spinner until it runs out (time for Xbox Live sign-in to settle).
    /// Offline that is pure waiting; shorten it to a quarter second.</summary>
    void PatchMenuWaits(ModuleDefinition module)
    {
        int patched = 0;
        foreach (var typeName in new[] { "EGEngine.MainMenu", "EGEngine.XBoxLiveMenu" })
        {
            var type = module.GetType(typeName);
            if (type == null) continue;
            foreach (var method in type.Methods.Where(m => m.HasBody))
                foreach (var ins in method.Body.Instructions)
                    if (ins.OpCode == OpCodes.Ldc_R4 && (float)ins.Operand == 4f &&
                        ins.Next is { OpCode.Code: Code.Stsfld, Operand: FieldReference { Name: "JumpServerWaitTimer" } })
                    {
                        ins.Operand = 0.25f;
                        patched++;
                    }
        }
        if (patched > 0) _log($"  menu wait timers shortened from 4 s to 0.25 s ({patched})");
    }

    /// <summary>Adds `protected override void EndDraw() => GameHooks.EndDraw(this)` to the engine's Game class,
    /// so the frame is scaled to the window when presented.</summary>
    void PatchEndDraw(ModuleDefinition module)
    {
        var type = module.GetType("EGEngine.EndGameEngine");
        if (type == null) return;
        if (type.Methods.Any(m => m.Name == "EndDraw")) { _log("  ! EndGameEngine already overrides EndDraw; not patched"); return; }
        var method = new MethodDefinition("EndDraw",
            MethodAttributes.Family | MethodAttributes.Virtual | MethodAttributes.HideBySig, module.TypeSystem.Void);
        var il = method.Body.GetILProcessor();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, module.ImportReference(_compat.GetType("ApocZ.Compat.GameHooks").Methods.Single(m => m.Name == "EndDraw")));
        il.Emit(OpCodes.Ret);
        type.Methods.Add(method);
        _log("  EndGameEngine: EndDraw override added (scaled present)");
    }

    /// <summary>The game catches its own errors and shows them on ErrorReporting's error screen, so they never reach
    /// crash.log; GameHooks.OnErrorScreen(exception) records them first.</summary>
    void PatchErrorScreenHook(ModuleDefinition module)
    {
        var ctor = module.GetType("ErrorReporting.ExceptionGame")?.Methods
            .SingleOrDefault(m => m.IsConstructor && !m.IsStatic && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.FullName == "System.Exception");
        if (ctor == null) return;
        var il = ctor.Body.GetILProcessor();
        var first = ctor.Body.Instructions[0];
        il.InsertBefore(first, il.Create(OpCodes.Ldarg_1));
        il.InsertBefore(first, il.Create(OpCodes.Call, module.ImportReference(_compat.GetType("ApocZ.Compat.GameHooks").Methods.Single(m => m.Name == "OnErrorScreen"))));
        _log("  ExceptionGame constructor: calls GameHooks.OnErrorScreen");
    }

    /// <summary>Calls ApocZ.Compat.GameHooks.OnGameCreated(this) at the end of the engine's Game constructor.</summary>
    void PatchGameCreatedHook(ModuleDefinition module)
    {
        var type = module.GetType("EGEngine.EndGameEngine");
        if (type == null) return;
        var hook = module.ImportReference(_compat.GetType("ApocZ.Compat.GameHooks").Methods.Single(m => m.Name == "OnGameCreated"));
        foreach (var ctor in type.Methods.Where(m => m.IsConstructor && !m.IsStatic && m.HasBody))
        {
            var il = ctor.Body.GetILProcessor();
            foreach (var ret in ctor.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToList())
            {
                // Insert before ret, keeping branches that target the ret pointing at our code.
                var call = il.Create(OpCodes.Call, hook);
                il.InsertBefore(ret, call);
                il.InsertBefore(call, il.Create(OpCodes.Ldarg_0));
                var first = call.Previous;
                foreach (var i in ctor.Body.Instructions.Where(i => i.Operand == ret)) i.Operand = first;
                foreach (var h in ctor.Body.ExceptionHandlers)
                {
                    if (h.HandlerEnd == ret) h.HandlerEnd = first;
                    if (h.TryEnd == ret) h.TryEnd = first;
                }
            }
            _log("  EndGameEngine constructor: calls GameHooks.OnGameCreated");
        }
    }

    // --- Assembly references -------------------------------------------------------------

    void RetargetReferences(ModuleDefinition module)
    {
        var fnaRef = new AssemblyNameReference("FNA", _fna.Assembly.Name.Version);
        var stubRef = new AssemblyNameReference("ApocZ.Net", _net.Assembly.Name.Version);
        var bclRefs = new Dictionary<string, AssemblyNameReference>();
        var oldRefs = module.AssemblyReferences.ToList();

        foreach (var oldRef in oldRefs.Where(r => BclAssemblies.Contains(r.Name)))
        {
            // CF BCL is 2.0.5.0 with the Silverlight/CF key; point at the desktop facade identities,
            // which modern .NET still ships and forwards to System.Private.CoreLib etc.
            oldRef.Version = new Version(4, 0, 0, 0);
            oldRef.PublicKeyToken = EcmaToken;
            bclRefs[oldRef.Name] = oldRef;
        }

        bool usedFna = false, usedStub = false;
        foreach (var tr in module.GetTypeReferences())
        {
            if (tr.Scope is not AssemblyNameReference scope || !scope.Name.StartsWith("Microsoft.Xna.Framework"))
                continue;
            string fullName = tr.FullName;
            if (_fna.GetType(fullName) != null || _fna.ExportedTypes.Any(t => t.FullName == fullName))
            {
                tr.Scope = fnaRef; usedFna = true;
            }
            else if (_net.GetType(fullName) != null)
            {
                tr.Scope = stubRef; usedStub = true;
            }
            else
            {
                _log($"  ! {fullName} (from {scope.Name}) exists in neither FNA nor ApocZ.Net");
            }
        }

        foreach (var oldRef in oldRefs.Where(r => r.Name.StartsWith("Microsoft.Xna.Framework")))
            module.AssemblyReferences.Remove(oldRef);
        if (usedFna) module.AssemblyReferences.Add(fnaRef);
        if (usedStub) module.AssemblyReferences.Add(stubRef);
    }

    // --- Call redirection ----------------------------------------------------------------

    /// <summary>(declaring type, method name, parameter count) → replacement in ApocZ.Compat.
    /// Instance methods map to statics taking the instance as their first parameter.</summary>
    static readonly (string Type, string Method, int Params, string CompatType, string CompatMethod)[] CallRedirects =
    [
        ("System.Threading.Thread", "SetProcessorAffinity", 1, "ApocZ.Compat.XboxThread", "SetProcessorAffinity"),
        ("System.IO.File", "OpenRead", 1, "ApocZ.Compat.XboxFile", "OpenRead"),
        ("Microsoft.Xna.Framework.Graphics.Viewport", "get_TitleSafeArea", 0, "ApocZ.Compat.XboxViewport", "TitleSafeArea"),
        ("Microsoft.Xna.Framework.Input.GamePad", "GetState", 1, "ApocZ.Compat.InputHooks", "GetState"),
        ("Microsoft.Xna.Framework.Input.GamePad", "GetState", 2, "ApocZ.Compat.InputHooks", "GetState"),
        ("Microsoft.Xna.Framework.Graphics.EffectParameter", "SetValue", 1, "ApocZ.Compat.EffectParameterHooks", "SetValue"),
        ("EGEngine.Storage", "SavePlayerInfo", 0, "ApocZ.Compat.ProfileHooks", "SaveCharacter"),
        ("EGEngine.PlayerBase", "SetCharacter", 3, "ApocZ.Compat.MenuPose", "SetCharacter"),
        ("EGEngine.MenuMgr", "Update", 1, "ApocZ.Compat.MenuSync", "Update"),
        ("EGEngine.MenuMgr", "Draw", 0, "ApocZ.Compat.MenuSync", "Draw"),
        ("EGEngine.PlayerBase", "DrawMenuPlayer", 1, "ApocZ.Compat.MenuPose", "DrawPlayer"),
        ("EGEngine.Storage", "LoadPlayerInfo", 0, "ApocZ.Compat.ProfileHooks", "LoadCharacter"),
        // Saves that survive damage (ApocZ.Compat.SaveRecovery): writes replace the file in one step and keep a backup;
        // loads fall back to the backup and remove damaged items.
        ("Microsoft.Xna.Framework.Storage.StorageContainer", "CreateFile", 1, "ApocZ.Compat.SaveRecovery", "CreateFile"),
        ("Microsoft.Xna.Framework.Storage.StorageContainer", "OpenFile", 2, "ApocZ.Compat.SaveRecovery", "OpenFile"),
        ("EGEngine.DataEncoder", "LoadData", 1, "ApocZ.Compat.SaveRecovery", "Decode"),
    ];

    void PatchCalls(ModuleDefinition module)
    {
        var counts = new SortedDictionary<string, int>();
        foreach (var method in AllMethods(module).Where(m => m.HasBody))
        {
            foreach (var ins in method.Body.Instructions)
            {
                if ((ins.OpCode != OpCodes.Call && ins.OpCode != OpCodes.Callvirt) || ins.Operand is not MethodReference target)
                    continue;
                foreach (var r in CallRedirects)
                {
                    if (target.DeclaringType.FullName != r.Type || target.Name != r.Method || target.Parameters.Count != r.Params)
                        continue;
                    // Instance methods map to statics taking the instance first; match on parameter count
                    // and the types of the original parameters. Overloads without a replacement stay as they are.
                    int arity = target.Parameters.Count + (target.HasThis ? 1 : 0);
                    var argTypes = target.Parameters.Select(x => x.ParameterType.FullName).ToList();
                    var replacement = _compat.GetType(r.CompatType).Methods.SingleOrDefault(m => m.Name == r.CompatMethod && m.Parameters.Count == arity &&
                        m.Parameters.Skip(arity - argTypes.Count).Select(x => x.ParameterType.FullName).SequenceEqual(argTypes));
                    if (replacement == null) continue;
                    ins.OpCode = OpCodes.Call;
                    ins.Operand = module.ImportReference(replacement);
                    string key = $"{r.Type}.{r.Method} -> {r.CompatType}.{r.CompatMethod}";
                    counts[key] = counts.GetValueOrDefault(key) + 1;
                }
            }
        }
        foreach (var (key, n) in counts) _log($"  {key} ({n} call{(n == 1 ? "" : "s")})");
    }

    // --- Big-endian data readers ---------------------------------------------------------

    /// <summary>Navigation meshes (*NavMeshXbox360) are big-endian and read via raw byte copies.
    /// Replace those helper bodies with byte-swapping versions.</summary>
    void PatchBigEndianReaders(ModuleDefinition module)
    {
        var type = module.GetType("EGEngine.dtStatNavMesh");
        if (type == null) return;
        var compatType = _compat.GetType("ApocZ.Compat.BigEndian");
        foreach (var name in new[] { "ReadShort", "ReadUShort", "ReadInt", "ReadUInt", "ReadFloat" })
        {
            var method = type.Methods.SingleOrDefault(m => m.Name == name && m.Parameters.Count == 2);
            if (method == null) { _log($"  ! dtStatNavMesh.{name} not found"); continue; }
            var replacement = module.ImportReference(compatType.Methods.Single(m => m.Name == name));
            var body = method.Body;
            body.Instructions.Clear();
            body.Variables.Clear();
            body.ExceptionHandlers.Clear();
            var il = body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, replacement);
            il.Emit(OpCodes.Ret);
            _log($"  dtStatNavMesh.{name}: now reads big-endian");
        }
    }

    // --- Verification --------------------------------------------------------------------

    int Verify(ModuleDefinition module)
    {
        var missing = new SortedSet<string>();
        foreach (var tr in module.GetTypeReferences())
        {
            try { if (tr.Resolve() == null) missing.Add($"type {tr.FullName} [{tr.Scope}]"); }
            catch (Exception e) { missing.Add($"type {tr.FullName} [{tr.Scope}] ({e.GetType().Name})"); }
        }
        foreach (var mr in module.GetMemberReferences())
        {
            if (mr.DeclaringType is ArrayType) continue; // array accessors are runtime-provided
            try
            {
                IMemberDefinition? def = mr switch
                {
                    MethodReference m => m.Resolve(),
                    FieldReference f => f.Resolve(),
                    _ => null
                };
                if (def == null) missing.Add($"member {mr.FullName}");
            }
            catch (Exception e) { missing.Add($"member {mr.FullName} ({e.GetType().Name})"); }
        }
        foreach (var m in missing) _log($"  ! unresolved in {module.Name}: {m}");
        return missing.Count;
    }

    static IEnumerable<MethodDefinition> AllMethods(ModuleDefinition module) =>
        module.GetTypes().SelectMany(t => t.Methods);
}
