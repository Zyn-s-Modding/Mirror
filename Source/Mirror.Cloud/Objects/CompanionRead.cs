using CUE4Parse.UE4.Assets;
using CUE4Parse.UE4.Assets.Exports;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace Mirror.Cloud.Objects;

/* An editor companion's exports, read one at a time so the ones whose read went wrong are known.
 *
 * CUE4Parse catches a failed export read itself, logs "Could not read X correctly" and hands back
 * whatever it had read so far. Nothing on the object says it is short, so the json made from it
 * looks as whole as any other. The failure is only in the log, so the log is listened to while
 * the companion is read and every failure is put back on the export it came from.
 *
 * Whether it failed while reading properties matters. A property read that goes wrong means the
 * layout and the package disagree, so everything it read is lined up against the wrong slots,
 * the first few values included. A failure in the native data after the properties leaves the
 * properties as good as ever. */
internal sealed class CompanionRead
{
    public List<UObject> Exports { get; } = [];

    /* Each export whose read threw, and whether it threw while its properties were being read */
    public Dictionary<UObject, bool> Failed { get; } = new(ReferenceEqualityComparer.Instance);

    public static CompanionRead Of(IPackage companion)
    {
        FailureListener.EnsureInstalled();

        var read = new CompanionRead();
        var heard = new List<FailureListener.Failure>();
        var previous = FailureListener.Current.Value;

        FailureListener.Current.Value = heard;

        try
        {
            foreach (var lazy in companion.ExportsLazy)
            {
                var before = heard.Count;
                var export = lazy.Value;

                read.Exports.Add(export);

                /* An export can pull another one in while it is read, so only the failures that
                 * name this one's type are taken as its own */
                for (var at = before; at < heard.Count; at++)
                {
                    if (!string.Equals(heard[at].Type, export.ExportType, StringComparison.Ordinal)) continue;

                    read.Failed[export] = read.Failed.TryGetValue(export, out var already) && already || heard[at].InProperties;
                }
            }
        }
        finally
        {
            FailureListener.Current.Value = previous;
        }

        return read;
    }

    /* Hears CUE4Parse's "Could not read X correctly" for whichever read is listening on this flow.
     * Put in front of the app's logger once, passing every event on to it unchanged. */
    private sealed class FailureListener : ILogEventSink
    {
        public readonly record struct Failure(string Type, bool InProperties);

        public static readonly AsyncLocal<List<Failure>?> Current = new();

        private static readonly object InstallLock = new();
        private static Serilog.ILogger? installedOver;

        public static void EnsureInstalled()
        {
            lock (InstallLock)
            {
                /* Put back if something replaced the logger since, which would otherwise leave the
                 * companion reads deaf without saying so */
                if (installedOver is not null && ReferenceEquals(Log.Logger, wrapper)) return;

                /* At the app's own default level, so nothing below it is built only to be dropped */
                installedOver = Log.Logger;
                wrapper = new LoggerConfiguration()
                    .MinimumLevel.Information()
                    .WriteTo.Logger(installedOver)
                    .WriteTo.Sink(new FailureListener())
                    .CreateLogger();

                Log.Logger = wrapper;
            }
        }

        private static Serilog.ILogger? wrapper;

        public void Emit(LogEvent logEvent)
        {
            if (Current.Value is not { } heard) return;
            if (logEvent.Level < LogEventLevel.Error) return;
            if (logEvent.MessageTemplate.Text != "Could not read {0} correctly") return;
            if (!logEvent.Properties.TryGetValue("0", out var value) || value is not ScalarValue { Value: string type }) return;

            /* The properties are read by UObject.DeserializePropertiesUnversioned / Tagged, and a
             * failure anywhere under them has one of the two on its stack */
            var inProperties = logEvent.Exception?.ToString().Contains("UObject.DeserializeProperties", StringComparison.Ordinal) == true;

            heard.Add(new Failure(type, inProperties));
        }
    }
}
