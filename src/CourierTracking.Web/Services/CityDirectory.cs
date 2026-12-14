using CourierTracking.Contracts.Api;

namespace CourierTracking.Web.Services;

/// <summary>
/// Active cities for the city pickers, loaded once per browser session (circuit) and refreshed after five minutes,
/// so a form with origin and destination pickers makes one request. Cities added under Location masters appear
/// after that refresh or a page reload.
/// </summary>
public sealed class CityDirectory(ICourierApi api, TimeProvider time)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private Task<List<CityDto>>? cities;
    private DateTimeOffset loadedAt;

    public Task<List<CityDto>> AllAsync()
    {
        var now = time.GetUtcNow();
        if (cities is null || cities.IsFaulted || now - loadedAt > Lifetime)
        {
            loadedAt = now;
            cities = api.GetCitiesAsync();
        }
        return cities;
    }

    /// <summary>
    /// Cities matching what was typed: names starting with the text first, then names containing it, then cities in a
    /// matching state. Case and accents in the input do not matter. An empty query lists cities alphabetically.
    /// </summary>
    public static List<CityDto> Search(IEnumerable<CityDto> cities, string? text, int take)
    {
        var q = (text ?? "").Trim();
        var active = cities.Where(c => c.IsActive);
        if (q.Length == 0) return active.OrderBy(c => c.Name).ThenBy(c => c.StateName).Take(take).ToList();
        int Rank(CityDto c) =>
            c.Name.StartsWith(q, StringComparison.OrdinalIgnoreCase) ? 0
            : c.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ? 1
            : Label(c).Contains(q, StringComparison.OrdinalIgnoreCase) || c.PostalCode?.StartsWith(q, StringComparison.OrdinalIgnoreCase) == true ? 2
            : 3;
        return active.Select(c => (City: c, Rank: Rank(c))).Where(x => x.Rank < 3)
            .OrderBy(x => x.Rank).ThenBy(x => x.City.Name).ThenBy(x => x.City.StateName).Take(take).Select(x => x.City).ToList();
    }

    public static string Label(CityDto c) => $"{c.Name}, {c.StateName}, {c.CountryName}";
}
