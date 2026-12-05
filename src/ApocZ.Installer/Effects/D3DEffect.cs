using System.Buffers.Binary;
using System.Text;

namespace ApocZ.Installer.Effects;

// In-memory model of a Direct3D 9 effect binary ("fx_2_0"), the container XNA 4.0 compiles
// .fx files into. The Xbox 360 variant is the same layout in big-endian byte order with Xenos
// shader microcode inside. FNA (MojoShader) reads the little-endian PC variant with SM1-3 bytecode.

public enum SymbolClass : uint { Scalar, Vector, MatrixRows, MatrixColumns, Object, Struct }

public enum SymbolType : uint
{
    Void, Bool, Int, Float, String, Texture, Texture1D, Texture2D, Texture3D, TextureCube,
    Sampler, Sampler1D, Sampler2D, Sampler3D, SamplerCube, PixelShader, VertexShader,
}

public sealed class EffectStructMember
{
    public SymbolType Type; public SymbolClass Class; public string? Name; public string? Semantic;
    public uint Elements, Columns, Rows;
}

public sealed class EffectSamplerState
{
    public uint Type;      // 0xA0 | MOJOSHADER_samplerStateType (0xA4 = Texture)
    public uint Unknown;
    public EffectValue Value = new();
}

public sealed class EffectValue
{
    public SymbolType Type; public SymbolClass Class;
    public string? Name; public string? Semantic;
    public uint Elements, Columns, Rows;
    public List<EffectStructMember> Members = [];

    public byte[] Data = [];                       // numeric / struct payload, little-endian
    public uint[] ObjectIndices = [];              // object-class (non-sampler) values
    public List<EffectSamplerState> SamplerStates = []; // sampler values

    public bool IsSampler => Class == SymbolClass.Object && Type is >= SymbolType.Sampler and <= SymbolType.SamplerCube;

    public override string ToString()
    {
        string shape = Class switch
        {
            SymbolClass.Scalar or SymbolClass.Vector or SymbolClass.MatrixRows or SymbolClass.MatrixColumns =>
                $"{Type}{(Columns > 1 || Rows > 1 ? $"{Rows}x{Columns}" : "")}",
            SymbolClass.Struct => $"struct{{{string.Join(", ", Members.Select(m => $"{m.Type}{m.Rows}x{m.Columns} {m.Name}"))}}}",
            _ => Type.ToString(),
        };
        return $"{shape}{(Elements > 0 ? $"[{Elements}]" : "")} {Name}{(Semantic != null ? " : " + Semantic : "")}";
    }
}

public sealed class EffectAnnotatedValue
{
    public uint Flags;
    public List<EffectValue> Annotations = [];
    public EffectValue Value = new();
}

public sealed class EffectState
{
    public uint Type;      // index into the D3DX effect state table (render states, shaders, ...)
    public uint Unknown;
    public EffectValue Value = new();
}

public sealed class EffectPass
{
    public string? Name;
    public List<EffectValue> Annotations = [];
    public List<EffectState> States = [];
}

public sealed class EffectTechnique
{
    public string? Name;
    public List<EffectValue> Annotations = [];
    public List<EffectPass> Passes = [];
}

/// <summary>Data blob attached to an object slot (shader bytecode, string, texture name).</summary>
public sealed class EffectObjectData
{
    public bool Large;
    // Large objects only: which state the object is bound to. Technique = -1 means a parameter's sampler state.
    public int Technique; public uint Pass; public uint Unknown; public uint State; public uint Kind;
    public uint Index;     // small objects: object index
    public byte[] Data = [];
}

public sealed class D3DEffect
{
    public const uint StateVertexShader = 146, StatePixelShader = 147; // D3DX effect state table indices

    public List<EffectAnnotatedValue> Parameters = [];
    public List<EffectTechnique> Techniques = [];
    public uint HeaderUnknown;
    public uint ObjectCount;
    public List<EffectObjectData> Objects = [];

