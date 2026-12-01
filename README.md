# narwhal

Reproducible containerized builds for simplified deployment, using **Nix flakes**
to build OCI images and **podman or docker** to run them.

`narwhal` is a single native binary. You describe a **service container** in
`narwhal.toml`, the images come from a Nix flake, and narwhal handles the rest:
build, pin, load, start, health-check, verify, push, tear down.

- **Reproducible by construction.** Images are Nix derivations, so the same
  inputs give the same bytes. `narwhal build` records the Nix content hash and
  the resulting image id in `narwhal.lock.json`; `narwhal verify` rebuilds and
  proves they still match.
- **Fast feedback.** The CLI is .NET 11 compiled ahead-of-time: one ~10 MB
  binary, no runtime, no NuGet at run time.
- **Runtime-selectable.** `runtime = "podman"` (default) or `"docker"`: rootless
  podman containers, or a Docker daemon, with named networks, labelled volumes
  and health checks. No compose file.

```
narwhal.toml + flake.nix  ->  nix build  ->  podman|docker load  ->  run
```

## Requirements

- Nix with flakes enabled (`experimental-features = nix-command flakes`)
- podman 5+ (default runtime), or Docker 29+ with the containerd image store
- `oras` for registry operations (the packaged `narwhal` wrapper supplies it;
  install `nixpkgs#oras` when running from a source build)

## Install

```sh
nix profile install github:ademhoskin/narwhal     # or:
nix run github:ademhoskin/narwhal -- --help
```

The flake builds `narwhal` as a native AOT binary (~10 MB) with no .NET runtime
dependency. `nix build .#default` in a checkout works too.

## Quickstart

```sh
mkdir hello && cd hello
narwhal init                      # narwhal.toml + flake.nix

nix flake lock                    # pin nixpkgs and narwhal
narwhal build                     # build images, load into the runtime, write the lock
narwhal up                        # create network, start services, wait for health
curl localhost:8080               # hello from hello
narwhal ps
narwhal logs hello --tail 20
narwhal down
```

`narwhal init` writes a manifest with one service and a flake that builds it with
`narwhal.lib.<system>.mkHelloImage`.

## The service container

```toml
name = "shop"            # project name; prefixes container and network names
runtime = "podman"      # container runtime: "podman" (default) or "docker"
flake = "."              # flake that provides the images

[build]
attr_prefix = "narwhal.images"   # image set lives at <prefix>.<system>.<service>
systems = ["x86_64-linux"]       # optional; defaults to the current arch + linux

[deploy]
network = "shop"                 # optional; default narwhal-<project>
restart = "unless-stopped"       # default for every service
wait_seconds = 60                # how long to wait for a dependency

[[service]]
name = "api"                     # required, unique
image = "registry.example.com/shop/api"   # default <project>/<service>
tag = "latest"
attr = "narwhal.images.{system}.api"      # optional; {system} is required with several systems
flake = "."                      # optional per-service flake (multi-repo)
ports = ["8080:8080", "9090:9090/udp"]
env = { LOG_LEVEL = "info" }
volumes = ["shop-data:/var/lib/api"]
command = ["/bin/api", "serve"]
entrypoint = "/bin/api"
user = "1000:1000"
workdir = "/app"
restart = "always"
depends_on = ["db"]
stop_timeout = 10

[service.healthcheck]
command = "wget -q -O /dev/null http://127.0.0.1:8080/healthz"
interval = 2       # seconds
retries = 20
timeout = 3
```

Set `runtime` to select the container CLI: `podman` (default) or `docker`. The
lock always records the docker-archive config digest as `image_id`, whichever
runtime is used. Docker's containerd image store reports and accepts only the
manifest digest, so on the docker path narwhal loads the archive and uses the
daemon-reported id when tagging and pushing; podman image ids are the config
digest. The reconcile daemon/agent and its systemd units remain podman-only
today.

Set `prebuilt = true` to use an image from a registry instead of building one:

