#!/usr/bin/env python3
"""Reproducible synthetic semantic retrieval evaluation. No credentials in proxy mode."""

import argparse
import collections
import hashlib
import json
import math
import os
import pathlib
import statistics
import time
import unicodedata
import urllib.request

MODEL = "nvidia/nemotron-3.5-embed-8b:free"
EMBEDDINGS_URL = "https://openrouter.ai/api/v1/embeddings"
DIMENSIONS = 1536
NATIVE_DIMENSIONS = 4096
TOP_K = 10
DENSE_POOL = 50
MIN_SIMILARITY = 0.45  # Production baseline; don't tune from a proxy.
PARTIAL_MIN_SIMILARITY = 0.60
LEXICAL_BOOST = 0.20
STOP = set("""a an the for to on of my at in and with find show related expenses expense
spending transactions transaction spent spend payments payment purchases purchase
ka ki ke pe par mera meri kharcha kharch का की के पर खर्च मेरे मेरी""".split())


def tokens(text, normalize_plurals=False):
    # Mirrors C# NFKC, invariant lowercasing and Unicode L/M/N tokenization.
    normalized = unicodedata.normalize("NFKC", text).lower()
    normalized = "".join(c if unicodedata.category(c)[0] in "LMN" else " " for c in normalized)
    terms = set(normalized.split()) - STOP
    if not normalize_plurals:
        return terms
    def plural(word):
        if len(word) <= 4 or not word.isascii() or not word.isalpha() or word in ("news", "series", "species"):
            return word
        if word.endswith("ies"):
            return word[:-3] + "y"
        if word.endswith("s") and not word.endswith(("ss", "us", "is")):
            return word[:-1]
        return word
    return {plural(term) for term in terms}


def document_text(row):
    return " ".join(filter(None, (row.get("description"), row.get("merchant"))))


def lexical_text(row):
    return " ".join(filter(None, (row.get("description"), row.get("merchant"), row.get("category"),
                                   row.get("parentCategory"))))


def features(text):
    # Deliberately NOT a semantic model. A reproducible word/character TF-IDF
    # proxy yields imperfect dense-style rankings without paid network calls.
    result = collections.Counter()
    for word in tokens(text):
        result["w:" + word] += 1.0
        bounded = "^" + word + "$"
        for i in range(len(bounded) - 2):
            result["c:" + bounded[i:i + 3]] += 0.35
    return result


def proxy_vectors(documents, queries):
    doc_features = [features(document_text(d)) for d in documents]
    df = collections.Counter(key for row in doc_features for key in row)
    n = len(documents)

    def vector(row):
        weighted = {k: v * (1 + math.log((1 + n) / (1 + df[k]))) for k, v in row.items()}
        norm = math.sqrt(sum(v * v for v in weighted.values())) or 1
        return {k: v / norm for k, v in weighted.items()}

    return [vector(row) for row in doc_features], [vector(features(q["topic"])) for q in queries]


def openrouter_vectors(texts, input_type, batch_size=50):
    key = os.environ.get("OPENROUTER_API_KEY", "").strip()
    if not key:
        raise SystemExit("OPENROUTER_API_KEY is required for --provider openrouter; proxy mode is offline.")
    vectors, latencies, total_tokens = [], [], 0
    for offset in range(0, len(texts), batch_size):
        batch = texts[offset:offset + batch_size]
        request = urllib.request.Request(
            EMBEDDINGS_URL,
            data=json.dumps({
                "model": MODEL,
                "input": batch,
                "input_type": input_type,
                "dimensions": DIMENSIONS,
                "encoding_format": "float",
            }).encode(),
            headers={"Authorization": "Bearer " + key, "Content-Type": "application/json"},
            method="POST",
        )
        started = time.perf_counter()
        with urllib.request.urlopen(request, timeout=60) as response:
            payload = json.load(response)
        latencies.append((time.perf_counter() - started) * 1000)
        items = payload["data"]
        if sorted(row["index"] for row in items) != list(range(len(batch))):
            raise ValueError("Invalid embedding response indices")
        for row in sorted(items, key=lambda item: item["index"]):
            vec = row["embedding"]
            if len(vec) not in (DIMENSIONS, NATIVE_DIMENSIONS) or not all(map(math.isfinite, vec)):
                raise ValueError("Invalid embedding dimensions or values")
            # Match the pgvector width if the route returns the full Matryoshka vector.
            vec = vec[:DIMENSIONS]
            norm = math.sqrt(sum(v * v for v in vec))
            if not math.isfinite(norm) or norm == 0:
                raise ValueError("Invalid embedding dimensions or values")
            vectors.append([v / norm for v in vec])
        total_tokens += payload.get("usage", {}).get("total_tokens", 0)
    return vectors, {"requests": len(latencies), "total_tokens": total_tokens,
                     "latency_p50_ms": round(statistics.median(latencies), 2),
                     "latency_p95_ms": round(percentile(latencies, 0.95), 2),
                     "batch_latency_ms": [round(x, 2) for x in latencies]}


