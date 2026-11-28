using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NeonLedger.Data.Migrations
{
    /// <inheritdoc />
    public partial class SettlementRuns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Every payment gets an effective date. For the ones that already exist it is
            // the day they were created, in UTC: they were due the moment they were made.
            migrationBuilder.AddColumn<DateOnly>(
                name: "effective_date",
                table: "payments",
                type: "date",
                nullable: true);

            migrationBuilder.Sql("UPDATE payments SET effective_date = (created_at AT TIME ZONE 'UTC')::date;");

            migrationBuilder.AlterColumn<DateOnly>(
                name: "effective_date",
                table: "payments",
                type: "date",
                nullable: false,
                oldClrType: typeof(DateOnly),
                oldType: "date",
                oldNullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "payment_id",
                table: "entries",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_payments_due",
                table: "payments",
                columns: new[] { "destination_account_id", "effective_date", "created_at", "id" },
                filter: "status = 'pending'");

            migrationBuilder.CreateIndex(
                name: "ix_entries_payment_id",
                table: "entries",
                column: "payment_id",
                filter: "payment_id IS NOT NULL");

            // Checked at commit, not at insert: an instant payment's entries are written
            // before the payment row, in the same database transaction.
            migrationBuilder.Sql(
                """
                ALTER TABLE entries
                    ADD CONSTRAINT fk_entries_payments_payment_id
                    FOREIGN KEY (payment_id) REFERENCES payments (id)
                    ON DELETE RESTRICT
                    DEFERRABLE INITIALLY DEFERRED;
                """);

            // The effective date joins the facts about a payment that can never change.
            migrationBuilder.Sql(
                """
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
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                CREATE OR REPLACE FUNCTION ledger_guard_payment_change() RETURNS trigger AS $$
                BEGIN
                    IF TG_OP = 'DELETE' THEN
                        RAISE EXCEPTION 'payments cannot be deleted'
                            USING ERRCODE = 'restrict_violation';
                    END IF;

                    IF (NEW.id, NEW.rail, NEW.amount, NEW.currency, NEW.description,
                        NEW.source_account_id, NEW.destination_account_id, NEW.created_at)
                       IS DISTINCT FROM
                       (OLD.id, OLD.rail, OLD.amount, OLD.currency, OLD.description,
                        OLD.source_account_id, OLD.destination_account_id, OLD.created_at) THEN
                        RAISE EXCEPTION 'a payment''s rail, amount, currency, description and accounts cannot change'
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
                name: "fk_entries_payments_payment_id",
                table: "entries");

            migrationBuilder.DropIndex(
                name: "ix_payments_due",
                table: "payments");

            migrationBuilder.DropIndex(
                name: "ix_entries_payment_id",
                table: "entries");

            migrationBuilder.DropColumn(
                name: "effective_date",
                table: "payments");

            migrationBuilder.DropColumn(
                name: "payment_id",
                table: "entries");
        }
    }
}
