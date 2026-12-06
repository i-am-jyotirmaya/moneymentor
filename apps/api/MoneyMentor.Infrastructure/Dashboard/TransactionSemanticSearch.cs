using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MoneyMentor.Application.AppUsers;
using MoneyMentor.Application.Finance;
using MoneyMentor.Application.Privacy;
using MoneyMentor.Application.Transactions;
using MoneyMentor.Domain.Enums;
using MoneyMentor.Infrastructure.JudgementReports;
using MoneyMentor.Infrastructure.Persistence;

namespace MoneyMentor.Infrastructure.Dashboard;

internal sealed class TransactionSemanticSearch(MoneyMentorDbContext db, MemoryEmbeddingClient embeddings,
    IConfiguration configuration, ILogger<TransactionSemanticSearch> logger) : ITransactionSemanticSearch
{
    private bool Enabled => configuration.GetValue<bool>("FinanceQueries:SemanticSearchEnabled") && embeddings.IsEnabled;

    public async Task<IReadOnlyList<Guid>?> SearchAsync(AppUserContext user,
        IReadOnlyCollection<TransactionModel> authorizedTransactions, string topic, CancellationToken ct)
    {
        if (!Enabled || !user.HasCurrentPrivacyConsent) return null;
        var ids = authorizedTransactions.Where(x => x.UserProfileId == user.UserProfileId)
            .Select(x => x.Id).ToArray();
        if (ids.Length == 0) return [];
        try
        {
            var vector = await embeddings.EmbedAsync(topic, ct);
            if (vector is null) return null;
            var literal = MemoryEmbeddingClient.ToVectorLiteral(vector);
            return await db.Database.SqlQuery<Guid>($"""
                SELECT i."TransactionId" AS "Value"
                FROM app.transaction_semantic_index i
                JOIN app.transactions t ON t."Id" = i."TransactionId"
                WHERE t."Id" = ANY({ids}) AND t."UserProfileId" = {user.UserProfileId}
                    AND t."DeletedAt" IS NULL AND t."UpdatedAt" = i."SourceUpdatedAt"
                    AND EXISTS (SELECT 1 FROM app.privacy_consents c WHERE c."UserProfileId" = t."UserProfileId"
                        AND c."PolicyVersion" = {PrivacyPolicy.CurrentVersion})
                    AND i."Model" = {MemoryEmbeddingClient.Model}
                    AND (i."Embedding" <=> CAST({literal} AS vector(1536))) <= 0.55
                ORDER BY i."Embedding" <=> CAST({literal} AS vector(1536))
                LIMIT 10
                """).ToListAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            logger.LogWarning("Transaction semantic search unavailable.");
            return null;
        }
    }

    // Small batches amortize historical backfill and refresh modified rows.
    public async Task IndexBatchAsync(CancellationToken ct)
    {
        if (!Enabled) return;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM app.transaction_semantic_index i USING app.transactions t
            WHERE i."TransactionId" = t."Id" AND (t."DeletedAt" IS NOT NULL OR NOT EXISTS
                (SELECT 1 FROM app.privacy_consents c WHERE c."UserProfileId" = t."UserProfileId"
                    AND c."PolicyVersion" = {PrivacyPolicy.CurrentVersion}))
            """, ct);
        var candidates = await db.Database.SqlQuery<Guid>($"""
            SELECT t."Id" AS "Value" FROM app.transactions t
            LEFT JOIN app.transaction_semantic_index i ON i."TransactionId" = t."Id"
            WHERE t."DeletedAt" IS NULL AND t."UserProfileId" IS NOT NULL
                AND EXISTS (SELECT 1 FROM app.privacy_consents c WHERE c."UserProfileId" = t."UserProfileId"
                    AND c."PolicyVersion" = {PrivacyPolicy.CurrentVersion})
                AND EXISTS (SELECT 1 FROM app.household_members m WHERE m."HouseholdId" = t."HouseholdId"
                    AND m."UserProfileId" = t."UserProfileId" AND m."Status" = {HouseholdMemberStatus.Active.ToString()})
                AND (BTRIM(COALESCE(t."Description", '')) <> '' OR BTRIM(COALESCE(t."MerchantName", '')) <> '')
                AND (i."TransactionId" IS NULL OR i."SourceUpdatedAt" <> t."UpdatedAt" OR i."Model" <> {MemoryEmbeddingClient.Model})
            ORDER BY t."UpdatedAt", t."Id" LIMIT 10
            """).ToListAsync(ct);
        foreach (var id in candidates)
        {
            var row = await db.Transactions.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id && t.DeletedAt == null
                && db.PrivacyConsents.Any(c => c.UserProfileId == t.UserProfileId && c.PolicyVersion == PrivacyPolicy.CurrentVersion)
                && db.HouseholdMembers.Any(m => m.HouseholdId == t.HouseholdId && m.UserProfileId == t.UserProfileId
                    && m.Status == HouseholdMemberStatus.Active), ct);
            if (row is null) continue;
            var input = string.Join(" ", new[] { row.Description, row.MerchantName }.Where(x => !string.IsNullOrWhiteSpace(x)));
            if (input.Length == 0) continue;
            var vector = await embeddings.EmbedAsync(input, ct);
            if (vector is null) return;
            var literal = MemoryEmbeddingClient.ToVectorLiteral(vector);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO app.transaction_semantic_index ("TransactionId", "SourceUpdatedAt", "Model", "Embedding")
                SELECT t."Id", t."UpdatedAt", {MemoryEmbeddingClient.Model}, CAST({literal} AS vector(1536))
                FROM app.transactions t WHERE t."Id" = {id} AND t."UpdatedAt" = {row.UpdatedAt} AND t."DeletedAt" IS NULL
                    AND EXISTS (SELECT 1 FROM app.privacy_consents c WHERE c."UserProfileId" = t."UserProfileId"
                        AND c."PolicyVersion" = {PrivacyPolicy.CurrentVersion})
                ON CONFLICT ("TransactionId") DO UPDATE SET "SourceUpdatedAt" = EXCLUDED."SourceUpdatedAt",
                    "Model" = EXCLUDED."Model", "Embedding" = EXCLUDED."Embedding"
                """, ct);
        }
    }
}

internal sealed class TransactionSemanticIndexWorker(IServiceScopeFactory scopes,
    ILogger<TransactionSemanticIndexWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(10));
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<TransactionSemanticSearch>().IndexBatchAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception) { logger.LogWarning("Transaction semantic indexing batch failed."); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
