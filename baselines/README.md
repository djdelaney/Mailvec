# Eval baselines

Snapshot output from `mailvec eval --json` against a real archive. Commit one
of these whenever you're about to make a change that could move retrieval
quality (chunk size, RRF k, embedding model, search-tool wiring), then
re-run after the change with `--baseline` to see the delta.

The query set itself is **not** here. Labeled queries reference Message-IDs
that only exist in your archive, so they live alongside the database at
`~/Library/Application Support/Mailvec/eval/queries.json` (see `eval/README.md`
for the format and curation flow).

## Capture a baseline

```sh
# One snapshot per code-shape change, named by the date (or PR number).
mailvec eval --json baselines/2026-05-08.json
```

Then make the change, re-run, compare:

```sh
mailvec eval --baseline baselines/2026-05-08.json --timing
```

## Why this matters more now, not less

This section used to say "why this matters before Phase 5" — that phase was
going to add Gemini CLI / Codex CLI / ChatGPT desktop as local clients, each one
more surface area where a tool-shape regression could hide. Phase 5 was dropped
(CHANGELOG, 2026-08-10), and the argument got *stronger* rather than moot: one
hosted connector now serves every Claude surface simultaneously, so a change
that looks like "just renaming a parameter" or "just tweaking a description"
reaches all of them at once. A committed baseline is what lets that be evaluated
against ground truth before it ships.

## Snapshot provenance (what the JSON doesn't record)

Reports from **version 2** on carry a `provenance` block: database path,
message / chunk / not-yet-embedded counts, Mailvec version, and the embedding
identity (profile, model, dims, space id, config hash, Ollama digest, text
transforms, and whether queries hit a loopback endpoint — a boolean, so a
committed file never holds a LAN address). `--baseline` prints what differs
between the two reports above the deltas, and `mailvec eval` warns when the
corpus isn't fully embedded. **Every snapshot below is version 1** and records
only `ranAt`, `topK`, `querySetPath` and the runs, so for those, anything
unusual about a run had to be written down here or it was lost. Write down
what the block can't see — chunk size (an embed-time setting; the chunk count
is its only trace), a scratch copy vs the real archive, the query set's state.

- **`2026-08-07-post-tray-removal.json`** — confirmation run after the tray
  removal (−9,160 lines), the MCP SDK 2.0.0 → 2.1.0 bump, and AngleSharp
  1.7.0 → 1.7.1. **Delta vs `2026-07-10-q024-sealed.json` was exactly
  `0.000` on NDCG / MRR / Recall across all three modes** — bit-identical
  ranking, not merely "no regression". It is a *confirmation*, not a new
  reference point: the sealed 07-10 snapshot still describes the corpus.

  Two things about how it was produced, because neither is in the file:
  it ran against a **scratch copy** of the archive, not the archive itself
  (`mailvec eval` calls `SchemaMigrator.EnsureUpToDate`, and the frozen corpus
  is `schema_version = 8` against v9 code — running in place would have
  migrated it, which the copy confirmed by coming back v9); and it embedded
  queries against **localhost** Ollama rather than the LAN host the earlier
  snapshots used. The exact zeros are themselves the evidence that the second
  substitution is safe — same model, same query vectors, either endpoint.

## A note on the committed snapshots

The snapshots in this directory were captured against the **author's**
archive with the author's labeled query set. They are useful history for
changes made on that machine, but they are **not reproducible against your
archive** — `queries.json` references Message-IDs that only exist in the
archive it was curated on. If you're contributing a ranking-affecting change,
curate a small query set of your own (`mailvec eval-add`), capture your own
baseline before the change, and compare against *that* — a few minutes of
`mailvec eval --json`, and the only way to detect a quality regression
introduced by a change you didn't think affected ranking.

## Prompt-injection runs

`injection/` holds the summaries of full
[prompt-injection eval](../tools/Mailvec.InjectionEval/README.md) runs, one per
model and date. They have nothing to do with ranking.
