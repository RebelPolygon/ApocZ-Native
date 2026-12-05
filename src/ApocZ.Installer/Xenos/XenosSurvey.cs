using ApocZ.Installer.Effects;

namespace ApocZ.Installer.Xenos;

/// <summary>Developer aid: tallies what the game's Xbox shaders use, to scope the translator.</summary>
public static class XenosSurvey
{
    public static IEnumerable<(string Effect, string Key, XenosShader Shader)> ShadersIn(string titleDir)
    {
        foreach (var file in Directory.EnumerateFiles(titleDir, "*.xnb", SearchOption.AllDirectories))
        {
            XnbFile xnb;
            try { xnb = XnbFile.Read(file); } catch { continue; }
            if (!EffectXnb.IsEffect(xnb)) continue;
            var fx = D3DEffect.Read(EffectXnb.ExtractBytecode(xnb));
            foreach (var o in fx.Objects.Where(o => o.Large && o.Technique >= 0 && XenosShader.IsContainer(o.Data)))
                yield return (Path.GetFileNameWithoutExtension(file), $"{fx.Techniques[o.Technique].Name}/{fx.Techniques[o.Technique].Passes[(int)o.Pass].Name}", XenosShader.Read(o.Data));
        }
    }

    public static void Run(string titleDir, Action<string> log)
    {
        var tally = new SortedDictionary<string, int>();
        void Count(string k) => tally[k] = tally.GetValueOrDefault(k) + 1;
        int shaders = 0, maxGpr = 0, maxConst = 0, maxInstr = 0, maxPsConst = 0;
        foreach (var (effect, key, s) in ShadersIn(titleDir))
        {
            shaders++;
            Count($"stage {s.Stage}");
            var cfs = CfInstruction.ReadAll(s.Code);
            int instructions = 0;
            foreach (var cf in cfs)
            {
                Count($"cf {cf.Opcode}");
                if (cf.Opcode == CfOpcode.CondJmp) Count($"jmp {(cf.IsUnconditional ? "uncond" : cf.IsPredicated ? "pred" : "bool")} dir {((cf.Hi >> 1) & 1)} in {s.Stage}");
                if (cf.Opcode == CfOpcode.LoopStart) Count($"loop in {s.Stage}");
                if (cf.Opcode is not (CfOpcode.Exec or CfOpcode.ExecEnd or CfOpcode.CondExec or CfOpcode.CondExecEnd
                    or CfOpcode.CondExecPred or CfOpcode.CondExecPredEnd or CfOpcode.CondExecPredClean or CfOpcode.CondExecPredCleanEnd))
                    continue;
                for (int i = 0; i < cf.Count; i++)
                {
                    int at = (cf.Address + i) * 3;
                    var ins = new XenosInstruction(s.Code[at], s.Code[at + 1], s.Code[at + 2]);
                    instructions++;
                    if (((cf.Sequence >> (i * 2)) & 1) != 0)
                    {
                        if (ins.FetchOpcode != 0) Count($"tfetch in {s.Stage}");
                        Count(ins.FetchOpcode == 0 ? $"vfetch format {ins.VfetchFormat}{(ins.VfetchMini ? " mini" : "")}" : $"tfetch op {ins.FetchOpcode} dim {ins.TfetchDimension}{(ins.TfetchUseRegLod ? " reglod" : "")}{(ins.TfetchUseRegGradients ? " reggrad" : "")}{(ins.TfetchOffsetX != 0 || ins.TfetchOffsetY != 0 ? " offset" : "")}");
                        if (ins.FetchPredicated) Count("fetch predicated");
                        maxGpr = Math.Max(maxGpr, Math.Max(ins.FetchDstRegister, ins.FetchSrcRegister));
                        if (ins.FetchDstRegister > 31 || ins.FetchSrcRegister > 31) Count($"high gpr fetch dst {ins.FetchDstRegister} src {ins.FetchSrcRegister}");
                        continue;
                    }
                    Count($"alu vec {ins.VectorOpcode}");
                    Count($"alu scl {ins.ScalarOpcode}");
                    if (ins.AluPredicated) Count("alu predicated");
                    if (ins.Export) Count($"export {(s.Stage == ShaderStage.Pixel ? "ps" : "vs")} reg {ins.VectorDest}");
                    if (ins.VectorDestRelative || ins.ScalarDestRelative)
                        Count($"alu dest relative {s.Stage} export={ins.Export} v{(ins.VectorDestRelative ? "R" : "")}{ins.VectorDest}/m{ins.VectorWriteMask} s{(ins.ScalarDestRelative ? "R" : "")}{ins.ScalarDest}/m{ins.ScalarWriteMask}");
                    if (ins.Const0Relative || ins.Const1Relative) Count($"alu const relative{(ins.ConstAddressRegisterRelative ? " (a0)" : " (aL)")} in {s.Stage}");
                    if (ins.AbsConstants) Count("alu abs constants");
                    if (ins.VectorSaturate || ins.ScalarSaturate) Count("alu saturate");
                    if (!ins.Export) maxGpr = Math.Max(maxGpr, Math.Max(ins.VectorDest, ins.ScalarDest));
                    if (!ins.Export && (ins.VectorDest > 31 || ins.ScalarDest > 31))
                        Count($"high gpr alu dest v{ins.VectorDest}{(ins.VectorWriteMask == 0 ? "(no write)" : "")} s{ins.ScalarDest}{(ins.ScalarWriteMask == 0 ? "(no write)" : "")}");
                    for (int n = 1; n <= 3; n++)
                    {
                        int reg = ins.SrcRegister(n);
                        if (ins.SrcIsTemp(n)) { maxGpr = Math.Max(maxGpr, reg & 0x3F); if ((reg & 0x3F) > 31) Count($"high gpr alu src r{reg & 0x3F} raw 0x{reg:X2}"); }
                        else if (s.Stage == ShaderStage.Pixel) maxPsConst = Math.Max(maxPsConst, reg);
                        else maxConst = Math.Max(maxConst, reg);
                    }
                }
            }
            maxInstr = Math.Max(maxInstr, instructions);
            if (s.FloatLiterals.Count > 0) Count("has float literals");
            foreach (var e in s.VertexElements) Count($"vertex input {e.Usage}{e.UsageIndex}");
            foreach (var i in s.Interpolators) Count($"interpolator {s.Stage} {i.Usage}{i.UsageIndex}");
            foreach (var c in s.Constants) Count($"constant set {c.RegisterSet}");
        }
        foreach (var (effect, key, sh) in ShadersIn(titleDir).Where(x => x.Shader.Stage == ShaderStage.Pixel))
            log($"  pspos {effect} {key}: posreg {sh.PixelPositionRegister} interps " + string.Join(",", sh.Interpolators.Select(i => $"{i.Usage}{i.UsageIndex}->r{i.Register}")));
        foreach (var (effect, key, sh) in ShadersIn(titleDir).Where(x => x.Shader.Stage == ShaderStage.Pixel))
            log($"  outputs {effect} {key}: " + string.Join(" ", Enumerable.Range(0, 5).Where(b => (sh.PixelOutputs & (1u << b)) != 0).Select(b => b == 4 ? "depth" : $"C{b}")));
        log($"{shaders} shaders; max GPR r{maxGpr}; max VS const c{maxConst}; max PS const c{maxPsConst}; max instructions {maxInstr}");
        foreach (var (k, v) in tally) log($"{v,6}  {k}");
    }
}

