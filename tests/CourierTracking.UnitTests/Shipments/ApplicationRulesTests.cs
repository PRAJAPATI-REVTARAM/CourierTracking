using CourierTracking.Application.Common;
using CourierTracking.Application.Features.Dashboard;
using CourierTracking.Application.Features.Operations;
using CourierTracking.Application.Features.Shipments;
using CourierTracking.Domain;
using Microsoft.Extensions.Options;

namespace CourierTracking.UnitTests.Shipments;

public sealed class ShipmentFormValidatorTests
{
    private readonly ShipmentFormValidator validator = new();

    [Fact]
    public void A_complete_form_is_valid()
    {
        var result = validator.Validate(TestData.Form());
        Assert.True(result.IsValid, string.Join("; ", result.Errors));
    }

    [Theory]
    [InlineData("98-ABC")]
    [InlineData("12345")]
    [InlineData("")]
    public void Invalid_mobile_numbers_are_rejected(string mobile)
    {
        var result = validator.Validate(TestData.Form(f => f.SenderMobile = mobile));
        Assert.Contains(result.Errors, e => e.PropertyName == "Sender.Mobile");
    }

    [Fact]
    public void Cod_amount_rules_follow_the_payment_mode()
    {
        Assert.Contains(validator.Validate(TestData.Form(f => { f.PaymentMode = "CashOnDelivery"; f.CodAmount = 0; })).Errors, e => e.PropertyName == "CodAmount");
        Assert.Contains(validator.Validate(TestData.Form(f => f.CodAmount = 100)).Errors, e => e.PropertyName == "CodAmount");
        Assert.True(validator.Validate(TestData.Form(f => { f.PaymentMode = "CashOnDelivery"; f.CodAmount = 100; })).IsValid);
    }

