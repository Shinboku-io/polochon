using System.Diagnostics;
using System.Diagnostics.Metrics;
using Polochon.Abstractions.Telemetry;

namespace Polochon.Tests.Messaging
{
    /// <summary>
    /// An <see cref="IModuleTelemetry"/> with a meter of its own, and a listener reading that
    /// meter's observable gauges on demand.
    /// </summary>
    internal sealed class TestModuleTelemetry : IModuleTelemetry, IDisposable
    {
        private readonly MeterListener listener = new();
        private readonly Dictionary<string, double> measurements = [];

        public TestModuleTelemetry(string moduleName)
        {
            ModuleName = moduleName;
            ActivitySource = new ActivitySource($"test.{moduleName}.{Guid.NewGuid():N}");
            Meter = new Meter($"test.{moduleName}.{Guid.NewGuid():N}");

            listener.InstrumentPublished = (instrument, l) =>
            {
                if (ReferenceEquals(instrument.Meter, Meter))
                {
                    l.EnableMeasurementEvents(instrument);
                }
            };
            listener.SetMeasurementEventCallback<int>((instrument, value, _, _) => measurements[instrument.Name] = value);
            listener.SetMeasurementEventCallback<double>((instrument, value, _, _) => measurements[instrument.Name] = value);
            listener.Start();
        }

        public string ModuleName { get; }

        public ActivitySource ActivitySource { get; }

        public Meter Meter { get; }

        /// <summary>Reads every observable gauge of the meter now, by instrument name.</summary>
        public IReadOnlyDictionary<string, double> Collect()
        {
            measurements.Clear();
            listener.RecordObservableInstruments();
            return new Dictionary<string, double>(measurements);
        }

        public void Dispose()
        {
            listener.Dispose();
            Meter.Dispose();
            ActivitySource.Dispose();
        }
    }
}
