# Neon Ledger

A double-entry ledger for payment systems, as a small HTTP service: C# on .NET 10, EF Core, PostgreSQL.

It keeps accounts, the transactions between them, and payments that take time to settle and can come back. It is built around the things such a system has to get right:

- **Money is never created or destroyed.** Every transaction's debits equal its credits.
- **A retry never pays twice.** Writes carry an idempotency key, and a repeat returns the first response.
- **Two payments cannot spend the same money.** Concurrent writes against one account queue; they do not race. Funds promised to a pending payment are held and cannot be spent by anything else.
- **History is not edited.** Posted transactions are append-only, a mistake is corrected by posting a reversal, and a payment's status only moves forward.
- **Nothing happens silently.** Every change writes an event in the same database transaction, and the feed of those events cannot skip one.

I spent four years building payment and digital banking systems in C#. None of this code or design comes from an employer; it is written from scratch to show how I approach the problem.

## Status

Built: the ledger core, payments with two lifecycles (instant, and ACH-style pending → settled → returned), settlement runs that settle what is due in batches, an event feed, callers that authenticate with API keys, and a browser console that runs against a simulation or against the service itself. Each is complete for what it claims below.

It is not a payments product. Any caller with a key can reach every account, and nothing here talks to a bank or a payment network: a settlement run happens when something starts one, and a return when a caller says so (see [Known limits](#known-limits) and [Roadmap](#roadmap)). It has not run in production.

## The console

![The console, part way through its tour: an ACH payment is pending and $120.00 of Jordan's $250.00 is held](docs/console.png)

A browser console for the ledger, in [`console/`](console/): move money, retry a request, hold funds, and try to break the books, with a six-step tour. It is published at **[ktodoran.github.io/neon-ledger](https://ktodoran.github.io/neon-ledger/)**.

It opens on a simulation of the ledger written in JavaScript, in the browser, so there is nothing to install to look at it. The simulation is a second implementation of the rules, not the ledger. Two things keep that honest:

- **It can be pointed at the real thing.** "Connect a real ledger" sends the same requests to a ledger running on your machine (see [Run it](#run-it)), and the tour and the three "try to break it" trials run against that, including a race between two real concurrent requests.
- **It is checked against the real thing.** One script of 46 requests is run against the simulation and against the real API, and CI fails if they answer differently in any status code, refusal code, message, balance or event.

To run the console yourself:

```bash
cd console
npm install
npm run dev      # http://localhost:5173, or add ?ledger=http://localhost:5080 to open it connected
```

## The rules, and where each one is enforced

The important rules are enforced twice: in the application, where a violation becomes a clear error, and in PostgreSQL, where it holds for every writer. The database tests write SQL directly, around the application, to prove the second layer on its own.

| Rule | Application | Database | Proved by |
|---|---|---|---|
| Debits equal credits | Validated before posting | Deferred constraint trigger, checked at commit | `DatabaseRuleTests`, `PostTransactionValidatorTests` |
| No overdraft on accounts that forbid it | Checked under a row lock | `CHECK (allow_negative OR balance - held >= 0)` | `PostingTests`, `ConcurrencyTests`, `DatabaseRuleTests` |
| Held funds cannot be spent twice | Postings and new holds are checked against the available balance, under the same row lock | The same `CHECK`, plus `held >= 0` | `PaymentTests`, `PaymentConcurrencyTests`, `DatabaseRuleTests` |
| No double spend under concurrency | `SELECT … FOR NO KEY UPDATE` on every account involved | Row locks | `ConcurrencyTests`, `PaymentConcurrencyTests` |
| No deadlock between opposing transfers | Payment row first, then accounts in id order | | `ConcurrencyTests` |
| A retry acts once | Idempotency key committed with the write | Primary key on the caller and the key | `IdempotencyTests`, `PaymentTests`, `AuthenticationTests` |
| Nothing is read or written without a key, and nothing is written with a read-only one | One fallback policy over every endpoint | The key's hash is stored, never the key | `AuthenticationTests`, `KeyCommandTests` |
| History is append-only | No update or delete paths exist | Triggers reject `UPDATE`, `DELETE`, `TRUNCATE` | `DatabaseRuleTests` |
| A transaction is reversed at most once, and never one that moved a payment | Checked under a lock on the original | Unique index | `ReversalTests`, `SettlementTests` |
| A payment settles once, however many runs see it | Payment rows locked by the run that takes them; other runs skip them | Trigger: a payment only moves forward | `SettlementConcurrencyTests` |
| A payment only moves forward, and its facts never change | Status checked under a lock on the payment row | Trigger on every update; `CHECK`s tie each status to its evidence | `PaymentTests`, `PaymentConcurrencyTests`, `DatabaseRuleTests` |
| Stored balances and holds match their sources | Changed in one database transaction with the entries or payment | | `IntegrityTests`, `HoldIntegrityTests` |
| The event feed never skips an event | Ordered by database transaction id, and held back while an older transaction is open | Events written in the same transaction as the change | `EventFeedTests` |

The concurrency tests were checked the hard way. Removing the lock ordering fails the opposing-transfers test; removing the account row lock fails the double-spend test; removing the payment row lock fails the settle-versus-cancel test; ignoring holds in the funds check fails the held-funds test; and dropping the transaction-id filter from the feed fails the out-of-order commit test.

So were the settlement tests: taking the row lock out of a run fails both overlap tests, and leaving a batch's holds in place fails five. The authentication tests were checked the same way. Removing the default policy fails eight tests, ignoring revocation fails two, and letting a read-only key write fails one.

## Run it

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download) and Docker.

```bash
docker compose up -d --wait                                   # PostgreSQL on localhost:5433
dotnet run --project src/NeonLedger.Api -- migrate            # create the schema
dotnet run --project src/NeonLedger.Api -- keys create me     # print an API key, once
dotnet run --project src/NeonLedger.Api                       # http://localhost:5080
```

Every request under `/v1` needs that key. The examples below read it from your shell, so put it there first, pasting the key the third command printed:

```bash
export KEY=nl_...
```

If something on your machine already uses port 5433, pick another for both the database and the API before running the commands above:

```bash
export NEON_LEDGER_DB_PORT=5434
export ConnectionStrings__Ledger="Host=localhost;Port=5434;Database=neon_ledger;Username=ledger;Password=ledger"
```

The OpenAPI document is at `http://localhost:5080/openapi/v1.json`.

**Calling it from a web page.** A browser will only let a page call the service if the page's origin is listed under `Cors:AllowedOrigins`. In production configuration the list is empty. In development (`dotnet run`) it holds the console's addresses: `http://localhost:5173`, `http://localhost:4173` and `https://ktodoran.github.io`. To allow another, set `Cors__AllowedOrigins__0` and so on. A page still needs an API key to do anything; this list decides whether a browser lets it try.

### A deposit, a retry and a refusal

Amounts are whole numbers of minor units: `25000` in USD is $250.00.

Open a settlement account (where money enters and leaves the ledger) and a customer account:

```bash
curl -s -X POST localhost:5080/v1/accounts \
  -H "Authorization: Bearer $KEY" -H 'Content-Type: application/json' \
  -d '{"name":"ACH settlement","currency":"USD","normalBalance":"debit","allowNegative":true}'

curl -s -X POST localhost:5080/v1/accounts \
  -H "Authorization: Bearer $KEY" -H 'Content-Type: application/json' \
  -d '{"name":"Jordan checking","currency":"USD","normalBalance":"credit"}'
```

Post a deposit, using the two ids from the responses:

```bash
curl -s -X POST localhost:5080/v1/transactions \
  -H "Authorization: Bearer $KEY" \
  -H 'Content-Type: application/json' -H 'Idempotency-Key: deposit-0001' \
  -d '{
    "description": "Incoming ACH deposit",
    "entries": [
      {"accountId": "<settlement id>", "direction": "debit",  "amount": 25000},
      {"accountId": "<customer id>",   "direction": "credit", "amount": 25000}
    ]
  }'
```

```json
{
  "id": "01a216ca-9ae9-7ede-89f1-0af132e48208",
  "description": "Incoming ACH deposit",
  "currency": "USD",
  "postedAt": "2026-11-26T07:38:26.409989+00:00",
  "reversesTransactionId": null,
  "entries": [
    {"id": 1, "accountId": "01a216ca-9807-…", "direction": "debit",  "amount": 25000, "balanceAfter": 25000, "paymentId": null},
    {"id": 2, "accountId": "01a216ca-993e-…", "direction": "credit", "amount": 25000, "balanceAfter": 25000, "paymentId": null}
  ]
}
```

Send the same request again and you get the same body back with an `Idempotent-Replayed: true` header. Nothing is posted a second time.

Try to move more than the customer has and the ledger refuses, with a `code` a client can branch on:

```json
{
  "type": "https://tools.ietf.org/html/rfc9110#section-15.5.21",
  "title": "Request refused",
  "status": 422,
  "detail": "Account 01a216ca-993e-… does not have enough funds for this transaction.",
  "code": "insufficient_funds"
}
```

### A bill payment that settles, then comes back

Create an ACH-style payment from the customer to the settlement account:

```bash
curl -s -X POST localhost:5080/v1/payments \
  -H "Authorization: Bearer $KEY" \
  -H 'Content-Type: application/json' -H 'Idempotency-Key: bill-0001' \
  -d '{"rail":"ach","sourceAccountId":"<customer id>","destinationAccountId":"<settlement id>","amount":12000,"description":"Electric bill"}'
```

It is `pending`. No money has moved, but the customer can no longer spend it:

```json
{"balance": 25000, "held": 12000, "available": 13000}
```

Run settlement. Every pending payment whose effective date has come is settled, and the hold becomes a posted transaction:

```bash
curl -s -X POST localhost:5080/v1/settlement-runs -H "Authorization: Bearer $KEY"
```

```json
{
  "asOf": "2026-11-28",
  "paymentsSettled": 1,
  "batches": [
    {"transactionId": "01a2…", "destinationAccountId": "<settlement id>", "currency": "USD", "payments": 1, "amount": 12000}
  ],
  "failed": []
}
```

```json
{"balance": 13000, "held": 0, "available": 13000}
```

If it comes back, return it with the reason. The return is a posting of its own; the settlement stays where it is:

```bash
curl -s -X POST localhost:5080/v1/payments/<payment id>/return \
  -H "Authorization: Bearer $KEY" \
  -H 'Content-Type: application/json' -H 'Idempotency-Key: bill-0001-return' -d '{"reason":"R01"}'
```

The whole story is in the event feed, in order:

```bash
curl -s -H "Authorization: Bearer $KEY" 'localhost:5080/v1/events'
```

```
payment.created      transaction.posted   payment.settled
transaction.posted   payment.returned
```

## Payments

A payment moves an amount from a source account to a destination account. Between two customer accounts that is a transfer. From a customer to a settlement account it is an outgoing payment, and from a settlement account to a customer it is a deposit.

The rail decides when it is final:

| Rail | On create | Afterwards |
|---|---|---|
| `instant` | The money moves at once. Status is `settled`. | Nothing. It is final: it cannot be canceled or returned. |
| `ach` | Funds are held on the source. Status is `pending`. No money moves. | A settlement run settles it once its effective date has come. `cancel` lifts the hold before that. After settlement, `return` sends it back. |

```
          settlement run           return
 pending ───────────────▶ settled ───────────▶ returned
    │
    │ cancel
    ▼
 canceled
```

An account has three numbers. `balance` is what has posted. `held` is the part of it promised to pending payments. `available` is the difference, and it is what every funds check uses, for postings and payments alike.

### Effective dates and settlement runs

An ACH payment carries an `effectiveDate`: the first day it may settle. It is today if the request leaves it out, and a date in the past is simply due. Dates are calendar dates in UTC.

A **settlement run** settles every pending payment whose effective date has come. Start one from a scheduler or by hand:

```bash
dotnet run --project src/NeonLedger.Api -- settle                      # everything due today
dotnet run --project src/NeonLedger.Api -- settle --as-of 2026-12-01   # everything due by then
```

or over HTTP, with `POST /v1/settlement-runs` and an optional `{"asOf": "2026-12-01"}`.

Payments going to the same account settle together, in **one ledger transaction**: a debit for each payment and a single credit for their total. Each debit entry carries its `paymentId`, so a line in a batch still says whose it is.

```
Settlement of 3 payments
  Jordan checking    debit   $120.00   Electric bill
  Riley savings      debit    $40.00   Water bill
  Jordan checking    debit    $30.00   Gas bill
  ACH settlement     credit  $190.00
```

That is the point of batching. An account every payment goes to, such as a settlement account, is locked and written once per batch, not once per payment. A batch holds up to 99 payments, because a transaction holds at most 100 entries; more than that to one account become several batches.

Each batch commits by itself. A run that stops partway leaves the batches it finished settled and the rest pending, and the next run picks them up. Runs can overlap: a run locks the payment rows it takes and skips rows another run, or a caller canceling by hand, already holds. If the ledger refuses a batch, the run reports it under `failed`, leaves those payments pending and held, and carries on with the other accounts.

`POST /v1/payments/{id}/settle` still settles one payment at once, whatever its effective date.

### Returns

A return posts the opposite movement as a transaction of its own: a debit on the destination and a credit on the source. It does not reverse the settlement transaction, which may carry other payments. For the same reason a transaction that settled or returned a payment cannot be reversed with `POST /v1/transactions/{id}/reversal`; the ledger answers `transaction_belongs_to_payment`.

A return is refused if the money is no longer in the destination account. The payment then stays `settled`, because that is the truth.

## Callers and keys

A **caller** is something that uses the ledger: a service, a job, the console. A caller holds one or more **API keys**, and a key either may write or may only read.

```bash
dotnet run --project src/NeonLedger.Api -- keys create billing-service              # read and write
dotnet run --project src/NeonLedger.Api -- keys create auditor --read-only
dotnet run --project src/NeonLedger.Api -- keys list
dotnet run --project src/NeonLedger.Api -- keys revoke <key id>
```

`keys create` prints the key once. The ledger stores its id and a SHA-256 hash of its secret, so a copy of the database is not a set of working keys. `--quiet` prints the key and nothing else, for a script to capture. Creating a second key for a caller that already exists adds one to it, which is how a key is replaced: issue the new one, move the caller over, revoke the old one. A revoked key stops working with the next request.

Send the key with every request:

```
Authorization: Bearer nl_3f9a1c2b7d4e_…
```

No key, or one the ledger does not accept, is a `401` with the code `unauthenticated`. A read-only key that tries to write is a `403` with the code `forbidden`. The `401` does not say whether a key was mistyped, unknown or revoked.

Keys are managed from the command line and not over HTTP. Whoever can run the program against the database already has more access than any key grants, so there is no first-key problem to solve and no administrative endpoint to protect.

## API

Everything under `/v1` needs an API key, and a `POST` needs one that may write. `GET /health` and the OpenAPI document are open.

| Method and path | What it does |
|---|---|
| `POST /v1/accounts` | Open an account: `name`, `currency`, `normalBalance` (`debit` or `credit`), `allowNegative`. |
| `GET /v1/accounts?limit=&after=` | The accounts, oldest first. Pass `nextAfter` back as `after`. |
| `GET /v1/accounts/{id}` | The account with its `balance`, `held` and `available`. |
| `GET /v1/accounts/{id}/entries?limit=&before=` | The account's entries, newest first, each with the balance after it. Keyset pagination. |
| `POST /v1/transactions` | Post a transaction of two or more entries. Requires `Idempotency-Key`. |
| `GET /v1/transactions/{id}` | A transaction and its entries. |
| `POST /v1/transactions/{id}/reversal` | Post the mirror image of a transaction. Requires `Idempotency-Key`. |
| `POST /v1/payments` | Create a payment: `rail` (`instant` or `ach`), `sourceAccountId`, `destinationAccountId`, `amount`, `description`, and for `ach` an optional `effectiveDate`. Requires `Idempotency-Key`. |
| `GET /v1/payments/{id}` | A payment, its status and the ledger transactions behind it. |
| `POST /v1/payments/{id}/settle` | Settle one pending payment now, whatever its effective date. Requires `Idempotency-Key`. |
| `POST /v1/settlement-runs` | Settle every pending payment effective on or before `asOf` (today if left out), in one transaction per receiving account. No `Idempotency-Key`. |
| `POST /v1/payments/{id}/cancel` | Cancel a pending payment. Requires `Idempotency-Key`. |
| `POST /v1/payments/{id}/return` | Return a settled payment, with a `reason`, by posting the opposite movement. Requires `Idempotency-Key`. |
| `GET /v1/events?after=&limit=` | The event feed, oldest first. Pass `nextCursor` back as `after`. |
| `GET /v1/integrity` | Recompute every balance from the entries and every hold from the pending payments, and report any that disagree. |
| `GET /health` | Whether the service can reach its database. |

A transaction can have more than two entries, so one payment can carry its fee:

```json
{
  "description": "Bill payment with fee",
  "entries": [
    {"accountId": "<payer>",       "direction": "debit",  "amount": 5150},
    {"accountId": "<biller>",      "direction": "credit", "amount": 5000},
    {"accountId": "<fee revenue>", "direction": "credit", "amount": 150}
  ]
}
```

**Normal balance.** An account's balance grows on its normal side. Customer funds are a liability of the institution holding them, so customer accounts are credit-normal; cash and settlement accounts are debit-normal. That is why a deposit debits the settlement account and credits the customer, and both balances go up.

**Idempotency.** A key belongs to the caller that sent it: two callers can use the same key text without meeting, and a caller's retry is still a replay after it changes its API key. The key is stored with a hash of the request. The same key with the same request replays the stored response, success or refusal. The same key with a different request is refused (`idempotency_key_reused`). A request that fails validation never reaches the ledger and does not use up its key.

**Events.** `transaction.posted`, `payment.created`, `payment.settled`, `payment.canceled`, `payment.returned`. Each carries the transaction or payment in the same shape the API returns it.

**Errors.** Every error is an RFC 9457 problem document. Refusals carry a `code`: `unauthenticated`, `forbidden`, `insufficient_funds`, `account_not_found`, `currency_mismatch`, `already_reversed`, `reversal_not_reversible`, `transaction_belongs_to_payment`, `transaction_not_found`, `payment_not_found`, `invalid_payment_state`, `idempotency_key_required`, `idempotency_key_too_long`, `idempotency_key_reused`, `validation_failed`.

## Design decisions

**Balances are stored, and the entries are still the truth.** Each account row carries its balance, updated in the same database transaction as the entries that change it, so reading a balance is one row. Each entry also records the balance after it, which gives a statement for free and makes any break in the chain visible. `GET /v1/integrity` recomputes everything from the entries and names the accounts that disagree.

**Pessimistic locks, taken in a fixed order.** A write locks every account it touches with `SELECT … FOR NO KEY UPDATE`, sorted by id, then checks funds and writes. Payments against one account are serialized by the database, and two transfers in opposite directions queue instead of deadlocking. Optimistic concurrency with retries would also work; I chose locks because a ledger's hot rows are contended by design, and under contention retries turn into wasted work and unpredictable latency. The lock mode matters: plain `FOR UPDATE` also blocks foreign-key checks, so a new pending payment that merely names a busy account as its destination would wait behind every settlement on it. A test holds that lock and checks the payment is still accepted.

**The idempotency key commits with the write.** The key row is inserted first, in the same database transaction as the write. A concurrent request with the same key blocks on the key's primary key until the first one commits, then reads its stored response. If the first one crashes, its transaction rolls back and takes the key with it, so the retry runs for real. There is no window where the money has moved and the key is not recorded, or the reverse.

**An idempotency key belongs to a caller, not to an API key.** Scoping it to the API key would be simpler and wrong: a caller that rotates its key in the middle of a retry would pay twice. Scoping it to the caller also means two services cannot collide by both counting from `payment-0001`.

**Authorization is the default, not an attribute.** One fallback policy covers every endpoint: a caller must be authenticated, and anything but a `GET` needs a key that may write. An endpoint added later is protected without anyone remembering to protect it; the two open ones say so explicitly.

**A fast hash for keys, on purpose.** Passwords need a slow hash because people choose guessable ones. An API key here is 256 random bits, so there is nothing to guess, and SHA-256 keeps authentication to one indexed read and one hash per request. Every request does that read, with no cache, which is what makes revoking a key take effect at once.

**A hold is a number on the account, not a transfer to a clearing account.** The other common design moves pending funds into a shared clearing account and out again at settlement. That keeps everything as ledger entries, but it posts money that has not moved, and it puts every pending payment in the system through one row. Here a pending payment raises `held` on its own source account. The posted balance stays what a statement would show, the funds check is `balance - held`, and payments from different customers never wait on each other until they settle.

**A settlement run needs no idempotency key.** Every other write takes one, because sending it twice would act twice. A run does not: a payment is settled by whichever run locks its row first, and a second run finds it already settled. Sending the request twice settles nothing twice, so there is nothing for a key to protect.

**A batch is one transaction, and each of its lines knows its payment.** Settling a hundred payments to one settlement account as a hundred transactions makes that account a queue a hundred long. Settling them as one transaction touches it once. The cost of one shared transaction is that its description can no longer say which payment a line is for, so entries carry a `paymentId`.

**A return is not a reversal.** When every payment had its own settlement transaction, returning one could reverse that transaction. A batch cannot be reversed for one payment's sake, so a return posts its own two entries, and the generic reversal endpoint refuses transactions that belong to payments. A payment's money now has one way back, and it is the one that also moves the payment's status.

**A payment never touches a balance.** It places or releases a hold and asks the ledger to post. The ledger stays the only code that changes balances, and a payment is a small state machine on top of it, with its transitions guarded by a lock on the payment row.

**The event feed orders by database transaction, not by event id.** "Give me events with an id above the last one I saw" loses events: ids are assigned at insert, not at commit, so a slow transaction can commit a lower id after a reader has moved past it. The feed returns only events from transactions older than every transaction still in progress, and orders by transaction id. That set can no longer change, so a cursor never skips. The cost is that one long write transaction anywhere on the PostgreSQL server delays the feed until it finishes. Events are late, never lost.

**The database defends its own invariants.** The balanced-transaction rule, append-only history and the payment state machine are triggers and constraints written by hand in the migrations. An application bug, a script or a second service sharing the database cannot commit an unbalanced transaction, rewrite history or move a payment backward.

**EF Core, with SQL where it matters.** EF Core does the mapping, the migrations and the ordinary queries. The statements where the exact SQL is the point (the row locks, the idempotency insert, the event feed, the integrity check) are written out.

**One project, folders by concern.** `Domain`, `Ledger`, `Payments`, `Events`, `Idempotency`, `Access`, `Data`, `Api`. It is a small service, and splitting it into several assemblies would add ceremony without adding a boundary anything depends on.

## Tests

```bash
dotnet test
```

Most tests drive the real application over HTTP, in process, against a real PostgreSQL. By default the run starts a throwaway PostgreSQL container, so Docker is the only requirement. To use a server you already have, set `NEON_LEDGER_TEST_POSTGRES` to a connection string for a user that may create databases. Each test class gets its own freshly migrated database.

CI runs formatting, a build with warnings as errors, and the tests on every push. The console has its own job: lint, formatting, its tests and a build. A third job starts the ledger and runs the console's parity script against it:

```bash
cd console && NEON_LEDGER_KEY=$KEY npm run parity    # needs the ledger running on localhost:5080
```

### Changing the schema

```bash
dotnet tool restore
dotnet ef migrations add <Name> --project src/NeonLedger.Api --output-dir Data/Migrations
```

The server never migrates on start. Apply migrations with `dotnet run --project src/NeonLedger.Api -- migrate`.

## Known limits

- **Authentication without tenancy.** Any caller with a key can read every account, and any caller with a write key can post to any of them. There are two permission levels and nothing finer. Accounts are not owned by callers.
- **Who did it is recorded once.** The caller behind a write is stored with its idempotency key, not on the transaction, the payment or the event.
- **Keys do not expire, and failed attempts are not counted.** There is no rate limit or lockout in the service; that belongs in front of it. Every request reads its key from the database.
- **A settlement run needs something to start it.** The service has no clock of its own: a scheduler has to run `settle` or call the endpoint. The calendar is UTC, with no business days, holidays or cutoff times, and a run for a future date settles early if asked to. There are no files and no connection to a bank or network. Return windows and return codes are not checked; the reason is stored as given.
- **A refused batch waits for a person.** A run reports it and leaves its payments pending. Nothing retries the payments one at a time to find the one that cannot settle.
- **A busy account is still a queue for everything but settlement.** Every write that touches an account waits for the one before it. Settlement runs batch their entries, so a settlement account is written once per batch. Deposits, instant payments and returns still write it once each, and a very busy one would need sharding, which is not built.
- **A payment has one source, one destination and no fee.** A payment with a fee can be posted as a multi-entry transaction, but not yet as a payment with a lifecycle. There are no partial returns.
- **One currency per transaction.** There is no foreign exchange. Currency codes are checked for shape, not against the ISO 4217 list.
- **The event feed is pull-only**, and a long write transaction on the same PostgreSQL server delays it.
- **Idempotency keys are kept forever.** There is no expiry job.
- **The integrity check reads every entry.** It is an operational tool for a schedule, not something to call per request.

## Roadmap

1. **Webhooks** delivered from the event feed, with retries.
2. **Accounts owned by callers**, so a key reaches only its own.
3. **A settlement calendar**: business days, holidays and cutoff times.

## License

MIT. See [LICENSE](LICENSE).
