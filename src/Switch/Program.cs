using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using Switch;

const long MaxAmountSen = 5_000_000; // RM 50,000

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

var banks = config.GetSection("banks").GetChildren().ToDictionary(b => b.Key, b => b.Value!.TrimEnd('/'));
if (banks.Count == 0) throw new InvalidOperationException("No banks configured. Pass --banks:NAME=http://host:port");

builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(new TransferStore(config["db"] ?? "switch.db"));
builder.Services.AddSingleton(new ProcessorOptions(
    DebitDeadline: TimeSpan.FromMilliseconds(config.GetValue("debitDeadlineMs", 10_000)),
    Workers: config.GetValue("workers", 32)));
builder.Services.AddSingleton<IBankClient>(services => new HttpBankClient(
    new HttpClient { Timeout = TimeSpan.FromMilliseconds(config.GetValue("bankTimeoutMs", 2_000)) },
    banks, services.GetRequiredService<ILogger<HttpBankClient>>()));
builder.Services.AddSingleton<TransferProcessor>();
builder.Services.AddHostedService(services => services.GetRequiredService<TransferProcessor>());

var app = builder.Build();

app.MapGet("/health", () => "ok");

app.MapPost("/transfers", (
    [FromHeader(Name = "Idempotency-Key")] string? key, TransferRequest request,
    TransferStore store, TransferProcessor processor, TimeProvider clock) =>
{
    if (Validate(key, request) is { } error) return Results.BadRequest(new { error });

    var (transfer, created) = store.GetOrCreate(key!, request, clock.GetUtcNow());
    if (transfer.Request != request)
        return Results.UnprocessableEntity(new { error = "Idempotency-Key was already used for a different transfer" });

    if (created) processor.Enqueue(transfer);
    return Results.Accepted($"/transfers/{key}", transfer);
});

app.MapGet("/transfers/{id}", (string id, TransferStore store) =>
    store.Find(id) is { } transfer ? Results.Ok(transfer) : Results.NotFound());

app.MapGet("/positions", (TransferStore store) => store.Positions());
app.MapGet("/stats", (TransferStore store) => store.CountByState());

var recovered = app.Services.GetRequiredService<TransferProcessor>().Recover();
if (recovered > 0) app.Logger.LogInformation("Resuming {Count} unfinished transfers", recovered);

app.Run();

string? Validate(string? key, TransferRequest r)
{
    if (key is null or { Length: 0 or > 64 } || !key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
        return "Idempotency-Key must be 1-64 letters, digits, '-' or '_'";
    if (string.IsNullOrEmpty(r.FromAccount) || string.IsNullOrEmpty(r.ToAccount)) return "Both accounts are required";
    if (r.FromBank is null || !banks.ContainsKey(r.FromBank)) return "Unknown fromBank";
    if (r.ToBank is null || !banks.ContainsKey(r.ToBank)) return "Unknown toBank";
    if (r.FromBank == r.ToBank && r.FromAccount == r.ToAccount) return "Cannot transfer to the same account";
    if (r.AmountSen is <= 0 or > MaxAmountSen) return $"amountSen must be between 1 and {MaxAmountSen}";
    return null;
}
