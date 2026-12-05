namespace ApocZ.Installer.Xenos;

public sealed class XenosTranslationException(string message) : Exception(message);

/// <summary>Translates one Xenos shader to vs_3_0 / ps_3_0 bytecode. See docs/shaders.md.</summary>
public static class XenosTranslator
{
    /// <param name="promote">Optional: gives a name to float literals (by their four values) that should become
    /// uniforms (listed in the constant table under that name) instead of defs, so an effect parameter can set them.</param>
    public static byte[] Translate(XenosShader shader, float[]? debugTint = null, Func<uint[], string?>? promote = null) =>
        new Translation(shader, debugTint, promote).Run();
}

sealed class Translation
{
    readonly XenosShader _s;
    readonly bool _ps;
    readonly Sm3Writer _w;

    int _maxTemp = -1;
    int _nextScratch;
    int _rPs, _rV, _rS, _rT1, _rT2, _rT3, _rPred, _rSkip = -1, _rRel0 = -1, _rRel1 = -1, _rCube = -1, _rA0f = -1, _rLoop = -1;
    int _cOrigin = -1;                    // ApocZ_PixelOrigin (ScreenTexel.cs), when the shader has one
    int _cHelper, _cTrig;                 // (0, 1, 0.5, -1) and (1/2pi, 2pi, -pi, FLT_MAX)
    readonly Dictionary<int, int> _constMap = [];      // Xenos float constant register -> SM3 register
    readonly Dictionary<int, int> _samplerMap = [];    // fetch constant index -> SM3 sampler register
    readonly Dictionary<int, DeclTexture> _samplerType = [];
    readonly Dictionary<int, int> _vfetchInput = [];   // vfetch instruction address -> v#
    readonly Dictionary<int, int> _exportOutput = [];  // VS export slot -> o#
    bool _cubeValid;

    readonly float[]? _tint;
    int _cTint = -1;

    readonly Func<uint[], string?>? _promote;

    public Translation(XenosShader s, float[]? tint = null, Func<uint[], string?>? promote = null)
    {
        _tint = tint;
        _promote = promote;
        _s = s;
        _ps = s.Stage == ShaderStage.Pixel;
        _w = new Sm3Writer(_ps);
    }

    // ------------------------------------------------------------ helpers

    Src Zero => new(RegType.Const, _cHelper, Src.Replicate(0));
    Src One => new(RegType.Const, _cHelper, Src.Replicate(1));
    Src Half => new(RegType.Const, _cHelper, Src.Replicate(2));
    Src MinusOne => new(RegType.Const, _cHelper, Src.Replicate(3));
    Src Trig(int c) => new(RegType.Const, _cTrig, Src.Replicate(c));
    static Dst T(int r, int mask = 0xF) => new(RegType.Temp, r, mask);
    static Src TS(int r, int swizzle = Src.Identity) => new(RegType.Temp, r, swizzle);
    static Src TX(int r) => new(RegType.Temp, r, Src.Replicate(0));

    void Mov(Dst d, Src s) => _w.Emit(Op.Mov, d, s);

    static XenosTranslationException Fail(string why) => new(why);

    IEnumerable<(CfInstruction Cf, int Index)> Cfs() => CfInstruction.ReadAll(_s.Code).Select((c, i) => (c, i));

    static bool IsExec(CfOpcode o) => o is CfOpcode.Exec or CfOpcode.ExecEnd or CfOpcode.CondExec or CfOpcode.CondExecEnd
        or CfOpcode.CondExecPred or CfOpcode.CondExecPredEnd or CfOpcode.CondExecPredClean or CfOpcode.CondExecPredCleanEnd;

    IEnumerable<(XenosInstruction Ins, bool Fetch, int Address)> Instructions(CfInstruction cf)
    {
        for (int i = 0; i < cf.Count; i++)
        {
            int at = (cf.Address + i) * 3;
            if (at + 2 >= _s.Code.Length) throw Fail("instruction address out of range");
            yield return (new XenosInstruction(_s.Code[at], _s.Code[at + 1], _s.Code[at + 2]), ((cf.Sequence >> (i * 2)) & 1) != 0, cf.Address + i);
        }
    }

    // ------------------------------------------------------------ setup

    bool _needRelative, _needCube, _needA0f, _needLoop;
    readonly SortedSet<int> _jumpTargets = [];

    void Analyse()
    {
        foreach (var i in _s.Interpolators) if (_ps) _maxTemp = Math.Max(_maxTemp, i.Register);
        if (_ps && _s.PixelPositionRegister is >= 0 and < 64 && _s.PixelPositionRegister != 0xFF)
            _maxTemp = Math.Max(_maxTemp, _s.PixelPositionRegister);
        foreach (var (cf, _) in Cfs())
        {
            if (!IsExec(cf.Opcode)) continue;
            foreach (var (ins, fetch, _) in Instructions(cf))
            {
                if (fetch)
                {
                    _maxTemp = Math.Max(_maxTemp, ins.FetchDstRegister);
                    if (ins.FetchOpcode == 1)
                    {
                        var dim = ins.TfetchDimension switch { 1 => DeclTexture.Tex2D, 2 => DeclTexture.Volume, 3 => DeclTexture.Cube, _ => throw Fail("1D textures") };
                        _samplerType[ins.FetchConstIndex] = dim;
                    }
                    continue;
                }
                if (!ins.Export)
                {
                    if (ins.VectorWriteMask != 0) _maxTemp = Math.Max(_maxTemp, ins.VectorDest);
                    if (ins.ScalarWriteMask != 0) _maxTemp = Math.Max(_maxTemp, ins.ScalarDest);
                }
                if (ins.VectorOpcode == 18) _needCube = true;
                if (_ps && (ins.VectorOpcode == 29 || ins.ScalarOpcode is 23 or 24)) _needA0f = true;
                if (_ps && (ins.Const0Relative || ins.Const1Relative)) _needRelative = true;
            }
        }
        if (_ps && Cfs().Any(c => c.Cf.Opcode == CfOpcode.LoopStart)) _needLoop = true;
        foreach (var (cf, idx) in Cfs().Where(c => c.Cf.Opcode == CfOpcode.CondJmp))
        {
            if (cf.IsUnconditional || !cf.IsPredicated || ((cf.Hi >> 1) & 1) != 0) throw Fail("unstructured jump");
            if (cf.TargetAddress <= idx) throw Fail("backward jump");
            _jumpTargets.Add(cf.TargetAddress);
        }
        _nextScratch = _maxTemp + 1;
        int Next() => _nextScratch++;
        _rPs = Next(); _rV = Next(); _rS = Next(); _rT1 = Next(); _rT2 = Next(); _rT3 = Next(); _rPred = Next();
        if (_needRelative) { _rRel0 = Next(); _rRel1 = Next(); }
        if (_needCube) _rCube = Next();
        if (_needA0f || _needRelative) _rA0f = Next();
        if (_needLoop || _needRelative) _rLoop = Next();
        if (_jumpTargets.Count > 0) _rSkip = Next();
        if (_nextScratch > 32) throw Fail($"needs {_nextScratch} temporaries (shader uses r0-r{_maxTemp})");
    }

