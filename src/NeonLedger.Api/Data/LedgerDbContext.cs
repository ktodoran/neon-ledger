using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using NeonLedger.Access;
using NeonLedger.Domain;
using NeonLedger.Events;
using NeonLedger.Idempotency;
using NeonLedger.Payments;
using NeonLedger.Webhooks;

namespace NeonLedger.Data;

public sealed class LedgerDbContext(DbContextOptions<LedgerDbContext> options) : DbContext(options)
{
    public DbSet<Account> Accounts => Set<Account>();

    public DbSet<JournalTransaction> Transactions => Set<JournalTransaction>();

    public DbSet<Entry> Entries => Set<Entry>();

    public DbSet<IdempotencyRecord> IdempotencyKeys => Set<IdempotencyRecord>();

    public DbSet<EventRecord> Events => Set<EventRecord>();

    public DbSet<Payment> Payments => Set<Payment>();

    public DbSet<Caller> Callers => Set<Caller>();

    public DbSet<ApiKey> ApiKeys => Set<ApiKey>();

    public DbSet<WebhookSubscription> WebhookSubscriptions => Set<WebhookSubscription>();

    public DbSet<WebhookAttempt> WebhookAttempts => Set<WebhookAttempt>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // Stored as 'debit' / 'credit' so the SQL in the migrations and the integrity check can read them.
        var direction = new ValueConverter<Direction, string>(
            value => value == Direction.Debit ? "debit" : "credit",
            value => value == "debit" ? Direction.Debit : Direction.Credit);

        modelBuilder.Entity<Account>(account =>
        {
            account.ToTable("accounts", table =>
            {
                table.HasCheckConstraint("ck_accounts_available_not_negative", "allow_negative OR balance - held >= 0");
                table.HasCheckConstraint("ck_accounts_held_not_negative", "held >= 0");
                table.HasCheckConstraint("ck_accounts_normal_balance", "normal_balance IN ('debit', 'credit')");
                table.HasCheckConstraint("ck_accounts_currency", "currency ~ '^[A-Z]{3}$'");
            });
            account.HasKey(a => a.Id);
            account.Property(a => a.Id).ValueGeneratedNever();
            account.Property(a => a.Name).HasMaxLength(Account.MaxNameLength);
            account.Property(a => a.Currency).HasColumnType("char(3)");
            account.Property(a => a.NormalBalance).HasConversion(direction).HasMaxLength(6);

            // Serves "this caller's accounts, oldest first". The foreign keys from owner_id to
            // callers, and the triggers that keep one caller's rows apart from another's, are
            // written by hand in the AccountOwnership migration.
            account.HasIndex(a => new { a.OwnerId, a.Id });
        });

        modelBuilder.Entity<JournalTransaction>(transaction =>
        {
            transaction.ToTable("transactions");
            transaction.HasKey(t => t.Id);
            transaction.Property(t => t.Id).ValueGeneratedNever();
            transaction.Property(t => t.Description).HasMaxLength(JournalTransaction.MaxDescriptionLength);
            transaction.Property(t => t.Currency).HasColumnType("char(3)");

            // A transaction can be reversed at most once.
            transaction.HasIndex(t => t.ReversesTransactionId).IsUnique();
            transaction.HasOne<JournalTransaction>()
                .WithOne()
                .HasForeignKey<JournalTransaction>(t => t.ReversesTransactionId)
                .OnDelete(DeleteBehavior.Restrict);

            transaction.HasMany(t => t.Entries)
                .WithOne()
                .HasForeignKey(e => e.TransactionId)
                .OnDelete(DeleteBehavior.Restrict);
            transaction.Navigation(t => t.Entries).HasField("_entries");
        });

