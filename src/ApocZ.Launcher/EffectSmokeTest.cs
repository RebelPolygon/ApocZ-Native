using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace ApocZ.Launcher;

/// <summary>
/// Developer aid: loads installed effects through FNA's content pipeline, clones each one (as model
/// loading does) and applies every pass, reporting failures. Run: ApocZ-Native dev-fx-test
/// </summary>
sealed class EffectSmokeTest : Game
{
    readonly List<string> _assets;
    public int Failures { get; private set; }

    public EffectSmokeTest(string baseDir)
    {
        new GraphicsDeviceManager(this);
        _assets = Directory.EnumerateFiles(baseDir, "*.xnb", SearchOption.AllDirectories)
            .Where(f => IsEffect(f))
            .Select(f => Path.ChangeExtension(Path.GetRelativePath(baseDir, f), null))
            .ToList();
        Content.RootDirectory = "";
    }

    static bool IsEffect(string path)
    {
        try { return ApocZ.Installer.Effects.EffectXnb.IsEffect(ApocZ.Installer.XnbFile.Read(path)); }
        catch { return false; }
    }

    protected override void LoadContent()
    {
        foreach (var asset in _assets)
        {
            try
            {
                var fx = Content.Load<Effect>(asset);
                var clone = fx.Clone();
                int passes = 0;
                foreach (var t in clone.Techniques)
                {
                    clone.CurrentTechnique = t;
                    foreach (var p in t.Passes) { p.Apply(); passes++; }
                }
                Console.WriteLine($"ok    {asset}: {fx.Parameters.Count} parameters, {fx.Techniques.Count} techniques, {passes} passes");
            }
            catch (Exception e)
            {
                Failures++;
                Console.WriteLine($"FAIL  {asset}: {e.GetType().Name}: {e.Message}");
            }
        }
        Exit();
    }
}
