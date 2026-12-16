using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Switch;

namespace Chaos;

/// <summary>Simulated customers. Each sends a transfer, waits for its final state, then sends the next.</summary>
/// <param name="submitUrl">The switch, through the faulty network.</param>
/// <param name="switchUrl">The switch directly, for checking progress.</param>
public sealed class Customers(string submitUrl, string switchUrl, string[] banks) : IDisposable
{
    private const int AccountsPerBank = 100;
    private const long OpeningSen = 100_000; // RM 1,000

    private static readonly JsonSerializerOptions Json =
        new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(2) };

    public ConcurrentBag<(TransferState State, double Ms)> Finished { get; } = [];

    public long OpeningTotal => OpeningSen * AccountsPerBank * banks.Length;

    public async Task OpenAccountsAsync(string bankUrl)
    {
        for (var i = 0; i < AccountsPerBank; i++)
        {
            using var response = await _http.PutAsJsonAsync($"{bankUrl}/accounts/{Account(i)}", new { openingSen = OpeningSen });
            response.EnsureSuccessStatusCode();
        }
    }

    public Dictionary<string, TransferRequest> MakeRequests(int count, int seed)
    {
        var random = new Random(seed);
        var requests = new Dictionary<string, TransferRequest>();
        for (var i = 0; i < count; i++)
        {
            var from = random.Next(banks.Length);
            var to = random.Next(10) == 0 ? from : (from + 1) % banks.Length; // 1 in 10 stays within one bank
            var payer = random.Next(AccountsPerBank);
            var payee = (payer + random.Next(1, AccountsPerBank)) % AccountsPerBank;
            requests[$"t{seed}-{i:D6}"] = new TransferRequest(
                banks[from], Account(payer),
                banks[to], random.Next(50) == 0 ? "closed-account" : Account(payee), // forces a refund
                random.Next(50) == 0 ? OpeningSen * 50 : random.Next(1, 20_001));    // forces a rejection
        }
        return requests;
    }

    public Task SendAllAsync(IReadOnlyDictionary<string, TransferRequest> requests, int clients) =>
        Parallel.ForEachAsync(requests, new ParallelOptions { MaxDegreeOfParallelism = clients },
            async (request, _) => await SendAsync(request.Key, request.Value));

    private async Task SendAsync(string id, TransferRequest request)
    {
        var timer = Stopwatch.StartNew();

        // An impatient customer: 1 in 20 taps "Pay" twice at the same moment.
        if (Random.Shared.Next(20) == 0) await Task.WhenAll(SubmitAsync(id, request), SubmitAsync(id, request));
        else await SubmitAsync(id, request);

        while (true)
        {
            try
            {
                var transfer = await _http.GetFromJsonAsync<Transfer>($"{switchUrl}/transfers/{id}", Json);
                if (transfer!.IsFinal)
                {
                    Finished.Add((transfer.State, timer.Elapsed.TotalMilliseconds));
                    return;
                }
            }
            catch (Exception e) when (e is HttpRequestException { StatusCode: null } or IOException or OperationCanceledException)
            {
                // The switch is down. Ask again.
            }
            await Task.Delay(20);
        }
    }

    /// <summary>Resends with the same key until the switch confirms it has saved the transfer.</summary>
    private async Task SubmitAsync(string id, TransferRequest request)
    {
        while (true)
        {
            try
            {
                using var message = new HttpRequestMessage(HttpMethod.Post, $"{submitUrl}/transfers");
                message.Headers.Add("Idempotency-Key", id);
                message.Content = JsonContent.Create(request);
                using var response = await _http.SendAsync(message);
                if (response.StatusCode == HttpStatusCode.Accepted) return;
                if ((int)response.StatusCode is >= 400 and < 500)
                    throw new InvalidOperationException($"{id} refused: {await response.Content.ReadAsStringAsync()}");
            }
            catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException)
            {
                // A lost request and a lost reply look the same from here, so send it again.
            }
            await Task.Delay(50);
        }
    }

    private static string Account(int i) => $"acc-{i:D3}";

    public void Dispose() => _http.Dispose();
}
