# Narwhal CLI acceptance map

Concrete Given/When/Then scenarios for every command, exit code and known failure
path. `Test` names are `tests/Narwhal.Tests/<File>.cs::<Method>`; `GAP` means no
test covers the scenario yet. This is a map, not an essay.

Run: `nix develop -c dotnet test tests/Narwhal.Tests --nologo`
Current suite: 943 passed / 3 skipped / 0 failed (e2e registry tests self-skip).

The local-registry e2e is opt-in and self-skips without podman, curl, jq, or a
pullable `registry:2` image; it may pull that image once and only serves over
loopback:
`NARWHAL_E2E_REGISTRY=1 nix develop -c dotnet test tests/Narwhal.Tests --nologo --filter FullyQualifiedName~LocalRegistryPushTests`,
or directly: `nix develop -c bash tests/e2e/local-registry-push.sh`.

## CI/CD workflows

| Workflow | Covers |
| --- | --- |
| `ci.yml` | analyzer and `dotnet format` / `nix fmt` gates; unit tests; native AOT build and smoke test; podman example build, verify, up, ps, down |
| `e2e.yml` | local-registry push and concurrent-push scripts against a real registry; fails rather than skips when prerequisites are missing |
| `docker.yml` | docker example: build, verify, push to a local registry (the pushed `config.digest` equals the locked id), up, ps, down |
| `release.yml` | tag-triggered x64 and arm64 AOT builds, smoke tests, GitHub release upload |
| `flake-check.yml` | weekly `nix flake update`, build, and unit tests; opens an issue on failure |

## Exit codes

| Code | Contract | Covered by |
| --- | --- | --- |
| 0 | success, including "nothing to do" paths | `MultiPlatformIntegrationTests.cs::BuildsVerifiesPlansPushesAndRunsEveryConfiguredSystem` (build, plan, verify, up), `PushesWhenTheLockedStorePathIsADirectory` (build, push), `PushLeavesTheTagOnTheHostForEitherSystemOrder` (push) |
| 1 | usage, manifest, or configuration error | `MultiPlatformIntegrationTests.cs::SelectingOneSystemBuildsAndLocksOnlyThatSystem` (unknown `--system`), `MultiPlatformIntegrationTests.cs::UpFailsWhenTheHostIsNotConfigured` (host not configured), `MultiPlatformIntegrationTests.cs::PushRefusesPrebuiltServices` (prebuilt push), `ManifestRuntimeTests.cs::RejectsAnUnknownRuntime` (unknown `runtime`; through `App.Main`: GAP); parser/loader units cover the messages but not `App.Main` returning 1: missing manifest, invalid TOML, unknown service, unknown flag, missing option value, no command: GAP |
| 2 | build failure (`BuildException`) | GAP (no test drives a failing nix build through `App.Main`) |
| 3 | container runtime/tool/process failure | `MultiPlatformIntegrationTests.cs::DriftedLockImageIdBlocksPushBeforeAnyPush`, `MultiPlatformIntegrationTests.cs::StaleLockAttrBlocksPush`, `MultiPlatformIntegrationTests.cs::RestoreFailureDoesNotMaskTheOriginalPushFailure`, `MultiPlatformIntegrationTests.cs::PushRequiresALockEntryForTheSelectedService`; missing container and missing tool: GAP |
| 4 | reproducibility mismatch | `MultiPlatformIntegrationTests.cs::LockedBuildReportsEveryMissingAndDriftingPlatform`, `MultiPlatformIntegrationTests.cs::VerifyReportsDriftForOnePlatform`, `DockerRuntimeIntegrationTests.cs::VerifyReportsAFailedRowWhenDockerLoadFails` (docker load failure during verify); missing lock: GAP |
| 130 | interrupted (Ctrl-C / cancellation) | GAP |

## runtime selection

| Scenario | Given / When / Then | Test |
| --- | --- | --- |
| default podman | Given no `runtime`; When loaded; Then `Runtime` is `podman` and the context builds a `PodmanClient` | `ManifestRuntimeTests.cs::DefaultsToPodman`, `ManifestRuntimeTests.cs::ContextBuildsTheClientNamedByTheManifest` |
| docker selection | Given `runtime = "docker"`; When loaded; Then `Runtime` is `docker` and the context builds a `DockerClient` | `ManifestRuntimeTests.cs::LoadsDockerRuntime`, `ManifestRuntimeTests.cs::ContextBuildsTheClientNamedByTheManifest` |
| unknown runtime | Given `runtime = "containerd"`; When loaded; Then `ManifestException` names `runtime` and the value; `App.Main` exit 1: GAP | `ManifestRuntimeTests.cs::RejectsAnUnknownRuntime` |
| non-string runtime | Given `runtime = 1`; When loaded; Then `ManifestException` names `runtime` | `ManifestRuntimeTests.cs::RejectsANonStringRuntime` |
| lock stores config digest | Given a docker build; When the lock is written; Then `image_id` is the docker-archive config digest, not the daemon id | `DockerRuntimeIntegrationTests.cs::PushTagsAndPushesTheDockerResolvableManifestId` |
| docker reports manifest digest | Given a docker build; When the host archive is loaded; Then the daemon id differs from the locked config digest | `DockerRuntimeIntegrationTests.cs::PushTagsAndPushesTheDockerResolvableManifestId` |
| docker push tags daemon id | Given a docker build; When push; Then the daemon-reported id is tagged and pushed, since docker cannot push a bare id | `DockerRuntimeIntegrationTests.cs::PushTagsAndPushesTheDockerResolvableManifestId`, `DockerClientTests.cs::PushTagsTheImageIdAndPushesTheDestination` |
| load warning skipped | Given a docker host load; When build runs; Then no "loaded as" warning is printed for the config-vs-manifest digest difference | `DockerRuntimeIntegrationTests.cs::PushTagsAndPushesTheDockerResolvableManifestId` |
| reconcile podman-only | Given `runtime = "docker"`; When `reconcile` runs; Then the agent path still drives podman and ignores `runtime` | GAP (source: `Reconcile/ContainerRuntime.cs` is podman-only) |
| client op parity | Given the docker client; When network/volume/run/load/inspect/ps/logs/state/health/manifest/volume commands run; Then they issue the docker argument forms | `DockerClientTests.cs::EnsureNetworkInspectsThenCreatesWithTheProjectLabel`, `EnsureVolumeInspectsThenCreatesWithTheProjectLabel`, `RunPinsEveryDockerFlagFromTheManifest`, `LoadParsesADockerImageNameAndRetagsIt`, `LoadParsesALoadedImageIdAndRetagsIt`, `ImageQueriesUseDockerInspect`, `ListParsesDockerNdjsonAndHealthStatus`, `LogsRunsOncePerContainerWithTheRequestedFlags`, `ManifestCreateAndPushRebuildTheListAtTheDestination`, `ManifestPushOmitsInsecureForARemoteRegistry`, `StateAndHealthUseTheDockerInspectFormats`, `ContainerInspectDrivesExistsAndForceRemoval`, `VolumeListAndRemovalUseDockerVolumeCommands` |

