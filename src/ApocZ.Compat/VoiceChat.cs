using System.Reflection;
using Concentus;
using Concentus.Enums;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Audio;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using static SDL3.SDL;

namespace ApocZ.Compat;

/// <summary>
/// Vicinity voice chat, as the unreleased v1.3 promised: you hear survivors within about 100 yards, and players in your
/// party anywhere on the map. Settings → Audio: Voice Chat (Push to talk, the default, on B or the mouse's side button;
/// Voice activation; Off), Voice Quality (what you send) and Voice Volume (what you hear).
///
/// Sending: the microphone is read through SDL (48 kHz mono), cut into 20 ms frames and, while talking, sent to every
/// other player (ApocZ.Net.Voice, unreliable datagrams). Each frame says how it is encoded:
/// - Uncompressed: 16-bit PCM, about 770 kbit/s (fine on a LAN);
/// - Modern: Opus at 32 kbit/s, full band;
/// - Classic: Opus at 8 kbit/s, narrow band, close to an Xbox 360 headset.
/// Opus is Concentus, a pure C# port (no native library).
///
/// Hearing: each talker has its own stream. Their voice is louder the closer they are (full within 10 m, silent past
/// about 91 m, unless they are in your party), comes from their direction (left or right of where you face), is
/// muffled when a building is between you, and gets a light echo with distance. All of that is done here on the
/// samples, before they go to FNA's audio (FNA is unmodified).
/// </summary>
public static class VoiceChat
{
    [System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<Mode>))]
    public enum Mode { PushToTalk, VoiceActivation, Off }
    [System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<Quality>))]
    public enum Quality { Uncompressed, Modern, Classic }

    public static string Label(Mode m) => m switch { Mode.PushToTalk => "Push to talk", Mode.VoiceActivation => "Voice activation", _ => "Off" };

    const int Rate = 48000, FrameSamples = 960;   // 20 ms
    const float FullVolumeWithin = 1000, SilentBeyond = 9144;   // world units (~100 per metre): 10 m, 100 yards
    const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;

    // ---- Sending ---------------------------------------------------------------------------------------------------

    static IntPtr _mic;
    static bool _micFailed, _talking;
    static long _voiceUntil;   // voice activation: the gate stays open a moment after speech
    static readonly short[] Captured = new short[Rate];
    static int _captured;
    static IOpusEncoder? _modern, _classic;
    static readonly byte[] Encoded = new byte[1500];
    // Developer aid: APOCZ_VOICE_TEST=tone sends a test tone instead of the microphone; =path.wav loops that file.
    static readonly string? TestSignal = Environment.GetEnvironmentVariable("APOCZ_VOICE_TEST");
    static readonly short[]? TestFile = TestSignal is { } t && t != "tone" ? LoadWav(t) : null;
    static double _testPhase;
    static long _testSamples;

    /// <summary>Speech this loud or louder shows the speaker icon: about -38 dBFS, the voice activation threshold.
    /// Only the icon uses it; quieter push-to-talk audio is still sent.</summary>
    const double Audible = 0.0125;
    static long _audibleUntil;

    public static bool Talking => _talking;

    /// <summary>Root mean square of a frame, 0 to 1.</summary>
    static double Level(ReadOnlySpan<short> frame)
    {
        double sum = 0;
        foreach (var s in frame) sum += s * (double)s;
        return frame.Length == 0 ? 0 : Math.Sqrt(sum / frame.Length) / 32768;
    }

    /// <summary>Main thread, once a frame (FrameSync.EndFrame).</summary>
    public static void Frame(Game game)
    {
        var a = PortSettings.Current.Audio;
        bool inSession = ApocZ.Net.Voice.LocalId != 0;
        Receive(game);
        TraceNow();
        if (!inSession || a.VoiceChat == Mode.Off) { _talking = false; CloseMic(); return; }
        if (TestSignal == null && !OpenMic()) { _talking = false; return; }
        ReadMic(game, a);
    }

    static bool OpenMic()
    {
        if (_mic != IntPtr.Zero) return true;
        if (_micFailed) return false;
        try
        {
            SDL_InitSubSystem(SDL_InitFlags.SDL_INIT_AUDIO);
            var spec = new SDL_AudioSpec { format = SDL_AudioFormat.SDL_AUDIO_S16, channels = 1, freq = Rate };
            _mic = SDL_OpenAudioDeviceStream(0xFFFFFFFE /* SDL_AUDIO_DEVICE_DEFAULT_RECORDING */, ref spec, null!, IntPtr.Zero);
            if (_mic == IntPtr.Zero) { _micFailed = true; Console.Error.WriteLine("[voice] no microphone: " + SDL_GetError()); return false; }
            SDL_ResumeAudioStreamDevice(_mic);
            Console.Error.WriteLine("[voice] microphone open");
            return true;
        }
        catch (Exception e) { _micFailed = true; Console.Error.WriteLine("[voice] microphone failed: " + e.Message); return false; }
    }

    static void CloseMic()
    {
        if (_mic == IntPtr.Zero) return;
        SDL_DestroyAudioStream(_mic);
        _mic = IntPtr.Zero;
        _captured = 0;
    }

    static unsafe void ReadMic(Game game, AudioSettings a)
    {
        // Collect what arrived since the last frame (or the test tone, at the same rate).
        if (TestSignal != null)
        {
            long due = (long)(Clock.Elapsed.TotalSeconds * Rate) - _testSamples;
            for (; due > 0 && _captured < Captured.Length; due--, _testSamples++)
            {
                if (TestFile is { Length: > 0 } file) { Captured[_captured++] = file[_testSamples % file.Length]; continue; }
                bool on = _testSamples / Rate % 2 == 0;   // a second of tone, a second of silence
                Captured[_captured++] = on ? (short)(8000 * Math.Sin(_testPhase += 2 * Math.PI * 440 / Rate)) : (short)0;
            }
        }
        else
        {
            int available = SDL_GetAudioStreamAvailable(_mic) / 2;
            int take = Math.Min(available, Captured.Length - _captured);
            if (take > 0)
                fixed (short* p = &Captured[_captured])
                    _captured += SDL_GetAudioStreamData(_mic, (IntPtr)p, take * 2) / 2;
        }

        bool pushed = a.VoiceChat == Mode.PushToTalk && (TestSignal != null || game.IsActive && !PcInput.BlocksGameInput
            && (Keyboard.GetState().IsKeyDown(Keys.B) || Mouse.GetState().XButton1 == ButtonState.Pressed));
        int offset = 0;
        for (; _captured - offset >= FrameSamples; offset += FrameSamples)
        {
            var frame = Captured.AsSpan(offset, FrameSamples);
            bool send = a.VoiceChat == Mode.PushToTalk ? pushed : Gate(frame);
            _talking = send;
            if (send)
            {
                Send(frame, a.VoiceQuality);
                if (Level(frame) > Audible) _audibleUntil = Environment.TickCount64 + 300;
            }
        }
        if (offset > 0) { Array.Copy(Captured, offset, Captured, 0, _captured - offset); _captured -= offset; }
        if (a.VoiceChat == Mode.PushToTalk && !pushed) _talking = false;
    }

    /// <summary>Voice activation: open while the frame is louder than about -38 dBFS, and for 400 ms after.</summary>
    static bool Gate(ReadOnlySpan<short> frame)
    {
        if (Level(frame) > Audible) _voiceUntil = Environment.TickCount64 + 400;
        return Environment.TickCount64 < _voiceUntil;
    }

    static void Send(ReadOnlySpan<short> frame, Quality quality)
    {
        byte[] packet;
        if (quality == Quality.Uncompressed)
        {
            packet = new byte[1 + frame.Length * 2];
            packet[0] = (byte)Quality.Uncompressed;
            for (int i = 0; i < frame.Length; i++) BitConverter.TryWriteBytes(packet.AsSpan(1 + i * 2), frame[i]);
        }
        else
        {
            var encoder = quality == Quality.Classic ? _classic ??= Encoder(8000, OpusBandwidth.OPUS_BANDWIDTH_NARROWBAND)
                                                     : _modern ??= Encoder(32000, OpusBandwidth.OPUS_BANDWIDTH_FULLBAND);
            int n = encoder.Encode(frame, FrameSamples, Encoded, Encoded.Length);
            if (n <= 0) return;
            packet = new byte[1 + n];
            packet[0] = (byte)quality;
            Encoded.AsSpan(0, n).CopyTo(packet.AsSpan(1));
        }
        ApocZ.Net.Voice.Send(packet);
        _sent++;
    }

    // Developer aid: APOCZ_TRACE_VOICE=1 logs, every 5 s, frames sent, received and played, and each talker's level.
    static readonly bool Trace = Environment.GetEnvironmentVariable("APOCZ_TRACE_VOICE") == "1";
    static int _sent, _received, _played;
    static long _traceAt;

    static void TraceNow()
    {
        if (!Trace || Environment.TickCount64 < _traceAt) return;
        _traceAt = Environment.TickCount64 + 5000;
        Console.Error.WriteLine($"[voice] 5 s: sent {_sent}, received {_received}, played {_played}; " + string.Join(", ",
            Talkers.Values.Select(t => $"{t.Name}: {t.Frames} frames, volume {t.Sound?.Volume:0.00} pan {t.Sound?.Pan:0.00} at {_distanceOf.GetValueOrDefault(t.Id):0} units{(t.Occluded ? " (muffled)" : "")}")));
        _sent = _received = _played = 0;
    }

    static IOpusEncoder Encoder(int bitrate, OpusBandwidth bandwidth)
    {
        OpusCodecFactory.AttemptToUseNativeLibrary = false;
        var e = OpusCodecFactory.CreateEncoder(Rate, 1, OpusApplication.OPUS_APPLICATION_VOIP);
        e.Bitrate = bitrate;
        e.Bandwidth = bandwidth;
        e.SignalType = OpusSignal.OPUS_SIGNAL_VOICE;
        e.UseInbandFEC = true;
        e.PacketLossPercent = 5;
        return e;
    }

    // ---- Hearing ---------------------------------------------------------------------------------------------------

    sealed class Talker
    {
        public required byte Id;
        public string Name = "";
        public IOpusDecoder? Decoder;
        public DynamicSoundEffectInstance? Sound;
        public long LastHeard, LastSight, AudibleUntil;
        public bool Occluded, Started;
        public float Low;                                   // one-pole low-pass state (muffling)
        public readonly float[] Echo = new float[Rate / 10];   // 100 ms delay line
        public int EchoAt, Frames;
    }

    static readonly Dictionary<byte, Talker> Talkers = [];
    static readonly short[] Decoded = new short[FrameSamples * 6];

    static void Receive(Game game)
    {
        long now = Environment.TickCount64;
        var a = PortSettings.Current.Audio;
        while (ApocZ.Net.Voice.TryReceive(out var frame))
        {
            if (a.VoiceChat == Mode.Off || frame.Data.Length < 2) continue;
            _received++;
            if (!Talkers.TryGetValue(frame.Sender, out var t)) Talkers[frame.Sender] = t = new Talker { Id = frame.Sender };
            t.LastHeard = now;
            int samples = Decode(t, frame.Data);
            if (samples <= 0) continue;
            if (Level(Decoded.AsSpan(0, samples)) > Audible) t.AudibleUntil = now + 300;
            Play(t, samples);
        }
        // Place every talker heard recently; release the ones gone quiet for a while.
        foreach (var t in Talkers.Values.ToList())
        {
            if (now - t.LastHeard > 30000) { t.Sound?.Dispose(); Talkers.Remove(t.Id); continue; }
            if (t.Sound != null) Place(t, now);
        }
    }

    static int Decode(Talker t, byte[] data)
    {
        try
        {
            var quality = (Quality)data[0];
            if (quality == Quality.Uncompressed)
            {
                int n = Math.Min((data.Length - 1) / 2, Decoded.Length);
                for (int i = 0; i < n; i++) Decoded[i] = BitConverter.ToInt16(data, 1 + i * 2);
                return n;
            }
            OpusCodecFactory.AttemptToUseNativeLibrary = false;
            t.Decoder ??= OpusCodecFactory.CreateDecoder(Rate, 1);
            return t.Decoder.Decode(data.AsSpan(1), Decoded, Decoded.Length, false);
        }
        catch (Exception) { return 0; }   // a damaged frame: skip it
    }

    static void Play(Talker t, int samples)
    {
        if (t.Sound == null)
        {
            t.Sound = new DynamicSoundEffectInstance(Rate, AudioChannels.Mono);
            t.Name = ApocZ.Net.Voice.NameOf(t.Id) ?? "?";
        }
        // Muffled through walls (a low-pass around 900 Hz) and a light echo that grows with distance.
        float muffle = t.Occluded ? 0.11f : 1f;   // one-pole coefficient: 1 = no filtering
        float wet = EchoMix(t);
        var bytes = new byte[samples * 2];
        for (int i = 0; i < samples; i++)
        {
            float s = Decoded[i];
            t.Low += muffle * (s - t.Low);
            s = t.Low;
            float echoed = t.Echo[t.EchoAt];
            t.Echo[t.EchoAt] = s + echoed * 0.35f;
            t.EchoAt = (t.EchoAt + 1) % t.Echo.Length;
            s += echoed * wet;
            short v = (short)Math.Clamp(s, short.MinValue, short.MaxValue);
            bytes[i * 2] = (byte)v;
            bytes[i * 2 + 1] = (byte)(v >> 8);
        }
        if (t.Sound.PendingBufferCount > 8) return;   // far behind (a stall): drop rather than lag
        t.Sound.SubmitBuffer(bytes);
        _played++;
        t.Frames++;
        // Start once three frames (60 ms) are queued, which smooths over network jitter.
        if (!t.Started && t.Sound.PendingBufferCount >= 3) { t.Sound.Play(); t.Started = true; }
        else if (t.Started && t.Sound.State != SoundState.Playing) t.Sound.Play();
    }

    // ---- Where the talker is ---------------------------------------------------------------------------------------

    static float EchoMix(Talker t) => Math.Clamp((_distanceOf.GetValueOrDefault(t.Id, 0) - 2000) / 7000, 0, 1) * 0.3f;

    static readonly Dictionary<byte, float> _distanceOf = [];

    /// <summary>Volume and pan from where the talker stands relative to the listener; occlusion every 250 ms.</summary>
    static void Place(Talker t, long now)
    {
        var a = PortSettings.Current.Audio;
        float volume = Gain(a.Master) * Gain(a.VoiceVolume);
        float pan = 0;
        var where = Positions(t.Id);
        // Nowhere to be found (not spawned, dead, or leaving): not in earshot, unless in the party.
        if (where == null) volume *= InParty(t.Name) ? 0.7f : 0f;
        if (where is var (me, forward, them, eyesMe, eyesThem))
        {
            float d = Vector3.Distance(new Vector3(me.X, 0, me.Z), new Vector3(them.X, 0, them.Z));
            _distanceOf[t.Id] = d;
            bool party = InParty(t.Name);
            float falloff = d <= FullVolumeWithin ? 1 : Math.Clamp(1 - (d - FullVolumeWithin) / (SilentBeyond - FullVolumeWithin), 0, 1);
            if (party) falloff = Math.Max(falloff, 0.7f);
            if (now - t.LastSight > 250) { t.LastSight = now; t.Occluded = d > 150 && Blocked(eyesMe, eyesThem); }
            volume *= falloff * (t.Occluded ? 0.6f : 1f);
            var right = Vector3.Cross(forward, Vector3.Up);
            var to = them - me; to.Y = 0;
            if (to.LengthSquared() > 1) { to.Normalize(); pan = Math.Clamp(Vector3.Dot(to, right), -1, 1) * 0.8f; }
        }
        t.Sound!.Volume = Math.Clamp(volume, 0, 1);
        t.Sound.Pan = pan;
    }

    static float Gain(int percent) => Math.Clamp(percent, 0, 100) / 100f * (Math.Clamp(percent, 0, 100) / 100f);

    static Func<object?, Array?>? _netPlayers;
    static FieldInfo? _netGamerRef, _position, _flatDirection;
    static MethodInfo? _ray, _inClan;

    /// <summary>The local player's position and facing, and the talker's position (null if either is missing).</summary>
    static (Vector3 Me, Vector3 Forward, Vector3 Them, Vector3 EyesMe, Vector3 EyesThem)? Positions(byte id)
    {
        try
        {
            var engine = EngineFields.Type("EGEngine.EGENetWorkNext");
            if (engine == null) return null;
            _netPlayers ??= EngineFields.Getter<Array?>(engine, "NetPlayers");
            var players = (Array?)EngineFields.Type("EGEngine.LevelBaseMenu")?.GetField("Players", Any)?.GetValue(null);
            int index = EngineFields.Type("EGEngine.EndGameEngine")?.GetField("controllingPlayer", Any)?.GetValue(null) is PlayerIndex pi ? (int)pi : 0;
            var me = players?.GetValue(index);
            if (me == null) return null;
            _position ??= me.GetType().GetField("vecPosition", Any);
            _flatDirection ??= me.GetType().GetField("vecFlatDirection", Any);
            object? them = null;
            foreach (var p in _netPlayers(null) ?? Array.Empty<object>())
            {
                if (p == null) continue;
                _netGamerRef ??= p.GetType().GetField("NetGamerRef", Any);
                if (_netGamerRef?.GetValue(p) is Microsoft.Xna.Framework.Net.NetworkGamer g && g.Id == id) { them = p; break; }
            }
            if (them == null) return null;
            var a = (Vector3)_position!.GetValue(me)!;
            var b = (Vector3)_position.GetValue(them)!;
            var f = _flatDirection?.GetValue(me) is Vector3 v && v.LengthSquared() > 1e-4f ? Vector3.Normalize(new Vector3(v.X, 0, v.Z)) : Vector3.UnitZ;
            return (a, f, b, a, b);
        }
        catch (Exception) { return null; }
    }

    /// <summary>True when the level's collision (buildings, props) is between the two points.</summary>
    static bool Blocked(Vector3 from, Vector3 to)
    {
        try
        {
            _ray ??= EngineFields.Type("EGEngine.LevelOutside")?.GetMethods(Any).FirstOrDefault(m => m.Name == "RayCast" && m.GetParameters().Length == 5);
            if (_ray == null) return false;
            var direction = to - from;
            float length = direction.Length();
            if (length < 1) return false;
            direction /= length;
            object[] args = [0, from, direction, Vector3.Zero, Vector3.UnitY];
            var material = _ray.Invoke(null, args);
            return material?.ToString() != "Undefined" && Vector3.Distance(from, (Vector3)args[3]) < length - 50;
        }
        catch (Exception) { return false; }
    }

    static bool InParty(string name)
    {
        try
        {
            var clans = EngineFields.Type("EGEngine.AIBase")?.GetField("Clans", Any)?.GetValue(null);
            _inClan ??= clans?.GetType().GetMethod("IsInClan", Any);
            return clans != null && _inClan?.Invoke(clans, [name]) is true;
        }
        catch (Exception) { return false; }
    }

    // ---- Who's talking (drawn with the HUD) ------------------------------------------------------------------------

    static SpriteBatch? _batch;

    static Texture2D? _speaker;

    /// <summary>A speaker icon at the bottom left while you are audibly talking, and one beside the name of each
    /// player you can hear talking, as on the Xbox 360.</summary>
    public static void Draw(Game game)
    {
        if (!Hud.Shown() || ApocZ.Net.Voice.LocalId == 0) return;
        long now = Environment.TickCount64;
        bool me = _talking && now < _audibleUntil;
        var speaking = Talkers.Values.Where(t => now < t.AudibleUntil && t.Sound is { Volume: > 0.01f }).Select(t => t.Name).ToList();
        if (speaking.Count == 0 && !me) return;
        if (EngineFields.Type("EGEngine.Menu")?.GetField("defaultFont", Any)?.GetValue(null) is not SpriteFont font) return;
        var device = game.GraphicsDevice;
        _batch ??= new SpriteBatch(device);
        _speaker ??= SpeakerIcon(device);
        var viewport = device.Viewport;
        device.Viewport = VirtualScreen.UiViewport(device);
        _batch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, null, null, null, null, VirtualScreen.UiTransform);
        float y = 440;
        var shadow = new Color(0, 0, 0, 160);
        void Icon(Color c)
        {
            _batch.Draw(_speaker, new Rectangle(122, (int)y, 28, 28), shadow);   // a soft shadow, readable on bright ground
            _batch.Draw(_speaker, new Rectangle(120, (int)y - 2, 28, 28), c);
        }
        if (me) { Icon(Color.Gold); y -= 28; }
        foreach (var name in speaking)
        {
            Icon(Color.LightGray);
            _batch.DrawString(font, name, new Vector2(156, y + 2), shadow, 0, Vector2.Zero, 0.75f, SpriteEffects.None, 0);
            _batch.DrawString(font, name, new Vector2(154, y), Color.LightGray, 0, Vector2.Zero, 0.75f, SpriteEffects.None, 0);
            y -= 28;
        }
        _batch.End();
        device.Viewport = viewport;
    }

    /// <summary>A white speaker with two sound waves, 64 pixels square, drawn here (no game art), tinted when drawn.</summary>
    static Texture2D SpeakerIcon(GraphicsDevice device)
    {
        const int N = 64, S = 4;   // 4x4 samples per pixel for smooth edges
        bool Inside(float x, float y)
        {
            float dy = Math.Abs(y - 32);
            if (x >= 8 && x <= 20 && dy <= 9) return true;                       // the box
            if (x >= 20 && x <= 34 && dy <= 9 + (x - 20) * 1.1f) return true;     // the cone
            float dx = x - 30, r = MathF.Sqrt(dx * dx + dy * dy);
            bool ahead = dx > 0 && dy < dx * 1.1f;                               // within about 48 degrees of straight ahead
            return ahead && (r is >= 13 and <= 18 || r is >= 23 and <= 28);     // the waves
        }
        var pixels = new Color[N * N];
        for (int py = 0; py < N; py++)
            for (int px = 0; px < N; px++)
            {
                int hits = 0;
                for (int sy = 0; sy < S; sy++)
                    for (int sx = 0; sx < S; sx++)
                        if (Inside(px + (sx + 0.5f) / S, py + (sy + 0.5f) / S)) hits++;
                pixels[py * N + px] = Color.White * (hits / (float)(S * S));
            }
        var texture = new Texture2D(device, N, N);
        texture.SetData(pixels);
        return texture;
    }

    /// <summary>A WAV file (16-bit PCM, any rate and channel count) as 48 kHz mono, for APOCZ_VOICE_TEST.</summary>
    static short[]? LoadWav(string path)
    {
        try
        {
            using var r = new BinaryReader(File.OpenRead(path));
            if (new string(r.ReadChars(4)) != "RIFF") throw new InvalidDataException("not a WAV file");
            r.ReadInt32();
            if (new string(r.ReadChars(4)) != "WAVE") throw new InvalidDataException("not a WAV file");
            int channels = 0, rate = 0, bits = 0;
            while (r.BaseStream.Position + 8 <= r.BaseStream.Length)
            {
                string id = new(r.ReadChars(4));
                int size = r.ReadInt32();
                long next = r.BaseStream.Position + size + (size & 1);
                if (id == "fmt ")
                {
                    if (r.ReadInt16() != 1) throw new InvalidDataException("not PCM");
                    channels = r.ReadInt16(); rate = r.ReadInt32(); r.ReadInt32(); r.ReadInt16(); bits = r.ReadInt16();
                    if (bits != 16) throw new InvalidDataException("not 16-bit");
                }
                else if (id == "data" && channels > 0)
                {
                    int frames = size / 2 / channels;
                    var mono = new float[frames];
                    for (int i = 0; i < frames; i++)
                    {
                        float sum = 0;
                        for (int c = 0; c < channels; c++) sum += r.ReadInt16();
                        mono[i] = sum / channels;
                    }
                    int count = (int)((long)frames * Rate / rate);
                    var result = new short[count];
                    for (int i = 0; i < count; i++)
                    {
                        double at = (double)i * rate / Rate;
                        int i0 = Math.Min((int)at, frames - 1), i1 = Math.Min(i0 + 1, frames - 1);
                        result[i] = (short)Math.Clamp(mono[i0] + (mono[i1] - mono[i0]) * (at - i0), short.MinValue, short.MaxValue);
                    }
                    Console.Error.WriteLine($"[voice] test signal: {path} ({count / (double)Rate:0.0} s, looped)");
                    return result;
                }
                r.BaseStream.Position = next;
            }
            throw new InvalidDataException("no audio data");
        }
        catch (Exception e) { Console.Error.WriteLine($"[voice] can't use {path} as the test signal: {e.Message}"); return null; }
    }

    static readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();
}
