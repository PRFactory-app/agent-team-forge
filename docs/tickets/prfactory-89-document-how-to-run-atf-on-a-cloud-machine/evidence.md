# PRFACTORY-89: evidence for the commands in `docs/cloud-machines.md`

Date of the runs: 2026-12-29.

## Test setup

- ATF 0.2.24, linux-x64, from the latest release. The installer downloaded it.
- Clean `ubuntu:24.04` containers with `curl`, `tar`, CA certificates, Git, `sudo`, Node.js and Codex. Codex was not
  signed in. The containers had no systemd.
- A real PRFactory server (commit `e3099fd`) with its own PostgreSQL, on HTTPS with a test CA, in a private Docker
  network. The NuGet audit was off for this build (see "Findings").
- The worker token and the repository ID came from the PRFactory page Settings, Connections.
- The script and the drain example were extracted from the page. Only the values at the top of the script changed
  (`PRFACTORY_URL`, `REPO_ID`, `REPO_URL`). `REPO_URL` was a local bare repository, not a remote with credentials.
- The test added the test CA to the system store of the container. The page does not have this step.

## Commands

"Container" means run in a clean container. "Real server" means that the run also used the PRFactory server.
"Source only" means checked in the source and not run.

| Command or statement in the page | How checked | Result |
|---|---|---|
| `sh atf-machine.sh image` | Container | Exit 0. ATF 0.2.24 installed. No PRFactory connection, no daemon. |
| `sh atf-machine.sh` on two copies of an image of that container, stdin from `/dev/null` | Container, real server | Exit 0 on both, "online". The two copies have different fingerprints. |
| `sh atf-machine.sh` again on a connected machine | Container, real server | Exit 0, "online". |
| `curl ... install.sh`, `sh install.sh`, `atf setup --mode headless`, `atf doctor`, `git clone` | Container | All passed as parts of the script. |
| `atf stop`, `atf prfactory connect` with the token on stdin, `atf start` | Container, real server | All passed as parts of the script. |
| `atf prfactory status --wait-seconds 120` | Container, real server | Exit 0 when accepted. |
| Token not in the arguments or environment of an ATF process | Container, real server | No hit in `/proc` after the script ended. |
| `--token-scope tenant-wide` added to the connect command | Container, real server | Exit 0. Status shows repo-less intake enabled. |
| Script with a rejected token | Container, real server | Exit 1 after 4 s. The error names the token. |
| Script with a server that does not answer | Container | Exit 1 after 123 s. The error says "not reachable". |
| Script without a token file | Container | Exit 1. The error names the file. |
| Script without a Git identity | Container | Exit 1. The error names the settings. |
| Token shows as Active and used on Connections, Workers; `Revoke` button exists | Real server | Seen on the page. The token was not revoked. |
| Drain example, no work | Container, real server | Exit 0. The substitute for the stop command ran. |
| Drain example, one local job, limit 20 s instead of 600 s | Container, real server | Exit 1. The stop command did not run. stderr names the job. |
| Intake off after a drain | Container, real server | Status gave exit 1 until `atf start`. |
| `atf start` after a drain, then `atf prfactory status` | Container, real server | Exit 0. |
| Restart of the container while a local job ran, then `atf start` | Container, real server | Job `failed`, `daemon_restart_agent_gone`, one attempt. |
| `atf doctor` reports a sandbox that is not available | Container | `Sandbox codex: sandbox_unavailable`. The Claude Code line was not run. |

The job in the drain and restart runs used a substitute `codex` that only waits. It is not a signed-in agent.

## Not run

| Part | How checked |
|---|---|
| `sudo loginctl enable-linger`, daemon under systemd, login autostart after a boot | Source only |
| `sudo systemctl poweroff` | Not run. A harmless command replaced it. |
| Agent sign-in, and real agent work | Not run |
| Claude Code and Pi with the script | Source only |
| `gh` login and `--github-user` | Source only |
| Git over SSH or HTTPS with credentials | Not run |
| Drain with a PRFactory ticket, handover, list of work without a handover, untracked files | Source only |
| Continuation of an interrupted PRFactory agent | Source only |
| Release to another machine after 60 minutes | Source only (default in the PRFactory source) |
| `atf prfactory disconnect` keeps the identity | Source only |
| `Cancel team`, `Retry`, `Release from <machine>` and `Unpin (any machine)` after a lost disk | Source only |

## Findings

1. PRFactory has no action with the name Stop for a ticket. The page now names these actions (source only, PRFactory
   commit `4b5b91994`): `Cancel team`, `Retry`, `Release from <machine>` and `Unpin (any machine)`. A step that ATF
   accepted does not fail when its machine disappears. After 7 days it needs reconciliation, and `Cancel team` is
   refused. No page action for that state was found. A step of a custom process was not checked.
2. The PRFactory image does not build at commit `e3099fd`: `YamlDotNet` 16.2.0 has a high-severity advisory
   (`GHSA-r5w3-c3gf-w53h`), and NuGet stops the restore.
