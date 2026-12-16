using System.Globalization;
using System.Resources;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using DesktopNMS.Core.Localisation;
using DesktopNMS.Core.Models;
using Xunit;

namespace DesktopNMS.Core.Tests;

/// <summary>
/// Checks every translation of Core's Strings.resx against the English (#169),
/// so a drafted or hand-edited translation can't ship a missing key, a
/// changed placeholder, a missing plural form or an empty value. The .resx
/// files are copied next to the tests.
/// </summary>
public sealed partial class StringsResourceTests
{
    private static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "Localisation");

    private static readonly string[] PluralSuffixes = ["_one", "_many", "_other"];

    public static TheoryData<string> Translations => new(InterfaceLanguages.Supported.Skip(1).Select(l => l.Tag));

    private static Dictionary<string, (string Value, string? Comment)> Read(string file)
        => XDocument.Load(Path.Combine(Folder, file)).Root!.Elements("data")
            .ToDictionary(
                d => (string)d.Attribute("name")!,
                d => ((string?)d.Element("value") ?? string.Empty, (string?)d.Element("comment")));

    private static Dictionary<string, (string Value, string? Comment)> English => Read("Strings.resx");

    private static string? StemOf(string key)
        => PluralSuffixes.FirstOrDefault(key.EndsWith) is { } suffix ? key[..^suffix.Length] : null;

    [GeneratedRegex(@"(?<!\{)\{(\d+)(?:[,:][^}]*)?\}")]
    private static partial Regex Placeholder();

    private static string[] PlaceholdersOf(string value)
        => Placeholder().Matches(value).Select(m => m.Groups[1].Value).Distinct().Order(StringComparer.Ordinal).ToArray();

    [Fact]
    public void Every_English_entry_has_a_value_and_a_comment_for_translators()
    {
        foreach (var (key, (value, comment)) in English)
        {
            Assert.False(string.IsNullOrWhiteSpace(value), $"{key} is empty");
            Assert.False(string.IsNullOrWhiteSpace(comment), $"{key} has no <comment> giving its context");
        }
    }

    [Fact]
    public void Every_English_plural_has_one_and_other_forms()
    {
        var keys = English.Keys.ToHashSet();
        foreach (var stem in keys.Select(StemOf).OfType<string>().Distinct())
        {
            Assert.Contains(stem + "_one", keys);
            Assert.Contains(stem + "_other", keys);
        }
    }

    [Fact]
    public void Every_supported_language_has_a_translation_file()
    {
        foreach (var language in InterfaceLanguages.Supported.Skip(1))
        {
            Assert.True(File.Exists(Path.Combine(Folder, $"Strings.{language.Tag}.resx")), language.Tag);
        }

        Assert.False(File.Exists(Path.Combine(Folder, "Strings.pt.resx")), "neither Portuguese variant goes in the neutral pt slot");
    }

    [Theory]
    [MemberData(nameof(Translations))]
    public void A_translation_has_every_English_key_and_no_others(string tag)
    {
        var english = English;
        var translated = Read($"Strings.{tag}.resx");

        var missing = english.Keys.Except(translated.Keys).ToList();
        Assert.True(missing.Count == 0, $"{tag} is missing {string.Join(", ", missing)}");

        // A _many form is the one key a translation may add, for its own plural rules.
        var extra = translated.Keys.Except(english.Keys).Where(k => !(k.EndsWith("_many", StringComparison.Ordinal) && english.ContainsKey(k[..^"_many".Length] + "_other"))).ToList();
        Assert.True(extra.Count == 0, $"{tag} has keys English doesn't: {string.Join(", ", extra)}");
    }

    [Theory]
    [MemberData(nameof(Translations))]
    public void A_translation_keeps_every_placeholder_and_has_no_empty_values(string tag)
    {
        var english = English;
        foreach (var (key, (value, _)) in Read($"Strings.{tag}.resx"))
        {
            Assert.False(string.IsNullOrWhiteSpace(value), $"{tag} {key} is empty");

            var source = english.TryGetValue(key, out var entry) ? entry.Value : english[StemOf(key) + "_other"].Value;
            Assert.True(
                PlaceholdersOf(source).SequenceEqual(PlaceholdersOf(value)),
                $"{tag} {key} has placeholders {{{string.Join("}, {", PlaceholdersOf(value))}}} but English has {{{string.Join("}, {", PlaceholdersOf(source))}}}");
            _ = string.Format(CultureInfo.InvariantCulture, value, "a", "b", "c");
        }
    }

    [Fact]
    public void The_placeholder_check_catches_a_changed_or_missing_placeholder()
    {
        Assert.Equal(["0", "1"], PlaceholdersOf("+{0} more in {1}"));
        Assert.Equal(["0"], PlaceholdersOf("{0:N0} and {{literal}}"));
        Assert.NotEqual(PlaceholdersOf("+{0} more in {1}"), PlaceholdersOf("+{0} more"));
    }

    [Theory]
    [MemberData(nameof(Translations))]
    public void A_translation_keeps_the_glossary_terms_that_stay_English(string tag)
    {
        // A glossary row that reads the same in every language is a name or
        // abbreviation that is never translated (#170).
        string[][] rows = File.ReadAllLines(Path.Combine(Folder, "glossary.csv")).Select(line => line.Split(',')).ToArray();
        var languages = rows[0].Skip(1).Take(InterfaceLanguages.Supported.Count - 1).ToArray();
        Assert.Contains(tag, languages);
        var kept = rows.Skip(1)
            .Where(row => row.Skip(1).Take(languages.Length).All(translation => translation == row[0]))
            .Select(row => row[0])
            .ToList();
        Assert.Contains("LibreNMS", kept);

        var english = English;
        foreach (var (key, (value, _)) in Read($"Strings.{tag}.resx"))
        {
            var source = english.TryGetValue(key, out var entry) ? entry.Value : english[StemOf(key) + "_other"].Value;
            foreach (var term in kept.Where(t => Regex.IsMatch(source, $@"\b{Regex.Escape(t)}\b")))
            {
                Assert.True(value.Contains(term, StringComparison.Ordinal), $"{tag} {key} should keep '{term}' in English: {value}");
            }
        }
    }

    [Theory]
    [MemberData(nameof(Translations))]
    public void The_satellite_assembly_is_built_and_found(string tag)
    {
        var resources = new ResourceManager("DesktopNMS.Core.Localisation.Strings", typeof(InterfaceLanguages).Assembly);
        var set = resources.GetResourceSet(CultureInfo.GetCultureInfo(tag), createIfNotExists: true, tryParents: false);

        Assert.NotNull(set);
        Assert.Equal(Read($"Strings.{tag}.resx")["NewAlerts_other"].Value, set.GetString("NewAlerts_other"));
    }

    [Fact]
    public void A_language_without_a_translation_falls_back_to_English()
    {
        using var _ = new UICulture("it-IT");
        Assert.Equal("Critical", AlertSeverity.Critical.ToDisplayString());

        using var __ = new UICulture("pt");
        Assert.Equal("Critical", AlertSeverity.Critical.ToDisplayString());
    }
}
