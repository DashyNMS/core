using DesktopNMS.Core.Graphs;
using Xunit;

namespace DesktopNMS.Core.Tests;

/// <summary>
/// Against SVG shaped exactly as rrdtool 1.11 writes it for LibreNMS's graphs
/// (attribute colours as rgb percentages, text as glyph groups) - cut down
/// from renders of LibreNMS's own ping and port traffic definitions.
/// </summary>
public class GraphSvgStyleTests
{
    private static readonly GraphPalette Palette = GraphPalette.Dark;

    private const string Header = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"1137\" height=\"433\" viewBox=\"0 0 1137 433\">\n";

    private const string MinorGrid = "<path fill=\"none\" stroke-width=\"0.4\" stroke-linecap=\"butt\" stroke-linejoin=\"miter\" stroke=\"rgb(64.705882%, 64.705882%, 64.705882%)\" stroke-opacity=\"1\" stroke-dasharray=\"1 1\" stroke-miterlimit=\"10\" d=\"M 74 366 L 74 14 \"/>";
    private const string MajorGridHorizontal = "<path fill=\"none\" stroke-width=\"0.6\" stroke-linecap=\"butt\" stroke-linejoin=\"miter\" stroke=\"rgb(100%, 60%, 60%)\" stroke-opacity=\"1\" stroke-dasharray=\"1 1\" stroke-miterlimit=\"10\" d=\"M 61 300 L 1065 300 \"/>";
    private const string MajorGridVertical = "<path fill=\"none\" stroke-width=\"0.6\" stroke-linecap=\"butt\" stroke-linejoin=\"miter\" stroke=\"rgb(100%, 60%, 60%)\" stroke-opacity=\"1\" stroke-dasharray=\"1 1\" stroke-miterlimit=\"10\" d=\"M 200 366 L 200 14 \"/>";
    private const string Tick = "<path fill=\"none\" stroke-width=\"0.6\" stroke-linecap=\"butt\" stroke-linejoin=\"miter\" stroke=\"rgb(100%, 60%, 60%)\" stroke-opacity=\"1\" stroke-miterlimit=\"10\" d=\"M 95 13 L 95 15 \"/>";
    private const string AxisLine = "<path fill=\"none\" stroke-width=\"0.6\" stroke-linecap=\"butt\" stroke-linejoin=\"miter\" stroke=\"rgb(12%, 12%, 12%)\" stroke-opacity=\"1\" stroke-miterlimit=\"10\" d=\"M 57 365 L 1065 365 \"/>";
    private const string Text = "<g fill=\"rgb(0%, 0%, 0%)\" fill-opacity=\"1\">\n<use xlink:href=\"#glyph-0-0\" x=\"115\" y=\"378\"/>\n</g>";

    // Ping: jitter band (#ccd2de at 0.8), the RTT line (#36393d), a loss bar (#d42e08) and the RTT legend swatch.
    private const string JitterBand = "<path fill-rule=\"nonzero\" fill=\"rgb(80%, 82.352941%, 87.058824%)\" fill-opacity=\"0.8\" d=\"M 61 325 L 61 349 L 64 349 L 64 330 Z M 61 325 \"/>";
    private const string RttLine = "<path fill=\"none\" stroke-width=\"2\" stroke-linecap=\"round\" stroke-linejoin=\"round\" stroke=\"rgb(21.176471%, 22.352941%, 23.921569%)\" stroke-opacity=\"1\" stroke-miterlimit=\"10\" d=\"M 61 339 L 64 339 L 64 338 L 67 338 \"/>";
    private const string LossBar = "<path fill-rule=\"nonzero\" fill=\"rgb(83.137255%, 18.039216%, 3.137255%)\" fill-opacity=\"1\" d=\"M 140 56 L 140 365 L 147 365 L 147 358 L 143 358 L 143 56 Z M 140 56 \"/>";
    private const string RttSwatch = "<path fill-rule=\"nonzero\" fill=\"rgb(21.176471%, 22.352941%, 23.921569%)\" fill-opacity=\"1\" d=\"M 16 401.921875 L 16 409.121094 L 23.199219 409.121094 L 23.199219 401.921875 Z M 16 401.921875 \"/>";
    private const string LossSwatch = "<path fill-rule=\"nonzero\" fill=\"rgb(83.137255%, 18.039216%, 3.137255%)\" fill-opacity=\"1\" d=\"M 16 415.921875 L 16 423.121094 L 23.199219 423.121094 L 23.199219 415.921875 Z M 16 415.921875 \"/>";

