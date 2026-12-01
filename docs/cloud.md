# narwhal remote deployment

Status: implemented for build, sign, publish, pull, reconcile, status, and rollback. No provider API, firewall, DNS, or provisioning code exists in this tree.

narwhal does one job: build reproducible images, verify them, sign a desired-state artifact, publish it to an OCI registry you control, and let a Linux host you already run pull and reconcile it. The host is a VM with rootless podman. The registry is yours. narwhal never creates, sizes, addresses, firewalls, or names the host, and it never calls a cloud provider API. Anything outside that job is either deferred (section 6) or exposed as a plug point (section 5).

---

## 1. Model and trust boundaries

One target is one host. A target id is derived from the tuple `(provider, region, arch, selector-hash)` and one host owns that id. There is no placement, scheduling, or replication. Multiple hosts behind one id would share one status document, which is not supported.

The operator owns the VM, its image, its users, its registry, and its credentials. narwhal ships an agent that runs as a systemd **user** service for the `narwhal` user and drives rootless podman. There is no inbound control port and no SSH from narwhal. The host pulls a signed desired-state artifact, reconciles locally, and pushes a signed status artifact back to the registry.

The host agent and the operator CLI use the same reconcile engine. Container state is read from podman, not from a local model.

### 1.1 Identity labels, not integrations

`provider`, `region`, `arch`, and `selector` in `[cloud.targets.<name>]` are identity labels. They are signed into the desired artifact, compared on the host, and used to derive the target id and registry repository paths. They are not integrations:

```text
target_id = "<provider>-<region>-<arch>-<first 8 lowercase hex of SHA-256(JCS(selector))>"
```

The id is lowercased and `_` is replaced with `-`. `provider` is validated as one of `aws`, `digitalocean`, or `gcp`, but no code in `src/` branches on it to call an API. It exists so artifacts cannot be replayed across differently named targets and so repository paths are stable. `arch` selects the build system (`amd64` to `x86_64-linux`, `arm64` to `aarch64-linux`).

### 1.2 Actors and assets

| Actor | Holds | Trust |
| --- | --- | --- |
| Operator or CI | Desired-state signing key, registry write credentials | Trusted to author state |
| Registry | Desired artifacts, signatures, images, status | Untrusted for integrity, trusted for availability |
| Host | Agent, pull credential for desired and images, status write credential, per-host status key | Compromisable, constrained by least privilege |
| Workload container | Application code, no agent credentials | Untrusted |

Ordered assets: the desired-state signing private key, integrity of the desired document and image digests, secret values delivered to workloads, host registry credentials, the per-host status signing key, workload availability, and status authenticity.

### 1.3 Threats and mitigations

| Threat | Mitigation |
| --- | --- |
| Registry tag overwrite | Payload and signature are separate layers. The agent verifies the signature over canonical bytes before parsing or pulling anything. |
| Replay of an old signed artifact | Persisted `highest_generation`. Lower generations are rejected. Rollback is published as a new generation. |
| Man-in-the-middle on registry traffic | TLS with system trust. The signature protects integrity even if a proxy terminates TLS. |
| Stolen host pull credential | Read-only on desired and image repositories, write-only on status. Status is signed by a per-host key the operator verifies. |
| Compromised host status key | Host attestation is out of scope. A host can sign arbitrary status for itself. |
| Secret leakage through the artifact | The schema carries secret references, not values. The agent redacts resolved values and configured patterns from status text and log tails. |
| Malicious image | Images are referenced by digest recorded in the signed artifact. Build provenance is out of scope. |
| Signing key compromise | Rotation with a replacement `trust` set, or out-of-band reprovisioning if the only key is compromised. |
| Registry-only status forgery | Status must verify against a per-host key registered in target configuration. A registry credential alone cannot forge it. |
| Lost `state.json`, journal, or artifact cache | Ordering is restored from the latest signed status. Trust material is not derived from status and is never silently regenerated. |

---

## 2. Desired-state artifact

### 2.1 Registry layout and addressing

Service images and the agent image live in `cloud.image_registry`. Desired-state and status artifacts live in `cloud.state_registry`, which defaults to `image_registry`. The operator-side default layout is:

```text
<image_registry>/<project>/<service>                    service image repositories
<image_registry>/<project>/narwhal                      agent image
<state_registry>/<project>/state/<target_id>/desired    desired-state OCI artifacts
<state_registry>/<project>/state/<target_id>/status     status OCI artifacts
```

`<project>` follows the manifest name rule `^[a-z0-9]([a-z0-9._-]{0,61}[a-z0-9])?$`. The `state/` path component keeps control artifacts out of the service namespace. A service named `state` therefore produces `<project>/state`, not the desired repository.

The host config may override the repository paths with `desired_repo` and `status_repo`. When `status_repo` is absent, the agent derives `<project>/state/<target_id>/status` from its configured target. The host does not derive `desired_repo` from `[cloud]`, so bootstrap must write the same path the operator publishes to.

Desired artifacts are OCI image manifests with two layers:

| Layer | Media type | Content |
| --- | --- | --- |
| payload | `application/vnd.narwhal.desired.v1+json` | Canonical JSON desired state |
| signature | `application/vnd.narwhal.signature.v1+json` | Signature envelope |

Manifest shape:

```json
{
  "schemaVersion": 2,
  "mediaType": "application/vnd.oci.image.manifest.v1+json",
  "artifactType": "application/vnd.narwhal.desired.v1+json",
  "config": {
    "mediaType": "application/vnd.oci.empty.v1+json",
    "digest": "sha256:44136fa355b3678a1146ad16f7e8649e94fb4fc21fe77e8310c060f61caaff8a",
    "size": 2
  },
  "layers": [
    { "mediaType": "application/vnd.narwhal.desired.v1+json", "digest": "sha256:<payload>", "size": 4812 },
    { "mediaType": "application/vnd.narwhal.signature.v1+json", "digest": "sha256:<signature>", "size": 231 }
  ],
  "annotations": {
    "org.opencontainers.image.created": "2026-11-30T18:30:00Z",
    "dev.narwhal.project": "shop",
    "dev.narwhal.generation": "42",
    "dev.narwhal.target": "aws-us-east-1-amd64-1a2b3c4d"
  }
}
```

Tags inside the target's desired repository:

