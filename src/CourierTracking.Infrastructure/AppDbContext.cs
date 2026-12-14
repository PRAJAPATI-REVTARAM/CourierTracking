using CourierTracking.Domain;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
namespace CourierTracking.Infrastructure;
public sealed class AppUser : IdentityUser
{
    public string DisplayName { get; set; } = "";
    public Guid? BranchId { get; set; }
    public Branch? Branch { get; set; }
    /// <summary>Portal colour scheme: light, dark or system (follow the device). Null until the user chooses.</summary>
    public string? ThemePreference { get; set; }
}
public sealed class Country
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Iso2Code { get; set; } = "";
    public bool IsActive { get; set; } = true;
    public ICollection<State> States { get; set; } = new List<State>();
}
public sealed class State
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid CountryId { get; set; }
    public string Name { get; set; } = "";
    public string Code { get; set; } = "";
    public bool IsActive { get; set; } = true;
    public Country Country { get; set; } = null!;
    public ICollection<City> Cities { get; set; } = new List<City>();
}
public sealed class City
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid StateId { get; set; }
    public string Name { get; set; } = "";
    public string? PostalCode { get; set; }
    public bool IsActive { get; set; } = true;
    public State State { get; set; } = null!;
}
public sealed class Branch
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public BranchType Type { get; set; } = BranchType.Branch;
    public string City { get; set; } = "";
    public Guid? CityId { get; set; }
    public string Address { get; set; } = "";
    public string? PostalCode { get; set; }
    public string? ContactNumber { get; set; }
    public string? OperatingHours { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? UpdatedUtc { get; set; }
    public ICollection<AppUser> Staff { get; set; } = new List<AppUser>();
}
public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : IdentityDbContext<AppUser>(options), IDataProtectionKeyContext
{
    /// <summary>ASP.NET Core Data Protection key ring (cookie, antiforgery and Blazor state keys), shared by every Web instance.</summary>
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();
    /// <summary>Central audit log (Phase 9).</summary>
    public DbSet<Auditing.AuditLog> AuditLogs => Set<Auditing.AuditLog>();
    public DbSet<Persistence.IdempotencyRecord> IdempotencyRecords => Set<Persistence.IdempotencyRecord>();
    public DbSet<Shipment> Shipments => Set<Shipment>();
    public DbSet<TrackingEvent> TrackingEvents => Set<TrackingEvent>();
    public DbSet<TrackingSequence> TrackingSequences => Set<TrackingSequence>();
    public DbSet<Branch> Branches => Set<Branch>();
    public DbSet<Country> Countries => Set<Country>();
    public DbSet<State> States => Set<State>();
    public DbSet<City> Cities => Set<City>();
    public DbSet<ShipmentAssignment> ShipmentAssignments => Set<ShipmentAssignment>();
    public DbSet<ProofOfDelivery> ProofsOfDelivery => Set<ProofOfDelivery>();
    public DbSet<DeliveryAttempt> DeliveryAttempts => Set<DeliveryAttempt>();
    public DbSet<PickupAttempt> PickupAttempts => Set<PickupAttempt>();
    public DbSet<DispatchManifest> DispatchManifests => Set<DispatchManifest>();
    public DbSet<DispatchManifestItem> DispatchManifestItems => Set<DispatchManifestItem>();
    public DbSet<ProofOfDeliveryFile> ProofOfDeliveryFiles => Set<ProofOfDeliveryFile>();
    public DbSet<DocumentSequence> DocumentSequences => Set<DocumentSequence>();
    // Phase 7: billing and notifications (mapped in Persistence/BillingNotificationModel.cs).
    public DbSet<RateCard> RateCards => Set<RateCard>();
    public DbSet<BillingSettings> BillingSettings => Set<BillingSettings>();
    public DbSet<ShipmentCharge> ShipmentCharges => Set<ShipmentCharge>();
    public DbSet<Invoice> Invoices => Set<Invoice>();
    public DbSet<InvoiceItem> InvoiceItems => Set<InvoiceItem>();
    public DbSet<InvoicePayment> InvoicePayments => Set<InvoicePayment>();
    public DbSet<CodCollection> CodCollections => Set<CodCollection>();
    public DbSet<NotificationTemplate> NotificationTemplates => Set<NotificationTemplate>();
    public DbSet<NotificationMessage> NotificationMessages => Set<NotificationMessage>();
    public DbSet<NotificationAttempt> NotificationAttempts => Set<NotificationAttempt>();
    public DbSet<NotificationOptOut> NotificationOptOuts => Set<NotificationOptOut>();
    // Phase 11: customer accounts (mapped in Persistence/CustomerModel.cs).
    public DbSet<Customer> Customers => Set<Customer>();
    public DbSet<CustomerAddress> CustomerAddresses => Set<CustomerAddress>();
    public DbSet<CustomerRate> CustomerRates => Set<CustomerRate>();
    public DbSet<CustomerActivity> CustomerActivities => Set<CustomerActivity>();
    /// <summary>
    /// All DateTime columns hold UTC. SQL Server datetime2 has no kind, so values are read back as DateTimeKind.Utc;
    /// they then serialise with a trailing "Z" and convert correctly to local time in clients.
    /// </summary>
    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        configurationBuilder.Properties<DateTime>().HaveConversion<UtcDateTimeConverter>();
        configurationBuilder.Properties<DateTime?>().HaveConversion<UtcDateTimeConverter>();
    }

    protected override void OnModelCreating(ModelBuilder b)
    {
        base.OnModelCreating(b);
        b.Entity<Country>(e => { e.HasKey(x => x.Id); e.HasIndex(x => x.Iso2Code).IsUnique(); e.Property(x => x.Name).HasMaxLength(120).IsRequired(); e.Property(x => x.Iso2Code).HasMaxLength(2).IsRequired(); });
        b.Entity<State>(e => { e.HasKey(x => x.Id); e.HasIndex(x => new { x.CountryId, x.Code }).IsUnique(); e.Property(x => x.Name).HasMaxLength(120).IsRequired(); e.Property(x => x.Code).HasMaxLength(10).IsRequired(); e.HasOne(x => x.Country).WithMany(x => x.States).HasForeignKey(x => x.CountryId).OnDelete(DeleteBehavior.Restrict); });
        b.Entity<City>(e => { e.HasKey(x => x.Id); e.HasIndex(x => new { x.StateId, x.Name }).IsUnique(); e.Property(x => x.Name).HasMaxLength(120).IsRequired(); e.Property(x => x.PostalCode).HasMaxLength(12); e.HasOne(x => x.State).WithMany(x => x.Cities).HasForeignKey(x => x.StateId).OnDelete(DeleteBehavior.Restrict); });
        b.Entity<Branch>(e =>
        {
            e.HasKey(x => x.Id); e.HasIndex(x => x.Code).IsUnique();
            e.Property(x => x.Code).HasMaxLength(20).IsRequired(); e.Property(x => x.Name).HasMaxLength(120).IsRequired();
            e.Property(x => x.City).HasMaxLength(300).IsRequired(); e.Property(x => x.Address).HasMaxLength(300);
            e.Property(x => x.Type).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.PostalCode).HasMaxLength(12); e.Property(x => x.ContactNumber).HasMaxLength(20); e.Property(x => x.OperatingHours).HasMaxLength(100);
        });
        b.Entity<Branch>().HasOne<City>().WithMany().HasForeignKey(x => x.CityId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<AppUser>().Property(x => x.ThemePreference).HasMaxLength(10).IsUnicode(false);
        b.Entity<AppUser>().HasOne(x => x.Branch).WithMany(x => x.Staff).HasForeignKey(x => x.BranchId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<Shipment>().HasOne<Branch>().WithMany().HasForeignKey(x => x.BranchId).OnDelete(DeleteBehavior.Restrict);

        b.Entity<Shipment>(e=>{
            e.HasKey(x=>x.Id); e.HasIndex(x=>x.TrackingNumber).IsUnique(); e.HasIndex(x=>x.BranchId);
            // Operations list (newest first) and dashboard filters.
            e.HasIndex(x=>x.BookedUtc).IncludeProperties(x=>new{x.BranchId,x.DestinationCity});
            e.HasIndex(x=>new{x.Status,x.ExpectedDeliveryDate});
            e.HasIndex(x=>x.DeliveredUtc).IncludeProperties(x=>new{x.BranchId,x.BookedUtc,x.ExpectedDeliveryDate});
            // Phase 9: open (non-terminal) shipments only. Usually a small fraction of the table, it serves the delayed
            // count and list (already in expected-date order), COD still to collect, open work per staff and per branch.
            e.HasIndex(x=>new{x.ExpectedDeliveryDate,x.BookedUtc},"IX_Shipments_Open")
                .HasFilter("[Status] <> N'Delivered' AND [Status] <> N'Cancelled' AND [Status] <> N'Returned'")
                .IncludeProperties(x=>new{x.Status,x.BranchId,x.HandlingBranchId,x.PaymentMode,x.CodAmount});
            e.Property(x=>x.TrackingNumber).HasMaxLength(32);
            e.Ignore(x=>x.SenderName); e.Ignore(x=>x.ReceiverName);
            // Sender/receiver are value objects stored in the Shipments row. Name columns keep their original names
            // (SenderName/ReceiverName), so existing data and queries continue to work.
            e.ComplexProperty(x=>x.Sender, c=>MapContact(c,"Sender"));
            e.ComplexProperty(x=>x.Receiver, c=>MapContact(c,"Receiver"));
            e.ComplexProperty(x=>x.Package, c=>
            {
                c.Property(p=>p.Type).HasColumnName("PackageType").HasConversion<string>().HasMaxLength(20);
                c.Property(p=>p.Description).HasColumnName("PackageDescription").HasMaxLength(250);
                c.Property(p=>p.Count).HasColumnName("PackageCount");
                c.Property(p=>p.ActualWeightKg).HasColumnName("ActualWeightKg").HasPrecision(10,3);
                c.Property(p=>p.LengthCm).HasColumnName("LengthCm").HasPrecision(8,2);
                c.Property(p=>p.WidthCm).HasColumnName("WidthCm").HasPrecision(8,2);
                c.Property(p=>p.HeightCm).HasColumnName("HeightCm").HasPrecision(8,2);
                c.Property(p=>p.VolumetricWeightKg).HasColumnName("VolumetricWeightKg").HasPrecision(10,3);
                c.Property(p=>p.ChargeableWeightKg).HasColumnName("ChargeableWeightKg").HasPrecision(10,3);
                c.Property(p=>p.DeclaredValue).HasColumnName("DeclaredValue").HasPrecision(18,2);
                c.Property(p=>p.IsFragile).HasColumnName("IsFragile");
                c.Property(p=>p.SpecialInstructions).HasColumnName("SpecialInstructions").HasMaxLength(500);
            });
            e.Property(x=>x.ShipmentType).HasConversion<string>().HasMaxLength(20);
            e.Property(x=>x.ServiceType).HasConversion<string>().HasMaxLength(20);
            e.Property(x=>x.TransportMode).HasConversion<string>().HasMaxLength(20);
            e.Property(x=>x.PaymentMode).HasConversion<string>().HasMaxLength(20);
            e.Property(x=>x.CodAmount).HasPrecision(18,2);
            e.Property(x=>x.ReferenceNumber).HasMaxLength(50); e.HasIndex(x=>x.ReferenceNumber).HasFilter("[ReferenceNumber] IS NOT NULL");
            e.Property(x=>x.CancellationReason).HasMaxLength(Shipment.MaxCancellationReasonLength);
            e.Property(x=>x.CreatedByUserId).HasMaxLength(450);
            e.Property(x=>x.OriginCity).HasMaxLength(300);e.Property(x=>x.DestinationCity).HasMaxLength(300);
            e.HasOne<City>().WithMany().HasForeignKey(x=>x.OriginCityId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<City>().WithMany().HasForeignKey(x=>x.DestinationCityId).OnDelete(DeleteBehavior.Restrict);
            e.Property(x=>x.Status).HasConversion<string>().HasMaxLength(32);e.Property(x=>x.RowVersion).IsRowVersion();
            e.HasMany(x=>x.Events).WithOne(x=>x.Shipment).HasForeignKey(x=>x.ShipmentId).OnDelete(DeleteBehavior.Restrict);

            // Phase 6: custody, exceptions and returns.
            e.HasOne<Branch>().WithMany().HasForeignKey(x=>x.HandlingBranchId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x=>new{x.HandlingBranchId,x.Status});
            e.Property(x=>x.HeldFromStatus).HasConversion<string>().HasMaxLength(32);
            e.Property(x=>x.ReturnReason).HasConversion<string>().HasMaxLength(32);
            e.Property(x=>x.ReturnReceivedBy).HasMaxLength(Shipment.MaxPersonNameLength);
            e.Ignore(x=>x.OpenAttempt); e.Ignore(x=>x.FailedDeliveryAttempts);
            e.HasMany(x=>x.DeliveryAttempts).WithOne().HasForeignKey(x=>x.ShipmentId).OnDelete(DeleteBehavior.Restrict);
            e.HasMany(x=>x.PickupAttempts).WithOne().HasForeignKey(x=>x.ShipmentId).OnDelete(DeleteBehavior.Restrict);
        });
        // TrackingEvent.Id is assigned in the domain (Guid.NewGuid()). Events are added through the
        // Shipment.Events navigation, and since EF Core 3.0 DetectChanges treats a newly discovered entity
        // with a *generated* key already set as existing — so it issued an UPDATE that affected 0 rows and
        // surfaced as DbUpdateConcurrencyException on pickup/dispatch/delivery. The key is application-
        // assigned, so declare it as such: new events are INSERTed. No schema change (no DB default exists).
        b.Entity<TrackingEvent>(e=>{e.HasKey(x=>x.Id);e.Property(x=>x.Id).ValueGeneratedNever();e.Property(x=>x.Status).HasConversion<string>().HasMaxLength(32);e.Property(x=>x.Location).HasMaxLength(120);e.Property(x=>x.Description).HasMaxLength(350);e.HasIndex(x=>new{x.ShipmentId,x.OccurredUtc});e.HasIndex(x=>x.OccurredUtc).IncludeProperties(x=>x.Status);
            // Phase 6: who recorded the event and at which branch (staff audit trail; never public).
            e.Property(x=>x.RecordedByUserId).HasMaxLength(450);
            e.HasOne<Branch>().WithMany().HasForeignKey(x=>x.BranchId).OnDelete(DeleteBehavior.Restrict);});

        // ---------------------------------------------------------------- Phase 6: delivery operations
        // All keys below are assigned in the domain (Guid.NewGuid()), so they are declared ValueGeneratedNever: rows
        // discovered through navigations are then INSERTed rather than treated as existing (see TrackingEvent above).
        b.Entity<PickupAttempt>(e=>{
            e.ToTable("PickupAttempts"); e.HasKey(x=>x.Id); e.Property(x=>x.Id).ValueGeneratedNever();
            e.HasIndex(x=>new{x.ShipmentId,x.Number}).IsUnique();
            e.Property(x=>x.Outcome).HasConversion<string>().HasMaxLength(16);
            e.Property(x=>x.FailureReason).HasConversion<string>().HasMaxLength(32);
            e.Property(x=>x.Note).HasMaxLength(Shipment.MaxNoteLength);
            e.Property(x=>x.StaffUserId).HasMaxLength(450);
            e.HasOne<AppUser>().WithMany().HasForeignKey(x=>x.StaffUserId).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<DeliveryAttempt>(e=>{
            e.ToTable("DeliveryAttempts"); e.HasKey(x=>x.Id); e.Property(x=>x.Id).ValueGeneratedNever();
            e.HasIndex(x=>new{x.ShipmentId,x.Number}).IsUnique();
            // At most one open attempt per shipment, guaranteed by SQL Server as well as the domain.
            e.HasIndex(x=>x.ShipmentId).IsUnique().HasFilter("[Outcome] = 'Pending'").HasDatabaseName("UX_DeliveryAttempts_OpenPerShipment");
            e.HasIndex(x=>new{x.AgentUserId,x.StartedUtc}); // run sheets
            e.Property(x=>x.Outcome).HasConversion<string>().HasMaxLength(16);
            e.Property(x=>x.FailureReason).HasConversion<string>().HasMaxLength(32);
            e.Property(x=>x.Note).HasMaxLength(Shipment.MaxNoteLength);
            e.Property(x=>x.AgentUserId).HasMaxLength(450);
            e.Property(x=>x.OtpHash).HasMaxLength(128).IsUnicode(false);
            e.Ignore(x=>x.OtpIssued);
            e.HasOne<AppUser>().WithMany().HasForeignKey(x=>x.AgentUserId).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<DispatchManifest>(e=>{
            e.ToTable("DispatchManifests"); e.HasKey(x=>x.Id); e.Property(x=>x.Id).ValueGeneratedNever();
            e.HasIndex(x=>x.Number).IsUnique();
            e.HasIndex(x=>new{x.OriginBranchId,x.Status}); e.HasIndex(x=>new{x.DestinationBranchId,x.Status});
            e.Property(x=>x.Number).HasMaxLength(30).IsRequired();
            e.Property(x=>x.Status).HasConversion<string>().HasMaxLength(16);
            e.Property(x=>x.VehicleNumber).HasMaxLength(20); e.Property(x=>x.DriverName).HasMaxLength(120);
            e.Property(x=>x.Notes).HasMaxLength(DispatchManifest.MaxNotesLength);
            e.Property(x=>x.CreatedByUserId).HasMaxLength(450).IsRequired();
            e.Property(x=>x.DispatchedByUserId).HasMaxLength(450); e.Property(x=>x.ClosedByUserId).HasMaxLength(450);
            e.Property(x=>x.RowVersion).IsRowVersion();
            e.HasOne<Branch>().WithMany().HasForeignKey(x=>x.OriginBranchId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Branch>().WithMany().HasForeignKey(x=>x.DestinationBranchId).OnDelete(DeleteBehavior.Restrict);
            // Items are part of the manifest: removing one from an open manifest deletes its row. Manifests themselves are never deleted.
            e.HasMany(x=>x.Items).WithOne().HasForeignKey(x=>x.ManifestId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<DispatchManifestItem>(e=>{
            e.ToTable("DispatchManifestItems"); e.HasKey(x=>x.Id); e.Property(x=>x.Id).ValueGeneratedNever();
            e.HasIndex(x=>new{x.ManifestId,x.ShipmentId}).IsUnique();
            // A shipment can be loaded on only one open or moving manifest at a time.
            e.HasIndex(x=>x.ShipmentId).IsUnique().HasFilter("[Status] = 'Loaded'").HasDatabaseName("UX_DispatchManifestItems_LoadedShipment");
            e.Property(x=>x.Status).HasConversion<string>().HasMaxLength(16);
            e.Property(x=>x.ReceivedByUserId).HasMaxLength(450);
            e.HasOne<Shipment>().WithMany().HasForeignKey(x=>x.ShipmentId).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<ProofOfDeliveryFile>(e=>{
            e.ToTable("ProofOfDeliveryFiles"); e.HasKey(x=>x.Id); e.Property(x=>x.Id).ValueGeneratedNever();
            e.HasIndex(x=>x.StorageKey).IsUnique();
            e.HasIndex(x=>new{x.ShipmentId,x.ProofOfDeliveryId});
            e.HasIndex(x=>x.UploadedUtc).HasFilter("[ProofOfDeliveryId] IS NULL").HasDatabaseName("IX_ProofOfDeliveryFiles_Staged");
            e.Property(x=>x.Kind).HasMaxLength(16).IsRequired();
            e.Property(x=>x.StorageKey).HasMaxLength(200).IsUnicode(false).IsRequired();
            e.Property(x=>x.ContentType).HasMaxLength(50).IsUnicode(false).IsRequired();
            e.Property(x=>x.UploadedByUserId).HasMaxLength(450).IsRequired();
            e.HasOne<Shipment>().WithMany().HasForeignKey(x=>x.ShipmentId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<AppUser>().WithMany().HasForeignKey(x=>x.UploadedByUserId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(x=>x.ProofOfDelivery).WithMany(x=>x.Files).HasForeignKey(x=>x.ProofOfDeliveryId).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<DocumentSequence>(e=>{e.HasKey(x=>x.Key);e.Property(x=>x.Key).HasMaxLength(40).IsUnicode(false).ValueGeneratedNever();});
        // The calendar year is a natural key supplied by the application. Without ValueGeneratedNever the
        // int key becomes an IDENTITY column and inserting the first counter of a year fails (SQL error 544).
        b.Entity<TrackingSequence>(e=>{e.HasKey(x=>x.Year);e.Property(x=>x.Year).ValueGeneratedNever();});
        b.Entity<ShipmentAssignment>(e=>{
            e.HasKey(x=>x.Id); e.HasIndex(x=>x.ShipmentId).IsUnique();
            e.HasOne(x=>x.Shipment).WithOne().HasForeignKey<ShipmentAssignment>(x=>x.ShipmentId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(x=>x.PickupStaff).WithMany().HasForeignKey(x=>x.PickupStaffId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(x=>x.DeliveryAgent).WithMany().HasForeignKey(x=>x.DeliveryAgentId).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<ProofOfDelivery>(e=>{
            e.HasKey(x=>x.Id); e.HasIndex(x=>x.ShipmentId).IsUnique();
            e.Property(x=>x.RecipientName).HasMaxLength(160).IsRequired();
            e.Property(x=>x.DeliveryNotes).HasMaxLength(1000); e.Property(x=>x.ProofStorageKey).HasMaxLength(500);
            e.Property(x=>x.Relationship).HasMaxLength(20); e.Property(x=>x.CodCollected).HasPrecision(18,2);
            e.HasOne(x=>x.Shipment).WithOne().HasForeignKey<ProofOfDelivery>(x=>x.ShipmentId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(x=>x.RecordedBy).WithMany().HasForeignKey(x=>x.RecordedByUserId).OnDelete(DeleteBehavior.Restrict);
        });

        Persistence.BillingNotificationModel.Configure(b);
        Persistence.CustomerModel.Configure(b);
        Identity.ApiRefreshToken.Configure(b);
        Auditing.AuditLog.Configure(b);
        Persistence.IdempotencyRecord.Configure(b);
        b.Entity<DataProtectionKey>(e => { e.ToTable("DataProtectionKeys"); e.Property(x => x.FriendlyName).HasMaxLength(200); });
    }
    private static void MapContact(ComplexPropertyBuilder<ContactDetails> c, string prefix)
    {
        c.Property(p=>p.Name).HasColumnName(prefix+"Name").HasMaxLength(160).IsRequired();
        c.Property(p=>p.Company).HasColumnName(prefix+"Company").HasMaxLength(160);
        c.Property(p=>p.Mobile).HasColumnName(prefix+"Mobile").HasMaxLength(20).IsRequired();
        c.Property(p=>p.Email).HasColumnName(prefix+"Email").HasMaxLength(256);
        c.Property(p=>p.AddressLine1).HasColumnName(prefix+"AddressLine1").HasMaxLength(200).IsRequired();
        c.Property(p=>p.AddressLine2).HasColumnName(prefix+"AddressLine2").HasMaxLength(200);
        c.Property(p=>p.PostalCode).HasColumnName(prefix+"PostalCode").HasMaxLength(12).IsRequired();
    }
}
internal sealed class UtcDateTimeConverter() : Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTime, DateTime>(
    v => v.Kind == DateTimeKind.Local ? v.ToUniversalTime() : v,
    v => DateTime.SpecifyKind(v, DateTimeKind.Utc));
public sealed class TrackingSequence { public int Year {get;set;} public long LastValue {get;set;} }
