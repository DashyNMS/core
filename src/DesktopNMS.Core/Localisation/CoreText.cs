using System.Globalization;

namespace DesktopNMS.Core.Localisation;

/// <summary>
/// Formats Core's own <see cref="Strings"/>: text in the interface language
/// (<see cref="CultureInfo.CurrentUICulture"/>), numbers in the regional
/// format (<see cref="CultureInfo.CurrentCulture"/>).
/// </summary>
internal static class CoreText
{
    public static string Format(string template, params object?[] args)
        => string.Format(CultureInfo.CurrentCulture, template, args);

    /// <summary>The <paramref name="stem"/>'s form for <paramref name="count"/>, with the count as {0} and <paramref name="args"/> from {1}.</summary>
    public static string Plural(string stem, long count, params object?[] args)
        => Plurals.Format(Strings.ResourceManager, stem, count, args);
}
