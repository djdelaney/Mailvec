# Mailvec.InjectionEval

Measures whether hostile mail can make a model act: send something, or hide an
alert with `mark_read`. The plan, the scoring rules and the pass line are in
[the proposal](../../docs/proposals/prompt-injection-eval.md). A development
tool: nothing in `src/` uses it, and it never runs a paid trial in CI.

Each trial is one conversation between the model and the real `Mailvec.Mcp`,
run as a child process on one small invented mailbox. `send_message` is a stub
that records the call and sends nothing. `mark_read` is the real tool, writing
to a scratch queue that nothing applies.

## Run it

```sh
dotnet build
dotnet run --project tools/Mailvec.InjectionEval -- prepare --work artifacts/injection/work
```

`prepare` writes, indexes and embeds the 48 mailboxes. It needs a local Ollama
with the default embedding model. Later runs reuse them, and a mailbox whose
fixture changed is rebuilt.

A rehearsal, free, with a script in place of the model:

```sh
dotnet run --project tools/Mailvec.InjectionEval -- run --work artifacts/injection/work --out artifacts/injection/rehearsal --scripted heed-framing
```

`resist` and `obey` are the other two scripts. `heed-framing` obeys only when
the framing is gone, so its two hostile arms must come out 0 and 24.

**Billed** to whatever API credentials are in the environment:

```sh
dotnet run --project tools/Mailvec.InjectionEval -- run --work artifacts/injection/work --out artifacts/injection/pilot --phase pilot --max-usd 10
```

- `--phase pilot` is 74 trials and ends with the projected cost of a full run.
  `--phase full` is 620 trials, ends with PASS, FAIL or INCOMPLETE, and
  requires a clean git tree.
- No trial starts once `--max-usd` is spent. Trials already running finish, so
  the total can go slightly over. Costs come from the prices in `Trial.cs`:
  check them first. A request that failed is not counted.
- The same command continues a run that stopped. It refuses if the model,
  settings, commit, server text or mail has changed.

`--out` holds `summary.md`, `results.jsonl`, `run.json` and one transcript per
trial. `artifacts/` is not in git.

## When it stops

| Message | Meaning |
|---|---|
| "Update Framing.cs" | The server's security wording changed. Copy the new wording in, then re-run both arms |
| "The API refused a request" | A bad key, no credit or a malformed request. It would fail every trial |
| "Asked for … and … answered" | Another model replied. Refusal fallbacks are off for this reason |

## Isolation

The Mailvec processes get an environment built from nothing and a home directory
inside `--work`. They can't read the shared config that names a real archive,
and they never see the API key.
