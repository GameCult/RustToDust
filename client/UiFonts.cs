using Godot;

namespace RustToDust.Client;

/// <summary>
/// Central font accessor for custom <c>Control._Draw()</c> canvas calls.
/// Standard controls inherit <c>gui/theme/custom_font</c> from <c>project.godot</c>.
/// </summary>
internal static class UiFonts
{
    private const string RegularPath = "res://fonts/MonaspaceKrypton-Regular.otf";
    private const string SemiBoldPath = "res://fonts/MonaspaceKrypton-SemiBold.otf";
    private const string BoldPath = "res://fonts/MonaspaceKrypton-Bold.otf";

    private static Font? _regular;
    private static Font? _semiBold;
    private static Font? _bold;

    public static Font Regular => _regular ??= LoadOrFallback(RegularPath, ThemeDB.FallbackFont);
    public static Font SemiBold => _semiBold ??= LoadOrFallback(SemiBoldPath, Regular);
    public static Font Bold => _bold ??= LoadOrFallback(BoldPath, SemiBold);

    private static Font LoadOrFallback(string path, Font fallback)
    {
        if (ResourceLoader.Exists(path))
        {
            var loaded = GD.Load<Font>(path);
            if (loaded is not null)
            {
                return loaded;
            }
        }
        return fallback;
    }
}
