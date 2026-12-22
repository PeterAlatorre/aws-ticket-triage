using Microsoft.AspNetCore.RateLimiting;
using Amazon;
using Amazon.BedrockRuntime;
using Amazon.Runtime;
using Microsoft.Data.SqlClient;
using TicketTriage;

var builder = WebApplication.CreateBuilder(args);
var storage = builder.Configuration["Storage:Mode"] ?? "Memory";
var classifier = builder.Configuration["Classifier:Mode"] ?? "Demo";

builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 32 * 1024);
builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole();
builder.Services.AddProblemDetails();
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddFixedWindowLimiter("classify", settings =>
    {
        settings.PermitLimit = 12;
        settings.Window = TimeSpan.FromMinutes(1);
        settings.QueueLimit = 0;
    });
});

switch (storage)
{
    case "Memory":
        builder.Services.AddSingleton<ITicketStore, MemoryTicketStore>();
        break;
    case "SqlServer":
        var connection = builder.Configuration.GetConnectionString("Tickets");
        if (string.IsNullOrWhiteSpace(connection))
            throw new InvalidOperationException("Configure ConnectionStrings:Tickets for SqlServer mode.");

        builder.Services.AddSingleton<ITicketStore>(new SqlTicketStore(connection));
        break;
    default:
        throw new InvalidOperationException("Storage:Mode must be Memory or SqlServer.");
}

switch (classifier)
{
    case "Demo":
        builder.Services.AddSingleton<ITicketClassifier, DemoClassifier>();
        break;
    case "Bedrock":
        var region = builder.Configuration["Bedrock:Region"];
        var model = builder.Configuration["Bedrock:ModelId"];
        if (string.IsNullOrWhiteSpace(region) || string.IsNullOrWhiteSpace(model))
            throw new InvalidOperationException("Configure Bedrock:Region and Bedrock:ModelId.");

        builder.Services.AddSingleton<IAmazonBedrockRuntime>(_ =>
            new AmazonBedrockRuntimeClient(RegionEndpoint.GetBySystemName(region)));
        builder.Services.AddSingleton<ITicketClassifier>(services => new BedrockTicketClassifier(
            services.GetRequiredService<IAmazonBedrockRuntime>(), model,
            services.GetRequiredService<ILogger<BedrockTicketClassifier>>()));
        break;
    default:
        throw new InvalidOperationException("Classifier:Mode must be Demo or Bedrock.");
}

var app = builder.Build();
app.UseExceptionHandler();
app.UseRateLimiter();

app.MapGet("/health", () => TypedResults.Ok(new { status = "alive", storage, classifier }));

app.MapPost("/tickets", async Task<IResult> (
    NewTicket request, ITicketStore tickets, CancellationToken ct) =>
{
    var title = request.Title?.Trim();
    var description = request.Description?.Trim();
    var issues = new Dictionary<string, string[]>();
    if (string.IsNullOrEmpty(title) || title.Length > 160)
        issues["title"] = ["Provide a title of 1 to 160 characters."];
    if (string.IsNullOrEmpty(description) || description.Length > 4000)
        issues["description"] = ["Provide a description of 1 to 4000 characters."];
    if (issues.Count > 0)
        return Results.ValidationProblem(issues);

    var ticket = new Ticket(Guid.NewGuid(), title!, description!, DateTimeOffset.UtcNow);
    await tickets.AddAsync(ticket, ct);
    return Results.Created($"/tickets/{ticket.Id}", ticket);
});

app.MapGet("/tickets/{id:guid}", async Task<IResult> (Guid id, ITicketStore tickets, CancellationToken ct) =>
{
    var ticket = await tickets.FindAsync(id, ct);
    return ticket is null ? Results.NotFound() : Results.Ok(ticket);
});

app.MapPost("/tickets/{id:guid}/classification", async Task<IResult> (
    Guid id, ITicketStore tickets, ITicketClassifier triage, ILogger<Program> logger, CancellationToken ct) =>
{
    var ticket = await tickets.FindAsync(id, ct);
    if (ticket is null)
        return Results.NotFound();

    if (ticket.Classification is not null)
        return Results.Ok(ticket);

    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
    deadline.CancelAfter(TimeSpan.FromSeconds(20));
    Classification suggestion;
    try
    {
        suggestion = await triage.ClassifyAsync(ticket, deadline.Token);
    }
    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
    {
        return Results.Problem("Classification timed out. Retry the request.", statusCode: 504);
    }
    catch (Exception ex) when (ex is ClassificationException or AmazonClientException)
    {
        logger.LogWarning("Classification failed for {TicketId} ({ErrorType})", id, ex.GetType().Name);
        return Results.Problem("Classification is temporarily unavailable.", statusCode: 502);
    }

    await tickets.SaveClassificationAsync(id, suggestion, ct);
    var saved = await tickets.FindAsync(id, ct);
    return saved is null ? Results.NotFound() : Results.Ok(saved);
}).RequireRateLimiting("classify");

app.Run();