    // Port traffic: In area #91B13C and line #006600, Out area #8080BD and line #000099.
    private const string InArea = "<path fill-rule=\"nonzero\" fill=\"rgb(56.862745%, 69.411765%, 23.529412%)\" fill-opacity=\"1\" d=\"M 61 200 L 61 274 L 70 274 L 70 190 Z M 61 200 \"/>";
    private const string InLine = "<path fill=\"none\" stroke-width=\"1.25\" stroke-linecap=\"round\" stroke-linejoin=\"round\" stroke=\"rgb(0%, 40%, 0%)\" stroke-opacity=\"1\" stroke-miterlimit=\"10\" d=\"M 61 200 L 70 190 \"/>";
    private const string OutArea = "<path fill-rule=\"nonzero\" fill=\"rgb(50.196078%, 50.196078%, 74.117647%)\" fill-opacity=\"1\" d=\"M 61 274 L 61 320 L 70 320 L 70 274 Z M 61 274 \"/>";
    private const string OutLine = "<path fill=\"none\" stroke-width=\"1.25\" stroke-linecap=\"round\" stroke-linejoin=\"round\" stroke=\"rgb(0%, 0%, 60%)\" stroke-opacity=\"1\" stroke-miterlimit=\"10\" d=\"M 61 320 L 70 318 \"/>";

    private static string Svg(params string[] parts) => Header + string.Join("\n", parts) + "\n</svg>\n";

    [Fact]
    public void Minor_and_vertical_grid_and_ticks_go_and_horizontal_major_grid_is_dashed_in_the_grid_colour()
    {
        var styled = GraphSvgStyle.Apply(Svg(MinorGrid, MajorGridHorizontal, MajorGridVertical, Tick), Palette);

        Assert.DoesNotContain("64.705882%", styled);
        Assert.DoesNotContain("M 200 366", styled);
        Assert.DoesNotContain("M 95 13", styled);
        Assert.Contains($"stroke=\"{Palette.Grid}\"", styled);
        Assert.Contains("stroke-dasharray=\"3 5\"", styled);
        Assert.Contains("M 61 300 L 1065 300", styled);
    }

    [Fact]
    public void Text_and_axis_take_the_muted_text_and_grid_colours()
    {
        var styled = GraphSvgStyle.Apply(Svg(AxisLine, Text), Palette);

        Assert.Contains($"<g fill=\"{Palette.Text}\"", styled);
        Assert.Contains($"stroke=\"{Palette.Grid}\"", styled);
        Assert.DoesNotContain("rgb(0%, 0%, 0%)", styled);
        Assert.DoesNotContain("rgb(12%, 12%, 12%)", styled);
    }

    [Fact]
    public void Ping_is_the_accent_with_a_see_through_band_and_loss_stays_red()
    {
        var styled = GraphSvgStyle.Apply(Svg(JitterBand, RttLine, LossBar, RttSwatch, LossSwatch), Palette);
        var lines = styled.Split('\n');

        var band = lines.Single(l => l.Contains("M 61 325"));
        Assert.Contains($"fill=\"{Palette.Accent}\"", band);
        Assert.Contains("fill-opacity=\"0.22\"", band);

        Assert.Contains($"stroke=\"{Palette.Accent}\"", lines.Single(l => l.Contains("M 61 339")));
        Assert.Contains($"fill=\"{Palette.Critical}\"", lines.Single(l => l.Contains("M 140 56")));

        // The legend's colour square stays solid.
        var swatch = lines.Single(l => l.Contains("M 16 401.921875"));
        Assert.Contains($"fill=\"{Palette.Accent}\"", swatch);
        Assert.Contains("fill-opacity=\"1\"", swatch);
    }

