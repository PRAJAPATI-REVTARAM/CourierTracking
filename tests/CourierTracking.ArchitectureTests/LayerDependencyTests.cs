using System.Reflection;
using CourierTracking.Application.Features.Tracking;
using CourierTracking.Contracts;
using CourierTracking.Domain;
using CourierTracking.Infrastructure;

namespace CourierTracking.ArchitectureTests;

/// <summary>Enforces the Clean Architecture dependency direction from compiled assembly references.</summary>
public sealed class LayerDependencyTests
{
    private static readonly Assembly Domain = typeof(Shipment).Assembly;
    private static readonly Assembly Application = typeof(PublicTrackingService).Assembly;
    private static readonly Assembly Contracts = typeof(PublicTrackingDto).Assembly;
    private static readonly Assembly Infrastructure = typeof(AppDbContext).Assembly;

    private static string[] References(Assembly assembly) =>
        assembly.GetReferencedAssemblies().Select(a => a.Name ?? "").ToArray();

    [Fact]
    public void Domain_has_no_dependency_on_other_layers_or_frameworks()
    {
        var refs = References(Domain);
        Assert.DoesNotContain(refs, r => r.StartsWith("CourierTracking.", StringComparison.Ordinal));
        Assert.DoesNotContain(refs, r => r.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal));
        Assert.DoesNotContain(refs, r => r.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal));
    }

    [Fact]
    public void Application_does_not_depend_on_infrastructure_persistence_or_web()
    {
        var refs = References(Application);
        Assert.DoesNotContain("CourierTracking.Infrastructure", refs);
        Assert.DoesNotContain("CourierTracking.Api", refs);
        Assert.DoesNotContain("CourierTracking.Web", refs);
        Assert.DoesNotContain(refs, r => r.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal));
        Assert.DoesNotContain(refs, r => r.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal));
    }

    [Fact]
    public void Contracts_do_not_depend_on_domain_or_infrastructure()
    {
        var refs = References(Contracts);
        Assert.DoesNotContain("CourierTracking.Domain", refs);
        Assert.DoesNotContain("CourierTracking.Application", refs);
        Assert.DoesNotContain("CourierTracking.Infrastructure", refs);
    }

    [Fact]
    public void Infrastructure_does_not_depend_on_presentation_hosts()
    {
        var refs = References(Infrastructure);
        Assert.DoesNotContain("CourierTracking.Api", refs);
        Assert.DoesNotContain("CourierTracking.Web", refs);
    }

    [Fact]
    public void Public_tracking_contracts_expose_no_personal_data_members()
    {
        string[] forbidden = ["Sender", "Receiver", "Recipient", "Phone", "Mobile", "Email", "Address", "Signature", "Remark", "Note", "Staff", "Agent", "Proof"];
        Type[] publicTypes = [typeof(PublicTrackingDto), typeof(PublicTrackingEventDto), typeof(PublicTrackingStageDto)];

        foreach (var property in publicTypes.SelectMany(t => t.GetProperties()))
            Assert.DoesNotContain(forbidden, f => property.Name.Contains(f, StringComparison.OrdinalIgnoreCase));
    }
}
