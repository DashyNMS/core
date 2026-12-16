using System.Globalization;
using System.Resources;

namespace DesktopNMS.Core.Localisation;

/// <summary>The CLDR plural categories the shipped languages use for whole numbers.</summary>
public enum PluralCategory
{
    One,
    Many,
    Other,
}

/// <summary>
/// Chooses between a resource's plural forms (#169). A counted message is a
/// set of keys with the same stem: <c>NewAlerts_one</c>, <c>NewAlerts_other</c>
/// and, where a language's CLDR rules need it, <c>NewAlerts_many</c>. English
/// has only the first two; a missing <c>_many</c> falls back to
/// <c>_other</c>. Desktop and Mobile use the same convention with their own
/// <see cref="ResourceManager"/>.
/// </summary>
public static class Plurals
{
    /// <summary>
    /// The key suffix for each category: "_one", "_many" or "_other". A
    /// resource test can use these to find every counted message.
    /// </summary>
    public static string Suffix(PluralCategory category) => category switch
    {
        PluralCategory.One => "_one",
        PluralCategory.Many => "_many",
        _ => "_other",
    };

    /// <summary>
    /// The CLDR category of a whole <paramref name="count"/> in the language
    /// <paramref name="culture"/>'s text will actually be in: French and
    /// Brazilian Portuguese treat 0 as singular, and English, German, Spanish
    /// and European Portuguese don't. French, Spanish and both Portuguese
    /// variants use "many" for exact millions ("1 000 000 d'alertes"). A
    /// culture without a translation follows English, as its text does.
    /// </summary>
    public static PluralCategory Category(long count, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(culture);

        var magnitude = count == long.MinValue ? long.MaxValue : Math.Abs(count);
        var exactMillions = magnitude != 0 && magnitude % 1_000_000 == 0;
        return LanguageOf(culture).Tag switch
        {
            "fr" or "pt-BR" => magnitude <= 1 ? PluralCategory.One : exactMillions ? PluralCategory.Many : PluralCategory.Other,
            "es" or "pt-PT" => magnitude == 1 ? PluralCategory.One : exactMillions ? PluralCategory.Many : PluralCategory.Other,
            _ => magnitude == 1 ? PluralCategory.One : PluralCategory.Other,
        };
    }

    /// <summary>
    /// The form of <paramref name="stem"/> for <paramref name="count"/> in the
    /// current interface language, formatted with the count as <c>{0}</c> and
    /// <paramref name="args"/> as <c>{1}</c> onwards. Numbers are formatted in
    /// the regional format (<see cref="CultureInfo.CurrentCulture"/>). A form
    /// missing from a translation comes from English, as any other key does.
    /// </summary>
    public static string Format(ResourceManager resources, string stem, long count, params object?[] args)
    {
        ArgumentNullException.ThrowIfNull(resources);
        ArgumentException.ThrowIfNullOrEmpty(stem);

        var culture = CultureInfo.CurrentUICulture;
        var category = Category(count, culture);
        var text = resources.GetString(stem + Suffix(category), culture);
        if (text is null && category == PluralCategory.Many)
        {
            text = resources.GetString(stem + Suffix(PluralCategory.Other), culture);
        }

        if (text is null)
        {
            throw new MissingManifestResourceException($"No plural form of '{stem}' for {category}.");
        }

        return string.Format(CultureInfo.CurrentCulture, text, [count, .. args]);
    }

    // The language whose resources ResourceManager would use for this culture:
    // itself or its nearest parent with a translation, as "de-AT" uses "de"
    // and "pt-AO" (no "pt" resources) falls to English.
    private static InterfaceLanguage LanguageOf(CultureInfo culture)
    {
        for (var c = culture; !string.IsNullOrEmpty(c.Name); c = c.Parent)
        {
            if (InterfaceLanguages.Find(c.Name) is { } language)
            {
                return language;
            }
        }

        return InterfaceLanguages.English;
    }
}
