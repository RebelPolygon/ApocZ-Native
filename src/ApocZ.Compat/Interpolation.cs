using System.Linq.Expressions;
using System.Reflection;
using Microsoft.Xna.Framework;

namespace ApocZ.Compat;

/// <summary>
/// Draw-time blending of everything that moves, between the previous simulation tick and the one on screen (see
/// docs/rendering.md). FrameSync interpolates the camera; this does the rest: skinned poses
/// (zombies, the bear, player bodies, the first-person arms), world transforms (zombies, the bear, vehicles), the
/// first-person weapon and its sights, the zombies' GPU animation frame and crossfade, and the flashlight.
///
/// The relinker routes the draw methods' reads of per-slot state through here (never the simulation's). Each value
/// is recorded the first time it's drawn in a tick; the record from the tick before is the other end of the blend.
/// Something not drawn in the previous tick (just came into view, pool slot reused) is shown as its tick says.
/// Gameplay is untouched: only what the draw reads changes, and only for that draw.
/// </summary>
public static class Interpolation
{
    /// <summary>Developer switch (APOCZ_INTERPOLATE=camera): interpolate only the camera, as before.</summary>
    static readonly bool CameraOnly = Environment.GetEnvironmentVariable("APOCZ_INTERPOLATE") == "camera";

    /// <summary>Developer switch (APOCZ_WEAPON_VIEW=tick): draw the first-person weapon with the tick's view
    /// instead of the interpolated one. Either way its pose relative to the camera is blended, so on screen the two
    /// match; the interpolated view keeps its lighting consistent with the rest of the frame.</summary>
    public static readonly bool WeaponOnTickView = Environment.GetEnvironmentVariable("APOCZ_WEAPON_VIEW") == "tick";

    static bool Active => !CameraOnly && FrameSync.Interpolating;

    /// <summary>The first-person weapon is drawn with the tick's view (FrameSync.TickView) only when its pose isn't blended.</summary>
    public static bool WeaponUsesTickView => WeaponOnTickView || CameraOnly;
    static long Tick => FrameSync.ShownTick;
    static float A => FrameSync.Alpha;

    // ---- Tracks: one per drawn thing ----------------------------------------------------------------------------

    struct Pose
    {
        public Vector3 Scale, Translation;
        public Quaternion Rotation;
        public bool Rigid;          // false: not a scale, rotation and translation (NaN, shear, mirrored); blend elementwise
        public Matrix Raw;
    }

    sealed class Track
    {
        public long Tick = long.MinValue, Frame = -1, Seen;
        public bool HasPrev;
        public Pose[] Prev = [], Cur = [];
        public Matrix[] Out = [];
        public Matrix One;
        public float PrevF, CurF, OutF;
        public Vector3 PrevV, CurV, PrevV2, CurV2;
        public object? Clone;
    }

    static readonly Dictionary<object, Track> Tracks = new(ReferenceEqualityComparer.Instance);
    static readonly Dictionary<(object, int), Track> Keyed = new();

    static Track Get(object key)
    {
        if (!Tracks.TryGetValue(key, out var t)) Tracks[key] = t = new Track();
        t.Seen = FrameSync.FrameNumber;
        return t;
    }

    static Track Get(object key, int sub)
    {
        if (!Keyed.TryGetValue((key, sub), out var t)) Keyed[(key, sub)] = t = new Track();
        t.Seen = FrameSync.FrameNumber;
        return t;
    }

    /// <summary>True when the track has moved on to the shown tick in this call (record the new value).</summary>
    static bool Advance(Track t)
    {
        if (t.Tick == Tick) return false;
        t.HasPrev = t.Tick == Tick - 1;
        (t.Prev, t.Cur) = (t.Cur, t.Prev);
        (t.PrevF, t.PrevV, t.PrevV2) = (t.CurF, t.CurV, t.CurV2);
        t.Tick = Tick;
        t.Frame = -1;
        return true;
    }

