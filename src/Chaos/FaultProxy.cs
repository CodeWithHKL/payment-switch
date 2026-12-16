using System.Collections.Concurrent;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Chaos;

public record FaultOptions(double Rate, int Seed, TimeSpan Timeout, TimeSpan DebitDeadline, bool Sabotage);

/// <summary>
/// An unreliable network. Transfers travel from the client to the switch and on to the banks
/// through it, so the services contain no test code.
/// </summary>
public sealed class FaultProxy(IReadOnlyDictionary<string, string> targets, FaultOptions options) : IAsyncDisposable
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private readonly Random _random = new(options.Seed);
    private readonly ConcurrentDictionary<string, int> _injected = new();
    private WebApplication? _app;
    private int _inFlight;
    private int _sabotaged;

    public IReadOnlyDictionary<string, int> Injected => _injected;

    public async Task StartAsync(string url)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        _app = builder.Build();
        _app.Urls.Add(url);
        _app.Map("/{target}/{**path}", HandleAsync);
        await _app.StartAsync();
    }

    /// <summary>Waits until every delayed message has been delivered.</summary>
    public async Task DrainAsync()
    {
        while (Volatile.Read(ref _inFlight) > 0) await Task.Delay(50);
    }

    private async Task HandleAsync(HttpContext context, string target, string path)
    {
        Interlocked.Increment(ref _inFlight);
        try
        {
            using var buffer = new MemoryStream();
            await context.Request.Body.CopyToAsync(buffer);
            var message = new Message(context.Request.Method, target, path, buffer.ToArray(),
                context.Request.ContentType, context.Request.Headers["Idempotency-Key"]);

            switch (PickFault(message))
            {
                case "request lost":
                    context.Abort();
                    break;
                case "reply lost":
                    await ForwardAsync(message);
                    context.Abort();
                    break;
                case "duplicated":
                    var replies = await Task.WhenAll(ForwardAsync(message), ForwardAsync(message));
                    await ReplyAsync(context, replies[0]);
                    break;
                case "delayed":
                    await Task.Delay(options.Timeout * (2 * Roll()));
                    await ReplyAsync(context, await ForwardAsync(message));
                    break;
                case "debit held past deadline":
                    await Task.Delay(options.DebitDeadline + options.Timeout * 2);
                    await ReplyAsync(context, await ForwardAsync(message));
                    break;
                default:
                    await ReplyAsync(context, await ForwardAsync(message));
                    break;
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            // The caller gave up waiting, which is the point.
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
        }
    }

    private string? PickFault(Message message)
    {
        if (options.Rate <= 0) return null;

        // For about 1 transfer in 200, hold every debit attempt until the switch has given up.
        // The debits then arrive after the reversal, which is the hardest ordering to get right.
        string? fault = null;
        if (message.Path.EndsWith("/debit") && StableHash(message.Path) % 200 == 0) fault = "debit held past deadline";
        else if (Roll() < options.Rate)
            fault = (int)(Roll() * 4) switch { 0 => "request lost", 1 => "reply lost", 2 => "duplicated", _ => "delayed" };

        if (fault is not null) _injected.AddOrUpdate(fault, 1, (_, n) => n + 1);
        return fault;
    }

    private async Task<(int Status, byte[] Body)> ForwardAsync(Message message)
    {
        var path = message.Path;
        if (options.Sabotage && message.Target != "switch")
        {
            // Give every attempt its own id, as a switch without idempotency keys would.
            var parts = path.Split('/'); // transfers/{id}/{kind}
            path = $"{parts[0]}/{parts[1]}_{Interlocked.Increment(ref _sabotaged)}/{parts[2]}";
        }

        using var request = new HttpRequestMessage(new HttpMethod(message.Method), $"{targets[message.Target]}/{path}");
        request.Content = new ByteArrayContent(message.Body);
        if (message.ContentType is not null) request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(message.ContentType);
        if (message.Key is not null) request.Headers.Add("Idempotency-Key", message.Key);

        try
        {
            using var response = await _http.SendAsync(request);
            return ((int)response.StatusCode, await response.Content.ReadAsByteArrayAsync());
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException)
        {
            return (StatusCodes.Status502BadGateway, []); // The target is down.
        }
    }

    private static async Task ReplyAsync(HttpContext context, (int Status, byte[] Body) reply)
    {
        context.Response.StatusCode = reply.Status;
        context.Response.ContentType = "application/json";
        await context.Response.Body.WriteAsync(reply.Body, context.RequestAborted);
    }

    private double Roll()
    {
        lock (_random) return _random.NextDouble();
    }

    // string.GetHashCode changes on every run, so it cannot be used with a seed.
    private static uint StableHash(string text) => text.Aggregate(2166136261u, (hash, c) => unchecked((hash ^ c) * 16777619));

    public async ValueTask DisposeAsync()
    {
        if (_app is not null) await _app.DisposeAsync();
        _http.Dispose();
    }

    private sealed record Message(string Method, string Target, string Path, byte[] Body, string? ContentType, string? Key);
}
