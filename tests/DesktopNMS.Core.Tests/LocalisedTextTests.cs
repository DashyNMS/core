using System.Globalization;
using System.Resources;
using DesktopNMS.Core.Alerting;
using DesktopNMS.Core.Graphs;
using DesktopNMS.Core.Localisation;
using DesktopNMS.Core.Models;
using Xunit;

namespace DesktopNMS.Core.Tests;

/// <summary>Plural rules for each shipped language, and Core's text in the chosen language (#169).</summary>
public sealed class LocalisedTextTests
{
    public static TheoryData<string> Languages => new(InterfaceLanguages.Supported.Select(l => l.Tag));

    [Theory]
    [InlineData("en-GB", 0, PluralCategory.Other)]
    [InlineData("en-GB", 1, PluralCategory.One)]
    [InlineData("en-GB", 2, PluralCategory.Other)]
    [InlineData("en-GB", 1_000_000, PluralCategory.Other)]
    [InlineData("de", 0, PluralCategory.Other)]
    [InlineData("de", 1, PluralCategory.One)]
    [InlineData("de", 5, PluralCategory.Other)]
    [InlineData("fr", 0, PluralCategory.One)]
    [InlineData("fr", 1, PluralCategory.One)]
    [InlineData("fr", 2, PluralCategory.Other)]
    [InlineData("fr", 1_000_000, PluralCategory.Many)]
    [InlineData("fr", 2_000_000, PluralCategory.Many)]
    [InlineData("fr", 1_000_001, PluralCategory.Other)]
    [InlineData("es", 0, PluralCategory.Other)]
    [InlineData("es", 1, PluralCategory.One)]
    [InlineData("es", 2, PluralCategory.Other)]
    [InlineData("es", 1_000_000, PluralCategory.Many)]
    [InlineData("pt-BR", 0, PluralCategory.One)]
    [InlineData("pt-BR", 1, PluralCategory.One)]
    [InlineData("pt-BR", 2, PluralCategory.Other)]
    [InlineData("pt-BR", 3_000_000, PluralCategory.Many)]
    [InlineData("pt-PT", 0, PluralCategory.Other)]
    [InlineData("pt-PT", 1, PluralCategory.One)]
    [InlineData("pt-PT", 2, PluralCategory.Other)]
    [InlineData("pt-PT", 1_000_000, PluralCategory.Many)]
    [InlineData("fr-CA", 0, PluralCategory.One)]
    [InlineData("de-AT", 0, PluralCategory.Other)]
    [InlineData("it-IT", 0, PluralCategory.Other)]
    public void Each_language_uses_its_CLDR_rule(string culture, long count, PluralCategory expected)
    {
        Assert.Equal(expected, Plurals.Category(count, CultureInfo.GetCultureInfo(culture)));
    }

    [Fact]
    public void A_culture_without_translations_follows_English_rules_as_its_text_does()
    {
        // pt-AO has no resources of its own and no "pt" parent to fall to, so
        // its text is English and so is its plural rule.
        Assert.Equal(PluralCategory.Other, Plurals.Category(0, CultureInfo.GetCultureInfo("pt-AO")));
        Assert.Equal(PluralCategory.Other, Plurals.Category(0, CultureInfo.InvariantCulture));
    }

    [Fact]
    public void A_missing_many_form_falls_back_to_other()
    {
        using var _ = new UICulture("fr");
        Assert.Equal("1000000 nouvelles alertes", Plurals.Format(Strings.ResourceManager, "NewAlerts", 1_000_000));
        Assert.Equal("0 nouvelle alerte", Plurals.Format(Strings.ResourceManager, "NewAlerts", 0));
    }

    [Fact]
    public void A_stem_with_no_forms_is_an_error_rather_than_a_raw_key()
    {
        Assert.Throws<MissingManifestResourceException>(() => Plurals.Format(Strings.ResourceManager, "NoSuchMessage", 2));
    }

    [Fact]
    public void The_alert_summary_follows_the_interface_language()
    {
        AlertSummaryItem[] problems =
        [
            new(AlertSeverity.Critical, "core-sw-02", "High temperature", "Rack 3"),
            new(AlertSeverity.Critical, "core-sw-03", "High temperature", "Rack 3"),
        ];

        using (new UICulture("de"))
        {
            Assert.Equal(("2 neue kritische Alarme", "core-sw-02 — High temperature", "+1 weiterer in Rack 3"), AlertSummaryText.Build(problems));
        }

        using (new UICulture("fr-FR"))
        {
            Assert.Equal(("2 nouvelles alertes critiques", "core-sw-02 — High temperature", "+1 autre à Rack 3"), AlertSummaryText.Build(problems));
        }

        using (new UICulture("en-US"))
        {
            Assert.Equal(("2 new critical alerts", "core-sw-02 — High temperature", "+1 more in Rack 3"), AlertSummaryText.Build(problems));
        }
    }