    static Pose Decompose(in Matrix m)
    {
        var p = new Pose { Raw = m };
        // The engine sometimes produces NaN transforms (harmless when drawn as they are); FNA's Decompose throws on
        // them, so they're blended as plain matrices instead.
        if (!IsFinite(m)) return p;
        if (m.Decompose(out p.Scale, out p.Rotation, out p.Translation) && float.IsFinite(p.Rotation.W))
        {
            p.Rotation = Quaternion.Normalize(p.Rotation);
            // Only if it rebuilds into the same matrix. Ragdoll bones are built from the simulated points with axes
            // that aren't perpendicular (and some mirrored), and the game draws that shear as it is; decomposing would
            // lose it and bend the limbs differently from the game, even on the tick itself.
            var back = Matrix.CreateScale(p.Scale) * Matrix.CreateFromQuaternion(p.Rotation);
            float size = MathF.Max(MathF.Abs(p.Scale.X), MathF.Max(MathF.Abs(p.Scale.Y), MathF.Abs(p.Scale.Z)));
            float error = MaxDiff3x3(back, m);
            p.Rigid = error <= 1e-3f * MathF.Max(size, 1e-6f);
            if (TraceRigid) { Decomposed++; if (!p.Rigid) { NotRigid++; if (error / size > WorstError) WorstError = error / size; } }
        }
        return p;
    }

    static float MaxDiff3x3(in Matrix a, in Matrix b) =>
        MathF.Max(MathF.Max(MathF.Max(MathF.Abs(a.M11 - b.M11), MathF.Abs(a.M12 - b.M12)), MathF.Max(MathF.Abs(a.M13 - b.M13), MathF.Abs(a.M21 - b.M21))),
                  MathF.Max(MathF.Max(MathF.Max(MathF.Abs(a.M22 - b.M22), MathF.Abs(a.M23 - b.M23)), MathF.Max(MathF.Abs(a.M31 - b.M31), MathF.Abs(a.M32 - b.M32))), MathF.Abs(a.M33 - b.M33)));

    // Developer aid: APOCZ_TRACE_RIGID=1 logs, every 5 s, how many matrices were blended elementwise because they
    // weren't rigid, and the worst rebuild error among them (relative to their scale).
    static readonly bool TraceRigid = Environment.GetEnvironmentVariable("APOCZ_TRACE_RIGID") == "1";
    static long Decomposed, NotRigid, _rigidReportFrame;
    static float WorstError;

    static void ReportRigid()
    {
        if (!TraceRigid || FrameSync.FrameNumber - _rigidReportFrame < 300) return;
        _rigidReportFrame = FrameSync.FrameNumber;
        Console.Error.WriteLine($"[interp] {Decomposed} matrices recorded, {NotRigid} not rigid (blended elementwise), worst rebuild error {WorstError:0.000} x scale");
        Decomposed = NotRigid = 0; WorstError = 0;
    }

    static bool IsFinite(in Matrix m) =>
        float.IsFinite(m.M11 + m.M12 + m.M13 + m.M14 + m.M21 + m.M22 + m.M23 + m.M24 +
                       m.M31 + m.M32 + m.M33 + m.M34 + m.M41 + m.M42 + m.M43 + m.M44);

    static Matrix Blend(in Pose a, in Pose b, float t)
    {
        if (!a.Rigid || !b.Rigid) return Matrix.Lerp(a.Raw, b.Raw, t);
        var r = Quaternion.Slerp(a.Rotation, b.Rotation, t);
        return Matrix.CreateScale(Vector3.Lerp(a.Scale, b.Scale, t)) * Matrix.CreateFromQuaternion(r)
             * Matrix.CreateTranslation(Vector3.Lerp(a.Translation, b.Translation, t));
    }

    static Matrix Compose(in Pose p) => p.Raw;

