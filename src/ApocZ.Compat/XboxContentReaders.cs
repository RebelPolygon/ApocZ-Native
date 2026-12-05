using Microsoft.Xna.Framework.Content;
using Microsoft.Xna.Framework.Graphics;

namespace ApocZ.Compat.Content;

// Xbox 360 XNB files store GPU buffer contents in the console's big-endian byte order. FNA swaps
// Xbox textures itself but loads vertex and index buffers as-is, so positions, normals etc. come out
// as garbage. The installer points the XNB reader table at these readers instead of FNA's; they read
// the same layout and swap the data per vertex element.

public sealed class XboxVertexBufferReader : ContentTypeReader<VertexBuffer>
{
    protected override VertexBuffer Read(ContentReader input, VertexBuffer existingInstance)
    {
        var declaration = input.ReadRawObject<VertexDeclaration>();
        int vertexCount = (int)input.ReadUInt32();
        byte[] data = input.ReadBytes(vertexCount * declaration.VertexStride);
        XboxBufferSwap.SwapVertices(data, declaration, vertexCount);
        var buffer = new VertexBuffer(XboxBufferSwap.Device(input), declaration, vertexCount, BufferUsage.None);
        buffer.SetData(data);
        return buffer;
    }
}

public sealed class XboxIndexBufferReader : ContentTypeReader<IndexBuffer>
{
    protected override IndexBuffer Read(ContentReader input, IndexBuffer existingInstance)
    {
        bool sixteenBits = input.ReadBoolean();
        int dataSize = input.ReadInt32();
        byte[] data = input.ReadBytes(dataSize);
        XboxBufferSwap.SwapWords(data, 0, data.Length, sixteenBits ? 2 : 4);
        var buffer = existingInstance ?? new IndexBuffer(XboxBufferSwap.Device(input),
            sixteenBits ? IndexElementSize.SixteenBits : IndexElementSize.ThirtyTwoBits,
            dataSize / (sixteenBits ? 2 : 4), BufferUsage.None);
        buffer.SetData(data);
        return buffer;
    }
}

public static class XboxBufferSwap
{
    public const string VertexReaderName = "ApocZ.Compat.Content.XboxVertexBufferReader, ApocZ.Compat";
    public const string IndexReaderName = "ApocZ.Compat.Content.XboxIndexBufferReader, ApocZ.Compat";

    internal static GraphicsDevice Device(ContentReader input) =>
        ((IGraphicsDeviceService)input.ContentManager.ServiceProvider.GetService(typeof(IGraphicsDeviceService))!).GraphicsDevice;

    /// <summary>Byte-swaps every element of every vertex according to its format.</summary>
    public static void SwapVertices(byte[] data, VertexDeclaration declaration, int vertexCount)
    {
        var elements = declaration.GetVertexElements();
        int stride = declaration.VertexStride;
        for (int v = 0; v < vertexCount; v++)
        {
            int vertex = v * stride;
            foreach (var e in elements)
            {
                var (size, word) = Layout(e.VertexElementFormat);
                SwapWords(data, vertex + e.Offset, size, word);
            }
        }
    }

    /// <summary>(element size in bytes, size of each word to swap). The Xbox 360 GPU fetches vertex data
    /// as 32-bit words, and the content pipeline stored every element as big-endian 32-bit words, so even
    /// 16-bit formats (shorts, halves) swap as whole words: a NormalizedShort2 (a, b) is stored as one word.
    /// Verified on the game's skinned meshes: a single-bone vertex has its weight paired with index 0.</summary>
    public static (int Size, int Word) Layout(VertexElementFormat format) => format switch
    {
        VertexElementFormat.Single => (4, 4),
        VertexElementFormat.Vector2 => (8, 4),
        VertexElementFormat.Vector3 => (12, 4),
        VertexElementFormat.Vector4 => (16, 4),
        VertexElementFormat.Color => (4, 4),
        VertexElementFormat.Byte4 => (4, 4),
        VertexElementFormat.Short2 => (4, 4),
        VertexElementFormat.Short4 => (8, 4),
        VertexElementFormat.NormalizedShort2 => (4, 4),
        VertexElementFormat.NormalizedShort4 => (8, 4),
        VertexElementFormat.HalfVector2 => (4, 4),
        VertexElementFormat.HalfVector4 => (8, 4),
        _ => throw new NotSupportedException($"Vertex element format {format}"),
    };