    void Header()
    {
        int constLimit = _ps ? 224 : 256;
        var used = new HashSet<int>();
        foreach (var c in _s.Constants.Where(c => c.RegisterSet == 2))
        {
            if (c.RegisterIndex + c.RegisterCount > constLimit) throw Fail($"constant {c.Name} at c{c.RegisterIndex} exceeds c{constLimit - 1}");
            for (int r = c.RegisterIndex; r < c.RegisterIndex + c.RegisterCount; r++) { used.Add(r); _constMap[r] = r; }
        }
        foreach (var l in _s.FloatLiterals) if (l.Register < constLimit && !used.Contains(l.Register)) { used.Add(l.Register); _constMap[l.Register] = l.Register; }
        int FreeConst()
        {
            for (int r = constLimit - 1; r >= 0; r--) if (used.Add(r)) return r;
            throw Fail("no free constant registers");
        }
        foreach (var l in _s.FloatLiterals.Where(l => !_constMap.ContainsKey(l.Register))) _constMap[l.Register] = FreeConst();
        _cHelper = FreeConst();
        _cTrig = FreeConst();
        if (_tint != null && _ps) _cTint = FreeConst();
        // Jump target indices as float constants, four per register.
        var targets = _jumpTargets.ToList();
        var targetDefs = new List<(int Reg, float[] Values)>();
        for (int i = 0; i < targets.Count; i += 4)
        {
            int reg = FreeConst();
            var values = new float[4];
            for (int k = 0; k < 4 && i + k < targets.Count; k++)
            {
                values[k] = targets[i + k];
                _targetConst[targets[i + k]] = new Src(RegType.Const, reg, Src.Replicate(k));
            }
            targetDefs.Add((reg, values));
        }

        // Samplers: in pixel shaders the constant table's sampler register is the fetch constant index;
        // vertex shader sampler k is fetch constant 16 + k (SM3 vertex samplers s0-s3).
        foreach (var c in _s.Constants.Where(c => c.RegisterSet == 3))
            for (int k = 0; k < c.RegisterCount; k++)
            {
                int reg = c.RegisterIndex + k;
                _samplerMap[_ps ? reg : 16 + reg] = reg;
            }
        foreach (var f in _samplerType.Keys)
            if (!_samplerMap.ContainsKey(f)) throw Fail($"texture fetch from constant {f} with no sampler in the constant table");
        if (_ps && _samplerMap.Values.Any(v => v > 15)) throw Fail("pixel sampler index above s15");
        if (!_ps && _samplerMap.Values.Any(v => v > 3)) throw Fail("vertex sampler index above s3");

        // CTAB: what MojoShader and FNA bind effect parameters with.
        var table = _s.Constants.Select(c => (c.Name, (int)c.RegisterSet,
            c.RegisterIndex, c.RegisterCount, c.Type)).ToList();
        // Hard-coded 1 / console G-buffer size: a uniform instead (ScreenTexel.cs).
        var texels = _ps ? _s.FloatLiterals.Where(l => ScreenTexel.Matches(l.Values)).ToList() : [];
        table.AddRange(texels.Select(l => (ScreenTexel.Name(l.Values), 2, _constMap[l.Register], 1, ScreenTexel.Type)));
        if (UsesPixelPosition && texels.Any(l => ScreenTexel.IsBackBuffer(l.Values)))
        {
            _cOrigin = FreeConst();
            table.Add((ScreenTexel.Origin, 2, _cOrigin, 1, ScreenTexel.Type));
        }
        var promoted = _s.FloatLiterals.Except(texels).Select(l => (Literal: l, Name: _promote?.Invoke(l.Values))).Where(p => p.Name != null).ToList();
        foreach (var (l, name) in promoted)
            table.Add((name!, 2, _constMap[l.Register], 1, new XenosType(1, 3, 1, 4, 1, [])));   // float4 vector
        _w.Comment(Sm3Writer.ConstantTable(_w.Version, _ps ? "ps_3_0" : "vs_3_0", table));

        foreach (var l in _s.FloatLiterals.Except(texels).Except(promoted.Select(p => p.Literal))) _w.Def(_constMap[l.Register], l.Values[0], l.Values[1], l.Values[2], l.Values[3]);
        _w.Def(_cHelper, 0f, 1f, 0.5f, -1f);
        _w.Def(_cTrig, 1f / (2 * MathF.PI), 2 * MathF.PI, -MathF.PI, float.MaxValue);
        foreach (var (reg, v) in targetDefs) _w.Def(reg, v[0], v[1], v[2], v[3]);
        if (_cTint >= 0) _w.Def(_cTint, _tint![0], _tint[1], _tint[2], _tint[3]);
        foreach (var l in _s.IntLiterals) _w.DefI(l.Register, l.Values[0], l.Values[1], l.Values[2], l.Values[3]);

        foreach (var (fetch, type) in _samplerType) _w.DclSampler(type, _samplerMap[fetch]);

        if (_ps)
        {
            int v = 0;
            foreach (var i in _s.Interpolators) _w.Dcl(i.Usage, i.UsageIndex, new Dst(RegType.Input, v++));
            if (UsesPixelPosition) _w.DclMisc(0, 0x3);
        }
        else
        {
            // Inputs: one v# per distinct usage; each vfetch address maps to its element's register.
            var regs = new Dictionary<(DeclUsage, int), int>();
            foreach (var e in _s.VertexElements)
            {
                if (!regs.TryGetValue((e.Usage, e.UsageIndex), out int v))
                {
                    v = regs[(e.Usage, e.UsageIndex)] = regs.Count;
                    _w.Dcl(e.Usage, e.UsageIndex, new Dst(RegType.Input, v));
                }
                _vfetchInput[e.Address] = v;
            }
            _w.Dcl(DeclUsage.Position, 0, new Dst(RegType.Output, 0));
            for (int i = 0; i < _s.Interpolators.Count; i++)
            {
                var it = _s.Interpolators[i];
                _exportOutput[i] = i + 1;
                _w.Dcl(it.Usage, it.UsageIndex, new Dst(RegType.Output, i + 1));
            }
        }
    }