    /// <summary>Records <paramref name="cur"/> (times <paramref name="pre"/>) for this tick and returns the
    /// blend for this frame (times <paramref name="post"/>), cached per frame.</summary>
    static Matrix[] BlendArray(Track t, Matrix[] cur, in Matrix pre, in Matrix post, bool identity)
    {
        if (Advance(t) || t.Cur.Length != cur.Length)
        {
            if (t.Cur.Length != cur.Length) { t.Cur = new Pose[cur.Length]; t.Prev = new Pose[cur.Length]; t.HasPrev = false; }
            for (int i = 0; i < cur.Length; i++) t.Cur[i] = Decompose(identity ? cur[i] : cur[i] * pre);
        }
        if (t.Frame == FrameSync.FrameNumber) return t.Out;
        t.Frame = FrameSync.FrameNumber;
        if (t.Out.Length != cur.Length) t.Out = new Matrix[cur.Length];
        float a = A;
        for (int i = 0; i < cur.Length; i++)
        {
            var m = t.HasPrev ? Blend(t.Prev[i], t.Cur[i], a) : Compose(t.Cur[i]);
            t.Out[i] = identity ? m : m * post;
        }
        return t.Out;
    }

    static ref Matrix BlendOne(Track t, Matrix cur, Matrix pre, Matrix post, bool identity)
    {
        if (Advance(t) || t.Cur.Length != 1)
        {
            if (t.Cur.Length != 1) { t.Cur = new Pose[1]; t.Prev = new Pose[1]; }
            t.Cur[0] = Decompose(identity ? cur : cur * pre);
        }
        if (t.Frame == FrameSync.FrameNumber) return ref t.One;
        t.Frame = FrameSync.FrameNumber;
        var m = t.HasPrev ? Blend(t.Prev[0], t.Cur[0], A) : Compose(t.Cur[0]);
        t.One = identity ? m : m * post;
        return ref t.One;
    }

    // ---- World-space things: zombies, the bear ------------------------------------------------------------------

    static readonly Matrix Identity = Matrix.Identity;

    /// <summary>A per-slot world transform (`WorldTransform[slot]`), blended. A jump of more than a few hundred units
    /// (the zombie pool reusing a body for another zombie) isn't blended.</summary>
    public static ref Matrix World(Matrix[] slots, int slot)
    {
        if (!Active) { Probe(slots, slots[slot].Translation); return ref slots[slot]; }
        var t = Get(slots);
        bool advanced = t.Tick != Tick;
        ref var m = ref BlendOne(t, slots[slot], Identity, Identity, identity: true);
        if (advanced && t.HasPrev && Vector3.DistanceSquared(t.Prev[0].Translation, t.Cur[0].Translation) > 300f * 300f)
        {
            t.HasPrev = false;
            t.Frame = -1;
            return ref BlendOne(t, slots[slot], Identity, Identity, identity: true);
        }
        Probe(slots, m.Translation);
        return ref m;
    }

    /// <summary>A zombie's GPU animation frame (`ZombieLODEntry.FrameIndex[slot]`; the shader blends neighbouring
    /// keyframes by the fraction). Advances by 0.5 a tick; a wrap or a new clip isn't blended.</summary>
    public static float AnimFrame(float[] slots, int slot)
    {
        float cur = slots[slot];
        if (!Active) { ProbeFrame(slots, cur); return cur; }
        var t = Get(slots);
        if (Advance(t)) t.CurF = cur;
        if (t.Frame == FrameSync.FrameNumber) return t.OutF;
        t.Frame = FrameSync.FrameNumber;
        float d = t.CurF - t.PrevF;
        t.OutF = t.HasPrev && d >= 0 && d <= 1.01f ? t.PrevF + d * A : t.CurF;
        ProbeFrame(slots, t.OutF);
        return t.OutF;
    }

    static Func<object, float>? _blendTime;

    /// <summary>A zombie's animation crossfade weight (Animation.GetAnimationBlendTime), blended between ticks.</summary>
    public static float BlendTime(object animation)
    {
        _blendTime ??= Method<Func<object, float>>(animation.GetType(), "GetAnimationBlendTime");
        float cur = _blendTime(animation);
        if (!Active) return cur;
        var t = Get(animation, 1);
        if (Advance(t)) t.CurF = cur;
        return t.HasPrev ? MathHelper.Lerp(t.PrevF, t.CurF, A) : t.CurF;
    }

    // ---- Skinned poses ------------------------------------------------------------------------------------------

    static Func<object?, Matrix[][]>? _skin, _bones;

