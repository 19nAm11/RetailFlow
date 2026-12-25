using System.Diagnostics;
using System.Diagnostics.Metrics;
using RetailFlow.Infrastructure.Persistence;

namespace RetailFlow.Api.Http;

internal sealed class ApiMetrics
{
    public const string MeterName = "RetailFlow.Api";
    private readonly Counter<long> requests;
    private readonly Histogram<double> duration;
    private readonly Counter<long> reservations;
    private readonly Counter<long> confirmations;

    public ApiMetrics(IMeterFactory factory)
    {
        var meter = factory.Create(MeterName);
        requests = meter.CreateCounter<long>("retailflow.http.requests", "{request}", "Requests leaving the API pipeline.");
        duration = meter.CreateHistogram<double>("retailflow.http.request.duration", "s", "Elapsed API pipeline time.");
        reservations = meter.CreateCounter<long>("retailflow.order.reservations", "{attempt}", "Final results of authorized order creation calls.");
        confirmations = meter.CreateCounter<long>("retailflow.order.confirmations", "{attempt}", "Final results of authorized confirmation calls.");
    }

    public void Request(string method, string? template, int status, bool aborted, long started)
    {
        var tags = new TagList
        {
            { "method", method },
            { "route", template ?? "unmatched" },
            { "status", aborted ? "aborted" : status is >= 100 and <= 599 ? status.ToString(System.Globalization.CultureInfo.InvariantCulture) : "other" }
        };
        var elapsed = Stopwatch.GetElapsedTime(started).TotalSeconds;
        requests.Add(1, tags);
        duration.Record(elapsed, tags);
    }

    public void Reservation(string outcome) =>
        reservations.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    public void Confirmation(OrderClosureOutcome outcome) => Confirmation(outcome switch
    {
        OrderClosureOutcome.Closed => "confirmed",
        OrderClosureOutcome.AlreadyConfirmed => "replayed",
        OrderClosureOutcome.InvalidState => "invalid_state",
        OrderClosureOutcome.DeadlineReached => "expired",
        OrderClosureOutcome.InsufficientStock => "insufficient_stock",
        OrderClosureOutcome.ReservationConflict => "reservation_conflict",
        OrderClosureOutcome.NotFound => "not_found",
        OrderClosureOutcome.StoreUnavailable => "store_unavailable",
        _ => "error"
    });

    public void Confirmation(string outcome) =>
        confirmations.Add(1, new KeyValuePair<string, object?>("outcome", outcome));
}
