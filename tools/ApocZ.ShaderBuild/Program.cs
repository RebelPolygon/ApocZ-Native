using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

// Usage: ApocZ.ShaderBuild <shaders dir> <output dir>
//
// For each shaders/<Effect>.json manifest:
//   { "source": "<Effect>.hlsl", "passes": { "<Technique>/<Pass>": { "vs": "VSEntry", "ps": "PSEntry" } } }
// compiles every referenced entry point to <output>/<Effect>/<Entry>.vs|.ps and copies the manifest.
// Passes not listed in a manifest get the placeholder shaders (shaders/_placeholder.hlsl).

string src = Path.GetFullPath(args[0]), outDir = Path.GetFullPath(args[1]);
Directory.CreateDirectory(outDir);
string compiler = Environment.GetEnvironmentVariable("VKD3D_COMPILER") ?? "vkd3d-compiler";
int failures = 0;

void Compile(string hlsl, string entry, string stage, string output)
{
    string profile = stage == "vs" ? "vs_3_0" : "ps_3_0";
    var psi = new ProcessStartInfo(compiler)
    {
        ArgumentList = { "-x", "hlsl", "-b", "d3dbc", "-p", profile, "-e", entry, "-o", output, hlsl },
        RedirectStandardError = true, WorkingDirectory = src,
    };
    using var p = Process.Start(psi)!;
    string err = p.StandardError.ReadToEnd();
    p.WaitForExit();
    if (p.ExitCode != 0) { failures++; Console.Error.WriteLine($"FAILED {Path.GetFileName(hlsl)} {entry} ({profile}):\n{err}"); }
}

Directory.CreateDirectory(Path.Combine(outDir, "_placeholder"));
Compile(Path.Combine(src, "_placeholder.hlsl"), "VSMain", "vs", Path.Combine(outDir, "_placeholder", "main.vs"));
Compile(Path.Combine(src, "_placeholder.hlsl"), "PSMain", "ps", Path.Combine(outDir, "_placeholder", "main.ps"));

foreach (var manifestPath in Directory.EnumerateFiles(src, "*.json"))
{
    string effect = Path.GetFileNameWithoutExtension(manifestPath);
    var manifest = JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
    string hlsl = Path.Combine(src, (string)manifest["source"]!);
    string effectOut = Path.Combine(outDir, effect);
    Directory.CreateDirectory(effectOut);
    var entries = new HashSet<(string, string)>();
    foreach (var (_, pass) in manifest["passes"]!.AsObject())
    {
        entries.Add(((string)pass!["vs"]!, "vs"));
        entries.Add(((string)pass!["ps"]!, "ps"));
    }
    foreach (var (entry, stage) in entries)
        Compile(hlsl, entry, stage, Path.Combine(effectOut, $"{entry}.{stage}"));
    File.WriteAllText(Path.Combine(outDir, effect + ".json"),
        new JsonObject { ["passes"] = manifest["passes"]!.DeepClone() }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine($"{effect}: {manifest["passes"]!.AsObject().Count} passes, {entries.Count} shaders");
}
return failures == 0 ? 0 : 1;
