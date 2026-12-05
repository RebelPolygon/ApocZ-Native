using System.Diagnostics;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;

namespace ApocZ.Compat;

/// <summary>
/// All of the game's GamePad.GetState calls are routed here by the relinker. Keyboard and mouse are merged
/// in (PcInput), then scripted presses for automated testing.
///
/// APOCZ_INPUT="4:Start,8:DPadDown,9:A,20-60:LSUp,20-60:RSRight=0.3" presses each button on player
/// one for 0.25 s at the given number of seconds after the first input poll, or holds it from start to
/// end. Stick directions (LSUp/LSDown/LSLeft/LSRight, RS...) take an optional =amount (default 1).
/// </summary>
public static class InputHooks
{
    sealed record Press(double At, double Until, Buttons Button, string? Stick, float Amount);

    static readonly List<Press>? Script = Parse(Environment.GetEnvironmentVariable("APOCZ_INPUT"));
    static readonly Stopwatch Clock = new();
    const double HoldSeconds = 0.25;

    public static GamePadState GetState(PlayerIndex player) =>
        player == PlayerIndex.One && PcInput.BlocksGameInput ? Neutral : Apply(player, PcInput.Merge(player, Focused(GamePad.GetState(player))));
    public static GamePadState GetState(PlayerIndex player, GamePadDeadZone deadZone) =>
        player == PlayerIndex.One && PcInput.BlocksGameInput ? Neutral : Apply(player, PcInput.Merge(player, Focused(GamePad.GetState(player, deadZone))));

    /// <summary>A connected controller with nothing pressed (while the name editor has the input).</summary>
    static readonly GamePadState Neutral = new(new GamePadThumbSticks(), new GamePadTriggers(), new GamePadButtons(0), new GamePadDPad());

    static Game? _game;
    internal static void Attach(Game game) => _game = game;

    /// <summary>XNA (and FNA, to match it) reads controllers even while the window isn't focused, so a
    /// controller used in another game would play this one too. Unless the player opts in
    /// (Controls.ControllerInBackground), a connected controller reads as idle while the window is unfocused.</summary>
    static GamePadState Focused(GamePadState real) =>
        real.IsConnected && _game is { IsActive: false } && !PortSettings.Current.Controls.ControllerInBackground ? Neutral : real;

    static GamePadState Apply(PlayerIndex player, GamePadState real)
    {
        Buttons auto = player == PlayerIndex.One ? NetAuto.Held() : 0;
        var (autoLeft, autoRight) = player == PlayerIndex.One ? NetAuto.Sticks() : default;
        float autoTrigger = player == PlayerIndex.One ? NetAuto.RightTrigger() : 0;
        if ((Script == null && auto == 0 && autoLeft == Vector2.Zero && autoRight == Vector2.Zero && autoTrigger == 0) || player != PlayerIndex.One) return real;
        if (!Clock.IsRunning) Clock.Start();
        double t = Clock.Elapsed.TotalSeconds;
        Buttons pressed = auto;
        Vector2 left = autoLeft, right = autoRight;
        foreach (var p in Script ?? [])
        {
            if (t < p.At || t >= p.Until) continue;
            pressed |= p.Button;
            if (p.Stick == null) continue;
            var dir = p.Stick[2..] switch { "Up" => new Vector2(0, 1), "Down" => new Vector2(0, -1), "Left" => new Vector2(-1, 0), _ => new Vector2(1, 0) };
            if (p.Stick.StartsWith("LS")) left += dir * p.Amount; else right += dir * p.Amount;
        }
        var dpad = new GamePadDPad(
            (pressed & Buttons.DPadUp) != 0 ? ButtonState.Pressed : ButtonState.Released,
            (pressed & Buttons.DPadDown) != 0 ? ButtonState.Pressed : ButtonState.Released,
            (pressed & Buttons.DPadLeft) != 0 ? ButtonState.Pressed : ButtonState.Released,
            (pressed & Buttons.DPadRight) != 0 ? ButtonState.Pressed : ButtonState.Released);
        var sticks = left == Vector2.Zero && right == Vector2.Zero ? real.ThumbSticks : new GamePadThumbSticks(left, right);
        var triggers = autoTrigger > 0 ? new GamePadTriggers(real.Triggers.Left, autoTrigger) : real.Triggers;
        return new GamePadState(sticks, triggers, new GamePadButtons(pressed), dpad);
    }

    static List<Press>? Parse(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec)) return null;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var list = new List<Press>();
        foreach (var entry in spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var (when, what) = (entry[..entry.IndexOf(':')], entry[(entry.IndexOf(':') + 1)..]);
            var times = when.Split('-');
            double at = double.Parse(times[0], inv), until = times.Length > 1 ? double.Parse(times[1], inv) : at + HoldSeconds;
            var parts = what.Split('=');
            float amount = parts.Length > 1 ? float.Parse(parts[1], inv) : 1f;
            if (parts[0].StartsWith("LS") || parts[0].StartsWith("RS")) list.Add(new Press(at, until, 0, parts[0], amount));
            else list.Add(new Press(at, until, Enum.Parse<Buttons>(parts[0], ignoreCase: true), null, 0));
        }
        return list;
    }
}