- `g<generation>` is the generation tag. Payload identity is the manifest digest and payload digest, never the tag. A registry that rejects overwrites of generation tags gives compare-and-set semantics.
- `desired` is a mutable alias to the highest published generation. The agent may resolve it, but it records the manifest digest and never trusts the alias for ordering.
- A pinned deployment may use `desired@sha256:<manifest-digest>`. The host config does not expose a pin option today, so this is an operator-side or future mode.

The status artifact uses tag `latest`, an empty OCI config, and these layers:

| Layer | Media type |
| --- | --- |
| payload | `application/vnd.narwhal.status.v1+json` |
| signature | `application/vnd.narwhal.status-signature.v1+json` |

Status has a primary manifest with `artifactType` and, when a registry rejects that field, a fallback image config manifest. The desired publisher has no fallback: it always writes `artifactType` and treats a manifest rejection as a publish conflict (section 2.7).

### 2.2 Payload fields

The normative field list is `src/Narwhal/Cloud/DesiredSchema.cs` together with `src/Narwhal/Cloud/DesiredSemantics.cs`. This document does not restate the full schema. Top-level members are `schema`, `version`, `project`, `generation`, `created`, `previous`, `target`, `trust`, `images`, `services`, `deploy`, and `agent`. Unknown members are rejected.

Compact field notes:

| Field | Contract |
| --- | --- |
| `schema`, `version` | Discriminator pair, currently `narwhal.desired/v1` and `1`. An unknown pair is rejected before any other field is interpreted. |
| `project` | Manifest project name and registry path component. |
| `generation` | The only ordering signal, an integer from 1 to 9007199254740991. `created` is informational. |
| `previous` | Optional `{generation, digest, manifest_digest}` for the previous generation of the same target. The agent refetches and verifies it by tag. |
| `target.provider`, `target.region`, `target.arch`, `target.selector` | Signed identity. The host compares provider, region, arch, and every selector pair. Extra keys in the host selector are allowed. |
| `target.ingress` | Complete declared data-plane ingress set, signed. An empty array means none. Port 22 is rejected. No code applies these rules to a firewall. |
| `images` | Map keyed by `sha256:<hex>` digest, holding `repository`, `platform`, and `size`. `service.image` names a key. |
| `services.<name>` | Image digest, optional command, entrypoint, env, secrets, ports, volumes, health, depends_on, restart, user, workdir, stop_timeout. |
| `env` | Literal non-secret strings. Env and secret keys must be disjoint. |
| `secrets` | References `{source, id, version?, key?}`. The only source the agent resolves today is `file`. Other schema sources are rejected at resolve time. |
| `ports` | One to three colon-separated numeric parts and an optional `tcp`, `udp`, or `sctp` suffix. Each part is 1 to 65535. |
| `volumes` | Named volume or a bind under `/srv/narwhal/`. The agent never creates host directories. |
| `health` | Optional `{command, interval, timeout, retries, start_period?}`. Omission means no container health check. |
| `deploy` | Optional network and wait_seconds. |
| `agent` | Optional agent image upgrade block, which the engine implements but the operator deploy path does not emit. |
| `trust` | Optional replacement effective trust set. The operator deploy path omits it in v1. |

Semantic checks include: every service image exists in `images`, its platform is `linux/<target.arch>`, dependencies exist and are acyclic, ports and volumes parse, ingress sources are CIDRs, trust key ids match their public keys, and `generation > previous.generation`. These are enforced by `DesiredSemantics.Validate`.

### 2.3 Canonicalization and digest

The payload layer is the UTF-8 JSON Canonicalization Scheme form of the document:

- no insignificant whitespace
- object keys sorted by UTF-16 code units
- integers only, with no floating point or exponent notation
- JCS string escapes
- no Unicode normalization
- no duplicate keys at any depth, no trailing bytes

`payload_digest = "sha256:" + lowercase_hex(SHA-256(canonical_bytes))`. The payload layer descriptor must match the recomputed digest and byte length before signature verification.

### 2.4 Signing and the envelope

Signatures are detached Ed25519 over a domain-separated message:

```text
message = ASCII("narwhal.desired/v1\n") || canonical_payload_bytes
```

The signature layer is canonical JSON:

```json
{
  "schema": "narwhal.signature/v1",
  "payload_digest": "sha256:<payload>",
  "signatures": [
    {
      "alg": "ed25519",
      "key_id": "9f2c41d0a7b3e815",
      "sig": "base64url(64-byte signature)"
    }
  ]
}
```

`key_id` is the first 8 bytes of SHA-256 of the 32-byte public key, encoded as 16 lowercase hex characters. The envelope may carry several signatures for rotation. At least one must verify under an unexpired key in the effective trust set. Status uses the same envelope with domain `narwhal.status/v1\n` and a per-host key.

Private key files are PKCS#8 Ed25519 PEM with mode `0600`. `narwhal keys generate --out <path>` writes one and `narwhal keys export-public --key <path>` prints its public form. The operator CLI reads the private key from `[cloud].signing_key`.

### 2.5 Effective trust set and rotation

Boot pins are root-owned files under `trust_dir` (default `/etc/narwhal/trust`), named `<key_id>.pub`:

```text
narwhal-ed25519-v1 <base64(32-byte public key)>
not_after=2027-11-30T00:00:00Z
```

The agent validates the directory at startup: it must exist, contain at least one `.pub` file, each file name must be a key id, the key line must match the file name, and `not_after` must parse. An invalid directory is a configuration error.

The effective trust set is `/var/lib/narwhal/trust.json`, a non-empty JSON array of `{key_id, public_key, not_after?}`. It must exist. A missing or malformed file is `trust_set_invalid`, not a reason to reseed from boot pins. No subcommand in this tree creates it, so bootstrap must provision it out of band.

A payload may carry `trust`. After the payload verifies under the current set, the agent replaces `trust.json` atomically with the new set. A replacement that drops a key which verifies the artifact, or that introduces a key with no covering signature, is rejected. The operator deploy path currently passes `Trust: null`, so ordinary deploys never rotate trust.

Key rotation therefore requires a signer that can emit a dual-signed payload: old key and new key both present, `trust` containing both, then a later payload signed only by the new key. Revocation is the same mechanism with the removed key gone from `trust` and from the signatures. Removing the last verifying key, or rotating to an unrelated key, is rejected.