    static Matrix[] SkinOf(object animation, int slot) =>
        (_skin ??= EngineFields.Getter<Matrix[][]>(animation.GetType(), "SkinTransformBlend"))(animation)[slot];

    static Matrix BoneOf(object animation, int slot, int bone) =>
        (_bones ??= EngineFields.Getter<Matrix[][]>(animation.GetType(), "WorldTransformBlend"))(animation)[slot][bone];

    /// <summary>Animation.GetSkinTransforms(slot) for a body drawn in its own model space (third-person player,
    /// other players, the bear): each bone's rotation is slerped and its translation lerped.</summary>
    public static Matrix[] SkinTransforms(object animation, int slot)
    {
        var cur = SkinOf(animation, slot);
        if (!Active) return cur;
        return BlendArray(Get(animation, 2), cur, Identity, Identity, identity: true);
    }

    /// <summary>Animation.GetWorldTransformBlend(slot, bone, out m) for a model-space body (the hand that holds a
    /// third-person weapon).</summary>
    public static void WorldTransformBlend(object animation, int slot, int bone, out Matrix m)
    {
        m = BoneOf(animation, slot, bone);
        if (!Active) return;
        m = BlendOne(Get(animation, 100 + bone), m, Identity, Identity, identity: true);
    }

    // ---- First person: blended relative to the camera ------------------------------------------------------------

    static int _fpPlayer = -1;

    /// <summary>Start of each first-person weapon draw method: whose camera the weapon hangs from.</summary>
    public static void FirstPerson(object player) => _fpPlayer = FrameSync.PlayerSlot(player);

    /// <summary>The first-person arms and weapon are placed relative to the tick's camera. Their pose is blended in
    /// that camera's space (pose x tick view), then put back into the world with the view they're drawn with, so on
    /// screen they move only by their own animation, smoothly, and never swim against the camera.</summary>
    static bool FirstPersonSpace(out Matrix pre, out Matrix post)
    {
        pre = post = Matrix.Identity;
        if (_fpPlayer < 0 || !FrameSync.CameraViews(_fpPlayer, out var tick, out var shown)) return false;
        pre = tick;
        post = Matrix.Invert(WeaponOnTickView ? tick : shown);
        return true;
    }

    /// <summary>Animation.GetSkinTransforms(slot) for the first-person arms (world-space bones).</summary>
    public static Matrix[] FirstPersonSkinTransforms(object animation, int slot)
    {
        var cur = SkinOf(animation, slot);
        if (!Active || !FirstPersonSpace(out var pre, out var post))
        {
            if (cur.Length > 0 && FrameSync.TickWorldView(_fpPlayer, out var v)) { ProbeArm = Vector3.Transform(cur[Math.Min(10, cur.Length - 1)].Translation, v); ProbeArmFrame = FrameSync.FrameNumber; }
            return cur;
        }
        var r = BlendArray(Get(animation, 3), cur, pre, post, identity: false);
        if (r.Length > 0) { ProbeArm = Vector3.Transform(r[Math.Min(10, r.Length - 1)].Translation, Matrix.Invert(post)); ProbeArmFrame = FrameSync.FrameNumber; }
        return r;
    }

    /// <summary>Animation.GetWorldTransformBlend for the first-person arms (the holographic sight's mount).</summary>
    public static void FirstPersonWorldTransformBlend(object animation, int slot, int bone, out Matrix m)
    {
        m = BoneOf(animation, slot, bone);
        if (!Active || !FirstPersonSpace(out var pre, out var post)) return;
        m = BlendOne(Get(animation, 200 + bone), m, pre, post, identity: false);
    }

    /// <summary>A first-person weapon part's per-slot world matrix (`matWeaponTransform[slot]`, the magazine,
    /// bolt, knife, grenade launcher, scope and sights).</summary>
    public static ref Matrix FirstPersonPart(Matrix[] slots, int slot)
    {
        if (!Active || !FirstPersonSpace(out var pre, out var post)) return ref slots[slot];
        return ref BlendOne(Get(slots), slots[slot], pre, post, identity: false);
    }

