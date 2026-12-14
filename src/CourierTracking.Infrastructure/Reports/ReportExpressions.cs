using System.Linq.Expressions;
using CourierTracking.Infrastructure.Queries;

namespace CourierTracking.Infrastructure.Reports;

/// <summary>Expression helpers that keep report grouping in SQL.</summary>
internal static class ReportExpressions
{
    /// <summary>
    /// The business-local calendar day of a UTC column, as a translatable expression:
    /// CAST(DATEADD(minute, offset, utc) AS date), where offset is a CASE over the zone's UTC-offset segments in
    /// [startUtc, endUtc). For a zone without daylight saving this is a single constant offset.
    /// </summary>
    public static Expression<Func<T, DateTime>> LocalDay<T>(Expression<Func<T, DateTime>> utc, TimeZoneInfo zone, DateTime startUtc, DateTime endUtc)
    {
        var segments = TrendQueries.OffsetSegments(zone, startUtc, endUtc);
        var value = utc.Body;
        Expression offset = Expression.Constant(segments[^1].OffsetMinutes);
        for (var i = segments.Count - 1; i >= 1; i--)
            offset = Expression.Condition(Expression.LessThan(value, Expression.Constant(segments[i].FromUtc)), Expression.Constant(segments[i - 1].OffsetMinutes), offset);
        var local = Expression.Call(value, typeof(DateTime).GetMethod(nameof(DateTime.AddMinutes), [typeof(double)])!, offset);
        return Expression.Lambda<Func<T, DateTime>>(Expression.Property(local, nameof(DateTime.Date)), utc.Parameters);
    }

    /// <summary>Replaces the parameters of <paramref name="template"/> after the first with the bodies of other lambdas over the same source.</summary>
    public static Expression<Func<TSource, TResult>> Inline<TSource, TA, TB, TResult>(
        Expression<Func<TSource, TA, TB, TResult>> template, Expression<Func<TSource, TA>> a, Expression<Func<TSource, TB>> b)
    {
        var source = template.Parameters[0];
        var body = new Replace(new Dictionary<ParameterExpression, Expression>
        {
            [template.Parameters[1]] = new Replace(new() { [a.Parameters[0]] = source }).Visit(a.Body),
            [template.Parameters[2]] = new Replace(new() { [b.Parameters[0]] = source }).Visit(b.Body),
        }).Visit(template.Body);
        return Expression.Lambda<Func<TSource, TResult>>(body, source);
    }

    private sealed class Replace(Dictionary<ParameterExpression, Expression> map) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => map.TryGetValue(node, out var e) ? e : node;
    }
}