    bool UsesPixelPosition => _s.PixelPositionRegister is >= 0 and < 64 &&
                              _s.Interpolators.All(i => i.Register != _s.PixelPositionRegister);

    void Prologue()
    {
        var preloaded = new HashSet<int>();
        if (_ps)
        {
            int v = 0;
            foreach (var i in _s.Interpolators) { Mov(T(i.Register), new Src(RegType.Input, v++)); preloaded.Add(i.Register); }
            if (UsesPixelPosition && _s.PixelPositionRegister <= _maxTemp)
            {
                if (_cOrigin >= 0) _w.Emit(Op.Add, T(_s.PixelPositionRegister, 0x3), new Src(RegType.Misc, 0), new Src(RegType.Const, _cOrigin));
                else Mov(T(_s.PixelPositionRegister, 0x3), new Src(RegType.Misc, 0));
                Mov(T(_s.PixelPositionRegister, 0xC), Zero);
                preloaded.Add(_s.PixelPositionRegister);
            }
        }
        for (int r = 0; r <= _maxTemp; r++) if (!preloaded.Contains(r)) Mov(T(r), Zero);
        Mov(T(_rPs), Zero);
        Mov(T(_rPred), Zero);
        if (_rSkip >= 0) Mov(T(_rSkip), Zero);
        if (_rA0f >= 0) Mov(T(_rA0f), Zero);
        if (_rLoop >= 0) Mov(T(_rLoop), Zero);
        if (_rCube >= 0) Mov(T(_rCube), Zero);
    }

    // ------------------------------------------------------------ operands

    enum Operand { V0, V1, V2, S0, S1, SC0, SC1 }

    /// <summary>Resolves a Xenos operand to an SM3 source, emitting setup code for pixel-shader
    /// relative constant reads (which ps_3_0 cannot index).</summary>
    Src Operand_(XenosInstruction ins, Operand kind, int relScratch)
    {
        int n = kind switch { Operand.V0 => 1, Operand.V1 => 2, _ => 3 };
        int reg = ins.SrcRegister(n), swz = ins.SrcSwizzle(n);
        bool temp = ins.SrcIsTemp(n), neg = ins.SrcNegate(n), abs;
        if (kind == Operand.SC0) temp = false;
        if (kind == Operand.SC1)
        {
            temp = true;
            reg = (ins.ScalarOpcode & 1) | (ins.SrcIsTemp(3) ? 2 : 0) | (swz & 0x3C);
        }

        // Swizzle: vector operands are component-relative; scalar operands pick component a (from the
        // w slot) or b (from the x slot).
        int sm3Swizzle = kind switch
        {
            Operand.S0 or Operand.SC0 => Src.Replicate(((swz >> 6) + 3) & 3),
            Operand.S1 or Operand.SC1 => Src.Replicate(swz & 3),
            _ => Enumerable.Range(0, 4).Sum(i => (((swz >> (i * 2)) + i) & 3) << (i * 2)),
        };

        Src src;
        if (temp)
        {
            abs = kind != Operand.SC1 && (reg & 0x80) != 0;
            if (kind != Operand.SC1 && (reg & 0x40) != 0) throw Fail("relative temporary register addressing");
            int r = reg & 0x3F;
            src = r <= _maxTemp ? TS(r, sm3Swizzle) : Zero with { Swizzle = sm3Swizzle };
        }
        else
        {
            abs = ins.AbsConstants;
            // Which constant operand this is decides which relative flag applies.
            int slot = 0;
            if (kind is Operand.V1 or Operand.V2 or Operand.S0 or Operand.S1 or Operand.SC0)
                for (int k = 1; k < n; k++) if (!ins.SrcIsTemp(k)) slot++;
            bool relative = slot == 0 ? ins.Const0Relative : ins.Const1Relative;
            src = relative ? RelativeConstant(reg, ins.ConstAddressRegisterRelative, relScratch, sm3Swizzle)
                           : new Src(RegType.Const, MapConst(reg), sm3Swizzle);
        }
        if (abs) src = src.Absolute();
        if (neg) src = src.Negated();
        return src;
    }

    int MapConst(int reg) => _constMap.TryGetValue(reg, out int r) ? r : throw Fail($"read of undeclared constant c{reg}");

