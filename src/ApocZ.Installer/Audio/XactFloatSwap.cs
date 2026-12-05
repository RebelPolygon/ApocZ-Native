using System.Buffers.Binary;

namespace ApocZ.Installer.Audio;

/// <summary>
/// Xbox 360 XACT global settings (.xgs) and sound banks (.xsb) are big-endian. FAudio byte-swaps their
/// integer fields when it loads them, but its read_f32 (FACT_internal.c) ignores the swap flag, so every
/// float arrives byte-reversed: variable ranges, RPC curve points, DSP parameters, event ramps and
/// equations, filter variations and interactive variation ranges. For example the "Distance" variable's
/// maximum of 20000 reads as 5.9e-39, so Cue.SetVariable("Distance", 20000) is clamped to ~0, and the
/// "RPC Distance" volume curve (whose points are garbage as well) never attenuates anything: the game's
/// distance-controlled loops (Geiger counter, ocean, forest, fire) play at full volume all the time.
/// This byte-swaps exactly those floats, walking the files the way FACT_INTERNAL_ParseAudioEngine and
/// FACT_INTERNAL_ParseSoundBank do, so FAudio's unswapped read gets the right value. Everything else
/// stays big-endian for FAudio to swap as usual. (If FAudio ever honours the swap flag for floats,
/// this conversion must go.)
/// </summary>
public static class XactFloatSwap
{
    /// <returns>Number of floats swapped, or -1 if the file is not a big-endian global settings file.</returns>
    public static int ConvertGlobalSettings(byte[] xgs)
    {
        if (xgs.Length < 77 || !xgs.AsSpan(0, 4).SequenceEqual("FSGX"u8))
            return -1;
        var r = new Reader(xgs);
        int variableCount = r.U16(21), rpcCount = r.U16(27), dspPresetCount = r.U16(29);
        int variableOffset = (int)r.U32(37), rpcOffset = (int)r.U32(65);
        int dspPresetOffset = (int)r.U32(69), dspParameterOffset = (int)r.U32(73);

        for (int i = 0; i < variableCount; i++)
            r.SwapFloats(variableOffset + i * 13 + 1, 3); // accessibility, initial/min/max value

        r.At = rpcOffset;
        for (int i = 0; i < rpcCount; i++)
        {
            r.Skip(2); // variable
            int points = r.U8();
            r.Skip(2); // parameter
            for (int j = 0; j < points; j++) { r.SwapFloats(2); r.Skip(1); } // x, y, curve type
        }

        int parameters = 0;
        r.At = dspPresetOffset;
        for (int i = 0; i < dspPresetCount; i++) { r.Skip(1); parameters += r.U16(); r.Skip(2); }
        r.At = dspParameterOffset;
        for (int i = 0; i < parameters; i++) { r.Skip(1); r.SwapFloats(3); r.Skip(2); } // type, value/min/max, unknown
        return r.Swapped;
    }

