-- Run against a disposable development database with the vector extension installed.
-- No application tables are read or mutated. All fixtures are temporary and rolled back.
\set ON_ERROR_STOP on
\timing on
\if :{?rows}
\else
\set rows 10000
\endif
\if :{?scope_rows}
\else
\set scope_rows 1000
\endif
BEGIN;
CREATE TEMP TABLE semantic_bench (
    id integer PRIMARY KEY,
    owner_id integer NOT NULL,
    embedding vector(1536) NOT NULL
) ON COMMIT DROP;
INSERT INTO semantic_bench
SELECT item.id, (item.id - 1) / :scope_rows,
    ARRAY(SELECT sin(item.id * 0.731 + dim.axis * 0.913 + item.id * dim.axis * 0.00017)::real
          FROM generate_series(1, 1536) AS dim(axis))::vector(1536)
FROM generate_series(1, :rows) AS item(id);
CREATE INDEX ON semantic_bench(owner_id);
ANALYZE semantic_bench;

\echo Current index preflight (scoped IDs, no vector work)
EXPLAIN (ANALYZE, BUFFERS)
SELECT id FROM semantic_bench WHERE owner_id = 0;

\echo Baseline scoped exact top ten
EXPLAIN (ANALYZE, BUFFERS)
SELECT t.id, t.embedding <=> (SELECT embedding FROM semantic_bench WHERE id = 1) AS distance
FROM semantic_bench t
WHERE owner_id = 0 AND t.embedding <=> (SELECT embedding FROM semantic_bench WHERE id = 1) <= 0.55
ORDER BY distance LIMIT 10;

\echo Hybrid scoped exact distances (application reranks up to fifty dense candidates)
EXPLAIN (ANALYZE, BUFFERS)
SELECT t.id, t.embedding <=> (SELECT embedding FROM semantic_bench WHERE id = 1) AS distance
FROM semantic_bench t WHERE owner_id = 0;

-- An optional approximate-index comparison without deploying an index to production.
\echo HNSW build cost on synthetic data
CREATE INDEX ON semantic_bench USING hnsw (embedding vector_cosine_ops);
ANALYZE semantic_bench;
\echo HNSW filtered query: inspect plan and number of rows returned, not merely latency
EXPLAIN (ANALYZE, BUFFERS)
SELECT t.id, t.embedding <=> (SELECT embedding FROM semantic_bench WHERE id = 1) AS distance
FROM semantic_bench t WHERE owner_id = 0
ORDER BY distance LIMIT 10;
ROLLBACK;