    Src RelativeConstant(int reg, bool a0, int scratch, int swizzle)
    {
        if (!_ps)
            return new Src(RegType.Const, MapConst(reg), swizzle, RelType: a0 ? RegType.Addr : RegType.Loop, RelNum: 0, RelComponent: 0);

        // ps_3_0: select c[reg + k] where k == index, over the constant array containing reg.
        var array = _s.Constants.FirstOrDefault(c => c.RegisterSet == 2 && reg >= c.RegisterIndex && reg < c.RegisterIndex + c.RegisterCount)
                    ?? throw Fail($"relative read from c{reg}, which is not in a constant array");
        int length = array.RegisterIndex + array.RegisterCount - reg;
        if (length > 256) throw Fail("relative constant array too long to unroll");
        int index = a0 ? _rA0f : _rLoop;
        Mov(T(scratch), new Src(RegType.Const, reg));
        Mov(T(_rT3, 0x1), TX(index));
        for (int k = 1; k < length; k++)
        {
            _w.Emit(Op.Add, T(_rT3, 0x1), TX(_rT3), MinusOne);
            // cmp: -|index - k| >= 0 only when index == k.
            _w.Emit(Op.Cmp, T(scratch), TX(_rT3) with { Mod = SrcMod.AbsNeg }, new Src(RegType.Const, reg + k), TS(scratch));
        }
        return TS(scratch, swizzle);
    }

    // ------------------------------------------------------------ comparisons (stage-specific)

    // d = (a op b) ? 1 : 0 per component.
    void Compare(Dst d, Cmp op, Src a, Src b)
    {
        if (_ps)
        {
            switch (op)
            {
                case Cmp.Ge: _w.Emit(Op.Add, T(_rT1), a, b.Negated()); _w.Emit(Op.Cmp, d, TS(_rT1), One, Zero); break;
                case Cmp.Gt: _w.Emit(Op.Add, T(_rT1), b, a.Negated()); _w.Emit(Op.Cmp, d, TS(_rT1), Zero, One); break;
                case Cmp.Eq: _w.Emit(Op.Add, T(_rT1), a, b.Negated()); _w.Emit(Op.Cmp, d, TS(_rT1) with { Mod = SrcMod.AbsNeg }, One, Zero); break;
                case Cmp.Ne: _w.Emit(Op.Add, T(_rT1), a, b.Negated()); _w.Emit(Op.Cmp, d, TS(_rT1) with { Mod = SrcMod.AbsNeg }, Zero, One); break;
                case Cmp.Lt: Compare(d, Cmp.Gt, b, a); break;
                case Cmp.Le: Compare(d, Cmp.Ge, b, a); break;
            }
        }
        else
        {
            switch (op)
            {
                case Cmp.Ge: _w.Emit(Op.Sge, d, a, b); break;
                case Cmp.Gt: _w.Emit(Op.Slt, d, b, a); break;
                case Cmp.Lt: _w.Emit(Op.Slt, d, a, b); break;
                case Cmp.Le: _w.Emit(Op.Sge, d, b, a); break;
                case Cmp.Eq: _w.Emit(Op.Sge, T(_rT1), a, b); _w.Emit(Op.Sge, T(_rT2), b, a); _w.Emit(Op.Mul, d, TS(_rT1), TS(_rT2)); break;
                case Cmp.Ne: _w.Emit(Op.Slt, T(_rT1), a, b); _w.Emit(Op.Slt, T(_rT2), b, a); _w.Emit(Op.Add, d, TS(_rT1), TS(_rT2)); break;
            }
        }
    }

    // d = (cond >= 0 / > 0 / == 0) ? x : y per component.
    void Select(Dst d, Cmp op, Src cond, Src x, Src y)
    {
        if (_ps)
        {
            switch (op)
            {
                case Cmp.Ge: _w.Emit(Op.Cmp, d, cond, x, y); break;
                case Cmp.Gt: _w.Emit(Op.Cmp, d, cond.Negated(), y, x); break;
                case Cmp.Eq: _w.Emit(Op.Cmp, d, cond.Absolute().Negated(), x, y); break;
                default: throw new InvalidOperationException();
            }
            return;
        }
        Compare(T(_rT3), op, cond, Zero);
        _w.Emit(Op.Add, T(_rT2), x, y.Negated());
        _w.Emit(Op.Mad, d, TS(_rT3), TS(_rT2), y);
    }

    void Floor(Dst d, Src a)
    {
        _w.Emit(Op.Frc, T(_rT1), a);
        _w.Emit(Op.Add, d, a, TS(_rT1).Negated());
    }

    void Trunc(Dst d, Src a)
    {
        Floor(T(_rT2), a.Absolute());
        if (_ps) _w.Emit(Op.Cmp, d, a, TS(_rT2), TS(_rT2).Negated());
        else
        {
            _w.Emit(Op.Sge, T(_rT3), a, Zero);                 // 1 if a >= 0
            _w.Emit(Op.Mad, T(_rT3), TS(_rT3), One, TS(_rT3)); // 2 or 0
            _w.Emit(Op.Add, T(_rT3), TS(_rT3), MinusOne);      // 1 or -1
            _w.Emit(Op.Mul, d, TS(_rT2), TS(_rT3));
        }
    }

    // Kill the pixel if any component of mask (0/1) is set.
    void KillIfAny(Src mask)
    {
        if (!_ps) throw Fail("kill in a vertex shader");
        _w.Emit(Op.Dp4, T(_rT1, 0x1), mask, One);
        Mov(T(_rT1), TX(_rT1).Negated());
        _w.TexKill(T(_rT1));
    }

    void SetA0(Src value, bool floor)
    {
        if (_ps)
        {
            _w.Emit(Op.Add, T(_rT1, 0x1), value, floor ? Zero : Half);
            Floor(T(_rA0f, 0x1), TX(_rT1));
        }
        else
        {
            // mova rounds to nearest, which is floor(x + 0.5).
            if (floor) { _w.Emit(Op.Add, T(_rT1, 0x1), value, Half.Negated()); value = TX(_rT1); }
            _w.Emit(Op.Mova, new Dst(RegType.Addr, 0, 0x1), value);
        }
    }

