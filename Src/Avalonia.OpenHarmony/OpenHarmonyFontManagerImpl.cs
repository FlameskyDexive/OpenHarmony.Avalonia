using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

using Avalonia.Media;
using Avalonia.Media.Fonts;
using Avalonia.Platform;

using SkiaSharp;

namespace Avalonia.OpenHarmony;

public class TestE : EmbeddedFontCollection
{
    public TestE(Uri key, Uri source) : base(key, source)
    {
    }

    public override bool TryGetGlyphTypeface(string familyName, FontStyle style, FontWeight weight, FontStretch stretch,
        [NotNullWhen(true)] out GlyphTypeface? glyphTypeface)
    {
        if (familyName == "$Default")
            familyName = "HarmonyOS Sans SC";
        return base.TryGetGlyphTypeface(familyName, style, weight, stretch, out glyphTypeface);
    }
}

/// <summary>
/// The system's fonts (<c>/system/fonts</c>) for Avalonia: every face is read once at start-up and kept under its
/// family name. A lookup by family, or by character for a family that lacks it, gives the face of that family
/// nearest to the style, weight and stretch asked for.
/// </summary>
internal class OpenHarmonyFontManagerImpl : IFontManagerImpl
{
    private const string SystemFontsDirectory = "/system/fonts";

    /// <summary>The system's UI font for Chinese, which <see cref="FontManagerOptions.DefaultFamilyName"/> names.</summary>
    private const string DefaultFamilyName = "HarmonyOS Sans SC";

    /// <summary>A file can hold several faces (a .ttc): the first index that comes back empty ends it.</summary>
    private const int MaxFacesPerFile = 32;

    private readonly TestE _testE = new(
        new Uri("fonts:AvaloniaFonts", UriKind.Absolute),
        new Uri("resm:Avalonia.OpenHarmony.Assets?assembly=Avalonia.OpenHarmony"));

    /// <summary>
    ///     familyName -> the faces of that family, in the order they were read.
    ///     Avalonia 12 的 FontCollectionBase 公开了 TryAddGlyphTypeface(Stream)，
    ///     其内部回调本实现的 TryCreateGlyphTypeface(Stream)，在该处顺带登记缓存（应用的字体由此进来）。
    /// </summary>
    private readonly Dictionary<string, List<Face>> _facesByFamily = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// One face of a font file, and its character map: read the first time a lookup asks whether the face has a
    /// character (the CJK fonts have tens of thousands of entries).
    /// </summary>
    private sealed class Face(IPlatformTypeface platform)
    {
        public IPlatformTypeface Platform { get; } = platform;

        private GlyphTypeface? _glyphs;

        public bool Has(int codepoint)
        {
            _glyphs ??= new GlyphTypeface(Platform);
            return _glyphs.CharacterToGlyphMap.TryGetGlyph(codepoint, out var glyph) && glyph != 0;
        }
    }

    public OpenHarmonyFontManagerImpl()
    {
        FontManager.Current.AddFontCollection(_testE);
        LoadSystemFonts();
    }

    /// <summary>
    /// Skia reads the files itself: it maps them and reads glyph outlines from them as needed. Not
    /// <see cref="SKTypeface.FromStream(Stream, int)"/> over a <c>FileStream</c>, which answered null for every one
    /// of these files, while the app's own fonts, which arrive as resource streams, load that way.
    /// </summary>
    private void LoadSystemFonts()
    {
        int files = 0, faces = 0;
        foreach (var fontAsset in Directory.GetFiles(SystemFontsDirectory))
        {
            files++;
            // A file the sandbox keeps from the app (Roboto-Regular.ttf here) simply yields nothing.
            for (var index = 0; index < MaxFacesPerFile; index++)
            {
                SKTypeface? skTypeface;
                try
                {
                    skTypeface = SKTypeface.FromFile(fontAsset, index);
                }
                catch (Exception e)
                {
                    OHDebugHelper.Error($"加载字体失败。{fontAsset}", e);
                    break;
                }
                if (skTypeface is null)
                    break;
                faces++;
                Remember(skTypeface);
            }
        }

        OHDebugHelper.Debug($"system fonts: {faces} face(s) of {files} file(s), {_facesByFamily.Count} families"
                            + (_facesByFamily.ContainsKey(DefaultFamilyName) ? "" : $"; no \"{DefaultFamilyName}\" among them"));
    }

    private void Remember(SKTypeface skTypeface)
    {
        var familyName = skTypeface.FamilyName;
        if (string.IsNullOrEmpty(familyName))
            return;
        var typeface = Create(skTypeface, FontSimulations.None);
        if (!_facesByFamily.TryGetValue(familyName, out var list))
            _facesByFamily[familyName] = list = [];
        list.Add(new Face(typeface));
    }

    public string GetDefaultFontFamilyName()
    {
        // Whatever the system has, if not the expected one: an empty answer is refused by the font manager.
        return _facesByFamily.ContainsKey(DefaultFamilyName)
            ? DefaultFamilyName
            : _facesByFamily.Keys.FirstOrDefault() ?? DefaultFamilyName;
    }