## init

| Scenario | Given / When / Then | Test |
| --- | --- | --- |
| fresh scaffold | Given an empty directory; When `narwhal init`; Then exit 0 and `narwhal.toml`, `flake.nix`, `.gitignore` exist | GAP |
| explicit target and name | Given a parent directory; When `narwhal init app --name acme`; Then files land in `app/` with `name = "acme"` | GAP |
| refuse overwrite | Given an existing `narwhal.toml`; When `narwhal init`; Then exit 1 mentioning `--force` | GAP |
| force overwrite | Given an existing manifest; When `narwhal init --force`; Then exit 0 and the template replaces the file | GAP |
| custom narwhal ref | Given `--narwhal-ref github:owner/repo`; When init; Then `flake.nix` contains that input URL | GAP |
| derived name | Given a directory such as `My App`; When init; Then the project name is sanitised to `my-app` | GAP |

## plan

| Scenario | Given / When / Then | Test |
| --- | --- | --- |
| human table | Given a manifest and lock; When `narwhal plan`; Then one row per service/system shows attr, image, status and digest | GAP |
| status values | Given no lock / a lock missing a platform / a stale attr / a matching lock; When plan; Then status is `new` / `missing-platform` / `stale` / `locked` | GAP |
| JSON shape | Given two systems; When `plan --json`; Then `project`, `manifest`, `lock`, `lock_stale`, `systems[]`, `services[].platforms.<system>{platform,attr,status,digest,...}` are present | `MultiPlatformIntegrationTests.cs::BuildsVerifiesPlansPushesAndRunsEveryConfiguredSystem` |
| prebuilt row | Given a prebuilt service; When plan; Then its row says `prebuilt` and has no platform entries | GAP |
| dependency order | Given `web -> api -> db`; When plan; Then rows are ordered `db`, `api`, `web` | `ManifestTests.cs::OrdersDependenciesBeforeDependents` (ordering primitive only) |
| stale manifest warning | Given a lock whose manifest hash differs; When plan; Then a `warn` names the manifest and suggests `narwhal build` | GAP |
| no lock | Given no lock file; When plan; Then exit 0 and a note that build pins hashes | GAP |
| refresh | Given `--refresh`; When plan; Then each distinct flake is queried with `nix flake metadata` and shown | GAP |

## build

| Scenario | Given / When / Then | Test |
| --- | --- | --- |
| build every service/system | Given a manifest with two systems; When `narwhal build`; Then both archive ids are locked, only the host archive is loaded, exit 0 | `MultiPlatformIntegrationTests.cs::BuildsVerifiesPlansPushesAndRunsEveryConfiguredSystem` |
| selected system | Given two systems; When `build --system aarch64-linux`; Then only that attr is built and only that platform is locked | `MultiPlatformIntegrationTests.cs::SelectingOneSystemBuildsAndLocksOnlyThatSystem` |
| unknown system | Given `--system mips-linux`; When build; Then exit 1 and the configured systems are named | `MultiPlatformIntegrationTests.cs::SelectingOneSystemBuildsAndLocksOnlyThatSystem` |
| locked drift | Given a lock missing one platform and a drifted nar hash; When `build --locked`; Then exit 4 and both failures are listed | `MultiPlatformIntegrationTests.cs::LockedBuildReportsEveryMissingAndDriftingPlatform` |
| locked success | Given a complete matching lock; When `build --locked`; Then exit 0 without rewriting the lock | GAP |
| build failure | Given nix exits non-zero; When build; Then exit 2, `BuildException` detail is indented, and no lock is written | GAP |
| no buildable services | Given only prebuilt services; When build; Then exit 0 with "no buildable services" | GAP |
| prebuilt filtering | Given a mix of prebuilt and buildable services; When build; Then nix is only invoked for the buildable ones | GAP |
| directory store artifact | Given nix reports a directory containing `tarball`; When build/push; Then `ResolveArtifact` finds the archive | `MultiPlatformIntegrationTests.cs::PushesWhenTheLockedStorePathIsADirectory` |
| docker host load | Given `runtime = "docker"` and a host system; When `build`; Then the host archive loads, no config-vs-manifest warning prints, and exit is 0 | `DockerRuntimeIntegrationTests.cs::PushTagsAndPushesTheDockerResolvableManifestId` |
| lock covers all systems | Given a build for a subset of systems; When the lock is written; Then `manifest_sha256` is cleared | `MultiPlatformIntegrationTests.cs::IncompleteCoverageClearsTheManifestHash` |
| migration write-back | Given a v1 lock; When build/up reuses it; Then a v2 lock is written | `MultiPlatformIntegrationTests.cs::ReusableUpPersistsAVersionOneMigration`, `LockFileTests.cs::MigratesVersionOneUsingTheAttrSystem` |
| --no-load | Given `--no-load`; When build; Then archives are not handed to podman | `MultiPlatformIntegrationTests.cs::LockedBuildReportsEveryMissingAndDriftingPlatform` (flag accepted), full assertion: GAP |
| --rebuild | Given `--rebuild`; When build; Then nix receives `--rebuild` and the lock is refreshed | GAP |
| lock write is atomic | Given a killed process mid-save; When the lock is read; Then no partial JSON is visible | GAP (`LockFileTests.cs::SavesAndLoadsVersionTwoDeterministically` covers only the happy path) |

