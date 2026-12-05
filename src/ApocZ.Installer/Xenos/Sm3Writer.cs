using System.Text;

namespace ApocZ.Installer.Xenos;

// Direct3D 9 shader bytecode (vs_3_0 / ps_3_0) writer: the token format MojoShader reads.

public enum RegType
{
    Temp = 0, Input = 1, Const = 2, Addr = 3, RastOut = 4, AttrOut = 5, Output = 6, ConstInt = 7,
    ColorOut = 8, DepthOut = 9, Sampler = 10, ConstBool = 14, Loop = 15, Misc = 17, Label = 18, Predicate = 19,
}

public enum Op
{
    Nop = 0, Mov = 1, Add = 2, Sub = 3, Mad = 4, Mul = 5, Rcp = 6, Rsq = 7, Dp3 = 8, Dp4 = 9, Min = 10, Max = 11,
    Slt = 12, Sge = 13, Exp = 14, Log = 15, Dst = 17, Frc = 19, Loop = 27, EndLoop = 29, Dcl = 31, Abs = 35,
    SinCos = 37, If = 40, Ifc = 41, Else = 42, EndIf = 43, BreakC = 45, Mova = 46, DefB = 47, DefI = 48, TexKill = 65, Tex = 66,
    Def = 81, Cmp = 88, Dp2Add = 90, Setp = 94, TexLdl = 95, BreakP = 96,
}

public enum Cmp { Gt = 1, Eq = 2, Ge = 3, Lt = 4, Ne = 5, Le = 6 }

public enum SrcMod { None = 0, Neg = 1, Abs = 11, AbsNeg = 12, Not = 13 }

public enum DeclTexture { Tex2D = 2, Cube = 3, Volume = 4 }

public readonly record struct Dst(RegType Type, int Num, int Mask = 0xF, bool Sat = false)
{
    public Dst Masked(int mask) => this with { Mask = mask };
    public Dst Saturated(bool sat = true) => this with { Sat = sat };
}

/// <summary>Source operand. Swizzle is 4 two-bit component selectors (x in bits 0-1). Rel: relative
/// addressing register (a0 or aL) and component.</summary>
public readonly record struct Src(RegType Type, int Num, int Swizzle = 0xE4, SrcMod Mod = SrcMod.None,
                                  RegType? RelType = null, int RelNum = 0, int RelComponent = 0)
{
    public const int Identity = 0xE4;
    public static int Replicate(int c) => c | c << 2 | c << 4 | c << 6;
    public Src Rep(int c) => this with { Swizzle = Replicate(Component(c)) };
    /// <summary>Which source component ends up in output component i.</summary>
    public int Component(int i) => (Swizzle >> (i * 2)) & 3;
    public Src Swz(int a, int b, int c, int d) => this with { Swizzle = Component(a) | Component(b) << 2 | Component(c) << 4 | Component(d) << 6 };
    public Src Negated() => this with { Mod = Mod switch { SrcMod.None => SrcMod.Neg, SrcMod.Neg => SrcMod.None, SrcMod.Abs => SrcMod.AbsNeg, SrcMod.AbsNeg => SrcMod.Abs, _ => throw new InvalidOperationException() } };
    public Src Absolute() => this with { Mod = Mod is SrcMod.Neg or SrcMod.AbsNeg ? SrcMod.AbsNeg : SrcMod.Abs };
}

public sealed class Sm3Writer
{
    readonly List<uint> _tokens = [];
    readonly bool _pixel;

    public Sm3Writer(bool pixel)
    {
        _pixel = pixel;
        _tokens.Add(pixel ? 0xFFFF0300u : 0xFFFE0300u);
    }

    public uint Version => _tokens[0];

    static uint TypeBits(RegType t) => (((uint)t & 7) << 28) | ((((uint)t >> 3) & 3) << 11);

    static uint DstToken(Dst d) => 0x80000000u | (uint)d.Num | TypeBits(d.Type) | (uint)d.Mask << 16 | (d.Sat ? 1u << 20 : 0);

    void AddSrc(Src s)
    {
        uint t = 0x80000000u | (uint)s.Num | TypeBits(s.Type) | (uint)s.Swizzle << 16 | (uint)s.Mod << 24;
        if (s.RelType is { } rel)
        {
            _tokens.Add(t | 1u << 13);
            _tokens.Add(0x80000000u | (uint)s.RelNum | TypeBits(rel) | (uint)Src.Replicate(s.RelComponent) << 16);
        }
        else _tokens.Add(t);
    }

    static int SrcLength(Src s) => s.RelType is null ? 1 : 2;

    void Instr(Op op, int control, int length) => _tokens.Add((uint)op | (uint)control << 16 | (uint)length << 24);

    public void Emit(Op op, Dst dst, params Src[] srcs) => Emit(op, 0, dst, srcs);

    public void Emit(Op op, int control, Dst dst, params Src[] srcs)
    {
        Instr(op, control, 1 + srcs.Sum(SrcLength));
        _tokens.Add(DstToken(dst));
        foreach (var s in srcs) AddSrc(s);
    }

    /// <summary>Instruction with sources only (if, loop, ...).</summary>
    public void EmitNoDst(Op op, int control, params Src[] srcs)
    {
        Instr(op, control, srcs.Sum(SrcLength));
        foreach (var s in srcs) AddSrc(s);
    }