### 2.6 Generation ordering and rollback

The agent persists `highest_generation`, `highest_payload_digest`, `active_generation`, `blocked_generation`, and `blocked_agent_digest`. Ordering:

| Condition | Result |
| --- | --- |
| `generation == blocked_generation` | Rejected as `generation_blocked`, containers untouched. |
| `generation > highest_generation` | Accepted after signature, digest, schema, target, and previous checks. |
| `generation == highest_generation` and payload digest matches | Idempotent no-op. This supports a crash between accept and apply. |
| `generation == highest_generation` and payload digest differs | Rejected as `generation_conflict`. |
| `generation < highest_generation` | Rejected as `generation_replay`, even with a valid signature. |

After a health failure at generation N, `blocked_generation = N`. A higher generation is eligible. The agent also caches the last manifest digest it rejected for a signature, schema, or target failure and does not refetch that digest until the tag resolves elsewhere.

`narwhal deploy` allocates `generation + 1` from the signed `desired` artifact. If none exists it starts at 1. `--generation N` must be above the current signed generation, otherwise the command exits 5 and pushes nothing. The CLI never derives a generation from unsigned status.

`narwhal rollback` computes the new generation from the current desired artifact and the signed status active generation, takes the maximum, and adds one. Its default source is the active generation's payload. `--to-generation N` names an explicit source, which must be a verified artifact at `g<N>`. The new payload copies the source payload and rewrites only `generation`, `created`, and `previous`. The `desired` tag never moves backwards, because that would be a replay.

### 2.7 Atomic publishing

`g<generation>` is pushed before `desired`. Both tags are re-read and must resolve to the published digest.

Registries do not provide a portable conditional tag write. The publisher therefore relies on generation tags being immutable. If the registry rejects the generation-tag write:

- when the tag already resolves to our digest, the publish is an idempotent retry and continues
- otherwise the command fails with exit 5 (`generation_conflict`) and does not report success

Without an immutable-tag policy on the registry, two concurrent deploys can still race. Both payloads may share a generation, the agent accepts the first, and rejects the second as `generation_conflict`. True mutual exclusion requires the registry to reject overwrites of `g<generation>` tags.

---

## 3. Host agent

### 3.1 Process model and config

There is one engine, `Narwhal.Reconcile`, with two entry points:

- `narwhal daemon` is a long-running systemd user service. It polls, applies, publishes status, and repeats.
- `narwhal reconcile` runs one cycle. It is intended for a systemd user timer, manual recovery, or testing.

Containers run under the `narwhal` user's rootless podman. The units therefore live in the user manager, not in a root system unit. A `flock` on `<state_dir>/lock` serializes the daemon and a one-shot. The daemon holds the lock for one cycle only. A one-shot that cannot take it prints "another reconcile is running", exits 0, and touches nothing. Agent upgrade markers use a separate lock and never wait behind a reconcile.

The config file is `/etc/narwhal/agent.toml` (override with `--config`):

```toml
project = "shop"
image_registry = "registry.example.com"
state_registry = "state.example.net"          # optional, defaults to image_registry
desired_repo = "shop/state/aws-us-east-1-amd64-1a2b3c4d/desired"
status_repo = "shop/state/aws-us-east-1-amd64-1a2b3c4d/status"  # optional, derived when absent
poll_seconds = 30
lock_timeout_seconds = 120
mode = "daemon"                               # "daemon" or "timer"
trust_dir = "/etc/narwhal/trust"
state_dir = "/var/lib/narwhal"
status_key = "/etc/narwhal/status-key"
host_id = "i-0a1b2c3d4e5f67890"               # optional, provider-reported
log_redact = ["Bearer ", "password="]         # optional literal redactions

[target]
provider = "aws"
region = "us-east-1"
arch = "amd64"
selector = { stack = "prod" }

[registry_auth]
# username, password, token, credential_helper, insecure
token = "..."

[image_registry_auth]
# same keys, used when the image registry differs
username = "..."
password = "..."
```

Unknown keys are rejected. When `image_registry` equals the effective state registry and no image credential is configured, the state credential is reused. If `agent.toml` contains a plaintext password or token, it must be mode `0600`.

### 3.2 Pull loop

Each cycle resolves `desired` to a manifest digest, verifies the artifact, diffs against podman, applies the plan, publishes status, and sleeps. The default poll is `poll_seconds` with plus or minus 20 percent jitter. Registry transport and authentication failures back off exponentially from 30 seconds to 5 minutes. Verification and health failures keep the normal poll and do not reapply a blocked generation.

If a non-authentication registry failure prevents resolving `desired`, the agent may reconcile from its cached last verified artifact. Without a cache the cycle is `registry_unavailable`.

### 3.3 Verification order

Verification is fail-closed and runs before any image pull or container mutation:

1. Resolve the desired reference to a manifest digest, or use a pinned digest.
2. Fetch the manifest and select exactly one payload layer and one signature layer by media type.
3. Fetch both layer blobs.
4. Recompute the payload digest and compare it with the envelope and the layer descriptor.
5. Parse the signature envelope and verify at least one Ed25519 signature under an unexpired effective-trust key.
6. Load and structurally validate the effective trust set.
7. Parse the payload as strict UTF-8 JSON with no duplicate keys and no trailing bytes.
8. Validate the schema.
9. Validate semantic rules.
10. Validate target identity and project name.
11. Validate generation and digest against persisted state.
12. Verify the `previous` artifact if `previous` is present.
13. Apply a new `trust` set only after every check passes.

### 3.4 Desired versus actual

Podman is the source of truth. The agent lists containers by the project label, inspects each one, and inspects local image digests and volumes. Containers are named `narwhal-<project>-<service>` and labeled:

```text
io.narwhal.project=<project>
io.narwhal.service=<service>
io.narwhal.generation=<generation>
io.narwhal.config-hash=<sha256 of the canonical per-service spec>
io.narwhal.image=<image digest>
```

The diff produces one action per service:

| Action | Condition |
| --- | --- |
| `create` | No container with the expected name and project label |
| `recreate` | Image digest unproven, config hash changed, image label changed, restart policy changed, ports, mounts, or environment differ |
| `start` | Container exists, spec matches, and it is stopped |
| `none` | Observed state matches and the container is running |
| `stop` | Orphan container, removed after a successful apply |

