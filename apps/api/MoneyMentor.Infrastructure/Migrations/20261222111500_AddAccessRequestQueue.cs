using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MoneyMentor.Infrastructure.Migrations;

public partial class AddAccessRequestQueue : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // EF executes this migration transactionally; the ALTER TABLE takes an
        // exclusive lock so existing writes cannot race the historical backfill.
        migrationBuilder.Sql("""
            CREATE SEQUENCE auth.mvp_access_request_queue_seq AS bigint START WITH 1;
            ALTER TABLE auth.mvp_access_requests ADD COLUMN "QueueNumber" bigint;
            WITH ordered AS (
                SELECT "Id", row_number() OVER (ORDER BY "RequestedAt", "Id") AS position
                FROM auth.mvp_access_requests
            )
            UPDATE auth.mvp_access_requests AS request
            SET "QueueNumber" = ordered.position
            FROM ordered WHERE request."Id" = ordered."Id";
            SELECT setval('auth.mvp_access_request_queue_seq',
                COALESCE((SELECT MAX("QueueNumber") FROM auth.mvp_access_requests), 0) + 1,
                false);
            ALTER TABLE auth.mvp_access_requests
                ALTER COLUMN "QueueNumber" SET DEFAULT nextval('auth.mvp_access_request_queue_seq'),
                ALTER COLUMN "QueueNumber" SET NOT NULL;
            ALTER SEQUENCE auth.mvp_access_request_queue_seq
                OWNED BY auth.mvp_access_requests."QueueNumber";
            """);
        migrationBuilder.CreateIndex(
            name: "IX_mvp_access_requests_QueueNumber",
            schema: "auth", table: "mvp_access_requests", column: "QueueNumber",
            unique: true);
        migrationBuilder.CreateIndex(
            name: "IX_mvp_access_requests_Status_QueueNumber",
            schema: "auth", table: "mvp_access_requests", columns: new[] { "Status", "QueueNumber" });
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(name: "IX_mvp_access_requests_Status_QueueNumber",
            schema: "auth", table: "mvp_access_requests");
        migrationBuilder.DropIndex(name: "IX_mvp_access_requests_QueueNumber",
            schema: "auth", table: "mvp_access_requests");
        // The owned sequence is dropped when its column is removed.
        migrationBuilder.DropColumn(name: "QueueNumber",
            schema: "auth", table: "mvp_access_requests");
    }
}
