using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using Communication.Shared.Observability;

namespace Communication.Tests;

/// <summary>
/// Minimal MeterListener for one test: keeps the raw samples so a test can assert that a counter
/// exists, what it counted, and which tags it carried. Filter by <c>transport</c> (a per-test label)
/// because other test classes share the process-wide meter.
/// </summary>
internal sealed class MetricTap : IDisposable
{
    private readonly MeterListener _listener = new();
    private readonly ConcurrentQueue<Sample> _samples = new();

    public MetricTap()
    {
        _ = CommunicationMetrics.ActivitySource; // force the meter's static initialization before Start
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == CommunicationMetrics.Name)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            var dictionary = new Dictionary<string, string>(tags.Length, StringComparer.Ordinal);
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                dictionary[tag.Key] = tag.Value?.ToString() ?? string.Empty;
            }

            _samples.Enqueue(new Sample(instrument.Name, value, dictionary));
        });
        _listener.Start();
    }

    public long Sum(string name, string transport) => Matches(name, transport).Sum(s => s.Value);

    public int Count(string name, string transport) => Matches(name, transport).Count();

    public bool Any(string name, string transport, string tag, string value) =>
        Matches(name, transport).Any(s => s.Tags.TryGetValue(tag, out string? actual) && actual == value);

    public void Dispose() => _listener.Dispose();

    private IEnumerable<Sample> Matches(string name, string transport) =>
        _samples.Where(s => s.Name == name
            && s.Tags.TryGetValue(CommunicationMetrics.TransportTag, out string? actual)
            && actual == transport);

    private readonly struct Sample
    {
        public Sample(string name, long value, IReadOnlyDictionary<string, string> tags)
        {
            Name = name;
            Value = value;
            Tags = tags;
        }

        public string Name { get; }

        public long Value { get; }

        public IReadOnlyDictionary<string, string> Tags { get; }
    }
}
