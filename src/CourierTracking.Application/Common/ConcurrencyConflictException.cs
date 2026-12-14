using CourierTracking.Domain;

namespace CourierTracking.Application.Common;

/// <summary>The record changed after the caller read it (optimistic concurrency). Maps to HTTP 409.</summary>
public sealed class ConcurrencyConflictException(string message) : BusinessRuleException(message);
