namespace ApocZ.Compat;

/// <summary>
/// The HUD toggle (settings.json "Graphics": { "ShowHud": true }; F1 while playing). The relinker routes each of the
/// HUD's drawing calls through a wrapper that asks here first (Relinker.Hud.cs); the game's HUD logic keeps running.
/// Hidden: stats, prompts, crosshair, compass, ammo, hit indicators, messages, the vehicle HUD and floating text.
/// Still shown: the inventory, the death screen, scopes, fades, menus, chat and the vehicle's own menu.
/// </summary>
public static class Hud
{
    static Func<object?, bool>? _vehicleMenuOpen;

    public static bool Shown() => PortSettings.Current.Graphics.ShowHud;

    /// <summary>The vehicle HUD, which also draws the vehicle's menu: shown with the HUD, or while that menu is open.</summary>
    public static bool VehicleHudShown()
    {
        if (Shown()) return true;
        try
        {
            if (_vehicleMenuOpen == null && EngineFields.Type("EGEngine.VehicleCls") is { } t) _vehicleMenuOpen = EngineFields.Getter<bool>(t, "VehicleMenuOpen");
            return _vehicleMenuOpen?.Invoke(null) ?? true;
        }
        catch (Exception) { return true; }
    }

    public static void Toggle()
    {
        var g = PortSettings.Current.Graphics;
        g.ShowHud = !g.ShowHud;
        PortSettings.Current.Save();
        Console.Error.WriteLine($"[apocz] HUD {(g.ShowHud ? "shown" : "hidden")}");
    }
}
