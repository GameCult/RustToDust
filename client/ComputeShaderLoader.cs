using System;
using System.IO;
using System.Reflection;

namespace RustToDust.Client;

/// <summary>
/// Loads raw GLSL compute shader sources reliably in both Godot editor runs (<c>res://</c> on disk)
/// and exported Release builds (where Godot's <c>*.glsl</c> importer strips raw source text from <c>.pck</c>,
/// so <c>RustToDust.Client.csproj</c> embeds every <c>.glsl</c> file as a managed assembly resource).
/// </summary>
public static class ComputeShaderLoader
{
    public static string LoadGlslSource(string resPath)
    {
        if (Godot.FileAccess.FileExists(resPath))
        {
            string diskSource = Godot.FileAccess.GetFileAsString(resPath);
            if (!string.IsNullOrWhiteSpace(diskSource))
            {
                return diskSource;
            }
        }

        string rel = resPath.StartsWith("res://", StringComparison.OrdinalIgnoreCase)
            ? resPath["res://".Length..]
            : resPath;
        string normalizedRel = rel.Replace('\\', '/').TrimStart('/');

        Assembly asm = typeof(ComputeShaderLoader).Assembly;
        string[] names = asm.GetManifestResourceNames();
        for (int i = 0; i < names.Length; i++)
        {
            string normName = names[i].Replace('\\', '/').TrimStart('/');
            if (string.Equals(normName, normalizedRel, StringComparison.OrdinalIgnoreCase))
            {
                using Stream? stream = asm.GetManifestResourceStream(names[i]);
                if (stream is null)
                {
                    break;
                }
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd();
            }
        }

        return string.Empty;
    }
}
