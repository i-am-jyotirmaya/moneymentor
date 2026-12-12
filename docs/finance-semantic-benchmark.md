# Finance semantic retrieval: benchmark and optimization

The results below come from the 2026-12-07 offline benchmark on **synthetic** data. Live embedding and Neon performance remain unmeasured here.

## Dataset and method

- 65 synthetic Indian personal-expense records, 17 development queries and 27 held-out queries; 5 held-out queries have no relevant transaction.
- English, Hindi and Hinglish, direct merchant/category matches, plural variations, paraphrases and hard negatives (e.g. an Apollo-qualified dental query when the dental transaction is from another clinic).
- The vector proxy is normalized word/character TF-IDF. It is not a semantic language model. It serves as a reproducible imperfect similarity signal for ranking-policy evaluation.
- Baseline: exact scoped cosine similarity >= 0.45, top 10, indexed records only. Optimized: combine bounded dense candidates with full lexical coverage over permitted transaction fields, conservative partial-match admission at 0.60, Unicode normalization and narrow English plural handling.
- Development queries alone drive the optional parameter sweep; hold-out queries are used for reporting. The chosen operational defaults are not claimed as calibrated for the real provider. The synthetic labels are authored fixtures, not independently reviewed customer judgments.

## Held-out results (offline proxy)

| Variant | Indexed records | Precision@10 | Recall@10 | F1 | MRR | nDCG@10 | No-answer false-positive rate |
|---|---:|---:|---:|---:|---:|---:|---:|
| Original dense only | 65 | 80.0% | 31.6% | 45.3% | 0.455 | 0.388 | 40.0% |
| Unguarded hybrid | 65 | 90.3% | 73.7% | 81.2% | 0.864 | 0.797 | 40.0% |
| Guarded hybrid (implemented defaults) | 65 | 100.0% | 78.9% | 88.2% | 0.955 | 0.888 | 0.0% |
| Original dense, partial index | 44 | 70.0% | 18.4% | 29.2% | 0.273 | 0.206 | 40.0% |
| Guarded hybrid, partial index | 44 | 100.0% | 78.9% | 88.2% | 0.955 | 0.888 | 0.0% |
| Exact keyword only | 0 | 100.0% | 78.9% | 88.2% | 0.955 | 0.888 | 0.0% |

Precision/recall/F1 are micro-averaged over returned/relevant matches. MRR and nDCG average over answerable queries; no-answer false-positive rate is the fraction of empty-relevance queries returning anything. The guarded policy answered at least one relevant item for 95.5% of the 22 answerable test queries. The sample is small: zero false positives here is **not** a guarantee in production.

The identical guarded and keyword-only results leave the added value of genuine semantic embeddings unmeasured. Cross-language wedding paraphrases, vegetable aliases, milk and wedding photography still have misses. Validate thresholds with the intended embedding model before using them in production.

On the same offline run, Python reranking CPU p95 was ~0.48 ms for the 65-record test corpus, ~8.2 ms for 1,000 repeated synthetic candidate rows and ~71.6 ms for 10,000. These timings exclude embedding creation, SQL execution, network, transaction loading and .NET execution. They are not end-to-end latency or production SLA measurements.

## Implementation changes

1. Guarded hybrid execution: full lexical matches can return unindexed authorized expenses, but partial lexical qualifiers require stronger vector evidence. A pure paraphrase (no lexical token overlap) retains the original 0.45 semantic floor. Exact keyword matching checks description, merchant and leaf category, or leaf + parent category; this avoids false matches such as using parent Food to complete an unrelated grocery delivery. Hindi token marks are retained; English plural normalization handles common singular/plural differences.
2. Revalidate transaction ownership, active membership, current consent, deletion and source timestamp before ranking; revalidate again after embedding calls. Stale vector rows cannot contribute similarity. No embeddings or missing provider key means no provider query call; provider failure falls back to the scoped keywords. Answers acknowledge incomplete index coverage or keyword-only mode.
3. Backfill: select up to 50 candidates instead of 10, group by owner/household, recheck scope before each provider call, and use one array-input embedding request and one parameterized bulk upsert per group. Response indices align vectors to source rows even when the provider returns them out of order. Only positive spending events with nonblank description/merchant are embedded. Hard deletions cascade; scheduled cleanup removes revoked consent/membership, deleted and non-spending rows.
4. Preserve the schema and embedding model; no re-embedding is triggered just by the ranking change. Retain exact scoped distance calculation via existing primary key. No approximate global vector index or additional production migration is introduced without measured evidence.

