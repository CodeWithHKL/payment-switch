using Bank;
using Chaos;
using Switch;

namespace PaymentSwitch.Tests;

/// <summary>An audit that cannot fail proves nothing, so most of these break the books on purpose.</summary>
public sealed class AuditTests : IDisposable
{
    private static readonly TransferRequest Request = new("KOPI", "ali", "TEH", "siti", 500);

    private readonly TempFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    [Fact]
    public void Correct_books_pass() => Assert.Empty(FailuresAfter((_, _) => { }));

    [Fact]
    public void Double_credit_is_caught()
    {
        var failures = FailuresAfter((_, teh) => teh.Credit("t1-again", "siti", 500));

        Assert.Contains("No money was created or lost", failures);
        Assert.Contains("Each transfer moved money exactly as its state says", failures);
        Assert.Contains("The switch and the banks agree on settlement", failures);
    }

    [Fact]
    public void Wrong_refund_is_caught()
    {
        var failures = FailuresAfter((kopi, _) => kopi.Reverse("t1"));

        Assert.Contains("No money was created or lost", failures);
        Assert.Contains("Each transfer moved money exactly as its state says", failures);
    }

    [Fact]
    public void Errors_that_cancel_out_are_still_caught()
    {
        // Total money is unchanged, but ali was charged twice and siti was paid twice.
        var failures = FailuresAfter((kopi, teh) =>
        {
            kopi.Debit("t1-again", "ali", 500);
            teh.Credit("t1-again", "siti", 500);
        });

        Assert.DoesNotContain("No money was created or lost", failures);
        Assert.Contains("Each transfer moved money exactly as its state says", failures);
    }

    /// <summary>Completes one good transfer, lets the caller tamper, and returns the failed checks.</summary>
    private List<string> FailuresAfter(Action<BankLedger, BankLedger> tamper)
    {
        using (var kopi = new BankLedger(_folder.File("kopi.db")))
        using (var teh = new BankLedger(_folder.File("teh.db")))
        using (var store = new TransferStore(_folder.File("switch.db")))
        {
            kopi.OpenAccount("ali", 1_000);
            teh.OpenAccount("siti", 1_000);
            kopi.Debit("t1", "ali", 500);
            teh.Credit("t1", "siti", 500);
            var transfer = store.GetOrCreate("t1", Request, DateTimeOffset.UnixEpoch).Transfer;
            store.Advance(store.Advance(transfer, TransferState.Crediting), TransferState.Completed);
            tamper(kopi, teh);
        }

        return Audit.Run(_folder.File("switch.db"),
                new Dictionary<string, string> { ["KOPI"] = _folder.File("kopi.db"), ["TEH"] = _folder.File("teh.db") },
                new Dictionary<string, TransferRequest> { ["t1"] = Request }, openingTotal: 2_000)
            .Where(c => !c.Passed).Select(c => c.Name).ToList();
    }
}
