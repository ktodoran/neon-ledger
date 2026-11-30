using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NeonLedger.Data.Migrations
{
    /// <inheritdoc />
    public partial class AccountOwnership : Migration
    {
        /// <summary>
        /// The caller that everything already in a ledger is given to. Its transactions may
        /// join accounts that different callers opened, so it cannot be divided between them.
        /// </summary>
        private const string BeforeOwnership = "00000000-0000-7000-8000-000000000002";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                $"""
                INSERT INTO callers (id, name, created_at)
                SELECT '{BeforeOwnership}', 'before-ownership', now()
                WHERE EXISTS (SELECT 1 FROM accounts)
                ON CONFLICT (id) DO NOTHING;
                """);

            migrationBuilder.AddColumn<Guid>(
                name: "caller_id",
                table: "webhook_subscriptions",
                type: "uuid",
                nullable: true);

            // Added with a default so that rows already there get an owner without being
            // updated: transactions and events refuse updates. The default is dropped below.
            foreach (var table in new[] { "accounts", "transactions", "payments", "events" })
            {
                migrationBuilder.AddColumn<Guid>(
                    name: "owner_id",
                    table: table,
                    type: "uuid",
                    nullable: false,
                    defaultValue: new Guid(BeforeOwnership));
            }

            migrationBuilder.Sql(
                """
                ALTER TABLE accounts ALTER COLUMN owner_id DROP DEFAULT;
                ALTER TABLE transactions ALTER COLUMN owner_id DROP DEFAULT;
                ALTER TABLE payments ALTER COLUMN owner_id DROP DEFAULT;
                ALTER TABLE events ALTER COLUMN owner_id DROP DEFAULT;

                ALTER TABLE accounts ADD CONSTRAINT fk_accounts_callers_owner_id FOREIGN KEY (owner_id) REFERENCES callers (id);
                ALTER TABLE transactions ADD CONSTRAINT fk_transactions_callers_owner_id FOREIGN KEY (owner_id) REFERENCES callers (id);
                ALTER TABLE payments ADD CONSTRAINT fk_payments_callers_owner_id FOREIGN KEY (owner_id) REFERENCES callers (id);
                ALTER TABLE events ADD CONSTRAINT fk_events_callers_owner_id FOREIGN KEY (owner_id) REFERENCES callers (id);
                """);

            migrationBuilder.CreateIndex(
                name: "ix_webhook_subscriptions_caller_id",
                table: "webhook_subscriptions",
                column: "caller_id");

            migrationBuilder.CreateIndex(
                name: "ix_events_owner_id_txid_id",
                table: "events",
                columns: new[] { "owner_id", "txid", "id" });

            migrationBuilder.CreateIndex(
                name: "ix_accounts_owner_id_id",
                table: "accounts",
                columns: new[] { "owner_id", "id" });

            migrationBuilder.AddForeignKey(
                name: "fk_webhook_subscriptions_callers_caller_id",
                table: "webhook_subscriptions",
                column: "caller_id",
                principalTable: "callers",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            // One caller's books stay apart from another's, whatever writes to the database.

            // 1. An entry joins an account and a transaction. They must have the same owner.
            //    Entries and transactions are append-only, so checking the insert is enough.
            migrationBuilder.Sql(
                """
                CREATE FUNCTION ledger_assert_entry_owner() RETURNS trigger AS $$
                DECLARE
                    account_owner uuid;
                    transaction_owner uuid;
                BEGIN
                    SELECT owner_id INTO account_owner FROM accounts WHERE id = NEW.account_id;
                    SELECT owner_id INTO transaction_owner FROM transactions WHERE id = NEW.transaction_id;

                    IF account_owner IS DISTINCT FROM transaction_owner THEN
                        RAISE EXCEPTION 'entry joins account % and transaction %, which belong to different callers', NEW.account_id, NEW.transaction_id
                            USING ERRCODE = 'check_violation';
                    END IF;
                    RETURN NEW;
                END;
                $$ LANGUAGE plpgsql;

                CREATE TRIGGER entries_same_owner
                    BEFORE INSERT ON entries
                    FOR EACH ROW EXECUTE FUNCTION ledger_assert_entry_owner();
                """);

            // 2. A payment and both of its accounts have the same owner.
            migrationBuilder.Sql(
                """
                CREATE FUNCTION ledger_assert_payment_owner() RETURNS trigger AS $$
                BEGIN
                    IF EXISTS (
                        SELECT 1 FROM accounts
                        WHERE id IN (NEW.source_account_id, NEW.destination_account_id)
                          AND owner_id <> NEW.owner_id) THEN
                        RAISE EXCEPTION 'payment % names an account that belongs to a different caller', NEW.id
                            USING ERRCODE = 'check_violation';
                    END IF;
                    RETURN NEW;
                END;
                $$ LANGUAGE plpgsql;

                CREATE TRIGGER payments_same_owner
                    BEFORE INSERT ON payments
                    FOR EACH ROW EXECUTE FUNCTION ledger_assert_payment_owner();
                """);

            // 3. An owner never changes. Transactions and events already refuse every update;
            //    accounts and payments are updated all the time, so each needs to say so.
            migrationBuilder.Sql(
                """
                CREATE FUNCTION ledger_reject_owner_change() RETURNS trigger AS $$
                BEGIN
                    RAISE EXCEPTION 'an account''s owner cannot change'
                        USING ERRCODE = 'restrict_violation';
                END;
                $$ LANGUAGE plpgsql;

                CREATE TRIGGER accounts_owner_fixed
                    BEFORE UPDATE OF owner_id ON accounts
                    FOR EACH ROW WHEN (OLD.owner_id IS DISTINCT FROM NEW.owner_id)
                    EXECUTE FUNCTION ledger_reject_owner_change();

                CREATE OR REPLACE FUNCTION ledger_guard_payment_change() RETURNS trigger AS $$
                BEGIN
                    IF TG_OP = 'DELETE' THEN
                        RAISE EXCEPTION 'payments cannot be deleted'
                            USING ERRCODE = 'restrict_violation';
                    END IF;

                    IF (NEW.id, NEW.owner_id, NEW.rail, NEW.amount, NEW.currency, NEW.description,
                        NEW.source_account_id, NEW.destination_account_id, NEW.created_at, NEW.effective_date)
                       IS DISTINCT FROM
                       (OLD.id, OLD.owner_id, OLD.rail, OLD.amount, OLD.currency, OLD.description,
                        OLD.source_account_id, OLD.destination_account_id, OLD.created_at, OLD.effective_date) THEN
                        RAISE EXCEPTION 'a payment''s owner, rail, amount, currency, description, accounts and effective date cannot change'
                            USING ERRCODE = 'restrict_violation';
                    END IF;

                    IF NEW.status <> OLD.status AND NOT (
                           (OLD.status = 'pending' AND NEW.status IN ('settled', 'canceled'))
                        OR (OLD.status = 'settled' AND NEW.status = 'returned')) THEN
                        RAISE EXCEPTION 'a payment cannot go from % to %', OLD.status, NEW.status
                            USING ERRCODE = 'restrict_violation';
                    END IF;

                    RETURN NEW;
                END;
                $$ LANGUAGE plpgsql;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                DROP TRIGGER accounts_owner_fixed ON accounts;
                DROP FUNCTION ledger_reject_owner_change();
                DROP TRIGGER payments_same_owner ON payments;
                DROP FUNCTION ledger_assert_payment_owner();
                DROP TRIGGER entries_same_owner ON entries;
                DROP FUNCTION ledger_assert_entry_owner();

                CREATE OR REPLACE FUNCTION ledger_guard_payment_change() RETURNS trigger AS $$
                BEGIN
                    IF TG_OP = 'DELETE' THEN
                        RAISE EXCEPTION 'payments cannot be deleted'
                            USING ERRCODE = 'restrict_violation';
                    END IF;

                    IF (NEW.id, NEW.rail, NEW.amount, NEW.currency, NEW.description,
                        NEW.source_account_id, NEW.destination_account_id, NEW.created_at, NEW.effective_date)
                       IS DISTINCT FROM
                       (OLD.id, OLD.rail, OLD.amount, OLD.currency, OLD.description,
                        OLD.source_account_id, OLD.destination_account_id, OLD.created_at, OLD.effective_date) THEN
                        RAISE EXCEPTION 'a payment''s rail, amount, currency, description, accounts and effective date cannot change'
                            USING ERRCODE = 'restrict_violation';
                    END IF;

                    IF NEW.status <> OLD.status AND NOT (
                           (OLD.status = 'pending' AND NEW.status IN ('settled', 'canceled'))
                        OR (OLD.status = 'settled' AND NEW.status = 'returned')) THEN
                        RAISE EXCEPTION 'a payment cannot go from % to %', OLD.status, NEW.status
                            USING ERRCODE = 'restrict_violation';
                    END IF;

                    RETURN NEW;
                END;
                $$ LANGUAGE plpgsql;
                """);

            migrationBuilder.DropForeignKey(
                name: "fk_webhook_subscriptions_callers_caller_id",
                table: "webhook_subscriptions");

            migrationBuilder.DropIndex(
                name: "ix_webhook_subscriptions_caller_id",
                table: "webhook_subscriptions");

            migrationBuilder.DropIndex(
                name: "ix_events_owner_id_txid_id",
                table: "events");

            migrationBuilder.DropIndex(
                name: "ix_accounts_owner_id_id",
                table: "accounts");

            migrationBuilder.DropColumn(
                name: "caller_id",
                table: "webhook_subscriptions");

            // Dropping the column takes its foreign key to callers with it.
            foreach (var table in new[] { "accounts", "transactions", "payments", "events" })
            {
                migrationBuilder.DropColumn(
                    name: "owner_id",
                    table: table);
            }

            // Left in place if it was given keys since, which a foreign key would refuse to orphan.
            migrationBuilder.Sql(
                $"""
                DELETE FROM callers c
                WHERE c.id = '{BeforeOwnership}'
                  AND NOT EXISTS (SELECT 1 FROM api_keys k WHERE k.caller_id = c.id)
                  AND NOT EXISTS (SELECT 1 FROM idempotency_keys i WHERE i.caller_id = c.id);
                """);
        }
    }
}
