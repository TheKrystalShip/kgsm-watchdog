# kgsm-watchdog

The resident **KGSM supervisor daemon**: it owns the `kgsm.slice` cgroup, spawns native
game-server instances *into* per-instance cgroups, and supervises them with
crash detection + restart. The CLI, the API and the Discord bot are thin clients that issue
lifecycle commands over a unix socket — so KGSM can manage standalone (non-systemd) servers
headlessly, with **zero per-operation privilege escalation**.

It deliberately breaks KGSM's historical "stateless / no warm process" rule, eyes-open, because
the daemon **is** the watchdog the project always wanted. See [`PLAN.md`](PLAN.md) for the full
rationale and capabilities, and `../kgsm/docs/specs/cgroup-supervision-plan.md` for the
cgroup foundation (in the `kgsm` repo).

> **Supervision.** Spawn/stop a native instance into its
> cgroup over the control socket, and **supervise it**: a 1 Hz crash watcher detects cgroup
> `populated`→0 while desired-running and restarts with **exponential backoff + give-up** (consecutive
> failures since last stability ≥ maxRetries → `phase=failed`). Restart policy is configurable —
> **`always`** by default (any exit restarts; only a deliberate `stop` keeps it down), or `on-failure`
> (leave clean code-0 exits stopped).
>
> **Clients.** The `TheKrystalShip.KGSM.Watchdog.Client` package ships a typed
> `IWatchdogClient`; `kgsm start|stop|restart|is-active` (native standalone) auto-routes to the daemon
> when present (falling back to direct spawn when absent); and the Discord bot's read-only `/supervision`
> command surfaces the daemon's supervision state, while its start/stop/restart route to the daemon
> transparently through the engine.
>
> **Boot persistence.** The replacement for systemd's
> `systemctl enable` + `WantedBy=`. The
> enabled-for-boot set is persisted to disk (`Watchdog__StateFile`, default under the KGSM user's
> data dir) — written by `enable`/`disable` (independent of runtime `start`/`stop`) — and **restored on
> daemon startup**: an instance whose cgroup is still
> live (survived a *daemon* restart) is **re-adopted** without a respawn; one whose cgroup is empty (a
> *host reboot*) is **spawned fresh**. So a reboot brings every previously-running native instance back
> up, with no systemd unit involved. `deploy/validate-increment4.sh` exercises persist → adopt → respawn →
> prune across real daemon restarts against a live game server.

## Architecture (sibling of kgsm-monitor)

- **.NET 10, Native AOT** — same shape as `kgsm-monitor`: `WebApplication.CreateSlimBuilder` →
  Kestrel `ListenUnixSocket`, reflection-free source-gen JSON, `FromEnvironment()` options.
- **The daemon ACTS; the monitor MEASURES.** It *writes* cgroup v2 files (`CgroupManager`, a C#
  port of `kgsm/core/cgroup.sh`) where the monitor only reads them.