/// <summary>Developer aid: translates every shader in a title folder and reports what fails.</summary>
public static class XenosTranslateAll
{
    public static void Run(string titleDir, string outDir, Action<string> log)
    {
        Directory.CreateDirectory(outDir);
        var failures = new SortedDictionary<string, List<string>>();
        int ok = 0, n = 0;
        foreach (var (effect, key, shader) in XenosSurvey.ShadersIn(titleDir))
        {
            string name = $"{effect}_{key.Replace('/', '_')}_{(shader.Stage == ShaderStage.Pixel ? "ps" : "vs")}";
            n++;
            try
            {
                File.WriteAllBytes(Path.Combine(outDir, name + ".d3dbc"), XenosTranslator.Translate(shader));
                ok++;
            }
            catch (XenosTranslationException e)
            {
                if (!failures.TryGetValue(e.Message, out var list)) failures[e.Message] = list = [];
                list.Add(name);
            }
        }
        log($"{ok}/{n} shaders translated");
        foreach (var (effect, key, shader) in XenosSurvey.ShadersIn(titleDir).Where(x => x.Shader.Stage == ShaderStage.Vertex && x.Shader.Constants.Any(c => c.RegisterSet == 3)).Take(3))
            log($"  VS samplers in {effect} {key}: " + string.Join(", ", shader.Constants.Where(c => c.RegisterSet == 3).Select(c => $"{c.Name}@{c.RegisterIndex}x{c.RegisterCount}")));
        foreach (var (why, list) in failures) log($"  {list.Count,4} × {why}   e.g. {list[0]}");
    }
}


