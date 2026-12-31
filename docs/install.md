# Install and startup

After a release is published, install the latest Linux x64 release (tested glibc
distributions) or macOS arm64 / Intel x64 release bundle with:

```sh
curl -fsSL https://github.com/PRFactory-app/agent-team-forge/releases/latest/download/install.sh | sh
"$HOME/.local/bin/atf" setup
```

To pin a release:

```sh
curl -fsSLO https://github.com/PRFactory-app/agent-team-forge/releases/download/v0.0.1/install.sh
sh install.sh --version 0.0.1
```

For Windows x64, run this in Windows PowerShell 5.1 or newer
without administrator rights:

```powershell
irm https://github.com/PRFactory-app/agent-team-forge/releases/latest/download/install.ps1 | iex
atf setup --mode wt
```

If `atf` is not found, open a new terminal after installation. The Windows
installer adds `%USERPROFILE%\.local\share\agentteamforge\bin` to your user
PATH. It keeps state in `%USERPROFILE%\.local\state\agentteamforge`. To pin a
release, download its `install.ps1` asset and run
`powershell -ExecutionPolicy Bypass -File .\install.ps1 -Version 0.0.1`.
Rerun the one-liner to upgrade. Interactive agents keep running across an
upgrade; see [Upgrade and uninstall](#upgrade-and-uninstall) for headless jobs.
If Defender ASR blocks `atf.exe`, the installer reports the exact blocked path.
Allow the install folder `%USERPROFILE%\.local\share\agentteamforge\` in Windows
Security and rerun; this covers staging, releases, and bin. Smart App Control
has no path allow: it must be off or the binary signed. Retrying alone will not
fix a Smart App Control block.
Windows arm64 is recognized by the installer but requires a matching
`win-arm64` release archive; none is published by the current workflow.

The installer downloads the archive and its checksum from the same tag. This
detects transfer corruption; it is not an independent publisher signature, and
the downloaded installer is trusted before archive verification.

The macOS binary is ad-hoc signed, not notarized. An archive downloaded with a
browser carries the `com.apple.quarantine` attribute, which `tar` copies onto
every extracted file, and Gatekeeper then refuses to open `atf`. `install.sh
--archive` clears that attribute from the files it extracts after the checksum
matches; `curl` downloads are not quarantined. If you unpack an archive by hand,
run `xattr -dr com.apple.quarantine` on the extracted directory before starting
`atf`.

Install and log in to whichever backend CLIs you use: Claude Code, Codex, or Pi.
On Linux, the first interactive setup asks you to choose Herdr for visible agent
windows or headless for background agents. If Herdr cannot run, setup explains
why and recommends headless; it never switches modes silently. For unattended
setup, pass `--mode headless` or `--mode herdr` explicitly. Setup registers each
installed client, including Pi's MCP adapter and wake extension (Pi adapter
installation needs network). On all platforms, including Windows, it sets
Claude's `crossSessionInbound` to `accept`
while preserving other settings. A failed client registration is reported with the
manual command; setup still completes (`atf setup --check` verifies). Reload
installed clients afterward. Run
`"$HOME/.local/bin/atf" doctor` to check the result. The daemon starts on first
use; `atf start` is optional.
For a rented Linux machine, see [Run ATF on a cloud machine](cloud-machines.md).

The Unix installer does not edit your shell startup files. The absolute command above
works even when `~/.local/bin` is absent from PATH. To use `atf` directly, add
`export PATH="$HOME/.local/bin:$PATH"` to `~/.bashrc` (Bash) or `~/.zshrc`
(Zsh), then open a new shell.
If you intentionally test a temporary binary or state directory, setup requires
`--force` before writing global MCP registrations. For isolated daemon testing,
use `atf start --state-dir DIR` or `atf mcp --state-dir DIR` instead.

Linux arm64 and musl are not supported. The macOS bundles are `osx-arm64` and
`osx-x64`, with checksum files `SHA256SUMS-osx-arm64` and `SHA256SUMS-osx-x64`.
macOS arm64 is tested; Intel x64 is tested on real Intel hardware as of v0.1.7
(tester confirmed v0.1.7-rc2). Windows had a passing v0.1.7 live smoke on Windows 11. See
[platform status](platform-status.md). See [usage](usage.md)
for use, and `"$HOME/.local/bin/atf" uninstall` for removal. See
[Upgrade and uninstall](#upgrade-and-uninstall).

Login autostart is optional and off by default. Run `atf setup --autostart`
to enable it, `atf setup --autostart=off` to remove it, and
`atf doctor` to see its status. Linux uses a systemd user unit; macOS uses a
LaunchAgent (`~/Library/LaunchAgents/com.agentteamforge.daemon.plist`). On macOS,
enabling also loads the agent with `launchctl bootstrap`, so launchd starts the
daemon right away (it exits at once if a daemon is already running), and
`--autostart=off` unloads it with `launchctl bootout`, which also stops a daemon
that launchd started. The launchd label is per user, not per HOME: setup only unloads, replaces
or kickstarts a loaded job that runs this binary on this state directory (or what this HOME's
plist registered), and refuses to enable over another installation's job. When the Linux unit is installed, lazy start uses `systemctl --user
start agentteamforge.service`; when the macOS LaunchAgent is loaded, it uses `launchctl kickstart`,
so the daemon runs under launchd rather than as a child of the client that needed it. Otherwise
lazy start launches the daemon directly (through `setsid` on Linux). A unit-started daemon gets systemd's user environment,
not your shell's; put provider keys or config variables agents need in
`~/.config/environment.d/`. Windows uses the current user's Run entry through a hidden
`wscript.exe` launcher in the state directory. The default state directory is
`~/.local/state/agentteamforge` on every OS (`%USERPROFILE%\.local\state\agentteamforge`
on Windows); it is deliberately not under `%LOCALAPPDATA%`, which Windows Terminal
tabs see through MSIX virtualization and cannot read. In mode `wt`, `atf start`
and `atf doctor` warn when the state directory is below `AppData\Local`. On Linux and macOS the daemon
socket `STATE/daemon.sock` may be at most 107 and 103 bytes respectively, so
`atf setup` and `atf init` refuse a longer state path before creating anything;
use a shorter `--state-dir`, HOME or `XDG_STATE_HOME`. A lazy Windows start does not
inherit the bridge's handles and writes to `daemon.log`. On Windows the daemon has
a hidden console that its helper processes (such as git) share, after a lazy start
and after autostart, so they open no terminal window. macOS startup still needs
validation on that machine, and so does a real sign-in on Windows. `atf start` and `atf stop`
are available for manual control.

## Upgrade and uninstall

Rerun the installer to upgrade. Rerunning the active version verifies its installed
files and makes no changes. Without `--version`, the installer never switches to
an older release: if the active version is a newer prerelease than the latest
release, it reports that and changes nothing. With `--version` or `--archive` it
switches to the named version, reactivating it in place when that version is
still installed, and says so when that is a downgrade.

An upgrade stops the running daemon; the next call from an agent client starts
the new one. Interactive agents in Herdr, Windows Terminal or kitty tabs keep
running: the new daemon checks each saved process and pane identity and resumes
observing the turn as `running`. A job whose agent is gone fails without
replaying its prompt, and one it cannot verify stays fenced until you read or
stop it ([ADR 0009](adr/0009-restart-quarantines-live-tuis.md)). Queued jobs
dispatch normally. A headless job that is running at the upgrade does not
survive it, so wait for headless jobs to finish first.

The upgrade preserves the profile, launch mode, state, and stable MCP
executable path; reload agent clients after an upgrade. If setup used a custom
`--state-dir`, pass the same directory to the installer. Back up the state
directory before an upgrade that changes the database schema: switching back
to an older binary does not roll back a migrated database. ATF has no restore
command; restore from a backup is a manual operation with the daemon stopped:
move `jobs.db`, `jobs.db-wal` and `jobs.db-shm` out of the state directory, copy
a `backups/jobs-*.db` file to `jobs.db`, `chmod 600` it, then `atf start`. The
daemon runs SQLite's `quick_check` on every start and refuses a damaged database
before reporting ready; `atf start` then prints the SQLite error, the available
backups and these steps.

### Upgrade from 0.3.1 or older on Windows

A daemon that already runs keeps the old behaviour, a terminal window for each
helper process, until it restarts. The installer stops the daemon of its state
directory. For a daemon with a different state directory, run
`atf stop --state-dir DIR` and then `atf start --state-dir DIR`. A new setup for
autostart is not necessary.

### Upgrade to schema 43

The first start of the new version adds one table to the database. It keeps all
data. CAUTION: Make a backup before the upgrade. An older version cannot open
the upgraded database, and there is no downgrade of the database.

### Upgrade from 0.2.19 or older (schema 42)

The first start of the new version adds three indexes to the database. It keeps
all data. CAUTION: Make a backup before the upgrade. 0.2.19 cannot open the
upgraded database, and there is no downgrade of the database.

1. Stop the daemon: `atf stop`.
2. Copy `jobs.db` out of the state directory. Copy `jobs.db-wal` and
   `jobs.db-shm` also, if they exist.
3. Upgrade.

To return to 0.2.19, you need a database backup from before the upgrade. Restore
it as described above.

Run `"$HOME/.local/bin/atf" uninstall` (or `atf uninstall` on Windows) to remove
the binaries, ATF-owned client registrations, Pi wake entry, and login
autostart. Shared Pi adapter packages, unrelated client settings, and state
remain. To remove the selected state as well, use `uninstall --purge`; use
`--state-dir DIR` for a custom state directory.
