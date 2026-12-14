namespace CourierTracking.Contracts.Api;

/// <summary>One entry of the central audit log (§14 AuditLogs, §18 audit logging). Entries are never edited or deleted.</summary>
public sealed record AuditLogDto(
    long Id,
    DateTime OccurredUtc,
    string Category,
    string Action,
    string? UserId,
    string? UserName,
    string? EntityType,
    string? EntityId,
    string? EntityLabel,
    string? Summary,
    string? IpAddress,
    string? CorrelationId,
    List<AuditChangeDto> Changes);

/// <summary>A changed value. Secrets (password hashes, keys) are never stored: they appear as "(changed)".</summary>
public sealed record AuditChangeDto(string Property, string? Old, string? New);

public sealed record AuditFiltersDto(List<string> Actions, List<string> EntityTypes);

public static class AuditCategories
{
    public const string Security = "Security";
    public const string Data = "Data";
    public static readonly IReadOnlyList<string> All = [Security, Data];
}

/// <summary>Audit actions. Data changes use Created/Updated/Deleted; the rest are security events.</summary>
public static class AuditActions
{
    public const string Created = "Created";
    public const string Updated = "Updated";
    public const string Deleted = "Deleted";

    public const string SignIn = "SignIn";
    public const string SignInFailed = "SignInFailed";
    public const string LockedOut = "LockedOut";
    public const string SignOut = "SignOut";
    public const string MfaChallengeFailed = "MfaChallengeFailed";
    public const string RecoveryCodeUsed = "RecoveryCodeUsed";
    public const string MfaEnabled = "MfaEnabled";
    public const string MfaDisabled = "MfaDisabled";
    public const string MfaReset = "MfaReset";
    public const string RecoveryCodesGenerated = "RecoveryCodesGenerated";
    public const string TokenIssued = "TokenIssued";
    public const string TokenRefreshed = "TokenRefreshed";
    public const string TokenRefreshRejected = "TokenRefreshRejected";
    public const string TokenRevoked = "TokenRevoked";
    public const string AccessDenied = "AccessDenied";
    public const string Exported = "Exported";

    public static readonly IReadOnlyList<string> Data = [Created, Updated, Deleted];
    public static readonly IReadOnlyList<string> Security =
    [
        SignIn, SignInFailed, LockedOut, SignOut, MfaChallengeFailed, RecoveryCodeUsed, MfaEnabled, MfaDisabled, MfaReset,
        RecoveryCodesGenerated, TokenIssued, TokenRefreshed, TokenRefreshRejected, TokenRevoked, AccessDenied, Exported,
    ];
}
