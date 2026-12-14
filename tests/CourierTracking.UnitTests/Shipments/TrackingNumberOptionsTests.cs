using CourierTracking.Application.Features.Shipments;

namespace CourierTracking.UnitTests.Shipments;

public sealed class TrackingNumberOptionsTests
{
    [Fact]
    public void Default_format_matches_the_documented_example() =>
        Assert.Equal("CRX2026000001", new TrackingNumberOptions().Format(2026, 1));

    [Fact]
    public void Prefix_and_padding_are_configurable() =>
        Assert.Equal("ACME202700042", new TrackingNumberOptions { Prefix = "ACME", SequenceDigits = 5 }.Format(2027, 42));

    [Fact]
    public void A_sequence_past_the_padding_grows_rather_than_wrapping() =>
        Assert.Equal("CRX20261000000", new TrackingNumberOptions().Format(2026, 1_000_000));

    [Theory]
    [InlineData("CRX", 6, true)]
    [InlineData("AB", 5, true)]
    [InlineData("ABCDEF", 9, true)]
    [InlineData("A", 6, false)]        // too short
    [InlineData("ABCDEFG", 6, false)]  // too long
    [InlineData("crx", 6, false)]      // lower case
    [InlineData("CR1", 6, false)]      // digit would blur into the year
    [InlineData("CRX", 4, false)]
    [InlineData("CRX", 10, false)]
    public void Validator_accepts_only_safe_formats(string prefix, int digits, bool valid) =>
        Assert.Equal(valid, new TrackingNumberOptionsValidator().Validate(null, new TrackingNumberOptions { Prefix = prefix, SequenceDigits = digits }).Succeeded);
}