    // ---- Render-space things: vehicles ---------------------------------------------------------------------------

    /// <summary>A vehicle's per-slot matrix, which the simulation stores relative to that slot's render origin: blended
    /// in world space and returned relative to the shown slot's origin.</summary>
    public static ref Matrix RenderSpace(Matrix[] slots, int slot)
    {
        if (!Active || !FrameSync.RenderOrigin(out var origin)) { ProbeVehicleAt(slots, slots[slot].Translation); return ref slots[slot]; }
        var toWorld = Matrix.CreateTranslation(origin);
        var t = Get(slots);
        bool advanced = t.Tick != Tick;
        ref var m = ref BlendOne(t, slots[slot], toWorld, Matrix.CreateTranslation(-origin), identity: false);
        if (advanced && t.HasPrev && Vector3.DistanceSquared(t.Prev[0].Translation, t.Cur[0].Translation) > 600f * 600f)
        {
            t.HasPrev = false; t.Frame = -1;
            ref var snapped = ref BlendOne(t, slots[slot], toWorld, Matrix.CreateTranslation(-origin), identity: false);
            ProbeVehicleAt(slots, snapped.Translation);
            return ref snapped;
        }
        ProbeVehicleAt(slots, m.Translation);
        return ref m;
    }

    // ---- Player bodies ---------------------------------------------------------------------------------------------

    static Func<object?, Vector3>? _vecPosition;

    /// <summary>PlayerBase.vecPosition where a body is drawn. A local player's comes from the shown slot (its
    /// interpolated copy); another player's live position is blended between the values seen on each tick.</summary>
    public static Vector3 BodyPosition(object player, int slot)
    {
        _vecPosition ??= EngineFields.Getter<Vector3>(player.GetType(), "vecPosition");
        if (FrameSync.ShownCameraPos(player, slot, out var p)) { if (FrameSync.PlayerSlot(player) == 0) { ProbeBody = p; ProbeBodyFrame = FrameSync.FrameNumber; } return p; }
        var cur = _vecPosition(player);
        if (!Active) return cur;
        var t = Get(player, 4);
        if (Advance(t)) t.CurV = cur;
        return t.HasPrev && Vector3.DistanceSquared(t.PrevV, t.CurV) < 400f * 400f ? Vector3.Lerp(t.PrevV, t.CurV, A) : t.CurV;
    }

    // ---- Lights ------------------------------------------------------------------------------------------------

    static Func<object?, int>? _lightType;
    static Func<object?, bool>? _lightDynamic;
    static Func<object?, Vector3>? _lightPos, _lightDir;
    static Action<object?, Vector3>? _setPos, _setDir;
    static Action<object, object>? _copyLight;
    static Type? _lightClass;
    static long _lightFrame = -1;
    static int _spotIndex;

    /// <summary>ePointLights.ProcessDefferedLights, for each light it's about to draw: a dynamic spot light (the
    /// flashlight; the simulation adds it again every tick) is replaced by a copy whose position and direction are
    /// blended between ticks.</summary>
    public static object Light(object light, object player)
    {
        if (!Active || light == null) return light!;
        if (_lightClass != light.GetType())
        {
            var t = light.GetType();
            _lightType = EngineFields.Getter<int>(t, "eType");
            _lightDynamic = EngineFields.Getter<bool>(t, "IsDynamic");
            _lightPos = EngineFields.Getter<Vector3>(t, "Position");
            _lightDir = EngineFields.Getter<Vector3>(t, "SpotDirection");
            _setPos = EngineFields.Setter<Vector3>(t, "Position");
            _setDir = EngineFields.Setter<Vector3>(t, "SpotDirection");
            _copyLight = EngineFields.CopyAll(t);
            _lightClass = t;
        }
        if (_lightType!(light) != 3 /* SpotLight */ || !_lightDynamic!(light)) return light;
        if (_lightFrame != FrameSync.FrameNumber) { _lightFrame = FrameSync.FrameNumber; _spotIndex = 0; }
        var track = Get(player, 1000 + _spotIndex++);
        if (Advance(track)) { track.CurV = _lightPos!(light); track.CurV2 = _lightDir!(light); }
        if (!track.HasPrev || Vector3.DistanceSquared(track.PrevV, track.CurV) > 300f * 300f) return light;
        var copy = track.Clone ??= System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(_lightClass!);
        _copyLight!(light, copy);
        var pos = Vector3.Lerp(track.PrevV, track.CurV, A);
        var dir = Vector3.Lerp(track.PrevV2, track.CurV2, A);
        if (dir.LengthSquared() > 1e-8f) dir.Normalize();
        _setPos!(copy, pos);
        _setDir!(copy, dir);
        ProbeLight = pos;
        return copy;
    }

