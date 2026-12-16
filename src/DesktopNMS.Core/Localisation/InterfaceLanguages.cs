using System.Globalization;
using System.Text.RegularExpressions;

namespace DesktopNMS.Core.Localisation;

/// <summary>A language the interface can be shown in: its BCP 47 tag, and its name in itself for the picker.</summary>
/// <param name="Tag">The tag saved in <see cref="Configuration.AppSettings.Language"/> and used to find resources, such as "pt-BR".</param>
/// <param name="NativeName">The language's own name for itself, such as "Português (Brasil)", so someone who can't read the current language can still find theirs.</param>
public sealed record InterfaceLanguage(string Tag, string NativeName)
{
    /// <summary>
    /// The culture to set as <see cref="CultureInfo.CurrentUICulture"/>. Never
    /// set it as <see cref="CultureInfo.CurrentCulture"/>: that formats
    /// numbers, dates and times, which stay on the OS regional format.
    /// </summary>
    public CultureInfo Culture => CultureInfo.GetCultureInfo(Tag);
}

/// <summary>
/// The languages the interface is translated into, and which one to show
/// (#168, decisions in #132). Desktop and Mobile resolve the same way, so the
/// same system list picks the same language in both.
/// <para>
/// Only the interface language changes: <see cref="Apply"/> sets
/// <see cref="CultureInfo.CurrentUICulture"/> and leaves
/// <see cref="CultureInfo.CurrentCulture"/> on the OS regional format, so a
/// German interface on an English system still writes dates the English way,
/// and API requests, saved identifiers and graph matching can't change with
/// the language.
/// </para>
/// <para>
/// Nothing here reads the platform. Each app passes the user's preferred
/// languages, most preferred first: <c>GetUserPreferredUILanguages</c> on
/// Windows, <c>NSLocale.preferredLanguages</c> on macOS and iOS,
/// <c>LANGUAGE</c> (colon-separated), then <c>LC_ALL</c>, <c>LC_MESSAGES</c>
/// and <c>LANG</c> on Linux, and the per-app locale on Android. POSIX forms
/// such as "de_DE.UTF-8" are accepted as they are.
/// </para>
/// </summary>
public static class InterfaceLanguages
{
    /// <summary>British English: the source text, and the language used when nothing else matches.</summary>
    public static InterfaceLanguage English { get; } = new("en-GB", "English");

    /// <summary>
    /// Every language the interface is translated into, English first, in the
    /// order a picker lists them. Portuguese has two full translations, and
    /// neither is the neutral "pt", so one variant's wording never fills the
    /// other's gaps.
    /// </summary>
    public static IReadOnlyList<InterfaceLanguage> Supported { get; } =
    [
        English,
        new("de", "Deutsch"),
        new("fr", "Français"),
        new("es", "Español"),
        new("pt-BR", "Português (Brasil)"),
        new("pt-PT", "Português (Portugal)"),
    ];

    // Portuguese regions that write European Portuguese; anywhere else, and
    // "pt" on its own, gets Brazilian Portuguese, which has the most speakers.
    private static readonly HashSet<string> EuropeanPortugueseRegions = new(StringComparer.OrdinalIgnoreCase) { "PT", "AO", "MZ" };