```toml
[[service]]
name = "db"
prebuilt = true
image = "docker.io/library/postgres"
tag = "17-alpine"
volumes = ["shop-db:/var/lib/postgresql/data"]
env = { POSTGRES_DB = "app", POSTGRES_USER = "app", POSTGRES_PASSWORD = "app" }
```

`[[service]]` ordering does not matter: `depends_on` is a DAG, checked for
cycles, and cycles are reported with the path that closes them.

## Images from the flake

Every service with `prebuilt = false` resolves to a flake attribute,
`narwhal.images.<system>.<service>` by default, that must produce a
docker-archive tarball.

```nix
{
  inputs = {
    nixpkgs.url = "github:NixOS/nixpkgs/nixos-unstable";
    narwhal.url = "github:ademhoskin/narwhal";
  };

  outputs = { self, nixpkgs, narwhal }:
    let
      systems = [ "x86_64-linux" "aarch64-linux" ];
      forAll = f: nixpkgs.lib.genAttrs systems
        (system: f nixpkgs.legacyPackages.${system} narwhal.lib.${system});
    in {
      narwhal.images = forAll (pkgs: nlib: {
        api = nlib.mkImage {
          inherit pkgs;                  # always pass your own pkgs
          name = "shop/api";
          tag = "latest";
          contents = [ pkgs.busybox ];
          config.Cmd = [ "sh" "-c" "echo api; exec sleep infinity" ];
        };
      });
    };
}
```

Helpers: `mkImage` (layered image from store paths), `mkPackageImage` (single
package payload), `mkHelloImage`, `mkHttpImage` (tiny busybox HTTP server, used
by the example).

> `pkgs` is explicit on purpose: it must be the same nixpkgs as your `contents`,
> otherwise paths in `config.Cmd` would point into a different store path.

## Locking and verification

`narwhal build` writes `narwhal.lock.json`:

```json
{
  "version": 2,
  "manifest_sha256": "…",
  "flakes": {
    ".": { "url": "git+file:///…", "nar_hash": "sha256-…", "revision": "…" }
  },
  "services": {
    "api": {
      "flake": ".",
      "image": "shop/api",
      "tag": "latest",
      "platforms": {
        "x86_64-linux": {
          "platform": "linux/amd64",
          "attr": "narwhal.images.x86_64-linux.api",
          "store_path": "/nix/store/…-api.tar.gz",
          "nar_hash": "sha256-…",
          "image_id": "sha256:84b6d144…"
        },
        "aarch64-linux": {
          "platform": "linux/arm64",
          "attr": "narwhal.images.aarch64-linux.api",
          "store_path": "/nix/store/…-api.tar.gz",
          "nar_hash": "sha256-…",
          "image_id": "sha256:3d2b91c0…"
        }
      }
    }
  }
}
```

Version 1 locks are migrated on load: each flat entry is moved under the system
parsed from its attr, or the host system when the attr has no system token.
Platform keys and services are written in sorted order so the lock is stable.

Commit `narwhal.lock.json` **and** `flake.lock`. Then:

```sh
narwhal build --locked   # fail instead of accepting a different build
narwhal verify           # rebuild and compare both fingerprints; exit 4 on drift
```

`verify` is a CI gate: it rebuilds every service/system and fails if the Nix
content hash (`nar_hash`) or image id (`image_id`) moved. The host platform is
loaded through the configured runtime; foreign platforms are checked from their
archives, so verification needs no emulator. A changed `narwhal.toml` is
reported as a warning; a changed image is a failure.

## Multiple platforms

`build.systems` names every platform a project ships. `narwhal build` builds one
image per service and system, records each under its own `platforms` entry, and
loads only the host platform into the configured runtime by default:

```toml
[build]
systems = ["x86_64-linux", "aarch64-linux"]
```

Building a foreign platform needs a builder or emulator for it: register a
remote builder in `nix.buildMachines`, or enable binfmt on a Linux host. Without
one, nix reports that it cannot build the derivation and narwhal adds a hint
pointing at that requirement.

