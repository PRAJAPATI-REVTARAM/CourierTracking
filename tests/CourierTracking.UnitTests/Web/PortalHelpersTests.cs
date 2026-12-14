using CourierTracking.Contracts.Api;
using CourierTracking.Web.Services;

namespace CourierTracking.UnitTests.Web;

/// <summary>Phase 8: the city picker's search order and the theme preference rules.</summary>
public sealed class PortalHelpersTests
{
    private static CityDto City(string name, string state, string? pin = null, bool active = true, string country = "India") =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), name, pin, active, state, country);

    private static readonly CityDto[] Cities =
    [
        City("Jaipur", "Rajasthan", "302001"), City("Jodhpur", "Rajasthan", "342001"), City("Bikaner", "Rajasthan", "334001"),
        City("Mumbai", "Maharashtra", "400001"), City("Pune", "Maharashtra", "411001"), City("Ajaigarh", "Madhya Pradesh"),
        City("Old Town", "Rajasthan", active: false),
    ];

    [Fact]
    public void City_search_puts_names_starting_with_the_text_before_names_containing_it()
    {
        var result = CityDirectory.Search(Cities, "jai", 10).Select(c => c.Name).ToList();
        Assert.Equal(["Jaipur", "Ajaigarh"], result);
    }

    [Fact]
    public void City_search_matches_state_and_pin_code_and_skips_inactive_cities()
    {
        Assert.Equal(["Bikaner", "Jaipur", "Jodhpur"], CityDirectory.Search(Cities, "rajasthan", 10).Select(c => c.Name));
        Assert.Equal(["Pune"], CityDirectory.Search(Cities, "4110", 10).Select(c => c.Name));
        Assert.DoesNotContain(CityDirectory.Search(Cities, "old", 10), c => c.Name == "Old Town");
    }

    [Fact]
    public void City_search_without_text_lists_active_cities_alphabetically_up_to_the_limit()
    {
        var result = CityDirectory.Search(Cities, "  ", 3).Select(c => c.Name).ToList();
        Assert.Equal(["Ajaigarh", "Bikaner", "Jaipur"], result);
        Assert.Empty(CityDirectory.Search(Cities, "zzz", 10));
    }

    [Theory]
    [InlineData("dark", null, "dark")]
    [InlineData("light", "dark", "light")]
    [InlineData("system", "dark", "dark")]
    [InlineData("system", "\"dark\"", "dark")]
    [InlineData("system", "light", "light")]
    [InlineData("system", null, "light")]
    public void Theme_resolves_system_from_the_browser_hint(string preference, string? hint, string expected) =>
        Assert.Equal(expected, ThemePreference.Resolve(preference, hint));

    [Theory]
    [InlineData(null, "light")]
    [InlineData("", "light")]
    [InlineData("blue", "light")]
    [InlineData("DARK", "light")]
    [InlineData("dark", "dark")]
    [InlineData("system", "system")]
    public void Unknown_theme_values_fall_back_to_light(string? stored, string expected)
    {
        Assert.Equal(expected, ThemePreference.Normalize(stored));
        Assert.Equal(expected != "light" || stored == "light", ThemePreferences.IsValid(stored));
    }
}

/// <summary>Phase 8: chart axes use clean, evenly spaced gridlines.</summary>
public sealed class ChartScaleTests
{
    [Theory]
    [InlineData(0, 4)]
    [InlineData(3, 4)]
    [InlineData(7, 8)]
    [InlineData(19, 20)]
    [InlineData(21, 25)]
    [InlineData(42, 50)]
    [InlineData(99, 100)]
    [InlineData(17200, 20000)]
    [InlineData(18439.06, 20000)]
    public void Axis_maximum_rounds_up_to_a_clean_value(double value, double expected) =>
        Assert.Equal(expected, CourierTracking.Web.Components.Portal.Charts.ChartScale.NiceMax(value));

    [Theory]
    [InlineData(50, new double[] { 0, 10, 20, 30, 40, 50 })]
    [InlineData(100, new double[] { 0, 20, 40, 60, 80, 100 })]
    [InlineData(20000, new double[] { 0, 5000, 10000, 15000, 20000 })]
    [InlineData(25, new double[] { 0, 5, 10, 15, 20, 25 })]
    [InlineData(4, new double[] { 0, 1, 2, 3, 4 })]
    public void Ticks_are_whole_even_steps(double max, double[] expected) =>
        Assert.Equal(expected, CourierTracking.Web.Components.Portal.Charts.ChartScale.Ticks(max));

    [Fact]
    public void An_awkward_fixed_maximum_still_gets_ticks() =>
        Assert.Equal(5, CourierTracking.Web.Components.Portal.Charts.ChartScale.Ticks(7).Count);
}
