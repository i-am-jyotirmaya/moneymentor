# Finance queries: milestone 1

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

Dates are inclusive, bounded to 366 days and relative to the user's reference date. Text fallback recognizes today, yesterday, calendar weeks/months/years, trailing N days, named months with optional year, and ISO date ranges. The provider plan accepts explicit ISO dates only. Unsupported or invalid plans request clarification instead of widening the scope.

The PostgreSQL reader checks household membership, deletion state and personal/household transaction visibility before reading any rows. The application computes decimal totals using the existing financial impact calculator: refunds and reversals reduce spending, transfers and credit-card payments are not new spending, and cashback is not earned income. Account names and aliases resolve against the member's visible accounts; ambiguous names require clarification. Category filters match either leaf or parent, and merchant filters match exact names (case-insensitive). Household currency comes from the authorized household rather than the input or provider.

The existing assistant finance-answer contract returns the operation, actual period, currency, amount and category breakdown alongside the text. The native and web clients continue to display the text; richer answer cards are a follow-up.

Exact queries read current transaction data, never LLM-generated numbers.

## Semantic search preview

Set `FinanceQueries__SemanticSearchEnabled=true` and configure the existing OpenAI embedding API key after applying the transaction semantic index migration and reviewing consent. The default is disabled. A worker indexes ten eligible transactions every ten minutes, only for active household members with current privacy consent. Only description and merchant name are embedded; raw transcripts, amounts and account identifiers are not sent. Updated rows are reindexed, and hard deletion cascades to the index.

The voice preset can select `semantic_search` with the existing inclusive dates and a required `topic` (e.g. wedding preparations). Search is restricted to the requesting user's own visible expenses, and returns up to ten possible matches, never a total. Missing or stale embeddings are excluded. The similarity threshold is provisional and needs relevance benchmarking.

## Validation

Run `dotnet test apps/api/MoneyMentor.Application.Tests/MoneyMentor.Application.Tests.csproj` and `dotnet test apps/api/MoneyMentor.Api.IntegrationTests/MoneyMentor.Api.IntegrationTests.csproj`. Update the OpenRouter preset and test both text and recorded English/Hindi/Hinglish requests with real provider credentials before release.

## Next milestones

- Add comparison, largest transaction and other explicit structured operations; improve typed multilingual interpretation.
- Benchmark semantic retrieval and improve backfill throughput. Keep numerical aggregation deterministic and never treat nearest-neighbor retrieval as a complete expense population.
- Add conversation context, finance answer cards, and operational metrics including query latency and invalid/unsupported-plan counts.