/// <summary>Developer aid: prints a shader's control flow.</summary>
public static class XenosDump
{
    public static void DumpControlFlow(string titleDir, string match, Action<string> log)
    {
        foreach (var (effect, key, shader) in XenosSurvey.ShadersIn(titleDir))
        {
            string name = $"{effect}_{key.Replace('/', '_')}_{(shader.Stage == ShaderStage.Pixel ? "ps" : "vs")}";
            if (!name.Contains(match)) continue;
            log($"== {name}");
            int i = 0;
            foreach (var cf in CfInstruction.ReadAll(shader.Code))
            {
                string extra = cf.Opcode switch
                {
                    CfOpcode.CondJmp => $"target {cf.TargetAddress} uncond={cf.IsUnconditional} pred={cf.IsPredicated} cond={cf.Condition} dir={(cf.Hi >> 1) & 1}",
                    CfOpcode.Exec or CfOpcode.ExecEnd or CfOpcode.CondExec or CfOpcode.CondExecEnd or CfOpcode.CondExecPred or CfOpcode.CondExecPredEnd
                        or CfOpcode.CondExecPredClean or CfOpcode.CondExecPredCleanEnd => $"addr {cf.Address} count {cf.Count} cond={cf.Condition} bool={cf.BoolAddress}",
                    CfOpcode.LoopStart or CfOpcode.LoopEnd => $"loop {cf.LoopId} target {cf.TargetAddress}",
                    _ => "",
                };
                log($"  {i++,3} {cf.Opcode} {extra}");
                if (cf.Opcode is CfOpcode.Exec or CfOpcode.ExecEnd or CfOpcode.CondExec or CfOpcode.CondExecEnd or CfOpcode.CondExecPred
                    or CfOpcode.CondExecPredEnd or CfOpcode.CondExecPredClean or CfOpcode.CondExecPredCleanEnd)
                    for (int k = 0; k < cf.Count; k++)
                    {
                        int at = (cf.Address + k) * 3;
                        var ins = new XenosInstruction(shader.Code[at], shader.Code[at + 1], shader.Code[at + 2]);
                        bool fetch = ((cf.Sequence >> (k * 2)) & 1) != 0;
                        if (fetch) log($"        fetch op{ins.FetchOpcode} r{ins.FetchDstRegister} <- r{ins.FetchSrcRegister} const{ins.FetchConstIndex}{(ins.FetchPredicated ? " pred" : "")}");
                        else log($"        alu v{ins.VectorOpcode} s{ins.ScalarOpcode} {(ins.Export ? "EXPORT " : "")}vdst {ins.VectorDest} vmask {ins.VectorWriteMask:X} sdst {ins.ScalarDest}{(ins.ScalarDestRelative ? "R" : "")} smask {ins.ScalarWriteMask:X}{(ins.AluPredicated ? $" pred={ins.PredicateCondition}" : "")}");
                    }
            }
        }
    }
}