    [Fact]
    public void Notification_titles_are_whole_phrases_in_the_interface_language()
    {
        var alert = new Alert { SeverityText = "warning" };

        using (new UICulture("de"))
        {
            Assert.Equal("Erneut Warnung: ap-1", AlertNotificationPlanner.BuildTitle(new AlertChange(alert, AlertChangeKind.Reopened, AlertState.Recovered), "ap-1"));
            Assert.Equal("Warnung: ap-1", AlertNotificationPlanner.BuildTitle(new AlertChange(alert, AlertChangeKind.New, null), "ap-1"));
        }

        using (new UICulture("pt-PT"))
        {
            Assert.Equal("Confirmado: ap-1", AlertNotificationPlanner.BuildTitle(new AlertChange(alert, AlertChangeKind.Acknowledged, AlertState.Active), "ap-1"));
        }
    }

    [Fact]
    public void Suppression_reasons_are_for_logs_and_stay_English()
    {
        var settings = new Configuration.NotificationSettings();
        settings.Critical.Enabled = false;
        var change = new AlertChange(new Alert { SeverityText = "critical" }, AlertChangeKind.New, null);

        using var _ = new UICulture("de");
        Assert.Contains("1 critical, which is switched off", AlertNotificationPlanner.DescribeSuppression([change], settings, new DateTime(2026, 12, 16, 12, 0, 0)));
    }

    [Theory]
    [MemberData(nameof(Languages))]
    public void Graph_series_keep_their_English_identity_under_every_language(string tag)
    {
        var port = new Port { IfInOctetsRate = 1000, IfOutOctetsRate = 2000, IfInErrorsRate = 3, IfOutErrorsRate = 0 };
        using var _ = new UICulture(tag);

        var errors = GraphLegend.ForPort("port_errors", ["Errors in", "Errors out", "Discards in", "Discards out"], port);
        Assert.Equal(["Errors in", "Errors out", "Discards in", "Discards out"], errors.Select(e => e.Name));
        Assert.Equal(["3/s", "0/s", null, null], errors.Select(e => e.Value));

        var bits = GraphLegend.ForPort("port_bits", ["In", "Out"], port);
        Assert.Equal(["8 kb/s", "16 kb/s"], bits.Select(e => e.Value));
        Assert.Equal([GraphSeriesNames.Label("In"), GraphSeriesNames.Label("Out")], bits.Select(e => e.Label));

        Assert.Equal(["In", "Out"], GraphLegend.ForTraffic([port]).Select(e => e.Name));

        var names = GraphSeriesNames.Resolve("port_nupkts", ["#085F63", "#49BEB7", "#FACF5A", "#FF5959"]);
        Assert.Equal(["Broadcast in", "Broadcast out", "Multicast in", "Multicast out"], names);
    }

    [Fact]
    public void Graph_labels_are_translated_and_names_Core_does_not_translate_pass_through()
    {
        using var _ = new UICulture("de");

        Assert.Equal("Eingang", GraphSeriesNames.Label("In"));
        Assert.Equal("Verbrauch", GraphSeriesNames.Label("Consumption"));
        Assert.Equal("Receive Data Rate", GraphSeriesNames.Label("Receive Data Rate"));

        var unnamed = GraphLegend.ForSensors([new Sensor { SensorId = 7, SensorClass = "temperature", Current = 40 }], "temperature").Single();
        Assert.Equal("Sensor 7", unnamed.Name);
        Assert.Equal("Sensor 7", unnamed.Label);

        var named = GraphLegend.ForSensors([new Sensor { SensorId = 8, SensorClass = "temperature", Description = "PSU 1", Current = 40 }], "temperature").Single();
        Assert.Equal("PSU 1", named.Label);

        var processor = GraphLegend.ForProcessors([new ProcessorSensor { ProcessorId = 2, UsagePercent = 5 }]).Single();
        Assert.Equal(("Processor 2", "Prozessor 2"), (processor.Name, processor.Label));
    }

    [Fact]
    public void An_incomplete_traffic_total_says_so_in_the_interface_language()
    {
        using var _ = new UICulture("es");
        var entries = GraphLegend.ForTraffic([new Port { IfInOctetsRate = 125, IfOutOctetsRate = 125 }, new Port()]);
        Assert.Equal("1 kb/s (incompleto)", entries[0].Value);
    }

    [Theory]
    [MemberData(nameof(Languages))]
    public void Severity_and_state_words_come_from_each_language(string tag)
    {
        using var _ = new UICulture(tag);
        Assert.False(string.IsNullOrWhiteSpace(AlertSeverity.Critical.ToDisplayString()));
        Assert.False(string.IsNullOrWhiteSpace(AlertState.Worse.ToDisplayString()));
        Assert.False(string.IsNullOrWhiteSpace(DeviceState.Maintenance.ToDisplayString()));
        Assert.Equal("critical", AlertSeverity.Critical.ToApiValue());
    }
}