The image comparison uses `RepoDigests` containing `<repository>@<digest>` or `.Digest` equal to the manifest digest. It never compares `.Id`, which is a local config digest. A missing `RepoDigests` entry forces a re-pull.

The config hash covers the canonical service spec plus resolved secret version identifiers, not secret values. Rotating a secret version therefore triggers a recreate on the next cycle. Resolved values are injected as podman secrets (`type=env`) and never written to state, journal, status, or the command line.

Named volumes are preserved across recreate. Orphan containers are removed only after a successful apply. Orphan volumes are never removed automatically.

### 3.5 Dependency order and health

Services apply in topological order with lexical tie-breaking, dependencies first. A cycle is rejected during semantic validation.

For each service: pull by digest if not already proven locally, fail on a digest mismatch, create or recreate the container with `--pull=never`, start it, then run the health gate.

- With a `health` object, poll from `retries + start_period / interval` attempts, spaced by `interval`, for podman health `healthy`. `unhealthy`, `exited`, `dead`, or exhaustion fails the gate with `health_unhealthy`, `health_exited`, or `health_timeout`.
- Without a `health` object, wait 5 seconds and require the container to still be running. This is intentionally weaker.

On failure at service S:

1. Persist `highest_generation = N`, `blocked_generation = N`, and journal phase `rolling_back` before touching containers.
2. Stop applying dependents.
3. Revert services already touched in this apply, in reverse order, to the cached payload at `active_generation`. If that payload is not cached, stop the changed containers.
4. Keep `highest_generation` at N and `blocked_generation` at N.
5. Publish `degraded` when an active generation was restored, otherwise `failed` with `rollback_failed`.

A validly signed artifact that fails health is still observed, so the highest generation advances and the failed generation is blocked. That is why rollback is a new forward generation, not a moved alias.

### 3.6 Idempotency and crash recovery

The journal is written to a temporary file, fsynced, and atomically renamed before container mutations. It records the generation, payload and manifest digests, phase, generation state, per-service actions, and `touched` and `completed` flags.

On startup the engine decides from the journal:

| Journal state | Action |
| --- | --- |
| absent | Normal reconcile. |
| `committed` | Clear it and continue. |
| `rolling_back` | Re-run the rollback diff and finish it. |
| `applying` and `blocked_generation == generation` | Finish the rollback instead of reapplying. |
| `applying` otherwise | Re-read podman and resume the diff. Completed actions are skipped. |
| corrupt | Warn, ignore the journal, and reconcile containers from observed state. A block restored from signed status is kept. |

A crash between pull and create leaves an unused image, which is harmless.

### 3.7 Status document and retention

Status is a signed OCI artifact at the target's status repository, tag `latest`. The host signature uses the per-host key at `status_key` (default `/etc/narwhal/status-key`) and domain `narwhal.status/v1\n`. The operator verifies it against `status_keys` registered in target configuration. An unsigned or wrongly signed status is never consumed.

The document records project, target identity, `status_seq`, `epoch`, `updated`, host identity (`id`, `boot_id`, `narwhal_version`, `status_key_id`, optional agent fields), `highest_generation`, `blocked_generation`, `phase`, `observed`, `active`, `attempts`, per-service state, `last_error`, and a bounded `logs_tail`.

Phases are `idle`, `pulling`, `applying`, `verifying`, `rolling_back`, `degraded`, `failed`, `replay_rejected`, `registry_unavailable`, and `auth_failed`. `last_error.code` values come from the artifact, apply, health, and registry layers, including `schema_invalid`, `signature_invalid`, `unknown_key`, `key_expired`, `trust_set_invalid`, `target_mismatch`, `project_mismatch`, `digest_mismatch`, `generation_replay`, `generation_conflict`, `generation_blocked`, `image_pull_failed`, `image_digest_mismatch`, `apply_failed`, `health_exited`, `health_timeout`, `health_unhealthy`, `rollback_failed`, `auth_failed`, and `registry_unavailable`.

Ordering:

- `status_seq` is monotonic per host and persisted in `state.json`.
- `epoch` increments when local state is lost, the journal or cache is unreadable, or host identity changes.
- On startup the agent takes `status_seq = max(local, remote) + 1` and `epoch = max(local, remote)` from the latest signed status. Lost local state bumps the epoch and restores `blocked_generation` and `blocked_agent_digest` from signed status.
- Consumers order by `(epoch, status_seq)` and ignore a lower pair.

Publishing:

- Publish on any change and as a heartbeat every 5 minutes while idle.
- On a status publish failure, queue the newest snapshot and publish when the registry returns.
- The local history and queue each retain at most 64 snapshots.
- `logs_tail` keeps at most the newest 200 lines and 32 KiB, with secret values and `log_redact` patterns removed.
- The `dev.narwhal.status_seq` annotation is a hint only. The signed `status_seq` is authoritative.

Status does not include environment values, secret values, or full container specs.

### 3.8 Registry credentials

| Purpose | Repository | Permission |
| --- | --- | --- |
| Pull desired | `<project>/state/<target_id>/desired` | pull |
| Push status | `<project>/state/<target_id>/status` | pull, push |
| Pull images | image repositories | pull |

The host must not have push permission on desired or image repositories. The operator credential must not be on the host. State access uses `[registry_auth]` or `NARWHAL_REGISTRY_*`. Image pulls use `[image_registry_auth]` or `NARWHAL_IMAGE_REGISTRY_*`, with reuse of the state credential when the registries match and no image credential is set. Credentials are never taken from ambient podman or Docker configuration.

The registry client shells out to `oras` without a shell. It writes a private temporary auth file under the user runtime directory, passes it explicitly, and removes it. It strips `NARWHAL_*` and `DOCKER_AUTH_CONFIG` from the child environment. A temporary auth file is swept if its owning process is gone.

`insecure = true` is the only supported way to use plain HTTP. It applies to the whole request. Do not point a target at a registry or proxy that redirects HTTPS to HTTP.

---

## 4. CLI

### 4.1 Commands