def similarity(a, b):
    if isinstance(a, dict):
        return sum(v * b.get(k, 0) for k, v in a.items())
    return sum(x * y for x, y in zip(a, b))


def ranked(documents, scores, topic, mode, threshold=MIN_SIMILARITY, boost=LEXICAL_BOOST,
           partial_threshold=PARTIAL_MIN_SIMILARITY):
    dense = sorted(((score, doc_id) for doc_id, score in scores.items()
                    if math.isfinite(score) and score >= threshold), key=lambda pair: (-pair[0], pair[1]))
    if mode == "dense":
        return [doc_id for _, doc_id in dense[:TOP_K]]
    guarded = mode == "hybrid"
    terms = tokens(topic, normalize_plurals=guarded)
    if not terms:
        return []
    pool = {doc_id: score for score, doc_id in dense[:DENSE_POOL]}
    candidates = []
    for row in documents:
        doc_id = row["id"]
        if guarded:
            text_terms = tokens(" ".join(filter(None, (row.get("description"), row.get("merchant"),
                                                      row.get("category")))), normalize_plurals=True)
            category_terms = tokens(" ".join(filter(None, (row.get("category"), row.get("parentCategory")))),
                                    normalize_plurals=True)
            overlap = max(len(terms & text_terms), len(terms & category_terms)) / len(terms)
        else:
            overlap = len(terms & tokens(lexical_text(row))) / len(terms)
        exact = overlap == 1
        if doc_id not in pool and not exact:
            continue
        score = pool.get(doc_id, 0)
        if guarded and not exact and 0 < overlap < 1 and score < max(threshold, partial_threshold):
            continue
        rank = max(score, threshold if exact else 0) + boost * overlap
        candidates.append((-rank, -overlap, -score, doc_id))
    return [entry[3] for entry in sorted(candidates)[:TOP_K]]


def percentile(samples, p):
    return sorted(samples)[max(0, math.ceil(len(samples) * p) - 1)]


def evaluate(documents, queries, all_scores, mode, coverage=1.0,
             threshold=MIN_SIMILARITY, boost=LEXICAL_BOOST, partial_threshold=PARTIAL_MIN_SIMILARITY):
    eligible = {d["id"] for d in documents
                if int(hashlib.sha256(d["id"].encode()).hexdigest()[:8], 16) / 2**32 < coverage}
    tp = retrieved = relevant = no_answer = false_answer = hits = answerable = 0
    reciprocal_ranks, ndcgs, timings, cases = [], [], [], []
    for query in queries:
        truth = set(query["relevant"])
        scores = {k: v for k, v in all_scores[query["id"]].items() if k in eligible}
        started = time.perf_counter()
        result = ranked(documents, scores, query["topic"], mode, threshold, boost, partial_threshold)
        timings.append((time.perf_counter() - started) * 1000)
        found = len(truth & set(result))
        tp += found
        retrieved += len(result)
        relevant += len(truth)
        if truth:
            answerable += 1
            hits += found > 0
            reciprocal_ranks.append(next((1 / (i + 1) for i, item in enumerate(result) if item in truth), 0))
            dcg = sum(1 / math.log2(i + 2) for i, item in enumerate(result) if item in truth)
            ideal = sum(1 / math.log2(i + 2) for i in range(min(TOP_K, len(truth))))
            ndcgs.append(dcg / ideal)
        else:
            no_answer += 1
            false_answer += bool(result)
        cases.append({"id": query["id"], "topic": query["topic"], "retrieved": result,
                      "missed": sorted(truth - set(result)), "false_positives": [i for i in result if i not in truth]})
    precision = tp / retrieved if retrieved else 0
    recall = tp / relevant if relevant else 0
    return {
        "queries": len(queries), "indexed_documents": len(eligible), "precision": precision, "recall": recall,
        "f1": 2 * precision * recall / (precision + recall) if precision + recall else 0,
        "mrr": statistics.mean(reciprocal_ranks), "ndcg": statistics.mean(ndcgs),
        "hit_rate": hits / answerable, "no_answer_fpr": false_answer / no_answer,
        "ranking_cpu_p95_ms": percentile(timings, 0.95), "cases": cases
    }


