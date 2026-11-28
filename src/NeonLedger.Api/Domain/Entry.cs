namespace NeonLedger.Domain;

public sealed class Entry
{
    private Entry()
    {
    }

    internal Entry(Guid transactionId, Guid accountId, Direction direction, long amount, long balanceAfter, Guid? paymentId)
    {
        PaymentId = paymentId;
        TransactionId = transactionId;
        AccountId = accountId;
        Direction = direction;
        Amount = amount;
        BalanceAfter = balanceAfter;
    }

    /// <summary>Assigned by the database. Increases in posting order within an account.</summary>
    public long Id { get; private set; }

    public Guid TransactionId { get; private set; }

    public Guid AccountId { get; private set; }

    public Direction Direction { get; private set; }

    /// <summary>Minor units, always positive. The direction carries the sign.</summary>
    public long Amount { get; private set; }

    /// <summary>The account's balance immediately after this entry.</summary>
    public long BalanceAfter { get; private set; }

    /// <summary>
    /// The payment this entry was posted for, when it was posted for exactly one. It is what
    /// lets one settlement transaction carry many payments and each line still say whose it is.
    /// </summary>
    public Guid? PaymentId { get; private set; }
}
