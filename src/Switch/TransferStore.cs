using Microsoft.Data.Sqlite;
using Storage;

namespace Switch;

/// <summary>The switch's durable record of every transfer and of what each bank owes.</summary>
public sealed class TransferStore(string path) : IDisposable
{
    private const string Columns = "id, from_bank, from_account, to_bank, to_account, amount, state, reason, created_at";

    private readonly Database _db = new(path, """
        CREATE TABLE IF NOT EXISTS transfers (
            id           TEXT PRIMARY KEY,
            from_bank    TEXT NOT NULL,
            from_account TEXT NOT NULL,
            to_bank      TEXT NOT NULL,
            to_account   TEXT NOT NULL,
            amount       INTEGER NOT NULL,
            state        TEXT NOT NULL,
            reason       TEXT,
            created_at   INTEGER NOT NULL
        );
        CREATE INDEX IF NOT EXISTS transfers_unfinished ON transfers (state)
            WHERE state IN ('Debiting', 'Crediting', 'Reversing');
        CREATE TABLE IF NOT EXISTS settlement (
            transfer_id TEXT NOT NULL REFERENCES transfers (id),
            bank        TEXT NOT NULL,
            amount      INTEGER NOT NULL
        );
        """);

    /// <summary>Saves a new transfer, or returns the existing one if the id was already used.</summary>
    public (Transfer Transfer, bool Created) GetOrCreate(string id, TransferRequest request, DateTimeOffset now) =>
        _db.Transaction(() =>
        {
            if (Find(id) is { } existing) return (existing, false);
            _db.Execute($"INSERT INTO transfers ({Columns}) VALUES ($1, $2, $3, $4, $5, $6, 'Debiting', NULL, $7)",
                id, request.FromBank, request.FromAccount, request.ToBank, request.ToAccount, request.AmountSen,
                now.ToUnixTimeMilliseconds());
            return (Find(id)!, true);
        });

    public Transfer? Find(string id) =>
        _db.Query($"SELECT {Columns} FROM transfers WHERE id = $1", Read, id).SingleOrDefault();

    public List<Transfer> Unfinished() =>
        _db.Query($"SELECT {Columns} FROM transfers WHERE state IN ('Debiting', 'Crediting', 'Reversing')", Read);

    /// <summary>
    /// Moves a transfer to its next state. Completing it also records what the banks owe, in the
    /// same transaction. Fails if the transfer is not in the state the caller last saw.
    /// </summary>
    public Transfer Advance(Transfer transfer, TransferState next, string? reason = null) => _db.Transaction(() =>
    {
        reason ??= transfer.Reason;
        var updated = _db.Execute("UPDATE transfers SET state = $3, reason = $4 WHERE id = $1 AND state = $2",
            transfer.Id, transfer.State.ToString(), next.ToString(), reason);
        if (updated != 1) throw new InvalidOperationException($"{transfer.Id} is no longer {transfer.State}");

        if (next == TransferState.Completed)
        {
            var request = transfer.Request;
            _db.Execute("INSERT INTO settlement VALUES ($1, $2, $3), ($1, $4, $5)",
                transfer.Id, request.FromBank, request.AmountSen, request.ToBank, -request.AmountSen);
        }

        return transfer with { State = next, Reason = reason };
    });

    /// <summary>Net amount each bank owes the others. Always sums to zero.</summary>
    public Dictionary<string, long> Positions() =>
        _db.Query("SELECT bank, SUM(amount) FROM settlement GROUP BY bank", r => (r.GetString(0), r.GetInt64(1)))
            .ToDictionary(row => row.Item1, row => row.Item2);

    public Dictionary<string, long> CountByState() =>
        _db.Query("SELECT state, COUNT(*) FROM transfers GROUP BY state", r => (r.GetString(0), r.GetInt64(1)))
            .ToDictionary(row => row.Item1, row => row.Item2);

    private static Transfer Read(SqliteDataReader r) => new(
        r.GetString(0),
        new TransferRequest(r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetInt64(5)),
        Enum.Parse<TransferState>(r.GetString(6)),
        r.IsDBNull(7) ? null : r.GetString(7),
        DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(8)));

    public void Dispose() => _db.Dispose();
}
