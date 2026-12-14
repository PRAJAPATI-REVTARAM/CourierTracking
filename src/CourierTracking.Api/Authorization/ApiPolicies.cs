using CourierTracking.Contracts.Api;
using Microsoft.AspNetCore.Authorization;

namespace CourierTracking.Api.Authorization;

/// <summary>Role-based policies. Branch- and assignment-level checks are applied per request by OperatorScope.</summary>
public static class ApiPolicies
{
    public const string ShipmentCreate = "ShipmentCreate";
    public const string ShipmentCancel = "ShipmentCancel";
    public const string AssignmentManage = "AssignmentManage";
    public const string PickupRecord = "PickupRecord";
    public const string DispatchRecord = "DispatchRecord";
    public const string DeliveryManage = "DeliveryManage";
    public const string PodRecord = "PodRecord";
    public const string DashboardView = "DashboardView";
    public const string StaffView = "StaffView";
    public const string OrgManage = "OrgManage";
    /// <summary>Manifests, origin receipt, exceptions (holds) and returns: branch-level decisions.</summary>
    public const string HubOperations = "HubOperations";
    /// <summary>Invoices, payments and shipment charges at the caller's booking branch.</summary>
    public const string BillingView = "BillingView";
    /// <summary>Discounts, refunds, adjustments, voids, repricing, COD hand-in and rate cards (read).</summary>
    public const string BillingApprove = "BillingApprove";
    /// <summary>Billing settings, rate card changes and COD payouts to senders.</summary>
    public const string BillingConfigure = "BillingConfigure";
    public const string NotificationsManage = "NotificationsManage";
    /// <summary>Read the central audit log (Phase 9).</summary>
    public const string AuditView = "AuditView";
    /// <summary>Run and export the §13 reports (Phase 10). Branch managers see their own branch.</summary>
    public const string ReportsView = "ReportsView";
    /// <summary>Customer accounts (Phase 11). Branch managers and staff see their branch's and company-wide accounts.</summary>
    public const string CustomersView = "CustomersView";

    public static void AddCourierPolicies(this AuthorizationOptions o)
    {
        const string admin = StaffRoles.Admin, manager = StaffRoles.BranchManager, staff = StaffRoles.Staff, agent = StaffRoles.DeliveryAgent;
        o.AddPolicy(ShipmentCreate, p => p.RequireRole(admin, manager, staff));
        o.AddPolicy(ShipmentCancel, p => p.RequireRole(admin, manager));
        o.AddPolicy(AssignmentManage, p => p.RequireRole(admin, manager));
        o.AddPolicy(PickupRecord, p => p.RequireRole(admin, manager, staff));
        o.AddPolicy(DispatchRecord, p => p.RequireRole(admin, manager));
        o.AddPolicy(DeliveryManage, p => p.RequireRole(admin, manager, agent));
        o.AddPolicy(PodRecord, p => p.RequireRole(admin, manager, agent));
        o.AddPolicy(DashboardView, p => p.RequireRole(admin, manager));
        o.AddPolicy(StaffView, p => p.RequireRole(admin, manager));
        o.AddPolicy(OrgManage, p => p.RequireRole(admin));
        o.AddPolicy(HubOperations, p => p.RequireRole(admin, manager));
        o.AddPolicy(BillingView, p => p.RequireRole(admin, manager, staff));
        o.AddPolicy(BillingApprove, p => p.RequireRole(admin, manager));
        o.AddPolicy(BillingConfigure, p => p.RequireRole(admin));
        o.AddPolicy(NotificationsManage, p => p.RequireRole(admin));
        o.AddPolicy(AuditView, p => p.RequireRole(admin));
        o.AddPolicy(ReportsView, p => p.RequireRole(admin, manager));
        o.AddPolicy(CustomersView, p => p.RequireRole(admin, manager, staff));
    }
}