## up / deploy

| Scenario | Given / When / Then | Test |
| --- | --- | --- |
| deploy spec | Given `narwhal deploy`; When parsed and looked up; Then it resolves to its own `deploy` spec whose usage names `--target` | `CommandLineTests.cs::ResolvesDeployToItsOwnSpec`, `DeployCommandTests.cs::DeployWithoutTargetResolvesToTheDeploySpec` (parser only; dispatch to `up` without a target: GAP) |
| up rejects --target | Given `up --target prod`; When parsed; Then a usage error names the unknown option `--target` | `DeployCommandTests.cs::DeployCommandLineTests.UpRejectsTarget` (parser; through `App.Main` exit 1: GAP) |
| deploy parse | Given `deploy api --target prod --dry-run --generation 7 --no-wait --no-build`; When parsed; Then the positional and every cloud option are captured | `DeployCommandTests.cs::DeployCommandLineTests.DeployParsesItsTargetAndCloudOptions` |
| first deploy | Given no current desired artifact; When deploy runs; Then generation 1 is published as `g1` then `desired`, exit 0 | `DeployCommandTests.cs::GivenNoCurrentArtifactWhenDeployRunsThenGenerationIsOne` |
| generation advance | Given current generation 41; When deploy runs; Then it publishes 42 | `DeployCommandTests.cs::GivenGeneration41WhenDeployRunsThenGenerationIs42` |
| generation conflict | Given current generation 41; When `--generation 41`; Then exit 5 and nothing is published | `DeployCommandTests.cs::GivenGeneration41WhenDeployIsAskedFor41ThenItFailsWithExitFive` |
| explicit next generation | Given current generation 41; When `--generation 42`; Then 42 is published | `DeployCommandTests.cs::GivenGeneration41WhenDeployIsAskedFor42ThenItPublishes42` |
| dry run withholds artifact | Given `--dry-run`; When deploy runs; Then the images are built and pushed, nothing is signed or published, exit 0 | `DeployCommandTests.cs::GivenADryRunWhenDeployRunsThenNoArtifactIsPublished` |
| dry run skips build | Given `--dry-run --no-build`; When deploy runs; Then images are not built but are still pushed | `DeployCommandTests.cs::GivenADryRunWithNoBuildWhenDeployRunsThenImagesAreNotBuilt` |
| publish order | When deploy publishes; Then the `g<n>` tag is pushed before `desired` | `DeployCommandTests.cs::GivenPublishWhenDeployRunsThenTheGenerationTagIsPushedBeforeDesired` |
| recheck race | Given the re-read `desired` digest differs from the published one; When deploy runs; Then exit 5 `generation_conflict` | `DeployCommandTests.cs::GivenARecheckMismatchWhenDeployRunsThenItFailsWithExitFive` |
| status wait timeout | Given the target never reports the generation; When deploy waits; Then exit 3 | `DeployCommandTests.cs::GivenAStatusWaitTimeoutWhenDeployRunsThenItFailsWithExitThree` |
| empty status keys | Given a target without `status_keys`; When deploy waits; Then exit 5 naming `status_keys` and the status is never awaited | `DeployCommandTests.cs::GivenTargetsWithoutStatusKeysWhenDeployWaitsThenItFailsWithExitFive` |
| --no-wait | Given `--no-wait`; When deploy runs; Then exit 0 and the status is never awaited | `DeployCommandTests.cs::GivenNoWaitWhenDeployRunsThenTheStatusIsNeverAwaited` |
| ingress mismatch warnings | Given published host ports and ingress rules that do not match; When deploy runs; Then both directions of the mismatch are emitted as warnings | `DeployCommandTests.cs::GivenUnmatchedPortsAndIngressWhenDeployRunsThenBothWarningsAreEmitted` |
| unknown target | Given `--target nope`; When deploy; Then a usage error names the known targets | `DeployCommandTests.cs::GivenAnUnknownTargetWhenDeployRunsThenItFailsWithAUsageError` |
| missing key file | Given a `cloud.signing_key` path that does not exist; When deploy; Then a usage error names the signing key | `DeployCommandTests.cs::GivenAMissingSigningKeyFileWhenDeployRunsThenItFailsWithAUsageError` |
| target arch not built | Given the target arch's system is absent from `build.systems`; When deploy; Then a usage error names the system and the configured ones | `DeployCommandTests.cs::GivenATargetArchTheManifestDoesNotBuildWhenDeployRunsThenItFailsWithAUsageError` |
| prebuilt rejection | Given a prebuilt service; When deploy; Then a usage error names the service and says v1 cannot push it | `DeployCommandTests.cs::GivenAPrebuiltServiceWhenDeployRunsThenItFailsWithAUsageError` |
| subset rejection | Given images resolved for fewer services than the manifest has; When the payload is built; Then it fails because a manifest service has no resolved image | `DesiredPayloadBuilderTests.cs::ServiceWithoutResolvedImageFailsClosed` (payload-builder rule; positional service subsets through `deploy`: GAP) |
| host not configured | Given `build.systems` excludes the host; When `up`; Then exit 1 names the host and the fix | `MultiPlatformIntegrationTests.cs::UpFailsWhenTheHostIsNotConfigured` |
| dependency closure | Given `up api` and `api` depends on `db`; When up; Then `db` is started too, dependencies first | GAP |
| network and volumes | Given named volumes; When up; Then the project network and named volumes exist before `run` | GAP |
| health wait | Given a healthcheck; When up; Then it polls health and fails on `unhealthy` or timeout | GAP |
| --no-build | Given an unloaded image; When `up --no-build`; Then exit 3 naming the missing image; with the image loaded it starts | GAP |
| conflicting flags | Given `up --build --no-build`; When up; Then exit 1 | GAP |
| prebuilt pull | Given a prebuilt service whose image is absent; When up; Then podman pulls it once | GAP |
| reuse host lock | Given a matching host entry whose store path exists; When up; Then the archive is reused instead of rebuilt | GAP (only the resulting lock write is covered) |
| --wait bounds | Given `--wait -1` or `--wait 99999`; When up; Then exit 1 before touching podman | GAP |
| JSON result | Given `up --json`; When up; Then the trailing `ps` JSON shape is emitted | GAP |

