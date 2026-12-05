using System.Reflection;

namespace ApocZ.Compat;

/// <summary>ApocZ Native's release version, as set in Directory.Build.props.</summary>
public static class Release
{
    /// <summary>For example "1.3 community release".</summary>
    public static string Version { get; } =
        typeof(Release).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";

    /// <summary>For example "ApocZ Native v1.3 community release".</summary>
    public static string Name => "ApocZ Native v" + Version;
}
