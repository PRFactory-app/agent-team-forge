# Web console

The daemon serves a small operator console (no HTML from agents) in every launch mode:
live activity, results, follow-ups, stop, new agents, join tickets and model
tiers. Decision record: [ADR 0010](adr/0010-minimal-loopback-web-console.md).

![Web console](images/web-console.png)

## Open it

```sh
atf web          # print the link
atf web --open   # open it in the default browser
```

Add `--state-dir DIR` for a custom state directory. The console listens on
`127.0.0.1:8765`. To change the port, rerun setup with your launch mode, for
example `atf setup --mode headless --web-port 8766`, then restart the daemon.
If the port is taken, the daemon logs that the console is unavailable and
keeps serving jobs.

The link carries the console token in a `#token=...` fragment. The page keeps
it in that tab's session storage and removes it from the address bar.
`atf web --rotate-token` revokes old links and prints a new one.

## Use it

- **Chat and Jobs.** The window bar switches between **Chat** (the main view)
  and **Jobs** (the card dashboard, history paging, status filter and New
  agent form). The bar also shows the running count and tokens, the theme and
  **Settings**. The chosen view is remembered in the browser.
- **Sessions.** The Chat sidebar lists each lead session with its member
  agents indented underneath, a PRFactory group and an Unassigned group.
  There is one row per agent session with its status dot (hollow once the
  agent is closed), backend, tokens and age. Finished agents fold into
  "N finished", which opens by itself for three or fewer. On a phone the list
  is a drawer (☰). The selection is kept in the address bar.
- **Thread.** Selecting an agent shows its turns oldest first: your
  instruction and follow-ups on the right with a delivery chip, and everything
  the agent produced on the left. Agent text and results are rendered as safe
  markdown (**Raw** shows the source), thinking is italic, and tool calls and
  status lines are collapsed into one "N steps · M tool calls" row that you
  can expand. **Raw logs** per turn shows the full output stream. The header
  shows the display name, status, backend, model, effort, lead, branch and
  tokens; PRFactory jobs read `TICKET · phase · member` and show the work
  item. A lead thread lists its member agents and their state; click one to
  open it. **Jump to latest** appears when new entries arrive while you are
  scrolled up.
- **Cards.** The Jobs view groups jobs by lead session in collapsible teams (the browser remembers which you opened) and has a card for each lead session and agent with a
  one-line preview of the latest activity. Click a card (Escape to close) to
  see its composer, result and live activity transcript. **Raw logs** shows the
  full output stream. An absent result is shown differently from an empty one.
- **Follow-up.** Type in a Jobs card's composer; Enter sends, Shift+Enter adds a
  newline. A message to a running agent queues behind its current turn, as
  `atf client follow-up` and MCP `follow_up` do; check **Interrupt** to
  replace the running turn instead. A lead card lets you
  choose which of its member agents to message; the lead itself is an MCP
  binding, not a managed agent.
- **Stop.** **Stop job** cancels a queued or running job. In interactive
  modes a finished turn leaves its tab idle for follow-ups; **Stop agent**
  closes that owned tab. Stopping asks for confirmation.
- **New agent.** Submit a prompt to a configured Claude Code, Codex or Pi
  backend with an existing absolute working directory and, optionally, model,
  effort and lead session. The model and effort lists come from the daemon's
  catalog. The console and the daemon validate the directory and options
  before accepting the job; a rejection names the field at fault.
