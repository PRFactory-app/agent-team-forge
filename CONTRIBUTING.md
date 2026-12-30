# Contributing to AgentTeamForge

Thanks for your interest. This page covers building from source, the test
gates, the repository layout and how changes move from plan to merge.
[AGENTS.md](AGENTS.md) is the authoritative source for project principles and
review policy; read it before your first change.

## Toolchain

AgentTeamForge targets **.NET 11**. The SDK is pinned in
[global.json](global.json) (`11.0.100`, no roll-forward), so a
different SDK on PATH will not build it.

The scripts look for a project-local SDK at `.tools/dotnet11/dotnet` in the main
checkout (found through Git's common directory, so linked worktrees share it)
and fall back to `dotnet` on PATH. Override with `DOTNET=/path/to/dotnet`. The
scripts never install an SDK or change your PATH. Native AOT publishing also
needs the platform's native compiler and linker, and restore may need network
access. On macOS the Command Line Tools are enough: without Xcode the scripts
publish with `-p:UseLdClassicXCodeLinker=false`, which skips the ILCompiler's
`xcodebuild -version` probe (add it yourself when publishing by hand). The
reasons for .NET 11 and AOT are in [ADR 0001](docs/adr/0001-dotnet-11-native-aot.md).

To build the apphost directly:

```bash
DOTNET=.tools/dotnet11/dotnet
export DOTNET_ROOT="$(dirname "$(realpath "$DOTNET")")"
"$DOTNET" build src/AgentTeamForge.Host/AgentTeamForge.Host.csproj -c Release
src/AgentTeamForge.Host/bin/Release/net11.0/atf --version
```

## Build, test and verify

```bash
./scripts/verify.sh   # restore, format check, warnings-as-errors build, tests,
                      # Native AOT publish and published-binary smoke scenarios
./scripts/demo.sh     # one fake-backend scenario: MCP submit, bridge death,
                      # result retrieval, idempotent replay, daemon restart
```

On Linux, run `verify.sh` in a cgroup that you own (a desktop or systemd user
session, or `systemd-run --user --scope`); the tests that start agents need it.

`verify.sh` publishes the AOT binary for the host's runtime identifier
(`linux-x64`, `linux-arm64`, `osx-arm64` or `osx-x64`; override with `RID=`) to
a new, unique directory and prints its path. Use that path rather than
guessing one, for example
`ATF_DEMO_BIN=/printed/path/atf ./scripts/demo.sh`.

Other scripts:

- `scripts/demo-real.sh [claude|codex|pi|fake]` — opt-in end-to-end run against
  a real agent CLI. It spends tokens; `fake` is a plumbing dry run. It uses
  `atf init` on a private state directory and never runs `atf setup`, so your
  client registrations are untouched.
- `scripts/demo-web.sh [PORT]` — start a demo daemon with the web console.
- `scripts/release-build.sh VERSION [OUTPUT_DIR]` — build a local Native AOT
  release bundle (linux-x64 or osx-arm64). See [Releases](#releases).

`demo.sh` bounds its build and test with GNU `timeout`; macOS has none, so
install Homebrew `coreutils` (it provides `gtimeout`, which the script also
accepts).

To publish a Native AOT apphost by hand:

```bash
DOTNET="$(realpath "$(git rev-parse --path-format=absolute --git-common-dir)/../.tools/dotnet11/dotnet")"
export DOTNET_ROOT="$(dirname "$DOTNET")"
"$DOTNET" publish src/AgentTeamForge.Host/AgentTeamForge.Host.csproj \
  -c Release -r linux-x64 --self-contained true -p:PublishAot=true -o artifacts/dev
```

### Releases

A `vX.Y.Z` tag runs `.github/workflows/release.yml`. The version in the
package and in `atf --version` comes from the tag.
[Versions](AGENTS.md#versions) in AGENTS.md says which number a release gets.

- `scripts/release-build.sh` publishes Native AOT on the matching host
  (linux-x64 or osx-arm64, the bundles `install.sh` supports) and produces
  `atf-VERSION-<rid>.tar.gz`, debug symbols as a separate asset
  (`atf-VERSION-linux-x64.dbg`, `atf-VERSION-osx-arm64.dSYM.tar.gz`) and
  `SHA256SUMS` (`SHA256SUMS-osx-arm64` on macOS) covering all of them. It then
  runs the extracted binary and the published scenario smoke against it.
  `install.sh` uses only the bundle's checksum entry.
- A `windows-latest` job publishes `atf-VERSION-win-x64.zip` with
  `install.ps1`, `SHA256SUMS-win-x64` and separate debug symbols. Windows AOT
  cannot be cross-compiled from Linux.
- Bundles contain the native executable and its native libraries (including
  SQLite); no .NET runtime is needed on the target. Linux builds on Ubuntu
  24.04 (glibc 2.39) and links only `libc`, `libm` and the loader.
- After the Linux job passes, the workflow publishes the GitHub release for
  the tag; the macOS and Windows tester assets attach when their jobs finish.
  A CI build is not platform validation (see
  [platform status](docs/platform-status.md)).
- `install.sh` installs payloads into
  `~/.local/share/agentteamforge/releases/VERSION` and links
  `~/.local/bin/atf`. Local test install:
  `sh install.sh --archive atf-VERSION-<rid>.tar.gz --checksum SHA256SUMS`.
- `install.ps1` installs Windows payloads under the user's
  `.local\share\agentteamforge` directory and adds its `bin` directory to the
  user PATH. The Windows installer and runtime still need platform validation.

### Load measurement (Linux, explicit)

The tests in `tests/AgentTeamForge.Tests/Load` measure the daemon against a
generated database of 400 MB. The normal test run does not run them. Each run
makes new state directories below `ATF_TEST_TMP_ROOT`, which must be on a real
disk, not on `tmpfs`. Do not run other builds or tests at the same time.

```bash
W="$HOME/.local/share/atf-load"; mkdir -p "$W/tmp" "$W/xdg"
dotnet build tests/AgentTeamForge.Tests -c Release
export ATF_TEST_TMP_ROOT="$W/tmp" XDG_CONFIG_HOME="$W/xdg"
export ATF_TEST_LOAD_DATABASE="$W/load-v41.db" ATF_TEST_LOAD_RESULTS="$W/results"
export ATF_TEST_OLD_BINARY=/path/to/atf-0.2.19
export ATF_HOST_BINARY=/path/to/atf-0.2.19   # first the old binary, then the new one
tests/AgentTeamForge.Tests/bin/Release/net11.0/AgentTeamForge.Tests \
  --explicit only --filter-class AgentTeamForge.Tests.Load.DaemonLoadMeasurement
```

The first run must use the 0.2.19 binary, because it creates the schema 41
database that all runs copy. `Upgrade_from_0_2_19` needs `ATF_HOST_BINARY` set
to the new build. To run one case, use `--filter-method` with its full name.

### Testing against a running daemon safely

Never run `atf setup` against your real home directory from a development
build. Use an isolated state directory instead:

```bash
atf init --state-dir /tmp/atf-dev          # --backends fake for a fake-only profile
atf start --state-dir /tmp/atf-dev
atf client submit --state-dir /tmp/atf-dev --backend claude --key k1 --instruction "..."
atf stop --state-dir /tmp/atf-dev
```

`atf setup` refuses to register a temporary or worktree binary or state path
without `--force`; only use `--force` with an isolated `HOME`. Keep runtime
databases, session state, credentials and raw evidence out of commits.

## Repository layout

```text
AgentTeamForge.slnx
src/
  AgentTeamForge.Host/       CLI, setup, MCP bridge, IPC, daemon lifecycle, web console
  AgentTeamForge.Business/   job logic, backends (Claude/Codex/Pi), terminals, wake
  AgentTeamForge.DAL/        SQLite schema, migrations, persistence
  AgentTeamForge.Tests/      unit and scenario tests
extensions/pi-wake/          Pi extension for native wake notices
skills/                      general method skills, installable as a Claude Code plugin
scripts/                     verify, demo and release scripts
install.sh                   release installer
docs/                        user docs, architecture, data model, ADRs
```

The dependency direction is **Host → Business → DAL**. Code is organized by
feature (vertical slices), not by technical layer: Business uses DAL directly,
with no repository ports or handler/validator/mapper chains. Add an interface
only when there is a real substitution. See [architecture](docs/architecture.md).

## Principles

The short version of [AGENTS.md](AGENTS.md):

- Keep it simple and ship working code; improve it afterwards.
- Linux first and complete. Don't block Linux on other platforms, and don't
  claim platform support that hasn't been tested on that platform.
- Agents run unattended with permissions bypassed by default; a job can ask for
  the `sandboxed` mode ([ADR 0013](docs/adr/0013-sandboxed-launch-mode.md)).
  Neither mode asks a human, except for destructive operator actions.
- Runtime code and tests are C#/.NET; small shell glue is fine. Other languages
  need owner approval.
- A few focused tests on critical behavior (job state, durability,
  cancellation, permissions). No tests that assert on prose or formatting.
- Documentation is in English.

## How changes are made

Most work is done by agent teams coordinated with AgentTeamForge itself (and
its predecessor, win-agent-teams):

- A Claude Code orchestrator splits work into small slices and does no
  hands-on work.
- **Planning and research:** Pi at tier `max`. A short slice list is enough;
  only risky changes (data loss, security) get a one-round plan review.
- **Implementation:** Claude Code (Opus), one fresh worker per slice on its own
  branch and git worktree, test-first where it matters.
- **Review:** one review per slice by Codex at tier `high`, focused on real
  bugs. Codex does not write code; Claude does not review its own code.
- **Integration:** a Codex integrator merges reviewed slices and runs the full
  build and tests. It may fix mechanical conflicts; semantic fixes go back to a
  writer. Conflicts are never resolved by dropping tests.

Human contributors follow the same shape: a branch per change, `verify.sh`
green, and for runtime changes, one run of the published binary before merge.
Report failures honestly.

## Licence of contributions

When you open a pull request, you agree that:

- your contribution is licensed under the licence of this repository,
  FSL-1.1-MIT (see [LICENSE](LICENSE));
- you have the right to submit it under that licence.

This is the "inbound=outbound" rule in
[GitHub's Terms of Service](https://docs.github.com/en/site-policy/github-terms/github-terms-of-service#6-contributions-under-repository-license).
You do not have to sign a separate document or add a sign-off line.

When a redistributed package changes, update
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

## Documentation map

| Document | Contents |
| --- | --- |
| [AGENTS.md](AGENTS.md) | Contributor and agent instructions (authoritative). |
| [Install](docs/install.md) | Install, upgrade, uninstall, login autostart. |
| [Usage](docs/usage.md) | Setup, MCP tools, CLI, wake, external members, state and pruning. |
| [Launch modes](docs/terminal-modes.md) | Interactive vs headless; Herdr, Windows Terminal, macOS. |
| [Skills](skills/README.md) | General method skills: phases, order and install. |
| [Web console](docs/web-console.md) | Operator console, model tiers, security. |
| [Migrating from win-agent-teams](docs/migrating-from-win-agent-teams.md) | Tool-by-tool mapping and parity gaps. |
| [PRFactory connector](docs/prfactory-connector.md) | Opt-in connector to PRFactory. |
| [Architecture](docs/architecture.md) | Processes, projects, job lifecycle, crash guarantees, backends, wake. |
| [Data model](docs/data-model.md) | SQLite schema and transaction rules. |
| [ADRs](docs/adr/README.md) | Architecture decisions, including dropped scope. |
| [Platform status](docs/platform-status.md) | What is tested on Linux, Windows and macOS. |

Older plans, spikes, reviews and reports were removed from the tree; git
history keeps them.
