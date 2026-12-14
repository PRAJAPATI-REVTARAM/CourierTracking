using CourierTracking.Domain;

namespace CourierTracking.Application.Common;

/// <summary>The caller is not allowed to act on this record (for example another branch's manifest). Mapped to 403.</summary>
public sealed class ForbiddenOperationException(string message) : BusinessRuleException(message);