| Command | Purpose | Waits for |
| --- | --- | --- |
| `narwhal deploy [service...] [--target <name>] [--dry-run] [--generation <n>] [--no-wait] [--build] [--no-build] [--wait <seconds>]` | Build and push images, sign and publish desired state, then optionally wait for signed status | Signed status at the published generation unless `--no-wait` |
| `narwhal rollback [--target <name>] [--to-generation <n>] [--dry-run] [--no-wait] [--wait <seconds>]` | Republish a previous verified payload as a new generation | Signed status at the new generation unless `--no-wait` |
| `narwhal status [--config <path>] [--target <target_id>] [--json] [--watch]` | Fetch, verify, and print signed host status | Nothing beyond one registry fetch per poll |
| `narwhal targets [--json]` | List configured targets and derived repository paths | Nothing |
| `narwhal keys generate --out <path> [--force]` | Generate an Ed25519 desired-state key pair | Nothing |
| `narwhal keys export-public --key <path>` | Print the public key and key id | Nothing |
| `narwhal reconcile [--config <path>] [--json]` | Run one host reconcile cycle | One cycle |
| `narwhal daemon [--config <path>] [--json] [-v]` | Run the long-lived host agent | Runs until stopped |
| `narwhal guard [--config <path>]` | Run one agent upgrade-guard pass | One pass |
| `narwhal install-units [--config <path>] [--unit-dir <path>] [--system-unit-dir <path>] [--dry-run]` | Install systemd user units, and optionally guard system units | `systemctl` |
| `narwhal install-guard --system --guard-binary <path> --sha256 <pin> [--system-unit-dir <path>] [--dry-run]` | Install the stable root-owned guard binary and units | `systemctl` |
| `narwhal up [service...] [--build] [--no-build] [--wait <seconds>]` | Local build and run | Local health |
| `narwhal push [service...] [--system <system>]...` | Push built images | Push completion |
| `narwhal verify [service...] [--system <system>]... [--no-load]` | Rebuild and prove images match the lock | Rebuild |

`up`, `push`, and `verify` are local-only. They take no `--target`. `deploy` without `--target` and without `cloud.default_target` behaves exactly like `up`. With a target it takes the cloud path. `deploy` rejects a service subset in v1 because the signed payload contains every service in the manifest.

Global options: `--file <path>`, `--lock <path>`, `-C, --dir <path>`, `--json`, `-v, --verbose`, `--no-color`, `-h, --help`. The agent subcommands `daemon`, `guard`, `install-units`, and `install-guard` reject `--file`, `--lock`, `-C`, and `--quiet`.

### 4.2 Exit codes

| Code | Meaning |
| --- | --- |
| 0 | Success, including a no-op and "another reconcile is running" |
| 1 | Usage, manifest, local configuration, or agent config error |
| 2 | Build failure |
| 3 | Tool, podman, registry transport, apply, or health failure, and status wait timeout |
| 4 | Reproducibility mismatch |
| 5 | Verification, signature, trust, target, replay, generation conflict, or status-signature failure |
| 130 | Interrupted |

`status` maps verified phases: `idle` is 0, `degraded` is 3, `failed` and `replay_rejected` are 5, and transport or authentication failures are 3. `--watch` polls every 5 seconds, stops immediately on a terminal failure, and returns the last mapped code on interruption.

### 4.3 What cloud commands do not wait for

`deploy` and `rollback` wait only for a verified signed status at the generation they published, and only when `--no-wait` is absent and status keys are configured. They do not wait for image pulls, container start beyond that status, DNS, TLS, firewall changes, or host provisioning. They never contact the VM. `status` reads the registry only. `targets` reads local configuration only. `keys` reads and writes local files only.

---

## 5. Plug points

Every extension seam is an interface. A new container runtime, secret source, agent image source, registry transport, or deploy front end plugs in behind one of these and does not change the artifact format, the reconcile engine, or the CLI contract.

| Interface | Declaration | In-tree implementation | Contract |
| --- | --- | --- | --- |
| `IContainerClient` | `Runtime/IContainerClient.cs` | `PodmanClient`, `DockerClient` | Local CLI container operations: network and volume creation, image load and pull, run, health and state, logs, push and manifest operations. One implementation per local runtime. |
| `IContainerRuntime` | `Reconcile/ContainerRuntime.cs` | `PodmanRuntime` | Host reconcile operations: ensure network and volume, list observations, prove an image digest, pull, create, start, stop, remove, ensure a podman secret, read state, health, and logs. The host path is podman-only today. |
| `ISecretResolver` | `Reconcile/ServicePlan.cs` | `FileSecretResolver` | Resolve one secret reference to a value and version id just before apply. The only supported source is `file` with an absolute path and an optional JSON key. |
| `IAgentImageSource` | `Reconcile/AgentUpgrader.cs` | `RegistryAgentImageSource` | Fetch the agent binary from an image addressed by digest, accepting a raw binary layer or a tar or gzip layer containing `narwhal`. |
| `IRegistryClient` | `Reconcile/OciRegistryClient.cs` | `OciRegistryClient` | Read a desired manifest and blob by repository and reference, with typed transport, auth, and status errors. |
| `IRawManifestReader` | `Reconcile/OciRegistryClient.cs` | `OciRegistryClient` | Fetch raw manifest bytes and the digest without selecting or interpreting layers, for publish rechecks and hermetic tests. |
| `IStatusRegistry` | `Reconcile/StatusChannel.cs` | `OciRegistryClient` | Status-specific read, blob push, and manifest push operations used by the status channel. |
| `IStatusChannel` | `Reconcile/StatusChannel.cs` | `StatusArtifactChannel` | Read and verify the latest signed status, or publish a signed status with fallback, queueing, and retention. |
| `IArtifactPublishClient` | `Reconcile/ArtifactPublisher.cs` | `OciArtifactPublishClient` | Push blobs and manifests, and fetch a raw manifest for the generation-tag recheck. |
| `IUnitCommandRunner` | `Reconcile/SystemdUnits.cs` | `ProcessUnitCommandRunner` | Run a systemctl command and return its exit code for unit installation. |
| `IDeployImages` | `Commands/DeployCommand.cs` | `CommandImages` | Ensure images for one build system and push each service to an explicit destination, returning its resolved digest and platform. |
| `IDesiredArtifactStore` | `Commands/DeployCommand.cs` | `RegistryDesiredArtifactStore` | Read and verify a desired artifact, publish payload, signature, and manifest under `g<n>` and `desired`, and recheck the generation tag. |
| `IStatusWait` | `Commands/DeployCommand.cs` | `RegistryStatusWait` | Poll verified status until the active generation reaches the published generation, or time out as a runtime failure. |
| `IStatusRead` | `Commands/DeployArtifactStore.cs` | `RegistryStatusReader` | Read the latest signed status for rollback source selection. |