    [Fact]
    public void Partial_dimensions_are_rejected()
    {
        var result = validator.Validate(TestData.Form(f => f.Height = null));
        Assert.Contains(result.Errors, e => e.ErrorMessage.Contains("length, width and height", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("1")]        // numeric enum values are not accepted
    [InlineData("Teleport")]
    [InlineData("")]
    public void Unknown_service_types_are_rejected(string service)
    {
        Assert.Contains(validator.Validate(TestData.Form(f => f.ServiceType = service)).Errors, e => e.PropertyName == "ServiceType");
    }

    [Fact]
    public void Mapper_converts_a_valid_form_to_domain_input()
    {
        var input = ShipmentFormMapper.ToDomain(TestData.Form(f => f.ServiceType = "sameday"), TestData.Route, WeightRules.Standard);
        Assert.Equal(ServiceType.SameDay, input.ServiceType);
        Assert.Equal(10m, input.Package.ChargeableWeightKg);
        Assert.Equal("Asha Rao", input.Sender.Name);
    }
}

public sealed class ShipmentPolicyTests
{
    private static ValidateOptionsResult Validate(Action<ShipmentRulesOptions> change)
    {
        var options = new ShipmentRulesOptions();
        change(options);
        return new ShipmentRulesOptionsValidator().Validate(null, options);
    }

    [Fact]
    public void Defaults_are_valid_and_allow_edit_only_before_pickup()
    {
        Assert.True(Validate(_ => { }).Succeeded);
        var policy = new ShipmentPolicy(Options.Create(new ShipmentRulesOptions()));
        Assert.True(policy.CanEdit(ShipmentStatus.Booked));
        Assert.False(policy.CanEdit(ShipmentStatus.PickedUp));
        Assert.True(policy.CanCancel(ShipmentStatus.PickedUp));
        Assert.False(policy.CanCancel(ShipmentStatus.InTransit));
    }

    [Fact]
    public void Configuration_cannot_widen_the_domain_rules()
    {
        Assert.False(Validate(o => o.EditableStatuses = ["Delivered"]).Succeeded);
        Assert.False(Validate(o => o.CancellableStatuses = ["InTransit"]).Succeeded);
        Assert.False(Validate(o => o.CancellableStatuses = ["Sideways"]).Succeeded);
        Assert.False(Validate(o => o.VolumetricDivisor = 10).Succeeded);
    }

    [Fact]
    public void Route_editing_is_limited_to_booked_shipments()
    {
        var policy = new ShipmentPolicy(Options.Create(new ShipmentRulesOptions { EditableStatuses = ["Booked", "PickedUp"] }));
        Assert.True(policy.CanEdit(ShipmentStatus.PickedUp));
        Assert.False(policy.CanEditRoute(ShipmentStatus.PickedUp));
    }

    [Fact]
    public void Delay_means_active_after_the_expected_date()
    {
        var today = new DateOnly(2026, 12, 13);
        Assert.True(ShipmentPolicy.IsDelayed(ShipmentStatus.InTransit, today.AddDays(-1), today));
        Assert.False(ShipmentPolicy.IsDelayed(ShipmentStatus.InTransit, today, today));
        Assert.False(ShipmentPolicy.IsDelayed(ShipmentStatus.Delivered, today.AddDays(-5), today));
        Assert.False(ShipmentPolicy.IsDelayed(ShipmentStatus.Booked, null, today));
    }
}

public sealed class DashboardPeriodTests
{
    // 20:00 UTC on 12 Dec is 01:30 IST on 13 Dec: "today" must follow the business time zone, not UTC.
    private static readonly OperationsClock Clock = new(new FixedTime(new DateTimeOffset(2026, 12, 12, 20, 0, 0, TimeSpan.Zero)),
        Options.Create(new OperationsOptions { TimeZone = "Asia/Kolkata" }));

    [Fact]
    public void Today_uses_the_business_time_zone()
    {
        Assert.True(DashboardPeriods.TryResolve("today", null, null, Clock, out var range, out _));
        Assert.Equal(new DateOnly(2026, 12, 13), range.From);
        Assert.Equal(new DateTime(2026, 12, 12, 18, 30, 0, DateTimeKind.Utc), range.StartUtc);
        Assert.Equal(new DateTime(2026, 12, 13, 18, 30, 0, DateTimeKind.Utc), range.EndUtc);
    }

    [Fact]
    public void Last_seven_days_includes_today()
    {
        Assert.True(DashboardPeriods.TryResolve(null, null, null, Clock, out var range, out _));
        Assert.Equal("last7", range.Preset);
        Assert.Equal(new DateOnly(2026, 12, 7), range.From);
        Assert.Equal(7, range.Days().Count());
    }

    [Fact]
    public void Yesterday_and_last_30_days()
    {
        Assert.True(DashboardPeriods.TryResolve("yesterday", null, null, Clock, out var y, out _));
        Assert.Equal(new DateOnly(2026, 12, 12), y.To);
        Assert.True(DashboardPeriods.TryResolve("LAST30", null, null, Clock, out var m, out _));
        Assert.Equal(30, m.Days().Count());
    }

    [Theory]
    [InlineData("2026-12-01", null)]          // missing end
    [InlineData("2026-12-10", "2026-12-01")]  // reversed
    [InlineData("2026-12-01", "2026-12-20")]  // future
    [InlineData("2025-01-01", "2026-12-01")]  // too long
    public void Invalid_custom_ranges_are_rejected(string from, string? to)
    {
        Assert.False(DashboardPeriods.TryResolve("custom", DateOnly.Parse(from), to is null ? null : DateOnly.Parse(to), Clock, out _, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void Unknown_presets_are_rejected()
    {
        Assert.False(DashboardPeriods.TryResolve("fortnight", null, null, Clock, out _, out _));
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}

public sealed class CsvBuilderTests
{
    [Fact]
    public void Quotes_fields_containing_separators_quotes_and_newlines()
    {
        var csv = new CsvBuilder().Text("Rao, Textiles").Text("He said \"hi\"").Text("line1\nline2").EndRow().ToString();
        Assert.Equal("\"Rao, Textiles\",\"He said \"\"hi\"\"\",\"line1\nline2\"\r\n", csv);
    }

    [Theory]
    [InlineData("=HYPERLINK(\"http://x\")")]
    [InlineData("+91 98100")]
    [InlineData("-2+3")]
    [InlineData("@SUM(A1)")]
    public void Neutralises_formula_injection_in_text(string value)
    {
        var csv = new CsvBuilder().Text(value).EndRow().ToString();
        Assert.StartsWith("'", csv.TrimStart('"'));
    }

    [Fact]
    public void Numbers_are_written_invariantly_and_without_prefix()
    {
        var csv = new CsvBuilder().Number(-12.5m).Number(3).Date(new DateOnly(2026, 12, 13)).Bool(true).EndRow().ToString();
        Assert.Equal("-12.5,3,2026-12-13,Yes\r\n", csv);
    }

    [Fact]
    public void Utf8_output_has_a_byte_order_mark()
    {
        var bytes = new CsvBuilder().Text("कूरियर").EndRow().ToUtf8WithBom();
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes[..3]);
    }
}

public sealed class Code128Tests
{
    [Fact]
    public void Encodes_text_in_code_set_b_with_the_standard_checksum()
    {
        // Start B (104), "Wikipedia", checksum (104 + Σ value × position) mod 103 = 88, stop (106).
        Assert.Equal([104, 55, 73, 75, 73, 80, 69, 68, 73, 65, 88, 106], Code128.Encode("Wikipedia"));
    }

    [Fact]
    public void Switches_to_code_set_c_for_trailing_digits()
    {
        // C R X in set B, then Code C (99) and digit pairs 20 26 00 00 01.
        var values = Code128.Encode("CRX2026000001");
        Assert.Equal([104, 35, 50, 56, 99, 20, 26, 0, 0, 1], values.Take(10));
        var checksum = (104 + 35 * 1 + 50 * 2 + 56 * 3 + 99 * 4 + 20 * 5 + 26 * 6 + 0 * 7 + 0 * 8 + 1 * 9) % 103;
        Assert.Equal(checksum, values[^2]);
        Assert.Equal(106, values[^1]);
    }

    [Fact]
    public void Odd_digit_runs_keep_the_first_digit_in_code_set_b()
    {
        Assert.Equal([104, 33, 17, 99, 23, 45, 67], Code128.Encode("A1234567").Take(7));
    }

    [Fact]
    public void Starts_in_code_set_c_for_leading_digit_runs()
    {
        Assert.Equal([105, 12, 34], Code128.Encode("1234").Take(3));
    }

    [Fact]
    public void Every_symbol_is_eleven_modules_and_the_stop_is_thirteen()
    {
        var symbols = Code128.Encode("CRX2026000001").Count;
        var widths = Code128.Widths("CRX2026000001");
        Assert.Equal(11 * (symbols - 1) + 13, widths.Sum());
        Assert.Equal(6 * (symbols - 1) + 7, widths.Count);
    }

    [Fact]
    public void Rejects_non_printable_input()
    {
        Assert.Throws<ArgumentException>(() => Code128.Encode("CRX\n1"));
        Assert.Throws<ArgumentException>(() => Code128.Encode("कूरियर"));
    }
}