    // A language subtag, then subtags of two to eight letters or digits, where
    // an extension's singleton ("u", say) needs subtags of two to eight after
    // it, and private use ("x") ends the tag with subtags of one to eight:
    // enough to reject a damaged value such as "de-x" or "de-u-co-x" without
    // judging every registered subtag.
    private static readonly Regex WellFormed = new("^[a-z]{2,3}(-[a-z0-9]{2,8}|-[a-wyz0-9](-[a-z0-9]{2,8})+)*(-x(-[a-z0-9]{1,8})+)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The supported language with exactly this tag, ignoring case; null for anything else.</summary>
    public static InterfaceLanguage? Find(string? tag)
        => tag is null ? null : Supported.FirstOrDefault(l => string.Equals(l.Tag, tag.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The language to show: the <paramref name="setting"/> when it names a
    /// supported language, otherwise the first match in
    /// <paramref name="systemPreferred"/> (see <see cref="ResolveSystem"/>). A
    /// setting this version doesn't support, or a damaged one, counts as
    /// System default.
    /// </summary>
    /// <param name="setting"><see cref="Configuration.AppSettings.Language"/>: null for System default.</param>
    /// <param name="systemPreferred">The OS's preferred languages, most preferred first.</param>
    public static InterfaceLanguage Resolve(string? setting, IEnumerable<string?>? systemPreferred)
        => Find(setting) ?? ResolveSystem(systemPreferred);

    /// <summary>
    /// The first of the preferred languages that the interface is translated
    /// into, the way Chrome picks: for each entry in turn, an exact match, then
    /// the same language in another region, then its parent language. So
    /// [fr-CA, en-US] picks French, any "en-*" English, "pt-PT", "pt-AO" and
    /// "pt-MZ" European Portuguese, and "pt" or any other Portuguese region
    /// Brazilian Portuguese. Entries that aren't language tags are skipped, and
    /// when nothing matches it's <see cref="English"/>.
    /// </summary>
    public static InterfaceLanguage ResolveSystem(IEnumerable<string?>? preferred)
    {
        foreach (var entry in preferred ?? [])
        {
            if (Match(entry) is { } language)
            {
                return language;
            }
        }

        return English;
    }

    /// <summary>
    /// Shows the interface in <paramref name="language"/> from now on: sets
    /// <see cref="CultureInfo.CurrentUICulture"/> on this thread and the
    /// default for new ones. Call it before the first window, notification or
    /// widget is built. <see cref="CultureInfo.CurrentCulture"/> is left alone.
    /// </summary>
    public static void Apply(InterfaceLanguage language)
    {
        ArgumentNullException.ThrowIfNull(language);

        var culture = language.Culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        CultureInfo.CurrentUICulture = culture;
    }

    private static InterfaceLanguage? Match(string? entry)
    {
        if (Normalise(entry) is not { } tag)
        {
            return null;
        }

        if (Find(tag) is { } exact)
        {
            return exact;
        }

        // Not an exact match, so a region or script of a supported language,
        // or a parent language: both come down to the language subtag.
        var subtags = tag.Split('-');
        return subtags[0].ToLowerInvariant() switch
        {
            "en" => English,
            "pt" => Find(RegionOf(subtags) is { } region && EuropeanPortugueseRegions.Contains(region) ? "pt-PT" : "pt-BR"),
            var language => Find(language),
        };
    }

    // "de_DE.UTF-8@euro" → "de-DE"; null for "C", "POSIX", blanks and anything else that isn't a tag.
    private static string? Normalise(string? entry)
    {
        var tag = entry?.Trim();
        if (string.IsNullOrEmpty(tag))
        {
            return null;
        }

        var end = tag.IndexOfAny(['.', '@']);
        if (end >= 0)
        {
            tag = tag[..end];
        }

        tag = tag.Replace('_', '-');
        return WellFormed.IsMatch(tag) ? tag : null;
    }

    // The region straight after the language and an optional script: "pt-Latn-AO" → "AO",
    // "es-419" → "419". Anything later, such as private use in "pt-x-PT", is no region.
    private static string? RegionOf(string[] subtags)
    {
        var index = subtags.Length > 1 && subtags[1].Length == 4 && subtags[1].All(char.IsAsciiLetter) ? 2 : 1;
        var candidate = index < subtags.Length ? subtags[index] : null;
        return candidate is not null && (candidate.Length == 2 && candidate.All(char.IsAsciiLetter) || candidate.Length == 3 && candidate.All(char.IsAsciiDigit))
            ? candidate
            : null;
    }
}
