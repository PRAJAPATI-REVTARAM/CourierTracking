using Microsoft.AspNetCore.Identity;
using CourierTracking.Application.Common;
using CourierTracking.Application.Features.Operations;
using CourierTracking.Application.Features.Organization;
using CourierTracking.Application.Features.Shipments;
using CourierTracking.Application.Features.Tracking;
using CourierTracking.Contracts.Api;
using CourierTracking.Infrastructure.Queries;
using FluentValidation;
using Microsoft.Extensions.Options;
using CourierTracking.Domain;
using CourierTracking.Infrastructure.Persistence;
using CourierTracking.Infrastructure.Delivery;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
namespace CourierTracking.Infrastructure;
public static class InfrastructureRegistration
{
    public static IServiceCollection AddCourierDatabase(this IServiceCollection services,IConfiguration config)
    {
        var connection=config.GetConnectionString("CourierDb") ?? throw new InvalidOperationException("Missing CourierDb connection string");
        // Phase 9 central audit log: every host writes audit rows with its changes. Hosts replace the actor accessor
        // with one that reads the signed-in user from the request; background work is recorded as "system".
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<Auditing.IAuditActorAccessor, Auditing.SystemAuditActorAccessor>();
        services.TryAddSingleton<Auditing.AuditSaveChangesInterceptor>();
        services.TryAddScoped<Auditing.AuditTrail>();
        services.AddDbContextFactory<AppDbContext>((sp,o)=>
        {
            o.UseSqlServer(connection);
            o.AddInterceptors(sp.GetRequiredService<Auditing.AuditSaveChangesInterceptor>());
            // Phase 7 transactional outbox: present only in hosts that call AddBillingAndNotifications (the API).
            if(sp.GetService<Notifications.NotificationOutboxInterceptor>() is { } outbox) o.AddInterceptors(outbox);
        });
        // Hosts with real-time support (the API) replace this with a SignalR notifier.
        services.TryAddScoped<ITrackingUpdateNotifier, NullTrackingUpdateNotifier>();
        return services;
    }

    /// <summary>Two-step verification (Phase 9). Call after AddIdentity/AddIdentityCore.</summary>
    public static IServiceCollection AddCourierMfa(this IServiceCollection services, IConfiguration config)
    {
        services.AddOptions<Identity.MfaOptions>().Bind(config.GetSection(Identity.MfaOptions.SectionName));
        services.TryAddScoped<Identity.MfaService>();
        return services;
    }

    /// <summary>Health checks: /health/ready includes a database connection check (tag "ready"); liveness runs none.</summary>
    public static IServiceCollection AddCourierHealthChecks(this IServiceCollection services)
    {
        services.AddHealthChecks().AddDbContextCheck<AppDbContext>("database", tags: ["ready"]);
        return services;
    }

    /// <summary>Registers the anonymous tracking use case, its SQL Server reader, cache and throttling.</summary>
    public static IServiceCollection AddPublicTracking(this IServiceCollection services, IConfiguration config)
    {
        services.AddOptions<PublicTrackingOptions>()
            .Bind(config.GetSection(PublicTrackingOptions.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.AddMemoryCache();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<OperationsClock>(); // "running late" uses the business date
        services.TryAddSingleton<TrackingLookupThrottle>();
        services.TryAddScoped<IPublicTrackingReader, PublicTrackingReader>();
        services.TryAddScoped<PublicTrackingService>();
        return services;
    }
}
public static class OperationsPortalRegistration
{
    /// <summary>Operations portal services: business clock, configurable shipment rules, validators, queries and the shipment writer.</summary>
    public static IServiceCollection AddOperationsPortal(this IServiceCollection services, IConfiguration config)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddOptions<OperationsOptions>()
            .Bind(config.GetSection(OperationsOptions.SectionName))
            .ValidateDataAnnotations()
            .Validate(o => TimeZoneInfo.TryFindSystemTimeZoneById(o.TimeZone, out _), "Operations:TimeZone is not a known time zone id.")
            .ValidateOnStart();
        services.AddOptions<ShipmentRulesOptions>().Bind(config.GetSection(ShipmentRulesOptions.SectionName)).ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<ShipmentRulesOptions>, ShipmentRulesOptionsValidator>());
        services.TryAddSingleton<OperationsClock>();
        services.TryAddScoped<Auditing.AuditQueries>();
        services.TryAddSingleton<ShipmentPolicy>();
        services.AddOptions<TrackingNumberOptions>().Bind(config.GetSection(TrackingNumberOptions.SectionName)).ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<TrackingNumberOptions>, TrackingNumberOptionsValidator>());