    public static void SwapWords(byte[] data, int offset, int length, int word)
    {
        for (int i = offset; i + word <= offset + length; i += word)
            Array.Reverse(data, i, word);
    }
}

/// <summary>
/// Registers a reader for System.Object. XNA writes object-typed fields (the game's data classes have
/// `public object Tag`) polymorphically, with the real type's reader index in the stream, and needs no
/// reader for System.Object itself. FNA's ReflectiveReader looks one up anyway before reading, and fails
/// without it. FNA reads reference-typed fields through the stream's type index, so this is only looked up;
/// Read is a polymorphic fallback. The installer appends it to the reader table of affected XNB files.
/// </summary>
public sealed class XboxObjectReader : ContentTypeReader
{
    public const string ReaderName = "ApocZ.Compat.Content.XboxObjectReader, ApocZ.Compat";

    // ContentTypeReader<object> can't be subclassed in C# (its two Read overloads collide), so use the base type.
    public XboxObjectReader() : base(typeof(object)) { }

    protected override object Read(ContentReader input, object existingInstance) =>
        input.ReadObject<object>(existingInstance);
}

/// <summary>
/// Texture2D reader for Xbox XNB files that embed a texture inside other content (the skinned models'
/// animation texture holds bone matrices as floats). FNA's reader only byte-swaps Xbox Color and DXT data;
/// this one swaps every format, which kept the zombies' animation data from turning into garbage.
/// </summary>
public sealed class XboxTexture2DReader : ContentTypeReader<Texture2D>
{
    public const string ReaderName = "ApocZ.Compat.Content.XboxTexture2DReader, ApocZ.Compat";

    protected override Texture2D Read(ContentReader input, Texture2D existingInstance)
    {
        var format = (SurfaceFormat)input.ReadInt32();
        int width = input.ReadInt32(), height = input.ReadInt32(), levels = input.ReadInt32();
        var texture = existingInstance ?? new Texture2D(XboxBufferSwap.Device(input), width, height, levels > 1, format);
        for (int level = 0; level < levels; level++)
        {
            int size = input.ReadInt32();
            byte[] data = input.ReadBytes(size);
            XboxBufferSwap.SwapWords(data, 0, data.Length, WordSize(format));
            texture.SetData(level, null, data, 0, data.Length);
        }
        return texture;
    }

    /// <summary>Byte-swap unit of an Xbox texture format's data (1 = none).</summary>
    public static int WordSize(SurfaceFormat format) => format switch
    {
        SurfaceFormat.Color or SurfaceFormat.Single or SurfaceFormat.Vector2 or SurfaceFormat.Vector4
            or SurfaceFormat.Rg32 or SurfaceFormat.Rgba1010102 or SurfaceFormat.NormalizedByte4 => 4,
        SurfaceFormat.Dxt1 or SurfaceFormat.Dxt3 or SurfaceFormat.Dxt5 or SurfaceFormat.Bgr565 or SurfaceFormat.Bgra5551
            or SurfaceFormat.Bgra4444 or SurfaceFormat.HalfSingle or SurfaceFormat.HalfVector2 or SurfaceFormat.HalfVector4
            or SurfaceFormat.NormalizedByte2 or SurfaceFormat.Rgba64 => 2,
        _ => 1,
    };
}

/// <summary>TextureCube reader for Xbox XNB files. FNA's cube reader does no Xbox byte-swapping at all,
/// so the environment map (reflected by water, glass, cars) loaded as garbled DXT data.</summary>
public sealed class XboxTextureCubeReader : ContentTypeReader<TextureCube>
{
    public const string ReaderName = "ApocZ.Compat.Content.XboxTextureCubeReader, ApocZ.Compat";

    protected override TextureCube Read(ContentReader input, TextureCube existingInstance)
    {
        var format = (SurfaceFormat)input.ReadInt32();
        int size = input.ReadInt32(), levels = input.ReadInt32();
        var cube = existingInstance ?? new TextureCube(XboxBufferSwap.Device(input), size, levels > 1, format);
        int word = XboxTexture2DReader.WordSize(format);
        for (int face = 0; face < 6; face++)
            for (int level = 0; level < levels; level++)
            {
                int bytes = input.ReadInt32();
                byte[] data = input.ReadBytes(bytes);
                XboxBufferSwap.SwapWords(data, 0, data.Length, word);
                cube.SetData((CubeMapFace)face, level, null, data, 0, data.Length);
            }
        return cube;
    }
}