There is no provisioning interface. Provisioning is not narwhal's job, so there is nothing to plug in behind. The OpenTofu files under `deploy/opentofu` are drafts outside this contract and outside the tool.

---

## 6. Deferred and non-goals

The following are explicitly not implemented and not planned as part of this tool:

- Infrastructure provisioning, sizing, networking, and cloud provider APIs.
- Firewall reconciliation. `target.ingress` is signed and deploy warns on mismatches, but no provider firewall is read or written.
- Secrets managers. The schema names provider sources, but only local `file` resolves today.
- Remote log streaming. Status carries a bounded redacted tail. There is no follow or tunnel.
- Agent self-upgrade as a supported operator path. The engine implements staging, hash verification, revert, and blocking, and `agent` is schema-valid, but `deploy` does not emit it.
- Multi-host targets, multi-region fan-out, autoscaling, and self-healing across hosts.
- TLS termination, DNS, load balancing, and managed ingress.
- Zero-downtime rolling updates. A single-host recreate can drop traffic.
- Host attestation and remote attestation.
- Windows containers, Kubernetes, and managed container services.
- Bootstrapping the host or seeding trust and status keys. Those are operator or image-build steps outside this tree.

---

## 7. Acceptance

Only scenarios the tests cover are listed. `GAP` marks a path with no test.

### 7.1 CLI and local boundaries

| Scenario | Test |
| --- | --- |
| Command and global options parse before and after the command | `CommandLineTests.cs::ParsesCommandAndPositionals`, `ParsesGlobalOptionsBeforeAndAfterTheCommand` |
| `deploy` resolves to its own spec and `up` rejects `--target` | `CommandLineTests.cs::ResolvesDeployToItsOwnSpec`, `ReconcileCommandLineTests.cs::UpStillRejectsCloudOptions` |
| `rollback` is registered and parses its options | `CommandLineTests.cs::RollbackIsRegisteredInTheCommandTable`, `RollbackParsesItsOptions` |
| Integer options are validated | `CommandLineTests.cs::ValidatesIntegerOptions` |
| Agent subcommands reject manifest options | `ProgramRoutingTests.cs::AgentCommandsRejectManifestOptions`, `AgentCommandsRejectQuiet` |
| Unknown command exits 1, no arguments prints usage | `ProgramRoutingTests.cs::UnknownCommandExitsOne`, `NoArgumentsPrintsUsageAndExitsZero` |

### 7.2 Desired artifact

| Scenario | Test |
| --- | --- |
| Canonical bytes are stable, key order independent, and reject non-canonical input | `CloudArtifactCanonicalizationTests.cs::KeyOrderDoesNotChangeCanonicalBytes`, `DetectsNonCanonicalBytes`, `RejectsTrailingBytes`, `RejectsDuplicateKeysAtAnyDepth` |
| Schema accepts valid documents and rejects every field rule | `CloudArtifactSchemaTests.cs::AcceptsAValidPreviousReference`, `RejectsUnknownTopLevelField`, `RejectsUnknownSchemaVersion`, `RejectsEnvAndSecretOverlap`, `RejectsImagePlatformMismatch`, `RejectsIngressPort22`, `RejectsInvalidCidr` |
| Ed25519 matches RFC 8032 and rejects tampering | `CloudArtifactEd25519Tests.cs::Rfc8032VectorsSign`, `Rfc8032VectorsVerify`, `RejectsFlippedSignatureBit` |
| Envelope round-trips and rejects malformed fields | `SignatureEnvelopeWriterTests.cs::RoundTripsThroughTheParser`, `OutputIsCanonicalJson`, `RejectsAMalformedDigest` |
| Manifest shape and empty config digest are deterministic | `DesiredArtifactManifestTests.cs::RecordsTheDocumentedShape`, `DigestsTheEmptyConfigAsTheSha256OfTwoBraces`, `IsDeterministicAcrossCalls` |
| Verification rejects replays, conflicts, blocked generations, expired and unknown keys | `CloudArtifactVerifierTests.cs::RejectsGenerationReplay`, `RejectsGenerationConflict`, `RejectsBlockedGeneration`, `RejectsAnExpiredKey`, `RejectsAnUnknownKey` |
| Rotation and revocation rules hold | `CloudArtifactVerifierTests.cs::RotatesTrustWithADualSignedPayload`, `RejectsRotationToAnUnrelatedKey`, `RejectsRevocationThatDropsAVerifyingKey` |
| Trust set parsing validates key ids and expiry | `CloudArtifactTrustTests.cs::ParsesAValidTrustSet`, `RejectsMismatchedKeyId`, `DerivesKeyIdFromFirstEightHashBytes`, `NotAfterBoundaryIsExclusive` |
| Fuzz mutations never verify | `CloudArtifactFuzzTests.cs::AnySingleByteMutationFailsVerification`, `TruncatedPayloadsNeverVerify` |
| Payload builder rejects digest, platform, and repository conflicts | `DesiredPayloadBuilderTests.cs::ServiceWithoutResolvedImageFailsClosed`, `PlatformMismatchedWithTargetArchFailsClosed`, `SameDigestWithDifferentRepositoriesFailsClosed` |

### 7.3 Deploy, rollback, status, targets, keys

