using System.Reflection;
using System.Text;

namespace ApocZ.Installer;

/// <summary>An XNB content file with its payload decompressed.</summary>
public sealed class XnbFile
{
    public char Platform { get; init; }          // 'w' Windows, 'x' Xbox 360, 'm' Windows Phone
    public byte Version { get; init; }
    public bool HiDef { get; init; }
    public required byte[] Payload { get; init; } // everything after the header, uncompressed
    public required List<(string Reader, int Version)> Readers { get; init; }
    public int SharedResourceCount { get; init; }
    public int ReaderTableEnd { get; init; }     // offset in Payload just after the reader table
    public int ObjectStart { get; init; }        // offset in Payload where the primary object begins

    public string PrimaryReader => Readers.Count > 0 ? Readers[0].Reader.Split(',')[0] : "(none)";

    public static XnbFile Read(string path)
    {
        using var br = new BinaryReader(File.OpenRead(path));
        if (Encoding.ASCII.GetString(br.ReadBytes(3)) != "XNB") throw new InvalidDataException($"{path}: not an XNB");
        char platform = (char)br.ReadByte();
        byte version = br.ReadByte();
        byte flags = br.ReadByte();
        int fileLength = br.ReadInt32();
        byte[] payload;
        if ((flags & 0x80) != 0)
        {
            int decompressedSize = br.ReadInt32();
            payload = Lzx.Decompress(br.ReadBytes(fileLength - 14), decompressedSize);
        }
        else
        {
            payload = br.ReadBytes(fileLength - 10);
        }

        var pr = new BinaryReader(new MemoryStream(payload));
        int readerCount = pr.Read7BitEncodedInt();
        var readers = new List<(string, int)>();
        for (int i = 0; i < readerCount; i++) readers.Add((pr.ReadString(), pr.ReadInt32()));
        int tableEnd = (int)pr.BaseStream.Position;
        int shared = pr.Read7BitEncodedInt();
        return new XnbFile
        {
            Platform = platform, Version = version, HiDef = (flags & 1) != 0, Payload = payload,
            Readers = readers, SharedResourceCount = shared, ObjectStart = (int)pr.BaseStream.Position,
            ReaderTableEnd = tableEnd,
        };
    }

    /// <summary>Payload with a different reader table (same count and order; names/versions replaced).</summary>
    public byte[] WithReaders(IReadOnlyList<(string Reader, int Version)> readers)
    {
        var ms = new MemoryStream();
        var w = new BinaryWriter(ms);
        w.Write7BitEncodedInt(readers.Count);
        foreach (var (name, version) in readers) { w.Write(name); w.Write(version); }
        w.Write(Payload, ReaderTableEnd, Payload.Length - ReaderTableEnd);
        return ms.ToArray();
    }

    /// <summary>Writes an uncompressed XNB with the given platform and payload.</summary>
    public static void Write(string path, char platform, bool hiDef, byte[] payload)
    {
        using var bw = new BinaryWriter(File.Create(path));
        bw.Write("XNB"u8);
        bw.Write((byte)platform);
        bw.Write((byte)5);
        bw.Write((byte)(hiDef ? 1 : 0));
        bw.Write(10 + payload.Length);
        bw.Write(payload);
    }
}

/// <summary>XNA "XMemCompress" (LZX) decompression, using the decoder that ships inside FNA.dll.</summary>
static class Lzx
{
    static readonly Type DecoderType =
        Type.GetType("Microsoft.Xna.Framework.Content.LzxDecoder, FNA", throwOnError: true)!;
    static readonly MethodInfo DecompressMethod = DecoderType.GetMethod("Decompress")!;

    public static byte[] Decompress(byte[] compressed, int decompressedSize)
    {
        var input = new MemoryStream(compressed);
        var output = new MemoryStream(new byte[decompressedSize], 0, decompressedSize, true, true);
        object decoder = Activator.CreateInstance(DecoderType, 16)!;
        long pos = 0;
        while (pos < compressed.Length)
        {
            // Each block: [u16 BE block size] or [0xFF, u16 BE frame size, u16 BE block size]
            int hi = input.ReadByte(), lo = input.ReadByte();
            int blockSize = hi << 8 | lo, frameSize = 0x8000;
            if (hi == 0xFF)
            {
                frameSize = lo << 8 | input.ReadByte();
                blockSize = input.ReadByte() << 8 | input.ReadByte();
                pos += 5;
            }
            else pos += 2;
            if (blockSize == 0 || frameSize == 0) break;
            DecompressMethod.Invoke(decoder, [input, blockSize, output, frameSize]);
            pos += blockSize;
            input.Seek(pos, SeekOrigin.Begin);
        }
        if (output.Position != decompressedSize) throw new InvalidDataException("LZX decompression size mismatch");
        return output.ToArray();
    }
}