| Backfill characteristic | Previous | Optimized default |
|---|---:|---:|
| Rows selected per invocation | 10 | 50 |
| Sweep interval | 10 min | 5 min |
| Max scheduled rows/day (one continuously backlogged worker) | 1,440 | 14,400 |
| Provider requests for 50 rows of one owner/household | 50 | 1 |
| Index upsert statements for those 50 rows | 50 | 1 |

These are capacity/request-count calculations, not observed throughput. Rate limits, provider latency, mixed-owner batches, and DB contention reduce actual throughput; total embedding input tokens for the same text corpus do not fall just because requests are batched. Multi-instance backfill is not claimed to be coordinated; concurrent workers may duplicate provider calls, although the timestamp-guarded upsert prevents overwriting newer indexed rows.

## Configuration

| Environment variable | Default | Bounds / purpose |
|---|---:|---|
| `FinanceQueries__SemanticSearchEnabled` | false | Feature flag; current privacy consent is still required |
| `FinanceQueries__MinimumSimilarity` | 0.45 | 0.30–0.95, dense admission |
| `FinanceQueries__PartialMatchMinimumSimilarity` | 0.60 | At least dense cutoff, at most 0.95 |
| `FinanceQueries__BackfillBatchSize` | 50 | 1–50 |
| `FinanceQueries__BackfillIntervalMinutes` | 5 | 1–60; read at worker startup |
| `Embeddings__Provider` | OpenAI | Select OpenAI or the isolated OpenRouter trial |
| `Embeddings__SyntheticDataOnly` | false | Required opt-in for the trial provider |
| `OPENAI_API_KEY` | unset | Runtime key when OpenAI is selected |
| `OPENROUTER_API_KEY` | unset | Runtime trial and benchmark key |

All query result candidate IDs and text remain bounded to the authorized personal transaction list. The feature never uses semantic top-k to calculate total spend.

## Rerun and validate

```sh
# From the repo root; standard-library Python, no network.
python apps/api/evals/benchmark_semantic_retrieval.py
python apps/api/evals/benchmark_semantic_retrieval.py --json

# Synthetic trial of Nemotron through OpenRouter. Set OPENROUTER_API_KEY locally.
python apps/api/evals/benchmark_semantic_retrieval.py --provider openrouter --json

# Optional temp-only database timing, on an isolated pgvector dev database.
psql "$SPNDRR_TEST_POSTGRES_URI" -v rows=10000 -v scope_rows=1000 -f apps/api/evals/benchmark_semantic_pgvector.sql

# Real pgvector integration regression via the existing Testcontainers fixture.
dotnet test apps/api/MoneyMentor.Api.IntegrationTests --filter FullyQualifiedName~TransactionSemanticSearchTests
dotnet test apps/api/MoneyMentor.Application.Tests --filter FullyQualifiedName~TransactionSemanticRankerTests
```

The OpenRouter harness reports input token counts, individual query embedding p50/p95 and per-query errors for `nvidia/nemotron-3.5-embed-8b:free`. It requests 1,536 dimensions to match the pgvector width. The free endpoint is for internal synthetic evaluation and excludes confidential and personal data. See the [OpenRouter model page and NVIDIA trial terms](https://openrouter.ai/nvidia/nemotron-3.5-embed-8b:free/).

Use the intended production provider to validate held-out relevance and abstention before changing defaults. Check scoped SQL plans, p95 and provider usage before increasing rollout. If the scoped exact query becomes expensive, test HNSW filtering and recall in isolation. The optional SQL script uses generated temporary rows and rolls back.
