# Neon Ledger

A double-entry ledger for payment systems, as a small HTTP service: C# on .NET 10, EF Core, PostgreSQL.

It keeps accounts, the transactions between them, and payments that take time to settle and can come back. It is built around the things such a system has to get right:

- **Money is never created or destroyed.** Every transaction's debits equal its credits.
- **A retry never pays twice.** Writes carry an idempotency key, and a repeat returns the first response.
- **Two payments cannot spend the same money.** Concurrent writes against one account queue; they do not race. Funds promised to a pending payment are held and cannot be spent by anything else.
- **One caller's books are closed to another.** Every account belongs to the caller that opened it, and anything that is not yours answers as if it did not exist.
- **History is not edited.** Posted transactions are append-only, a mistake is corrected by posting a reversal, and a payment's status only moves forward.
- **Nothing happens silently.** Every change writes an event in the same database transaction, and the feed of those events cannot skip one. Subscribers are sent them in the same order, signed, and retried until they are accepted.

I spent four years building payment and digital banking systems in C#. None of this code or design comes from an employer; it is written from scratch to show how I approach the problem.

## Status

Built: the ledger core, payments with two lifecycles (instant, and ACH-style pending → settled → returned), settlement runs that settle what is due in batches, an event feed, webhooks that deliver that feed to subscribers, callers that authenticate with API keys and own their accounts, and a browser console that runs against a simulation or against the service itself. Each is complete for what it claims below.

