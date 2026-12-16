using System.Globalization;
using DesktopNMS.Core.Configuration;
using DesktopNMS.Core.Localisation;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DesktopNMS.Core.Tests;

public sealed class InterfaceLanguagesTests
{
    [Fact]
    public void The_supported_languages_are_listed_by_their_own_names_with_English_first()
    {
        Assert.Equal(
            new[]
            {
                ("en-GB", "English"),
                ("de", "Deutsch"),
                ("fr", "Français"),
                ("es", "Español"),
                ("pt-BR", "Português (Brasil)"),
                ("pt-PT", "Português (Portugal)"),
            },
            InterfaceLanguages.Supported.Select(l => (l.Tag, l.NativeName)));
        Assert.Same(InterfaceLanguages.English, InterfaceLanguages.Supported[0]);
    }

    [Fact]
    public void Every_supported_language_has_a_culture()
    {
        foreach (var language in InterfaceLanguages.Supported)
        {
            Assert.Equal(language.Tag, language.Culture.Name, ignoreCase: true);
        }
    }

    [Theory]
    [InlineData("en-GB", "en-GB")]
    [InlineData("en-US", "en-GB")]
    [InlineData("en", "en-GB")]
    [InlineData("en-AU", "en-GB")]
    [InlineData("de", "de")]
    [InlineData("de-DE", "de")]
    [InlineData("de-AT", "de")]
    [InlineData("de-CH", "de")]
    [InlineData("fr-CA", "fr")]
    [InlineData("fr-FR", "fr")]
    [InlineData("es-MX", "es")]
    [InlineData("es-419", "es")]
    [InlineData("pt-BR", "pt-BR")]
    [InlineData("pt-PT", "pt-PT")]
    [InlineData("pt-AO", "pt-PT")]
    [InlineData("pt-MZ", "pt-PT")]
    [InlineData("pt", "pt-BR")]
    [InlineData("pt-CV", "pt-BR")]
    [InlineData("pt-Latn-AO", "pt-PT")]
    [InlineData("PT-pt", "pt-PT")]
    [InlineData("pt-x-PT", "pt-BR")]
    [InlineData("pt-PT-x-example", "pt-PT")]
    [InlineData("de-x-example", "de")]
    [InlineData("de-u-co-phonebk", "de")]
    [InlineData("de-x-u", "de")]
    [InlineData("de-u-co-phonebk-x-a-b", "de")]
    [InlineData("zh-Hans-CN", "en-GB")]
    [InlineData("it-IT", "en-GB")]
    public void One_preferred_language_resolves_like_Chrome(string preferred, string expected)
    {
        Assert.Equal(expected, InterfaceLanguages.ResolveSystem([preferred]).Tag);
    }

    [Theory]
    [InlineData("de_DE.UTF-8", "de")]
    [InlineData("pt_PT.UTF-8@euro", "pt-PT")]
    [InlineData("fr_CA", "fr")]
    [InlineData(" es-ES ", "es")]
    public void POSIX_locale_names_from_Linux_resolve_too(string preferred, string expected)
    {
        Assert.Equal(expected, InterfaceLanguages.ResolveSystem([preferred]).Tag);
    }

    [Fact]
    public void Each_entry_is_tried_in_full_before_the_next()
    {
        // Chrome picks French for [fr-CA, en-US]: the region fallback of the
        // first entry beats an exact match further down.
        Assert.Equal("fr", InterfaceLanguages.ResolveSystem(["fr-CA", "en-GB"]).Tag);
        Assert.Equal("de", InterfaceLanguages.ResolveSystem(["it-IT", "nl", "de-AT", "fr"]).Tag);
        Assert.Equal("pt-PT", InterfaceLanguages.ResolveSystem(["ja", "pt-AO", "pt-BR"]).Tag);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("C")]
    [InlineData("POSIX")]
    [InlineData("12-34")]
    [InlineData("de--DE")]
    [InlineData("de DE")]
    [InlineData("de-x")]
    [InlineData("de-x-")]
    [InlineData("de-u")]
    [InlineData("de-u-co-x")]
    [InlineData("de-u-co-a")]
    [InlineData("de-x-example-")]
    [InlineData("a-very-long-subtag-indeed")]
    [InlineData("english")]
    public void Entries_that_are_not_language_tags_are_skipped(string? junk)
    {
        Assert.Equal("es", InterfaceLanguages.ResolveSystem([junk, "es-AR"]).Tag);
        Assert.Same(InterfaceLanguages.English, InterfaceLanguages.ResolveSystem([junk]));
    }

