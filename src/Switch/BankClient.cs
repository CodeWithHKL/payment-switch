using System.Text.Json;

namespace Switch;

public enum BankAnswer { Accepted, Rejected, Unknown }

public record BankReply(BankAnswer Answer, string? Reason = null);

public interface IBankClient
{
    Task<BankReply> DebitAsync(Transfer transfer, CancellationToken cancel);
    Task<BankReply> CreditAsync(Transfer transfer, CancellationToken cancel);
    Task<BankReply> ReverseAsync(Transfer transfer, CancellationToken cancel);
}

/// <summary>
/// Calls the banks over HTTP. Anything but a clear answer is Unknown: after a timeout the
/// bank may or may not have moved the money, and only asking again can tell.
/// </summary>
public sealed class HttpBankClient(HttpClient http, IReadOnlyDictionary<string, string> banks, ILogger<HttpBankClient> log)
    : IBankClient
{
    private sealed record Body(bool Accepted, string? Reason);

    public Task<BankReply> DebitAsync(Transfer t, CancellationToken cancel) =>
        SendAsync(t.Request.FromBank, t.Id, "debit", new { account = t.Request.FromAccount, t.Request.AmountSen }, cancel);

    public Task<BankReply> CreditAsync(Transfer t, CancellationToken cancel) =>
        SendAsync(t.Request.ToBank, t.Id, "credit", new { account = t.Request.ToAccount, t.Request.AmountSen }, cancel);

    public Task<BankReply> ReverseAsync(Transfer t, CancellationToken cancel) =>
        SendAsync(t.Request.FromBank, t.Id, "reversal", new { }, cancel);

    private async Task<BankReply> SendAsync(string bank, string id, string kind, object body, CancellationToken cancel)
    {
        try
        {
            using var response = await http.PutAsJsonAsync($"{banks[bank]}/transfers/{id}/{kind}", body, cancel);
            if (!response.IsSuccessStatusCode)
            {
                log.LogInformation("{Bank} answered {Status} to {Kind} {Id}", bank, (int)response.StatusCode, kind, id);
                return new BankReply(BankAnswer.Unknown);
            }

            var answer = await response.Content.ReadFromJsonAsync<Body>(cancel);
            if (answer is null) return new BankReply(BankAnswer.Unknown);
            return new BankReply(answer.Accepted ? BankAnswer.Accepted : BankAnswer.Rejected, answer.Reason);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or JsonException
                                  || (e is OperationCanceledException && !cancel.IsCancellationRequested))
        {
            log.LogInformation("No answer from {Bank} to {Kind} {Id}: {Error}", bank, kind, id, e.Message);
            return new BankReply(BankAnswer.Unknown);
        }
    }
}