It is not a payments product. Nothing here talks to a bank or a payment network: a settlement run happens when something starts one, and a return when a caller says so (see [Known limits](#known-limits) and [Roadmap](#roadmap)). It has not run in production.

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
| A caller reaches its own accounts, transactions, payments and events, and nobody else's | Every read and every row lock asks for the id and the owner together | Triggers: an entry's account and transaction share an owner, a payment and its accounts share an owner, and an owner never changes | `OwnershipTests`, `OwnershipDatabaseTests` |
| History is append-only | No update or delete paths exist | Triggers reject `UPDATE`, `DELETE`, `TRUNCATE` | `DatabaseRuleTests` |
| A transaction is reversed at most once, and never one that moved a payment | Checked under a lock on the original | Unique index | `ReversalTests`, `SettlementTests` |
| A payment settles once, however many runs see it | Payment rows locked by the run that takes them; other runs skip them | Trigger: a payment only moves forward | `SettlementConcurrencyTests` |
| A payment only moves forward, and its facts never change | Status checked under a lock on the payment row | Trigger on every update; `CHECK`s tie each status to its evidence | `PaymentTests`, `PaymentConcurrencyTests`, `DatabaseRuleTests` |
| Stored balances and holds match their sources | Changed in one database transaction with the entries or payment | | `IntegrityTests`, `HoldIntegrityTests` |
| The event feed never skips an event | Ordered by database transaction id, and held back while an older transaction is open | Events written in the same transaction as the change | `EventFeedTests` |
| A webhook subscriber gets every event, in feed order | One cursor per subscription, moved only when the receiver has accepted the event | | `WebhookDeliveryTests` |
| Two workers never deliver to one subscription at once, and a stalled one cannot undo another's progress | A lease taken in one statement; every save checks the lease is still the worker's | Row lock for the length of the claim | `WebhookConcurrencyTests` |

The concurrency tests were checked the hard way. Removing the lock ordering fails the opposing-transfers test; removing the account row lock fails the double-spend test; removing the payment row lock fails the settle-versus-cancel test; ignoring holds in the funds check fails the held-funds test; and dropping the transaction-id filter from the feed fails the out-of-order commit test.

So were the settlement tests: taking the row lock out of a run fails both overlap tests, and leaving a batch's holds in place fails five. The authentication tests were checked the same way. Removing the default policy fails eight tests, ignoring revocation fails two, and letting a read-only key write fails one.

The ownership tests were checked nineteen ways. The owner was taken out of each read, each row lock and each trigger in turn. The scoped settlement run, feed and integrity check were made ledger-wide, and the `settle` command was made scoped. A webhook limited to one caller was sent everyone's events. Each of the nineteen changes failed at least one test.

And the webhook tests. Letting a worker claim a subscription that is already leased fails the overlap test and the stalled-worker test. Saving without checking the lease fails the stalled-worker test and the one that pauses a subscription in the middle of a turn. Carrying on past a failed delivery fails seven tests, dropping the wait between attempts fails three, and leaving the timestamp out of the signature fails three, each of which works the signature out without the ledger's signing code.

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

### What a caller owns

Every account belongs to the caller that opened it, and so does everything that follows from it: the transactions posted to it, the payments between its accounts, and their events. All of a caller's keys reach the same books, read-only or not.

A caller reaches nothing else. Another caller's account, transaction or payment answers exactly as one that does not exist does: the same status, the same code, the same words. A transaction or a payment has to stay inside one caller's accounts, so money does not move between callers.

Over HTTP, the operations that sound ledger-wide cover the caller's own books: `GET /v1/accounts`, the event feed, a settlement run and the integrity check. The ledger-wide versions are commands, for whoever operates it:

```bash
dotnet run --project src/NeonLedger.Api -- settle       # every caller's payments that are due
dotnet run --project src/NeonLedger.Api -- integrity    # every account; exits 1 if anything disagrees
```

**A ledger from before this.** Accounts did not always have owners. When the migration that adds them finds a ledger with accounts in it, it gives everything there to one caller named `before-ownership`, because the transactions already posted may join accounts that different callers opened and cannot be divided. That caller has no key until you issue one:

```bash
dotnet run --project src/NeonLedger.Api -- keys create before-ownership
```

## Webhooks

A **subscription** is a URL the ledger sends events to. It gets what a reader of `GET /v1/events` would get, in the same order, without having to ask.

```bash
dotnet run --project src/NeonLedger.Api -- webhooks add https://example.com/hooks
dotnet run --project src/NeonLedger.Api -- webhooks add https://example.com/hooks --events payment.settled,payment.returned
dotnet run --project src/NeonLedger.Api -- webhooks add https://example.com/hooks --caller billing-service
dotnet run --project src/NeonLedger.Api -- webhooks list
dotnet run --project src/NeonLedger.Api -- webhooks attempts <id>      # the last 20 attempts and how each went
dotnet run --project src/NeonLedger.Api -- webhooks pause <id>         # also: resume, remove
dotnet run --project src/NeonLedger.Api -- webhooks deliver            # the worker. Runs until stopped.
```

`webhooks add` prints the subscription's signing secret once, and `--quiet` prints only the secret. A new subscription gets events from now on; `--from-start` sends it everything the feed holds. `--caller` limits it to one caller's events; without it a subscription carries every caller's, which is for the operator's own systems. The URL must be `https`, except for an address on the same machine.

Nothing is sent by the API process. `webhooks deliver` is a separate, long-running worker that reads the feed and makes the requests. Run one beside the API, or several: they share the work and never deliver to the same subscription at the same time. `webhooks deliver --once` sends what is waiting and exits, with a non-zero code if something could not be delivered.

### What a receiver gets

```
POST /hooks
Content-Type: application/json
Neon-Ledger-Event: payment.settled
Neon-Ledger-Delivery: 100175-193
Neon-Ledger-Signature: t=1796065105,v1=5f2c…

{"cursor":"100175-193","type":"payment.settled","occurredAt":"…","data":{…}}
```

The body is the event exactly as the feed returns it. `Neon-Ledger-Delivery` is the event's cursor, and it is the same every time the same event is sent.

A receiver has three things to do, and [`examples/webhook-receiver`](examples/webhook-receiver/receiver.mjs) does them in Node with no dependencies:

1. **Check the signature.** `v1` is HMAC-SHA256, in hex, of the timestamp `t`, a dot, and the body exactly as it arrived, keyed with the subscription's secret.
2. **Refuse an old timestamp.** The time is signed with the body so that a request someone captured cannot be sent again later.
3. **Drop a repeat.** Delivery is at least once. The same event arrives twice when a worker stops after the receiver has accepted it and before the ledger has recorded that. Dropping a `Neon-Ledger-Delivery` already seen makes that harmless.

Answer `2xx` once the event is dealt with. Any other answer, a redirect included, or no answer within ten seconds, is a failure.

### When a receiver is down

Each subscription is sent its events one at a time, in feed order. An event that fails is tried again before anything after it is sent, so a receiver never sees `payment.settled` before `payment.created`.

The wait before another attempt grows with each failure in a row: 10 seconds, 30 seconds, 2 minutes, 10 minutes, 30 minutes, then an hour each time. After 20 failures in a row, about fifteen hours, the subscription is paused and stays paused until `webhooks resume`. It keeps its place in the feed throughout, so nothing is lost while it is down. One subscription failing does not delay another.

The worker's settings are under `Webhooks` in configuration: `PollInterval` (1 second), `Timeout` (10 seconds), `Lease` (60 seconds), `PauseAfterFailures` (20) and `MaxEventsPerTurn` (100). Set one with an environment variable such as `Webhooks__Timeout=00:00:05`.

### Try it

With the ledger running as in [Run it](#run-it), in a second terminal:

```bash
export WEBHOOK_SECRET=$(dotnet run --project src/NeonLedger.Api -- webhooks add http://localhost:4000/hooks --quiet | tail -n 1)
node examples/webhook-receiver/receiver.mjs
```

And in a third:

```bash
dotnet run --project src/NeonLedger.Api -- webhooks deliver
```

Post a transaction and the receiver prints a `verified` line for it. Stop the receiver, post a few more, and `webhooks list` shows the subscription falling behind and when the next attempt is due. Start the receiver again and they arrive in order.

## API

Everything under `/v1` needs an API key, and a `POST` needs one that may write. Every path below reaches the caller's own accounts and what belongs to them; anything else is not found. `GET /health` and the OpenAPI document are open.

| Method and path | What it does |
|---|---|
| `POST /v1/accounts` | Open an account: `name`, `currency`, `normalBalance` (`debit` or `credit`), `allowNegative`. |
| `GET /v1/accounts?limit=&after=` | The caller's accounts, oldest first. Pass `nextAfter` back as `after`. |
| `GET /v1/accounts/{id}` | The account with its `balance`, `held` and `available`. |
| `GET /v1/accounts/{id}/entries?limit=&before=` | The account's entries, newest first, each with the balance after it. Keyset pagination. |
| `POST /v1/transactions` | Post a transaction of two or more entries. Requires `Idempotency-Key`. |
| `GET /v1/transactions/{id}` | A transaction and its entries. |
| `POST /v1/transactions/{id}/reversal` | Post the mirror image of a transaction. Requires `Idempotency-Key`. |
| `POST /v1/payments` | Create a payment: `rail` (`instant` or `ach`), `sourceAccountId`, `destinationAccountId`, `amount`, `description`, and for `ach` an optional `effectiveDate`. Requires `Idempotency-Key`. |
| `GET /v1/payments/{id}` | A payment, its status and the ledger transactions behind it. |
| `POST /v1/payments/{id}/settle` | Settle one pending payment now, whatever its effective date. Requires `Idempotency-Key`. |
| `POST /v1/settlement-runs` | Settle every pending payment of the caller's effective on or before `asOf` (today if left out), in one transaction per receiving account. No `Idempotency-Key`. |
| `POST /v1/payments/{id}/cancel` | Cancel a pending payment. Requires `Idempotency-Key`. |
| `POST /v1/payments/{id}/return` | Return a settled payment, with a `reason`, by posting the opposite movement. Requires `Idempotency-Key`. |
| `GET /v1/events?after=&limit=` | The caller's events, oldest first. Pass `nextCursor` back as `after`. |
| `GET /v1/integrity` | Recompute each of the caller's balances from its entries and each hold from its pending payments, and report any that disagree. |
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

**Events.** `transaction.posted`, `payment.created`, `payment.settled`, `payment.canceled`, `payment.returned`. Each carries the transaction or payment in the same shape the API returns it. Read them from the feed, or have them sent to you: see [Webhooks](#webhooks).

**Errors.** Every error is an RFC 9457 problem document. Refusals carry a `code`: `unauthenticated`, `forbidden`, `insufficient_funds`, `account_not_found`, `currency_mismatch`, `already_reversed`, `reversal_not_reversible`, `transaction_belongs_to_payment`, `transaction_not_found`, `payment_not_found`, `invalid_payment_state`, `idempotency_key_required`, `idempotency_key_too_long`, `idempotency_key_reused`, `validation_failed`.

## Design decisions

**Balances are stored, and the entries are still the truth.** Each account row carries its balance, updated in the same database transaction as the entries that change it, so reading a balance is one row. Each entry also records the balance after it, which gives a statement for free and makes any break in the chain visible. `GET /v1/integrity` recomputes everything from the entries and names the accounts that disagree.

**Pessimistic locks, taken in a fixed order.** A write locks every account it touches with `SELECT … FOR NO KEY UPDATE`, sorted by id, then checks funds and writes. Payments against one account are serialized by the database, and two transfers in opposite directions queue instead of deadlocking. Optimistic concurrency with retries would also work; I chose locks because a ledger's hot rows are contended by design, and under contention retries turn into wasted work and unpredictable latency. The lock mode matters: plain `FOR UPDATE` also blocks foreign-key checks, so a new pending payment that merely names a busy account as its destination would wait behind every settlement on it. A test holds that lock and checks the payment is still accepted.

**The idempotency key commits with the write.** The key row is inserted first, in the same database transaction as the write. A concurrent request with the same key blocks on the key's primary key until the first one commits, then reads its stored response. If the first one crashes, its transaction rolls back and takes the key with it, so the retry runs for real. There is no window where the money has moved and the key is not recorded, or the reverse.

**An idempotency key belongs to a caller, not to an API key.** Scoping it to the API key would be simpler and wrong: a caller that rotates its key in the middle of a retry would pay twice. Scoping it to the caller also means two services cannot collide by both counting from `payment-0001`.

**Authorization is the default, not an attribute.** One fallback policy covers every endpoint: a caller must be authenticated, and anything but a `GET` needs a key that may write. An endpoint added later is protected without anyone remembering to protect it; the two open ones say so explicitly.

**Not yours is not found, not forbidden.** A `403` for someone else's account would confirm that the id is real. Ids here are not secret, and they turn up in logs and in other systems, so the ledger does not confirm them: the application asks the database for "this id, owned by this caller", and has no separate path for "exists, but not yours" that could come to answer differently. The tests compare the two refusals field by field.

**The owner is part of every lock, not a check after it.** The account lock every write goes through is `WHERE id = ANY(…) AND owner_id = …`. A write cannot reach the funds check, let alone a balance, holding an account that is not the caller's. Checking ownership as a separate step before the lock would leave one more thing that each new write has to remember.

**Each caller is its own book.** A transaction that could credit another caller's account would need answers this ledger does not have yet: who sees it, whose feed it appears in, who may reverse it. Keeping every transaction inside one owner makes all of those the same answer, and lets the database enforce it with a comparison. Money between callers is a real need and a later piece of work, not an oversight.

**Nothing over HTTP sees the whole ledger.** Settling everyone's payments and checking everyone's balances are an operator's jobs, and they are commands, like issuing keys. A key that could see everything would be one more credential to lose, and every endpoint would have a second mode to get wrong.

**A fast hash for keys, on purpose.** Passwords need a slow hash because people choose guessable ones. An API key here is 256 random bits, so there is nothing to guess, and SHA-256 keeps authentication to one indexed read and one hash per request. Every request does that read, with no cache, which is what makes revoking a key take effect at once.

**A hold is a number on the account, not a transfer to a clearing account.** The other common design moves pending funds into a shared clearing account and out again at settlement. That keeps everything as ledger entries, but it posts money that has not moved, and it puts every pending payment in the system through one row. Here a pending payment raises `held` on its own source account. The posted balance stays what a statement would show, the funds check is `balance - held`, and payments from different customers never wait on each other until they settle.

**A settlement run needs no idempotency key.** Every other write takes one, because sending it twice would act twice. A run does not: a payment is settled by whichever run locks its row first, and a second run finds it already settled. Sending the request twice settles nothing twice, so there is nothing for a key to protect.

**A batch is one transaction, and each of its lines knows its payment.** Settling a hundred payments to one settlement account as a hundred transactions makes that account a queue a hundred long. Settling them as one transaction touches it once. The cost of one shared transaction is that its description can no longer say which payment a line is for, so entries carry a `paymentId`.

**A return is not a reversal.** When every payment had its own settlement transaction, returning one could reverse that transaction. A batch cannot be reversed for one payment's sake, so a return posts its own two entries, and the generic reversal endpoint refuses transactions that belong to payments. A payment's money now has one way back, and it is the one that also moves the payment's status.

**A payment never touches a balance.** It places or releases a hold and asks the ledger to post. The ledger stays the only code that changes balances, and a payment is a small state machine on top of it, with its transitions guarded by a lock on the payment row.

**The event feed orders by database transaction, not by event id.** "Give me events with an id above the last one I saw" loses events: ids are assigned at insert, not at commit, so a slow transaction can commit a lower id after a reader has moved past it. The feed returns only events from transactions older than every transaction still in progress, and orders by transaction id. That set can no longer change, so a cursor never skips. The cost is that one long write transaction anywhere on the PostgreSQL server delays the feed until it finishes. Events are late, never lost.

**A webhook subscription is a reader of the feed, not a queue of its own.** The usual design writes a row per event per subscriber and works through them. Here a subscription is one row with a cursor, and the worker does for it what any reader of the feed does: read what comes after the cursor, send it, move the cursor. There is no second copy of the events to keep in step with the first, and order comes for free.

**In order, and a failure holds the line.** A ledger's events are about the same few objects, and their order is the story: created, then settled, then returned. Sending past a failed event would mean every receiver has to cope with a return arriving before its payment. The price is that one event a receiver can never accept stops that subscription, which is why it pauses after enough failures and waits for a person.

**A lease, not a lock held across the request.** The obvious way to keep two workers off one subscription is to lock its row for the length of the delivery. That would hold a database transaction open for as long as a receiver takes to answer, and the event feed is held back by every open transaction: one slow receiver would delay events for every reader. So a worker claims a subscription by writing "mine until this time" and committing, and makes the request with nothing open. Each save after that checks the lease is still its own. A worker that stalls past its lease finds its save refused and cannot move the cursor back over another worker's progress.

**Webhooks are delivered by their own process.** The API answers requests and holds no state between them. A background loop inside it would make every copy of the API a worker too, whether or not that was wanted, and would tie delivery to the API's restarts. A separate command scales on its own and can be stopped without anything else noticing.

**Subscriptions are added by an operator, not by a caller.** A subscription tells the ledger to make requests to an address. Offered to anyone with a key, that is a way to make the ledger call things it should not. An operator can limit one to a caller's events, which is the piece that had to wait for events to have owners.

**The database defends its own invariants.** The balanced-transaction rule, append-only history and the payment state machine are triggers and constraints written by hand in the migrations. An application bug, a script or a second service sharing the database cannot commit an unbalanced transaction, rewrite history or move a payment backward.

**EF Core, with SQL where it matters.** EF Core does the mapping, the migrations and the ordinary queries. The statements where the exact SQL is the point (the row locks, the idempotency insert, the event feed, the webhook claim, the integrity check) are written out.

**One project, folders by concern.** `Domain`, `Ledger`, `Payments`, `Events`, `Webhooks`, `Idempotency`, `Access`, `Data`, `Api`. It is a small service, and splitting it into several assemblies would add ceremony without adding a boundary anything depends on.

## Tests

```bash
dotnet test
```

Most tests drive the real application over HTTP, in process, against a real PostgreSQL. By default the run starts a throwaway PostgreSQL container, so Docker is the only requirement. To use a server you already have, set `NEON_LEDGER_TEST_POSTGRES` to a connection string for a user that may create databases. Each test class gets its own freshly migrated database, and the tests in a class run in a different order every run, so one that leans on another fails here and not on someone else's machine. A failed run prints its seed; `NEON_LEDGER_TEST_ORDER=<seed> dotnet test` repeats the order.

CI runs formatting, a build with warnings as errors, and the tests on every push. The console has its own job: lint, formatting, its tests and a build. A third job starts the ledger and runs the console's parity script against it:

```bash
cd console && NEON_LEDGER_KEY=$KEY npm run parity    # needs the ledger running on localhost:5080
```

The same job subscribes the example receiver before the script runs and delivers to it afterwards. It passes only if the receiver verified one delivery for every event in the feed and refused none.

The webhook tests replace the network with a stand-in and move the clock by hand, so the test that fails four times, waits out each backoff and then sits paused for two days takes a fraction of a second. `WebhookTransportTests` is the exception: it sends real requests to a real listener on the machine.

### Changing the schema

```bash
dotnet tool restore
dotnet ef migrations add <Name> --project src/NeonLedger.Api --output-dir Data/Migrations
```

The server never migrates on start. Apply migrations with `dotnet run --project src/NeonLedger.Api -- migrate`.

## Known limits

- **Callers cannot pay each other.** Every transaction and payment stays inside one caller's accounts. There is no shared account and no way to grant another caller access to one.
- **No key sees the whole ledger.** An auditor or a reconciliation job that needs every caller's accounts has to use the commands or the database. Within a caller there are two permission levels and nothing finer.
- **Ids count across the whole ledger.** Entry ids and event cursors are one sequence for all callers, so a caller can tell how busy the ledger is from the gaps, though not what anyone else did.
- **An owner is not a record of who acted.** A settlement batch posted by the `settle` command belongs to the caller whose payments it settled. Which key sent a request is not stored, beyond the caller its idempotency key belongs to.
- **Keys do not expire, and failed attempts are not counted.** There is no rate limit or lockout in the service; that belongs in front of it. Every request reads its key from the database.
- **A settlement run needs something to start it.** The service has no clock of its own: a scheduler has to run `settle` or call the endpoint. The calendar is UTC, with no business days, holidays or cutoff times, and a run for a future date settles early if asked to. There are no files and no connection to a bank or network. Return windows and return codes are not checked; the reason is stored as given.
- **A refused batch waits for a person.** A run reports it and leaves its payments pending. Nothing retries the payments one at a time to find the one that cannot settle.
- **A busy account is still a queue for everything but settlement.** Every write that touches an account waits for the one before it. Settlement runs batch their entries, so a settlement account is written once per batch. Deposits, instant payments and returns still write it once each, and a very busy one would need sharding, which is not built.
- **A payment has one source, one destination and no fee.** A payment with a fee can be posted as a multi-entry transaction, but not yet as a payment with a lifecycle. There are no partial returns.
- **One currency per transaction.** There is no foreign exchange. Currency codes are checked for shape, not against the ISO 4217 list.
- **A long write transaction on the same PostgreSQL server delays the event feed**, and webhooks with it. A webhook also waits for the worker's next look at the feed, a second by default.
- **One event a receiver never accepts stops that subscription.** That is the cost of delivering in order. There is no way to skip an event or set it aside; someone has to fix the receiver and resume the subscription.
- **Webhook signing secrets are stored as they are.** Signing needs the secret itself, so a hash will not do, and encrypting them with a key held elsewhere is not built. A copy of the database holds working signing secrets. A secret cannot be replaced: a new one means a new subscription.
- **A subscription that starts "from now" can get a few events from just before**: those written while an older database transaction was still open.
- **Webhook addresses are checked for `https` and nothing else.** The worker will call whatever the address resolves to, a private one included. That is acceptable only because subscriptions are added from the command line.
- **Delivery attempts are kept forever**, like idempotency keys. A subscription can be limited to one caller's events, but callers cannot add or see subscriptions themselves.
- **Idempotency keys are kept forever.** There is no expiry job.
- **The integrity check reads every entry.** It is an operational tool for a schedule, not something to call per request.

## Roadmap

1. **A settlement calendar**: business days, holidays and cutoff times.
2. **Money between callers**: a transfer both sides can see, with rules for who may reverse it.

## License

MIT. See [LICENSE](LICENSE).
