namespace ApocZ.Installer.Effects;

/// <summary>Moves effect bytecode in and out of XNB files (Microsoft.Xna.Framework.Content.EffectReader).</summary>
public static class EffectXnb
{
    const string ReaderName = "Microsoft.Xna.Framework.Content.EffectReader";

    public static bool IsEffect(XnbFile xnb) => xnb.PrimaryReader == ReaderName;

    public static byte[] ExtractBytecode(XnbFile xnb)
    {
        var r = new BinaryReader(new MemoryStream(xnb.Payload) { Position = xnb.ObjectStart });
        r.Read7BitEncodedInt();                // type reader index
        int length = r.ReadInt32();
        return r.ReadBytes(length);
    }

    public static D3DEffect ReadEffect(string path) =>
        path.EndsWith(".xnb", StringComparison.OrdinalIgnoreCase)
            ? D3DEffect.Read(ExtractBytecode(XnbFile.Read(path)))
            : D3DEffect.Read(File.ReadAllBytes(path));

    /// <summary>Writes a Windows-platform effect XNB around new bytecode.</summary>
    public static void Write(string path, byte[] bytecode, bool hiDef)
    {
        var payload = new MemoryStream();
        var w = new BinaryWriter(payload);
        w.Write7BitEncodedInt(1);
        w.Write(ReaderName);
        w.Write(0);                            // reader version
        w.Write7BitEncodedInt(0);              // shared resources
        w.Write7BitEncodedInt(1);              // primary object uses reader #1
        w.Write(bytecode.Length);
        w.Write(bytecode);
        XnbFile.Write(path, 'w', hiDef, payload.ToArray());
    }
}