    public void Emit(Op op) => Instr(op, 0, 0);

    public void TexKill(Dst reg)
    {
        Instr(Op.TexKill, 0, 1);
        _tokens.Add(DstToken(reg));
    }

    /// <summary>dcl_usageN for an input/output register.</summary>
    public void Dcl(DeclUsage usage, int index, Dst reg)
    {
        Instr(Op.Dcl, 0, 2);
        _tokens.Add(0x80000000u | (uint)usage | (uint)index << 16);
        _tokens.Add(DstToken(reg));
    }

    public void DclSampler(DeclTexture type, int num)
    {
        Instr(Op.Dcl, 0, 2);
        _tokens.Add(0x80000000u | (uint)type << 27);
        _tokens.Add(DstToken(new Dst(RegType.Sampler, num)));
    }

    public void DclMisc(int num, int mask)   // vPos = 0, vFace = 1
    {
        Instr(Op.Dcl, 0, 2);
        _tokens.Add(0x80000000u);
        _tokens.Add(DstToken(new Dst(RegType.Misc, num, mask)));
    }

    public void Def(int reg, uint x, uint y, uint z, uint w)
    {
        Instr(Op.Def, 0, 5);
        _tokens.Add(DstToken(new Dst(RegType.Const, reg)));
        _tokens.AddRange([x, y, z, w]);
    }

    public void Def(int reg, float x, float y, float z, float w) =>
        Def(reg, BitConverter.SingleToUInt32Bits(x), BitConverter.SingleToUInt32Bits(y), BitConverter.SingleToUInt32Bits(z), BitConverter.SingleToUInt32Bits(w));

    public void DefI(int reg, int x, int y, int z, int w)
    {
        Instr(Op.DefI, 0, 5);
        _tokens.Add(DstToken(new Dst(RegType.ConstInt, reg)));
        _tokens.AddRange([(uint)x, (uint)y, (uint)z, (uint)w]);
    }

    public void Comment(byte[] data)
    {
        int words = (data.Length + 3) / 4;
        _tokens.Add(0xFFFEu | (uint)words << 16);
        var padded = new byte[words * 4];
        data.CopyTo(padded, 0);
        for (int i = 0; i < words; i++) _tokens.Add(BitConverter.ToUInt32(padded, i * 4));
    }

    public byte[] Finish()
    {
        _tokens.Add(0x0000FFFF);
        var bytes = new byte[_tokens.Count * 4];
        for (int i = 0; i < _tokens.Count; i++) BitConverter.TryWriteBytes(bytes.AsSpan(i * 4), _tokens[i]);
        return bytes;
    }

    /// <summary>Builds a CTAB comment payload (D3DXSHADER_CONSTANTTABLE, little-endian).</summary>
    public static byte[] ConstantTable(uint version, string target, IReadOnlyList<(string Name, int Set, int Index, int Count, XenosType Type)> constants)
    {
        var body = new MemoryStream();
        var w = new BinaryWriter(body);
        var fixups = new List<(long At, Func<uint> Value)>();
        var strings = new Dictionary<string, uint>();
        var tail = new MemoryStream();
        var tw = new BinaryWriter(tail);
        const int header = 28, infoSize = 20;
        int tailBase = header + constants.Count * infoSize;

        uint Str(string s)
        {
            if (strings.TryGetValue(s, out uint at)) return at;
            at = (uint)(tailBase + tail.Length);
            tw.Write(Encoding.ASCII.GetBytes(s + "\0"));
            while (tail.Length % 4 != 0) tw.Write((byte)0);
            return strings[s] = at;
        }

        uint Type(XenosType t)
        {
            var memberOffsets = t.Members.Select(m => (Name: Str(m.Name), Type: Type(m.Type))).ToList();
            uint membersAt = 0;
            if (memberOffsets.Count > 0)
            {
                membersAt = (uint)(tailBase + tail.Length);
                foreach (var (n, ty) in memberOffsets) { tw.Write(n); tw.Write(ty); }
            }
            uint at = (uint)(tailBase + tail.Length);
            tw.Write(t.Class); tw.Write(t.Type); tw.Write(t.Rows); tw.Write(t.Columns); tw.Write(t.Elements);
            tw.Write((ushort)t.Members.Count); tw.Write(membersAt);
            return at;
        }

        uint creator = Str("ApocZ-Native Xenos translator");
        uint targetAt = Str(target);
        var infos = constants.Select(c => (Name: Str(c.Name), c.Set, c.Index, c.Count, Type: Type(c.Type))).ToList();

        w.Write(header); w.Write(creator); w.Write(version); w.Write(constants.Count); w.Write(header); w.Write(0); w.Write(targetAt);
        foreach (var c in infos)
        {
            w.Write(c.Name); w.Write((ushort)c.Set); w.Write((ushort)c.Index); w.Write((ushort)c.Count); w.Write((ushort)0);
            w.Write(c.Type); w.Write(0);
        }
        w.Write(tail.ToArray());

        var result = new MemoryStream();
        result.Write("CTAB"u8);
        result.Write(body.ToArray());
        return result.ToArray();
    }
}