## rollback

| Scenario | Given / When / Then | Test |
| --- | --- | --- |
| default active source | Given desired generation 5 and signed status active generation 7; When rollback runs; Then g7 is republished as generation 8 with `previous` naming g7's payload and manifest digests | `RollbackCommandTests.cs::GivenDesiredGenerationFiveAndActiveGenerationSevenWhenRollbackRunsThenItRepublishesG7AsGeneration8` |
| explicit source | Given desired generation 5 and `--to-generation 3`; When rollback runs; Then g3 is republished as generation 6 with `previous` naming g3 | `RollbackCommandTests.cs::GivenToGenerationThreeWhenRollbackRunsThenTheSourceIsG3` |
| no active generation | Given no signed status and no `--to-generation`; When rollback runs; Then exit 5 `no_active_generation` and nothing is published | `RollbackCommandTests.cs::GivenNoActiveGenerationAndNoToGenerationWhenRollbackRunsThenItFailsWithExitFive` |
| missing source generation | Given status names active generation 7 but `g7` is absent from the registry; When rollback runs; Then exit 5 `source_generation_missing` naming `g7` | `RollbackCommandTests.cs::GivenAStatusActiveGenerationWithoutItsTagWhenRollbackRunsThenItFailsWithExitFive` |
| generation is max+1 | Given desired generation 9 above status active 4; When rollback runs; Then generation 10 is published from g4 | `RollbackCommandTests.cs::GivenTheDesiredArtifactAboveTheActiveStatusWhenRollbackRunsThenTheNewGenerationIsMaxPlusOne` |
| previous reference contents | Given a rollback; When it publishes; Then `previous` carries the source generation, payload digest and manifest digest | `RollbackCommandTests.cs::GivenDesiredGenerationFiveAndActiveGenerationSevenWhenRollbackRunsThenItRepublishesG7AsGeneration8`, `GivenARollbackWhenItPublishesThenOnlyGenerationCreatedAndPreviousChange` |
| payload unchanged | Given a rollback; When it publishes; Then only `generation`, `created` and `previous` differ from the source payload and services, images, trust, deploy and agent are byte-identical | `RollbackCommandTests.cs::GivenARollbackWhenItPublishesThenOnlyGenerationCreatedAndPreviousChange` |
| publish order | When rollback publishes; Then `g<n>` is pushed before `desired` | `RollbackCommandTests.cs::GivenDesiredGenerationFiveAndActiveGenerationSevenWhenRollbackRunsThenItRepublishesG7AsGeneration8`, `GivenToGenerationThreeWhenRollbackRunsThenTheSourceIsG3` (pushed-tag sequence assertions) |
| race conflict | Given the re-read `desired` digest differs from the published one; When rollback runs; Then exit 5 `generation_conflict` | `RollbackCommandTests.cs::GivenAPublishRaceWhenRollbackRunsThenItFailsWithExitFive` |
| wait timeout | Given the target never reports the generation; When rollback waits; Then exit 3 | `RollbackCommandTests.cs::GivenAStatusWaitTimeoutWhenRollbackRunsThenItFailsWithExitThree` |
| empty status keys | Given a target without `status_keys`; When rollback waits; Then exit 5 naming `status_keys` | `RollbackCommandTests.cs::GivenATargetWithoutStatusKeysWhenRollbackWaitsThenItFailsWithExitFive` |
| --no-wait | Given `--no-wait`; When rollback runs; Then exit 0 and the status is never awaited | `RollbackCommandTests.cs::GivenNoWaitWhenRollbackRunsThenTheStatusIsNeverAwaited` |
| dry run | Given `--dry-run`; When rollback runs; Then nothing is published and the JSON result marks `dry_run` with the source and next generation | `RollbackCommandTests.cs::GivenADryRunWhenRollbackRunsThenNothingIsPublished` |
| unknown target | Given an unknown target name; When rollback runs; Then a usage error names the target and the known targets | `RollbackCommandTests.cs::GivenAnUnknownTargetWhenRollbackRunsThenItFailsWithAUsageError` |
| unverifiable status | Given status whose signature does not verify; When rollback runs; Then exit 5 `status_verification_failed` and nothing is published | `RollbackCommandTests.cs::GivenAnUnverifiableStatusWhenRollbackRunsThenItFailsWithExitFive` |
| CLI parse | Given `rollback --target prod --to-generation 3 --no-wait --wait 30 --dry-run`; When parsed; Then every option is captured and the command table carries `--target`, `--to-generation` and `--dry-run` | `CommandLineTests.cs::RollbackParsesItsOptions`, `RollbackIsRegisteredInTheCommandTable` |
| missing key file | Given a `cloud.signing_key` path that does not exist; When rollback; Then a usage error names the signing key | GAP |
| exit codes through `App.Main` | Given any rollback failure; When run through the CLI; Then the mapped exit code is returned | GAP (the command-level tests assert `ReconcileExitCode`/`UsageException` only) |

