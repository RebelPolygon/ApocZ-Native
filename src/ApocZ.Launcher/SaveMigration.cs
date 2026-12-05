namespace ApocZ.Launcher;

/// <summary>Saves are named after the gamertag. Early builds of this port used the Xbox Live stub's
/// "Stub Gamer"; copy those saves to the player's name the first time (originals are left in place).</summary>
static class SaveMigration
{
    public static void CopyStubGamerSaves(string playerName)
    {
        string folder = ApocZ.Compat.PortPaths.GameSaves;
        if (!Directory.Exists(folder) || playerName == "Stub Gamer") return;
        foreach (var old in Directory.EnumerateFiles(folder, "Stub Gamer*"))
        {
            string name = Path.GetFileName(old);
            if (name.StartsWith("Stub Gamer (")) continue;                   // extra local profiles
            string target = Path.Combine(folder, playerName + name["Stub Gamer".Length..]);
            if (File.Exists(target)) continue;
            File.Copy(old, target);
            Console.Error.WriteLine($"[apocz] copied save {name} -> {Path.GetFileName(target)}");
        }
    }
}
