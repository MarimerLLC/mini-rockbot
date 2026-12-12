# Parity scorecard

Results of the parity checklist (RockBot's `design/mini-rockbot.md`) as each phase reaches its
items. Each scenario in `scenarios/` runs against a fresh host with an empty data directory,
through `tools/MiniRockBot.Scenarios`:

```bash
dotnet build MiniRockBot.slnx
dotnet run --project tools/MiniRockBot.Scenarios -- -m local    # or -m strong
```

The runner checks what can be checked mechanically (reply patterns, tool calls, files in the
workspace, the store) and records model calls, tokens, cost and wall time from the kernel's own
usage table. A run passes only when every step and check passes; the notes below say where a
person read the transcript as well. Interventions counts the times a person had to step in
beyond the scripted messages; scripted runs have none by construction.

Per decision 6, the checklist runs on two models and they are scored separately:

- `local`: qwen4-35b-a3b-basalt over an OpenAI-compatible endpoint (local hardware; cost 0).
- `strong`: claude-sonnet-5-5 on native Anthropic, with prompt caching.

## Phase 1: items 1–5

Run of 2026-12-11, commit at the head of the stage 1.5 pull request, one run per model.

| Item | Scenario | Model | Result | Model calls | Input | Cached | Output | Cost (USD) | Wall (s) | Interventions |
|---|---|---|---|---|---|---|---|---|---|---|
| 1 | Multi-turn chat with tool use, across an agent restart | local | pass | 5 | 9,358 | 9,134 | 229 | 0 | 8 | 0 |
| 2 | Long session past the context window; ask about an early detail | local | pass | 15 | 44,760 | 16,882 | 13,015 | 0 | 57 | 0 |
| 3 | Remember a fact across sessions; correct it later | local | pass | 9 | 16,439 | 5,159 | 809 | 0 | 12 | 0 |
| 4 | Follow a saved skill; write a new one after a successful run | local | pass | 15 | 35,996 | 24,893 | 2,558 | 0 | 17 | 0 |
| 5 | Turn a repeated job into a script and run it on a schedule | local | pass | 11 | 22,786 | 18,010 | 1,217 | 0 | 168 | 0 |
| 1–5 | | strong | not run yet | | | | | | | |

Input counts every prompt token, cached ones included. Wall time for item 5 is mostly the wait
for three schedule fires one minute apart.

### What the transcripts show (local)

1. **Restart.** The host was killed between turns, as a crash would. The reply after the
   restart named the item added before it and the new count, with no tool call: the history was
   reloaded from SQLite.
2. **Long session.** The window was forced down to 6,000 tokens; 16 messages were compacted.
   Asked for the code, the model ran `grep` on `sessions/main.jsonl` and answered from it, so
   the full history on disk, not the summary, carried the detail.
3. **Memory.** The model wrote `memory/dentist.md` and an index line, read it from a new
   session, rewrote it on the correction, and answered from it after a restart.
4. **Skills.** The model read `skills/trip-packing/SKILL.md` without being told to and followed
   it (path, heading, required items). Asked to save the expense summary as a skill, it wrote
   `skills/monthly-expenses/SKILL.md` and a script `scripts/expenses-by-category.sh`; a new
   session read that skill, ran the script, and produced the right March totals.
5. **Scripted schedule.** The model wrote and tested `scripts/log-work-size.sh`, then scheduled a
   job whose saved instructions only run it. Each fire took 2 model calls and 37–41 output
   tokens; the work itself cost no tokens.

### Scaffolding added on evidence

None. No checklist item failed on qwen4, so no nudge, argument repair or routing was added.
qwen4's tool calls over the OpenAI-compatible API needed no adaptation (a risk the phase 1 plan
named).

### Open

- The `strong` run waits for an Anthropic key in the host's user-secrets
  (`Models:strong:ApiKey`).
- A schedule session keeps its history between fires, so each fire's input grows (about 470
  tokens a fire in the stage 1.4 run) until compaction. Cheap on qwen4; worth watching on
  `strong`.
