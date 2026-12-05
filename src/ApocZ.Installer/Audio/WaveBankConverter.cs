using System.Buffers.Binary;

namespace ApocZ.Installer.Audio;

/// <summary>
/// Xbox 360 XACT wave banks ("DNBW") store their headers and their 16-bit PCM samples big-endian.
/// FAudio byte-swaps the headers of such a bank when it loads it, and also the 16-bit PCM samples of
/// an in-memory bank (FACT_INTERNAL_ParseWaveBank, "If it's in-memory big-endian PCM, swap!"), but it
/// reads a streaming bank's samples from disk as-is, which plays them as full-volume noise. So only
/// streaming banks get their samples swapped here; in-memory banks are left alone, because swapping
/// them too would make FAudio swap them back into noise. The headers stay big-endian either way.
/// </summary>
public static class WaveBankConverter
{
    const int SegmentBankData = 0, SegmentEntryMetaData = 1, SegmentWaveData = 4;
    const uint FlagStreaming = 0x00000001, FlagCompact = 0x00020000;
    const int FormatTagPcm = 0;

    /// <returns>Number of 16-bit PCM entries swapped (0 for an in-memory bank), or -1 if the file is not a big-endian wave bank.</returns>
    public static int ConvertInPlace(byte[] bank)
    {
        if (bank.Length < 52 || BinaryPrimitives.ReadUInt32LittleEndian(bank) != 0x57424E44 /* file starts with the bytes "DNBW" */)
            return -1;

        uint U32(int at) => BinaryPrimitives.ReadUInt32BigEndian(bank.AsSpan(at));
        (int offset, int length) Segment(int i) => ((int)U32(12 + i * 8), (int)U32(16 + i * 8));

        var (bankData, _) = Segment(SegmentBankData);
        uint flags = U32(bankData);
        int entryCount = (int)U32(bankData + 4);
        int elementSize = (int)U32(bankData + 72);
        // FAudio skips its own swap only for streaming banks, and refuses to load a bank with this flag in memory.
        if ((flags & FlagStreaming) == 0)
            return 0;
        if ((flags & FlagCompact) != 0)
            throw new NotSupportedException("Compact wave banks are not handled yet.");

        var (meta, _) = Segment(SegmentEntryMetaData);
        var (waveData, waveLength) = Segment(SegmentWaveData);
        int swapped = 0;
        for (int i = 0; i < entryCount; i++)
        {
            int e = meta + i * elementSize;
            uint format = U32(e + 4);
            int formatTag = (int)(format & 0x3);
            bool sixteenBit = (format >> 31) != 0;
            int playOffset = (int)U32(e + 8), playLength = (int)U32(e + 12);
            if (formatTag != FormatTagPcm || !sixteenBit) continue;
            if (playOffset + playLength > waveLength) throw new InvalidDataException($"Wave bank entry {i} is out of range.");

            var samples = bank.AsSpan(waveData + playOffset, playLength & ~1);
            for (int s = 0; s < samples.Length; s += 2)
                (samples[s], samples[s + 1]) = (samples[s + 1], samples[s]);
            swapped++;
        }
        return swapped;
    }
}