    public string[] GetInstalledFontFamilyNames(bool checkForUpdates = false)
    {
        return _facesByFamily.Keys.ToArray();
    }

    /// <summary>
    /// Where a character is looked for when no family was asked for: the system's own UI fonts first (the fonts the
    /// other platforms fall back to), then every family in the order it was read.
    /// </summary>
    private static readonly string[] PreferredFallbackFamilies =
    [
        "HarmonyOS Sans SC", "HarmonyOS Sans TC", "HarmonyOS Sans", "Noto Sans CJK SC", "Noto Sans SC", "Noto Serif"
    ];

    public bool TryMatchCharacter(int codepoint, FontStyle fontStyle,
        FontWeight fontWeight, FontStretch fontStretch, string? familyName, CultureInfo? culture,
        [NotNullWhen(true)] out IPlatformTypeface? platformTypeface)
    {
        platformTypeface = null;

        // Asked about one family: only that family's faces are looked at, as on the other platforms.
        if (familyName is not null)
            return _facesByFamily.TryGetValue(familyName, out var named)
                   && TryFind(named, codepoint, fontStyle, fontWeight, fontStretch, out platformTypeface);

        foreach (var family in PreferredFallbackFamilies)
        {
            if (_facesByFamily.TryGetValue(family, out var preferred)
                && TryFind(preferred, codepoint, fontStyle, fontWeight, fontStretch, out platformTypeface))
                return true;
        }

        foreach (var candidates in _facesByFamily.Values)
        {
            if (TryFind(candidates, codepoint, fontStyle, fontWeight, fontStretch, out platformTypeface))
                return true;
        }

        return false;
    }

    public bool TryCreateGlyphTypeface(string familyName, FontStyle style, FontWeight weight,
        FontStretch stretch, [NotNullWhen(true)] out IPlatformTypeface? platformTypeface)
    {
        platformTypeface = null;

        // A family that isn't there answers with nothing, so the font manager goes on to the next one asked for.
        return _facesByFamily.TryGetValue(familyName, out var candidates)
               && TryFind(candidates, codepoint: null, style, weight, stretch, out platformTypeface);
    }

    public bool TryCreateGlyphTypeface(Stream stream, FontSimulations fontSimulations,
        [NotNullWhen(true)] out IPlatformTypeface? platformTypeface)
    {
        var skTypeface = SKTypeface.FromStream(stream);

        if (skTypeface != null)
        {
            platformTypeface = Create(skTypeface, fontSimulations);

            if (!string.IsNullOrEmpty(skTypeface.FamilyName))
            {
                if (!_facesByFamily.TryGetValue(skTypeface.FamilyName, out var list))
                {
                    list = [];
                    _facesByFamily[skTypeface.FamilyName] = list;
                }

                list.Add(new Face(platformTypeface));
            }

            return true;
        }

        platformTypeface = null;

        return false;
    }

    /// <summary>
    /// Among <paramref name="candidates"/>, the faces that have <paramref name="codepoint"/> (every face when it is
    /// null), and among those the one nearest to the style, weight and stretch asked for. A style that isn't there
    /// counts for more than any difference in weight, as it does on the other platforms.
    /// </summary>
    private static bool TryFind(List<Face> candidates, int? codepoint, FontStyle style, FontWeight weight,
        FontStretch stretch, [NotNullWhen(true)] out IPlatformTypeface? platformTypeface)
    {
        platformTypeface = null;
        var best = int.MaxValue;
        foreach (var candidate in candidates)
        {
            if (codepoint is { } c && !candidate.Has(c))
                continue;
            var face = candidate.Platform;
            var distance = Math.Abs((int)face.Weight - (int)weight) * 2
                           + Math.Abs((int)face.Stretch - (int)stretch)
                           + (face.Style == style ? 0 : 1000);
            if (distance < best)
            {
                best = distance;
                platformTypeface = face;
            }
        }

        return platformTypeface is not null;
    }

    private IPlatformTypeface Create(object? skTypeface, object? fontSimulations)
    {
        // Avalonia 12: GlyphTypefaceImpl 已被 internal SkiaTypeface 取代（ctor 不变：SKTypeface + FontSimulations）
        Type? type = null;
        foreach (var alc in AssemblyLoadContext.All)
        {
            foreach (var assembly in alc.Assemblies)
            {
                type = assembly.GetType("Avalonia.Skia.SkiaTypeface");
                if (type != null)
                    break;
            }

            if (type != null)
                break;
        }

        if (type is null)
            throw new InvalidOperationException("Avalonia.Skia.SkiaTypeface was not found in any loaded assembly.");

        var ctor = type.GetConstructor([typeof(SKTypeface), typeof(FontSimulations)]);
        var obj = RuntimeHelpers.GetUninitializedObject(type);
        ctor.Invoke(obj, [skTypeface, fontSimulations]);
        return (IPlatformTypeface)obj;
    }

    public bool TryGetFamilyTypefaces(string familyName,
        [NotNullWhen(true)] out IReadOnlyList<Typeface>? familyTypefaces)
    {
        return _testE.TryGetFamilyTypefaces(familyName, out familyTypefaces);
    }
}

