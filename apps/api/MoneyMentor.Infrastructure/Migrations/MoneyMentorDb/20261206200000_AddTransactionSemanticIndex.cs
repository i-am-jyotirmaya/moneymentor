using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using MoneyMentor.Infrastructure.Persistence;

namespace MoneyMentor.Infrastructure.Migrations.MoneyMentorDb;

[DbContext(typeof(MoneyMentorDbContext))]
[Migration("20261206200000_AddTransactionSemanticIndex")]
public sealed class AddTransactionSemanticIndex : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE app.transaction_semantic_index (
            "TransactionId" uuid PRIMARY KEY REFERENCES app.transactions("Id") ON DELETE CASCADE,
            "SourceUpdatedAt" timestamptz NOT NULL,
            "Model" varchar(100) NOT NULL,
            "Embedding" vector(1536) NOT NULL
        );
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("DROP TABLE app.transaction_semantic_index;");
}