    void SetPredicate(Cmp op, Src a, Src b) => Compare(T(_rPred, 0x1), op, a.Rep(0), b.Rep(0));

    // ------------------------------------------------------------ control flow


    // The Xenos predicate p0 lives in _rPred.x as 1/0. MojoShader's SPIR-V output mishandles writes
    // to the SM3 predicate register in pixel shaders (it treats p0 as a scalar and extracts a float from
    // a bool vector), so the translator never uses it: setp becomes a compare, `if p0` becomes ifc.
    void IfPredicate(bool whenTrue) => _w.EmitNoDst(Op.Ifc, (int)(whenTrue ? Cmp.Ne : Cmp.Eq), TX(_rPred), Zero);

    void IfBool(int b, bool whenTrue)
    {
        _w.EmitNoDst(Op.If, 0, new Src(RegType.ConstBool, b, 0));
        if (!whenTrue) _w.Emit(Op.Else);
    }

    void EndIf() => _w.Emit(Op.EndIf);

    // Forward jumps: _rSkip.x holds the control-flow index a taken jump is heading to (0 = none). Every
    // block runs only while it is 0, and reaching the target clears it. This handles any arrangement of
    // forward jumps, including the if/else pattern whose regions overlap (jump to the else, and a jump
    // over the else at the end of the then-part), which a simple nesting of `if`s gets wrong.
    readonly Dictionary<int, Src> _targetConst = [];

    void Guarded(Action emit)
    {
        if (_rSkip < 0) { emit(); return; }
        _w.EmitNoDst(Op.Ifc, (int)Cmp.Eq, TX(_rSkip), Zero);
        emit();
        EndIf();
    }

    void Body()
    {
        var cfs = CfInstruction.ReadAll(_s.Code);
        int loopDepth = 0;
        var loopDepthAt = new Dictionary<int, int>();
        for (int idx = 0; idx < cfs.Count; idx++)
        {
            var cf = cfs[idx];
            if (_targetConst.TryGetValue(idx, out var here))
            {
                _w.EmitNoDst(Op.Ifc, (int)Cmp.Eq, TX(_rSkip), here);
                Mov(T(_rSkip, 0x1), Zero);
                EndIf();
            }
            loopDepthAt[idx] = loopDepth;
            switch (cf.Opcode)
            {
                case CfOpcode.Exec:
                case CfOpcode.ExecEnd:
                    Guarded(() => EmitBlock(cf));
                    break;
                case CfOpcode.CondExec:
                case CfOpcode.CondExecEnd:
                    Guarded(() => { IfBool(cf.BoolAddress, cf.Condition); EmitBlock(cf); EndIf(); });
                    break;
                case CfOpcode.CondExecPred:
                case CfOpcode.CondExecPredEnd:
                case CfOpcode.CondExecPredClean:
                case CfOpcode.CondExecPredCleanEnd:
                    Guarded(() => { IfPredicate(cf.Condition); EmitBlock(cf); EndIf(); });
                    break;
                case CfOpcode.LoopStart:
                    if (_rLoop >= 0) Mov(T(_rLoop, 0x1), Zero);
                    _w.EmitNoDst(Op.Loop, 0, new Src(RegType.Loop, 0), new Src(RegType.ConstInt, cf.LoopId));
                    loopDepth++;
                    break;
                case CfOpcode.LoopEnd:
                    if (((cf.Lo >> 21) & 1) != 0)
                        // Predicated break at loop end: leave the loop when p0 == condition.
                        Guarded(() => _w.EmitNoDst(Op.BreakC, (int)(cf.Condition ? Cmp.Ne : Cmp.Eq), TX(_rPred), Zero));
                    if (_rLoop >= 0) _w.Emit(Op.Add, T(_rLoop, 0x1), TX(_rLoop), One);
                    _w.Emit(Op.EndLoop);
                    loopDepth--;
                    break;
                case CfOpcode.CondJmp:
                {
                    var target = _targetConst[cf.TargetAddress];
                    // Jump when p0 == condition.
                    Guarded(() => { IfPredicate(cf.Condition); Mov(T(_rSkip, 0x1), target); EndIf(); });
                    break;
                }
                case CfOpcode.Nop:
                case CfOpcode.Alloc:
                case CfOpcode.MarkVsFetchDone:
                    break;
                default:
                    throw Fail($"control flow {cf.Opcode}");
            }
            if (cf.IsEnd)
            {
                if (loopDepth != 0) throw Fail("program end inside a loop");
                break;
            }
        }
        // A jump must stay within its loop (no jumping into or out of one).
        foreach (var (cf, idx) in cfs.Select((c, i) => (c, i)).Where(x => x.c.Opcode == CfOpcode.CondJmp && loopDepthAt.ContainsKey(x.i)))
            if (loopDepthAt.TryGetValue(cf.TargetAddress, out int d) && d != loopDepthAt[idx]) throw Fail("jump across a loop boundary");
    }

    void EmitBlock(CfInstruction cf)
    {
        foreach (var (ins, fetch, address) in Instructions(cf))
        {
            if (fetch) EmitFetch(ins, address);
            else EmitAlu(ins);
        }
    }

    // ------------------------------------------------------------ fetch

    void EmitFetch(XenosInstruction ins, int address)
    {
        bool predicated = ins.FetchPredicated;
        if (predicated) IfPredicate(((ins.W2 >> 31) & 1) != 0);
        if (ins.FetchOpcode == 0) VertexFetch(ins, address);
        else if (ins.FetchOpcode == 1) TextureFetch(ins);
        else throw Fail($"fetch opcode {ins.FetchOpcode}");
        if (predicated) EndIf();
    }