    // ---- Ragdolls ---------------------------------------------------------------------------------------------------

    sealed class RagdollSlots { public readonly Matrix[]?[] Pose = new Matrix[2][]; }
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, RagdollSlots> Ragdolls = new();
    static Func<object?, Matrix[]>? _ragdollSkin;

    static Matrix[] RagdollSkin(object ragdoll) =>
        (_ragdollSkin ??= EngineFields.Getter<Matrix[]>(ragdoll.GetType(), "RagdollSkinPose"))(ragdoll);

    /// <summary>Simulation thread, right after a zombie's or the bear's Ragdoll.Update() for queue slot
    /// <paramref name="slot"/>: keeps a copy of the pose for that slot. The ragdoll has one pose array that the
    /// simulation rewrites for the next tick while the frame is drawn; the draw reads the shown slot's copy, which
    /// the simulation doesn't touch until that slot is freed.</summary>
    public static void PublishRagdoll(object ragdoll, int slot)
    {
        if (ragdoll == null || slot is < 0 or > 1) return;
        var skin = RagdollSkin(ragdoll);
        if (skin == null) return;
        var slots = Ragdolls.GetOrCreateValue(ragdoll);
        var copy = slots.Pose[slot];
        if (copy == null || copy.Length != skin.Length) slots.Pose[slot] = copy = new Matrix[skin.Length];
        Array.Copy(skin, copy, skin.Length);
    }

    /// <summary>Ragdoll.RagdollSkinPose where DrawRagdoll reads it: the shown slot's copy, blended with the
    /// previous tick's. A ragdoll's first tick is shown as it is (it starts from the animated pose).</summary>
    public static Matrix[] RagdollPose(object ragdoll, int slot)
    {
        ReportRigid();
        var pose = Ragdolls.TryGetValue(ragdoll, out var slots) && slot is 0 or 1 && slots.Pose[slot] is { } copy ? copy : RagdollSkin(ragdoll);
        if (!Active || pose == null) return pose!;
        var r = BlendArray(Get(ragdoll, 6), pose, Identity, Identity, identity: true);
        if (r.Length > 0)
        {
            if (_probeRagdoll == null || FrameSync.FrameNumber - _probeRagdollSeen > 30) _probeRagdoll = ragdoll;
            if (ReferenceEquals(_probeRagdoll, ragdoll)) { _probeRagdollSeen = FrameSync.FrameNumber; ProbeRagdoll = r[0].Translation; ProbeRagdollFrame = FrameSync.FrameNumber; }
        }
        return r;
    }

    static object? _probeRagdoll;
    static long _probeRagdollSeen;
    internal static Vector3 ProbeRagdoll;
    internal static long ProbeRagdollFrame = -1;

    // ---- Particles ---------------------------------------------------------------------------------------------------

    /// <summary>Per queue slot: how far each particle quad in the slot's vertex buffer moved during that tick.</summary>
    sealed class ParticleSlot { public Vector3[] Delta = new Vector3[512]; public int Count; }
    static readonly ParticleSlot[] ParticleSlots = [new(), new()];
    static Func<object?, uint>? _pFlag;
    static Func<object?, Vector3>? _pVelocity;
    static Func<object?, float>? _pVelocityScale, _pSizeScale, _pGravity;

    /// <summary>Simulation thread, particles.UpdatePlayer: the slot's particle vertex buffer is being rebuilt.</summary>
    public static void ParticlesBegin(int slot) { if (slot is 0 or 1) ParticleSlots[slot].Count = 0; }

