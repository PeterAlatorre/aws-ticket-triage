using Amazon;
using Amazon.BedrockRuntime;
using Amazon.BedrockRuntime.Model;
using Amazon.Runtime;
using Microsoft.Extensions.Logging.Abstractions;
using TicketTriage;

const string profile = "us.anthropic.claude-haiku-4-5-20251001-v1:0";
const string valid = """{"category":"billing","priority":"normal","reason":"Duplicate invoice."}""";
using var client = new BedrockStub();
var classifier = new BedrockTicketClassifier(client, profile, NullLogger<BedrockTicketClassifier>.Instance);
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
    public ConverseRequest? LastRequest { get; private set; }

    public void RespondWith(string text, StopReason? stopReason = null)
    {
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

    public override Task<ConverseResponse> ConverseAsync(ConverseRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LastRequest = request;
        return Task.FromResult(_response ?? throw new InvalidOperationException("No response configured."));
    }
}