    /// <returns>Number of floats swapped, or -1 if the file is not a big-endian sound bank.</returns>
    public static int ConvertSoundBank(byte[] xsb)
    {
        if (xsb.Length < 74 || !xsb.AsSpan(0, 4).SequenceEqual("KBDS"u8))
            return -1;
        var r = new Reader(xsb);
        int contentVersion = r.U16(4);
        bool hasFloatVariation = contentVersion > 43; // FACT_CONTENT_VERSION_3_0 stores a byte of flags instead
        int complexCues = r.U16(21), soundCount = r.U16(28);
        int complexCueOffset = (int)r.U32(38), variationOffset = (int)r.U32(50), soundOffset = (int)r.U32(70);

        r.At = soundOffset;
        for (int i = 0; i < soundCount; i++)
        {
            int flags = r.U8();
            r.Skip(8); // category, volume, pitch, priority, entry length
            bool complex = (flags & 0x01) != 0;
            int trackCount = complex ? r.U8() : 1;
            if (!complex) r.Skip(3); // wave index, wave bank
            if ((flags & 0x0E) != 0)
            {
                r.Skip(2); // RPC data length
                if ((flags & 0x02) != 0) r.Skip(r.U8() * 4);
                if ((flags & 0x04) != 0) for (int t = 0; t < trackCount; t++) r.Skip(r.U8() * 4);
            }
            if ((flags & 0x10) != 0) { r.Skip(2); r.Skip(r.U8() * 4); } // DSP preset codes
            if (!complex) continue;

            var eventOffsets = new int[trackCount];
            for (int t = 0; t < trackCount; t++)
            {
                r.Skip(1); // volume
                eventOffsets[t] = (int)r.U32();
                if (contentVersion != 43) r.Skip(4); // filter data, frequency
            }
            // Like FAudio, continue with the next sound after the last track's events.
            foreach (int offset in eventOffsets) { r.At = offset; SwapEventFloats(r, hasFloatVariation); }
        }

        int variationCount = 0;
        for (int i = 0; i < complexCues; i++)
            if ((r.U8(complexCueOffset + i * 15) & 0x04) == 0) variationCount++; // not CUE_FLAG_SINGLE_SOUND
        r.At = variationOffset;
        for (int i = 0; i < variationCount; i++)
        {
            uint countAndFlags = r.U32();
            int entries = (int)(countAndFlags & 0xFFFF), type = (int)(countAndFlags >> 19) & 7;
            r.Skip(4); // unknown, variable
            for (int j = 0; j < entries; j++)
                switch (type)
                {
                    case 0: r.Skip(5); break; // wave
                    case 1: r.Skip(6); break; // sound
                    case 3: r.Skip(4); r.SwapFloats(2); r.Skip(4); break; // interactive: sound, var min/max, linger
                    case 4: r.Skip(3); break; // compact wave
                    default: throw new InvalidDataException($"Unknown XACT variation table type {type}.");
                }
        }
        return r.Swapped;
    }

    // Mirrors FAudio's parse_track_events.
    static void SwapEventFloats(Reader r, bool hasFloatVariation)
    {
        int count = r.U8();
        for (int i = 0; i < count; i++)
        {
            int type = (int)(r.U32() & 0x1F);
            r.Skip(3); // random offset, separator
            switch (type)
            {
                case 0: r.Skip(1); break; // stop
                case 1: r.Skip(9); break; // play wave
                case 3: r.Skip(6); SkipTrackVariation(r); break; // play wave, track variation
                case 4: r.Skip(9); SwapEffectVariation(r, hasFloatVariation); break; // play wave, effect variation
                case 6: r.Skip(6); SwapEffectVariation(r, hasFloatVariation); SkipTrackVariation(r); break;
                case 7 or 8 or 16 or 17: // pitch, volume (repeating)
                    if ((r.U8() & 0x01) != 0) { r.SwapFloats(3); r.Skip(2); } // ramp: initial, slope, slope delta, duration
                    else
                    {
                        r.Skip(1); r.SwapFloats(2); r.Skip(5); // equation: flags, value1, value2, unknown
                        if (type >= 16) r.Skip(4); // repeats, frequency
                    }
                    break;
                case 9: r.Skip(4); break; // marker
                case 18: r.Skip(8); break; // marker repeating
                default: throw new InvalidDataException($"Unknown XACT event type {type}.");
            }
        }
    }

    static void SwapEffectVariation(Reader r, bool hasFloatVariation)
    {
        r.Skip(6); // min/max pitch, min/max volume
        if (hasFloatVariation) { r.SwapFloats(4); r.Skip(2); } // min/max frequency, min/max Q, flags
        else r.Skip(1);
    }

    static void SkipTrackVariation(Reader r)
    {
        int waves = (int)(r.U32() & 0xFFFF);
        r.Skip(4 + waves * 5);
    }

    sealed class Reader(byte[] data)
    {
        public int At;
        public int Swapped;
        public void Skip(int n) => At += n;
        public int U8() => data[At++];
        public int U8(int at) => data[at];
        public int U16() { int v = U16(At); At += 2; return v; }
        public int U16(int at) => BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(at));
        public uint U32() { uint v = U32(At); At += 4; return v; }
        public uint U32(int at) => BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at));
        public void SwapFloats(int count) { SwapFloats(At, count); At += count * 4; }
        public void SwapFloats(int at, int count)
        {
            for (int i = 0; i < count; i++) data.AsSpan(at + i * 4, 4).Reverse();
            Swapped += count;
        }
    }
}
