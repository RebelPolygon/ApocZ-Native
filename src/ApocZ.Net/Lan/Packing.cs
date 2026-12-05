using System.IO.Compression;

namespace ApocZ.Net.Lan;

/// <summary>
/// Lossless compression of large game messages (the join download, mostly). A message of 128 bytes or more is
/// deflated, and sent that way only if it saves at least 15%; the receiver restores the exact bytes, so the game never
/// sees a difference. Messages that are a run of same-sized records (world items: 20 bytes, zombies: 18 bytes, each
/// starting with the same type byte) are first regrouped field by field (every record's first byte, then every second
/// byte, ...), which puts similar values side by side: the type and recipient bytes collapse, and the floats'
/// exponent bytes line up.
///
/// Packed form: [u8 record size (0 = none)][i32 original length][deflate stream]. A packed message is marked by
/// <see cref="Flag"/> in its SendDataOptions byte.
/// </summary>
static class Packing
{
    public const byte Flag = 0x80;
    const int MinLength = 128;

    /// <summary>Zombie download positions (119 records, sent only when a player joins) are rounded to whole units before
    /// packing: at most half a unit (about 1.3 cm) off on each axis, finer than the game's own zombie updates, which keep
    /// whole units truncated and no height at all. Whole-number floats have empty low mantissa bytes, which compress
    /// away. APOCZ_NET_ROUND=0 (or APOCZ_NET_PLAIN=1) sends them exactly.</summary>
    public static readonly bool RoundPositions = Environment.GetEnvironmentVariable("APOCZ_NET_ROUND") != "0";
    public static long Rounded;
    public static double RoundedMaxShift, RoundedShiftSum;

    public static byte[]? TryPack(byte[] data)
    {
        if (data.Length < MinLength) return null;
        int size = RecordSize(data);
        if (size == 18 && RoundPositions) data = RoundZombiePositions(data);
        var source = size > 0 ? Regroup(data, size) : data;
        using var ms = new MemoryStream(data.Length);
        ms.WriteByte((byte)size);
        ms.Write(BitConverter.GetBytes(data.Length));
        using (var z = new DeflateStream(ms, CompressionLevel.SmallestSize, leaveOpen: true)) z.Write(source);
        return ms.Length < data.Length * 0.85 ? ms.ToArray() : null;
    }

    public static byte[] Unpack(ReadOnlySpan<byte> packed)
    {
        int size = packed[0];
        int length = BitConverter.ToInt32(packed[1..]);
        if (length < 0 || length > 64 << 20) throw new InvalidDataException("bad packed length");
        var data = new byte[length];
        using (var z = new DeflateStream(new MemoryStream(packed[5..].ToArray()), CompressionMode.Decompress))
        {
            int read = 0;
            while (read < length)
            {
                int n = z.Read(data, read, length - read);
                if (n <= 0) throw new InvalidDataException("truncated packed message");
                read += n;
            }
        }
        return size > 0 ? Restore(data, size) : data;
    }

    /// <summary>A copy with each zombie record's position (three floats at bytes 6, 10 and 14) rounded to whole units.</summary>
    static byte[] RoundZombiePositions(byte[] data)
    {
        var copy = (byte[])data.Clone();
        for (int at = 0; at < copy.Length; at += 18)
        {
            float shift2 = 0;
            for (int c = 0; c < 3; c++)
            {
                var span = copy.AsSpan(at + 6 + c * 4, 4);
                float v = BitConverter.ToSingle(span), r = MathF.Round(v);
                BitConverter.TryWriteBytes(span, r);
                shift2 += (r - v) * (r - v);
            }
            double shift = Math.Sqrt(shift2);
            Interlocked.Increment(ref Rounded);
            RoundedShiftSum += shift;
            if (shift > RoundedMaxShift) RoundedMaxShift = shift;
        }
        return copy;
    }

    /// <summary>20 or 18 if the whole message is a run of world-item or zombie records, else 0.</summary>
    static int RecordSize(byte[] data)
    {
        int size = data[0] switch { 105 => 20, 119 => 18, _ => 0 };
        if (size == 0 || data.Length % size != 0) return 0;
        for (int at = size; at < data.Length; at += size)
            if (data[at] != data[0]) return 0;
        return size;
    }

    static byte[] Regroup(byte[] data, int size)
    {
        int records = data.Length / size;
        var output = new byte[data.Length];
        for (int r = 0; r < records; r++)
            for (int k = 0; k < size; k++)
                output[k * records + r] = data[r * size + k];
        return output;
    }

    static byte[] Restore(byte[] grouped, int size)
    {
        int records = grouped.Length / size;
        var output = new byte[grouped.Length];
        for (int r = 0; r < records; r++)
            for (int k = 0; k < size; k++)
                output[r * size + k] = grouped[k * records + r];
        return output;
    }
}
