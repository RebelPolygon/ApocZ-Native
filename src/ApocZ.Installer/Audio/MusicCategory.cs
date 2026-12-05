using System.Buffers.Binary;
using System.Text;

namespace ApocZ.Installer.Audio;

/// <summary>
/// The game's XACT settings define a "Music" category, but every sound is in "Default", the theme song included, so
/// music can't have its own volume. This moves the sounds of the named cues (simple cues: one sound each) into the
/// Music category of an Xbox 360 sound bank (big-endian, as installed). Playback is otherwise unchanged: Music has the
/// same limits as Default. The header layout follows FAudio's FACT_INTERNAL_ParseSoundBank.
/// </summary>
static class MusicCategory
{
    public const ushort Music = 2;   // the categories in audio.xgs: Global 0, Default 1, Music 2

    /// <returns>The cues moved.</returns>
    public static List<string> Assign(byte[] xsb, IReadOnlyCollection<string> cues)
    {
        var moved = new List<string>();
        if (xsb.Length < 74 || !xsb.AsSpan(0, 4).SequenceEqual("KBDS"u8)) return moved;   // not a big-endian bank
        int U16(int at) => BinaryPrimitives.ReadUInt16BigEndian(xsb.AsSpan(at));
        int S32(int at) => BinaryPrimitives.ReadInt32BigEndian(xsb.AsSpan(at));
        int simpleCount = U16(19), complexCount = U16(21);
        int simpleOffset = S32(34), nameIndexOffset = S32(66);
        if (nameIndexOffset < 0 || simpleOffset < 0) return moved;
        for (int i = 0; i < simpleCount && i < simpleCount + complexCount; i++)
        {
            int nameAt = S32(nameIndexOffset + i * 6);
            if (nameAt <= 0 || nameAt >= xsb.Length) continue;
            int end = Array.IndexOf(xsb, (byte)0, nameAt);
            string name = Encoding.ASCII.GetString(xsb, nameAt, (end < 0 ? xsb.Length : end) - nameAt);
            if (!cues.Contains(name)) continue;
            int sound = S32(simpleOffset + i * 5 + 1);   // flags (1 byte), then the sound's offset
            if (sound <= 0 || sound + 3 > xsb.Length) continue;
            BinaryPrimitives.WriteUInt16BigEndian(xsb.AsSpan(sound + 1), Music);   // flags (1 byte), then category
            moved.Add(name);
        }
        return moved;
    }
}
