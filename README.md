# Payment Switch

[![C#, .NET, SQLite and GitHub Actions](https://skillicons.dev/icons?i=cs,dotnet,sqlite,githubactions)](https://skillicons.dev)

An instant payment switch in C# and .NET 10, similar in idea to DuitNow. It moves money between
two simulated banks while the network drops, delays and duplicates messages and processes are
killed at random. An independent audit then checks that every sen is accounted for.

**Result: 10,000 transfers, 3,573 injected network faults and 33 process kills, with no money
lost, created or moved twice.**

```
Finished in 92.9 s (108 transfers/s), p50 435 ms, p99 2,006 ms
  Outcomes  Completed 9,098, Rejected 672, Reversed 230
  Faults    debit held past deadline 204, delayed 828, duplicated 819, reply lost 824, request lost 898
  Kills     KOPI 14, switch 11, TEH 8

Audit
  PASS  Every transfer reached a final state: 10,000 transfers
  PASS  Every transfer was recorded as requested: amounts and accounts match
  PASS  No money was created or lost: customers still hold RM 200,000.00
  PASS  Each transfer moved money exactly as its state says: no double debits, double credits or missing refunds
  PASS  Every ledger operation sums to zero: 37,512 entries
  PASS  Balances match the ledger and none is overdrawn: 204 accounts
  PASS  The switch and the banks agree on settlement: KOPI owes RM 19,982.57, TEH owes RM -19,982.57

Every sen is accounted for.
```

## The problem

The switch asks a bank to debit RM 50 and gets no reply. Did the bank take the money? The request,
the reply or the bank itself may have been lost, and they all look the same from outside. Sending
the request again could charge the customer twice. Giving up could lose their money.

## How it works

```
                  ┌───────── fault proxy ─────────┐
customers ───────►│ ──► switch ──► (proxy again) ─│──► bank KOPI ──► kopi.db
                  │     switch.db                 │──► bank TEH  ──► teh.db
                  └───────────────────────────────┘
                          chaos runner: sends load, kills processes, audits the .db files
```

The switch saves a transfer's state before every step. The state names the work still to do, so a
restarted switch carries on from where it stopped.

```
Debiting ──accepted──► Crediting ──accepted──► Completed
   │  │                    │
   │  └─rejected► Rejected └─rejected─┐
   └──no answer by the deadline───────┴──► Reversing ──► Reversed
```

| Problem | Rule |
|---|---|
| A message is repeated | Each bank records the answer to every operation in the same transaction that moves the money. A repeat gets the recorded answer. |
| A debit gets no answer | Ask again with the same id. After the deadline, reverse it. |
| A debit arrives *after* its reversal | The reversal is recorded even when there is nothing to reverse, and it blocks the late debit. |
| A credit gets no answer | Never reverse it, because the payee may already have been paid. Keep asking until the bank says yes or no. |
| A process dies | Commits wait for the disk (`synchronous = FULL`) before any reply is sent. |
| A customer taps "Pay" twice | The `Idempotency-Key` header identifies the transfer. Using it for different details returns 422. |

Both the banks and the switch keep double-entry records. Amounts are whole sen, never floating point.

## Does the audit catch real bugs?

An audit that always passes proves nothing, so I broke the system on purpose.

| What I broke | Audit result |
|---|---|
| `--sabotage true`: every attempt gets a new id, as if there were no idempotency keys | **Fails.** RM 921.87 missing after 1,000 transfers |
| Removed the rule that blocks a debit arriving after its reversal | **Fails.** RM 342.56 missing after 2,000 transfers, and it names the 3 transfers responsible |

## Run it

Needs only the [.NET 10 SDK](https://dotnet.microsoft.com/download). There is no Docker and no
database server.

```bash
dotnet test
dotnet run -c Release --project src/Chaos -- --transfers 10000
```

| Option | Default | Meaning |
|---|---|---|
| `--transfers` | 1000 | Number of transfers |
| `--clients` | 64 | Customers sending at the same time |
| `--faults` | 0.10 | Chance that a message is lost, delayed or duplicated |
| `--killEveryMs` | 2000 | Average time between kills, 0 for none |
| `--seed` | 1 | Seed for the transfers and faults. Timing still varies between runs |
| `--sabotage` | false | Break idempotency to see the audit fail |

To use the services by hand, start each in its own terminal:

```bash
dotnet run --project src/Bank -- --urls http://localhost:5001 --db kopi.db
dotnet run --project src/Bank -- --urls http://localhost:5002 --db teh.db
dotnet run --project src/Switch -- --urls http://localhost:5000 --db switch.db \
  --banks:KOPI=http://localhost:5001 --banks:TEH=http://localhost:5002
```

Then send RM 25 (in Git Bash on Windows):

```bash
curl -X PUT localhost:5001/accounts/ali  -H 'Content-Type: application/json' -d '{"openingSen":10000}'
curl -X PUT localhost:5002/accounts/siti -H 'Content-Type: application/json' -d '{"openingSen":0}'
curl localhost:5000/transfers -H 'Content-Type: application/json' -H 'Idempotency-Key: lunch-1' \
  -d '{"fromBank":"KOPI","fromAccount":"ali","toBank":"TEH","toAccount":"siti","amountSen":2500}'
curl localhost:5000/transfers/lunch-1
```

## Performance

With no faults or kills, 10,000 transfers run at 125 per second (p50 508 ms, p99 773 ms) with 64
customers on a 12-thread Windows laptop. All services share one disk. Each completed transfer takes
three switch commits and two bank commits. Each database commits one at a time, and each commit waits
for the disk.

## Layout

| Path | Contents |
|---|---|
| `src/Switch` | Transfer API, state machine, bank client |
| `src/Bank` | Accounts and the double-entry ledger |
| `src/Storage` | Small SQLite wrapper |
| `src/Chaos` | Fault proxy, process killer, load generator, audit |
| `tests` | 23 tests for the ledger, the state machine and the audit itself |

## Limits

This is a learning project and is not connected to any real payment network. It has no
authentication, limits or fraud checks. The switch is a single instance. Killing processes does not
test power loss, which the disk setting above is meant to cover.