## keys

| Scenario | Given / When / Then | Test |
| --- | --- | --- |
| generate and export round-trip | Given a temporary path; When `keys generate --out` then `keys export-public --key`; Then exit 0, the file exists, and the key id appears in both outputs | `KeysCommandTests.cs::GivenATemporaryDirectoryWhenKeysGenerateRunsThenTheKeyRoundTrips` |
| private file mode | Given a generated key; When the file mode is checked; Then it is user read/write only (0600) | `KeysCommandTests.cs::GivenAGeneratedKeyWhenTheFileModeIsCheckedThenItIsPrivate` (skipped on Windows) |
| refuse overwrite | Given an existing key file; When generate runs again without `--force`; Then a usage error names `--force` and the file is unchanged | `KeysCommandTests.cs::GivenAnExistingKeyFileWhenGenerateRunsAgainWithoutForceThenItRefuses` |
| force overwrite | Given an existing key file; When generate runs with `--force`; Then exit 0 and the file is replaced | `KeysCommandTests.cs::GivenAnExistingKeyFileWhenGenerateRunsWithForceThenItOverwrites` |
| export missing key | Given a nonexistent path; When `keys export-public --key`; Then a usage error says the key file was not found | `KeysCommandTests.cs::GivenAMissingKeyFileWhenExportPublicRunsThenItFails` |
| no subcommand | Given `narwhal keys`; When run; Then a usage error says a subcommand is needed | `KeysCommandTests.cs::GivenNoSubcommandWhenKeysRunsThenItFails` |
| unknown subcommand | Given `keys rotate`; When run; Then a usage error names the unknown subcommand | `KeysCommandTests.cs::GivenAnUnknownSubcommandWhenKeysRunsThenItFails` |
| JSON export | Given `keys export-public` with JSON; Then `key_id` is 16 hex characters and `public_key` decodes to 32 bytes | `KeysCommandTests.cs::GivenExportPublicWhenJsonIsRequestedThenItEmitsKeyIdAndPublicKey` |
| parse | Given `keys generate --out <path>`; When parsed; Then the `out` value and `generate` positional are captured | `DeployCommandTests.cs::DeployCommandLineTests.KeysGenerateParsesItsOptions` |

## targets

| Scenario | Given / When / Then | Test |
| --- | --- | --- |
| text listing | Given two targets with `prod` as default; When `narwhal targets`; Then each name (with the default marker), target id, provider, region, arch, selector, ingress, desired and status repository paths, public address, firewall id and status key count are printed | `TargetsCommandTests.cs::GivenConfiguredTargetsWhenTargetsRunsInTextModeThenItListsTheDefaultMarkerAndFields` |
| JSON listing | Given the same manifest; When `targets --json`; Then an array carries name, default, target_id, provider, region, arch, selector, ingress, repositories and status_key_ids, and omits unset optional fields | `TargetsCommandTests.cs::GivenConfiguredTargetsWhenTargetsRunsInJsonModeThenItEmitsAnArray` |
| no cloud targets | Given a manifest without `[cloud]`; When targets; Then a usage error says no targets are configured | `TargetsCommandTests.cs::GivenAManifestWithoutCloudTargetsWhenTargetsRunsThenItFails` |
| empty targets table | Given `[cloud]` without a `targets` table; When targets; Then the same usage error | `TargetsCommandTests.cs::GivenAnEmptyTargetsTableWhenTargetsRunsThenItFails` |
| parse | Given `targets --json`; When parsed; Then `--json` is set | `DeployCommandTests.cs::DeployCommandLineTests.TargetsParsesTheJsonFlagOnly` |

## down

| Scenario | Given / When / Then | Test |
| --- | --- | --- |
| stop containers | Given running project containers; When `down`; Then each is removed and a count is reported | GAP |
| keep volumes | Given `down` without `--volumes`; Then volumes survive | GAP |
| remove volumes | Given `down --volumes`; Then project volumes are removed and counted | GAP |
| nothing running | Given no containers; When down; Then exit 0 with "nothing to stop" | GAP |
| JSON shape | Given `down --json`; Then `{project, containers_removed, volumes_removed}` is emitted | GAP |

## ps

| Scenario | Given / When / Then | Test |
| --- | --- | --- |
| list states | Given some created and some missing containers; When `ps`; Then every service shows state, health, ports and image, with `not created` as the fallback | GAP |
| JSON shape | Given `ps --json`; Then `{project, network, services[]{name,container,state,health,ports,image_id}}` is emitted | GAP |
| no command-specific flags | Given `ps --tail 10`; Then exit 1 | GAP (parser: `CommandLineTests.cs::RejectsUnknownOptionsPerCommand`) |

## logs

| Scenario | Given / When / Then | Test |
| --- | --- | --- |
| selected services | Given `logs api --tail 50 --timestamps -f`; When parsed; Then `tail`, `timestamps` and `follow` are captured for the command | `CommandLineTests.cs::SupportsEqualsSyntax`, `CommandLineTests.cs::FollowsContainersWithShortF`; forwarding to podman: GAP |
| missing container | Given a service with no container; When logs; Then exit 3 and suggests `narwhal up` | GAP |
| unknown service | Given `logs nope`; When logs; Then exit 1 lists known services | GAP |
| invalid tail | Given `--tail abc`; Then exit 1 | GAP (parser: `CommandLineTests.cs::ValidatesIntegerOptions`) |
| `--` terminator | Given `logs -- -weird-name`; Then the token is a positional, not a flag | `CommandLineTests.cs::TreatsEverythingAfterDoubleDashAsPositionals` |

