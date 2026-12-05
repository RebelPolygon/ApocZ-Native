using System.Buffers.Binary;
using System.Text;

namespace ApocZ.Installer;

/// <summary>
/// Reader for Xbox 360 STFS packages (LIVE / PIRS / CON), the container XBLIG titles were
/// distributed in. Read-only; only what is needed to pull the files out.
/// </summary>
public sealed class StfsPackage : IDisposable
{
    /// <summary>The package's thumbnail (header offset 0x171A, size at 0x1712): the square icon the Xbox showed for
    /// the game in friends lists and on the dashboard. A PNG, normally 64x64. Null if there's none.</summary>
    public static byte[]? ReadThumbnail(string path)
    {
        using var f = File.OpenRead(path);
        var header = new byte[0x571A];
        if (f.Read(header, 0, header.Length) < header.Length) return null;
        string magic = System.Text.Encoding.ASCII.GetString(header, 0, 4);
        if (magic is not ("LIVE" or "PIRS" or "CON ")) return null;
        int size = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(0x1712));
        if (size <= 8 || size > 0x4000) return null;
        var png = header.AsSpan(0x171A, size).ToArray();
        return png.AsSpan(0, 8).SequenceEqual(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A }) ? png : null;
    }

    public sealed record Entry(int Index, string Name, string Path, bool IsDirectory, bool Contiguous,
                               int BlockCount, int StartBlock, short Parent, long Size);

    const int BlockSize = 0x1000;
    const int BlocksPerHashTable = 170;

    readonly FileStream _file;
    readonly long _firstBlockOffset;
    readonly int _tableShift; // 0 = one block per hash table, 1 = two
    public string Magic { get; }
    public IReadOnlyList<Entry> Entries { get; }

    public StfsPackage(string path)
    {
        _file = File.OpenRead(path);
        var header = new byte[0x3A0];
        _file.ReadExactly(header);

        Magic = Encoding.ASCII.GetString(header, 0, 4);
        if (Magic is not ("LIVE" or "PIRS" or "CON "))
            throw new InvalidDataException($"Not an Xbox 360 STFS package (magic '{Magic}').");

        uint headerSize = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(0x340));
        var vd = header.AsSpan(0x379, 0x24);
        bool readOnlyFormat = (vd[2] & 1) != 0;
        int tableBlocks = BinaryPrimitives.ReadUInt16LittleEndian(vd[3..]);
        int tableStart = Int24LE(vd[5..]);

        _firstBlockOffset = (headerSize + 0xFFF) & ~0xFFFL;
        _tableShift = ((headerSize + 0xFFF) & 0xB000) == 0xB000 || readOnlyFormat ? 0 : 1;

        var table = new MemoryStream();
        foreach (int b in BlockChain(tableStart, tableBlocks, contiguous: false))
            table.Write(ReadBlock(b));
        Entries = ParseFileTable(table.ToArray());
    }

    static int Int24LE(ReadOnlySpan<byte> b) => b[0] | b[1] << 8 | b[2] << 16;
    static int Int24BE(ReadOnlySpan<byte> b) => b[0] << 16 | b[1] << 8 | b[2];

    // Data blocks are interleaved with hash tables (one per 170 blocks, plus higher levels).
    long BlockOffset(long block)
    {
        long adjusted = block, levelSpan = BlocksPerHashTable;
        for (int level = 0; level < 3; level++)
        {
            adjusted += ((block + levelSpan) / levelSpan) << _tableShift;
            if (block < levelSpan) break;
            levelSpan *= BlocksPerHashTable;
        }
        return _firstBlockOffset + (adjusted << 12);
    }

    byte[] ReadBlock(int block)
    {
        var buf = new byte[BlockSize];
        _file.Position = BlockOffset(block);
        int read = _file.ReadAtLeast(buf, BlockSize, throwOnEndOfStream: false);
        return read == BlockSize ? buf : buf[..read];
    }

    int NextBlock(int block)
    {
        // Level-0 hash table sits directly before its group of 170 data blocks.
        long table = BlockOffset(block / BlocksPerHashTable * BlocksPerHashTable) - ((long)BlockSize << _tableShift);
        var entry = new byte[0x18];
        _file.Position = table + block % BlocksPerHashTable * 0x18;
        _file.ReadExactly(entry);
        return Int24BE(entry.AsSpan(0x15));
    }

    IEnumerable<int> BlockChain(int start, int count, bool contiguous)
    {
        int b = start;
        for (int i = 0; i < count; i++)
        {
            yield return b;
            if (i + 1 < count) b = contiguous ? b + 1 : NextBlock(b);
        }
    }

    static List<Entry> ParseFileTable(byte[] table)
    {
        var raw = new List<(int idx, string name, byte flags, int blocks, int start, short parent, long size)>();
        for (int off = 0; off + 0x40 <= table.Length; off += 0x40)
        {
            var e = table.AsSpan(off, 0x40);
            int nameLen = e[0x28] & 0x3F;
            if (nameLen == 0) continue;
            raw.Add((off / 0x40, Encoding.ASCII.GetString(e[..nameLen]), e[0x28], Int24LE(e[0x29..]),
                     Int24LE(e[0x2F..]), BinaryPrimitives.ReadInt16BigEndian(e[0x32..]),
                     BinaryPrimitives.ReadUInt32BigEndian(e[0x34..])));
        }
        var byIndex = raw.ToDictionary(r => r.idx);
        string PathOf(int idx)
        {
            var parts = new Stack<string>();
            for (var r = byIndex[idx]; ; r = byIndex[r.parent])
            {
                if (r.name.Contains("..") || r.name.IndexOfAny(['/', '\\']) >= 0)
                    throw new InvalidDataException($"Unsafe file name in package: '{r.name}'");
                parts.Push(r.name);
                if (r.parent == -1) break;
            }
            return string.Join('/', parts);
        }
        return raw.Select(r => new Entry(r.idx, r.name, PathOf(r.idx), (r.flags & 0x80) != 0, (r.flags & 0x40) != 0,
                                         r.blocks, r.start, r.parent, r.size)).ToList();
    }

    public void ExtractTo(string outDir, Action<string>? log = null)
    {
        foreach (var e in Entries)
        {
            string dest = System.IO.Path.Combine(outDir, e.Path);
            if (e.IsDirectory) { Directory.CreateDirectory(dest); continue; }
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(dest)!);
            using var output = File.Create(dest);
            long remaining = e.Size;
            foreach (int b in BlockChain(e.StartBlock, e.BlockCount, e.Contiguous))
            {
                var data = ReadBlock(b);
                int n = (int)Math.Min(remaining, data.Length);
                output.Write(data, 0, n);
                remaining -= n;
            }
            if (remaining != 0) throw new InvalidDataException($"Truncated file in package: {e.Path}");
        }
        log?.Invoke($"Extracted {Entries.Count(e => !e.IsDirectory)} files from {Magic} package.");
    }

    public void Dispose() => _file.Dispose();
}