    [Fact]
    public void Traffic_is_in_blue_and_out_green_as_in_the_mockups_with_lines_thickened()
    {
        var styled = GraphSvgStyle.Apply(Svg(InArea, InLine, OutArea, OutLine), Palette);
        var lines = styled.Split('\n');

        Assert.Contains($"fill=\"{Palette.Accent}\"", lines.Single(l => l.Contains("M 61 200 L 61 274")));
        var inLine = lines.Single(l => l.Contains("M 61 200 L 70 190"));
        Assert.Contains($"stroke=\"{Palette.Accent}\"", inLine);
        Assert.Contains("stroke-width=\"1.6\"", inLine);

        Assert.Contains($"fill=\"{Palette.Ok}\"", lines.Single(l => l.Contains("M 61 274 L 61 320")));
        Assert.Contains($"stroke=\"{Palette.Ok}\"", lines.Single(l => l.Contains("M 61 320 L 70 318")));
    }

    [Fact]
    public void The_first_series_takes_the_accent_even_when_red()
    {
        // LibreNMS's CPU graphs start with #CC0000 - not an alarm.
        const string cpu = "<path fill=\"none\" stroke-width=\"1.25\" stroke=\"rgb(80%, 0%, 0%)\" stroke-opacity=\"1\" d=\"M 61 300 L 70 290 \"/>";

        Assert.Contains($"stroke=\"{Palette.Accent}\"", GraphSvgStyle.Apply(Svg(cpu), Palette));
    }

    [Fact]
    public void A_blue_series_after_a_red_first_one_is_not_red()
    {
        // A multi-line graph as a real server sent it: #CC0000, then #4096EE, then #008C00.
        const string red = "<path fill=\"none\" stroke-width=\"1.25\" stroke=\"rgb(80%, 0%, 0%)\" stroke-opacity=\"1\" d=\"M 61 300 L 70 290 \"/>";
        const string blue = "<path fill=\"none\" stroke-width=\"1.25\" stroke=\"rgb(25.098039%, 58.823529%, 93.333333%)\" stroke-opacity=\"1\" d=\"M 61 310 L 70 280 \"/>";
        const string green = "<path fill=\"none\" stroke-width=\"1.25\" stroke=\"rgb(0%, 54.901961%, 0%)\" stroke-opacity=\"1\" d=\"M 61 320 L 70 270 \"/>";

        var lines = GraphSvgStyle.Apply(Svg(red, blue, green), Palette).Split('\n');

        Assert.Contains($"stroke=\"{Palette.Accent}\"", lines.Single(l => l.Contains("M 61 300")));
        Assert.Contains($"stroke=\"{Palette.Teal}\"", lines.Single(l => l.Contains("M 61 310")));
        Assert.Contains($"stroke=\"{Palette.Ok}\"", lines.Single(l => l.Contains("M 61 320")));
    }

    private static string Line(string rgb, string d) => $"<path fill=\"none\" stroke-width=\"1\" stroke=\"rgb({rgb})\" stroke-opacity=\"1\" d=\"{d}\"/>";

    private static string Area(string rgb, string d, string opacity = "1") => $"<path fill-rule=\"nonzero\" fill=\"rgb({rgb})\" fill-opacity=\"{opacity}\" d=\"{d}\"/>";

    // LibreNMS's sensor colours, in sensor.inc.php's order.
    private static readonly string[] SensorColours =
    [
        "80%, 0%, 0%", "0%, 54.901961%, 0%", "25.098039%, 58.823529%, 93.333333%", "45.098039%, 53.333333%, 3.921569%",
        "81.568627%, 12.156863%, 23.529412%", "21.176471%, 22.352941%, 23.921569%", "100%, 0%, 51.764706%",
    ];

    [Fact]
    public void A_sensor_graph_is_a_series_per_line_each_in_its_own_colour()
    {
        // Eight sensors: LibreNMS's seven colours, then the first again.
        var lines = Enumerable.Range(0, 8).Select(i => Line(SensorColours[i % 7], $"M 61 {300 + i} L 70 {290 + i} ")).ToArray();

        var styled = GraphSvgStyle.Restyle(Svg(lines), Palette);

        Assert.Equal(8, styled.SeriesColours.Count);
        Assert.Equal(Palette.Accent, styled.SeriesColours[0]);
        Assert.Equal(7, styled.SeriesColours.Take(7).Distinct().Count());
    }

