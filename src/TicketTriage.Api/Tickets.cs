using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TicketTriage;

internal sealed record NewTicket(string? Title, string? Description);
internal sealed record Ticket(Guid Id, string Title, string Description, DateTimeOffset CreatedAt,
    Classification? Classification = null);
internal sealed record Classification(string Category, string Priority, string Reason, string Source);

internal interface ITicketStore
{
    Task AddAsync(Ticket ticket, CancellationToken ct);
    Task<Ticket?> FindAsync(Guid id, CancellationToken ct);
    Task SaveClassificationAsync(Guid id, Classification classification, CancellationToken ct);
}

internal interface ITicketClassifier
{
    Task<Classification> ClassifyAsync(Ticket ticket, CancellationToken ct);
}

internal sealed class MemoryTicketStore : ITicketStore
{
    private readonly ConcurrentDictionary<Guid, Ticket> _tickets = new();

    public Task AddAsync(Ticket ticket, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!_tickets.TryAdd(ticket.Id, ticket))
            throw new InvalidOperationException("Duplicate ticket ID.");

        return Task.CompletedTask;
    }

    public Task<Ticket?> FindAsync(Guid id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(_tickets.GetValueOrDefault(id));
    }

    public Task SaveClassificationAsync(Guid id, Classification classification, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _tickets.AddOrUpdate(id, _ => throw new InvalidOperationException("Ticket not found."),
            (_, ticket) => ticket.Classification is null
                ? ticket with { Classification = classification }
                : ticket);
        return Task.CompletedTask;
    }
}

internal sealed class DemoClassifier : ITicketClassifier
{
    public Task<Classification> ClassifyAsync(Ticket ticket, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var content = $"{ticket.Title} {ticket.Description}";
        var category = content.Contains("invoice", StringComparison.OrdinalIgnoreCase) ? "billing"
            : content.Contains("login", StringComparison.OrdinalIgnoreCase) ? "access"
            : content.Contains("api", StringComparison.OrdinalIgnoreCase) ? "integration"
            : "other";
        var priority = content.Contains("all users", StringComparison.OrdinalIgnoreCase) ? "high" : "normal";
        return Task.FromResult(new Classification(category, priority, "Matched by the local demo rules.", "demo"));
    }
}

internal sealed class ClassificationException(string message) : Exception(message);

internal static class ClassificationOutput
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static Classification Parse(string text)
    {
        text = text.Trim();
        if (text.StartsWith("```json", StringComparison.OrdinalIgnoreCase)
            && text.EndsWith("\n```", StringComparison.Ordinal))
        {
            var openingLineEnd = text.IndexOf('\n');
            if (openingLineEnd >= 7 && openingLineEnd < text.Length - 4
                && text[..openingLineEnd].TrimEnd().Length == 7)
                text = text[(openingLineEnd + 1)..^4];
        }

        ModelOutput? output;
        try
        {
            output = JsonSerializer.Deserialize<ModelOutput>(text, Options);
        }
        catch (JsonException)
        {
            throw new ClassificationException("The classifier returned invalid JSON.");
        }

        if (output is null || output.Category is not ("access" or "billing" or "integration" or "other")
            || output.Priority is not ("normal" or "high")
            || string.IsNullOrWhiteSpace(output.Reason) || output.Reason.Trim().Length > 240)
        {
            throw new ClassificationException("The classifier returned values outside the ticket schema.");
        }

        return new Classification(output.Category, output.Priority, output.Reason.Trim(), "bedrock");
    }

    private sealed record ModelOutput(string? Category, string? Priority, string? Reason);
}