        modelBuilder.Entity<Entry>(entry =>
        {
            entry.ToTable("entries", table =>
            {
                table.HasCheckConstraint("ck_entries_amount_positive", "amount > 0");
                table.HasCheckConstraint("ck_entries_direction", "direction IN ('debit', 'credit')");
            });
            entry.HasKey(e => e.Id);
            entry.Property(e => e.Id).UseIdentityAlwaysColumn();
            entry.Property(e => e.Direction).HasConversion(direction).HasMaxLength(6);
            entry.HasOne<Account>()
                .WithMany()
                .HasForeignKey(e => e.AccountId)
                .OnDelete(DeleteBehavior.Restrict);

            entry.HasOne<Payment>()
                .WithMany()
                .HasForeignKey(e => e.PaymentId)
                .OnDelete(DeleteBehavior.Restrict);

            // Serves "entries for this account, newest first".
            entry.HasIndex(e => new { e.AccountId, e.Id }).IsDescending(false, true);

            // Serves "the entries posted for this payment". Most entries are for none.
            entry.HasIndex(e => e.PaymentId).HasFilter("payment_id IS NOT NULL");
        });

        modelBuilder.Entity<Payment>(payment =>
        {
            payment.ToTable("payments", table =>
            {
                table.HasCheckConstraint("ck_payments_amount_positive", "amount > 0");
                table.HasCheckConstraint("ck_payments_rail", "rail IN ('instant', 'ach')");
                table.HasCheckConstraint("ck_payments_status", "status IN ('pending', 'settled', 'canceled', 'returned')");
                table.HasCheckConstraint("ck_payments_distinct_accounts", "source_account_id <> destination_account_id");

                // A row can only say what its status allows it to say.
                table.HasCheckConstraint(
                    "ck_payments_settlement_matches_status",
                    "(settlement_transaction_id IS NOT NULL) = (status IN ('settled', 'returned'))");
                table.HasCheckConstraint(
                    "ck_payments_return_matches_status",
                    "(return_transaction_id IS NOT NULL) = (status = 'returned') AND (return_reason IS NOT NULL) = (status = 'returned')");
                table.HasCheckConstraint("ck_payments_instant_is_final", "rail <> 'instant' OR status = 'settled'");
            });
            payment.HasKey(p => p.Id);
            payment.Property(p => p.Id).ValueGeneratedNever();
            payment.Property(p => p.Rail).HasConversion(Lowercase<PaymentRail>()).HasMaxLength(16);
            payment.Property(p => p.Status).HasConversion(Lowercase<PaymentStatus>()).HasMaxLength(16);
            payment.Property(p => p.Currency).HasColumnType("char(3)");
            payment.Property(p => p.Description).HasMaxLength(Payment.MaxDescriptionLength);
            payment.Property(p => p.ReturnReason).HasMaxLength(Payment.MaxReturnReasonLength);
            payment.HasOne<Account>().WithMany().HasForeignKey(p => p.SourceAccountId).OnDelete(DeleteBehavior.Restrict);
            payment.HasOne<Account>().WithMany().HasForeignKey(p => p.DestinationAccountId).OnDelete(DeleteBehavior.Restrict);
            payment.HasOne<JournalTransaction>().WithMany().HasForeignKey(p => p.SettlementTransactionId).OnDelete(DeleteBehavior.Restrict);
            payment.HasOne<JournalTransaction>().WithMany().HasForeignKey(p => p.ReturnTransactionId).OnDelete(DeleteBehavior.Restrict);

            // Serves "what is this account holding funds for", which the integrity check asks.
            payment.HasIndex(p => new { p.SourceAccountId, p.Status });

            // Kept by name: the index below starts with the same column but covers only
            // pending payments, so it cannot stand in for this one.
            payment.HasIndex(p => p.DestinationAccountId);

            // Serves a settlement run: the pending payments going to one account, in the
            // order it settles them. Settled payments leave the index.
            payment.HasIndex(p => new { p.DestinationAccountId, p.EffectiveDate, p.CreatedAt, p.Id })
                .HasFilter("status = 'pending'")
                .HasDatabaseName("ix_payments_due");
        });

        modelBuilder.Entity<EventRecord>(record =>
        {
            record.ToTable("events");
            record.HasKey(e => e.Id);
            record.Property(e => e.Id).UseIdentityAlwaysColumn();

            // The id of the writing transaction, as a number the feed can compare and sort.
            record.Property(e => e.Txid).HasDefaultValueSql("(pg_current_xact_id()::text::bigint)");
            record.Property(e => e.Type).HasMaxLength(EventRecord.MaxTypeLength);
            record.Property(e => e.Payload).HasColumnType("jsonb");
            record.HasIndex(e => new { e.Txid, e.Id });

            // Serves one caller's reading of the feed.
            record.HasIndex(e => new { e.OwnerId, e.Txid, e.Id });
        });