    void ApplyFetchSwizzle(int dst, Src source, int dstSwizzle)
    {
        int moveMask = 0, swizzle = 0;
        for (int i = 0; i < 4; i++)
        {
            int sel = (dstSwizzle >> (i * 3)) & 7;
            if (sel < 4) { moveMask |= 1 << i; swizzle |= source.Component(sel) << (i * 2); }
        }
        if (moveMask != 0) Mov(T(dst, moveMask), source with { Swizzle = swizzle });
        for (int i = 0; i < 4; i++)
        {
            int sel = (dstSwizzle >> (i * 3)) & 7;
            if (sel == 4) Mov(T(dst, 1 << i), Zero);
            else if (sel == 5) Mov(T(dst, 1 << i), One);
        }
    }

    void VertexFetch(XenosInstruction ins, int address)
    {
        if (_ps) throw Fail("vertex fetch in a pixel shader");
        if (!_vfetchInput.TryGetValue(address, out int v)) throw Fail($"vertex fetch at {address} has no input element");
        ApplyFetchSwizzle(ins.FetchDstRegister, new Src(RegType.Input, v), ins.FetchDstSwizzle);
    }

    void TextureFetch(XenosInstruction ins)
    {
        if (ins.TfetchOffsetX != 0 || ins.TfetchOffsetY != 0) throw Fail("texture fetch offsets");
        if (ins.TfetchLodBias != 0 || ins.TfetchUseRegLod || ins.TfetchUseRegGradients) throw Fail("texture fetch LOD controls");
        int sampler = _samplerMap[ins.FetchConstIndex];
        int src = ins.FetchSrcRegister, sw = ins.TfetchSrcSwizzle;
        int coordSwizzle = (sw & 3) | ((sw >> 2) & 3) << 2 | ((sw >> 4) & 3) << 4 | ((sw >> 4) & 3) << 6;
        if (_samplerType[ins.FetchConstIndex] == DeclTexture.Cube && _cubeValid)
            Mov(T(_rT2, 0x7), TS(_rCube));
        else
            Mov(T(_rT2, 0x7), src <= _maxTemp ? TS(src, coordSwizzle) : Zero);
        if (_ps)
            _w.Emit(Op.Tex, T(_rT1), TS(_rT2), new Src(RegType.Sampler, sampler));
        else
        {
            Mov(T(_rT2, 0x8), Zero);                                   // LOD 0
            _w.Emit(Op.TexLdl, T(_rT1), TS(_rT2), new Src(RegType.Sampler, sampler));
        }
        ApplyFetchSwizzle(ins.FetchDstRegister, TS(_rT1), ins.FetchDstSwizzle);
    }

    // ------------------------------------------------------------ ALU

    void EmitAlu(XenosInstruction ins)
    {
        bool predicated = ins.AluPredicated;
        if (predicated) IfPredicate(ins.PredicateCondition);

        int vop = ins.VectorOpcode, sop = ins.ScalarOpcode;
        bool vectorWrites = ins.VectorWriteMask != 0 || vop is >= 20 and <= 27 || vop == 29;
        if (vectorWrites) VectorOp(ins, vop);
        ScalarOp(ins, sop);

        if (vop == 29) SetA0(Operand_(ins, Operand.V0, _rRel0).Rep(3), floor: false);   // MaxA: a0 from src0.w
        if (sop == 23) SetA0(Operand_(ins, Operand.S0, _rRel0), floor: false);         // MaxAs
        if (sop == 24) SetA0(Operand_(ins, Operand.S0, _rRel0), floor: true);          // MaxAsf

        WriteResults(ins);
        if (predicated) EndIf();
    }