        // Validators are stateless, so one instance serves all requests.
        services.TryAddSingleton<IValidator<ShipmentFormRequest>, ShipmentFormValidator>();
        services.TryAddSingleton<IValidator<CreateBranchRequest>, CreateBranchValidator>();
        services.TryAddSingleton<IValidator<UpdateBranchRequest>, UpdateBranchValidator>();
        services.TryAddSingleton<IValidator<CreateStaffRequest>, CreateStaffValidator>();
        services.TryAddSingleton<IValidator<UpdateStaffRequest>, UpdateStaffValidator>();

        services.TryAddScoped<Billing.PricingService>(); // bookings are priced as they are written
        services.TryAddScoped<ShipmentWriter>();
        services.TryAddScoped<Customers.CustomerService>(); // Phase 11: customer accounts
        services.TryAddScoped<Customers.CustomerQueries>();
        services.TryAddScoped<ShipmentQueries>();
        services.TryAddScoped<DashboardQueries>();
        services.TryAddScoped<TrendQueries>();
        services.TryAddScoped<AlertQueries>();
        services.TryAddScoped<OrganizationQueries>();
        // Phase 10 reports: one service for the §13 reports, one writer per export format.
        services.TryAddScoped<Reports.ReportService>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<Application.Features.Reports.IReportFileWriter, Application.Features.Reports.CsvReportWriter>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<Application.Features.Reports.IReportFileWriter, Reports.XlsxReportWriter>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<Application.Features.Reports.IReportFileWriter, Reports.PdfReportWriter>());
        return services;
    }
}
/// <summary>Booking, editing, cancelling and assigning shipments. Pickup-to-delivery operations live in <see cref="Delivery.ShipmentOperations"/>.</summary>
public sealed class ShipmentWriter(AppDbContext db, Microsoft.AspNetCore.Identity.UserManager<AppUser> users, ITrackingUpdateNotifier trackingNotifier, Billing.PricingService pricing, IOptions<TrackingNumberOptions> trackingNumbers, ILogger<ShipmentWriter> log)
{

    /// <summary>
    /// Pushes a public tracking update after a committed change. Runs after the commit and with
    /// <see cref="CancellationToken.None"/>, so a push failure can never undo or fail the shipment operation.
    /// </summary>
    private async Task NotifyTrackingAsync(string trackingNumber)
    {
        try { await trackingNotifier.ShipmentUpdatedAsync(trackingNumber, CancellationToken.None); }
        catch (Exception ex) { log.LogWarning(ex, "Live tracking notification failed for {TrackingNumber}", trackingNumber); }
    }

    /// <summary>Allocates the next tracking number for the current year and books the shipment in one transaction.</summary>
    public Task<Shipment> BookAsync(ShipmentDetailsInput details,Guid? branchId,string? createdByUserId,CancellationToken ct=default)
        => BookAsync(details,branchId,createdByUserId,null,ct);

    /// <summary>
    /// Books a shipment, optionally for a customer account. The account must be active; its contract rates or discount price the
    /// booking; and an account on credit must stay within its limit (to-pay bookings are paid by the receiver and are not checked).
    /// </summary>
    public async Task<Shipment> BookAsync(ShipmentDetailsInput details,Guid? branchId,string? createdByUserId,Guid? customerId,CancellationToken ct=default)
    {
        // Serializable transaction prevents duplicate annual sequence allocation under concurrent requests.
        await using var tx=await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable,ct);
        int year=DateTime.UtcNow.Year;
        // UPDLOCK makes concurrent bookings queue on the counter row (or its key range, for the first booking
        // of a year) instead of all taking shared locks and then deadlocking when each tries to update it.
        var seq=await db.TrackingSequences
            .FromSqlInterpolated($"SELECT [Year], [LastValue] FROM dbo.TrackingSequences WITH (UPDLOCK, HOLDLOCK) WHERE [Year] = {year}")
            .SingleOrDefaultAsync(ct);
        if(seq is null){seq=new TrackingSequence{Year=year};db.TrackingSequences.Add(seq);}
        seq.LastValue++;
        var number=trackingNumbers.Value.Format(year,seq.LastValue);
        var shipment=Shipment.Book(number,details,branchId,createdByUserId);
        var customer=customerId is Guid cid ? await db.Customers.SingleOrDefaultAsync(c=>c.Id==cid,ct) ?? throw new KeyNotFoundException("Customer not found.") : null;
        customer?.EnsureCanBook();
        shipment.LinkCustomer(customer?.Id);
        db.Shipments.Add(shipment);
        // Phase 7: price the booking from the rate cards in the same transaction (left unpriced when no card applies).
        // Phase 11: a customer's contract rate or discount takes part in the price.
        var charge=await pricing.ApplyAsync(shipment,ct);
        if(customer is not null)
            await Customers.CustomerService.EnsureCanBookAsync(db,customer,shipment.PaymentMode,charge?.Total ?? 0m,shipment.Id,ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        CourierTracking.Application.Common.CourierMetrics.ShipmentBooked();
        return shipment;
    }

