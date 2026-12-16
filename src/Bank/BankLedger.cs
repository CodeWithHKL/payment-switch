using Storage;

namespace Bank;

public record OperationResult(bool Accepted, string? Reason = null);

/// <summary>Thrown when an operation is repeated with a different account or amount.</summary>
public sealed class OperationMismatchException(string message) : Exception(message);

/// <summary>
/// A bank's double-entry ledger. Amounts are whole sen. Every operation posts entries that
/// sum to zero, and runs at most once per (transfer, kind): repeats get the recorded answer.
/// </summary>
public sealed class BankLedger(string path) : IDisposable
{
    /// <summary>Money owed to the other banks (positive) or by them (negative).</summary>
    public const string Settlement = "@settlement";

    /// <summary>The other side of opening balances.</summary>
    public const string Vault = "@vault";

    private readonly Database _db = new(path, """
        CREATE TABLE IF NOT EXISTS accounts (
            id      TEXT PRIMARY KEY,
            balance INTEGER NOT NULL
        );
        CREATE TABLE IF NOT EXISTS operations (
            transfer_id TEXT NOT NULL,
            kind        TEXT NOT NULL,
            account     TEXT NOT NULL,
            amount      INTEGER NOT NULL,
            accepted    INTEGER NOT NULL,
            reason      TEXT,
            PRIMARY KEY (transfer_id, kind)
        );
        CREATE TABLE IF NOT EXISTS entries (
            seq         INTEGER PRIMARY KEY,
            transfer_id TEXT NOT NULL,
            kind        TEXT NOT NULL,
            account     TEXT NOT NULL REFERENCES accounts (id),
            amount      INTEGER NOT NULL
        );
        INSERT OR IGNORE INTO accounts VALUES ('@settlement', 0), ('@vault', 0);
        """);

    /// <summary>Creates an account. Opening one that already exists changes nothing.</summary>
    public void OpenAccount(string account, long openingBalance) => _db.Transaction(() =>
    {
        var created = _db.Execute("INSERT OR IGNORE INTO accounts VALUES ($1, 0)", account) == 1;
        if (created && openingBalance > 0) Post($"open:{account}", "open", Vault, account, openingBalance);
        return created;
    });

    public long? GetBalance(string account) =>
        _db.Query("SELECT balance FROM accounts WHERE id = $1", r => (long?)r.GetInt64(0), account).SingleOrDefault();

    public OperationResult Debit(string transferId, string account, long amount) =>
        Once(transferId, "debit", account, amount, () =>
        {
            // A reversal that got here first cancels this debit, however late it arrives.
            if (Find(transferId, "reversal") is not null) return "already_reversed";
            if (CustomerBalance(account) is not { } balance) return "unknown_account";
            if (balance < amount) return "insufficient_funds";
            Post(transferId, "debit", account, Settlement, amount);
            return null;
        });

    public OperationResult Credit(string transferId, string account, long amount) =>
        Once(transferId, "credit", account, amount, () =>
        {
            if (CustomerBalance(account) is null) return "unknown_account";
            Post(transferId, "credit", Settlement, account, amount);
            return null;
        });

    /// <summary>
    /// Undoes the debit if it happened. If it has not been seen, recording the reversal is
    /// what blocks it, so the caller can safely give up on a debit that never answered.
    /// </summary>
    public OperationResult Reverse(string transferId) =>
        Once(transferId, "reversal", "", 0, () =>
        {
            if (Find(transferId, "debit") is { Accepted: true } debit)
                Post(transferId, "reversal", Settlement, debit.Account, debit.Amount);
            return null;
        });

    /// <summary>
    /// Runs <paramref name="apply"/> (which returns a rejection reason, or null) and records the
    /// answer in the same transaction. Rejections are recorded too: a retry must not succeed
    /// just because the balance changed in between.
    /// </summary>
    private OperationResult Once(string transferId, string kind, string account, long amount, Func<string?> apply) =>
        _db.Transaction(() =>
        {
            if (Find(transferId, kind) is { } previous)
            {
                if (previous.Account != account || previous.Amount != amount)
                    throw new OperationMismatchException($"{kind} {transferId} was already used with other details");
                return new OperationResult(previous.Accepted, previous.Reason);
            }

            var reason = apply();
            _db.Execute("INSERT INTO operations VALUES ($1, $2, $3, $4, $5, $6)",
                transferId, kind, account, amount, reason is null, reason);
            return new OperationResult(reason is null, reason);
        });

    private void Post(string transferId, string kind, string from, string to, long amount)
    {
        foreach (var (account, change) in new[] { (from, -amount), (to, amount) })
        {
            _db.Execute("INSERT INTO entries (transfer_id, kind, account, amount) VALUES ($1, $2, $3, $4)",
                transferId, kind, account, change);
            _db.Execute("UPDATE accounts SET balance = balance + $2 WHERE id = $1", account, change);
        }
    }

    private long? CustomerBalance(string account) => account.StartsWith('@') ? null : GetBalance(account);

    private sealed record Operation(string Account, long Amount, bool Accepted, string? Reason);

    private Operation? Find(string transferId, string kind) => _db.Query(
        "SELECT account, amount, accepted, reason FROM operations WHERE transfer_id = $1 AND kind = $2",
        r => new Operation(r.GetString(0), r.GetInt64(1), r.GetBoolean(2), r.IsDBNull(3) ? null : r.GetString(3)),
        transferId, kind).SingleOrDefault();

    public void Dispose() => _db.Dispose();
}
