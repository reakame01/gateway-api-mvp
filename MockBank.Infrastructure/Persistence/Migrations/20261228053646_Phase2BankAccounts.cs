using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MockBank.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class Phase2BankAccounts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "public");

            migrationBuilder.CreateTable(
                name: "accounts",
                schema: "public",
                columns: table => new
                {
                    account_no = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    balance = table.Column<long>(type: "bigint", nullable: false),
                    status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    behavior = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_accounts", x => x.account_no);
                    table.CheckConstraint("CK_accounts_balance_non_negative", "balance >= 0");
                });

            migrationBuilder.CreateTable(
                name: "bank_transactions",
                schema: "public",
                columns: table => new
                {
                    id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    gateway_reference = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    account_no = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    amount = table.Column<long>(type: "bigint", nullable: false),
                    status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_bank_transactions", x => x.id);
                    table.ForeignKey(
                        name: "FK_bank_transactions_accounts_account_no",
                        column: x => x.account_no,
                        principalSchema: "public",
                        principalTable: "accounts",
                        principalColumn: "account_no",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_bank_transactions_account_no",
                schema: "public",
                table: "bank_transactions",
                column: "account_no");

            migrationBuilder.CreateIndex(
                name: "IX_bank_transactions_gateway_reference",
                schema: "public",
                table: "bank_transactions",
                column: "gateway_reference",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "bank_transactions",
                schema: "public");

            migrationBuilder.DropTable(
                name: "accounts",
                schema: "public");
        }
    }
}
