using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using MoneyMentor.Infrastructure.Persistence;
using Testcontainers.PostgreSql;
using Xunit;

namespace MoneyMentor.Api.IntegrationTests;

public sealed class AccessQueueMigrationTests
{
    [Fact]
    public async Task Historical_queue_backfill_is_chronological_and_next_insert_keeps_sequence()
    {
        // Separate disposable database; the migration must never be exercised
        // by downgrading a shared suite database or a configured production DB.
        await using var postgres = new PostgreSqlBuilder("pgvector/pgvector:0.8.6-pg17")
            .WithDatabase("access_queue_migration_tests").WithUsername("moneymentor")
            .WithPassword("moneymentor-tests").Build();
        await postgres.StartAsync();
        var options = new DbContextOptionsBuilder<MoneyMentorAuthDbContext>()
            .UseNpgsql(postgres.GetConnectionString(), npgsql =>
                npgsql.MigrationsAssembly(typeof(MoneyMentorAuthDbContext).Assembly.FullName))
            .Options;
        await using var db = new MoneyMentorAuthDbContext(options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261120064938_AddPasskeys");
        var earlier = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        var later = earlier.AddDays(1);

        // Insert out of order, including a tie in RequestedAt to exercise the ID tiebreak.
        var id1 = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var id2 = Guid.Parse("00000000-0000-0000-0000-000000000002");
        var id3 = Guid.Parse("00000000-0000-0000-0000-000000000003");
        await InsertAsync(db, id3, "third@example.test", later, "Rejected");
        await InsertAsync(db, id2, "second@example.test", earlier, "Pending");
        await InsertAsync(db, id1, "first@example.test", earlier, "Pending");

        await migrator.MigrateAsync();
        var rows = await db.MvpAccessRequests.AsNoTracking().OrderBy(item => item.QueueNumber).ToArrayAsync();
        Assert.Equal(new[] { id1, id2, id3 }, rows.Select(item => item.Id));
        Assert.Equal(new long[] { 1, 2, 3 }, rows.Select(item => item.QueueNumber));
        Assert.Equal("Rejected", rows[2].Status);

        var next = Guid.NewGuid();
        await InsertAsync(db, next, "new@example.test", later.AddDays(1), "Pending");
        Assert.Equal(4L, (await db.MvpAccessRequests.AsNoTracking().SingleAsync(item => item.Id == next)).QueueNumber);
    }

    private static Task<int> InsertAsync(MoneyMentorAuthDbContext db, Guid id, string email, DateTimeOffset requestedAt, string status) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO auth.mvp_access_requests
                ("Id", "Name", "Email", "NormalizedEmail", "Status", "RequestedAt")
            VALUES ({id}, 'Tester', {email}, {email.ToUpperInvariant()}, {status}, {requestedAt})
            """);
}
