using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Gateway.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class Phase6LedgerWebhooks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ledger_entries",
                schema: "public",
                columns: table => new
                {
                    id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    payment_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    account = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    direction = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    amount = table.Column<long>(type: "bigint", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ledger_entries", x => x.id);
                    table.CheckConstraint("CK_ledger_entries_amount", "amount > 0");
                    table.CheckConstraint("CK_ledger_entries_direction", "direction IN ('DEBIT', 'CREDIT')");
                    table.ForeignKey(
                        name: "FK_ledger_entries_payment_sessions_payment_id",
                        column: x => x.payment_id,
                        principalSchema: "public",
                        principalTable: "payment_sessions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "webhook_events",
                schema: "public",
                columns: table => new
                {
                    id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    payment_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    type = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    payload = table.Column<string>(type: "text", nullable: false),
                    status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_webhook_events", x => x.id);
                    table.ForeignKey(
                        name: "FK_webhook_events_payment_sessions_payment_id",
                        column: x => x.payment_id,
                        principalSchema: "public",
                        principalTable: "payment_sessions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "webhook_attempts",
                schema: "public",
                columns: table => new
                {
                    id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    event_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    attempt_no = table.Column<int>(type: "integer", nullable: false),
                    http_status = table.Column<int>(type: "integer", nullable: true),
                    error = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_webhook_attempts", x => x.id);
                    table.ForeignKey(
                        name: "FK_webhook_attempts_webhook_events_event_id",
                        column: x => x.event_id,
                        principalSchema: "public",
                        principalTable: "webhook_events",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ledger_entries_payment_id_account",
                schema: "public",
                table: "ledger_entries",
                columns: new[] { "payment_id", "account" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_webhook_attempts_event_id_attempt_no",
                schema: "public",
                table: "webhook_attempts",
                columns: new[] { "event_id", "attempt_no" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_webhook_events_payment_id_type",
                schema: "public",
                table: "webhook_events",
                columns: new[] { "payment_id", "type" },
                unique: true);

            // Ledger rows are append-only; the database must reject any later rewrite.
            migrationBuilder.Sql(
                """
                CREATE OR REPLACE FUNCTION ledger_entries_immutable() RETURNS trigger AS $$
                BEGIN
                    RAISE EXCEPTION 'ledger_entries cannot be updated or deleted';
                END;
                $$ LANGUAGE plpgsql;

                CREATE TRIGGER ledger_entries_no_update
                BEFORE UPDATE OR DELETE ON ledger_entries
                FOR EACH ROW EXECUTE FUNCTION ledger_entries_immutable();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                DROP TRIGGER IF EXISTS ledger_entries_no_update ON ledger_entries;
                DROP FUNCTION IF EXISTS ledger_entries_immutable();
                """);

            migrationBuilder.DropTable(
                name: "ledger_entries",
                schema: "public");

            migrationBuilder.DropTable(
                name: "webhook_attempts",
                schema: "public");

            migrationBuilder.DropTable(
                name: "webhook_events",
                schema: "public");
        }
    }
}
