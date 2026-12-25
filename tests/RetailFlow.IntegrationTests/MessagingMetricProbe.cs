using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using RetailFlow.Worker;

namespace RetailFlow.IntegrationTests;

internal sealed class MessagingMetricProbe : IDisposable
{
    private readonly MeterListener _listener = new();
    private readonly ConcurrentQueue<Sample> _samples = new();

    public MessagingMetricProbe()
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name is MessagingMetrics.MeterName or "RetailFlow.Api")
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Record(instrument, value, tags));
        _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Record(instrument, value, tags));
        _listener.Start();
    }

    public int TotalSamples(string name) => _samples.Count(sample => sample.Name == name);

    public int Count(string name, params (string Key, string Value)[] labels) => Read(name, labels).Count();

    public double Sum(string name, params (string Key, string Value)[] labels) => Read(name, labels).Sum(sample => sample.Value);

    public double? Last(string name, params (string Key, string Value)[] labels) => Read(name, labels).LastOrDefault()?.Value;

    public void Observe() => _listener.RecordObservableInstruments();

    public void Dispose() => _listener.Dispose();

    private IEnumerable<Sample> Read(string name, IEnumerable<(string Key, string Value)> labels)
    {
        var expected = labels.Select(tag => new KeyValuePair<string, object?>(tag.Key, tag.Value)).OrderBy(tag => tag.Key).ToArray();
        return _samples.Where(sample => sample.Name == name && sample.Tags.SequenceEqual(expected));
    }

    private void Record(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags) =>
        _samples.Enqueue(new Sample(instrument.Name, value, tags.ToArray().OrderBy(tag => tag.Key).ToArray()));

    private sealed record Sample(string Name, double Value, KeyValuePair<string, object?>[] Tags);
}
