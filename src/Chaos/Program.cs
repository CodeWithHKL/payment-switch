using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Chaos;
using Microsoft.Extensions.Configuration;

string[] bankNames = ["KOPI", "TEH"];

var config = new ConfigurationBuilder().AddCommandLine(args).Build();
var count = config.GetValue("transfers", 1_000);
var clients = config.GetValue("clients", 64);
var faultRate = config.GetValue("faults", 0.10);
var killEveryMs = config.GetValue("killEveryMs", 2_000); // 0 turns kills off
var seed = config.GetValue("seed", 1);
var sabotage = config.GetValue("sabotage", false);
var bankTimeout = TimeSpan.FromMilliseconds(500);
var debitDeadline = TimeSpan.FromSeconds(3);

var runDir = Path.Combine(Path.GetTempPath(), "payment-switch", $"{DateTime.Now:yyyyMMdd-HHmmss}-{Environment.ProcessId}");
Directory.CreateDirectory(runDir);
string DbPath(string name) => Path.Combine(runDir, $"{name}.db");

Console.WriteLine($"{count:N0} transfers, {clients} clients, {faultRate * 100:N0}% network faults, " +
                  $"{(killEveryMs > 0 ? $"a kill about every {killEveryMs} ms" : "no kills")}, seed {seed}{(sabotage ? ", SABOTAGED" : "")}");
Console.WriteLine($"Databases and logs: {runDir}\n");

// Each service runs in its own process, and transfers travel through the faulty network.
var ports = FreePorts(4);
var proxyUrl = $"http://127.0.0.1:{ports[0]}";
var urls = new Dictionary<string, string> { ["switch"] = $"http://127.0.0.1:{ports[1]}" };
for (var i = 0; i < bankNames.Length; i++) urls[bankNames[i]] = $"http://127.0.0.1:{ports[i + 2]}";

var services = bankNames
    .Select(bank => new ServiceProcess(bank, "Bank.dll", urls[bank], Path.Combine(runDir, $"{bank}.log"), "--db", DbPath(bank)))
    .Append(new ServiceProcess("switch", "Switch.dll", urls["switch"], Path.Combine(runDir, "switch.log"),
        ["--db", DbPath("switch"),
         "--bankTimeoutMs", $"{bankTimeout.TotalMilliseconds}", "--debitDeadlineMs", $"{debitDeadline.TotalMilliseconds}",
         .. bankNames.Select(bank => $"--banks:{bank}={proxyUrl}/{bank}")]))
    .ToList();

using var customers = new Customers($"{proxyUrl}/switch", urls["switch"], bankNames);
var requests = customers.MakeRequests(count, seed);
var kills = new Dictionary<string, int>();
var elapsed = new Stopwatch();

await using (var proxy = new FaultProxy(urls, new FaultOptions(faultRate, seed, bankTimeout, debitDeadline, sabotage)))
{
    try
    {
        await proxy.StartAsync(proxyUrl);
        await Task.WhenAll(services.Select(s => s.StartAsync()));
        foreach (var bank in bankNames) await customers.OpenAccountsAsync(urls[bank]);

        using var stopKilling = new CancellationTokenSource();
        var killer = killEveryMs > 0 ? KillLoopAsync(stopKilling.Token) : Task.CompletedTask;

        elapsed.Start();
        var load = customers.SendAllAsync(requests, clients);
        while (await Task.WhenAny(load, Task.Delay(5_000)) != load)
        {
            if (killer.IsFaulted) await killer; // A service failed to restart.
            Console.WriteLine($"  {elapsed.Elapsed.TotalSeconds,4:N0} s  {customers.Finished.Count,7:N0} finished");
        }
        await load;
        elapsed.Stop();

        stopKilling.Cancel();
        await killer;
        await proxy.DrainAsync(); // Late messages must land before the books are checked.
    }
    finally
    {
        services.ForEach(s => s.Dispose());
    }

    var times = customers.Finished.Select(f => f.Ms).Order().ToList();
    double Percentile(double p) => times.Count == 0 ? 0 : times[(int)((times.Count - 1) * p)];

    Console.WriteLine($"\nFinished in {elapsed.Elapsed.TotalSeconds:N1} s ({times.Count / elapsed.Elapsed.TotalSeconds:N0} transfers/s), " +
                      $"p50 {Percentile(0.50):N0} ms, p99 {Percentile(0.99):N0} ms");
    Console.WriteLine($"  Outcomes  {List(customers.Finished.CountBy(f => f.State.ToString()))}");
    Console.WriteLine($"  Faults    {List(proxy.Injected)}");
    Console.WriteLine($"  Kills     {List(kills)}");
}

var checks = Audit.Run(DbPath("switch"), bankNames.ToDictionary(b => b, DbPath), requests, customers.OpeningTotal);
Console.WriteLine("\nAudit");
foreach (var check in checks) Console.WriteLine($"  {(check.Passed ? "PASS" : "FAIL")}  {check.Name}: {check.Detail}");

var passed = checks.All(c => c.Passed);
Console.WriteLine(passed ? "\nEvery sen is accounted for." : "\nTHE BOOKS DO NOT BALANCE.");
return passed ? 0 : 1;

async Task KillLoopAsync(CancellationToken stop)
{
    var random = new Random(seed);
    while (true)
    {
        try
        {
            await Task.Delay(random.Next(killEveryMs / 2, killEveryMs * 3 / 2), stop);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        var victim = services[random.Next(services.Count)];
        victim.Kill();
        kills[victim.Name] = kills.GetValueOrDefault(victim.Name) + 1;
        await Task.Delay(random.Next(0, 500), CancellationToken.None);
        await victim.StartAsync();
    }
}

static string List(IEnumerable<KeyValuePair<string, int>> counts)
{
    var text = string.Join(", ", counts.OrderBy(c => c.Key).Select(c => $"{c.Key} {c.Value:N0}"));
    return text.Length == 0 ? "none" : text;
}

static int[] FreePorts(int n)
{
    var listeners = Enumerable.Range(0, n).Select(_ => new TcpListener(IPAddress.Loopback, 0)).ToList();
    listeners.ForEach(l => l.Start());
    var ports = listeners.Select(l => ((IPEndPoint)l.LocalEndpoint).Port).ToArray();
    listeners.ForEach(l => l.Stop());
    return ports;
}