- **The engine core is the only path to KGSM** (`PackageReference TheKrystalShip.KGSM.Engine`). Used to
  *read* instance config and the resolved launch arguments, in-process; never to start/stop (the
  binary's unsupervised path spawns detached — what this daemon replaces).
- **Spawn = self-move launcher.** A `/bin/sh -c` launcher does `echo $$ > <inst>/cgroup.procs`
  before `exec`, so the game and every child it forks are born inside the instance cgroup —
  nothing escapes `cgroup.events` liveness or `cgroup.kill` teardown. The daemon holds the FIFO
  open itself (no `tail` keepalive process).

## Build / test

```bash
dotnet build kgsm-watchdog.slnx
dotnet test  kgsm-watchdog.slnx
dotnet publish src/Watchdog/Watchdog.csproj -c Release -r linux-x64   # expect 0 ILC warnings
```

## Run

The daemon runs under **systemd cgroup delegation** — as the KGSM user, no root, no privilege
drop. systemd places it in `kgsm.slice` (`Delegate=yes`) and hands it the
`kgsm.slice/kgsm-watchdog.service` subtree; the daemon discovers that base from
`/proc/self/cgroup` and creates per-instance cgroups under it. Use the deploy script (below) —
it installs the unit and starts the service. (Running the binary by hand outside a delegated
cgroup reports `/health` 503 with the reason.)

Control plane (HTTP/1.1 over the unix socket — `curl --unix-socket`):

```bash
S=/run/kgsm-watchdog/control.sock
curl --unix-socket $S http://x/health    # readiness: 200 ready / 503 + reason (/ready = deprecated alias)
curl --unix-socket $S -X POST http://x/start/my-server   # 200 started / 507 no room / 409 failed
curl --unix-socket $S -X POST 'http://x/start/my-server?force=true'   # start it despite the capacity check
curl --unix-socket $S http://x/status/my-server
curl --unix-socket $S http://x/list
curl --unix-socket $S http://x/memory-gate   # the admission gate's settings: {"enabled":true,"headroomMb":1024}
curl --unix-socket $S -X POST http://x/stop/my-server
curl --unix-socket $S -X POST 'http://x/maintenance/begin/my-server?actor=system:scheduler&origin=system'  # park it
curl --unix-socket $S -X POST 'http://x/maintenance/end/my-server?actor=system:scheduler&origin=system'    # and release it
```

A **park** is the transition a leaf runs disruptive work behind — an update, or a backup that needs a
stopped server. It drains the instance the way a stop does, but leaves desired-state `running`: the
failure streak and the give-up latch come out of the park as they went in, crash-restart is suppressed
by the phase rather than switched off, and `/status` reports the phase as `maintenance`. The work
happens between the two calls, outside the daemon, so nothing waits inside the supervisor's gate.

Nothing a leaf does can strand a server: `Watchdog__MaintenanceMaxMinutes` releases a park nothing
else releases, and a park that predates this daemon's own start is released at boot.

`start` and `restart` answer **`507`** when the node has no room for the instance, and `409` for
anything else that went wrong — a refusal is not a failure, so a caller can stop retrying one and
stop reporting it as a fault in the server. The body carries the same answer as `refusal:"no_room"`.

`start` and `restart` also refuse an instance an instance transfer holds stopped (the engine's transfer lock
file in the instance's working directory): `409` with `refusal:"instance_locked"`. The lock is read on every
call, and a restart of a locked instance stops nothing.

`?force=true` on **`start`** carries a person's override of that check and is the only way past it:
autostart, crash-restart and `restart` take the verdict as final, because nobody is at a terminal to
judge that a declared figure is wrong. A forced start still reserves what it declared, so the next
instance is judged against what it is about to take.

The watchdog supervises **native standalone** instances only; it no-ops on systemd/container
instances (those are owned by systemd / Docker).

## Deploy

systemd-only, one unit ([`deploy/kgsm-watchdog.service`](deploy/)): `User=`/`Group=` (the KGSM
user, templated by `deploy.sh`), `Slice=kgsm.slice`, `Delegate=yes`. Configuration is shared via
[`kgsm-watchdog.env.example`](deploy/kgsm-watchdog.env.example).

```bash
./deploy/setup.sh            # ONCE per host. Asks for sudo. Idempotent, re-runnable.
./deploy/deploy.sh           # hot-swap if running (zero-downtime re-exec), else cold install
./deploy/deploy.sh --cold    # force stop → install → start
```

`setup.sh` provisions the host: `/opt/kgsm-watchdog` chowned to you, the real unit installed into
user-owned `/etc/kgsm-watchdog/systemd/` with `/etc/systemd/system/kgsm-watchdog.service` symlinked
to it, a polkit rule scoped to this project's units, the unit enabled — then it verifies the grant
with the same unprivileged `systemctl` calls the deploy will make.

`deploy.sh` then needs **no privilege and asks nothing**: installing a binary and refreshing a unit
are plain file writes into directories you own, and the `systemctl` verbs (including the hot-swap
`reload`) go through the polkit grant. On an unprovisioned host it stops before building and tells
you to run `setup.sh`.

systemd creates `kgsm.slice` + the delegated `kgsm.slice/kgsm-watchdog.service` subtree, enables
the controllers, and chowns the subtree to the user — so per-instance cgroups (and their
`memory`/`pids`/`io` controllers) live below the service cgroup and **survive `daemon-reload`**.
(Children must NOT sit as siblings under `kgsm.slice`: systemd reconciles a slice's own
`subtree_control` and would strip their controllers; see PLAN section 4.)

**Fully rootless, enforced.** The daemon and every game it spawns run as the unprivileged
`User=` with **zero capabilities** — no root step, no privilege drop (systemd's `User=` runs
it directly; the delegated subtree is owner-writable, needing no privilege). The unit locks
this in with `NoNewPrivileges=yes` + `CapabilityBoundingSet=` (empty). It also sets
`KillMode=process` so games (which live under the service cgroup) **survive a daemon
stop/restart** and are re-adopted, rather than being killed with the daemon. Stop a *game*
with `kgsm stop <instance>` — stopping the daemon leaves games running. (One caveat: a daemon
*cold* restart/crash re-charges a surviving game's memory metric from zero until it next
restarts; hot-swap deploys and host reboots are unaffected — see PLAN §4.)

## Clients

C# consumers reach the daemon through the typed `IWatchdogClient` of the
`TheKrystalShip.KGSM.Watchdog.Client` package (`src/Watchdog.Client`), registered with
`AddKgsmWatchdogClient(socketPath)`: every control verb, the console, player presence, port forwards and the
memory gate's settings over the control socket, source-gen JSON, AOT-safe. The package holds the control
surface's wire types, which the daemon shares, and `WatchdogClient`, which reads every answer from the body. On the bash side, `kgsm instance start|stop` for **native** instances
routes to the daemon when its socket is present and `/health` is 200, and starts the instance through its
own script, unsupervised, when it is absent.

## Configuration

All configuration is via environment variables (idiomatic for a systemd/init daemon — set them in
the unit's `Environment=` / `EnvironmentFile=`). **The compiled binary is self-documenting** — it
prints the full list with live defaults, so config is never invisible to an operator:

```bash
kgsm-watchdog --help
```

`kgsm-watchdog.settings.json`, installed beside the binary, is the source of truth: every knob is
declared there with its default, under the `Watchdog` section. An environment variable overrides one
key of it, spelling the path with `__` — set them in the unit's `Environment=` / `EnvironmentFile=`.
A variable naming a key the file does not declare binds to nothing and is logged as a probable typo
at startup. Only **`Watchdog__KgsmPath` is required**; everything else has a working default.

| Key | Variable | Default | Meaning |
|---|---|---|---|
| `KgsmPath` | `Watchdog__KgsmPath` | *(required)* | absolute path to the `kgsm` binary (its install root locates the blueprints and settings the spawn config is read with) |
| `EnableMemoryGate` | `Watchdog__EnableMemoryGate` | `true` | refuse a start the node has no memory for; `false` admits every start |
| `MemoryGateHeadroomMb` | `Watchdog__MemoryGateHeadroomMb` | `1024` | memory a start must leave free, MB |
| `SocketPath` | `Watchdog__SocketPath` | `/run/kgsm-watchdog/control.sock` | control unix-domain socket path |
| `SocketMode` | `Watchdog__SocketMode` | `660` | octal perms applied to the control socket |
| `CgroupMountPoint` | `Watchdog__CgroupMountPoint` | `/sys/fs/cgroup` | cgroup v2 mount point |
| `CgroupBaseName` | `Watchdog__CgroupBaseName` | `kgsm.slice` | fallback base only; the real base is discovered from `/proc/self/cgroup` under delegation (= `kgsm.slice/kgsm-watchdog.service`) |
| `CgroupControllers` | `Watchdog__CgroupControllers` | `cpu memory io pids` | controllers enabled on the base subtree |
| `SupervisorLeaf` | `Watchdog__SupervisorLeaf` | `supervisor` | leaf cgroup the daemon itself lives in (under the delegated base) |
| `PollIntervalMs` | `Watchdog__PollIntervalMs` | `1000` | how often each instance's `cgroup.events` is polled |
| `RestartPolicy` | `Watchdog__RestartPolicy` | `always` | `always` = restart any exit; `on-failure` = leave clean code-0 exits stopped |
| `RestartBaseDelayMs` | `Watchdog__RestartBaseDelayMs` | `1000` | first-restart delay; doubles each consecutive failure |
| `RestartMaxDelayMs` | `Watchdog__RestartMaxDelayMs` | `60000` | ceiling on the exponential delay |
| `RestartMaxRetries` | `Watchdog__RestartMaxRetries` | `5` | consecutive failures before giving up (`phase=failed`) |
| `RestartStabilitySeconds` | `Watchdog__RestartStabilitySeconds` | `300` | uptime after which the failure streak resets |
| `RestartGraceSeconds` | `Watchdog__RestartGraceSeconds` | `10` | post-spawn window where crash-detection is suppressed |
| `MaintenanceMaxMinutes` | `Watchdog__MaintenanceMaxMinutes` | `60` | how long a park may last before the daemon respawns the instance itself |
| `StateFile` | `Watchdog__StateFile` | *(`~/.local/share/kgsm-watchdog/desired-state.json`)* | boot-autostart (enabled) set persisted here + restored on boot (replaces systemd `enable`/`WantedBy`) |
| `InstancesDir` | `Watchdog__InstancesDir` | *(`~/.local/share/kgsm/instances`)* | kgsm instances dir watched for container event channels |
| `PlayerPresencePollMs` | `Watchdog__PlayerPresencePollMs` | `1000` | how often presence channels are scanned and tailed |
| `ContainerLifecyclePollMs` | `Watchdog__ContainerLifecyclePollMs` | `1000` | how often `events/lifecycle.ndjson` channels are scanned and tailed |
| `ConsolePollMs` | `Watchdog__ConsolePollMs` | `250` | how often `/console/{instance}/follow` polls the log for new lines |

A cadence below its floor is raised to the floor rather than reverting to the default, so a value
that is too small runs at the nearest legal one instead of silently at something nobody named.

A manual `start` clears a `failed` instance's give-up latch. A deliberate `stop` is never restarted.

> **Restart policy.** Default **`always`**: any exit while the instance is desired-running is
> restarted — the only way to keep a server down is to `stop` it through the watchdog. This suits game
> servers, whose exit codes are an unreliable crash signal (many exit **0** even on a fatal error).
> Set `Watchdog__RestartPolicy=on-failure` for systemd-style semantics, where a clean code-0 exit
> is treated as an intentional shutdown and left stopped (only non-zero / signal exits restart) — but
> note that then a server crashing with exit 0 will *not* come back.

## Boot persistence (desired-state file)

The daemon records which instances are *enabled for boot auto-start* in a small JSON file
(`Watchdog__StateFile`, default `~/.local/share/kgsm-watchdog/desired-state.json`) and restores
them on startup — the in-house replacement for `systemctl enable` / `WantedBy=`. On boot each listed
instance is **re-adopted** if its cgroup is still live (a *daemon* restart) or **spawned fresh** if not
(a *host reboot*).

This is the **boot** axis, independent of the runtime start/stop axis (systemctl-style): `enable`/
`disable` control what comes back after a reboot; `start`/`stop` control what runs right now. A
started-but-not-enabled instance will **not** survive a reboot; an enabled-but-stopped one **will**.

A version-controlled reference of the exact format ships as
[`deploy/desired-state.example.json`](deploy/desired-state.example.json):

```json
{
  "version": 1,
  "desiredRunning": [
    "7dtd",
    "factorio"
  ]
}
```

| Field | Meaning |
|---|---|
| `version` | on-disk schema version (currently `1`), carried for forward-compatible migration |
| `desiredRunning` | the instance names to auto-start on boot — **intent only**; each one's spawn config is re-read fresh from the engine core on restore, so there is no stale-spec drift |

**The daemon owns this file** — it adds a name on `enable` and removes it on `disable`, so you normally
never edit it by hand; `disable` an instance through the watchdog to drop it from auto-start (`stop`
leaves it enabled). Writes are atomic (temp + rename), and a missing or corrupt file degrades to
"nothing to restore" rather than wedging boot. To pre-seed auto-start before the daemon's first run, drop a file in this shape at the
configured path (keys are case-sensitive `camelCase`, and JSON comments are **not** permitted — a file
the parser rejects is treated as empty).

## License

GNU General Public License v3.0 or later. See [LICENSE](LICENSE).
