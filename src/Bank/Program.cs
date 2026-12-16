using Bank;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton(new BankLedger(builder.Configuration["db"] ?? "bank.db"));
var app = builder.Build();

app.MapGet("/health", () => "ok");

app.MapPut("/accounts/{id}", (string id, OpenAccount body, BankLedger ledger) =>
{
    if (id.StartsWith('@') || body.OpeningSen < 0) return Results.BadRequest();
    ledger.OpenAccount(id, body.OpeningSen);
    return Results.NoContent();
});

app.MapGet("/accounts/{id}", (string id, BankLedger ledger) =>
    ledger.GetBalance(id) is { } balance ? Results.Ok(new { id, balanceSen = balance }) : Results.NotFound());

// PUT because repeating any of these is safe: the transfer id and the kind identify the operation.
app.MapPut("/transfers/{id}/debit", (string id, Movement body, BankLedger ledger) =>
    Apply(body, () => ledger.Debit(id, body.Account, body.AmountSen)));
app.MapPut("/transfers/{id}/credit", (string id, Movement body, BankLedger ledger) =>
    Apply(body, () => ledger.Credit(id, body.Account, body.AmountSen)));
app.MapPut("/transfers/{id}/reversal", (string id, BankLedger ledger) => ledger.Reverse(id));

app.Run();

static IResult Apply(Movement body, Func<OperationResult> operation)
{
    if (string.IsNullOrEmpty(body.Account) || body.AmountSen <= 0) return Results.BadRequest();
    try
    {
        return Results.Ok(operation());
    }
    catch (OperationMismatchException e)
    {
        return Results.Conflict(new { error = e.Message });
    }
}

record OpenAccount(long OpeningSen);
record Movement(string Account, long AmountSen);