    /// <summary>Simulation thread, particles.UpdatePlayer, after each quad: records how far that particle moved in
    /// this tick's particles.Update (the same rules, read back from its state): its velocity step for ordinary
    /// particles, the fixed per-tick step for drifting ones, the fast step for tracers. The game copies particles
    /// around when one dies, so they can't be followed from tick to tick; their own motion can.</summary>
    public static void ParticleQuad(object particle, int slot)
    {
        if (slot is not (0 or 1) || particle == null) return;
        var s = ParticleSlots[slot];
        if (s.Count >= s.Delta.Length) Array.Resize(ref s.Delta, s.Delta.Length * 2);
        if (_pFlag == null)
        {
            var t = particle.GetType();
            _pFlag = EngineFields.Getter<uint>(t, "flag");
            _pVelocity = EngineFields.Getter<Vector3>(t, "velocity");
            _pVelocityScale = EngineFields.Getter<float>(t, "velocityScale");
            _pSizeScale = EngineFields.Getter<float>(t, "sizeScale");
            _pGravity = EngineFields.Getter<float>(t, "gravity");
        }
        uint flag = _pFlag(particle);
        float dt = FrameSync.TickSeconds;
        Vector3 delta;
        if ((flag & (0x80 | 0x100 | 0x800)) != 0)
            delta = (flag & (0x100 | 4)) != 0 ? _pVelocity!(particle) * (100f * dt * 80f) : Vector3.Zero;
        else if ((flag & (2 | 0x1000)) != 0)
            delta = new Vector3(_pSizeScale!(particle), _pGravity!(particle), _pVelocityScale!(particle));
        else
        {
            // velocity was scaled by velocityScale and pulled down by gravity after it moved the particle
            float vs = _pVelocityScale!(particle);
            var v = _pVelocity!(particle) + new Vector3(0, _pGravity!(particle) * dt, 0);
            delta = MathF.Abs(vs) > 1e-6f ? v / vs * (dt * 48f) : Vector3.Zero;
        }
        if (!float.IsFinite(delta.X + delta.Y + delta.Z) || delta.LengthSquared() > 1000f * 1000f) delta = Vector3.Zero;
        s.Delta[s.Count++] = delta;
    }

    static Action<Microsoft.Xna.Framework.Graphics.GraphicsDevice, Microsoft.Xna.Framework.Graphics.PrimitiveType, Array, int, int>? _drawUser;
    static Array? _particleScratch;
    static int _particleStride;

    /// <summary>particles.Draw, pass 1 (the world's particles), in place of GraphicsDevice.DrawUserPrimitives: each
    /// quad is drawn where its particle was this far into the tick (moved back along its last step by 1 - alpha).</summary>
    public static unsafe void DrawParticles(Microsoft.Xna.Framework.Graphics.GraphicsDevice device, Microsoft.Xna.Framework.Graphics.PrimitiveType type,
        Array vertices, int offset, int primitives, int slot)
    {
        var elementType = vertices.GetType().GetElementType()!;
        if (_drawUser == null)
        {
            var m = typeof(Microsoft.Xna.Framework.Graphics.GraphicsDevice).GetMethods()
                .Single(m => m.Name == "DrawUserPrimitives" && m.GetParameters().Length == 4).MakeGenericMethod(elementType);
            var d = Expression.Parameter(typeof(Microsoft.Xna.Framework.Graphics.GraphicsDevice)); var pt = Expression.Parameter(typeof(Microsoft.Xna.Framework.Graphics.PrimitiveType));
            var a = Expression.Parameter(typeof(Array)); var o = Expression.Parameter(typeof(int)); var c = Expression.Parameter(typeof(int));
            _drawUser = Expression.Lambda<Action<Microsoft.Xna.Framework.Graphics.GraphicsDevice, Microsoft.Xna.Framework.Graphics.PrimitiveType, Array, int, int>>(
                Expression.Call(d, m, pt, Expression.Convert(a, vertices.GetType()), o, c), d, pt, a, o, c).Compile();
            _particleStride = System.Runtime.InteropServices.Marshal.SizeOf(elementType);
        }
        int quads = primitives / 2, count = primitives * 3;
        var s = slot is 0 or 1 ? ParticleSlots[slot] : null;
        if (!Active || s == null || s.Count < quads || offset != 0 || count > vertices.Length || _particleStride < 12) { _drawUser(device, type, vertices, offset, primitives); return; }
        if (_particleScratch == null || _particleScratch.Length < count || _particleScratch.GetType() != vertices.GetType())
            _particleScratch = Array.CreateInstance(elementType, Math.Max(count, vertices.Length));
        Array.Copy(vertices, _particleScratch, count);
        float back = 1f - A;
        ref byte data = ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(_particleScratch);
        for (int q = 0; q < quads; q++)
        {
            var shift = -s.Delta[q] * back;
            if (shift == Vector3.Zero) continue;
            for (int v = 0; v < 6; v++)
                System.Runtime.CompilerServices.Unsafe.As<byte, Vector3>(ref System.Runtime.CompilerServices.Unsafe.Add(ref data, (q * 6 + v) * _particleStride)) += shift;
        }
        if (quads > 0) { ProbeParticle = System.Runtime.CompilerServices.Unsafe.As<byte, Vector3>(ref data); ProbeParticleFrame = FrameSync.FrameNumber; }
        _drawUser(device, type, _particleScratch, 0, primitives);
    }

