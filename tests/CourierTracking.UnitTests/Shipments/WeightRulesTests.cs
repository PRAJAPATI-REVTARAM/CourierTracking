using CourierTracking.Domain;

namespace CourierTracking.UnitTests.Shipments;

public sealed class WeightRulesTests
{
    [Fact]
    public void Volumetric_weight_uses_all_pieces_and_the_divisor()
    {
        // 40 × 30 × 20 cm = 24,000 cm³ per piece; 2 pieces ÷ 5000 = 9.6 kg
        Assert.Equal(9.6m, WeightRules.Standard.Volumetric(40, 30, 20, 2));
        Assert.Equal(8m, new WeightRules(6000m, 0.5m).Volumetric(40, 30, 20, 2));
    }

    [Theory]
    [InlineData(5.0, 9.6, 10.0)] // volumetric wins, rounded up to 0.5 kg
    [InlineData(2.1, 0.0, 2.5)]  // actual wins
    [InlineData(3.0, 1.2, 3.0)]  // already on an increment
    public void Chargeable_weight_is_the_greater_weight_rounded_up(double actual, double volumetric, double expected)
    {
        Assert.Equal((decimal)expected, WeightRules.Standard.Chargeable((decimal)actual, (decimal)volumetric));
    }

    [Fact]
    public void Zero_increment_disables_rounding()
    {
        Assert.Equal(2.1m, new WeightRules(5000m, 0m).Chargeable(2.1m, 1m));
    }

    [Fact]
    public void Package_calculates_weights_from_dimensions()
    {
        var p = PackageDetails.Create(PackageType.Box, null, 2, 5m, 40m, 30m, 20m, 0m, true, null, WeightRules.Standard);
        Assert.Equal(9.6m, p.VolumetricWeightKg);
        Assert.Equal(10m, p.ChargeableWeightKg);
        Assert.True(p.IsFragile);
    }

    [Fact]
    public void Package_without_dimensions_charges_actual_weight()
    {
        var p = PackageDetails.Create(PackageType.Envelope, "Documents", 1, 0.3m, null, null, null, 0m, false, null, WeightRules.Standard);
        Assert.Equal(0m, p.VolumetricWeightKg);
        Assert.Equal(0.5m, p.ChargeableWeightKg);
    }

    [Theory]
    [InlineData(0, 1.0, null, null, null)]    // no pieces
    [InlineData(1, 0.0, null, null, null)]    // zero weight
    [InlineData(1, 1.0, 10.0, null, null)]    // partial dimensions
    [InlineData(1, 1.0, 10.0, 0.0, 5.0)]      // zero dimension
    public void Invalid_packages_are_rejected(int count, double weight, double? l, double? w, double? h)
    {
        Assert.Throws<DomainValidationException>(() => PackageDetails.Create(PackageType.Box, null, count, (decimal)weight,
            (decimal?)l, (decimal?)w, (decimal?)h, 0m, false, null, WeightRules.Standard));
    }
}
