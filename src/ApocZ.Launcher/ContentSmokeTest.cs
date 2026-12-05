using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace ApocZ.Launcher;

/// <summary>
/// Developer aid: loads every installed content file, and sanity-checks model vertex data as the game
/// would read it back (positions finite and plausible, bone weights paired with the right indices,
/// triangles well-formed). Run: ApocZ-Native dev-content-test
/// </summary>
sealed class ContentSmokeTest : Game
{
    readonly string _baseDir;
    static readonly SortedSet<string> _skinDecls = [];

    public int Failures { get; private set; }

    public ContentSmokeTest(string baseDir)
    {
        _baseDir = baseDir;
        new GraphicsDeviceManager(this);
        Content.RootDirectory = "";
    }

    protected override void LoadContent()
    {
        int models = 0, parts = 0, controlBad = 0, skinnedParts = 0, maxBlend = 0;
        long pairedOk = 0, pairedReversedOk = 0, pairedTotal = 0;
        double edgeAsLoaded = 0, edgeAlternative = 0;
        float maxCoord = 0;
        foreach (var file in Directory.EnumerateFiles(_baseDir, "*.xnb", SearchOption.AllDirectories))
        {
            string asset = Path.ChangeExtension(Path.GetRelativePath(_baseDir, file), null);
            ApocZ.Installer.XnbFile xnb;
            try { xnb = ApocZ.Installer.XnbFile.Read(file); } catch { continue; }
            if (xnb.PrimaryReader != "Microsoft.Xna.Framework.Content.ModelReader") continue;
            try
            {
                var model = Content.Load<Model>(asset);
                models++;
                foreach (var mesh in model.Meshes)
                foreach (var part in mesh.MeshParts)
                {
                    parts++;
                    var raw = ReadVertices(part);
                    PairingStats(part.VertexBuffer.VertexDeclaration, raw, part.NumVertices, ref pairedOk, ref pairedReversedOk, ref pairedTotal);
                    TriangleStats(part, raw, ref edgeAsLoaded, ref edgeAlternative);
                    string? problem = Check(part.VertexBuffer.VertexDeclaration, raw, part.NumVertices, model.Bones.Count, ref maxCoord, ref skinnedParts, ref maxBlend);
                    if (problem != null) { Failures++; Console.WriteLine($"BAD   {asset} / {mesh.Name}: {problem}"); }
                    // Control: the same data back in Xbox byte order should fail the check.
                    ApocZ.Compat.Content.XboxBufferSwap.SwapVertices(raw, part.VertexBuffer.VertexDeclaration, part.NumVertices);
                    float ignore = 0; int i1 = 0, i2 = 0;
                    if (Check(part.VertexBuffer.VertexDeclaration, raw, part.NumVertices, model.Bones.Count, ref ignore, ref i1, ref i2) != null) controlBad++;
                }
            }
            catch (Exception e)
            {
                Failures++;
                Console.WriteLine($"FAIL  {asset}: {e.GetType().Name}: {e.Message}");
            }
        }
        // Every other content file: just load it.
        int others = 0;
        foreach (var file in Directory.EnumerateFiles(_baseDir, "*.xnb", SearchOption.AllDirectories))
        {
            string asset = Path.ChangeExtension(Path.GetRelativePath(_baseDir, file), null);
            try { Content.Load<object>(asset); others++; }
            catch (Exception e)
            {
                Failures++;
                Console.WriteLine($"FAIL  {asset}: {e.GetType().Name}: {e.Message}");
            }
        }
        Console.WriteLine($"{others} content files loaded");
        Console.WriteLine($"{models} models, {parts} mesh parts checked, {Failures} problems; largest |coordinate| {maxCoord:0.##}");
        Console.WriteLine($"{skinnedParts} skinned parts, highest blend index {maxBlend}");
        Console.WriteLine($"control: {controlBad}/{parts} parts fail when left in Xbox byte order");
        Console.WriteLine($"triangles: {edgeAsLoaded} parts clearly more compact as loaded, {edgeAlternative} with index pairs swapped");
        Console.WriteLine($"bone index/weight pairing: {pairedOk}/{pairedTotal} vertices consistent as loaded, {pairedReversedOk}/{pairedTotal} if the 4 indices were reversed");
        Exit();
    }

