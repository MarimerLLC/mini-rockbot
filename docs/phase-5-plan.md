# Phase 5 plan: side by side with RockBot

**Status: draft for Rocky, 2026-12-12.** Phase 5 of the design in RockBot's
[design/mini-rockbot.md](https://github.com/MarimerLLC/rockbot/blob/main/design/mini-rockbot.md):
mini-RockBot beside RockBot, against the same MCP servers, read-only tools first, the full
checklist and a scorecard. Phases 1–4 ran against test servers and test agents only; this phase
uses real accounts, so nearly every step needs Rocky.

## Goal

| # | Scenario | Passes when |
|---|---|---|
| 1–20 | The checklist again, where it can run against real servers | As before, on real data |
| 21 | The daily briefing patrol, side by side with RockBot | Same quality at equal or lower cost; the model used is recorded |

Phase 6 (decide: continue toward replacing RockBot, fold the lessons back into RockBot, or stop)
takes its evidence from this phase.

## Where it runs

Decision 5 put it in its own namespace on lhotkalake from phase 2; Rocky later made Docker
Compose the way to run it, with no rush to host it (phase 2 decisions). Either works:

- **Compose on an always-on machine.** Nothing to build. Schedules, watches and inbound A2A need
  the machine up.
- **Its own namespace on lhotkalake.** The Compose services map onto Deployments; the sandbox's
  "no route out" becomes a NetworkPolicy, which k3s enforces. That is new work (manifests, a
  PersistentVolumeClaim per data directory), about one stage.

Either way it shares no volume, secret or OAuth grant with RockBot: it signs in to each server
with its own grant (`minirockbot signin`), so it can't disturb RockBot's tokens.

## What it connects to

- **MCP servers:** the ones RockBot uses, configured in mini's own `config/bridge.json`, each
  limited to read-only tools with `AllowedTools` at first. Writes come later, server by server,
  only when Rocky says so; the approval gate stays on for them.
- **Models:** `strong` (Anthropic, needs a lasting key) and `local` (qwen4), scored separately as
  before. qwen4 is served from one machine over the tailnet; the run records its downtime.
- **Push:** a real ntfy topic, with the phone subscribed.
- **A2A (optional):** SocialAgent and Foragent as outbound agents, with their keys.

## Stages

| Stage | Contents | Checklist |
|---|---|---|
| 5.1 | Run it where Rocky chooses; connect the real servers read-only; sign in; push to the phone. Fixes only for what breaks against real servers | — |
| 5.2 | The checklist items that can run on real data, by hand or with the runner pointed at the live stack (read-only steps only); compare with RockBot on the same requests | 1–20 |
| 5.3 | Item 21: the daily briefing, scheduled in mini with the prompt Rocky uses for RockBot's, for a week, beside RockBot's | 21 |
| 5.4 | The scorecard: what passed, the cost of each, the briefing comparison; the input to phase 6 | — |

## Item 21 in detail

- The same briefing prompt, the same servers, the same hour, for seven days.
- **Quality:** Rocky reads both briefings each day and marks which is better, or equal, and why.
  The runner can't judge this.
- **Cost:** mini's `/usage` and RockBot's usage ledger, per run, with the model each used.
  RockBot's cost series (#844–#848) showed how a patrol's cost can drift; the comparison uses
  cached-input pricing on both sides.
- **Tokens and calls** per run, from both ledgers.

## Privacy

This repository is public. Real data never enters it: the scorecard records pass or fail,
counts, costs and models, and describes behaviour in general terms. Transcripts, briefings and
anything from a real mailbox or calendar stay on the machine that ran them.

## What needs Rocky

Everything that touches a real account:

- Where it runs (Compose on which machine, or lhotkalake).
- A lasting Anthropic key for `strong`, or a decision to run `local` only.
- Which MCP servers, and which of their tools count as read-only.
- The sign-ins (his accounts, in a browser), and a real ntfy topic on his phone.
- The briefing prompt, and reading both briefings for a week.
- Keys for SocialAgent and Foragent, if A2A is part of the run.
- When, and for which servers, writes are allowed.

## Not in phase 5

- Writes to real accounts during the read-only stretch.
- Replacing RockBot, or moving RockBot's data: that is phase 6's decision.
- Exposing inbound A2A beyond the machine (a host name and TLS), unless Rocky wants it tested.

## Risks

1. **Both agents act on the same accounts.** Read-only tools first, and writes only through the
   gate, keep mini from changing what RockBot relies on.
2. **Real servers differ from the test ones** (slower, larger results, other schemas). That is
   what this phase is for; fixes follow the same rule as before (scaffolding only on evidence).
3. **qwen4 availability.** Downtime is recorded, not scored as failure.
