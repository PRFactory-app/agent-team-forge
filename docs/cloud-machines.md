# Run ATF on a cloud machine

This page shows how to run ATF on a rented Linux machine that does PRFactory work. It applies to each service that
rents machines. For the full reference, see [install](install.md), [usage](usage.md) and the
[PRFactory connector](prfactory-connector.md).

## What the machine must have

- Linux x64 with glibc. ATF is tested on Ubuntu 24.04. Linux arm64 and musl are not supported.
- ATF 0.2.24 or newer. `atf drain` starts in 0.2.23, and the connection check of the script starts in 0.2.24. The script
  below installs the latest stable release.
- Outgoing HTTPS to PRFactory, to the Git host, to the release downloads and to the agent vendor. No incoming
  connection is necessary.
- `curl`, `tar`, CA certificates and Git.
- Git access to the repositories. Git must read and push them without a question. Set `user.name` and `user.email`.
  If you use SSH, put the host key in `known_hosts`.
- An agent CLI (Claude Code, Codex or Pi) that is signed in for the same user. Sign in with your own account or key,
  and obey the terms of the vendor. `atf doctor` does not check this sign-in.
- Disk that stays between stops for the full home directory of the user. It holds the ATF state directory, the
  repositories and the agent sessions.
- A user that is not `root`. Run the agents, ATF and the script as this user.
- cgroup v2 in which this user owns the cgroup of the daemon. A systemd user service has this. A container without
  systemd needs a writable cgroup v2. Without it ATF starts no agent.

If the machine uses systemd, run this command one time. Without it, systemd can stop the daemon when your last login
session ends.

```sh
sudo loginctl enable-linger "$USER"
```

### Optional: sandboxed mode

Sandboxed mode is optional. It needs `bubblewrap`, `socat` (for Claude Code) and unprivileged user namespaces. If
they are not available, sandboxed work runs with full access. ATF reports this change:

- in `atf doctor`
- in the daemon log, on the `sandbox self-test:` lines
- in `get_job`, in `effective_safety_mode` and `safety_downgrade_reason`
- in the web console
- to PRFactory, when ATF accepts the work

## Set up the machine

### Get two values first

- **The repository IDs.** In PRFactory, open Settings, Connections. The guide to connect a worker makes the full
  `atf prfactory connect` command. Each `--repo` value in it has an ID.
- **The worker token.** Make the secret store of your service write the token to a file that only the user can read.
  The script uses `/run/secrets/prfactory-worker-token`.

Do not put the token in the script, in a command argument or in an exported variable. Other users of the machine can
read the arguments of a process. The daemon keeps the environment of `atf start`, and each agent gets that
environment. The script gives the file to `atf prfactory connect` on stdin.

### Run the script

Save this script as `atf-machine.sh`. Change the values at the top. Then run `sh atf-machine.sh`. The script asks no
question, and it stops at the first failure with an error on the terminal.

```sh
#!/bin/sh
set -eu

# Values to change.
PRFACTORY_URL=https://app.prfactory.dev
TOKEN_FILE=/run/secrets/prfactory-worker-token
REPO_ID=00000000-0000-0000-0000-000000000000
REPO_URL=https://git.example.com/team/project.git
REPO_DIR=$HOME/repos/project

fail() { echo "error: $*" >&2; exit 1; }
export PATH="$HOME/.local/bin:$PATH"
# Git and SSH fail instead of asking a question.
export GIT_TERMINAL_PROMPT=0 GIT_SSH_COMMAND='ssh -o BatchMode=yes'
[ "$(id -u)" -ne 0 ] || fail 'run this script as the user that runs the agents, not as root'

# Part 1: these steps can be in a machine image.
command -v claude >/dev/null || command -v codex >/dev/null || command -v pi >/dev/null \
  || fail 'install an agent CLI first'
installer=$(mktemp)
curl -fsSL -o "$installer" https://github.com/PRFactory-app/agent-team-forge/releases/latest/download/install.sh
sh "$installer"
rm -f "$installer"
atf setup --mode headless </dev/null
atf doctor
[ -d "$REPO_DIR/.git" ] || git clone "$REPO_URL" "$REPO_DIR"
[ "${1:-}" != image ] || { echo 'The image part is complete.'; exit 0; }

# Part 2: these steps come after the copy.
git config --global user.email >/dev/null || fail 'set user.name and user.email in git'
git -C "$REPO_DIR" ls-remote origin HEAD >/dev/null
[ -r "$TOKEN_FILE" ] || fail "cannot read $TOKEN_FILE"
atf stop
atf prfactory connect --url "$PRFACTORY_URL" --repo "$REPO_ID=$REPO_DIR" <"$TOKEN_FILE"
atf start
atf prfactory status --wait-seconds 120 >/dev/null || fail 'the machine is not online in PRFactory'
echo 'The machine is online in PRFactory.'
```

For more repositories, repeat the clone step and the `--repo` option. If the command from PRFactory has
`--token-scope tenant-wide`, add this option to the `atf prfactory connect` command in the script.

CAUTION: Do not run the script again while work runs. The script stops the daemon. Run `atf drain` first.

