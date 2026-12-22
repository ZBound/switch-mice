using System.Windows;
using System.Windows.Media;

namespace MouseLens.App.Infrastructure;

/// <summary>
/// Picks the family for semibold text at startup. MiSans is often installed with only its
/// Regular face; WPF then fakes Semibold by smearing the outline, which is exactly the blurry,
/// tiring CJK text we are trying to remove. In that case semibold text uses families that ship
/// real heavier faces (Segoe UI Variable Text Semibold, Microsoft YaHei UI Bold).
/// </summary>
internal static class FontSetup
{
    private const string Preferred = "MiSans, Segoe UI Variable Text, Microsoft YaHei UI";
    private const string RealSemibold = "Segoe UI Variable Text, Microsoft YaHei UI";

    public static void Apply(ResourceDictionary resources)
    {
        resources["UiFontStrong"] = new FontFamily(HasRealSemibold("MiSans") ? Preferred : RealSemibold);
    }

    /// <summary>False when the family is missing or would only render semibold as a simulation.</summary>
    public static bool HasRealSemibold(string family)
    {
        var typeface = new Typeface(new FontFamily(family), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        return typeface.TryGetGlyphTypeface(out var glyphs)
               && !typeface.IsBoldSimulated
               && glyphs.Win32FamilyNames.Values.Any(n => n.StartsWith(family, StringComparison.OrdinalIgnoreCase));
    }
}
