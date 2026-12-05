using System.Buffers.Binary;
using System.Text;

namespace ApocZ.Installer.Xenos;

// Xbox 360 (Xenos GPU) shader container as stored in the game's effects, and its microcode.
// Layout references: XenosRecomp (hedge-dev, MIT) and Xenia (BSD). This is an independent
// implementation for reading the user's own copy of the game at install time.

public enum ShaderStage { Vertex, Pixel }

public enum DeclUsage : uint
{
    Position, BlendWeight, BlendIndices, Normal, PointSize, TexCoord, Tangent, Binormal,
    TessFactor, PositionT, Color, Fog, Depth, Sample,
}

/// <summary>D3DXSHADER_TYPEINFO (recursively, for struct members).</summary>
public sealed record XenosType(ushort Class, ushort Type, ushort Rows, ushort Columns, ushort Elements,
                               List<(string Name, XenosType Type)> Members);
public sealed record XenosConstant(string Name, uint RegisterSet, int RegisterIndex, int RegisterCount, XenosType Type);
public sealed record XenosIntLiteral(int Register, sbyte[] Values);   // i#: count, start, step, (unused)
public sealed record XenosVertexElement(int Address, DeclUsage Usage, int UsageIndex);
public sealed record XenosInterpolator(DeclUsage Usage, int UsageIndex, int Register);
public sealed record XenosLiteral(int Register, uint[] Values);   // float4 literal (from the definition table)

public sealed class XenosShader
{
    public const uint PixelContainerMagic = 0x102A1100, VertexContainerMagic = 0x102A1101;

    public ShaderStage Stage;
    public uint[] Code = [];                    // microcode dwords (host order)
    public int CodeDwords;                      // size of the program in dwords
    public List<XenosConstant> Constants = [];
    public List<XenosVertexElement> VertexElements = [];
    public List<XenosInterpolator> Interpolators = [];
    public List<XenosLiteral> FloatLiterals = [];
    public List<XenosIntLiteral> IntLiterals = [];
    public int PixelPositionRegister = -1;      // PS: GPR preloaded with the pixel position, if any
    public uint PixelOutputs;                   // PS: bit0-3 = COLOR0-3, bit4 = DEPTH