    [Fact]
    public void A_processor_graph_is_a_line_and_its_faint_area_per_core()
    {
        // generic_multi_line: LINE1.25 then AREA in the same colour at 0x20 alpha, per core.
        var cores = Enumerable.Range(0, 3).SelectMany(i => new[]
        {
            Line(SensorColours[i], $"M 61 {300 + i} L 70 {290 + i} "),
            Area(SensorColours[i], $"M 61 {320 + i} L 61 360 L 70 360 L 70 {310 + i} Z", "0.12549"),
        }).ToArray();

        Assert.Equal(3, GraphSvgStyle.Restyle(Svg(cores), Palette).SeriesColours.Count);
    }

    [Fact]
    public void Traffic_is_two_series_and_an_area_split_by_gaps_is_still_one()
    {
        // The In area comes in two pieces either side of a gap in the data.
        var styled = GraphSvgStyle.Restyle(Svg(InArea, InArea.Replace("M 61 200", "M 80 200"), InLine, OutArea, OutLine), Palette);

        Assert.Equal(2, styled.SeriesColours.Count);
    }

    [Fact]
    public void Hidden_series_are_left_out_and_the_rest_keep_their_colours()
    {
        var lines = Enumerable.Range(0, 3).Select(i => Line(SensorColours[i], $"M 61 {300 + i} L 70 {290 + i} ")).ToArray();
        var all = GraphSvgStyle.Restyle(Svg(lines), Palette);

        var styled = GraphSvgStyle.Restyle(Svg(lines), Palette, new HashSet<int> { 1 });

        Assert.Contains("M 61 300", styled.Svg);
        Assert.DoesNotContain("M 61 301", styled.Svg);
        Assert.Contains("M 61 302", styled.Svg);
        Assert.Equal(all.SeriesColours, styled.SeriesColours);
        Assert.Contains($"stroke=\"{all.SeriesColours[2]}\"", styled.Svg);
    }

    [Fact]
    public void The_ping_band_and_its_line_are_one_series_and_loss_another()
    {
        Assert.Equal(2, GraphSvgStyle.Restyle(Svg(JitterBand, RttLine, LossBar), Palette).SeriesColours.Count);
    }

    [Fact]
    public void With_a_legend_its_entries_are_the_series_and_unnamed_drawing_goes_with_the_one_before()
    {
        // Ping: band and line (one entry, RTT), a loss bar (Loss), then a percentile line no entry names.
        const string percentile = "<path fill=\"none\" stroke-width=\"1\" stroke=\"rgb(66.666667%, 0%, 0%)\" stroke-opacity=\"1\" d=\"M 61 200 L 1065 200 \"/>";

        var styled = GraphSvgStyle.Restyle(Svg(JitterBand, RttLine, LossBar, percentile, RttSwatch, LossSwatch), Palette, new HashSet<int> { 1 });

        Assert.Equal(new[] { "#36393D", "#D42E08" }, styled.LegendColours);
        Assert.Equal(2, styled.SeriesColours.Count);

        // Loss hidden: its bar and the percentile line after it go too; RTT stays.
        Assert.DoesNotContain("M 140 56", styled.Svg);
        Assert.DoesNotContain("M 61 200 L 1065 200", styled.Svg);
        Assert.Contains("M 61 339", styled.Svg);
    }

    [Fact]
    public void Cropping_cuts_the_legend_off_below_the_time_axis()
    {
        var styled = GraphSvgStyle.Restyle(Svg(AxisLine, JitterBand, RttLine, LossBar, RttSwatch, LossSwatch), Palette, cropLegend: true);

        // The axis is at y 365; the time labels under it stay, the legend from y 400 goes.
        Assert.Contains("height=\"385\"", styled.Svg);
        Assert.Contains("viewBox=\"0 0 1137 385\"", styled.Svg);
    }

    // LibreNMS 26.12's previous=yes traffic: In #608720 and Out #606090, then Prev In #333300 and Prev Out #000099, each a line and a legend square.
    private static string ComparedTraffic() => Svg(
        TrafficLine("37.647059%, 52.941176%, 12.54902%", "M 61 200 L 70 190 "),
        TrafficLine("37.647059%, 37.647059%, 56.470588%", "M 61 320 L 70 318 "),
        TrafficLine("20%, 20%, 0%", "M 61 205 L 70 195 "),
        TrafficLine("0%, 0%, 60%", "M 61 315 L 70 313 "),
        Swatch("37.647059%, 52.941176%, 12.54902%", 380),
        Swatch("37.647059%, 37.647059%, 56.470588%", 394),
        Swatch("20%, 20%, 0%", 408),
        Swatch("0%, 0%, 60%", 422));

