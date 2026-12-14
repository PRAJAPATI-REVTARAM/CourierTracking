using CourierTracking.Domain;
using Microsoft.EntityFrameworkCore;

namespace CourierTracking.Infrastructure.Persistence;

/// <summary>
/// Phase 7 mappings: pricing, shipment charges, invoices, payments, COD collections and the notification outbox.
/// Money columns are decimal(18,2); percentages decimal(6,3). Every key assigned in the domain is ValueGeneratedNever, so
/// rows discovered through navigations are inserted (see the note on TrackingEvent in <see cref="AppDbContext"/>).
/// Financial and message history is never cascade-deleted.
/// </summary>
internal static class BillingNotificationModel
{
    private const int UserId = 450;

    public static void Configure(ModelBuilder b)
    {
        b.Entity<RateCard>(e =>
        {
            e.ToTable("RateCards"); e.HasKey(x => x.Id); e.Property(x => x.Id).ValueGeneratedNever();
            // One card per service and zone. Cards are deactivated rather than deleted, because charges refer to them.
            e.HasIndex(x => new { x.ServiceType, x.Zone }).IsUnique();
            e.Property(x => x.ServiceType).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.Zone).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.BaseWeightKg).HasPrecision(10, 3); e.Property(x => x.AdditionalWeightStepKg).HasPrecision(10, 3);
            e.Property(x => x.BasePrice).HasPrecision(18, 2); e.Property(x => x.AdditionalStepPrice).HasPrecision(18, 2); e.Property(x => x.MinimumCharge).HasPrecision(18, 2);
            e.Property(x => x.UpdatedByUserId).HasMaxLength(UserId);
            e.Property(x => x.RowVersion).IsRowVersion();
        });

        b.Entity<BillingSettings>(e =>
        {
            e.ToTable("BillingSettings", t => t.HasCheckConstraint("CK_BillingSettings_Singleton", "[Id] = 1"));
            e.HasKey(x => x.Id); e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.FuelSurchargePercent).HasPrecision(6, 3); e.Property(x => x.CodFeePercent).HasPrecision(6, 3);
            e.Property(x => x.TaxRatePercent).HasPrecision(6, 3); e.Property(x => x.CodMinimumFee).HasPrecision(18, 2);
            e.Property(x => x.TaxName).HasMaxLength(20).IsRequired();
            e.Property(x => x.SellerName).HasMaxLength(160).IsRequired();
            e.Property(x => x.SellerTaxId).HasMaxLength(20);
            e.Property(x => x.SellerAddress).HasMaxLength(BillingSettings.MaxTextLength);
            e.Property(x => x.SellerStateName).HasMaxLength(120);
            e.Property(x => x.InvoiceFooter).HasMaxLength(BillingSettings.MaxTextLength);
            e.Property(x => x.UpdatedByUserId).HasMaxLength(UserId);
            e.Property(x => x.RowVersion).IsRowVersion();
            e.HasOne<State>().WithMany().HasForeignKey(x => x.SellerStateId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<ShipmentCharge>(e =>
        {
            e.ToTable("ShipmentCharges"); e.HasKey(x => x.ShipmentId); e.Property(x => x.ShipmentId).ValueGeneratedNever();
            e.HasOne<Shipment>().WithOne().HasForeignKey<ShipmentCharge>(x => x.ShipmentId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<RateCard>().WithMany().HasForeignKey(x => x.RateCardId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Invoice>().WithMany().HasForeignKey(x => x.InvoiceId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => x.InvoiceId);
            e.Property(x => x.Zone).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.ServiceType).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.ChargeableWeightKg).HasPrecision(10, 3);
            e.Property(x => x.FuelSurchargePercent).HasPrecision(6, 3); e.Property(x => x.TaxRatePercent).HasPrecision(6, 3);
            foreach (var p in new[] { nameof(ShipmentCharge.Freight), nameof(ShipmentCharge.FuelSurcharge), nameof(ShipmentCharge.CodFee),
                                      nameof(ShipmentCharge.AdditionalCharges), nameof(ShipmentCharge.Discount), nameof(ShipmentCharge.TaxableAmount),
                                      nameof(ShipmentCharge.Cgst), nameof(ShipmentCharge.Sgst), nameof(ShipmentCharge.Igst), nameof(ShipmentCharge.Total) })
                e.Property<decimal>(p).HasPrecision(18, 2);
            e.Property(x => x.AdditionalChargesNote).HasMaxLength(ShipmentCharge.MaxNoteLength);
            e.Property(x => x.DiscountReason).HasMaxLength(ShipmentCharge.MaxNoteLength);
            e.Property(x => x.AdjustedByUserId).HasMaxLength(UserId);
            e.Ignore(x => x.Locked); e.Ignore(x => x.Tax);
            e.Property(x => x.RowVersion).IsRowVersion();
        });

        b.Entity<Invoice>(e =>
        {
            e.ToTable("Invoices"); e.HasKey(x => x.Id); e.Property(x => x.Id).ValueGeneratedNever();
            e.HasIndex(x => x.Number).IsUnique();
            e.HasIndex(x => new { x.BranchId, x.IssueDate });
            e.HasIndex(x => new { x.Status, x.DueDate });
            e.Property(x => x.Number).HasMaxLength(30).IsUnicode(false).IsRequired();
            e.Property(x => x.BillToParty).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.TaxName).HasMaxLength(20).IsRequired();
            foreach (var p in new[] { nameof(Invoice.TaxableAmount), nameof(Invoice.Cgst), nameof(Invoice.Sgst), nameof(Invoice.Igst), nameof(Invoice.Total),
                                      nameof(Invoice.AmountPaid), nameof(Invoice.AmountRefunded), nameof(Invoice.AmountAdjusted) })
                e.Property<decimal>(p).HasPrecision(18, 2);
            e.Property(x => x.Notes).HasMaxLength(500);
            e.Property(x => x.VoidReason).HasMaxLength(500);
            e.Property(x => x.SellerName).HasMaxLength(160).IsRequired();
            e.Property(x => x.SellerTaxId).HasMaxLength(20);
            e.Property(x => x.SellerAddress).HasMaxLength(BillingSettings.MaxTextLength);
            e.Property(x => x.SellerStateName).HasMaxLength(120);
            e.Property(x => x.CreatedByUserId).HasMaxLength(UserId).IsRequired();
            e.Property(x => x.VoidedByUserId).HasMaxLength(UserId);
            e.Ignore(x => x.Balance); e.Ignore(x => x.Tax);
            e.Property(x => x.RowVersion).IsRowVersion();
            e.HasOne<Branch>().WithMany().HasForeignKey(x => x.BranchId).OnDelete(DeleteBehavior.Restrict);
            // The customer as billed, frozen on the invoice (stored in the invoice row).
            e.ComplexProperty(x => x.BillTo, c =>
            {
                c.Property(p => p.Name).HasColumnName("BillToName").HasMaxLength(160).IsRequired();
                c.Property(p => p.Company).HasColumnName("BillToCompany").HasMaxLength(160);
                c.Property(p => p.Address).HasColumnName("BillToAddress").HasMaxLength(500);
                c.Property(p => p.Mobile).HasColumnName("BillToMobile").HasMaxLength(20);
                c.Property(p => p.Email).HasColumnName("BillToEmail").HasMaxLength(256);
                c.Property(p => p.TaxId).HasColumnName("BillToTaxId").HasMaxLength(20);
                c.Property(p => p.StateName).HasColumnName("BillToStateName").HasMaxLength(120);
            });
            e.HasMany(x => x.Items).WithOne().HasForeignKey(x => x.InvoiceId).OnDelete(DeleteBehavior.Restrict);
            e.HasMany(x => x.Payments).WithOne().HasForeignKey(x => x.InvoiceId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<InvoiceItem>(e =>
        {
            e.ToTable("InvoiceItems"); e.HasKey(x => x.Id); e.Property(x => x.Id).ValueGeneratedNever();
            e.HasIndex(x => new { x.InvoiceId, x.ShipmentId }).IsUnique();
            // A shipment can be on only one invoice that has not been voided.
            e.HasIndex(x => x.ShipmentId).IsUnique().HasFilter("[IsActive] = 1").HasDatabaseName("UX_InvoiceItems_ActiveShipment");
            e.Property(x => x.TrackingNumber).HasMaxLength(32).IsRequired();
            e.Property(x => x.Description).HasMaxLength(300).IsRequired();
            e.Property(x => x.TaxRatePercent).HasPrecision(6, 3);
            foreach (var p in new[] { nameof(InvoiceItem.Freight), nameof(InvoiceItem.FuelSurcharge), nameof(InvoiceItem.CodFee), nameof(InvoiceItem.AdditionalCharges),
                                      nameof(InvoiceItem.Discount), nameof(InvoiceItem.TaxableAmount), nameof(InvoiceItem.Cgst), nameof(InvoiceItem.Sgst),
                                      nameof(InvoiceItem.Igst), nameof(InvoiceItem.Total) })
                e.Property<decimal>(p).HasPrecision(18, 2);
            e.HasOne<Shipment>().WithMany().HasForeignKey(x => x.ShipmentId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<InvoicePayment>(e =>
        {
            e.ToTable("InvoicePayments"); e.HasKey(x => x.Id); e.Property(x => x.Id).ValueGeneratedNever();
            // Retried requests with the same key are recognised instead of recording the money twice.
            e.HasIndex(x => x.IdempotencyKey).IsUnique();
            e.HasIndex(x => new { x.InvoiceId, x.RecordedUtc });
            e.HasIndex(x => x.ReceivedOn);
            e.Property(x => x.Kind).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.Method).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.Amount).HasPrecision(18, 2);
            e.Property(x => x.Reference).HasMaxLength(InvoicePayment.MaxReferenceLength);
            e.Property(x => x.Notes).HasMaxLength(300);
            e.Property(x => x.RecordedByUserId).HasMaxLength(UserId).IsRequired();
        });

        b.Entity<CodCollection>(e =>
        {
            e.ToTable("CodCollections"); e.HasKey(x => x.Id); e.Property(x => x.Id).ValueGeneratedNever();
            e.HasIndex(x => x.ShipmentId).IsUnique();
            e.HasIndex(x => new { x.BranchId, x.Status });
            e.Property(x => x.Amount).HasPrecision(18, 2);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.CollectedByUserId).HasMaxLength(UserId);
            e.Property(x => x.DepositedByUserId).HasMaxLength(UserId);
            e.Property(x => x.RemittedByUserId).HasMaxLength(UserId);
            e.Property(x => x.RemittanceReference).HasMaxLength(100);
            e.Property(x => x.RowVersion).IsRowVersion();
            e.HasOne<Shipment>().WithMany().HasForeignKey(x => x.ShipmentId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Branch>().WithMany().HasForeignKey(x => x.BranchId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<NotificationTemplate>(e =>
        {
            e.ToTable("NotificationTemplates"); e.HasKey(x => x.Id); e.Property(x => x.Id).ValueGeneratedNever();
            e.HasIndex(x => new { x.Event, x.Channel, x.Audience }).IsUnique();
            e.Property(x => x.Event).HasConversion<string>().HasMaxLength(32);
            e.Property(x => x.Channel).HasConversion<string>().HasMaxLength(10);
            e.Property(x => x.Audience).HasConversion<string>().HasMaxLength(10);
            e.Property(x => x.Subject).HasMaxLength(NotificationTemplateText.MaxSubjectLength);
            e.Property(x => x.Body).HasMaxLength(NotificationTemplateText.MaxEmailBodyLength).IsRequired();
            e.Property(x => x.UpdatedByUserId).HasMaxLength(UserId);
            e.Property(x => x.RowVersion).IsRowVersion();
        });

        b.Entity<NotificationMessage>(e =>
        {
            e.ToTable("NotificationMessages"); e.HasKey(x => x.Id); e.Property(x => x.Id).ValueGeneratedNever();
            // The dispatcher's claim query: pending messages that are due.
            e.HasIndex(x => new { x.Status, x.NextAttemptUtc }).HasDatabaseName("IX_NotificationMessages_Due");
            e.HasIndex(x => new { x.ShipmentId, x.Event });
            e.HasIndex(x => x.CreatedUtc);
            e.HasIndex(x => x.LockToken).HasFilter("[LockToken] IS NOT NULL");
            e.Property(x => x.TrackingNumber).HasMaxLength(32).IsRequired();
            e.Property(x => x.Event).HasConversion<string>().HasMaxLength(32);
            e.Property(x => x.Channel).HasConversion<string>().HasMaxLength(10);
            e.Property(x => x.Audience).HasConversion<string>().HasMaxLength(10);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.Recipient).HasMaxLength(256).IsRequired();
            e.Property(x => x.Subject).HasMaxLength(NotificationTemplateText.MaxSubjectLength);
            e.Property(x => x.Body).HasMaxLength(NotificationTemplateText.MaxEmailBodyLength);
            e.Property(x => x.LastError).HasMaxLength(NotificationMessage.MaxErrorLength);
            e.Property(x => x.ProviderMessageId).HasMaxLength(100);
            e.HasOne<Shipment>().WithMany().HasForeignKey(x => x.ShipmentId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<NotificationAttempt>(e =>
        {
            e.ToTable("NotificationAttempts"); e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.MessageId, x.Number });
            e.Property(x => x.Error).HasMaxLength(NotificationMessage.MaxErrorLength);
            e.Property(x => x.ProviderMessageId).HasMaxLength(100);
            e.HasOne<NotificationMessage>().WithMany().HasForeignKey(x => x.MessageId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<NotificationOptOut>(e =>
        {
            e.ToTable("NotificationOptOuts"); e.HasKey(x => x.Id); e.Property(x => x.Id).ValueGeneratedNever();
            e.HasIndex(x => new { x.Channel, x.Address }).IsUnique();
            e.Property(x => x.Channel).HasConversion<string>().HasMaxLength(10);
            e.Property(x => x.Address).HasMaxLength(256).IsRequired();
            e.Property(x => x.Reason).HasMaxLength(200);
            e.Property(x => x.CreatedByUserId).HasMaxLength(UserId);
        });

        b.Entity<Shipment>().Property(x => x.DelayNotifiedUtc);
    }
}
