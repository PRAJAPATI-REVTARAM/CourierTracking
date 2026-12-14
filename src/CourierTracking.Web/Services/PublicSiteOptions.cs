namespace CourierTracking.Web.Services;

/// <summary>
/// Configuration section <c>PublicSite</c>: public website content and display settings.
/// Marketing content (statistics, testimonials) is configuration, not code, so that only
/// real, approved figures and quotes are published. Sections with no entries are hidden.
/// </summary>
public sealed class PublicSiteOptions
{
    public const string SectionName = "PublicSite";

    public string CompanyName { get; set; } = "CourierTracking";

    /// <summary>IANA or Windows time-zone id used to display event times to customers.</summary>
    public string DisplayTimeZone { get; set; } = "UTC";

    /// <summary>Short label shown after times, e.g. "IST".</summary>
    public string DisplayTimeZoneLabel { get; set; } = "UTC";

    public string? SupportEmail { get; set; }
    public string? SupportPhone { get; set; }

    public List<SiteStat> Stats { get; set; } = [];
    public List<SiteTestimonial> Testimonials { get; set; } = [];
    public List<string> CoverageCities { get; set; } = [];
}

public sealed class SiteStat
{
    public string Value { get; set; } = "";
    public string Label { get; set; } = "";
}

public sealed class SiteTestimonial
{
    public string Quote { get; set; } = "";
    public string Author { get; set; } = "";
    public string Role { get; set; } = "";
}
