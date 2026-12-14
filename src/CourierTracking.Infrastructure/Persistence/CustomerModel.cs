using CourierTracking.Domain;
using Microsoft.EntityFrameworkCore;

namespace CourierTracking.Infrastructure.Persistence;

/// <summary>
/// Phase 11 mappings: customer accounts, their addresses, contract rates and activity, and the links from shipments,
/// charges and invoices. Every link is nullable (older records have none) and nothing is cascade-deleted except an
/// account's own addresses and rates; accounts with history are closed, never deleted.
/// </summary>
internal static class CustomerModel
{
    private const int UserId = 450;

    public static void Configure(ModelBuilder b)
    {
        b.Entity<Customer>(e =>
        {
            e.ToTable("Customers"); e.HasKey(x => x.Id); e.Property(x => x.Id).ValueGeneratedNever();
            e.HasIndex(x => x.Code).IsUnique();
            // Search and duplicate checks: by mobile, by GSTIN (unique when present), by name.
            e.HasIndex(x => x.Mobile);
            e.HasIndex(x => x.TaxId).IsUnique().HasFilter("[TaxId] IS NOT NULL");
            e.HasIndex(x => new { x.HomeBranchId, x.Status, x.Name });
            e.Property(x => x.Code).HasMaxLength(20).IsUnicode(false).IsRequired();
            e.Property(x => x.Type).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.Name).HasMaxLength(CustomerProfile.MaxNameLength).IsRequired();
            e.Property(x => x.ContactPerson).HasMaxLength(CustomerProfile.MaxContactLength);
            e.Property(x => x.Mobile).HasMaxLength(20).IsUnicode(false).IsRequired();
            e.Property(x => x.Email).HasMaxLength(CustomerProfile.MaxEmailLength);
            e.Property(x => x.TaxId).HasMaxLength(15).IsUnicode(false);
            e.Property(x => x.Notes).HasMaxLength(CustomerProfile.MaxNotesLength);
            e.Property(x => x.StatusReason).HasMaxLength(Customer.MaxReasonLength);
            e.Property(x => x.CreditLimit).HasPrecision(18, 2);
            e.Property(x => x.FreightDiscountPercent).HasPrecision(5, 2);
            e.Property(x => x.CreatedByUserId).HasMaxLength(UserId);
            e.Property(x => x.RowVersion).IsRowVersion();
            e.Ignore(x => x.OnCredit); e.Ignore(x => x.DefaultAddress);
            e.HasOne<Branch>().WithMany().HasForeignKey(x => x.HomeBranchId).OnDelete(DeleteBehavior.Restrict);
            e.HasMany(x => x.Addresses).WithOne().HasForeignKey(x => x.CustomerId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.Rates).WithOne().HasForeignKey(x => x.CustomerId).OnDelete(DeleteBehavior.Cascade);
            e.ToTable(t =>
            {
                t.HasCheckConstraint("CK_Customers_CreditLimit", "[CreditLimit] >= 0");
                t.HasCheckConstraint("CK_Customers_Discount", "[FreightDiscountPercent] >= 0 AND [FreightDiscountPercent] <= 50");
            });
        });

        b.Entity<CustomerAddress>(e =>
        {
            e.ToTable("CustomerAddresses"); e.HasKey(x => x.Id); e.Property(x => x.Id).ValueGeneratedNever();
            e.HasIndex(x => x.CustomerId);
            e.Property(x => x.Label).HasMaxLength(CustomerAddress.MaxLabelLength).IsRequired();
            e.Property(x => x.ContactName).HasMaxLength(CustomerProfile.MaxContactLength);
            e.Property(x => x.Mobile).HasMaxLength(20).IsUnicode(false);
            e.Property(x => x.AddressLine1).HasMaxLength(200).IsRequired();
            e.Property(x => x.AddressLine2).HasMaxLength(200);
            e.Property(x => x.City).HasMaxLength(120).IsRequired();
            e.Property(x => x.StateName).HasMaxLength(120);
            e.Property(x => x.PostalCode).HasMaxLength(12).IsRequired();
            e.HasOne<City>().WithMany().HasForeignKey(x => x.CityId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<CustomerRate>(e =>
        {
            e.ToTable("CustomerRates"); e.HasKey(x => x.Id); e.Property(x => x.Id).ValueGeneratedNever();
            e.HasIndex(x => new { x.CustomerId, x.ServiceType, x.Zone }).IsUnique();
            e.Property(x => x.ServiceType).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.Zone).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.BaseWeightKg).HasPrecision(10, 3); e.Property(x => x.AdditionalWeightStepKg).HasPrecision(10, 3);
            e.Property(x => x.BasePrice).HasPrecision(18, 2); e.Property(x => x.AdditionalStepPrice).HasPrecision(18, 2); e.Property(x => x.MinimumCharge).HasPrecision(18, 2);
            e.Property(x => x.UpdatedByUserId).HasMaxLength(UserId);
            e.Property(x => x.RowVersion).IsRowVersion();
        });

        b.Entity<CustomerActivity>(e =>
        {
            e.ToTable("CustomerActivities"); e.HasKey(x => x.Id); e.Property(x => x.Id).ValueGeneratedNever();
            e.HasIndex(x => new { x.CustomerId, x.OccurredUtc });
            e.Property(x => x.Kind).HasConversion<string>().HasMaxLength(24);
            e.Property(x => x.Summary).HasMaxLength(CustomerActivity.MaxSummaryLength).IsRequired();
            e.Property(x => x.UserId).HasMaxLength(UserId);
            e.HasOne<Customer>().WithMany().HasForeignKey(x => x.CustomerId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<Shipment>(e =>
        {
            e.HasOne<Customer>().WithMany().HasForeignKey(x => x.CustomerId).OnDelete(DeleteBehavior.Restrict);
            // A customer's shipment history, newest first.
            e.HasIndex(x => new { x.CustomerId, x.BookedUtc }).HasFilter("[CustomerId] IS NOT NULL");
        });
        b.Entity<ShipmentCharge>(e =>
        {
            e.HasOne<CustomerRate>().WithMany().HasForeignKey(x => x.CustomerRateId).OnDelete(DeleteBehavior.Restrict);
            e.Property(x => x.FreightDiscountPercent).HasPrecision(5, 2);
        });
        b.Entity<Invoice>(e =>
        {
            e.HasOne<Customer>().WithMany().HasForeignKey(x => x.CustomerId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => new { x.CustomerId, x.Status }).HasFilter("[CustomerId] IS NOT NULL");
        });
    }
}