    // Mean triangle edge length relative to the part's size, for the indices as loaded and with each
    // pair of 16-bit indices swapped (what a 32-bit swap would have produced instead of a 16-bit one).
    static void TriangleStats(ModelMeshPart part, byte[] raw, ref double asLoaded, ref double alternative)
    {
        if (part.IndexBuffer.IndexElementSize != IndexElementSize.SixteenBits || part.PrimitiveCount == 0) return;
        var decl = part.VertexBuffer.VertexDeclaration;
        var pos = decl.GetVertexElements().FirstOrDefault(e => e.VertexElementUsage == VertexElementUsage.Position);
        int count = part.PrimitiveCount * 3;
        var idx = new ushort[count];
        part.IndexBuffer.GetData(part.StartIndex * 2, idx, 0, count);
        Vector3 P(int i) => i >= 0 && i < part.NumVertices
            ? new Vector3(BitConverter.ToSingle(raw, i * decl.VertexStride + pos.Offset), BitConverter.ToSingle(raw, i * decl.VertexStride + pos.Offset + 4), BitConverter.ToSingle(raw, i * decl.VertexStride + pos.Offset + 8))
            : Vector3.Zero;
        Vector3 min = new(float.MaxValue), max = new(float.MinValue);
        for (int v = 0; v < part.NumVertices; v++) { min = Vector3.Min(min, P(v)); max = Vector3.Max(max, P(v)); }
        float size = Math.Max((max - min).Length(), 1e-6f);
        double Mean(Func<int, int> at)
        {
            double sum = 0;
            for (int t = 0; t + 2 < count; t += 3)
                // Indices are relative to VertexOffset, which is where `raw` starts.
                sum += (P(at(t)) - P(at(t + 1))).Length() + (P(at(t + 1)) - P(at(t + 2))).Length();
            return sum / (count / 3 * 2) / size;
        }
        double a = Mean(i => idx[i]), b = Mean(i => idx[(i ^ 1) < count ? (i ^ 1) : i]);
        if (a < b * 0.9) asLoaded++;          // loaded order clearly more compact
        else if (b < a * 0.9) alternative++;  // swapped order clearly more compact
    }

    // A vertex is "consistent" when every non-zero bone index sits next to a non-zero weight.
    static void PairingStats(VertexDeclaration decl, byte[] raw, int n, ref long ok, ref long reversedOk, ref long total)
    {
        var els = decl.GetVertexElements();
        if (els.Any(e => e.VertexElementUsage == VertexElementUsage.BlendIndices))
            _skinDecls.Add(string.Join(" ", els.Select(e => $"{e.VertexElementUsage}{e.UsageIndex}:{e.VertexElementFormat}@{e.Offset}")));
        var idx = els.FirstOrDefault(e => e.VertexElementUsage == VertexElementUsage.BlendIndices && e.VertexElementFormat == VertexElementFormat.Byte4);
        var wt = els.FirstOrDefault(e => e.VertexElementUsage == VertexElementUsage.BlendWeight &&
            e.VertexElementFormat is VertexElementFormat.Vector4 or VertexElementFormat.NormalizedShort2);
        if (idx.VertexElementUsage != VertexElementUsage.BlendIndices || wt.VertexElementUsage != VertexElementUsage.BlendWeight) return;
        int stride = decl.VertexStride;
        for (int v = 0; v < n; v++)
        {
            int i = v * stride + idx.Offset, w = v * stride + wt.Offset;
            bool a = true, b = true, any = false;
            for (int c = 0; c < 4; c++)
            {
                bool weighted = wt.VertexElementFormat == VertexElementFormat.Vector4
                    ? BitConverter.ToSingle(raw, w + c * 4) != 0
                    : c < 2 && BitConverter.ToInt16(raw, w + c * 2) != 0;   // NormalizedShort2: two weights
                if (raw[i + c] != 0) { any = true; if (!weighted) a = false; }
                if (raw[i + 3 - c] != 0 && !weighted) b = false;
            }
            if (!any) continue;
            total++;
            if (a) ok++;
            if (b) reversedOk++;
        }
    }

    static byte[] ReadVertices(ModelMeshPart part)
    {
        int stride = part.VertexBuffer.VertexDeclaration.VertexStride;
        var raw = new byte[part.NumVertices * stride];
        part.VertexBuffer.GetData(part.VertexOffset * stride, raw, 0, raw.Length, 1);
        return raw;
    }

    static string? Check(VertexDeclaration decl, byte[] raw, int numVertices, int boneCount, ref float maxCoord, ref int skinnedParts, ref int maxBlend)
    {
        int stride = decl.VertexStride;
        foreach (var e in decl.GetVertexElements())
        {
            if (e.VertexElementUsage == VertexElementUsage.BlendIndices) skinnedParts++;
            for (int v = 0; v < numVertices; v++)
            {
                int at = v * stride + e.Offset;
                if (e.VertexElementUsage == VertexElementUsage.Position && e.VertexElementFormat == VertexElementFormat.Vector3)
                {
                    for (int c = 0; c < 3; c++)
                    {
                        float f = BitConverter.ToSingle(raw, at + c * 4);
                        if (!float.IsFinite(f) || Math.Abs(f) > 1e5f) return $"position {f} at vertex {v}";
                        maxCoord = Math.Max(maxCoord, Math.Abs(f));
                    }
                }
                if (e.VertexElementUsage == VertexElementUsage.BlendIndices && e.VertexElementFormat == VertexElementFormat.Byte4)
                {
                    for (int c = 0; c < 4; c++)
                        maxBlend = Math.Max(maxBlend, raw[at + c]);
                    for (int c = 0; c < 4; c++)
                        if (raw[at + c] >= Math.Max(boneCount, 1) && boneCount > 1)
                            return $"blend index {raw[at + c]} >= {boneCount} bones at vertex {v}";
                }
            }
        }
        return null;
    }
}