## push

| Scenario | Given / When / Then | Test |
| --- | --- | --- |
| single platform | Given a lock for one selected foreign system; When push; Then that locked image id is pushed by id, not by tag | `MultiPlatformIntegrationTests.cs::PushingOneSelectedSystemPushesThatPlatformsImageId` |
| multi-arch index | Given two systems; When push; Then an empty index is created under a dedicated name, both ids added, pushed `--all --rm`, then removed | `MultiPlatformIntegrationTests.cs::BuildsVerifiesPlansPushesAndRunsEveryConfiguredSystem` |
| live registry index | Given two built platforms and a real local registry; When push; Then the remote tag is an OCI index with two entries whose config digests are the locked ids and whose platforms are amd64 and arm64 | `LocalRegistryPushTests.cs::LocalRegistryPushPublishesATwoEntryOciIndex` (opt-in: `NARWHAL_E2E_REGISTRY=1`) |
| seeded remote replaced | Given a pre-existing remote manifest list built from different images; When push and then re-push; Then the tag's `Docker-Content-Digest` differs from the seed digest each time, its entries are the freshly built images, and the local tag stays on the host image | `LocalRegistryPushTests.cs::LocalRegistryPushPublishesATwoEntryOciIndex` (opt-in: `NARWHAL_E2E_REGISTRY=1`) |
| directory store | Given the locked store path is a directory; When push; Then the contained archive is read and pushed | `MultiPlatformIntegrationTests.cs::PushesWhenTheLockedStorePathIsADirectory` |
| host tag restoration | Given either system order; When push; Then the local tag ends on the host image | `MultiPlatformIntegrationTests.cs::PushLeavesTheTagOnTheHostForEitherSystemOrder` |
| stale host attr | Given a host entry whose attr no longer matches; When foreign push; Then the previous tag is restored with a warning | `MultiPlatformIntegrationTests.cs::StaleHostAttrFallsBackToThePreviousTag` |
| host reload mismatch | Given the host reload returns a different id; When foreign push; Then the previous tag is restored with a warning | `MultiPlatformIntegrationTests.cs::HostLoadMismatchWarnsAndFallsBackToThePreviousTag` |
| drifted image id | Given the lock image id differs from the archive; When push; Then exit 3 before any push | `MultiPlatformIntegrationTests.cs::DriftedLockImageIdBlocksPushBeforeAnyPush` |
| stale attr | Given the lock attr differs from the manifest; When push; Then exit 3 before any push | `MultiPlatformIntegrationTests.cs::StaleLockAttrBlocksPush` |
| archive collected | Given the archive is gone but the locked image is loaded; When push; Then the locked id is pushed | `MultiPlatformIntegrationTests.cs::PushesLoadedImageWhenTheArchiveWasCollected` |
| multi-arch archived fallback | Given both archives are gone but both ids are loaded; When push; Then both ids make the index | `MultiPlatformIntegrationTests.cs::MultiPlatformPushFallsBackToLoadedLockedIds` |
| stale index cleared | Given a leftover index with a stale platform; When push; Then the index is rebuilt from empty | `MultiPlatformIntegrationTests.cs::PushClearsStaleManifestEntries` |
| restore failure | Given push and tag restore both fail; When push; Then exit 3 and the original push error survives | `MultiPlatformIntegrationTests.cs::RestoreFailureDoesNotMaskTheOriginalPushFailure` |
| prebuilt refusal | Given `push db` where `db` is prebuilt; When push; Then exit 1 with "does not push images it did not build" and no podman call | `MultiPlatformIntegrationTests.cs::PushRefusesPrebuiltServices` |
| missing lock entry | Given no lock entry for a selected service; When push; Then exit 3 suggests `narwhal build` | `MultiPlatformIntegrationTests.cs::PushRequiresALockEntryForTheSelectedService` |
| docker single platform | Given `runtime = "docker"` and one host platform; When push; Then the daemon-reported manifest id is tagged and pushed, exit 0 | `DockerRuntimeIntegrationTests.cs::PushTagsAndPushesTheDockerResolvableManifestId` |
| docker multi-arch index | Given `runtime = "docker"` and two built platforms; When push; Then the index is built from the daemon manifest ids, never the archive config digests | `DockerRuntimeIntegrationTests.cs::MultiPlatformPushBuildsTheIndexFromLoadedManifestIds` |
| docker collected archive | Given `runtime = "docker"` and the archive was collected; When push; Then exit 3, because docker cannot address the locked config digest | GAP |

## verify

| Scenario | Given / When / Then | Test |
| --- | --- | --- |
| all match | Given a matching lock; When `verify --no-load`; Then exit 0 and "every service reproduced" | `MultiPlatformIntegrationTests.cs::BuildsVerifiesPlansPushesAndRunsEveryConfiguredSystem` |
| one platform drifts | Given one drifted nar hash; When verify; Then exit 4 lists only that service/system | `MultiPlatformIntegrationTests.cs::VerifyReportsDriftForOnePlatform` |
| missing platform | Given a locked service missing one configured system; When verify; Then that pair is reported `missing` and exit is 4 | GAP |
| missing lock | Given no lock entries; When verify; Then exit 4 suggests `narwhal build` | GAP |
| build failure during verify | Given the docker load fails; When verify; Then the pair is listed `build failed` and exit is 4; a nix build failure: GAP | `DockerRuntimeIntegrationTests.cs::VerifyReportsAFailedRowWhenDockerLoadFails` |
| manifest changed | Given the manifest hash differs; When verify; Then a warning says attrs are verified against the old lock | GAP |
| JSON shape | Given `verify --json`; Then `{project, ok, services[]{name,system,platform,ok,detail}}` is emitted | GAP |