    [Fact]
    public void No_preferred_languages_means_English()
    {
        Assert.Same(InterfaceLanguages.English, InterfaceLanguages.ResolveSystem(null));
        Assert.Same(InterfaceLanguages.English, InterfaceLanguages.ResolveSystem([]));
    }

    [Fact]
    public void An_explicit_setting_wins_over_the_system_list()
    {
        Assert.Equal("pt-PT", InterfaceLanguages.Resolve("pt-PT", ["de-DE", "pt-BR"]).Tag);
        Assert.Equal("en-GB", InterfaceLanguages.Resolve("en-GB", ["fr-FR"]).Tag);
        Assert.Equal("de", InterfaceLanguages.Resolve("DE", ["fr-FR"]).Tag);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("it")]
    [InlineData("pt")]
    [InlineData("de-AT")]
    [InlineData("not a tag")]
    public void A_setting_that_is_not_a_supported_tag_follows_the_system(string? setting)
    {
        Assert.Equal("fr", InterfaceLanguages.Resolve(setting, ["fr-BE"]).Tag);
    }

    [Fact]
    public void Language_is_kept_by_Clone_and_Normalise_even_when_unsupported()
    {
        var settings = new AppSettings { Language = "pt-PT" };
        Assert.Equal("pt-PT", settings.Clone().Language);

        var future = new AppSettings { Language = "nl-NL" };
        future.Normalise();
        Assert.Equal("nl-NL", future.Language);
        Assert.Equal("de", InterfaceLanguages.Resolve(future.Language, ["de"]).Tag);

        Assert.Null(new AppSettings().Language);
    }

    [Fact]
    public void Language_round_trips_through_the_settings_file()
    {
        var folder = Path.Combine(Path.GetTempPath(), "dashynms-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var file = Path.Combine(folder, "settings.json");
            var store = new SettingsStore(NullLogger<SettingsStore>.Instance, file);
            store.Current.Language = "pt-BR";
            store.Save();
            Assert.Equal("pt-BR", new SettingsStore(NullLogger<SettingsStore>.Instance, file).Current.Language);

            store.Current.Language = "xx-Unsupported";
            store.Save();
            Assert.Equal("xx-Unsupported", new SettingsStore(NullLogger<SettingsStore>.Instance, file).Current.Language);

            store.Current.Language = null;
            store.Save();
            Assert.Null(new SettingsStore(NullLogger<SettingsStore>.Instance, file).Current.Language);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}

/// <summary>
/// <see cref="InterfaceLanguages.Apply"/> changes the default culture for new
/// threads, so it runs alone and puts everything back.
/// </summary>
[Collection(nameof(ProcessCultureCollection))]
public sealed class InterfaceLanguageApplyTests
{
    [Fact]
    public void Apply_changes_the_interface_language_but_not_the_regional_format()
    {
        var culture = CultureInfo.CurrentCulture;
        var uiCulture = CultureInfo.CurrentUICulture;
        var defaultCulture = CultureInfo.DefaultThreadCurrentCulture;
        var defaultUiCulture = CultureInfo.DefaultThreadCurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-GB");

            InterfaceLanguages.Apply(InterfaceLanguages.Resolve("pt-PT", null));

            Assert.Equal("pt-PT", CultureInfo.CurrentUICulture.Name);
            Assert.Equal("pt-PT", CultureInfo.DefaultThreadCurrentUICulture?.Name);
            Assert.Equal("en-GB", CultureInfo.CurrentCulture.Name);
            Assert.Equal(defaultCulture, CultureInfo.DefaultThreadCurrentCulture);
        }
        finally
        {
            CultureInfo.DefaultThreadCurrentCulture = defaultCulture;
            CultureInfo.DefaultThreadCurrentUICulture = defaultUiCulture;
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = uiCulture;
        }
    }
}

[CollectionDefinition(nameof(ProcessCultureCollection), DisableParallelization = true)]
public sealed class ProcessCultureCollection;
