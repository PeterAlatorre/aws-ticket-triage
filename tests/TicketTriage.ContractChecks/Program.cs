using System.Diagnostics;
using System.Diagnostics.Metrics;
using Amazon;
using Amazon.BedrockRuntime;
using Amazon.BedrockRuntime.Model;
using Amazon.Runtime;
using Microsoft.Extensions.Logging;
using TicketTriage;

const string profile = "us.anthropic.claude-haiku-4-5-20251001-v1:0";
const string valid = """{"category":"billing","priority":"normal","reason":"Duplicate invoice."}""";
using var client = new BedrockStub();
var classifier = new BedrockTicketClassifier(client, profile);
var ticket = new Ticket(Guid.NewGuid(), "Duplicate invoice", "A fictional account was billed twice.", DateTimeOffset.UtcNow);

client.RespondWith(valid);
var result = await classifier.ClassifyAsync(ticket, CancellationToken.None);
Require(result == new Classification("billing", "normal", "Duplicate invoice.", "bedrock"));
Require(client.LastRequest is { } sent
    && sent.ModelId == profile
    && sent.Messages.Count == 1
    && sent.Messages[0].Content.Single().Text.Contains(ticket.Title, StringComparison.Ordinal)
    && !sent.Messages[0].Content.Single().Text.Contains(ticket.Id.ToString(), StringComparison.Ordinal));

client.RespondWith($"```json\r\n{valid}\r\n```");
Require(await classifier.ClassifyAsync(ticket, CancellationToken.None) == result);

foreach (var invalid in new[]
{
    "not JSON",
    "```json\n```",
    $"```json\n{valid}\n```\nAdditional text",
    "```json\n{\"category\":\"other\"}\n```",
    """{"category":"unknown","priority":"normal","reason":"Bad category."}""",
    """{"category":"billing","priority":"urgent","reason":"Bad priority."}""",
    """{"category":"billing","priority":"normal","reason":"  "}""",
    """{"category":"billing","priority":"normal","reason":"Good.","extra":"No."}"""
})
{
    client.RespondWith(invalid);
    await ExpectClassificationFailure(classifier, ticket);
}

client.RespondWith(valid, StopReason.Max_tokens);
await ExpectClassificationFailure(classifier, ticket);

Console.WriteLine("PASS: Bedrock request and response contracts with stubbed SDK");
await CheckTelemetry(client, classifier);
Console.WriteLine("PASS: privacy-safe classification telemetry");

static async Task CheckTelemetry(BedrockStub client, ITicketClassifier bedrock)
{
    const string sensitive = "synthetic-private-marker";
    var ticket = new Ticket(Guid.NewGuid(), sensitive, sensitive, DateTimeOffset.UtcNow);
    var logger = new RecordingLogger();
    var measurements = new List<(string Name, double Value, Dictionary<string, object?> Tags)>();
    using var listener = new MeterListener();
    listener.InstrumentPublished = (instrument, meterListener) =>
    {
        if (instrument.Meter.Name == "TicketTriage.Classification")
            meterListener.EnableMeasurementEvents(instrument);
    };
    listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        measurements.Add((instrument.Name, value, tags.ToArray().ToDictionary(t => t.Key, t => t.Value))));
    listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
        measurements.Add((instrument.Name, value, tags.ToArray().ToDictionary(t => t.Key, t => t.Value))));
    listener.Start();
    using var activity = new Activity("synthetic-request").Start();

    async Task Check(ITicketClassifier classifier, ClassifierSource source, string expected,
        CancellationToken deadline = default, CancellationToken request = default)
    {
        measurements.Clear();
        logger.Entries.Clear();
        try
        {
            await ClassificationTelemetry.ClassifyAsync(classifier, source, ticket, deadline, request, logger);
            Require(expected == "success");
        }
        catch (Exception ex) when (ex is ClassificationException or OperationCanceledException)
        {
            Require(expected != "success");
        }

        var sourceLabel = source == ClassifierSource.Demo ? "demo" : "bedrock";
        Require(measurements.Count == 2);
        Require(measurements.Any(m => m.Name == "ticket.classification.attempts" && m.Value == 1));
        Require(measurements.Any(m => m.Name == "ticket.classification.duration" && m.Value >= 0));
        Require(measurements.All(m => m.Tags.Count == 2
            && Equals(m.Tags["source"], sourceLabel) && Equals(m.Tags["result"], expected)));
        var entry = logger.Entries.Single();
        Require(entry.Exception is null
            && Equals(entry.Fields["Source"], sourceLabel)
            && Equals(entry.Fields["Result"], expected)
            && Equals(entry.Fields["TraceId"], activity.TraceId.ToString())
            && Convert.ToDouble(entry.Fields["DurationMs"]) >= 0);
        Require(entry.Fields.Values.All(value => value?.ToString()?.Contains(sensitive, StringComparison.Ordinal) != true
            && value?.ToString()?.Contains(ticket.Id.ToString(), StringComparison.Ordinal) != true));
    }

    await Check(new DemoClassifier(), ClassifierSource.Demo, "success");
    client.RespondWith($$"""{"category":"billing","priority":"normal","reason":"{{sensitive}}"}""");
    await Check(bedrock, ClassifierSource.Bedrock, "success");
    client.RespondWith(sensitive);
    await Check(bedrock, ClassifierSource.Bedrock, "failure");
    client.FailWith(new AmazonServiceException(sensitive) { ErrorCode = sensitive });
    await Check(bedrock, ClassifierSource.Bedrock, "failure");
    using var canceled = new CancellationTokenSource();
    canceled.Cancel();
    await Check(new DemoClassifier(), ClassifierSource.Demo, "timeout", canceled.Token);
    await Check(new DemoClassifier(), ClassifierSource.Demo, "canceled", canceled.Token, canceled.Token);
}

static void Require(bool valid)
{
    if (!valid)
        throw new InvalidOperationException("The Bedrock contract check failed.");
}

static async Task ExpectClassificationFailure(ITicketClassifier classifier, Ticket ticket)
{
    try
    {
        await classifier.ClassifyAsync(ticket, CancellationToken.None);
        throw new InvalidOperationException("Expected the invalid classification to be rejected.");
    }
    catch (ClassificationException)
    {
        // Expected: the application must not persist a malformed or truncated suggestion.
    }
}

internal sealed class BedrockStub() : AmazonBedrockRuntimeClient(new AnonymousAWSCredentials(), RegionEndpoint.USEast1)
{
    private ConverseResponse? _response;
    private Exception? _error;
    public ConverseRequest? LastRequest { get; private set; }

    public void RespondWith(string text, StopReason? stopReason = null)
    {
        _error = null;
        _response = new ConverseResponse
        {
            StopReason = stopReason ?? StopReason.End_turn,
            Output = new ConverseOutput
            {
                Message = new Message
                {
                    Role = ConversationRole.Assistant,
                    Content = [new ContentBlock { Text = text }]
                }
            }
        };
    }

    public void FailWith(Exception error) => _error = error;

    public override Task<ConverseResponse> ConverseAsync(ConverseRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LastRequest = request;
        if (_error is not null)
            throw _error;
        return Task.FromResult(_response ?? throw new InvalidOperationException("No response configured."));
    }
}

internal sealed class RecordingLogger : ILogger
{
    public List<(Dictionary<string, object?> Fields, Exception? Exception)> Entries { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        var fields = (state as IEnumerable<KeyValuePair<string, object?>>
            ?? throw new InvalidOperationException("Expected structured log fields."))
            .ToDictionary(p => p.Key, p => p.Value);
        Entries.Add((fields, exception));
    }
}
