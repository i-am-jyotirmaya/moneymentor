using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MoneyMentor.Application.AppUsers;
using MoneyMentor.Application.Finance;
using MoneyMentor.Application.Privacy;
using MoneyMentor.Application.Telemetry;
using MoneyMentor.Application.Transactions;
using MoneyMentor.Domain.Enums;
using MoneyMentor.Infrastructure.JudgementReports;
using MoneyMentor.Infrastructure.Persistence;

namespace MoneyMentor.Infrastructure.Dashboard;

// Unmapped SQL projections; the transaction semantic index is managed by migrations.
internal sealed class ScopedSemanticRow
{
    public Guid Id { get; set; }
    public Guid HouseholdId { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public bool Indexed { get; set; }
    public double? Distance { get; set; }
}

internal sealed class SemanticIndexCandidate
{
    public Guid Id { get; set; }
    public Guid UserProfileId { get; set; }
    public Guid HouseholdId { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? Description { get; set; }
    public string? MerchantName { get; set; }
}

internal sealed class TransactionSemanticSearch(MoneyMentorDbContext db, MemoryEmbeddingClient embeddings,
    IConfiguration configuration, ILogger<TransactionSemanticSearch> logger) : ITransactionSemanticSearch
{
    private bool Enabled => configuration.GetValue<bool>("FinanceQueries:SemanticSearchEnabled");
    private int BatchSize => Math.Clamp(configuration.GetValue("FinanceQueries:BackfillBatchSize", 50), 1, 50);
    private double MinimumSimilarity
    {
        get
        {
            var value = configuration.GetValue("FinanceQueries:MinimumSimilarity", TransactionSemanticRanker.MinimumSimilarity);
            return double.IsFinite(value) ? Math.Clamp(value, 0.30, 0.95) : TransactionSemanticRanker.MinimumSimilarity;
        }
    }

    public async Task<TransactionSemanticSearchResult?> SearchAsync(AppUserContext user,
        IReadOnlyCollection<TransactionModel> authorizedTransactions, string topic, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var outcome = "unavailable";
        try
        {
            if (!Enabled || !user.HasCurrentPrivacyConsent || !TransactionSemanticRanker.HasMeaningfulTerms(topic)) return null;
            var authorized = authorizedTransactions.Where(x => x.UserProfileId == user.UserProfileId
                    && x.DeletedAt is null && x.FinancialImpact.Spending > 0m)
                .DistinctBy(x => x.Id).ToDictionary(x => x.Id);
            var ids = authorized.Keys.ToArray();
            if (ids.Length == 0)
            {
                outcome = "empty";
                return new([], SemanticRetrievalMode.Empty, 0, 0);
            }

            // Preflight is a narrow SQL projection: no provider call when there are no
            // current embeddings or no authorized rows. Exact keyword fallback works
            // on unindexed rows without sharing their text with a provider.
            var scoped = CurrentRows(await ScopedRowsAsync(ids, user.UserProfileId, null, ct), authorized);
            var mode = SemanticRetrievalMode.LexicalOnly;
            if (embeddings.IsEnabled && scoped.Any(x => x.Indexed))
            {
                try
                {
                    var vector = await embeddings.EmbedAsync(topic, ct, "finance_semantic_query");
                    if (vector is not null)
                    {
                        var literal = MemoryEmbeddingClient.ToVectorLiteral(vector);
                        // Revalidate consent, membership, deletion and source versions after
                        // the external call. Distances are computed only on scoped current rows.
                        scoped = CurrentRows(await ScopedRowsAsync(ids, user.UserProfileId, literal, ct), authorized);
                        mode = SemanticRetrievalMode.Hybrid;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception)
                {
                    logger.LogWarning("Transaction vector search unavailable; trying exact keywords.");
                    scoped = CurrentRows(await ScopedRowsAsync(ids, user.UserProfileId, null, ct), authorized);
                }
            }
            if (scoped.Length == 0)
            {
                outcome = "empty";
                return new([], SemanticRetrievalMode.Empty, 0, 0);
            }
            var indexed = scoped.Count(x => x.Indexed);
            var minimumSimilarity = MinimumSimilarity;
            var partialMinimum = configuration.GetValue("FinanceQueries:PartialMatchMinimumSimilarity",
                TransactionSemanticRanker.PartialMatchMinimumSimilarity);
            partialMinimum = double.IsFinite(partialMinimum) ? Math.Clamp(partialMinimum, minimumSimilarity, 0.95)
                : Math.Max(minimumSimilarity, TransactionSemanticRanker.PartialMatchMinimumSimilarity);
            var dense = scoped.Where(x => x.Distance is double d && double.IsFinite(d) && d <= 1d - minimumSimilarity)
                .OrderBy(x => x.Distance).ThenBy(x => x.Id).Take(TransactionSemanticRanker.DenseCandidateLimit)
                .Select(x => new SemanticVectorScore(x.Id, 1d - x.Distance!.Value));
            var documents = scoped.Select(row =>
            {
                var transaction = authorized[row.Id];
                return new SemanticRankDocument(row.Id, transaction.Description, transaction.MerchantName,
                    transaction.CategoryName, transaction.ParentCategoryName);
            });
            var ranked = TransactionSemanticRanker.Rank(documents, dense, topic, minimumSimilarity,
                partialMatchMinimumSimilarity: partialMinimum);
            outcome = mode == SemanticRetrievalMode.Hybrid ? "hybrid" : "lexical_only";
            MoneyMentorTelemetry.SemanticCandidateCount.Record(scoped.Length, new KeyValuePair<string, object?>("source", "eligible"));
            MoneyMentorTelemetry.SemanticCandidateCount.Record(indexed, new KeyValuePair<string, object?>("source", "indexed"));
            MoneyMentorTelemetry.SemanticCandidateCount.Record(ranked.Count, new KeyValuePair<string, object?>("source", "returned"));
            return new(ranked, mode, scoped.Length, indexed);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            outcome = "cancelled";
            throw;
        }
        catch (Exception)
        {
            logger.LogWarning("Transaction semantic search unavailable.");
            return null;
        }
        finally
        {
            var tag = new KeyValuePair<string, object?>("outcome", outcome);
            MoneyMentorTelemetry.SemanticSearches.Add(1, tag);
            MoneyMentorTelemetry.SemanticSearchDuration.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds, tag);
        }
    }

    private static ScopedSemanticRow[] CurrentRows(IEnumerable<ScopedSemanticRow> rows,
        IReadOnlyDictionary<Guid, TransactionModel> authorized) => rows
        .Where(row => authorized.TryGetValue(row.Id, out var transaction)
            && transaction.HouseholdId == row.HouseholdId && transaction.UpdatedAt == row.UpdatedAt)
        .ToArray();

    private Task<List<ScopedSemanticRow>> ScopedRowsAsync(Guid[] ids, Guid owner, string? vector, CancellationToken ct) =>
        db.Database.SqlQuery<ScopedSemanticRow>($"""
            SELECT t."Id", t."HouseholdId", t."UpdatedAt", (i."TransactionId" IS NOT NULL) AS "Indexed",
                i."Embedding" <=> CAST(NULLIF({vector ?? ""}, '') AS vector(1536)) AS "Distance"
            FROM app.transactions t
            LEFT JOIN app.transaction_semantic_index i ON i."TransactionId" = t."Id"
                AND i."Model" = {MemoryEmbeddingClient.Model} AND i."SourceUpdatedAt" = t."UpdatedAt"
            WHERE t."Id" = ANY({ids}) AND t."UserProfileId" = {owner}
                AND t."DeletedAt" IS NULL
                AND EXISTS (SELECT 1 FROM app.privacy_consents c WHERE c."UserProfileId" = t."UserProfileId"
                    AND c."PolicyVersion" = {PrivacyPolicy.CurrentVersion})
                AND EXISTS (SELECT 1 FROM app.household_members m WHERE m."HouseholdId" = t."HouseholdId"
                    AND m."UserProfileId" = t."UserProfileId" AND m."Status" = {HouseholdMemberStatus.Active.ToString()})
            """).ToListAsync(ct);

    // Fetch candidate text once, then batch provider calls and upserts per owner/household.
    public async Task<int> IndexBatchAsync(CancellationToken ct)
    {
        if (!Enabled) return 0;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM app.transaction_semantic_index i USING app.transactions t
            WHERE i."TransactionId" = t."Id" AND (t."DeletedAt" IS NOT NULL OR NOT EXISTS
                (SELECT 1 FROM app.privacy_consents c WHERE c."UserProfileId" = t."UserProfileId"
                    AND c."PolicyVersion" = {PrivacyPolicy.CurrentVersion}) OR NOT EXISTS
                (SELECT 1 FROM app.household_members m WHERE m."HouseholdId" = t."HouseholdId"
                    AND m."UserProfileId" = t."UserProfileId" AND m."Status" = {HouseholdMemberStatus.Active.ToString()})
                OR t."Amount" <= 0 OR NOT (COALESCE(t."Kind", CASE WHEN t."Type" = 'Expense' THEN 'Purchase' ELSE t."Type" END)
                    IN ('Purchase', 'Fee', 'Interest') OR (COALESCE(t."Kind", '') = 'Reversal' AND COALESCE(t."ReversedKind", '') = 'Refund')))
            """, ct);
        if (!embeddings.IsEnabled) return 0;
        // Same positive spending cases as TransactionFinancialImpactCalculator; never index
        // income, transfers, card payments, cashback or negative spending adjustments.
        var candidates = await db.Database.SqlQuery<SemanticIndexCandidate>($"""
            SELECT t."Id", t."UserProfileId", t."HouseholdId", t."UpdatedAt", t."Description", t."MerchantName"
            FROM app.transactions t
            LEFT JOIN app.transaction_semantic_index i ON i."TransactionId" = t."Id"
            WHERE t."DeletedAt" IS NULL AND t."UserProfileId" IS NOT NULL AND t."Amount" > 0
                AND (COALESCE(t."Kind", CASE WHEN t."Type" = 'Expense' THEN 'Purchase' ELSE t."Type" END)
                    IN ('Purchase', 'Fee', 'Interest') OR (t."Kind" = 'Reversal' AND t."ReversedKind" = 'Refund'))
                AND EXISTS (SELECT 1 FROM app.privacy_consents c WHERE c."UserProfileId" = t."UserProfileId"
                    AND c."PolicyVersion" = {PrivacyPolicy.CurrentVersion})
                AND EXISTS (SELECT 1 FROM app.household_members m WHERE m."HouseholdId" = t."HouseholdId"
                    AND m."UserProfileId" = t."UserProfileId" AND m."Status" = {HouseholdMemberStatus.Active.ToString()})
                AND (COALESCE(t."Description", '') ~ '[^[:space:]]' OR COALESCE(t."MerchantName", '') ~ '[^[:space:]]')
                AND (i."TransactionId" IS NULL OR i."SourceUpdatedAt" <> t."UpdatedAt" OR i."Model" <> {MemoryEmbeddingClient.Model})
            ORDER BY t."UpdatedAt", t."Id" LIMIT {BatchSize}
            """).ToListAsync(ct);
        var written = 0;
        foreach (var group in candidates.GroupBy(row => (row.UserProfileId, row.HouseholdId)))
        {
            // Group boundaries prevent unrelated users' data appearing in the same request.
            var groupIds = group.Select(row => row.Id).ToArray();
            var current = await db.Transactions.AsNoTracking()
                .Where(t => groupIds.Contains(t.Id) && t.UserProfileId == group.Key.UserProfileId
                    && t.HouseholdId == group.Key.HouseholdId && t.DeletedAt == null
                    && db.PrivacyConsents.Any(c => c.UserProfileId == t.UserProfileId && c.PolicyVersion == PrivacyPolicy.CurrentVersion)
                    && db.HouseholdMembers.Any(m => m.HouseholdId == t.HouseholdId && m.UserProfileId == t.UserProfileId
                        && m.Status == HouseholdMemberStatus.Active))
                .Select(t => new { t.Id, t.UpdatedAt }).ToDictionaryAsync(t => t.Id, t => t.UpdatedAt, ct);
            var inputs = group.Where(row => current.TryGetValue(row.Id, out var stamp) && stamp == row.UpdatedAt)
                .Select(row => (Row: row, Text: string.Join(" ",
                    new[] { row.Description, row.MerchantName }.Where(x => !string.IsNullOrWhiteSpace(x)))))
                .Where(input => !string.IsNullOrWhiteSpace(input.Text)).ToArray();
            if (inputs.Length == 0) continue;
            var vectors = await embeddings.EmbedBatchAsync(inputs.Select(x => x.Text).ToArray(), ct);
            if (vectors is null) break;
            var ids = inputs.Select(x => x.Row.Id).ToArray();
            var stamps = inputs.Select(x => x.Row.UpdatedAt).ToArray();
            var literals = vectors.Select(MemoryEmbeddingClient.ToVectorLiteral).ToArray();
            var affected = await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO app.transaction_semantic_index ("TransactionId", "SourceUpdatedAt", "Model", "Embedding")
                SELECT t."Id", t."UpdatedAt", {MemoryEmbeddingClient.Model}, CAST(payload."Embedding" AS vector(1536))
                FROM unnest(CAST({ids} AS uuid[]), CAST({stamps} AS timestamptz[]), CAST({literals} AS text[]))
                    AS payload("Id", "Stamp", "Embedding")
                JOIN app.transactions t ON t."Id" = payload."Id" AND t."UpdatedAt" = payload."Stamp"
                WHERE t."DeletedAt" IS NULL AND t."UserProfileId" = {group.Key.UserProfileId} AND t."HouseholdId" = {group.Key.HouseholdId}
                    AND EXISTS (SELECT 1 FROM app.privacy_consents c WHERE c."UserProfileId" = t."UserProfileId"
                        AND c."PolicyVersion" = {PrivacyPolicy.CurrentVersion})
                    AND EXISTS (SELECT 1 FROM app.household_members m WHERE m."HouseholdId" = t."HouseholdId"
                        AND m."UserProfileId" = t."UserProfileId" AND m."Status" = {HouseholdMemberStatus.Active.ToString()})
                ON CONFLICT ("TransactionId") DO UPDATE SET "SourceUpdatedAt" = EXCLUDED."SourceUpdatedAt",
                    "Model" = EXCLUDED."Model", "Embedding" = EXCLUDED."Embedding"
                WHERE transaction_semantic_index."SourceUpdatedAt" <= EXCLUDED."SourceUpdatedAt"
                """, ct);
            written += affected;
            MoneyMentorTelemetry.SemanticIndexRows.Add(affected);
        }
        return written;
    }
}

internal sealed class TransactionSemanticIndexWorker(IServiceScopeFactory scopes,
    IConfiguration configuration, ILogger<TransactionSemanticIndexWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var minutes = Math.Clamp(configuration.GetValue("FinanceQueries:BackfillIntervalMinutes", 5), 1, 60);
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(minutes));
        do
        {
            if (!configuration.GetValue<bool>("FinanceQueries:SemanticSearchEnabled")) continue;
            var started = Stopwatch.GetTimestamp();
            var outcome = "failure";
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<TransactionSemanticSearch>().IndexBatchAsync(stoppingToken);
                outcome = "success";
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { outcome = "cancelled"; return; }
            catch (Exception) { logger.LogWarning("Transaction semantic indexing batch failed."); }
            finally
            {
                var tags = new TagList { { "job", "transaction_semantic_index" }, { "outcome", outcome } };
                MoneyMentorTelemetry.JobRuns.Add(1, tags);
                MoneyMentorTelemetry.JobRunDuration.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds, tags);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
