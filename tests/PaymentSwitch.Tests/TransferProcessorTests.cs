using Microsoft.Extensions.Logging.Abstractions;
using Switch;

namespace PaymentSwitch.Tests;

public sealed class TransferProcessorTests : IDisposable
{
    private static readonly TransferRequest Request = new("KOPI", "ali", "TEH", "siti", 500);
    private static readonly BankReply Accepted = new(BankAnswer.Accepted);
    private static readonly BankReply Unknown = new(BankAnswer.Unknown);

    private readonly TempFolder _folder = new();
    private readonly FakeBanks _banks = new();
    private readonly FakeClock _clock = new();
    private TransferStore _store;

    public TransferProcessorTests() => _store = new TransferStore(_folder.File("switch.db"));

    public void Dispose()
    {
        _store.Dispose();
        _folder.Dispose();
    }

    [Fact]
    public async Task Accepted_transfer_completes_and_updates_settlement()
    {
        var transfer = await RunAsync(Create());

        Assert.Equal(TransferState.Completed, transfer.State);
        Assert.Equal(["debit", "credit"], _banks.Calls);
        Assert.Equal(new Dictionary<string, long> { ["KOPI"] = 500, ["TEH"] = -500 }, _store.Positions());
    }

    [Fact]
    public async Task Rejected_debit_ends_the_transfer()
    {
        _banks.Debit = new BankReply(BankAnswer.Rejected, "insufficient_funds");

        var transfer = await RunAsync(Create());

        Assert.Equal((TransferState.Rejected, "insufficient_funds"), (transfer.State, transfer.Reason));
        Assert.Equal(["debit"], _banks.Calls);
    }

    [Fact]
    public async Task Rejected_credit_refunds_the_payer()
    {
        _banks.Credit = new BankReply(BankAnswer.Rejected, "unknown_account");

        var transfer = await RunAsync(Create());

        Assert.Equal((TransferState.Reversed, "unknown_account"), (transfer.State, transfer.Reason));
        Assert.Equal(["debit", "credit", "reversal"], _banks.Calls);
        Assert.Empty(_store.Positions());
    }

    [Fact]
    public async Task Unanswered_debit_is_reversed_after_the_deadline()
    {
        _banks.Debit = Unknown;
        var transfer = await RunAsync(Create());
        Assert.Equal(TransferState.Debiting, transfer.State);

        _clock.Now += TimeSpan.FromMinutes(1);
        transfer = await RunAsync(transfer);

        Assert.Equal((TransferState.Reversed, "debit_timeout"), (transfer.State, transfer.Reason));
    }

    [Fact]
    public async Task Unanswered_credit_is_never_reversed()
    {
        _banks.Credit = Unknown;
        var transfer = await RunAsync(Create());
        _clock.Now += TimeSpan.FromDays(1);
        transfer = await RunAsync(transfer);

        Assert.Equal(TransferState.Crediting, transfer.State);
        Assert.DoesNotContain("reversal", _banks.Calls);

        _banks.Credit = Accepted;
        Assert.Equal(TransferState.Completed, (await RunAsync(transfer)).State);
    }

    [Fact]
    public async Task Restarted_switch_resumes_from_the_saved_step()
    {
        _banks.Credit = Unknown;
        await RunAsync(Create());

        _store.Dispose();
        _store = new TransferStore(_folder.File("switch.db"));
        _banks.Calls.Clear();
        _banks.Credit = Accepted;
        var transfer = await RunAsync(Assert.Single(_store.Unfinished()));

        Assert.Equal(TransferState.Completed, transfer.State);
        Assert.Equal(["credit"], _banks.Calls);
    }

    [Fact]
    public void Same_key_returns_the_first_transfer()
    {
        var (first, created) = _store.GetOrCreate("t1", Request, _clock.Now);
        var (second, createdAgain) = _store.GetOrCreate("t1", Request with { AmountSen = 999 }, _clock.Now);

        Assert.True(created);
        Assert.False(createdAgain);
        Assert.Equal(first, second);
    }

    [Fact]
    public void Stale_step_cannot_overwrite_a_newer_state()
    {
        var transfer = Create();
        _store.Advance(transfer, TransferState.Crediting);

        Assert.Throws<InvalidOperationException>(() => _store.Advance(transfer, TransferState.Rejected));
        Assert.Equal(TransferState.Crediting, _store.Find("t1")!.State);
    }

    private Transfer Create() => _store.GetOrCreate("t1", Request, _clock.Now).Transfer;

    /// <summary>Steps until the transfer is final or a bank gives no answer.</summary>
    private async Task<Transfer> RunAsync(Transfer transfer)
    {
        using var processor = new TransferProcessor(_store, _banks, new ProcessorOptions(TimeSpan.FromSeconds(10)),
            _clock, NullLogger<TransferProcessor>.Instance);
        while (!transfer.IsFinal && await processor.StepAsync(transfer, CancellationToken.None) is { } next) transfer = next;
        return transfer;
    }

    private sealed class FakeClock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FakeBanks : IBankClient
    {
        public BankReply Debit = Accepted, Credit = Accepted;
        public readonly List<string> Calls = [];

        public Task<BankReply> DebitAsync(Transfer t, CancellationToken c) => Answer("debit", Debit);
        public Task<BankReply> CreditAsync(Transfer t, CancellationToken c) => Answer("credit", Credit);
        public Task<BankReply> ReverseAsync(Transfer t, CancellationToken c) => Answer("reversal", Accepted);

        private Task<BankReply> Answer(string call, BankReply reply)
        {
            Calls.Add(call);
            return Task.FromResult(reply);
        }
    }
}