        modelBuilder.Entity<IdempotencyRecord>(record =>
        {
            record.ToTable("idempotency_keys");
            record.HasKey(r => new { r.CallerId, r.Key });
            record.HasOne<Caller>().WithMany().HasForeignKey(r => r.CallerId).OnDelete(DeleteBehavior.Restrict);
            record.Property(r => r.Key).HasMaxLength(IdempotencyRecord.MaxKeyLength);
            record.Property(r => r.Operation).HasMaxLength(64);
            record.Property(r => r.RequestHash).HasColumnType("char(64)");
        });

        modelBuilder.Entity<WebhookSubscription>(subscription =>
        {
            subscription.ToTable("webhook_subscriptions", table =>
                table.HasCheckConstraint("ck_webhook_subscriptions_status", "status IN ('active', 'paused', 'removed')"));
            subscription.HasKey(s => s.Id);
            subscription.Property(s => s.Id).ValueGeneratedNever();
            subscription.Property(s => s.Url).HasMaxLength(WebhookSubscription.MaxUrlLength);
            subscription.Property(s => s.Secret).HasMaxLength(80);
            subscription.Property(s => s.Status).HasConversion(Lowercase<WebhookStatus>()).HasMaxLength(8);
            subscription.Property(s => s.LastError).HasMaxLength(WebhookSubscription.MaxErrorLength);

            // An update from a worker whose lease was taken over matches no row and is refused.
            subscription.Property(s => s.LeaseId).IsConcurrencyToken();
            subscription.Ignore(s => s.Cursor);
            subscription.HasOne<Caller>().WithMany().HasForeignKey(s => s.CallerId).OnDelete(DeleteBehavior.Restrict);

            // Serves the worker's question: which active subscription is due next.
            subscription.HasIndex(s => new { s.NextAttemptAt, s.Id }).HasFilter("status = 'active'");
        });

        modelBuilder.Entity<WebhookAttempt>(attempt =>
        {
            attempt.ToTable("webhook_attempts");
            attempt.HasKey(a => a.Id);
            attempt.Property(a => a.Id).UseIdentityAlwaysColumn();
            attempt.Property(a => a.EventType).HasMaxLength(EventRecord.MaxTypeLength);
            attempt.Property(a => a.Error).HasMaxLength(WebhookSubscription.MaxErrorLength);
            attempt.Ignore(a => a.Succeeded);
            attempt.HasOne<WebhookSubscription>().WithMany().HasForeignKey(a => a.SubscriptionId).OnDelete(DeleteBehavior.Restrict);

            // Serves "the latest attempts for this subscription".
            attempt.HasIndex(a => new { a.SubscriptionId, a.Id }).IsDescending(false, true);
        });

        modelBuilder.Entity<Caller>(caller =>
        {
            caller.ToTable("callers");
            caller.HasKey(c => c.Id);
            caller.Property(c => c.Id).ValueGeneratedNever();
            caller.Property(c => c.Name).HasMaxLength(Caller.MaxNameLength);
            caller.HasIndex(c => c.Name).IsUnique();
        });

        modelBuilder.Entity<ApiKey>(key =>
        {
            key.ToTable("api_keys", table =>
                table.HasCheckConstraint("ck_api_keys_access", "access IN ('read', 'write')"));
            key.HasKey(k => k.Id);
            key.Property(k => k.Id).HasColumnType($"char({ApiKey.IdLength})");
            key.Property(k => k.SecretHash).HasColumnType("char(64)");
            key.Property(k => k.Access).HasConversion(Lowercase<AccessLevel>()).HasMaxLength(8);
            key.HasOne(k => k.Caller).WithMany().HasForeignKey(k => k.CallerId).OnDelete(DeleteBehavior.Restrict);
        });
    }

    /// <summary>Stores an enum as its lowercase name, so the SQL constraints and triggers can read it.</summary>
    private static ValueConverter<TEnum, string> Lowercase<TEnum>()
        where TEnum : struct, Enum =>
        new(value => value.ToString().ToLowerInvariant(), value => Enum.Parse<TEnum>(value, true));
}