| Scenario | Test |
| --- | --- |
| Deploy allocates one above current, honors a higher explicit generation, rejects a conflicting tag | `DeployCommandTests.cs::GivenGeneration41WhenDeployRunsThenGenerationIs42`, `GivenGeneration41WhenDeployIsAskedFor42ThenItPublishes42`, `GivenAConflictingGenerationTagWhenDeployRunsThenNothingIsPublished` |
| Deploy pushes the generation tag before `desired` | `DeployCommandTests.cs::GivenPublishWhenDeployRunsThenTheGenerationTagIsPushedBeforeDesired` |
| Deploy fails with exit 5 on recheck mismatch, unverifiable status, or missing status keys | `DeployCommandTests.cs::GivenARecheckMismatchWhenDeployRunsThenItFailsWithExitFive`, `GivenAnUnverifiableStatusWhenDeployWaitsThenItFailsWithExitFive`, `GivenTargetsWithoutStatusKeysWhenDeployWaitsThenItFailsWithExitFive` |
| Deploy times out with exit 3 | `DeployCommandTests.cs::GivenAStatusWaitTimeoutWhenDeployRunsThenItFailsWithExitThree` |
| Dry run publishes nothing, no-wait never waits | `DeployCommandTests.cs::GivenADryRunWhenDeployRunsThenNoArtifactIsPublished`, `GivenNoWaitWhenDeployRunsThenTheStatusIsNeverAwaited` |
| Deploy warns on unmatched ports and ingress | `DeployCommandTests.cs::GivenUnmatchedPortsAndIngressWhenDeployRunsThenBothWarningsAreEmitted` |
| Rollback republishes and rewrites only generation, created, previous | `RollbackCommandTests.cs::GivenARollbackWhenItPublishesThenOnlyGenerationCreatedAndPreviousChange` |
| Rollback uses active status, an explicit source, or max plus one | `RollbackCommandTests.cs::GivenDesiredGenerationFiveAndActiveGenerationSevenWhenRollbackRunsThenItRepublishesG7AsGeneration8`, `GivenToGenerationThreeWhenRollbackRunsThenTheSourceIsG3`, `GivenTheDesiredArtifactAboveTheActiveStatusWhenRollbackRunsThenTheNewGenerationIsMaxPlusOne` |
| Rollback fails with exit 5 without a source | `RollbackCommandTests.cs::GivenNoActiveGenerationAndNoToGenerationWhenRollbackRunsThenItFailsWithExitFive` |
| Status verifies signatures and maps phases to exit codes | `StatusCommandTests.cs::MapsPhasesToExitCodes`, `StatusCommandIntegrationTests.cs::FetchesVerifiesAndPrintsSignedStatusAsJson`, `ATamperedSignatureIsAReconciliationFailure` |
| Status rejects a wrong target id and a registry outage exits 3 | `StatusCommandIntegrationTests.cs::RejectsAMismatchedTargetName`, `RegistryOutageExitsThreeAtTheCli` |
| Status wait reaches, times out, and treats transport errors as transient | `StatusWaiterTests.cs::ReachesOnTheFirstPollWithoutDelaying`, `ATimedOutWaitReturnsTheLastGenerationAndLastError`, `PollsThroughTransientRegistryErrorsThenReaches` |
| Status channel queues, retains 64, and falls back on a rejected artifact type | `StatusChannelTests.cs::BoundsTheQueueAndHistoryTo64NewestSnapshots`, `QueuesNewestAndKeepsHistoryWhenPublishingFails`, `FallsBackWhenTheRegistryRejectsArtifactType` |
| Status artifacts reject a wrong key, expiry, tampering, and target mismatch | `StatusArtifactTests.cs::RejectsAHostKeyIdThatDidNotSign`, `RejectsAnExpiredStatusKey`, `RejectsATamperedPayload`, `RejectsATargetMismatch` |
| Targets lists text and JSON and rejects an empty table | `TargetsCommandTests.cs::GivenConfiguredTargetsWhenTargetsRunsInTextModeThenItListsTheDefaultMarkerAndFields`, `GivenConfiguredTargetsWhenTargetsRunsInJsonModeThenItEmitsAnArray`, `GivenAnEmptyTargetsTableWhenTargetsRunsThenItFails` |
| Keys generate and export round-trip and enforce file mode | `KeysCommandTests.cs::GivenATemporaryDirectoryWhenKeysGenerateRunsThenTheKeyRoundTrips`, `GivenAGeneratedKeyWhenTheFileModeIsCheckedThenItIsPrivate`, `GivenExportPublicWhenJsonIsRequestedThenItEmitsKeyIdAndPublicKey` |
| Cloud config rejects unknown keys, bad status keys, and invalid ingress | `CloudConfigTests.cs::LoadsAFullCloudSection`, `RejectsAnUnknownCloudKey`, `RejectsAMismatchedStatusKeyId`, `RejectsAnOutOfRangePort` |

### 7.4 Host agent and reconcile

| Scenario | Test |
| --- | --- |
| A new generation applies and records state, a second run is a no-op | `ReconcileEngineTests.cs::AppliesANewGenerationAndRecordsIt`, `ASecondRunIsANoOp` |
| Health failure rolls back to the cached active generation | `ReconcileEngineTests.cs::AHealthFailureRollsBackToTheCachedActiveGeneration`, `ABlockedGenerationWithAnActiveGenerationIsDegraded` |
| Blocked and replay generations are rejected without touching containers | `ReconcileEngineTests.cs::ABlockedGenerationIsRejectedWithoutTouchingContainers` |
| A registry outage uses the cached artifact, no cache fails | `ReconcileEngineTests.cs::RegistryOutageReconcilesFromTheCachedArtifact`, `UnavailableRegistryWithoutACacheFails` |
| Secret values never reach state, status, or journal | `ReconcileEngineTests.cs::SecretValuesNeverReachStateStatusOrJournal` |
| Orphans are removed after apply and volumes are preserved | `ReconcileEngineTests.cs::OrphansAreRemovedOnlyAfterASuccessfulApplyAndVolumesArePreserved` |
| Journal recovery decisions and idempotent resume | `ReconcileStoreTests.cs::DecidesRecoveryFromTheJournalPhase`, `AnApplyingJournalAtTheBlockedGenerationFinishesRollback`, `IgnoresACorruptJournalWithAWarning` |
| File secret resolution and version id | `ReconcileSecretTests.cs::AJsonKeyIsResolvedBeforeHashing`, `TheVersionIdIsTheDigestOfTheResolvedContent` |
| Diff actions for create, recreate, start, none, and orphans | `ServiceDiffTests.cs::MissingContainerIsCreate`, `AChangedConfigHashForcesRecreate`, `StoppedMatchingContainerIsStart`, `MatchingContainerIsNone`, `DuplicatesAndUnknownServicesBecomeOrphans` |
| Dependency order is dependencies first and deterministic | `ServiceDiffTests.cs::OrderIsDependencyFirstAndDeterministic` |
| Config hash covers the secret version but not its value | `ServiceDiffTests.cs::TheConfigHashIncludesTheSecretVersionButNotTheSecretValue` |
| Agent config parses, rejects unknown keys, enforces 0600, and reuses credentials | `AgentConfigTests.cs::ParsesTheDocumentedShape`, `RejectsAnUnknownTargetKey`, `RequiresMode0600WhenPlaintextPasswordsAreInTheFile`, `ReusesStateRegistryAuthWhenTheRegistriesAreEqual` |
| Status ordering restores from signed status and bumps the epoch on loss | `StatusOrderingTests.cs::StateLossBumpsTheEpochAndRestoresBlockedStateFromSignedStatus`, `IntactStateUsesMaxLocalAndRemoteSequenceAndEpoch`, `AnUnchangedIdleCycleDoesNotRepublishBeforeTheHeartbeat` |
| Log tails are bounded and redacted | `StatusLogsTests.cs::KeepsTheNewest200Lines`, `KeepsTheNewest32KiB`, `RedactsResolvedSecretValuesAndPatterns` |
| Daemon jitter, backoff, and lock scope | `DaemonRunnerTests.cs::AppliesJitterToThePollInterval`, `BacksOffExponentiallyToFiveMinutes`, `HoldsTheLockOnlyDuringACycle` |
| Systemd units install one mode and guard units use the stable binary | `SystemdUnitTests.cs::SelectsExactlyOneUnitForTheMode`, `InstallWritesUnitsAndEnablesOneMode`, `GuardTemplatesUseTheStableBinaryAndRunAsNarwhal` |
| Agent staging, revert, and blocking | `AgentUpgraderTests.cs::StagesANewVersionUnderAVersionedDirectory`, `RevertsAfterMoreThanThreeStartFailures`, `ABlockedDigestIsNeverStagedAgain` |
| Agent image extraction accepts binary, tar, and gzip layers | `AgentImageSourceTests.cs::AcceptsAnExplicitRawBinaryLayer`, `ExtractsNarwhalFromAPlainTarLayer`, `ExtractsNarwhalFromAGzipTarLayer` |