    private static string TrafficLine(string rgb, string d) => $"<path fill=\"none\" stroke-width=\"1.25\" stroke-linecap=\"round\" stroke-linejoin=\"round\" stroke=\"rgb({rgb})\" stroke-opacity=\"1\" stroke-miterlimit=\"10\" d=\"{d}\"/>";

    private static string Swatch(string rgb, int y) => $"<path fill-rule=\"nonzero\" fill=\"rgb({rgb})\" fill-opacity=\"1\" d=\"M 16 {y} L 16 {y + 8} L 24 {y + 8} L 24 {y} Z M 16 {y} \"/>";

    [Fact]
    public void A_comparison_repeats_each_series_colour_dashed_and_says_which_series_it_is()
    {
        var styled = GraphSvgStyle.Restyle(ComparedTraffic(), Palette, null, cropLegend: false, comparison: true);
        var lines = styled.Svg.Split('\n');

        Assert.Equal(new[] { Palette.Accent, Palette.Ok, Palette.Accent, Palette.Ok }, styled.SeriesColours);
        Assert.Equal(new HashSet<int> { 2, 3 }, styled.ComparisonSeries);

        var previousIn = lines.Single(l => l.Contains("M 61 205"));
        Assert.Contains($"stroke=\"{Palette.Accent}\"", previousIn);
        Assert.Contains("stroke-dasharray=\"5 3\"", previousIn);
        Assert.DoesNotContain("stroke-dasharray", lines.Single(l => l.Contains("M 61 200")));
    }

    [Fact]
    public void A_comparison_series_can_be_hidden_like_any_other()
    {
        var styled = GraphSvgStyle.Restyle(ComparedTraffic(), Palette, new HashSet<int> { 2, 3 }, cropLegend: false, comparison: true);

        Assert.DoesNotContain("M 61 205", styled.Svg);
        Assert.DoesNotContain("M 61 315", styled.Svg);
        Assert.Contains("M 61 200", styled.Svg);
    }

    [Fact]
    public void A_preceding_line_repeats_the_series_on_its_side_of_the_axis_when_the_other_is_missing()
    {
        // No legend; the preceding period has Out only.
        var styled = GraphSvgStyle.Restyle(
            Svg(TrafficLine("37.647059%, 52.941176%, 12.54902%", "M 61 200 L 70 190 "), TrafficLine("37.647059%, 37.647059%, 56.470588%", "M 61 320 L 70 318 "), TrafficLine("0%, 0%, 60%", "M 61 315 L 70 313 ")),
            Palette, null, cropLegend: false, comparison: true);

        Assert.Equal(new[] { Palette.Accent, Palette.Ok, Palette.Ok }, styled.SeriesColours);
        Assert.Equal(new HashSet<int> { 2 }, styled.ComparisonSeries);
    }

    [Fact]
    public void A_window_without_data_still_draws_its_preceding_period_as_a_comparison()
    {
        var styled = GraphSvgStyle.Restyle(
            Svg(TrafficLine("20%, 20%, 0%", "M 61 205 L 70 195 "), TrafficLine("0%, 0%, 60%", "M 61 315 L 70 313 ")),
            Palette, null, cropLegend: false, comparison: true);

        Assert.Equal(new[] { Palette.Accent, Palette.Ok }, styled.SeriesColours);
        Assert.Equal(new HashSet<int> { 0, 1 }, styled.ComparisonSeries);
        Assert.Contains("stroke-dasharray=\"5 3\"", styled.Svg);
    }

    [Fact]
    public void Without_a_comparison_the_same_colours_are_ordinary_series()
    {
        // Older traffic graphs draw Out in #000099 too, so only a compared image is read this way.
        var styled = GraphSvgStyle.Restyle(ComparedTraffic(), Palette);

        Assert.Empty(styled.ComparisonSeries);
        Assert.Equal(4, styled.SeriesColours.Distinct().Count());
        Assert.DoesNotContain("stroke-dasharray=\"5 3\"", styled.Svg);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not an svg")]
    [InlineData("{\"status\":\"error\"}")]
    public void Anything_else_is_left_alone(string input) => Assert.Equal(input, GraphSvgStyle.Apply(input, Palette));
}