    static uint U32(byte[] d, int at) => BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(at));
    static ushort U16(byte[] d, int at) => BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(at));

    public static bool IsContainer(byte[] data) =>
        data.Length >= 36 && U32(data, 0) is PixelContainerMagic or VertexContainerMagic;

    public static XenosShader Read(byte[] d)
    {
        if (!IsContainer(d)) throw new InvalidDataException("Not an Xbox 360 shader container");
        uint virtualSize = U32(d, 4);
        int constantTable = (int)U32(d, 16), definitionTable = (int)U32(d, 20), shaderOffset = (int)U32(d, 24);
        var s = new XenosShader();

        // Constant table (D3DXSHADER_CONSTANTTABLE, big-endian), preceded by a size dword.
        int ct = constantTable + 4;
        s.Stage = U32(d, 0) == VertexContainerMagic ? ShaderStage.Vertex : ShaderStage.Pixel;
        int count = (int)U32(d, ct + 12), info = ct + (int)U32(d, ct + 16);
        for (int i = 0; i < count; i++)
        {
            int c = info + i * 20;
            s.Constants.Add(new XenosConstant(ReadString(d, ct + (int)U32(d, c)), U16(d, c + 4), U16(d, c + 6), U16(d, c + 8),
                                              ReadType(d, ct, ct + (int)U32(d, c + 12))));
        }

        // Shader header: physical offset + size of the microcode, interpolator info, then stage specifics.
        int sh = shaderOffset;
        int physicalOffset = (int)U32(d, sh), sizeBytes = (int)U32(d, sh + 4);
        uint fieldC = U32(d, sh + 12), interpolatorInfo = U32(d, sh + 20);
        int interpolatorCount = (int)((interpolatorInfo >> 5) & 0x1F);
        if (s.Stage == ShaderStage.Pixel)
        {
            s.PixelPositionRegister = (int)((fieldC >> 8) & 0xFF);
            s.PixelOutputs = U32(d, sh + 28);
            for (int i = 0; i < interpolatorCount; i++)
                s.Interpolators.Add(Interpolator(U32(d, sh + 32 + i * 4)));
        }
        else
        {
            uint skip = U32(d, sh + 24), elementCount = U32(d, sh + 28);
            int list = sh + 36 + (int)skip * 4;
            for (int i = 0; i < elementCount; i++)
            {
                uint v = U32(d, list + i * 4);
                s.VertexElements.Add(new XenosVertexElement((int)(v & 0xFFF), (DeclUsage)((v >> 12) & 0xF), (int)((v >> 16) & 0xF)));
            }
            for (int i = 0; i < interpolatorCount; i++)
                s.Interpolators.Add(Interpolator(U32(d, list + ((int)elementCount + i) * 4)));
        }

        // Literal float4 constants baked into the shader (def c#), stored in the physical section.
        if (definitionTable != 0)
        {
            int p = definitionTable + 20;
            while (U32(d, p) != 0)
            {
                int reg = U16(d, p), regCount = U16(d, p + 2);
                int value = (int)virtualSize + (int)U32(d, p + 4);
                for (int i = 0; i < (regCount + 3) / 4; i++)
                {
                    var vals = new uint[4];
                    for (int k = 0; k < 4; k++) vals[k] = U32(d, value + (i * 4 + k) * 4);
                    s.FloatLiterals.Add(new XenosLiteral(reg + i - (s.Stage == ShaderStage.Pixel ? 256 : 0), vals));
                }
                p += 8;
            }
            // Then int4 literals: u16 register (8992 + 4*i), u16 count, count dwords of 4 signed bytes.
            p += 4;
            while (p + 4 <= d.Length && U32(d, p) != 0)
            {
                int reg = (U16(d, p) - 8992) / 4, regCount = U16(d, p + 2);
                for (int i = 0; i < regCount; i++)
                {
                    uint v = U32(d, p + 4 + i * 4);
                    // XenosRecomp reads these as little-endian-ordered bytes of the host value: x = low byte.
                    s.IntLiterals.Add(new XenosIntLiteral(reg + i, [(sbyte)v, (sbyte)(v >> 8), (sbyte)(v >> 16), (sbyte)(v >> 24)]));
                }
                p += 4 + regCount * 4;
            }
        }

        int code = (int)virtualSize + physicalOffset;
        s.CodeDwords = sizeBytes / 4;
        s.Code = new uint[s.CodeDwords];
        for (int i = 0; i < s.CodeDwords; i++) s.Code[i] = U32(d, code + i * 4);
        return s;
    }

    static XenosType ReadType(byte[] d, int ct, int at)
    {
        var members = new List<(string, XenosType)>();
        int count = U16(d, at + 10), info = ct + (int)U32(d, at + 12);
        for (int i = 0; i < count; i++)
            members.Add((ReadString(d, ct + (int)U32(d, info + i * 8)), ReadType(d, ct, ct + (int)U32(d, info + i * 8 + 4))));
        return new XenosType(U16(d, at), U16(d, at + 2), U16(d, at + 4), U16(d, at + 6), U16(d, at + 8), members);
    }

    static XenosInterpolator Interpolator(uint v) =>
        new((DeclUsage)((v >> 4) & 0xF), (int)(v & 0xF), (int)((v >> 8) & 0xF));

    static string ReadString(byte[] d, int at)
    {
        int end = Array.IndexOf(d, (byte)0, at);
        return Encoding.ASCII.GetString(d, at, end - at);
    }
}

// ---------------------------------------------------------------- microcode

public enum CfOpcode : uint
{
    Nop, Exec, ExecEnd, CondExec, CondExecEnd, CondExecPred, CondExecPredEnd, LoopStart, LoopEnd,
    CondCall, Return, CondJmp, Alloc, CondExecPredClean, CondExecPredCleanEnd, MarkVsFetchDone,
}

/// <summary>One 48-bit control flow instruction (two are packed into three dwords).</summary>
public readonly record struct CfInstruction(uint Lo, uint Hi)
{
    public CfOpcode Opcode => (CfOpcode)((Hi >> 12) & 0xF);
    static uint Bits(uint v, int lo, int len) => (v >> lo) & ((1u << len) - 1);

    // exec family
    public int Address => (int)Bits(Lo, 0, 12);
    public int Count => (int)Bits(Lo, 12, 3);
    public uint Sequence => Bits(Lo, 16, 12);
    public bool IsEnd => Opcode is CfOpcode.ExecEnd or CfOpcode.CondExecEnd or CfOpcode.CondExecPredEnd or CfOpcode.CondExecPredCleanEnd;
    public int BoolAddress => (int)Bits(Hi, 2, 8);          // cond exec / call / jmp
    public bool Condition => Bits(Hi, 10, 1) != 0;
    // loops, calls, jumps
    public int TargetAddress => (int)Bits(Lo, 0, 13);
    public int LoopId => (int)Bits(Lo, 16, 5);
    public bool IsUnconditional => Bits(Lo, 13, 1) != 0;
    public bool IsPredicated => Bits(Lo, 14, 1) != 0;

    public static List<CfInstruction> ReadAll(uint[] code)
    {
        // Control flow starts at dword 0 and ends where the first exec's instructions begin.
        var list = new List<CfInstruction>();
        int limit = code.Length;
        for (int i = 0; i + 2 < code.Length && i < limit; i += 3)
        {
            var a = new CfInstruction(code[i], code[i + 1] & 0xFFFF);
            var b = new CfInstruction((code[i + 1] >> 16) | (code[i + 2] << 16), code[i + 2] >> 16);
            foreach (var cf in new[] { a, b })
            {
                list.Add(cf);
                if (cf.Opcode is CfOpcode.Exec or CfOpcode.ExecEnd or CfOpcode.CondExec or CfOpcode.CondExecEnd
                    or CfOpcode.CondExecPred or CfOpcode.CondExecPredEnd or CfOpcode.CondExecPredClean or CfOpcode.CondExecPredCleanEnd)
                {
                    if (cf.Address != 0) limit = Math.Min(limit, cf.Address * 3);
                }
            }
        }
        return list;
    }
}

