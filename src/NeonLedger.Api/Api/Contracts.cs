using System.Text.Json;
using NeonLedger.Domain;
using NeonLedger.Payments;

namespace NeonLedger.Api;

public sealed record CreateAccountRequest(string? Name, string? Currency, Direction? NormalBalance, bool AllowNegative = false);

public sealed record AccountResponse(
    Guid Id,
    string Name,
    string Currency,
    Direction NormalBalance,
    bool AllowNegative,
    long Balance,
    long Held,
    long Available,
    DateTimeOffset CreatedAt)
{
    public static AccountResponse From(Account account) =>
        new(
            account.Id,
            account.Name,
            account.Currency,
            account.NormalBalance,
            account.AllowNegative,
            account.Balance,
            account.Held,
            account.Available,
            account.CreatedAt);
}

/// <summary>A page of accounts, oldest first. <see cref="NextAfter"/> is null on the last page.</summary>
public sealed record AccountPage(IReadOnlyList<AccountResponse> Items, Guid? NextAfter);

public sealed record EntryRequest(Guid AccountId, Direction? Direction, long Amount);

public sealed record PostTransactionRequest(string? Description, IReadOnlyList<EntryRequest?>? Entries);

/// <param name="Id">The entry's place in the ledger's one sequence.</param>
/// <param name="AccountId">The account it was posted to.</param>
/// <param name="Direction">Debit or credit.</param>
/// <param name="Amount">In minor units.</param>
/// <param name="BalanceAfter">The account's balance once this entry was applied.</param>
/// <param name="PaymentId">The payment it was posted for, when it was posted for exactly one.</param>
public sealed record EntryResponse(long Id, Guid AccountId, Direction Direction, long Amount, long BalanceAfter, Guid? PaymentId);

public sealed record TransactionResponse(
    Guid Id,
    string Description,
    string Currency,
    DateTimeOffset PostedAt,
    Guid? ReversesTransactionId,
    IReadOnlyList<EntryResponse> Entries)
{
    public static TransactionResponse From(JournalTransaction transaction) =>
        new(
            transaction.Id,
            transaction.Description,
            transaction.Currency,
            transaction.PostedAt,
            transaction.ReversesTransactionId,
            [.. transaction.Entries.OrderBy(e => e.Id).Select(e => new EntryResponse(e.Id, e.AccountId, e.Direction, e.Amount, e.BalanceAfter, e.PaymentId))]);
}

public sealed record AccountEntryResponse(
    long Id,
    Guid TransactionId,
    string Description,
    Direction Direction,
    long Amount,
    long BalanceAfter,
    DateTimeOffset PostedAt,
    Guid? PaymentId);

/// <summary>One page of an account's entries, newest first. Pass <c>NextBefore</c> as <c>before</c> for the next page.</summary>
public sealed record EntryPage(IReadOnlyList<AccountEntryResponse> Items, long? NextBefore);

/// <summary>One event. <c>Cursor</c> is this event's position in the feed.</summary>
public sealed record EventResponse(string Cursor, string Type, DateTimeOffset OccurredAt, JsonElement Data);

/// <summary>A page of the event feed, oldest first. Pass <c>NextCursor</c> as <c>after</c> to continue.</summary>
public sealed record EventPage(IReadOnlyList<EventResponse> Items, string NextCursor);

/// <param name="Rail">instant or ach.</param>
/// <param name="SourceAccountId">Where the money comes from.</param>
/// <param name="DestinationAccountId">Where it goes.</param>
/// <param name="Amount">In minor units.</param>
/// <param name="Description">What it is for.</param>
/// <param name="EffectiveDate">For an ACH payment, the first day a settlement run may settle it. Today if left out.</param>
public sealed record CreatePaymentRequest(
    PaymentRail? Rail,
    Guid SourceAccountId,
    Guid DestinationAccountId,
    long Amount,
    string? Description,
    DateOnly? EffectiveDate = null);

public sealed record ReturnPaymentRequest(string? Reason);

public sealed record PaymentResponse(
    Guid Id,
    PaymentRail Rail,
    PaymentStatus Status,
    Guid SourceAccountId,
    Guid DestinationAccountId,
    long Amount,
    string Currency,
    string Description,
    DateOnly EffectiveDate,
    Guid? SettlementTransactionId,
    Guid? ReturnTransactionId,
    string? ReturnReason,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public static PaymentResponse From(Payment payment) =>
        new(
            payment.Id,
            payment.Rail,
            payment.Status,
            payment.SourceAccountId,
            payment.DestinationAccountId,
            payment.Amount,
            payment.Currency,
            payment.Description,
            payment.EffectiveDate,
            payment.SettlementTransactionId,
            payment.ReturnTransactionId,
            payment.ReturnReason,
            payment.CreatedAt,
            payment.UpdatedAt);
}

/// <param name="AsOf">Settle payments effective on or before this date. Today, in UTC, if left out.</param>
public sealed record SettlementRunRequest(DateOnly? AsOf);

public sealed record SettlementBatchResponse(Guid TransactionId, Guid DestinationAccountId, string Currency, int Payments, long Amount);

public sealed record SettlementFailureResponse(Guid DestinationAccountId, string Code, string Detail);

/// <param name="AsOf">The date the run settled up to.</param>
/// <param name="PaymentsSettled">How many payments it settled.</param>
/// <param name="Batches">One per ledger transaction it posted.</param>
/// <param name="Failed">Groups of payments it could not settle. They are still pending.</param>
public sealed record SettlementRunResponse(
    DateOnly AsOf,
    int PaymentsSettled,
    IReadOnlyList<SettlementBatchResponse> Batches,
    IReadOnlyList<SettlementFailureResponse> Failed)
{
    public static SettlementRunResponse From(SettlementRunResult result) =>
        new(
            result.AsOf,
            result.PaymentsSettled,
            [.. result.Batches.Select(b => new SettlementBatchResponse(b.TransactionId, b.DestinationAccountId, b.Currency, b.Payments, b.Amount))],
            [.. result.Failed.Select(f => new SettlementFailureResponse(f.DestinationAccountId, f.Code, f.Detail))]);
}

public sealed record AccountMismatch(Guid AccountId, long StoredBalance, long BalanceFromEntries);

public sealed record HoldMismatch(Guid AccountId, long StoredHeld, long HeldFromPayments);

public sealed record IntegrityReport(
    bool Consistent,
    long DebitsMinusCredits,
    int AccountsChecked,
    IReadOnlyList<AccountMismatch> Mismatches,
    IReadOnlyList<HoldMismatch> HoldMismatches);