`atf prfactory status` shows the connection state. It ends with exit code 0 only if PRFactory accepted this machine
recently. If not, it writes the reason to stderr, for example a rejected token or a server that does not answer. For the
details, see [Check the connection](prfactory-connector.md#check-the-connection).

If the machine must also open GitHub pull requests, sign in with `gh`. Then add `--github-user` to the
`atf prfactory connect` command. This is not necessary to get the machine online.

## Make a machine image

1. Set up a machine with the items in the requirements. Do not connect it to PRFactory.
2. Run `sh atf-machine.sh image`. This command runs only part 1 of the script.
3. Make sure that the image has none of the items with "No" in the table below.
4. Make the image.

Then do these steps on each copy:

1. Sign in to the agent CLI.
2. Supply the git credentials and the token file.
3. Run `sh atf-machine.sh`. The script connects the copy to PRFactory.

| Item | In the image | Reason |
|---|---|---|
| Packages, agent CLIs, ATF, result of `atf setup` | Yes | They have no account data. Use the same user name and home directory on each copy, because the registrations have full paths. |
| Repositories | Yes, without credentials in the remote URL | A person who can read the image can read the URL. |
| ATF state directory | Only if the machine was never connected and the daemon is stopped | After a connection, it has the identity and the token. All copies are then one machine in PRFactory. To stop the daemon, run `atf stop`. |
| Agent sign-in | No | Each person who can read the image can read it, and all copies share it. |
| Git credentials | No | Same reason. If the clone needs them, remove them before you make the image. |
| PRFactory connection and token | No | Same reason. Each copy must also get its own identity. |

The connection comes after the copy. A copy of a connected machine has the same identity and the same token.
`atf prfactory disconnect` keeps the identity, so it does not make a connected machine correct for an image.

All copies of one image share the local key of the ATF state directory (`operator.key`). PRFactory does not use this
key. If this is not acceptable, delete the state directory before you make the image.

## Stop and start

### Stop

Run `atf drain` before you stop the machine. This script stops the machine only if no work is left:

```sh
if atf drain --timeout-seconds 600; then
  sudo systemctl poweroff
else
  echo 'Work is left on this machine. The machine stays on.' >&2
  exit 1
fi
```

If your service has its own stop command, use it instead of `sudo systemctl poweroff`. A script without a terminal
cannot type a `sudo` password.

If the exit code is 1, `atf drain` writes each ticket or job that is left, with its reason, to stderr. The intake is
then off, and the daemon can be stopped. Correct the cause and drain again, or run `atf start` to continue the work.

The time limit plus 5 minutes (for the handover and the daemon stop) must be shorter than the time that the service
gives. For example, if the service gives 15 minutes, use less than 600 seconds. The example above thus needs more
than 15 minutes.

If the service gives 5 minutes or less, no time limit is safe. Run the drain before you ask the service to stop the
machine. `--timeout-seconds 0` starts the handover at once, but the handover can also take 5 minutes.

For all options and exit codes, see [Prepare a machine for a stop](usage.md#prepare-a-machine-for-a-stop).

### Start

After the machine starts again, run this command as the same user:

```sh
atf start
```

The machine then takes PRFactory work again. Login autostart alone does not do this. It starts the daemon, but the
intake stays off after a drain.

If `atf` is not in your `PATH`, use `~/.local/bin/atf`.

## If a machine disappears without a drain

**The same disk comes back.** Run `atf start`. ATF keeps the accepted work and starts the queued jobs. It continues
an interrupted PRFactory agent one time from its saved session. It does not repeat an interrupted local job.

PRFactory does not give the work of an offline machine to another machine at once. By default, after more than
60 minutes, a ticket with an automatic pin and a published WIP commit goes to another machine. A ticket that a person
pinned waits.

**The disk is gone.** You lose the commits that ATF did not publish, the uncommitted files, the local jobs, the logs
and the machine identity.

If a step ran on the lost machine, it does not fail by itself soon. After 60 minutes, PRFactory moves it only if the
ticket has an automatic pin and a current published WIP commit. Do not use `Release from <machine>` on a step that
still runs, because that machine must answer. Do these steps on the ticket page in PRFactory:

1. If the step still runs on the lost machine, select `Cancel team`, and confirm with `Cancel team`. Do this in less
   than 7 days, because PRFactory refuses it later.
2. After a cancel, select `Retry`. The pin stays.
3. If the ticket waits for the lost machine, select `Release from <machine>`. Write a reason in `Why`. Select
   `Push and release`. If PRFactory refuses, select the check box and then `Release anyway`.
4. If a person pinned the ticket, select `Unpin (any machine)` instead of step 3.

A step that did not start needs only step 3 or 4. With an automatic pin and no unpublished commits, PRFactory also
releases it after 60 minutes.

CAUTION: Do not revoke a token that another machine uses, because that machine stops its PRFactory work. Under
Connections, Workers, revoke the token of the lost machine.

A new machine with a new connection is a new machine in PRFactory. Pins stay on the lost machine.

## Limits

`atf drain` cannot hand over this work:

- conflict resolution and conflict review work, and a publish retry
- work with more than one repository
- read-only work, and each step that publishes no branch
- work from a PRFactory server that does not support `base-wip-v1`
- a ticket without a Git workspace
- a ticket with an open external member
- a ticket with a message that did not reach the agent
- local jobs; ATF stops them

A handover also fails on a merge conflict, a nested repository, a stopped turn without a saved session, or unfinished
work of a nested ATF job. Such a ticket stays on the machine.

WARNING: Add each file that contains a secret to `.gitignore` before you drain. The handover pushes all untracked
files that Git does not ignore, so a secret in such a file goes to the remote.

Without `--timeout-seconds`, ATF hands nothing over and waits without a time limit.

`atf drain` is tested on Linux only.
