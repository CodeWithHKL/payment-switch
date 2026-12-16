using Bank;
using Storage;
using Switch;

namespace Chaos;

public record Check(string Name, bool Passed, string Detail);

/// <summary>
/// Reads the database files directly and works out, from the ledger entries alone, whether any
/// money was lost, created or moved twice. It never asks the services for their opinion.
/// </summary>
public static class Audit
{
    private sealed record Entry(string Bank, string TransferId, string Kind, string Account, long Amount);

    public static List<Check> Run(
        string switchDb, IReadOnlyDictionary<string, string> bankDbs,
        IReadOnlyDictionary<string, TransferRequest> submitted, long openingTotal)
    {
        var checks = new List<Check>();
        void Expect(string name, IEnumerable<string> problems, string ok)
        {
            var found = problems.ToList();
            checks.Add(new Check(name, found.Count == 0, found.Count == 0 ? ok : $"{found.Count:N0} problem(s), e.g. {found[0]}"));
        }

        using var store = new TransferStore(switchDb);
        var transfers = submitted.ToDictionary(s => s.Key, s => store.Find(s.Key));
        var entries = new List<Entry>();
        var balances = new Dictionary<(string Bank, string Account), long>();
        foreach (var (bank, path) in bankDbs)
        {
            using var db = new Database(path);
            entries.AddRange(db.Query("SELECT transfer_id, kind, account, amount FROM entries",
                r => new Entry(bank, r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt64(3))));
            foreach (var (account, balance) in db.Query("SELECT id, balance FROM accounts", r => (r.GetString(0), r.GetInt64(1))))
                balances[(bank, account)] = balance;
        }

        Expect("Every transfer reached a final state",
            transfers.Where(t => t.Value is not { IsFinal: true }).Select(t => $"{t.Key} is {t.Value?.State.ToString() ?? "missing"}"),
            $"{transfers.Count:N0} transfers");

        Expect("Every transfer was recorded as requested",
            transfers.Where(t => t.Value is { } saved && saved.Request != submitted[t.Key]).Select(t => t.Key),
            "amounts and accounts match");

        var customerTotal = balances.Where(b => !b.Key.Account.StartsWith('@')).Sum(b => b.Value);
        Expect("No money was created or lost",
            customerTotal == openingTotal ? [] : [$"customers hold {Rm(customerTotal)}, expected {Rm(openingTotal)}"],
            $"customers still hold {Rm(openingTotal)}");

        // Comparing each transfer's exact entries catches errors that cancel out in the totals.
        var movements = entries.Where(e => e.Kind != "open" && !e.Account.StartsWith('@')).ToLookup(e => e.TransferId);
        Expect("Each transfer moved money exactly as its state says",
            transfers.Where(t => t.Value is { IsFinal: true } && !MovedAsExpected(t.Value, movements[t.Key]))
                .Select(t => $"{t.Key} ({t.Value!.State}) has {Describe(movements[t.Key])}")
                .Concat(movements.Where(m => !submitted.ContainsKey(m.Key)).Select(m => $"{m.Key} was never submitted but has {Describe(m)}")),
            "no double debits, double credits or missing refunds");

        Expect("Every ledger operation sums to zero",
            entries.GroupBy(e => (e.Bank, e.TransferId, e.Kind)).Where(g => g.Sum(e => e.Amount) != 0).Select(g => g.Key.ToString()),
            $"{entries.Count:N0} entries");

        var entryTotals = entries.GroupBy(e => (e.Bank, e.Account)).ToDictionary(g => g.Key, g => g.Sum(e => e.Amount));
        Expect("Balances match the ledger and none is overdrawn",
            balances.Where(b => b.Value != entryTotals.GetValueOrDefault(b.Key) || (b.Value < 0 && !b.Key.Account.StartsWith('@')))
                .Select(b => $"{b.Key} holds {Rm(b.Value)}"),
            $"{balances.Count:N0} accounts");

        var positions = store.Positions();
        Expect("The switch and the banks agree on settlement",
            bankDbs.Keys.Where(bank => positions.GetValueOrDefault(bank) != balances[(bank, BankLedger.Settlement)])
                .Select(bank => $"{bank}: switch says {Rm(positions.GetValueOrDefault(bank))}, bank says {Rm(balances[(bank, BankLedger.Settlement)])}"),
            string.Join(", ", bankDbs.Keys.Select(bank => $"{bank} owes {Rm(positions.GetValueOrDefault(bank))}")));

        return checks;
    }

    private static bool MovedAsExpected(Transfer transfer, IEnumerable<Entry> actual)
    {
        var r = transfer.Request;
        var debit = new Entry(r.FromBank, transfer.Id, "debit", r.FromAccount, -r.AmountSen);
        var refund = new Entry(r.FromBank, transfer.Id, "reversal", r.FromAccount, r.AmountSen);
        var credit = new Entry(r.ToBank, transfer.Id, "credit", r.ToAccount, r.AmountSen);
        var moved = actual.OrderBy(e => e.Kind, StringComparer.Ordinal).ToList(); // credit, debit, reversal

        return transfer.State switch
        {
            TransferState.Completed => moved.SequenceEqual([credit, debit]),
            TransferState.Rejected => moved.Count == 0,
            // A debit that timed out may never have been applied.
            TransferState.Reversed => moved.Count == 0 || moved.SequenceEqual([debit, refund]),
            _ => false,
        };
    }

    private static string Describe(IEnumerable<Entry> entries)
    {
        var text = string.Join(", ", entries.Select(e => $"{e.Kind} {Rm(e.Amount)}"));
        return text.Length == 0 ? "no entries" : text;
    }

    private static string Rm(long sen) => FormattableString.Invariant($"RM {sen / 100m:N2}");
}
