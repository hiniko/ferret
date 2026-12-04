# Ferret.Benchmarks

BenchmarkDotNet harness for Ferret. The benchmarks spin up a real PostgreSQL
instance via Testcontainers, so **Docker must be running** before you start a run.

## Prerequisites

- Docker (Testcontainers pulls `postgres:17-alpine` by default).
- A Release build — BenchmarkDotNet refuses to run against Debug assemblies.

## Running the suite

```bash
# requires Docker for Testcontainers
dotnet run -c Release --project benchmarks/Ferret.Benchmarks
```

To pin or override the PostgreSQL image (for example in CI, or to match a
production server version), set `FERRET_POSTGRES_IMAGE`:

```bash
FERRET_POSTGRES_IMAGE=postgres:16 dotnet run -c Release --project benchmarks/Ferret.Benchmarks
```

The same `FERRET_POSTGRES_IMAGE` override is honoured by the integration test
harnesses.

## SearchJoin depth benchmark

`SearchJoinDepthBenchmark` measures the cost of multi-hop `[SearchJoin]` queries
up to the 5-hop cap. See
[`docs/superpowers/specs/2026-05-31-searchjoin-bench-findings.md`](../../docs/superpowers/specs/2026-05-31-searchjoin-bench-findings.md)
for results and the `HopBudget` recommendation.

## Source scoping benchmark

`SourceScopingBenchmark` compares `SourceScoping.WhenFiltered` against `SourceScoping.Always`
(the default) for unfiltered, RLS-free full-text and vector search (`Limit = 25`, term matching ~1% of
rows), at 10k and 100k rows. The vector side splits `Always` into `AlwaysAuto` (default
`VectorFilterStrategy.Auto`: adds an EXPLAIN-estimate round trip, and tables estimated at or below
`ExactScanThreshold` = 10k exact-scan instead of using HNSW) and `AlwaysIndex` (no estimate), so the
routing cost is visible separately from the scoping cost. Source tables are narrow (id + one text
column), which likely makes `Always` look better than it will on wide real-world tables. It needs the pgvector image
(`pgvector/pgvector:pg17`, set in the benchmark). Setup runs `VACUUM (ANALYZE)` after the bulk load;
without it the planner has no visibility map and the source-table probe is much slower (full-text
100k read 3.1x instead of 1.3x).

```bash
dotnet run -c Release --project benchmarks/Ferret.Benchmarks -- --filter "*SourceScoping*" --job medium --inProcess
```

`--inProcess` is needed while BenchmarkDotNet does not recognise the net11 runtime moniker. Compute
`Always / WhenFiltered` mean per method and row count; the stop condition is any ratio above 2.0 (report to
Sherman before continuing). Numbers are recorded in the commit body of the benchmark commit.

## CI note

The integration tests are written as `SkippableFact`s — without Docker available
they are **skipped** rather than failed, so `dotnet test` stays green on machines
without a container runtime. The benchmarks themselves always require Docker and
a Release build.