    // ------------------------------------------------------------------ reading

    public static D3DEffect Read(byte[] bytes)
    {
        var r = new Reader(bytes);
        int start = 0;
        uint token = r.U32(0);
        bool bigEndian = false;
        if (token != 0xBCF00BCF && token != 0xFEFF0901)
        {
            r.BigEndian = bigEndian = true;
            token = r.U32(0);
        }
        if (token == 0xBCF00BCF) start = (int)r.U32(4);         // XNA wrapper header; skip it
        if (r.U32(start) != 0xFEFF0901) throw new InvalidDataException("Not an fx_2_0 effect");
        uint offset = r.U32(start + 4);
        int @base = start + 8;
        r.Base = @base;
        int p = @base + (int)offset;

        var fx = new D3DEffect();
        uint numParams = r.U32(p), numTech = r.U32(p + 4);
        fx.HeaderUnknown = r.U32(p + 8);
        fx.ObjectCount = r.U32(p + 12);
        p += 16;

        for (int i = 0; i < numParams; i++)
        {
            uint typeOff = r.U32(p), valOff = r.U32(p + 4), flags = r.U32(p + 8), numAnnos = r.U32(p + 12);
            p += 16;
            var param = new EffectAnnotatedValue { Flags = flags };
            for (int a = 0; a < numAnnos; a++, p += 8) param.Annotations.Add(r.Value(r.U32(p), r.U32(p + 4)));
            param.Value = r.Value(typeOff, valOff);
            fx.Parameters.Add(param);
        }

        for (int t = 0; t < numTech; t++)
        {
            var tech = new EffectTechnique { Name = r.String(r.U32(p)) };
            uint numAnnos = r.U32(p + 4), numPasses = r.U32(p + 8);
            p += 12;
            for (int a = 0; a < numAnnos; a++, p += 8) tech.Annotations.Add(r.Value(r.U32(p), r.U32(p + 4)));
            for (int pi = 0; pi < numPasses; pi++)
            {
                var pass = new EffectPass { Name = r.String(r.U32(p)) };
                uint pAnnos = r.U32(p + 4), pStates = r.U32(p + 8);
                p += 12;
                for (int a = 0; a < pAnnos; a++, p += 8) pass.Annotations.Add(r.Value(r.U32(p), r.U32(p + 4)));
                for (int s = 0; s < pStates; s++, p += 16)
                    pass.States.Add(new EffectState { Type = r.U32(p), Unknown = r.U32(p + 4), Value = r.Value(r.U32(p + 8), r.U32(p + 12)) });
                tech.Passes.Add(pass);
            }
            fx.Techniques.Add(tech);
        }

        uint numSmall = r.U32(p), numLarge = r.U32(p + 4);
        p += 8;
        for (int i = 0; i < numSmall; i++)
        {
            uint index = r.U32(p), length = r.U32(p + 4);
            p += 8;
            fx.Objects.Add(new EffectObjectData { Index = index, Data = bytes[p..(p + (int)length)] });
            p += Pad4((int)length);
        }
        for (int i = 0; i < numLarge; i++)
        {
            var o = new EffectObjectData
            {
                Large = true, Technique = (int)r.U32(p), Pass = r.U32(p + 4), Unknown = r.U32(p + 8),
                State = r.U32(p + 12), Kind = r.U32(p + 16),
            };
            uint length = r.U32(p + 20);
            p += 24;
            o.Data = bytes[p..(p + (int)length)];
            p += Pad4((int)length);
            fx.Objects.Add(o);
        }
        _ = bigEndian;
        return fx;
    }

    static int Pad4(int n) => (n + 3) & ~3;

    sealed class Reader(byte[] b)
    {
        public bool BigEndian;
        public int Base;

