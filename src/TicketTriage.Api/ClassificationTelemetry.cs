using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace TicketTriage;

internal enum ClassifierSource { Demo, Bedrock }

internal static class ClassificationTelemetry
{
    private static readonly Meter Meter = new("TicketTriage.Classification");
    private static readonly Counter<long> Attempts = Meter.CreateCounter<long>("ticket.classification.attempts");
    private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>(
        "ticket.classification.duration", "ms");

    public static async Task<Classification> ClassifyAsync(
        ITicketClassifier classifier, ClassifierSource source, Ticket ticket, CancellationToken deadline,
        CancellationToken request, ILogger logger)
    {
        var sourceLabel = source switch
        {
            ClassifierSource.Demo => "demo",
            ClassifierSource.Bedrock => "bedrock",
            _ => throw new ArgumentOutOfRangeException(nameof(source))
        };
        var start = Stopwatch.GetTimestamp();
        var result = "failure";
        try
        {
            var classification = await classifier.ClassifyAsync(ticket, deadline);
            result = "success";
            return classification;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            result = "canceled";
            throw;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            result = "timeout";
            throw;
        }
        finally
        {
            var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            var tags = new TagList { { "source", sourceLabel }, { "result", result } };
            Attempts.Add(1, tags);
            Duration.Record(elapsed, tags);
            logger.LogInformation(
                "Classification completed: source={Source} result={Result} durationMs={DurationMs} traceId={TraceId}",
                sourceLabel, result, elapsed, Activity.Current?.TraceId.ToString());
        }
    }
}