    void VectorOp(XenosInstruction ins, int op)
    {
        Src A() => Operand_(ins, Operand.V0, _rRel0);
        Src B() => Operand_(ins, Operand.V1, _rRel1);
        Src C() => Operand_(ins, Operand.V2, _rRel0);
        var v = T(_rV);
        switch (op)
        {
            case 0: { var a = A(); var b = B(); _w.Emit(Op.Add, v, a, b); break; }
            case 1: { var a = A(); var b = B(); _w.Emit(Op.Mul, v, a, b); break; }
            case 2: case 29: { var a = A(); var b = B(); _w.Emit(Op.Max, v, a, b); break; }
            case 3: { var a = A(); var b = B(); _w.Emit(Op.Min, v, a, b); break; }
            case 4: { var a = A(); var b = B(); Compare(v, Cmp.Eq, a, b); break; }
            case 5: { var a = A(); var b = B(); Compare(v, Cmp.Gt, a, b); break; }
            case 6: { var a = A(); var b = B(); Compare(v, Cmp.Ge, a, b); break; }
            case 7: { var a = A(); var b = B(); Compare(v, Cmp.Ne, a, b); break; }
            case 8: _w.Emit(Op.Frc, v, A()); break;
            case 9: Trunc(v, A()); break;
            case 10: Floor(v, A()); break;
            case 11:
            {
                // Three operands may need two relative-constant scratch registers; the third uses rT2.
                var a = A(); var b = B();
                var c = Operand_(ins, Operand.V2, _rT2);
                _w.Emit(Op.Mad, v, a, b, c);
                break;
            }
            case 12: case 13: case 14:
            {
                var a = A(); var b = B();
                var c = Operand_(ins, Operand.V2, _rT2);
                if (_ps) Select(v, op == 12 ? Cmp.Eq : op == 13 ? Cmp.Ge : Cmp.Gt, a, b, c);
                else
                {
                    Mov(T(_rS), c);   // keep c safe from Select's temporaries (rS is rewritten by ScalarOp later)
                    Select(v, op == 12 ? Cmp.Eq : op == 13 ? Cmp.Ge : Cmp.Gt, a, b, TS(_rS));
                }
                break;
            }
            case 15: { var a = A(); var b = B(); _w.Emit(Op.Dp4, v, a, b); break; }
            case 16: { var a = A(); var b = B(); _w.Emit(Op.Dp3, v, a, b); break; }
            case 17:
            {
                var a = A(); var b = B();
                var c = Operand_(ins, Operand.V2, _rT2);
                if (_ps) _w.Emit(Op.Dp2Add, v, a, b, c.Rep(0));
                else
                {
                    _w.Emit(Op.Mul, T(_rT1), a, b);
                    _w.Emit(Op.Add, T(_rT1, 0x1), TX(_rT1), TS(_rT1, Src.Replicate(1)));
                    _w.Emit(Op.Add, v, TX(_rT1), c.Rep(0));
                }
                break;
            }
            case 18:
            {
                // Cube: remember the direction for the cube texture fetch that follows.
                int r = ins.SrcRegister(1) & 0x3F;
                if (r <= _maxTemp && _rCube >= 0) { Mov(T(_rCube, 0x7), TS(r)); _cubeValid = true; }
                Mov(v, Zero);
                break;
            }
            case 19:
            {
                var a = A();
                _w.Emit(Op.Max, T(_rT1), a, a.Swz(1, 2, 3, 0));
                _w.Emit(Op.Max, v, TS(_rT1), TS(_rT1, 2 | 3 << 2 | 0 << 4 | 1 << 6));
                break;
            }
            case 20: case 21: case 22: case 23:
            {
                // setp_*_push: p0 = src0.w == 0 && src1.w op 0; dest = (src0.x == 0 && src1.x op 0) ? 0 : src0.x + 1.
                var a = A(); var b = B();
                Cmp cmp = op switch { 20 => Cmp.Eq, 21 => Cmp.Ne, 22 => Cmp.Gt, _ => Cmp.Ge };
                Compare(T(_rT3), Cmp.Eq, a, Zero);
                Mov(T(_rS), TS(_rT3));
                Compare(T(_rT3), cmp, b, Zero);
                _w.Emit(Op.Mul, T(_rS), TS(_rS), TS(_rT3));
                SetPredicate(Cmp.Ne, TS(_rS, Src.Replicate(3)), Zero);
                _w.Emit(Op.Add, T(_rT3, 0x1), a.Rep(0), One);
                _w.Emit(Op.Add, T(_rT2, 0x1), One, TX(_rS).Negated());
                _w.Emit(Op.Mul, v, TX(_rT3), TX(_rT2));
                break;
            }
            case 24: case 25: case 26: case 27:
            {
                var a = A(); var b = B();
                Compare(T(_rT3), op switch { 24 => Cmp.Eq, 25 => Cmp.Gt, 26 => Cmp.Ge, _ => Cmp.Ne }, a, b);
                _w.Emit(Op.Dp4, T(_rS, 0x1), TS(_rT3), One);
                Select(v, Cmp.Gt, TX(_rS), One, Zero);
                KillIfAny(TS(_rT3));
                break;
            }
            case 28:
            {
                var a = A(); var b = B();
                if (!_ps) _w.Emit(Op.Dst, v, a, b);
                else
                {
                    Mov(T(_rV, 0x1), One);
                    _w.Emit(Op.Mul, T(_rV, 0x2), a, b);
                    Mov(T(_rV, 0x4), a);
                    Mov(T(_rV, 0x8), b);
                }
                break;
            }
            default: throw Fail($"vector opcode {op}");
        }
    }