def validate(data):
    docs, queries = data["documents"], data["queries"]
    ids = {d["id"] for d in docs}
    assert len(ids) == len(docs)
    assert len({q["id"] for q in queries}) == len(queries)
    for q in queries:
        assert q["split"] in ("dev", "test")
        assert q["topic"] and set(q["relevant"]) <= ids
        assert len(set(q["relevant"])) == len(q["relevant"])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--provider", choices=("proxy", "openrouter"), default="proxy",
                        help="OpenRouter sends the bundled synthetic fixture to NVIDIA's trial endpoint.")
    parser.add_argument("--json", action="store_true", help="Print full metrics and per-query error analysis as JSON")
    args = parser.parse_args()
    data = json.loads(pathlib.Path(__file__).with_name("semantic-retrieval-v1.json").read_text(encoding="utf-8"))
    validate(data)
    docs, queries = data["documents"], data["queries"]
    provider_stats = None
    if args.provider == "openrouter":
        document_vectors, index_stats = openrouter_vectors([document_text(d) for d in docs], "search_document")
        query_vectors, query_stats = openrouter_vectors([q["topic"] for q in queries], "search_query", batch_size=1)
        provider_stats = {"index_batches": index_stats, "individual_queries": query_stats}
    else:
        document_vectors, query_vectors = proxy_vectors(docs, queries)
    scores = {q["id"]: {d["id"]: similarity(dv, qv) for d, dv in zip(docs, document_vectors)}
              for q, qv in zip(queries, query_vectors)}
    dev = [q for q in queries if q["split"] == "dev"]
    test = [q for q in queries if q["split"] == "test"]
    experiments = {
        "dense_baseline": ("dense", 1.0, MIN_SIMILARITY, 0.0),
        "hybrid_unguarded": ("hybrid_unguarded", 1.0, MIN_SIMILARITY, LEXICAL_BOOST),
        "hybrid_guarded_default": ("hybrid", 1.0, MIN_SIMILARITY, LEXICAL_BOOST),
        "dense_partial_index": ("dense", 0.6, MIN_SIMILARITY, 0.0),
        "hybrid_partial_index": ("hybrid", 0.6, MIN_SIMILARITY, LEXICAL_BOOST),
        "lexical_only": ("hybrid", 0.0, MIN_SIMILARITY, LEXICAL_BOOST),
    }
    # Tune exclusively on dev; prefer fewer false answers in ties.
    sweep = []
    for threshold in (0.30, 0.35, 0.45, 0.55, 0.65):
        for boost in (0.0, 0.10, 0.20, 0.30):
            for partial in (0.45, 0.55, 0.60, 0.65, 0.75):
                if partial < threshold:
                    continue
                result = evaluate(docs, dev, scores, "hybrid", 1.0, threshold, boost, partial)
                sweep.append((result["f1"], -result["no_answer_fpr"], result["ndcg"], threshold, boost, partial))
    _, _, _, best_threshold, best_boost, best_partial = max(sweep)
    experiments["hybrid_dev_tuned"] = ("hybrid", 1.0, best_threshold, best_boost, best_partial)
    report = {
        "provider": args.provider,
        "model": MODEL if args.provider == "openrouter" else "word/character TF-IDF proxy",
        "document_count": len(docs), "dev_queries": len(dev), "test_queries": len(test),
        "provider_stats": provider_stats, "dev_selected": {"threshold": best_threshold, "boost": best_boost,
                                                            "partial_threshold": best_partial},
        "results": {}
    }
    for name, params in experiments.items():
        report["results"][name] = {"dev": evaluate(docs, dev, scores, *params),
                                   "test": evaluate(docs, test, scores, *params)}
    report["ranking_scale"] = {}
    # Repeat corpus shapes, not labels, to exercise ranking CPU at larger sizes.
    # Scores are already computed; this is not a PostgreSQL or model latency benchmark.
    for size in (1000, 10000):
        larger = [dict(docs[i % len(docs)], id=f"sim-{i:05d}") for i in range(size)]
        original_scores = scores[test[0]["id"]]
        larger_scores = {d["id"]: original_scores[docs[i % len(docs)]["id"]] for i, d in enumerate(larger)}
        timings = []
        for _ in range(5):
            started = time.perf_counter()
            ranked(larger, larger_scores, test[0]["topic"], "hybrid")
            timings.append((time.perf_counter() - started) * 1000)
        report["ranking_scale"][size] = {"p95_ms": percentile(timings, 0.95)}
    if args.json:
        print(json.dumps(report, indent=2, ensure_ascii=False))
        return
    print(f"Model: {report['model']}; {len(docs)} docs, {len(dev)} dev / {len(test)} test queries")
    print(f"Dev-only selected similarity={best_threshold:.2f}, boost={best_boost:.2f}, partial={best_partial:.2f}; not a live calibration in proxy mode.")
    print("Held-out test set (P/R/F1, MRR, nDCG and no-answer FPR; CPU excludes vector generation, DB and provider)")
    print(f"{'Variant':<26} {'Idx':>4} {'P@10':>7} {'R@10':>7} {'F1':>7} {'MRR':>7} {'nDCG':>7} {'Hit':>7} {'NoAns':>7} {'p95 ms':>8}")
    for name, variant in report["results"].items():
        r = variant["test"]
        print(f"{name:<26} {r['indexed_documents']:>4} {r['precision']:>7.1%} {r['recall']:>7.1%} "
              f"{r['f1']:>7.1%} {r['mrr']:>7.3f} {r['ndcg']:>7.3f} {r['hit_rate']:>7.1%} {r['no_answer_fpr']:>7.1%} "
              f"{r['ranking_cpu_p95_ms']:>8.3f}")
    if provider_stats:
        print("Provider batches:", provider_stats)
    print("Synthetic ranking scale (precomputed scores, Python CPU only):",
          ", ".join(f"{n} rows p95={v['p95_ms']:.2f}ms" for n, v in report["ranking_scale"].items()))


if __name__ == "__main__":
    main()