        public uint U32(int at) => BigEndian ? BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(at)) : BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(at));
        uint U32B(uint off) => U32(Base + (int)off);

        public string? String(uint off)
        {
            uint len = U32B(off);
            if (len == 0) return null;
            return Encoding.ASCII.GetString(b, Base + (int)off + 4, (int)len).TrimEnd('\0');
        }

        public EffectValue Value(uint typeOff, uint valOff)
        {
            int t = Base + (int)typeOff;
            var v = new EffectValue
            {
                Type = (SymbolType)U32(t), Class = (SymbolClass)U32(t + 4),
                Name = String(U32(t + 8)), Semantic = String(U32(t + 12)), Elements = U32(t + 16),
            };
            int val = Base + (int)valOff;
            switch (v.Class)
            {
                case SymbolClass.Scalar or SymbolClass.Vector or SymbolClass.MatrixRows or SymbolClass.MatrixColumns:
                {
                    v.Columns = U32(t + 20); v.Rows = U32(t + 24);
                    int count = (int)(v.Columns * v.Rows * Math.Max(1, v.Elements));
                    v.Data = Swapped(val, count);
                    break;
                }
                case SymbolClass.Object when v.IsSampler:
                {
                    uint n = U32(val);
                    int s = val + 4;
                    for (int i = 0; i < n; i++, s += 16)
                        v.SamplerStates.Add(new EffectSamplerState { Type = U32(s), Unknown = U32(s + 4), Value = Value(U32(s + 8), U32(s + 12)) });
                    break;
                }
                case SymbolClass.Object:
                {
                    int count = (int)Math.Max(1, v.Elements);
                    v.ObjectIndices = Enumerable.Range(0, count).Select(i => U32(val + i * 4)).ToArray();
                    break;
                }
                case SymbolClass.Struct:
                {
                    uint members = U32(t + 20);
                    int m = t + 24, words = 0;
                    for (int i = 0; i < members; i++, m += 28)
                    {
                        var mem = new EffectStructMember
                        {
                            Type = (SymbolType)U32(m), Class = (SymbolClass)U32(m + 4), Name = String(U32(m + 8)),
                            Semantic = String(U32(m + 12)), Elements = U32(m + 16), Columns = U32(m + 20), Rows = U32(m + 24),
                        };
                        v.Members.Add(mem);
                        words += (int)(mem.Columns * mem.Rows * Math.Max(1, mem.Elements));
                    }
                    v.Data = Swapped(val, words * (int)Math.Max(1, v.Elements));
                    break;
                }
            }
            return v;
        }

        // Numeric data is 32-bit words; store little-endian.
        byte[] Swapped(int at, int words)
        {
            var data = new byte[words * 4];
            for (int i = 0; i < words; i++)
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(i * 4), U32(at + i * 4));
            return data;
        }
    }

    // ------------------------------------------------------------------ writing (little-endian, for FNA)

    public byte[] Write()
    {
        var pool = new MemoryStream();   // the "base" region: types, values, strings
        var pw = new BinaryWriter(pool);
        var stringCache = new Dictionary<string, uint>();

        uint Str(string? s)
        {
            if (s == null) return WriteZero();
            if (stringCache.TryGetValue(s, out uint at)) return at;
            at = (uint)pool.Position;
            var bytes = Encoding.ASCII.GetBytes(s + "\0");
            pw.Write(bytes.Length);
            pw.Write(bytes);
            Align();
            return stringCache[s] = at;
        }
        uint WriteZero() { uint at = (uint)pool.Position; pw.Write(0); return at; }
        void Align() { while (pool.Position % 4 != 0) pw.Write((byte)0); }

        (uint type, uint val) Value(EffectValue v)
        {
            uint name = Str(v.Name), sem = v.Semantic == null ? 0 : Str(v.Semantic);
            if (v.Semantic == null) sem = 0;
            // value
            uint valAt;
            if (v.IsSampler)
            {
                var states = v.SamplerStates.Select(s => (s, Value(s.Value))).ToList();
                valAt = (uint)pool.Position;
                pw.Write(states.Count);
                foreach (var (s, (st, sv)) in states) { pw.Write(s.Type); pw.Write(s.Unknown); pw.Write(st); pw.Write(sv); }
            }
            else if (v.Class == SymbolClass.Object)
            {
                valAt = (uint)pool.Position;
                foreach (uint i in v.ObjectIndices) pw.Write(i);
            }
            else
            {
                valAt = (uint)pool.Position;
                pw.Write(v.Data);
                Align();
            }
            // type
            var memberNames = v.Members.Select(m => (Str(m.Name), m.Semantic == null ? 0u : Str(m.Semantic))).ToList();
            uint typeAt = (uint)pool.Position;
            pw.Write((uint)v.Type); pw.Write((uint)v.Class); pw.Write(name); pw.Write(sem); pw.Write(v.Elements);
            if (v.Class is SymbolClass.Scalar or SymbolClass.Vector or SymbolClass.MatrixRows or SymbolClass.MatrixColumns)
            {
                pw.Write(v.Columns); pw.Write(v.Rows);
            }
            else if (v.Class == SymbolClass.Struct)
            {
                pw.Write(v.Members.Count);
                for (int i = 0; i < v.Members.Count; i++)
                {
                    var m = v.Members[i];
                    pw.Write((uint)m.Type); pw.Write((uint)m.Class); pw.Write(memberNames[i].Item1); pw.Write(memberNames[i].Item2);
                    pw.Write(m.Elements); pw.Write(m.Columns); pw.Write(m.Rows);
                }
                // MojoShader reads struct values from right after the type description.
                pw.Write(v.Data);
                Align();
            }
            return (typeAt, valAt);
        }

        pw.Write(0); // keep offset 0 unused so a 0 offset never aliases real data

        var body = new MemoryStream();
        var bw = new BinaryWriter(body);
        bw.Write(Parameters.Count); bw.Write(Techniques.Count); bw.Write(HeaderUnknown); bw.Write(ObjectCount);
        foreach (var p in Parameters)
        {
            var annos = p.Annotations.Select(Value).ToList();
            var (t, v) = Value(p.Value);
            bw.Write(t); bw.Write(v); bw.Write(p.Flags); bw.Write(annos.Count);
            foreach (var (at, av) in annos) { bw.Write(at); bw.Write(av); }
        }
        foreach (var tech in Techniques)
        {
            bw.Write(Str(tech.Name));
            var tAnnos = tech.Annotations.Select(Value).ToList();
            bw.Write(tAnnos.Count); bw.Write(tech.Passes.Count);
            foreach (var (at, av) in tAnnos) { bw.Write(at); bw.Write(av); }
            foreach (var pass in tech.Passes)
            {
                bw.Write(Str(pass.Name));
                var pAnnos = pass.Annotations.Select(Value).ToList();
                bw.Write(pAnnos.Count); bw.Write(pass.States.Count);
                foreach (var (at, av) in pAnnos) { bw.Write(at); bw.Write(av); }
                foreach (var s in pass.States)
                {
                    var (st, sv) = Value(s.Value);
                    bw.Write(s.Type); bw.Write(s.Unknown); bw.Write(st); bw.Write(sv);
                }
            }
        }
        var small = Objects.Where(o => !o.Large).ToList();
        var large = Objects.Where(o => o.Large).ToList();
        bw.Write(small.Count); bw.Write(large.Count);
        foreach (var o in small)
        {
            bw.Write(o.Index); bw.Write(o.Data.Length); bw.Write(o.Data);
            while (body.Position % 4 != 0) bw.Write((byte)0);
        }
        foreach (var o in large)
        {
            bw.Write(o.Technique); bw.Write(o.Pass); bw.Write(o.Unknown); bw.Write(o.State); bw.Write(o.Kind);
            bw.Write(o.Data.Length); bw.Write(o.Data);
            while (body.Position % 4 != 0) bw.Write((byte)0);
        }

        var output = new MemoryStream();
        var ow = new BinaryWriter(output);
        ow.Write(0xFEFF0901u);
        ow.Write((uint)pool.Length);
        ow.Write(pool.ToArray());
        ow.Write(body.ToArray());
        return output.ToArray();
    }

    // ------------------------------------------------------------------ diagnostics

    public string Describe()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"parameters ({Parameters.Count}):");
        foreach (var p in Parameters)
        {
            sb.Append("  ").Append(p.Value);
            if (p.Value.IsSampler)
                sb.Append(" { ").AppendJoin("; ", p.Value.SamplerStates.Select(s => $"{SamplerStateName(s.Type)}={Show(s.Value)}")).Append(" }");
            else if (p.Value.Class != SymbolClass.Object && p.Value.Data.Any(x => x != 0))
                sb.Append(" = ").Append(Show(p.Value));
            foreach (var a in p.Annotations) sb.Append($" <{a} = {Show(a)}>");
            sb.AppendLine();
        }
        foreach (var t in Techniques)
        {
            sb.AppendLine($"technique {t.Name}");
            foreach (var pass in t.Passes)
            {
                sb.AppendLine($"  pass {pass.Name}");
                foreach (var s in pass.States) sb.AppendLine($"    {StateName(s.Type)} = {Show(s.Value)}");
            }
        }
        sb.AppendLine($"objects: {ObjectCount} slots, {Objects.Count(o => !o.Large)} small, {Objects.Count(o => o.Large)} large");
        foreach (var o in Objects.Where(o => o.Large))
            sb.AppendLine($"  large: technique {o.Technique} pass {o.Pass} state {o.State} kind {o.Kind}, {o.Data.Length} bytes");
        foreach (var o in Objects.Where(o => !o.Large))
            sb.AppendLine($"  small: object {o.Index}, {o.Data.Length} bytes{(o.Data.Length < 64 ? " \"" + Encoding.ASCII.GetString(o.Data).TrimEnd('\0') + "\"" : "")}");
        return sb.ToString();
    }

    static string Show(EffectValue v)
    {
        if (v.Class == SymbolClass.Object) return $"{v.Type}#{string.Join(",", v.ObjectIndices)}";
        int words = v.Data.Length / 4;
        var parts = Enumerable.Range(0, Math.Min(words, 16)).Select(i => v.Type == SymbolType.Float
            ? BinaryPrimitives.ReadSingleLittleEndian(v.Data.AsSpan(i * 4)).ToString("0.###")
            : BinaryPrimitives.ReadUInt32LittleEndian(v.Data.AsSpan(i * 4)).ToString());
        return string.Join(",", parts) + (words > 16 ? ",..." : "");
    }

        // Names follow the effect state table numbering MojoShader uses (MOJOSHADER_renderStateType).
    public static string StateName(uint t) => t switch
    {
        0 => "ZENABLE",
        1 => "FILLMODE",
        2 => "SHADEMODE",
        3 => "ZWRITEENABLE",
        4 => "ALPHATESTENABLE",
        5 => "LASTPIXEL",
        6 => "SRCBLEND",
        7 => "DESTBLEND",
        8 => "CULLMODE",
        9 => "ZFUNC",
        10 => "ALPHAREF",
        11 => "ALPHAFUNC",
        12 => "DITHERENABLE",
        13 => "ALPHABLENDENABLE",
        14 => "FOGENABLE",
        15 => "SPECULARENABLE",
        16 => "FOGCOLOR",
        17 => "FOGTABLEMODE",
        18 => "FOGSTART",
        19 => "FOGEND",
        20 => "FOGDENSITY",
        21 => "RANGEFOGENABLE",
        22 => "STENCILENABLE",
        23 => "STENCILFAIL",
        24 => "STENCILZFAIL",
        25 => "STENCILPASS",
        26 => "STENCILFUNC",
        27 => "STENCILREF",
        28 => "STENCILMASK",
        29 => "STENCILWRITEMASK",
        30 => "TEXTUREFACTOR",
        31 => "WRAP0",
        32 => "WRAP1",
        33 => "WRAP2",
        34 => "WRAP3",
        35 => "WRAP4",
        36 => "WRAP5",
        37 => "WRAP6",
        38 => "WRAP7",
        39 => "WRAP8",
        40 => "WRAP9",
        41 => "WRAP10",
        42 => "WRAP11",
        43 => "WRAP12",
        44 => "WRAP13",
        45 => "WRAP14",
        46 => "WRAP15",
        47 => "CLIPPING",
        48 => "LIGHTING",
        49 => "AMBIENT",
        50 => "FOGVERTEXMODE",
        51 => "COLORVERTEX",
        52 => "LOCALVIEWER",
        53 => "NORMALIZENORMALS",
        54 => "DIFFUSEMATERIALSOURCE",
        55 => "SPECULARMATERIALSOURCE",
        56 => "AMBIENTMATERIALSOURCE",
        57 => "EMISSIVEMATERIALSOURCE",
        58 => "VERTEXBLEND",
        59 => "CLIPPLANEENABLE",
        60 => "POINTSIZE",
        61 => "POINTSIZE_MIN",
        62 => "POINTSPRITEENABLE",
        63 => "POINTSCALEENABLE",
        64 => "POINTSCALE_A",
        65 => "POINTSCALE_B",
        66 => "POINTSCALE_C",
        67 => "MULTISAMPLEANTIALIAS",
        68 => "MULTISAMPLEMASK",
        69 => "PATCHEDGESTYLE",
        70 => "DEBUGMONITORTOKEN",
        71 => "POINTSIZE_MAX",
        72 => "INDEXEDVERTEXBLENDENABLE",
        73 => "COLORWRITEENABLE",
        74 => "TWEENFACTOR",
        75 => "BLENDOP",
        76 => "POSITIONDEGREE",
        77 => "NORMALDEGREE",
        78 => "SCISSORTESTENABLE",
        79 => "SLOPESCALEDEPTHBIAS",
        80 => "ANTIALIASEDLINEENABLE",
        81 => "MINTESSELLATIONLEVEL",
        82 => "MAXTESSELLATIONLEVEL",
        83 => "ADAPTIVETESS_X",
        84 => "ADAPTIVETESS_Y",
        85 => "ADAPTIVETESS_Z",
        86 => "ADAPTIVETESS_W",
        87 => "ENABLEADAPTIVETESSELLATION",
        88 => "TWOSIDEDSTENCILMODE",
        89 => "CCW_STENCILFAIL",
        90 => "CCW_STENCILZFAIL",
        91 => "CCW_STENCILPASS",
        92 => "CCW_STENCILFUNC",
        93 => "COLORWRITEENABLE1",
        94 => "COLORWRITEENABLE2",
        95 => "COLORWRITEENABLE3",
        96 => "BLENDFACTOR",
        97 => "SRGBWRITEENABLE",
        98 => "DEPTHBIAS",
        99 => "SEPARATEALPHABLENDENABLE",
        100 => "SRCBLENDALPHA",
        101 => "DESTBLENDALPHA",
        102 => "BLENDOPALPHA",
        146 => "VERTEXSHADER",
        147 => "PIXELSHADER",
        _ => $"State{t}",
    };

    public static string SamplerStateName(uint t) => (t & ~0xA0u) switch
    {
        4 => "Texture", 5 => "AddressU", 6 => "AddressV", 7 => "AddressW", 8 => "BorderColor",
        9 => "MagFilter", 10 => "MinFilter", 11 => "MipFilter", 12 => "MipMapLodBias",
        13 => "MaxMipLevel", 14 => "MaxAnisotropy", 15 => "SRGBTexture", 16 => "ElementIndex",
        17 => "DMapOffset",
        _ => $"SamplerState{t}",
    };
}