## version / help

| Scenario | Given / When / Then | Test |
| --- | --- | --- |
| version | Given `narwhal version`; When run; Then exit 0 and the version string is printed | GAP |
| help flags | Given `-h`, `--help`, or `help`; Then usage prints and exit is 0 without a manifest | GAP (parser: `CommandLineTests.cs::HelpDoesNotRequireACommand`) |
| command help | Given `narwhal help build`; Then that command's usage prints and exit is 0 | GAP |
| unknown command in help | Given `narwhal help nope`; Then top-level usage prints and exit is 0 | GAP |

## Global CLI and manifest failure paths

| Scenario | Given / When / Then | Test |
| --- | --- | --- |
| unknown command | Given `narwhal frobnicate`; Then exit 1 with usage | GAP (parser: `CommandLineTests.cs::RejectsUnknownCommands`) |
| unknown flag | Given a flag the command does not define; Then exit 1 with that command's usage | GAP (parser: `CommandLineTests.cs::RejectsUnknownOptionsPerCommand`, `CommandLineTests.cs::RejectsSystemOnCommandsWithoutIt`) |
| missing option value | Given `logs --tail`; Then exit 1 | GAP (parser: `CommandLineTests.cs::RejectsMissingOptionValues`) |
| unknown service | Given `build nope`; Then exit 1 lists known services | GAP |
| no command | Given no arguments; Then exit 1 "no command given" | GAP |
| upward discovery | Given a manifest in a parent and a nested cwd; When discovered; Then the parent manifest wins | `ManifestTests.cs::DiscoversManifestUpwards` |
| missing manifest | Given no `narwhal.toml` in cwd or parents; When plan; Then exit 1 suggests `narwhal init` | GAP |
| custom --file | Given `--file custom.toml`; Then that path is loaded relative to `-C` | `CommandLineTests.cs::UsesLongFileFlagWithoutStealingShortF` (parse only), loading: GAP |
| custom --lock | Given `--lock other.json`; Then that lock path is used | GAP |
| missing -C directory | Given `-C does-not-exist`; Then exit 1 | GAP |
| invalid TOML | Given a syntax error; Then exit 1 with `path:line:column` and a caret snippet | `TomlInvalidInputTests.cs::RejectsInvalidDocumentsAtTheRightPosition` (parser), CLI exit: GAP |
| duplicate key | Given two assignments to one key; Then `TomlException` names the duplicate | `TomlTests.cs::RejectsDuplicateKeys`, `TomlInvalidInputTests.cs::RejectsInvalidDocumentsAtTheRightPosition` |
| unterminated string/array | Given an unclosed quote, array, or multiline string; Then the error carries line/column | `TomlInvalidInputTests.cs::RejectsInvalidDocumentsAtTheRightPosition` |
| malformed table | Given an unclosed or conflicting header; Then the error carries line/column | `TomlInvalidInputTests.cs::RejectsInvalidDocumentsAtTheRightPosition` |
| invalid unicode escape | Given a surrogate or above-U+10FFFF escape; Then `TomlException`, never a runtime exception | `TomlInvalidInputTests.cs::RejectsUnicodeEscapesOutsideTheScalarRange` |
| dependency cycle | Given `a -> b -> a`; Then load fails naming the cycle | `ManifestTests.cs::RejectsDependencyCycles` |
| unknown dependency | Given `depends_on = ["nope"]`; Then load fails | `ManifestTests.cs::RejectsUnknownDependencies` |
| duplicate service | Given two `[[service]]` with one name; Then load fails | `ManifestTests.cs::RejectsDuplicateServiceNames` |
| no services | Given a manifest without `[[service]]`; Then load fails | `ManifestTests.cs::RejectsManifestWithoutServices` |
| unknown service key | Given `prot = [...]`; Then load fails and lists known keys | `ManifestTests.cs::RejectsUnknownKeys` |
| invalid port | Given `8080:99999`; Then load fails | `ManifestTests.cs::RejectsInvalidPorts` |
| unsupported system | Given `mips-linux`; Then load fails with the supported list | `ManifestTests.cs::RejectsUnsupportedSystemsWithTheSupportedList` |
| duplicate system | Given the same system twice; Then load fails | `ManifestTests.cs::RejectsDuplicateSystems` |
| empty systems | Given `systems = []`; Then load fails | `ManifestTests.cs::RejectsEmptySystems` |
| legacy system key | Given `build.system`; Then load fails pointing at `systems` | `ManifestTests.cs::RejectsTheLegacySystemKey` |
| plain attr, many systems | Given a plain attr and two systems; Then `AttrPath` fails naming the service and `{system}` | `ManifestTests.cs::RejectsAPlainAttrWithMultipleSystems`, `AttrPathTests.cs::PlainAttrWithMultipleSystemsNamesTheServiceAndTheFix` |
| JSON error envelope | Given any failure with `--json`; Then stdout is `{ok:false,error,exit_code}` and stderr carries the human message | GAP |
| verbose | Given `--verbose`; Then tool commands are echoed and `Detail` lines print | GAP |

## Property, table and edge-case coverage