```sh
narwhal build --system x86_64-linux            # only the configured host platform
narwhal build --system x86_64-linux --system aarch64-linux
narwhal verify --system aarch64-linux --no-load
```

`--system` is repeatable on `build`, `verify` and `push`, and must name a
configured system. `--locked` compares every built platform against the lock and
reports all missing or drifting entries before exiting.

Foreign platforms are verified from the archive: the image id is read from the
docker-archive `manifest.json`, so no foreign image has to be loadable by the
local runtime. Loading the host platform uses the runtime's load command and
warns if the loaded id differs from the archive. On podman the loaded id is the
config digest; docker reports a manifest digest that cannot be compared with it,
so that warning is skipped on the docker path.

`up` runs the host platform only. If the host system is not in `build.systems`
it fails with a usage error listing the configured systems.

`push` validates each locked platform against the manifest attr and, when the
archive is present, its image id, then pushes exactly that image rather than
whatever currently owns the tag. A stale lock fails and asks for
`narwhal build`; it never silently pushes a different image. A single platform
loads its archive: podman runs `podman push <sha256-id> docker://<reference>`,
while docker tags the daemon-reported manifest digest and runs
`docker push <reference>` (docker cannot push a bare id). If the archive was
garbage-collected but the lock records an id, push accepts an already-loaded
image whose id matches the lock (podman only; docker cannot address the config
digest).

With more than one platform, push loads each archive and builds a local manifest
list under a dedicated, destination-specific name,
`localhost/narwhal-index/<project>/<service>-<hash>:<tag>`, so the image tag is
never used as the manifest name. It removes any previous local index first,
then runs `podman manifest push --all --rm <index> docker://<reference>` (or,
for docker, creates the list at the destination with `docker manifest create`
and runs `docker manifest push --purge <reference>`) to publish a multi-arch OCI
index and remove the local list:

```sh
narwhal push
narwhal push --system x86_64-linux --system aarch64-linux api
```

Lock entries store `image_id` as `sha256:<config-hex>` read from the
docker-archive `manifest.json`, regardless of runtime. Podman reports the same
id without the prefix, so comparisons accept either form. Docker's containerd
image store reports the manifest digest instead, so the loaded docker id is not
compared with the archive and push tags that daemon-reported id.

After a push, the local image tag is left on the host platform when the host is
configured, so a later foreign-only push does not change which platform the tag
names. When the host is not configured, push restores the tag's previous image
id. A host lock entry whose attr or OCI platform no longer matches the manifest,
or a podman reload that returns an unexpected id, falls back to that previous tag
with a warning.

Multi-platform push also accepts locked ids whose archives were collected, as
long as each locked image is still loaded locally (podman only).

## Commands

| command | what it does |
| --- | --- |
| `narwhal init [dir]` | scaffold a manifest and flake |
| `narwhal plan` | service/system rows with attrs, images and lock status (`--refresh` queries flakes) |
| `narwhal build [svc…] [--system sys]…` | build each service/system, load the host platform, write the lock |
| `narwhal up [svc…]` | ensure host-platform images, network, volumes, start in dependency order, wait for health |
| `narwhal down [--volumes]` | stop and remove this project's containers (and volumes) |
| `narwhal ps` | container, state, health, ports per service |
| `narwhal logs [svc…] [-f] [--tail n] [--timestamps]` | container logs |
| `narwhal push [svc…] [--system sys]…` | push one image, or a multi-arch OCI index when several platforms are selected |
| `narwhal verify [svc…] [--system sys]…` | rebuild every service/system and prove it reproduces from the lock |
| `narwhal version` | print the version |
| `narwhal deploy [svc…] [--target <name>] [--dry-run] [--generation <n>] [--no-wait] [--wait <seconds>]` | cloud path: build and push images, sign and publish the desired artifact (see Cloud deploy) |
| `narwhal rollback [--target <name>] [--to-generation <n>] [--no-wait] [--wait <seconds>] [--dry-run]` | cloud path: republish a previously verified generation as a new generation (see Cloud deploy) |
| `narwhal status [--config <path>] [--target <target_id>] [--json] [--watch]` | verify and print the host's signed status artifact |
| `narwhal targets [--json]` | list configured cloud targets and their derived registry paths |
| `narwhal keys generate --out <path> [--force]` or `narwhal keys export-public --key <path>` | generate the Ed25519 desired-state signing key, or print its public form |

