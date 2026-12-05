using ApocZ.Installer.Audio;
using ApocZ.Installer.Effects;

namespace ApocZ.Installer;

/// <summary>
/// Copies the game's content into the runtime folder, converting Xbox 360-specific formats
/// along the way:
///   - effects: Xbox shaders replaced with this project's shaders (see XboxEffectConverter)
///   - XACT streaming wave banks: big-endian 16-bit PCM samples swapped (see WaveBankConverter)
///   - XACT global settings and sound banks: big-endian floats swapped (see XactFloatSwap)
///   - vertex/index buffers (in models): XNB reader table pointed at ApocZ.Compat's Xbox readers,
///     which byte-swap the buffers when the game loads them
///   - reflective data (level files): a System.Object reader appended to the reader table
///   - float-format textures: data byte-swapped (FNA only swaps Xbox Color/DXT textures itself); textures
///     embedded in other content get ApocZ.Compat's Xbox texture reader, which swaps every format
/// Textures need no conversion: FNA byte-swaps Xbox ('x' platform) textures when loading them.
/// </summary>
public static class ContentInstaller
{
    public static void Install(string titleDir, string runtimeDir, Action<string> log)
    {
        var effects = new XboxEffectConverter(new ShaderLibrary(Path.Combine(runtimeDir, "shaders")), log);
        int copied = 0, converted = 0;
        foreach (var dir in Directory.EnumerateDirectories(titleDir))
        {
            string name = Path.GetFileName(dir);
            string dest = Path.Combine(runtimeDir, name);
            if (Directory.Exists(dest)) Directory.Delete(dest, recursive: true);
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                string target = Path.Combine(dest, Path.GetRelativePath(dir, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                if (file.EndsWith(".xnb", StringComparison.OrdinalIgnoreCase) && TryConvertXnb(file, target, effects))
                    converted++;
                else if (file.EndsWith(".xwb", StringComparison.OrdinalIgnoreCase))
                {
                    var bank = File.ReadAllBytes(file);
                    int swapped = WaveBankConverter.ConvertInPlace(bank);
                    File.WriteAllBytes(target, bank);
                    log($"  {Path.GetFileName(file)}: {swapped switch { < 0 => "already little-endian", 0 => "left for FAudio to byte-swap", _ => $"{swapped} PCM sounds byte-swapped" }}");
                    converted++;
                }
                else if (file.EndsWith(".xgs", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".xsb", StringComparison.OrdinalIgnoreCase))
                {
                    var data = File.ReadAllBytes(file);
                    int swapped = file.EndsWith(".xgs", StringComparison.OrdinalIgnoreCase)
                        ? XactFloatSwap.ConvertGlobalSettings(data)
                        : XactFloatSwap.ConvertSoundBank(data);
                    if (file.EndsWith(".xsb", StringComparison.OrdinalIgnoreCase))
                    {
                        // The theme song gets the Music category, so Settings can set music and effects apart.
                        var moved = Audio.MusicCategory.Assign(data, ["ApocThemeTest"]);
                        log(moved.Count > 0 ? $"  {Path.GetFileName(file)}: {string.Join(", ", moved)} moved to the Music category"
                                            : $"  WARNING: {Path.GetFileName(file)}: the theme cue wasn't found; music follows the effects volume");
                    }
                    File.WriteAllBytes(target, data);
                    log($"  {Path.GetFileName(file)}: {(swapped < 0 ? "already little-endian" : $"{swapped} floats byte-swapped")}");
                    converted++;
                }
                else
                    File.Copy(file, target, overwrite: true);
                copied++;
            }
        }
        log($"Installed {copied} content files ({converted} converted).");
    }

    /// <summary>FNA byte-swaps Xbox Color and DXT textures when loading them, but no other formats. The
    /// game's float texture (terrain/SmoothSlope, a vertex texture that shapes vegetation) stays
    /// big-endian and scatters the vegetation's vertices. Swap such formats here. 32-bit formats are
    /// verified on this game; the 16-bit cases follow the same rule but no file here uses them.</summary>
    static bool SwapTextureData(XnbFile xnb)
    {
        var r = new BinaryReader(new MemoryStream(xnb.Payload) { Position = xnb.ObjectStart });
        r.Read7BitEncodedInt();
        int format = r.ReadInt32();
        int word = format switch
        {
            13 or 14 or 15 or 10 => 4,          // Single, Vector2, Vector4, Rg32
            1 or 2 or 3 or 16 or 17 or 18 => 2, // Bgr565, Bgra5551, Bgra4444, HalfSingle, HalfVector2, HalfVector4
            _ => 0,
        };
        if (word == 0) return false;
        r.ReadInt32(); r.ReadInt32();            // width, height
        int levels = r.ReadInt32();
        for (int l = 0; l < levels; l++)
        {
            int size = r.ReadInt32();
            int at = (int)r.BaseStream.Position;
            for (int i = at; i + word <= at + size; i += word) Array.Reverse(xnb.Payload, i, word);
            r.BaseStream.Position = at + size;
        }
        return true;
    }

    static bool TryConvertXnb(string source, string target, XboxEffectConverter effects)
    {
        var xnb = XnbFile.Read(source);
        if (xnb.Platform != 'x') return false;
        if (EffectXnb.IsEffect(xnb))
        {
            var fx = effects.Convert(Path.GetFileNameWithoutExtension(source), D3DEffect.Read(EffectXnb.ExtractBytecode(xnb)));
            EffectXnb.Write(target, fx.Write(), xnb.HiDef);
            return true;
        }
        if (xnb.PrimaryReader == "Microsoft.Xna.Framework.Content.Texture2DReader" && SwapTextureData(xnb))
        {
            XnbFile.Write(target, 'x', xnb.HiDef, xnb.Payload);
            return true;
        }
        bool retarget = false;
        var readers = xnb.Readers.Select(r =>
        {
            string type = r.Reader.Split(',')[0];
            string? replacement = type switch
            {
                "Microsoft.Xna.Framework.Content.VertexBufferReader" => ApocZ.Compat.Content.XboxBufferSwap.VertexReaderName,
                "Microsoft.Xna.Framework.Content.IndexBufferReader" => ApocZ.Compat.Content.XboxBufferSwap.IndexReaderName,
                // Textures embedded in other content (e.g. animation data in skinned models). Standalone
                // texture files keep FNA's reader (handled above).
                "Microsoft.Xna.Framework.Content.Texture2DReader" when xnb.PrimaryReader != type => ApocZ.Compat.Content.XboxTexture2DReader.ReaderName,
                // FNA's cube reader doesn't byte-swap Xbox data at all.
                "Microsoft.Xna.Framework.Content.TextureCubeReader" => ApocZ.Compat.Content.XboxTextureCubeReader.ReaderName,
                _ => null,
            };
            retarget |= replacement != null;
            return (replacement ?? r.Reader, r.Version);
        }).ToList();
        // FNA's reflective reader needs a registered reader for object-typed fields (see XboxObjectReader).
        // Appending keeps the existing reader indices, which the data refers to, unchanged.
        if (xnb.Readers.Any(r => r.Reader.StartsWith("Microsoft.Xna.Framework.Content.ReflectiveReader")))
        {
            readers.Add((ApocZ.Compat.Content.XboxObjectReader.ReaderName, 0));
            retarget = true;
        }
        if (!retarget) return false;
        // Stays platform 'x' so FNA still byte-swaps any textures in the same file.
        XnbFile.Write(target, 'x', xnb.HiDef, xnb.WithReaders(readers));
        return true;
    }
}
