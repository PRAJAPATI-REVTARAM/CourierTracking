using CourierTracking.Domain;

namespace CourierTracking.UnitTests.Tracking;

public sealed class TrackingNumberTests
{
    [Theory]
    [InlineData("CRX2026000001", "CRX2026000001")]
    [InlineData("crx2026000001", "CRX2026000001")]
    [InlineData("  CRX2026000001  ", "CRX2026000001")]
    [InlineData("CRX-2026-000001", "CRX2026000001")]
    [InlineData("crx 2026 000001", "CRX2026000001")]
    [InlineData("crx\t2026\n000001", "CRX2026000001")]
    public void Normalises_pasted_input(string raw, string expected)
    {
        Assert.True(TrackingNumber.TryNormalize(raw, out var normalized));
        Assert.Equal(expected, normalized);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("CRX2026")]                       // 7 characters: too short
    [InlineData("CRX2026000001'; DROP TABLE x;")] // injection-style input
    [InlineData("CRX2026000001<script>")]
    [InlineData("CRX2026_000001")]
    [InlineData("CRX２０２６000001")]               // full-width digits are not ASCII
    [InlineData("ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456")] // 33 characters: too long
    public void Rejects_invalid_input(string? raw)
    {
        Assert.False(TrackingNumber.TryNormalize(raw, out var normalized));
        Assert.Equal("", normalized);
    }

    [Fact]
    public void Rejects_oversized_raw_input_without_processing_it()
    {
        var huge = new string('-', 10_000) + "CRX2026000001";
        Assert.False(TrackingNumber.TryNormalize(huge, out _));
    }

    [Fact]
    public void Accepts_boundary_lengths()
    {
        Assert.True(TrackingNumber.TryNormalize(new string('A', TrackingNumber.MinLength), out _));
        Assert.True(TrackingNumber.TryNormalize(new string('9', TrackingNumber.MaxLength), out _));
    }
}