### 7.5 Gaps

| Path | Status |
| --- | --- |
| Real AWS, GCP, or DigitalOcean registry behavior, including desired artifact `artifactType` rejection | `GAP`. Only the status fallback and local oras push are tested. |
| Real VM bootstrap, linger, user systemd, and rootless podman end to end | `GAP`. Units and paths are unit-tested, not booted. |
| Firewall reconciliation and provider APIs | Not implemented. No test. |
| Remote log follow with `--target` | Not implemented. No test. |
| Agent self-upgrade through operator `deploy` | Engine-tested, not exposed by the deploy path. |
| Multi-host or multi-region status partitioning | Not implemented. No test. |
| `status --watch` under a real signal | `StatusWatchTests.cs` covers polling and cancellation, not a live process. |

---

## Appendix A. State directories and systemd user units

Operator-side paths:

```text
[cloud].signing_key                 Ed25519 private key, mode 0600
<state_registry>/<project>/state/<target_id>/desired
<state_registry>/<project>/state/<target_id>/status
```

Host-side paths:

```text
/etc/narwhal/agent.toml             agent config, mode 0600 when it holds a plaintext secret
/etc/narwhal/trust/<key_id>.pub     immutable boot pins
/etc/narwhal/status-key             per-host status signing seed, mode 0600
/var/lib/narwhal/state.json         generations, phase, status ordering
/var/lib/narwhal/journal.json       write-ahead apply journal
/var/lib/narwhal/lock               reconcile flock
/var/lib/narwhal/artifacts/         content-addressed verified artifact cache
/var/lib/narwhal/trust.json         effective trust set
/var/lib/narwhal/status-history/    newest 64 signed status snapshots
/var/lib/narwhal/status-queue/      newest 64 pending snapshots
/var/lib/narwhal/agent/current/     active agent binary symlink
/var/lib/narwhal/agent-upgrade.lock upgrade marker flock
/usr/local/libexec/narwhal          stable root-owned guard binary
```

User units, installed by `narwhal install-units`:

| Unit | Role |
| --- | --- |
| `narwhal.service` | `Type=simple`, runs `/var/lib/narwhal/agent/current/narwhal daemon --config /etc/narwhal/agent.toml`, `Restart=always` |
| `narwhal-reconcile.service` | `Type=oneshot`, runs `... narwhal reconcile --config /etc/narwhal/agent.toml` |
| `narwhal-reconcile.timer` | `OnBootSec=30s`, `OnUnitActiveSec=60s`, `Persistent=true` |

`mode = "daemon"` enables `narwhal.service` and disables the timer. `mode = "timer"` enables the timer and disables the daemon. Only one is enabled. Root-owned guard units `narwhal-guard.service` and `narwhal-guard.timer` are installed by `narwhal install-guard` for the stable guard binary.

## Appendix B. Reconcile decision table

| Observation | Action |
| --- | --- |
| No container with the expected name and labels | `create` |
| Container exists, image digest unproven locally | `recreate` |
| Config hash, image label, restart policy, ports, mounts, or environment differ | `recreate` |
| Container exists, spec matches, state is stopped, exited, or created | `start` |
| Container exists, spec matches, state is running | `none` |
| Container has the project label but no desired service | orphan, removed after a successful apply |
| Image pull or digest proof fails | apply failure, rollback of touched services |
| Health gate fails | apply failure, block generation, rollback |
| Generation is blocked or a replay | reject before any mutation |
| Registry unreachable and a verified cache exists | reconcile from the cache |
| Registry unreachable and no cache exists | `registry_unavailable` |
| Journal `applying` at the blocked generation | finish rollback |
| Journal `rolling_back` | finish rollback |

## Appendix C. Minimal deployment sequence

1. A Linux host already exists, with rootless podman, the `narwhal` user, linger enabled, boot pins, `trust.json`, `agent.toml`, a status key, and the installed units. narwhal does not create these.
2. Configure `[cloud]` with `image_registry`, optional `state_registry`, `signing_key`, and the target tuple with optional `status_keys`.
3. Push images: `narwhal deploy` builds and pushes, or run `narwhal build` and `narwhal push` first and then `narwhal deploy --no-build`.
4. Deploy: `narwhal deploy --target <name>` signs and publishes the desired generation and, unless `--no-wait`, waits for verified status.
5. Observe: `narwhal status --config /etc/narwhal/agent.toml --target <target_id>` on a host with read access to the status repository, or `narwhal targets` to confirm the derived paths.