    internal static Vector3 ProbeParticle;
    internal static long ProbeParticleFrame = -1;

    // ---- Housekeeping, measurements --------------------------------------------------------------------------------

    /// <summary>FrameSync, once a second: forget things not drawn for a while.</summary>
    internal static void Prune()
    {
        long frame = FrameSync.FrameNumber;
        foreach (var k in Tracks.Where(kv => frame - kv.Value.Seen > 600).Select(kv => kv.Key).ToList()) Tracks.Remove(k);
        foreach (var k in Keyed.Where(kv => frame - kv.Value.Seen > 600).Select(kv => kv.Key).ToList()) Keyed.Remove(k);
    }

    static void Probe(object key, Vector3 v)
    {
        if (_probe == null || FrameSync.FrameNumber - _probeSeen > 30) _probe = key;
        if (ReferenceEquals(_probe, key)) { _probeSeen = FrameSync.FrameNumber; ProbeZombie = v; }
    }

    static void ProbeFrame(object key, float v)
    {
        if (_probeFrame == null || FrameSync.FrameNumber - _probeFrameSeen > 30) _probeFrame = key;
        if (ReferenceEquals(_probeFrame, key)) { _probeFrameSeen = FrameSync.FrameNumber; ProbeZombieFrame = v; }
    }

    static object? _probeVehicle;
    static long _probeVehicleSeen;
    internal static Vector3 ProbeVehicle;
    internal static long ProbeVehicleFrame = -1;

    static void ProbeVehicleAt(object key, Vector3 v)
    {
        if (_probeVehicle == null || FrameSync.FrameNumber - _probeVehicleSeen > 30) _probeVehicle = key;
        if (ReferenceEquals(_probeVehicle, key)) { _probeVehicleSeen = FrameSync.FrameNumber; ProbeVehicle = v; ProbeVehicleFrame = FrameSync.FrameNumber; }
    }

    static object? _probe, _probeFrame;
    static long _probeSeen, _probeFrameSeen;
    internal static long ProbeArmFrame = -1, ProbeBodyFrame = -1;
    internal static Vector3 ProbeBody;
    /// <summary>For APOCZ_TRACE_FRAMES: one zombie's drawn position and frame, a first-person arm bone's position
    /// relative to the camera, the flashlight's position.</summary>
    internal static Vector3 ProbeZombie, ProbeArm, ProbeLight;
    internal static float ProbeZombieFrame;

    static T Method<T>(Type type, string name) where T : Delegate
    {
        var m = type.GetMethod(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, Type.EmptyTypes)!;
        var obj = Expression.Parameter(typeof(object));
        return Expression.Lambda<T>(Expression.Call(Expression.Convert(obj, type), m), obj).Compile();
    }
}