    /// <summary>
    /// Edits booking details. <paramref name="rowVersion"/> (base64, as returned by the details endpoint) makes the
    /// update fail with <see cref="ConcurrencyConflictException"/> if someone else changed the shipment since it was read.
    /// </summary>
    /// <param name="customerId">Null keeps the current customer; <see cref="Guid.Empty"/> removes it; any other value links that customer.</param>
    public async Task<Shipment> UpdateDetailsAsync(Guid shipmentId,ShipmentDetailsInput details,string? rowVersion,IReadOnlySet<ShipmentStatus> editableStatuses,CancellationToken ct=default,Guid? customerId=null)
    {
        db.ChangeTracker.Clear();
        var shipment=await db.Shipments.SingleOrDefaultAsync(x=>x.Id==shipmentId,ct) ?? throw new KeyNotFoundException("Shipment not found.");
        ApplyExpectedRowVersion(shipment,rowVersion);
        var newCustomerId=customerId is null ? shipment.CustomerId : customerId==Guid.Empty ? null : customerId;
        var customerChanged=newCustomerId!=shipment.CustomerId;
        // Reprice only when something the price depends on changed (the customer included); invoiced charges refuse such changes.
        var repriced=Billing.PricingService.PriceInputsChanged(shipment,details) || customerChanged;
        var before=await db.ShipmentCharges.Where(c=>c.ShipmentId==shipmentId).Select(c=>(decimal?)c.Total).SingleOrDefaultAsync(ct) ?? 0m;
        var modeBefore=shipment.PaymentMode;
        shipment.UpdateDetails(details,editableStatuses);
        Customer? customer=null;
        if(customerChanged)
        {
            if(newCustomerId is Guid cid)
            {
                customer=await db.Customers.SingleOrDefaultAsync(c=>c.Id==cid,ct) ?? throw new KeyNotFoundException("Customer not found.");
                customer.EnsureCanBook();
            }
            shipment.LinkCustomer(newCustomerId);
        }
        if(repriced)
        {
            var charge=await pricing.ApplyAsync(shipment,ct);
            // A new customer, or a dearer booking for the same one, must fit the account's credit; lowering the price never blocks an edit.
            var after=charge?.Total ?? 0m;
            if(shipment.CustomerId is Guid linked && (customerChanged || after>before || (modeBefore==PaymentMode.ToPay && shipment.PaymentMode!=PaymentMode.ToPay)))
            {
                customer??=await db.Customers.SingleAsync(c=>c.Id==linked,ct);
                await Customers.CustomerService.EnsureCanBookAsync(db,customer,shipment.PaymentMode,after,shipment.Id,ct);
            }
        }
        await SaveOrConflictAsync("The shipment was changed by someone else after you opened it. Reload it, check the latest details and make your change again.",ct);
        await NotifyTrackingAsync(shipment.TrackingNumber);
        return shipment;
    }

