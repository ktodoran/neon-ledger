using Microsoft.EntityFrameworkCore;
using NeonLedger.Api;
using NeonLedger.Data;
using NeonLedger.Domain;
using NeonLedger.Events;
using NeonLedger.Ledger;

namespace NeonLedger.Payments;

/// <summary>One transaction that settled a group of payments going to the same account.</summary>
public sealed record SettledBatch(Guid TransactionId, Guid DestinationAccountId, string Currency, int Payments, long Amount);

/// <summary>A group of payments a run could not settle. They stay pending.</summary>
public sealed record FailedBatch(Guid DestinationAccountId, string Code, string Detail);

public sealed record SettlementRunResult(DateOnly AsOf, IReadOnlyList<SettledBatch> Batches, IReadOnlyList<FailedBatch> Failed)
{
    public int PaymentsSettled => Batches.Sum(batch => batch.Payments);
}

/// <summary>
/// Settles every pending payment whose effective date has come.
///
/// Payments going to the same account are settled together, in one ledger transaction:
/// a debit for each payment and a single credit for their total. An account that many
/// payments point at, such as a settlement account, is locked and written once per batch
/// instead of once per payment.
///
/// Each batch is its own database transaction. A run that stops partway leaves the batches
/// it finished settled and the rest pending, and the next run picks them up. Runs may also
/// overlap: a payment row is locked while it is being settled, and a run skips rows that
/// are locked, so no payment is settled twice and no run waits for another.
///
/// Locks are taken in the order everything else takes them: payment rows first, then
/// accounts in id order.
/// </summary>
public sealed class SettlementRunner(LedgerDbContext db, LedgerService ledger, EventLog events, TimeProvider clock)
{
    /// <summary>
    /// The most payments in one batch. A ledger transaction holds at most
    /// <see cref="LedgerService.MaxEntries"/> entries, and a batch needs one more than it has payments.
    /// </summary>
    public const int MaxBatchSize = LedgerService.MaxEntries - 1;

    /// <param name="ownerId">Settle only this caller's payments. Null means everyone's, which only the <c>settle</c> command asks for.</param>
    /// <param name="asOf">Settle payments effective on or before this date. Null means today, in UTC.</param>
    /// <param name="cancellationToken">Stops the run between batches.</param>
    public async Task<SettlementRunResult> RunAsync(Guid? ownerId, DateOnly? asOf, CancellationToken cancellationToken)
    {
        if (db.Database.CurrentTransaction is not null)
        {
            throw new InvalidOperationException("A settlement run commits each batch itself and cannot run inside another transaction.");
        }

        var date = asOf ?? PaymentService.Today(clock.GetUtcNow());
        var batches = new List<SettledBatch>();
        var failed = new List<FailedBatch>();

        // Oldest work first. The order is by when the payments were created, not by
        // account id, so that it is the same every time for the same payments.
        var destinations = await db.Payments.AsNoTracking()
            .Where(p => p.Status == PaymentStatus.Pending && p.EffectiveDate <= date && (ownerId == null || p.OwnerId == ownerId))
            .GroupBy(p => p.DestinationAccountId)
            .Select(group => new { DestinationAccountId = group.Key, First = group.Min(p => p.CreatedAt) })
            .OrderBy(group => group.First)
            .ThenBy(group => group.DestinationAccountId)
            .Select(group => group.DestinationAccountId)
            .ToListAsync(cancellationToken);

        foreach (var destination in destinations)
        {
            // Keep taking batches for this account until none of its payments are due,
            // or one batch is refused. A refused batch would be picked again, so stop there.
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (batch, failure) = await SettleBatchAsync(destination, date, cancellationToken);
                if (batch is not null)
                {
                    batches.Add(batch);
                    continue;
                }

                if (failure is not null)
                {
                    failed.Add(failure);
                }

                break;
            }
        }

        return new SettlementRunResult(date, batches, failed);
    }

    private async Task<(SettledBatch? Batch, FailedBatch? Failure)> SettleBatchAsync(Guid destination, DateOnly date, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            // SKIP LOCKED: a payment another run, or a caller settling or canceling it by
            // hand, is working on is left to them.
            var payments = await db.Payments
                .FromSql(
                    $"""
                    SELECT * FROM payments
                    WHERE status = 'pending' AND destination_account_id = {destination} AND effective_date <= {date}
                    ORDER BY effective_date, created_at, id
                    LIMIT {MaxBatchSize}
                    FOR UPDATE SKIP LOCKED
                    """)
                .ToListAsync(cancellationToken);
            if (payments.Count == 0)
            {
                return (null, null);
            }

            var total = payments.Sum(p => p.Amount);
            var lines = payments
                .Select(p => new EntryLine(p.SourceAccountId, Direction.Debit, p.Amount, p.Id))
                .Append(new EntryLine(destination, Direction.Credit, total))
                .ToList();
            var description = payments.Count == 1 ? "Settlement of 1 payment" : $"Settlement of {payments.Count} payments";
            // An account has one owner and a payment's accounts share theirs, so every
            // payment into this account belongs to the same caller, and so does the batch.
            var posted = await ledger.PostAsync(
                payments[0].OwnerId,
                new PostTransaction(description, lines),
                [.. payments.Select(p => new HoldRelease(p.SourceAccountId, p.Amount))],
                cancellationToken);
            if (!posted.IsSuccess)
            {
                // Nothing in this batch is kept. Every payment in it stays pending and held.
                await transaction.RollbackAsync(cancellationToken);
                return (null, new FailedBatch(destination, posted.Error.Code, posted.Error.Message));
            }

            var now = clock.GetUtcNow();
            foreach (var payment in payments)
            {
                payment.Settle(posted.Value.Id, now);
                events.Append(payment.OwnerId, EventTypes.PaymentSettled, PaymentResponse.From(payment));
            }

            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return (new SettledBatch(posted.Value.Id, destination, posted.Value.Currency, payments.Count, total), null);
        }
        finally
        {
            // The next batch starts from what is in the database, not from what this one loaded.
            db.ChangeTracker.Clear();
        }
    }
}