/// <summary>One 96-bit ALU or fetch instruction.</summary>
public readonly record struct XenosInstruction(uint W0, uint W1, uint W2)
{
    static uint Bits(uint v, int lo, int len) => (v >> lo) & ((1u << len) - 1);

    // ---- ALU
    public int VectorDest => (int)Bits(W0, 0, 6);
    public bool VectorDestRelative => Bits(W0, 6, 1) != 0;
    public bool AbsConstants => Bits(W0, 7, 1) != 0;
    public int ScalarDest => (int)Bits(W0, 8, 6);
    public bool ScalarDestRelative => Bits(W0, 14, 1) != 0;
    public bool Export => Bits(W0, 15, 1) != 0;
    public int VectorWriteMask => (int)Bits(W0, 16, 4);
    public int ScalarWriteMask => (int)Bits(W0, 20, 4);
    public bool VectorSaturate => Bits(W0, 24, 1) != 0;
    public bool ScalarSaturate => Bits(W0, 25, 1) != 0;
    public int ScalarOpcode => (int)Bits(W0, 26, 6);
    public int SrcSwizzle(int n) => (int)Bits(W1, 16 - (n - 1) * 8, 8);      // n = 1..3
    public bool SrcNegate(int n) => Bits(W1, 26 - (n - 1), 1) != 0;
    public bool PredicateCondition => Bits(W1, 27, 1) != 0;
    public bool AluPredicated => Bits(W1, 28, 1) != 0;
    public bool ConstAddressRegisterRelative => Bits(W1, 29, 1) != 0;
    public bool Const1Relative => Bits(W1, 30, 1) != 0;
    public bool Const0Relative => Bits(W1, 31, 1) != 0;
    public int SrcRegister(int n) => (int)Bits(W2, 16 - (n - 1) * 8, 8);
    public int VectorOpcode => (int)Bits(W2, 24, 5);
    public bool SrcIsTemp(int n) => Bits(W2, 31 - (n - 1), 1) != 0;     // select: 1 = register, 0 = constant

    // ---- fetch
    public int FetchOpcode => (int)Bits(W0, 0, 5);
    public int FetchSrcRegister => (int)Bits(W0, 5, 6);
    public int FetchDstRegister => (int)Bits(W0, 12, 6);
    public int FetchConstIndex => (int)Bits(W0, 20, 5);
    public int FetchDstSwizzle => (int)Bits(W1, 0, 12);
    public bool FetchPredicated => Bits(W1, 31, 1) != 0;
    // vertex fetch
    public int VfetchSrcSwizzle => (int)Bits(W0, 30, 2);
    public int VfetchFormat => (int)Bits(W1, 16, 6);
    public bool VfetchMini => Bits(W1, 30, 1) != 0;
    public int VfetchStride => (int)Bits(W2, 0, 8);
    public int VfetchOffset => (int)((int)(W2 << 1) >> 9);             // signed 23-bit at bit 8
    // texture fetch
    public int TfetchSrcSwizzle => (int)Bits(W0, 26, 6);
    public int TfetchDimension => (int)Bits(W2, 14, 2);
    public bool TfetchUseRegLod => Bits(W1, 29, 1) != 0;
    public bool TfetchUseCompLod => Bits(W1, 28, 1) != 0;
    public bool TfetchUseRegGradients => Bits(W2, 0, 1) != 0;
    public int TfetchLodBias => (int)((int)(W2 << 23) >> 25);
    public int TfetchOffsetX => (int)((int)(W2 << 11) >> 27);
    public int TfetchOffsetY => (int)((int)(W2 << 6) >> 27);
}
