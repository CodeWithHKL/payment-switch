using System.Threading.Channels;

namespace Switch;

public record ProcessorOptions(TimeSpan DebitDeadline, int Workers = 32);

/// <summary>Drives each transfer to a final state, one durable step at a time.</summary>
public sealed class TransferProcessor(
    TransferStore store, IBankClient banks, ProcessorOptions options, TimeProvider clock, ILogger<TransferProcessor> log)
    : BackgroundService
{
    private readonly Channel<Transfer> _queue = Channel.CreateUnbounded<Transfer>();

    /// <summary>Queues a transfer. Call once per transfer: whoever takes it off the queue owns it.</summary>
    public void Enqueue(Transfer transfer) => _queue.Writer.TryWrite(transfer);

    /// <summary>Queues what a previous run left unfinished. Call before accepting requests.</summary>
    public int Recover()
    {
        var unfinished = store.Unfinished();
        unfinished.ForEach(Enqueue);
        return unfinished.Count;
    }

    /// <summary>
    /// Takes the next step and returns the updated transfer, or null if the bank gave no clear
    /// answer and the same step must be tried again.
    /// </summary>
    public async Task<Transfer?> StepAsync(Transfer transfer, CancellationToken cancel)
    {
        switch (transfer.State)
        {
            case TransferState.Debiting:
                // Giving up is safe here: the payee has nothing yet, and the reversal
                // either refunds the debit or stops it from ever being applied.
                if (clock.GetUtcNow() - transfer.CreatedAt > options.DebitDeadline)
                    return store.Advance(transfer, TransferState.Reversing, "debit_timeout");

                var debit = await banks.DebitAsync(transfer, cancel);
                return debit.Answer switch
                {
                    BankAnswer.Accepted => store.Advance(transfer, TransferState.Crediting),
                    BankAnswer.Rejected => store.Advance(transfer, TransferState.Rejected, debit.Reason),
                    _ => null,
                };

            case TransferState.Crediting:
                // No deadline here. An unanswered credit may have been paid, so refunding
                // the payer could create money. Keep asking until the bank says yes or no.
                var credit = await banks.CreditAsync(transfer, cancel);
                return credit.Answer switch
                {
                    BankAnswer.Accepted => store.Advance(transfer, TransferState.Completed),
                    BankAnswer.Rejected => store.Advance(transfer, TransferState.Reversing, credit.Reason),
                    _ => null,
                };

            case TransferState.Reversing:
                var reversal = await banks.ReverseAsync(transfer, cancel);
                return reversal.Answer == BankAnswer.Accepted ? store.Advance(transfer, TransferState.Reversed) : null;

            default:
                throw new InvalidOperationException($"{transfer.Id} is already {transfer.State}");
        }
    }

    protected override Task ExecuteAsync(CancellationToken stopping) =>
        Task.WhenAll(Enumerable.Range(0, options.Workers).Select(_ => WorkAsync(stopping)));

    private async Task WorkAsync(CancellationToken stopping)
    {
        await foreach (var queued in _queue.Reader.ReadAllAsync(stopping))
        {
            var transfer = queued;
            try
            {
                while (!transfer.IsFinal)
                {
                    if (await StepAsync(transfer, stopping) is not { } next)
                    {
                        _ = RetryLaterAsync(transfer, stopping);
                        break;
                    }
                    transfer = next;
                }
            }
            catch (Exception e) when (!stopping.IsCancellationRequested)
            {
                // Reload instead of trusting memory: the failed step may have been saved.
                log.LogError(e, "Step failed for {Id}", transfer.Id);
                if (store.Find(transfer.Id) is { IsFinal: false } saved) _ = RetryLaterAsync(saved, stopping);
            }
        }
    }

    /// <summary>Waits without holding a worker, so one dead bank cannot stall the others.</summary>
    private async Task RetryLaterAsync(Transfer transfer, CancellationToken stopping)
    {
        try
        {
            await Task.Delay(Random.Shared.Next(100, 400), stopping);
            Enqueue(transfer);
        }
        catch (OperationCanceledException)
        {
            // Shutting down. The transfer is on disk and Recover will pick it up.
        }
    }
}
