namespace Switch;

/// <summary>
/// The first three states name the work still to do, so a restarted switch knows how to
/// carry on from the state alone. The last three are final.
/// </summary>
public enum TransferState { Debiting, Crediting, Reversing, Completed, Rejected, Reversed }

public record TransferRequest(string FromBank, string FromAccount, string ToBank, string ToAccount, long AmountSen);

public record Transfer(string Id, TransferRequest Request, TransferState State, string? Reason, DateTimeOffset CreatedAt)
{
    public bool IsFinal => State >= TransferState.Completed;
}