    void ScalarOp(XenosInstruction ins, int op)
    {
        if (op == 50) { Mov(T(_rS, 0x1), TX(_rPs)); return; }   // retain_prev
        Src A() => Operand_(ins, Operand.S0, _rRel0);
        Src B() => Operand_(ins, Operand.S1, _rRel1);
        var s = T(_rS, 0x1);
        var ps = TX(_rPs);
        switch (op)
        {
            case 0: _w.Emit(Op.Add, s, A(), B()); break;
            case 1: _w.Emit(Op.Add, s, A(), ps); break;
            case 2: _w.Emit(Op.Mul, s, A(), B()); break;
            case 3: case 4: _w.Emit(Op.Mul, s, A(), ps); break;
            case 5: case 23: case 24: _w.Emit(Op.Max, s, A(), B()); break;
            case 6: _w.Emit(Op.Min, s, A(), B()); break;
            case 7: Compare(s, Cmp.Eq, A(), Zero); break;
            case 8: Compare(s, Cmp.Gt, A(), Zero); break;
            case 9: Compare(s, Cmp.Ge, A(), Zero); break;
            case 10: Compare(s, Cmp.Ne, A(), Zero); break;
            case 11: _w.Emit(Op.Frc, s, A()); break;
            case 12: Trunc(s, A()); break;
            case 13: Floor(s, A()); break;
            case 14: _w.Emit(Op.Exp, s, A()); break;
            case 15: case 16: _w.Emit(Op.Log, s, A()); break;
            case 17: case 18: case 19: _w.Emit(Op.Rcp, s, A()); break;
            case 20: case 21: case 22: _w.Emit(Op.Rsq, s, A()); break;
            case 25: _w.Emit(Op.Add, s, A(), B().Negated()); break;
            case 26: _w.Emit(Op.Add, s, A(), ps.Negated()); break;
            case 27: { var a = A(); Compare(s, Cmp.Ne, a, Zero); SetPredicate(Cmp.Eq, a, Zero); break; }
            case 28: { var a = A(); Compare(s, Cmp.Eq, a, Zero); SetPredicate(Cmp.Ne, a, Zero); break; }
            case 29: { var a = A(); Compare(s, Cmp.Le, a, Zero); SetPredicate(Cmp.Gt, a, Zero); break; }
            case 30: { var a = A(); Compare(s, Cmp.Lt, a, Zero); SetPredicate(Cmp.Ge, a, Zero); break; }
            case 31:
            {
                // setp_inv: p0 = a == 1; dest = a == 1 ? 0 : (a == 0 ? 1 : a)
                var a = A();
                Mov(T(_rS, 0x1), a);
                SetPredicate(Cmp.Eq, TX(_rS), One);
                Compare(T(_rT3, 0x1), Cmp.Eq, TX(_rS), Zero);            // a == 0
                _w.Emit(Op.Add, T(_rT2, 0x1), One, TX(_rS).Negated());   // 1 - a
                _w.Emit(Op.Mad, T(_rT2, 0x1), TX(_rT3), TX(_rT2), TX(_rS)); // a == 0 ? 1 : a
                Compare(T(_rT3, 0x1), Cmp.Ne, TX(_rS), One);             // a != 1
                _w.Emit(Op.Mul, s, TX(_rT2), TX(_rT3));
                break;
            }
            case 32:
            {
                // setp_pop: p0 = a - 1 <= 0; dest = p0 ? 0 : a - 1
                _w.Emit(Op.Add, T(_rT3, 0x1), A(), MinusOne);
                SetPredicate(Cmp.Le, TX(_rT3), Zero);
                Compare(T(_rT2, 0x1), Cmp.Gt, TX(_rT3), Zero);
                _w.Emit(Op.Mul, s, TX(_rT3), TX(_rT2));
                break;
            }
            case 33: SetPredicate(Cmp.Ne, Zero, Zero); Mov(s, Trig(3)); break;   // setp_clr: p0 = 0, dest = FLT_MAX
            case 34: { var a = A(); Mov(s, a); SetPredicate(Cmp.Eq, a, Zero); break; }   // setp_rstr
            case 35: case 36: case 37: case 38: case 39:
            {
                var a = A();
                if (op == 39) Compare(s, Cmp.Eq, a, One);
                else Compare(s, op switch { 35 => Cmp.Eq, 36 => Cmp.Gt, 37 => Cmp.Ge, _ => Cmp.Ne }, a, Zero);
                KillIfAny(TX(_rS));
                break;
            }
            case 40: _w.Emit(Op.Rsq, T(_rT1, 0x1), A()); _w.Emit(Op.Rcp, s, TX(_rT1)); break;
            case 42: case 43: _w.Emit(Op.Mul, s, Operand_(ins, Operand.SC0, _rRel0), Operand_(ins, Operand.SC1, _rRel1)); break;
            case 44: case 45: _w.Emit(Op.Add, s, Operand_(ins, Operand.SC0, _rRel0), Operand_(ins, Operand.SC1, _rRel1)); break;
            case 46: case 47: _w.Emit(Op.Add, s, Operand_(ins, Operand.SC0, _rRel0), Operand_(ins, Operand.SC1, _rRel1).Negated()); break;
            case 48: case 49:
            {
                // Range-reduce to [-pi, pi] for sincos.
                _w.Emit(Op.Mad, T(_rT1, 0x1), A(), Trig(0), Half);
                _w.Emit(Op.Frc, T(_rT1, 0x1), TX(_rT1));
                _w.Emit(Op.Mad, T(_rT1, 0x1), TX(_rT1), Trig(1), Trig(2));
                _w.Emit(Op.SinCos, T(_rT2, 0x3), TX(_rT1));
                Mov(s, TS(_rT2, Src.Replicate(op == 48 ? 1 : 0)));
                break;
            }
            default: throw Fail($"scalar opcode {op}");
        }
        if (ins.ScalarSaturate) Mov(T(_rS, 0x1).Saturated(), TX(_rS));
    }

    void WriteResults(XenosInstruction ins)
    {
        int vmask = ins.VectorWriteMask, smask = ins.ScalarWriteMask;
        Mov(T(_rPs, 0x1), TX(_rS));
        if (!ins.Export)
        {
            if (vmask != 0) Mov(T(ins.VectorDest, vmask).Saturated(ins.VectorSaturate), TS(_rV));
            if (smask != 0) Mov(T(ins.ScalarDest, smask), TX(_rPs));
            return;
        }

        Dst target;
        int dest = ins.VectorDest;
        if (_ps)
        {
            if (dest is >= 0 and <= 3) target = new Dst(RegType.ColorOut, dest);
            else if (dest == 61) target = new Dst(RegType.DepthOut, 0);
            else throw Fail($"pixel export {dest}");
        }
        else
        {
            if (dest == 62) target = new Dst(RegType.Output, 0);
            else if (dest == 63) return;                                  // point size / edge flag: unused
            else if (_exportOutput.TryGetValue(dest, out int o)) target = new Dst(RegType.Output, o);
            else throw Fail($"vertex export {dest} has no interpolator");
        }

        int vectorPart = vmask & ~smask, scalarPart = smask & ~vmask, onePart = vmask & smask;
        int zeroPart = ins.ScalarDestRelative ? 0xF & ~(vmask | smask) : 0;
        if (target.Type == RegType.DepthOut)
        {
            // oDepth is a single value: take component x of whichever result writes it.
            var value = (vectorPart & 1) != 0 ? TX(_rV) : (scalarPart & 1) != 0 ? TX(_rPs) : (onePart & 1) != 0 ? One : Zero;
            if (((vectorPart | scalarPart | onePart | zeroPart) & 1) != 0)
                Mov(target.Masked(0x1).Saturated((vectorPart & 1) != 0 && ins.VectorSaturate), value);
            return;
        }
        if (vectorPart != 0) Mov(target.Masked(vectorPart).Saturated(ins.VectorSaturate), TS(_rV));
        if (scalarPart != 0) Mov(target.Masked(scalarPart), TX(_rPs));
        if (onePart != 0) Mov(target.Masked(onePart), One);
        if (zeroPart != 0) Mov(target.Masked(zeroPart), Zero);
    }

    // ------------------------------------------------------------

    public byte[] Run()
    {
        Analyse();
        Header();
        Prologue();
        Body();
        // Developer aid: overwrite the colour output with a flat colour to identify which effect draws what.
        // In the G-buffer passes the diffuse colour is target 2 (target 0 holds normals).
        if (_cTint >= 0)
        {
            int target = (_s.PixelOutputs & 4) != 0 ? 2 : (_s.PixelOutputs & 1) != 0 ? 0 : -1;
            if (target >= 0) Mov(new Dst(RegType.ColorOut, target, 0x7), new Src(RegType.Const, _cTint));
        }
        return _w.Finish();
    }
}