| Area | What is asserted | Test |
| --- | --- | --- |
| TOML generated documents | 100 seeded documents built from a model round-trip to that model | `PropertyTests.cs::GeneratedDocumentsParseToTheirModel` |
| TOML reparse | 100 seeded documents parse identically twice | `PropertyTests.cs::GeneratedValidDocumentsNeverThrowOnReparse` |
| TOML values | integers (hex/octal/binary/separators/signs), floats (exponents/separators), date-times, empty containers, quoted keys, valid 8-digit `\U` escapes including the maximum scalar | `TomlInvalidInputTests.cs::ParsesEveryIntegerForm`, `ParsesFloatsWithExponentsAndSeparators`, `ParsesDateTimesAsRawTokens`, `ParsesCommentOnlyAndEmptyDocuments`, `ParsesEmptyContainersAndQuotedKeys`; `TomlTests.cs::ParsesEightDigitUnicodeEscapes`, `AcceptsTheMaximumUnicodeScalarAsASurrogatePair` |
| Lock round-trip | 30 seeded arbitrary service/platform sets survive save/load and save/load/save byte-identically | `LockFilePropertyTests.cs::ArbitraryPlatformSetsRoundTripDeterministically` |
| Lock empty | an empty lock round-trips without inventing entries | `LockFilePropertyTests.cs::AnEmptyLockRoundTripsWithoutInventingEntries` |
| Lock v1 migration | every supported system migrates from its attr, sets `NeedsMigration`, and clears it on save | `LockFilePropertyTests.cs::MigratesVersionOneForEverySupportedSystem`, `VersionTwoDoesNotNeedMigration`, `LockFileTests.cs::MigratesVersionOneAttrsWithoutASystemToTheHost`, `RejectsUnknownVersions`, `MissingLockStartsEmptyAtTheCurrentVersion` |
| Lock coverage matrix | full / missing service / missing platform / wrong attr / empty nar hash / wrong OCI platform / empty image id / empty lock / prebuilt absent / extra platform / empty store path | `LockFilePropertyTests.cs::CoverageMatrixMatchesTheLockedEvidence`, `CoverageUsesTheSubstitutedAttrForExplicitSystemAttrs`, `LockFileTests.cs::CoverageRequiresPlatformAndImageIdForEverySystem` |
| AttrPath | default attr, custom prefix, `{system}` substitution (including repeated placeholders), plain attr for one system, error for many | `AttrPathTests.cs::DefaultAttrIsPrefixSystemName`, `DefaultAttrHonoursACustomPrefix`, `SubstitutesTheSystemPlaceholder`, `SubstitutesEveryPlaceholderOccurrence`, `SubstitutesEvenWhenOnlyOneSystemIsConfigured`, `PlainAttrIsAllowedForASingleSystem`, `PlainAttrWithMultipleSystemsNamesTheServiceAndTheFix`, `TheHostSystemIsNotSpecialWhenThePlaceholderIsMissing`; `ManifestTests.cs::SubstitutesSystemInAnExplicitAttr`, `AllowsAPlainAttrForOneSystem`, `DefaultsImageAndAttributeFromProjectName` |
| ArchiveImage | `.tar`, `.tar.gz`, gzip magic, leading `./`, earlier entries, directory/Windows config paths, uppercase hex, empty manifest, missing/non-string Config, bad length/non-hex Config | `ArchiveImageTests.cs::ReadsTheImageIdFromADockerArchive`, `RejectsAnArchiveWithoutAManifest`, `RejectsMalformedManifestJsonWithABuildError`, `RejectsANonObjectManifestEntry`; `ArchiveImageEdgeCaseTests.cs::ReadsAManifestEntryWithALeadingDotSlash`, `DetectsGzipByMagicEvenWithoutTheGzExtension`, `SkipsEarlierEntriesUntilTheManifest`, `ReadsAConfigPathThatCarriesDirectories`, `ReadsAWindowsStyleConfigPath`, `LowercasesAnUppercaseConfigName`, `RejectsAnEmptyManifestArray`, `RejectsAnEntryWithoutConfig`, `RejectsAConfigThatIsNotAString`, `RejectsAConfigNameThatIsNotA64CharHexId` |

## GAP list

Command-level gaps (no `App.Main` acceptance test):

1. `init`: all scenarios (scaffold, name, overwrite guard, `--force`, `--narwhal-ref`, sanitisation).
2. `plan`: human table, every status value, prebuilt rows, stale warning, no-lock note, `--refresh`.
3. `build`: failing nix build (exit 2), `--locked` success, `--no-load` assertion, `--rebuild`, prebuilt filtering, no buildable services, atomic lock write.
4. `up`/`deploy`: dependency closure, network/volume creation, health waiting, prebuilt pull, host-lock reuse, `--no-build`, `--build`+`--no-build`, `--wait` bounds, `--json`; docker `up` at the command level; dispatch to `up` when `deploy` has no target.
5. `down`: all scenarios.
6. `ps`: human and JSON output.
7. `logs`: missing container, unknown service, podman/docker argument forwarding through the command.
8. `verify`: missing lock, missing platform row, missing nix build failure row, manifest-changed warning, `--json`.
9. `version` and `help <command>` output.
10. Global: missing manifest, invalid TOML through the CLI, unknown service, no command, `--file`, `--lock`, missing `-C`, `--json` error envelope, `--verbose`.
11. Exit codes with no end-to-end test: 2 (build failure), 130 (interrupt), 3 for missing tool/container.
12. JSON shapes not asserted: `build`, `verify`, `up`, `down`, `ps`, error envelope; `version --json` is plain text by design.
13. Runtime: unknown `runtime` through `App.Main` (exit 1), docker push with a collected archive (exit 3), and reconcile under `runtime = "docker"` (the agent path is podman-only).
14. Cloud commands through `App.Main`: `deploy`, `keys`, `targets`, `status`, and
    `rollback` exit-code mapping and manifest/config loading are exercised only
    at the command and unit level, not end to end.

Out of scope this round: fake-harness extraction and the culled cloud surface: infrastructure provisioning, cloud provider APIs, firewall reconciliation, secrets managers, remote log streaming, agent self-upgrade through deploy, multi-host, multi-region, autoscaling, TLS termination, and DNS.