Global options: `--file <path>`, `--lock <path>`, `-C/--dir <path>`, `--json`,
`-v/--verbose`, `--no-color`, `-h/--help`.

Exit codes: `0` success, `1` usage/manifest, `2` build failure, `3` container/tool
failure, `4` reproducibility mismatch, `5` verification failure, `130` interrupted.

## Cloud deploy

`narwhal deploy` sends a project to a Linux host you already run. The host and
the OCI registry are yours. narwhal has no provider integration: it does not
create, size, address, firewall, or name the host, and it makes no cloud
provider API calls. The design lives in `docs/cloud.md`, and the extension
seams are listed under [Plug points](docs/cloud.md#5-plug-points).

### Manifest configuration

Cloud targets are declared in `narwhal.toml`. The loader accepts exactly these
keys (anything else is a load error):

```toml
[cloud]
image_registry = "registry.example.com"  # required for deploy
state_registry = "state.example.net"     # optional, defaults to image_registry
signing_key = "~/.config/narwhal/keys/prod.pem"   # Ed25519 desired-state key
default_target = "prod"                  # target used when --target is omitted

[cloud.targets.prod]
provider = "aws"                # identity label only: aws, digitalocean, or gcp
region = "us-east-1"            # identity label, non-empty
arch = "amd64"                  # amd64 or arm64
selector = { stack = "prod" }   # required, non-empty table of strings
ingress = [                     # optional declared ingress, signed but not applied
  { protocol = "tcp", port = 8080, source = ["203.0.113.0/24"] }
]
public_address = "203.0.113.10"  # optional, informational only
firewall_id = "sg-0123"          # optional, informational only

[cloud.targets.prod.status_keys]  # optional per-host status public keys
"<16 hex key id>" = "base64(32-byte public key)"  # id must match the key
```

`provider`, `region`, `arch`, and `selector` are signed identity labels. They
derive the target id and registry paths. They do not select a provider adapter,
because there is no adapter to select.

### Operator flow

```sh
narwhal keys generate --out ~/.config/narwhal/keys/prod.pem
narwhal deploy --target prod          # build, push, sign, publish, wait
narwhal rollback --target prod        # republish the active generation as a new one
narwhal targets                       # list targets and their registry paths
narwhal status --target <target_id>   # fetch and verify signed host status
```

Before the host can converge, it needs rootless podman, the `narwhal` user with
lingering enabled, `agent.toml`, boot pins, an effective trust set, a status
key, and the systemd user units. narwhal does not create those. See
`docs/cloud.md` for the paths and the host setup contract.

`deploy` without `--target` and without `cloud.default_target` behaves exactly
like `narwhal up`. With a target it maps the target arch to a build system
(`amd64` to `x86_64-linux`, `arm64` to `aarch64-linux`, which must be in
`build.systems`), builds and pushes every service image to the image registry,
reads the current desired artifact to pick the next generation (one more than
the current one, or the value of `--generation`, which must be higher than the
current generation), signs the payload, publishes it under `g<n>` and then
`desired` tags, re-reads `desired` to detect a concurrent deploy, and waits for
the target's signed status to report the generation. `--no-wait` skips the
wait, and `--wait <seconds>` bounds it (default `deploy.wait_seconds`).
`--dry-run` builds and pushes the images but stops before signing anything.
`--build` forces a rebuild, `--no-build` skips building.

Publishing is fail-closed when the generation tag is rejected. If the registry
refuses to overwrite an existing `g<n>` tag, the publisher re-reads that tag and
succeeds only when it already holds the digest being published. Otherwise the
deploy fails with exit 5 rather than moving `desired`. Atomic allocation needs
immutable generation tags: true mutual exclusion requires the registry to
reject overwrites of `g<n>` tags, as with ECR, Harbor, or Artifact Registry
rules. Without that policy, concurrent deploys are detected by the re-read but
not prevented.

`rollback` republishes a previously verified generation as a new, higher
generation. The `desired` tag never moves backwards, so the host never sees a
replay. The default source is the active generation named by the target's
signed status, and `--to-generation <n>` selects an explicit source. Without a
signed active generation and without `--to-generation`, it fails with exit 5
and asks for `--to-generation`. As with deploy, `--no-wait` skips the status
wait, `--wait <seconds>` bounds it, and `--dry-run` prints the plan without
publishing.

`status` reads the host agent config (`--config`, default
`/etc/narwhal/agent.toml`), verifies the signed status artifact against the
target's registered status public keys, and prints a table or `--json`
document. `--target` must equal the derived target id. `--watch` re-fetches
every five seconds.

Registry credentials come from the environment: `NARWHAL_REGISTRY_USERNAME`,
`NARWHAL_REGISTRY_PASSWORD`, `NARWHAL_REGISTRY_TOKEN`,
`NARWHAL_REGISTRY_CREDENTIAL_HELPER`, and `NARWHAL_REGISTRY_INSECURE` for the
state registry, and the same five names under `NARWHAL_IMAGE_REGISTRY_` for the
image registry. When both registries are the same endpoint and no image
credentials are set, the state-registry credentials are reused.

### Trust model

The desired artifact is signed by the operator's Ed25519 key, and the host
verifies it against its effective trust set before acting on it. Status comes
back as a signed artifact from the host, verified against the target's
registered status public keys. The v1 deploy path omits the payload trust
array, so an ordinary deploy leaves the host's trust set unchanged. Rotation
requires a dual-signed payload from a signer outside the operator deploy path.

### v1 limitations

- The operator verifies prior artifacts with its own signing key only.
- The payload omits the trust array, so deploy never rotates trust.
- Deploy rejects prebuilt services: it will not push an image it did not build.
- Deploy rejects service subsets: the payload requires an image for every
  service in the manifest, so `deploy api` fails when the project has more
  services.
- Firewall reconciliation and DNS are not implemented. Deploy only warns when
  published host ports and target ingress rules do not match.

## Development

```sh
nix develop              # .NET 11 SDK, clang, linker
dotnet test tests/Narwhal.Tests --nologo
dotnet format src/Narwhal/Narwhal.csproj
dotnet format tests/Narwhal.Tests/Narwhal.Tests.csproj
dotnet publish src/Narwhal -c Release -r linux-x64 -o artifacts/aot
```

Formatting is a gate in CI: `dotnet format --verify-no-changes` for each
project and `nix fmt -- --check .` for the Nix files. Run `dotnet format` and
`nix fmt` before pushing.

The AOT publish produces `artifacts/aot/narwhal`, a self-contained binary.

A fully static `static-pie` build with no interpreter is available for portable
artifacts: `nix build .#musl` produces `result/bin/narwhal`, and
`nix develop .#musl` provides the musl cross linker plus the
`nix/musl-cc.sh` wrapper for iterative
`dotnet publish src/Narwhal -c Release -r linux-musl-x64 -p:StaticExecutable=true -p:CppCompilerAndLinker=$PWD/nix/musl-cc.sh`
runs.

Design notes:

- The TOML parser and lock serializer are hand-written / source-generated so
  trimming and AOT need no reflection.
- Manifests are searched upward from the working directory, like `cargo`.
- Container and volume names carry `io.narwhal.project` / `io.narwhal.service`
  labels, so narwhal only ever touches its own resources.
- `up` reuses the host platform's lock entry when its attr matches and the store
  path exists, and rebuilds that platform otherwise.

## License

MIT