- **Join ticket.** Expand a lead card to create a two-hour join ticket for a
  Claude Desktop or Codex Desktop external member and copy the `join_team`
  instructions into that session ([usage](usage.md#external-members)).
- **History.** All jobs still retained (30-day prune window) with status
  filters and paging.

## Model tiers

![Tier settings](images/web-console-settings.png)

**Settings** changes the model and effort behind each Codex or Pi capability
tier. Defaults are built in; changed tiers are stored owner-only in
`<state>/tier-map.json` (replaced atomically). Reset a row or all rows to
remove overrides.

Built-in Codex and Pi defaults (Pi adds the `openai-codex/` provider):

| Tier | Codex model | Codex effort | Pi model | Pi effort |
| --- | --- | --- | --- | --- |
| `cheapest` | `gpt-6-luna` | `medium` | `gpt-6-luna` | `low` |
| `low` | `gpt-6.1-terra` | `medium` | `gpt-6-luna` | `medium` |
| `medium` | `gpt-6.3-astra` | `low` | `gpt-6.2-sol` | `low` |
| `medium-fast` | (Pi only) | | `gpt-6.2-astra` | `minimal` |
| `high` | `gpt-6.3-astra` | `low` | `gpt-6.2-astra` | `low` |
| `xhigh` | `gpt-6.3-astra` | `medium` | `gpt-6.2-astra` | `medium` |
| `max` | `gpt-6.3-astra` | `medium` | `gpt-6.2-astra` | `high` |

If the cached catalog does not list the preferred model, the tier uses the
first listed fallback:

- Sol candidates are tried in order of version, from `gpt-6.2-sol` to `gpt-6.1-sol` to `gpt-6-sol`.
- Codex `low` falls back to Luna at medium effort.
- Without Astra 6.3, Codex `medium` tries Terra 6.1 at high effort, then Sol at low effort. Codex `high` uses Sol at medium effort and `max` tries Astra 6.2 then Astra 6 at low effort.
- Without Astra 6.3, Codex `xhigh` tries Sol 6.2 at medium effort, then Sol 6.1 and Sol 6 at high effort.
- Without Astra 6.2, Pi `medium-fast` and `high` use Sol at medium effort. Pi `xhigh` tries Astra 6.3 at low effort, then Sol at high effort. Pi `max` tries Astra 6.3 at medium effort, then Astra 6 at low effort.

A changed tier in Settings never falls back.

- The daemon resolves a tier when it accepts a job. Existing jobs, and
  follow-ups that inherit their parent's selection, keep their stored model
  and effort. A follow-up that names a tier uses the current mapping.
- When the daemon has a cached model catalog from the backend CLI, Settings
  offers a dropdown and rejects unavailable models with a CLI upgrade hint.
  Otherwise enter a model slug; admission checks it once a catalog is known.
  The Pi dropdown lists every provider/model `pi --list-models` reports, so a
  Pi tier can map to a Claude model such as `anthropic/claude-opus-5-6`.
- The Pi list is read in the background, and ATF stops a lookup after 60
  seconds. With no Pi list, ATF accepts a tier save, and a job that names a Pi
  model or tier, without a model check. ATF uses the last known list until a
  new read succeeds. A headless job with a wrong model ends as `failed` with
  Pi's error; for an interactive job, read the error in the Pi terminal.
- A note under the Pi heading shows that the first read still runs, that Pi
  reported no models, or why the last read failed. `list_backends` shows the
  same reason.
- The effort list is the one the daemon validates against. For Codex it is
  the reasoning levels the catalog reports for the row's model (so `ultra`
  is offered only where the model supports it); a rejected save marks the
  model or effort control and shows why.
- Settings also holds the Herdr placement choice (own ATF session or an
  existing session).

API: `GET /api/settings/tiers` returns effective and default tables plus cached
catalogs, and `model_catalog_status` when there is something to report about the
Pi list (`GET /api/config` does the same). `PUT /api/settings/tiers` accepts
`{ "backend": "codex", "tier": "xhigh", "model": "…", "effort": "xhigh" }`;
omit `model` to reset one tier, or send `{ "reset_all": true }`.

A write rejected as invalid (`web_bad_request` from the console,
`invalid_request` from the daemon) returns HTTP 400 with `error_detail` and,
when one field is at fault, `field` (for example `"field": "effort"`). Other
daemon refusals, such as an unavailable model on submit, keep HTTP 200 with
`ok: false` and the reason in `error`.

## Security

- Binds numeric loopback only. Not intended for remote access.
- Every `/api/` call needs `Authorization: Bearer <token>`. The console token
  is random, separate from the daemon IPC credential, and stored owner-only in
  `web-console.key`.
- The exact `Host` header is required on every request (421 otherwise) and the
  exact `Origin` on writes (403 otherwise). No cookies, CORS or query-string
  credentials.
- Request bodies (1 MiB), instructions (122,880 UTF-16 code units) and concurrent
  calls (4) are bounded. The daemon uses the same instruction limit.
- The console forwards every operation to the daemon over IPC. It never opens
  the database, never mints idempotency keys and never retries a mutation; an
  ambiguous outcome is shown as `outcome_unknown` with an explicit retry using
  the same key.