    /// <summary>Cancels a shipment, keeping its full tracking history.</summary>
    public async Task<Shipment> CancelAsync(Guid shipmentId,string reason,string? rowVersion,IReadOnlySet<ShipmentStatus> cancellableStatuses,EventActor? actor=null,CancellationToken ct=default)
    {
        db.ChangeTracker.Clear();
        var shipment=await db.Shipments.SingleOrDefaultAsync(x=>x.Id==shipmentId,ct) ?? throw new KeyNotFoundException("Shipment not found.");
        ApplyExpectedRowVersion(shipment,rowVersion);
        await ShipmentOperations.EnsureNotOnManifestAsync(db,shipment,ct);
        var invoice=await db.ShipmentCharges.Where(c=>c.ShipmentId==shipmentId&&c.InvoiceId!=null)
            .Join(db.Invoices,c=>c.InvoiceId,i=>i.Id,(c,i)=>i.Number).FirstOrDefaultAsync(ct);
        if(invoice is not null) throw new BusinessRuleException($"This shipment is on invoice {invoice}. Void the invoice before cancelling the shipment.");
        var location=await db.Branches.Where(b=>b.Id==shipment.HandlingBranchId).Select(b=>b.City).SingleOrDefaultAsync(ct) ?? shipment.OriginCity;
        shipment.Cancel(reason,location,cancellableStatuses,actor);
        await SaveOrConflictAsync("The shipment changed while you were cancelling it. Reload it and check its latest status.",ct);
        await NotifyTrackingAsync(shipment.TrackingNumber);
        return shipment;
    }

    private void ApplyExpectedRowVersion(Shipment shipment,string? rowVersion)
    {
        if(string.IsNullOrWhiteSpace(rowVersion)) return;
        byte[] expected;
        try { expected=Convert.FromBase64String(rowVersion); }
        catch(FormatException) { throw new DomainValidationException("The shipment version is not valid. Reload the shipment and try again."); }
        db.Entry(shipment).Property(x=>x.RowVersion).OriginalValue=expected;
    }

    private async Task SaveOrConflictAsync(string message,CancellationToken ct)
    {
        try { await db.SaveChangesAsync(ct); }
        catch(DbUpdateConcurrencyException) { throw new ConcurrencyConflictException(message); }
    }

    /// <summary>
    /// Sets pickup staff (booking branch), delivery agent (branch holding the shipment) and the pickup time. Giving a booking
    /// pickup staff and a time marks it Pickup scheduled (or reschedules it).
    /// </summary>
    public async Task AssignOperationsAsync(Guid shipmentId, string? pickupStaffId, string? deliveryAgentId, DateTime? pickupScheduledUtc, EventActor? actor = null, CancellationToken ct=default)
    {
        db.ChangeTracker.Clear();
        var shipment=await db.Shipments.SingleOrDefaultAsync(x=>x.Id==shipmentId,ct) ?? throw new KeyNotFoundException("Shipment not found.");
        if ((pickupStaffId is not null || deliveryAgentId is not null) && shipment.BranchId is null)
            throw new BusinessRuleException("Assign the shipment to an active branch before assigning pickup staff or delivery agent.");
        var assignment=await db.ShipmentAssignments.SingleOrDefaultAsync(x=>x.ShipmentId==shipmentId,ct);
        if(pickupStaffId is not null && pickupStaffId!=assignment?.PickupStaffId)
            await AssigneeRules.EnsureAsync(users,pickupStaffId,[StaffRoles.Staff,StaffRoles.BranchManager],shipment.BranchId,"pickup staff",ct);
        if(deliveryAgentId is not null && deliveryAgentId!=assignment?.DeliveryAgentId)
            await AssigneeRules.EnsureAsync(users,deliveryAgentId,[StaffRoles.DeliveryAgent],shipment.HandlingBranchId,"delivery agent",ct);
        if(shipment.Status==ShipmentStatus.OutForDelivery && deliveryAgentId!=assignment?.DeliveryAgentId)
            throw new BusinessRuleException("The delivery agent cannot be changed while the shipment is out for delivery. Record the attempt's outcome first.");
        if(assignment is null){assignment=new ShipmentAssignment{ShipmentId=shipmentId};db.ShipmentAssignments.Add(assignment);}
        var scheduled=pickupScheduledUtc?.ToUniversalTime();
        if(pickupStaffId is not null && scheduled is not null && ShipmentLifecycle.IsBeforePickup(shipment.Status))
        {
            var location=await db.Branches.Where(b=>b.Id==shipment.BranchId).Select(b=>b.City).SingleOrDefaultAsync(ct) ?? shipment.OriginCity;
            shipment.SchedulePickup(location,actor);
        }
        assignment.PickupStaffId=pickupStaffId; assignment.DeliveryAgentId=deliveryAgentId;
        assignment.PickupScheduledUtc=scheduled; assignment.UpdatedUtc=DateTime.UtcNow;
        await SaveOrConflictAsync("The shipment changed while you were assigning it. Reload it and try again.",ct);
        await NotifyTrackingAsync(shipment.TrackingNumber);
    }
}
