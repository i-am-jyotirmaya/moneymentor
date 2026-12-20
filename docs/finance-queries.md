# Finance queries

Finance questions are read-only. The assistant accepts a bounded plan rather than SQL or a generated financial answer. The existing OpenRouter voice preset should be updated using [voice-pipeline-poc.md](voice-pipeline-poc.md); older presets returning ASK_QUESTION without a plan continue through the deterministic English parser. Typed input also uses that parser.

## Supported queries

| Operation | Example |
| --- | --- |
| spending_total | How much did I spend last week? |
| spending_total with category | How much did I spend on groceries this month? |
| spending_total with merchant and account | How much at Swiggy using Kotak UPI in May? |
| spending_breakdown | Where did my money go this month? |
| top_spending_category | Where did I spend the most last month? |
| income_total | How much did I earn last year? |
| spending_comparison | Compare spending on dining this month vs last month |
| largest_expense | What was my largest expense this month? |

Dates are inclusive, bounded to 366 days and relative to the user's reference date. Text fallback recognizes today, yesterday, calendar weeks/months/years, trailing N days, named months with optional year, and ISO date ranges. The provider plan accepts explicit ISO dates only. Unsupported or invalid plans request clarification instead of widening the scope.

The PostgreSQL reader checks household membership, deletion state and personal/household transaction visibility before reading any rows. The application computes decimal totals using the existing financial impact calculator: refunds and reversals reduce spending, transfers and credit-card payments are not new spending, and cashback is not earned income. Account names and aliases resolve against the member's visible accounts; ambiguous names require clarification. Category filters match either leaf or parent, and merchant filters match exact names (case-insensitive). Household currency comes from the authorized household rather than the input or provider.

The assistant finance-answer contract returns the operation, actual period, currency, amount and category breakdown alongside the text. Comparisons add the explicit baseline period, amount, signed difference and percentage change (null when baseline is zero or negative). Both periods use identical filters and independent authorized reads; overlapping periods are rejected. Largest expense and semantic search include bounded transaction references. Native and web clients show comparison/expense breakdown bars and matching transaction descriptions, amounts and dates alongside the explanation.

Exact queries read current transaction data, never LLM-generated numbers.

## Multi-turn context

Successful finance queries return a server-generated opaque `financeAnswer.contextId`. Native/web include it as `financeContextId` on the next request when the last message is a successful finance answer for the same selected household. The local store keeps validated plans only, keyed by the authenticated user, household and ID, expires them after 15 minutes, and caps entries at 4096 per process. Restarts, different instances, and missing or expired IDs prompt a restatement. The native chat transcript syncs separately through `POST /api/assistant/history/sync`. Restoring a message never replays it or extends the lifetime of a finance plan. A question like “When did I track that?” uses the previous category answer and reports its local logging dates, including transaction dates when they differ.

Supported follow-ups include "What about last month?", "And yesterday?", "What about on groceries?", "What about at Swiggy?", "What about using Kotak UPI?", and "Compare that with last month." Common Hindi/Hinglish month follow-ups ("Aur pichle mahine?", "और पिछले महीने?") also work. Each changes one explicitly specified dimension; ambiguous requests clarify rather than broaden filters. A comparison followed by a different period returns a single-period spending total. Follow-up voice transcripts are resolved locally; no additional OpenRouter call is needed. Normal voice queries still use the configured preset.

The API emits `spndrr.finance.queries` and `spndrr.finance.query.duration` per answer attempt with bounded operation and outcome tags. No text, amounts, user or household identifiers appear in metrics.

## Semantic search preview

Set `FinanceQueries__SemanticSearchEnabled=true` after applying the transaction semantic index migration and reviewing consent. The default is disabled. With the selected embedding provider configured, a worker selects up to 50 eligible expenses every five minutes and embeds/updates them in batches grouped by owner and household. If the selected provider has no key or matching vectors, retrieval uses exact keyword matches. Only description and merchant name are embedded; raw transcripts, amounts and account identifiers are not sent. Updated rows are reindexed, and hard deletion cascades to the index.

Use `Embeddings__Provider=OpenRouterTrial` and `Embeddings__SyntheticDataOnly=true`
with `OPENROUTER_API_KEY` in an isolated internal test environment with synthetic
data. The 1,536-dimensional index tracks the model on every row. A provider
change triggers batched re-embedding for the selected model while search
continues to use exact keyword matches for rows awaiting re-indexing.
Set `Embeddings__Provider=OpenAI` to resume generating `text-embedding-3-small`
vectors with `OPENAI_API_KEY`.

The voice preset can select `semantic_search` with the existing inclusive dates and a required `topic` (e.g. wedding preparations). Search is restricted to the requesting user's own visible, current expenses, and returns up to ten possible matches, never a total. Missing or stale embeddings are excluded from dense scoring; exact keyword matches can recover unindexed rows. Hybrid ranking preserves the 0.45 base cosine-similarity cutoff and requires 0.60 for partly matched lexical qualifiers. Both cutoffs are configurable and provisional until live-model calibration. Answers disclose incomplete index coverage or keyword-only fallback. See [the benchmark report](finance-semantic-benchmark.md).

## Validation

Run `dotnet test apps/api/MoneyMentor.Application.Tests/MoneyMentor.Application.Tests.csproj` and `dotnet test apps/api/MoneyMentor.Api.IntegrationTests/MoneyMentor.Api.IntegrationTests.csproj`. Update the OpenRouter preset and test both text and recorded English/Hindi/Hinglish requests with real provider credentials before release.

## Next milestones

- Expand explicit structured operations and typed multilingual interpretation.
- Run the live-model and PostgreSQL benchmarks before calibrating retrieval thresholds or adding approximate indexes. Keep numerical aggregation deterministic and never treat nearest-neighbor retrieval as a complete expense population.
- Validate the context, answer cards and operational metrics on running API/native/web clients; consider a distributed context store before multi-instance deployment.
