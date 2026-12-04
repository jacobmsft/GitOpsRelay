# GitOpsRelay

GitOpsRelay is a universal Git signal bus for GitHub, Azure DevOps, and
unprivileged Git repositories. It normalizes webhooks and outbound Git polling
into one CloudEvents 1.0 contract so workloads can react without coupling to
SCM-specific payloads or inbound connectivity.

## Overview

- **One signal contract:** GitHub and Azure DevOps webhook events and poller
  observations normalize to the same `GitSignal`.
- **Works without installed apps:** outbound Git ref polling supports upstream,
  partner, and locked-down repositories where webhooks are unavailable.
- **Pluggable queues:** consumers can use Azure Storage Queues, Azure Service
  Bus, or local/self-hosted transports through transport-independent APIs.
- **Bring your own compute:** workloads pull messages from their chosen broker;
  they do not need public inbound endpoints.
- **Azure-ready architecture:** the host is designed for stateless deployment
  to Azure App Service or Azure Container Apps, including continuous polling
  and scheduled one-shot poll jobs.

## Architecture

The platform has two layers. The core signal bus normalizes source events,
tracks per-ref state, and publishes queue messages. An optional OpenGitOps
reconciler SDK can consume those messages and combine fast event wake-ups with
periodic drift correction. Signals pin immutable commit IDs; polling can heal
missed webhook deliveries.

The core contracts are provider-neutral. Future Azure Service Bus integration
can promote CloudEvents metadata for broker-side routing and use session keys
for ordering. Azure Storage Queues provide a lower-cost queue option. Durable
ref snapshots and distributed leases are externalized so App Service and
Container Apps replicas do not rely on local disk or process memory.

See [**PLAN.md**](./PLAN.md) for the complete design and phased roadmap.
Architecture decisions are recorded in [the ADRs](./docs/adr/), and the
canonical envelope is defined in
[`gitsignal.cloudevents.schema.json`](./docs/schema/gitsignal.cloudevents.schema.json).

## OpenGitOps alignment

The signal bus supports declarative reconciliation by carrying immutable commit
SHAs, allowing workloads to pull events automatically, and pairing event-driven
wake-ups with periodic reconciliation. The future `GitOpsRelay.OpenGitOps`
package will build on the core consumer contract and remain optional.

## Phase 0

Phase 0 establishes the CloudEvents 1.0 contract, normalization and polling
primitives, and provider-independent queue and state interfaces.

## Phase 1

Phase 1 builds the runnable relay on those contracts: Git polling (one-shot
and continuous), GitHub webhooks, Azure Tables and SQLite state, Azure Storage
Queues for production and a SQLite queue with an HTTP pull API for local
development, the client SDK and echo worker, and container and App Service
packaging. The plan's Azure Service Bus provider is deferred until a team
needs it. Azure DevOps, PR polling, routing rules and infrastructure templates
are Phase 2.

## Project layout

| Path | Responsibility | Read first |
| :--- | :--- | :--- |
| `src/GitOpsRelay.Contracts` | The `GitSignal` CloudEvent and the DTOs workers depend on, including the pull API's | `GitSignal.cs` |
| `src/GitOpsRelay.Core` | Phase 0 normalizer and ref-diff detector; `RefTransitionWriter` (publish, then save); queue and state interfaces; rules shared by all queue providers | `Queues/RefTransitionWriter.cs` |
| `src/GitOpsRelay.Polling.Git` | Reading refs (`git ls-remote` or smart HTTP) and one poll cycle per repository | `GitPollCycle.cs` |
| `src/GitOpsRelay.Providers.GitHub` | GitHub signature check and payload parsing | `GitHubWebhookParser.cs` |
| `src/GitOpsRelay.Storage.AzureTables`, `.Storage.Sqlite` | Saved per-ref state, publish reservations, (Azure only) the poll lease, and their cleanup | `AzureTableRefSnapshotStore.cs` |
| `src/GitOpsRelay.Queues.AzureStorage`, `.Queues.Sqlite` | Queue providers: send, receive, settle | `SqliteSignalQueue.cs` |
| `src/GitOpsRelay.Hosting.Azure` | Turns `GITOPSRELAY_*` settings into Azure Storage clients for the relay and worker (not in PLAN.md's layout) | `StorageClients.cs` |
| `src/GitOpsRelay.Server` | The relay: picks providers from settings and hosts `/healthz`, webhooks, polling and the pull API | `RelayHost.cs` |
| `src/GitOpsRelay.Client` | Worker SDK: run a handler, acknowledge only on success; HTTP pull consumer | `GitSignalClient.cs` |
| `samples/Sample.EchoWorker` | A worker that prints each signal | `Program.cs` |
| `tests/GitOpsRelay.Core.Tests` | Unit tests; no external resources | `GitPollCycleTests.cs` |
| `tests/GitOpsRelay.Providers.Tests` | Recorded GitHub, Git smart-HTTP and Azure settings fixtures | `GitHubWebhookParserTests.cs` |
| `tests/GitOpsRelay.IntegrationTests` | Real Git, SQLite files, separate processes and Azurite, grouped by area; helpers in `Support/` | `Relay/PullApiTests.cs` |

## How a change flows

1. **Observe.** `GitPollCycle` reads the repository's refs and its saved state,
   or `GitHubWebhookEndpoint` receives a delivery that `GitHubWebhookParser`
   interprets.
2. **Describe.** The Phase 0 `RefSnapshotDiffEngine` and `GitSignalNormalizer`
   turn each changed ref into `GitSignal`s.
3. **Publish, then save.** `RefTransitionWriter` publishes each signal once,
   then saves the new commit only if the saved version hasn't changed since it
   was read. A failed publish leaves the old commit saved, so the next attempt
   retries.
4. **Consume.** A worker receives the signal through `ISignalQueueConsumer`
   (directly or with `GitSignalClient`) and acknowledges it when done.

## Quick start: no Azure needed (SQLite)

SQLite mode keeps saved state and the queue in one local file. Workers read
the queue through the relay's HTTP pull API with a subscription token.

```powershell
$env:GITOPSRELAY_STORAGE_MODE = 'sqlite'
$env:GITOPSRELAY_REPOSITORIES__0__URL = 'https://github.com/jacobmsft/GitOpsRelay.git'
$env:GITOPSRELAY_REPOSITORIES__0__REMOTE = (Get-Location).Path
$env:GITOPSRELAY_SUBSCRIPTIONS__0__NAME = 'gitopsrelay-signals'
$env:GITOPSRELAY_SUBSCRIPTIONS__0__TOKEN = [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
dotnet run --project .\src\GitOpsRelay.Server
```

In a second terminal, with the same token:

```powershell
$env:GITOPSRELAY_PULL_URL = 'http://localhost:5000'
$env:GITOPSRELAY_PULL_TOKEN = '<the subscription token>'
dotnet run --project .\samples\Sample.EchoWorker
```

The first poll of each repository records its refs without announcing them;
commit to a branch and the worker prints the change after the next poll.

## Run with Azurite or Azure

The default storage mode, `azurite`, uses the local
[Azurite](https://learn.microsoft.com/azure/storage/common/storage-use-azurite)
emulator and creates its table and queue. Start Azurite (see [Tests](#tests)),
then:

```powershell
$env:GITOPSRELAY_REPOSITORIES__0__URL = 'https://github.com/jacobmsft/GitOpsRelay.git'
$env:GITOPSRELAY_REPOSITORIES__0__REMOTE = (Get-Location).Path
dotnet run --project .\src\GitOpsRelay.Server -- --poll-once   # or omit --poll-once to keep running
dotnet run --project .\samples\Sample.EchoWorker                # in a second terminal
```

`--poll-once` polls once and exits with code 1 if any repository couldn't
be read, after still polling the others. It then cleans up saved state
either way (see [Guarantees and limits](#guarantees-and-limits)). Without
it, the relay keeps running and serves `/healthz`. Either way, a poll checks
every repository, or only the due ones when `GITOPSRELAY_QUIET_INTERVAL` is
set, up to `GITOPSRELAY_POLL_PARALLELISM` at a time, and logs how many it
checked, how long it took and which repositories failed.

For Azure, set `GITOPSRELAY_STORAGE_MODE=azure` and both endpoints (the worker
needs only the queue endpoint). Azure mode signs in with
`DefaultAzureCredential` (your developer login locally, managed identity when
hosted) and doesn't create resources. Grant the relay **Storage Table Data
Contributor** and **Storage Queue Data Message Sender**, and the worker
**Storage Queue Data Message Processor**.

## Configuration

| Setting | Default | Meaning |
| :--- | :--- | :--- |
| `GITOPSRELAY_REPOSITORIES__<n>__URL` | required | Credential-free HTTP(S) identity of repository `n`; add `__1__`, `__2__`, ... for more |
| `GITOPSRELAY_REPOSITORIES__<n>__REMOTE` | the URL | Where to read refs: a local path, SSH remote or URL |
| `GITOPSRELAY_STORAGE_MODE` | `azurite` | `azurite`, `azure` or `sqlite` |
| `GITOPSRELAY_TABLE_ENDPOINT`, `GITOPSRELAY_QUEUE_ENDPOINT` | none | Azure mode: `https://<account>.table.core.windows.net` and `.queue.` |
| `GITOPSRELAY_TABLE_NAME`, `GITOPSRELAY_QUEUE_NAME` | `GitOpsRelayState`, `gitopsrelay-signals` | Table and queue names; in SQLite mode the queue name is also the subscription |
| `GITOPSRELAY_SQLITE_PATH` | `gitopsrelay.db` | SQLite mode's database file |
| `GITOPSRELAY_POLLING` | `true` | Run the polling scheduler; `false` for webhooks only |
| `GITOPSRELAY_POLL_INTERVAL` | `00:05:00` | Time between polls |
| `GITOPSRELAY_POLL_PARALLELISM` | `8` | Repositories checked at the same time during a poll, from 1 to 64 |
| `GITOPSRELAY_QUIET_INTERVAL` | none | How often to check a repository that hasn't changed within the busy window, for example `1.00:00:00`; unset checks every repository every poll |
| `GITOPSRELAY_BUSY_WINDOW` | `7.00:00:00` | With a quiet interval: how long after its last change a repository is still checked every poll |
| `GITOPSRELAY_REPOSITORY_RETENTION` | `7.00:00:00` | Delete a repository's saved state once no relay has polled it this long; at least one day; ignored when polling is off |
| `GITOPSRELAY_TRACKED_REFS` | `all` | `all` tracks every branch and tag; `default-branch` tracks only the branch each repository's HEAD points to, which keeps state and signals small across many repositories |
| `GITOPSRELAY_WEBHOOK_SECRET` | none | Enables `POST /webhooks/github` |
| `GITOPSRELAY_SUBSCRIPTIONS__<n>__NAME`, `__TOKEN` | none | SQLite mode: a pull API subscription (the queue name) and its bearer token, at least 32 characters |
| `GITOPSRELAY_PULL_LEASE_DURATION` | `00:00:30` | SQLite mode: how long a pulled message stays hidden before redelivery |
| `GITOPSRELAY_PULL_URL`, `GITOPSRELAY_PULL_TOKEN` | none | Worker: read through a relay's pull API instead of a queue |

Keep the webhook secret and tokens in the environment or a secret store, never
in source control. Configuration mistakes stop the relay at startup.

## GitHub webhooks

Point a GitHub App or repository webhook at `POST /webhooks/github`, signed
with `GITOPSRELAY_WEBHOOK_SECRET`. The relay checks the signature over the raw
body, then accepts only configured repositories (others get 403).

| Event | What the relay does |
| :--- | :--- |
| `push` | Publishes the before-to-after change (an all-zero commit means created or deleted) |
| `create`, `delete` | Reads that ref's current commit from `REMOTE`, since GitHub doesn't include it |
| `pull_request` | `opened`/`reopened` → `pr.opened`; `synchronize`, `edited`, `ready_for_review`, `converted_to_draft` → `pr.updated`; `closed` → `pr.merged` or `pr.closed`; other actions need no signal |
| `ping` | Acknowledges |

GitHub reports a new or deleted branch as both a push and a create or delete;
whichever arrives second finds the saved state already updated and publishes
nothing. A redelivery (same `X-GitHub-Delivery`) is published once. Bodies over
2 MiB get 413, out-of-order or concurrent changes 409, and Git, queue or
storage failures 503. GitHub must be able to reach the relay over HTTPS.

## Pull API (SQLite mode)

Endpoints live under `/v1/subscriptions/{name}` and need
`Authorization: Bearer <token>` for that subscription (401 without a valid
token, 403 for another subscription's).

| Request | Effect |
| :--- | :--- |
| `POST lease?maxMessages=1&waitSeconds=0` | Leases up to 32 messages, waiting up to 30 seconds; each has a `receipt` |
| `POST messages/{id}/complete` | Deletes the message |
| `POST messages/{id}/abandon` | Makes it visible again, after `retryDelaySeconds` if given |
| `POST messages/{id}/renew` | Extends the lease |
| `POST messages/{id}/deadletter` | Moves it aside; requires `reason` |

Settle requests send `{ "receipt": "..." }`. Settling a lease that expired and
was leased again returns 409. `HttpSignalQueueConsumer` wraps this API and
refuses plain HTTP except on loopback. Every subscription names the relay's
queue in this phase; routing signals to different subscriptions is Phase 2.

## Writing a worker

`GitSignalClient` takes any `ISignalQueueConsumer` (directly or through
`AddGitOpsRelayConsumer`). `ProcessOneAsync` deserializes a signal, runs your
handler and acknowledges only if the handler returns; an exception leaves the
message to be delivered again. It returns `false` when no message arrived.
The echo worker in `samples/` is a complete example.

Branch and tag signals carry the repository's default branch in
`data.repository.defaultBranch` (for example `refs/heads/main`) when the
remote or the webhook names it, so a worker can act only on default-branch
changes. Pull request signals don't set it yet.

## Package and deploy

**Container.** The `Dockerfile` builds with the pinned SDK and runs the relay
on the ASP.NET runtime image as its built-in non-root user, listening on port
8080. CI builds the image and checks `/healthz`. In SQLite mode, mount a
volume at `/data` to keep the database.

```sh
docker build --tag gitopsrelay .
docker run --publish 8080:8080 --env GITOPSRELAY_REPOSITORIES__0__URL=https://github.com/<owner>/<repo>.git \
  --env GITOPSRELAY_STORAGE_MODE=azure --env GITOPSRELAY_TABLE_ENDPOINT=... --env GITOPSRELAY_QUEUE_ENDPOINT=... gitopsrelay
```

**Azure App Service (Linux, .NET 10).** The `AppService` publish profile
builds a framework-dependent `linux-x64` package:

```powershell
dotnet publish .\src\GitOpsRelay.Server -p:PublishProfile=AppService
Compress-Archive .\src\GitOpsRelay.Server\bin\publish\appservice\* relay.zip
az webapp deploy --resource-group <group> --name <app> --src-path relay.zip --type zip
```

Set the `GITOPSRELAY_*` settings as app settings, turn on **Always On** so
polling keeps running, set the health check path to `/healthz`, use the
startup command `dotnet GitOpsRelay.Server.dll`, and give the app a managed
identity with the roles above. In Azure mode several instances share the work
through the poll lease; run one instance per SQLite file.

## Tests

Requires the .NET 10 SDK and `git` on `PATH`.

```powershell
dotnet test -c Release   # unit, provider, SQLite, Git and process tests
```

Tests marked `[AzuriteFact]` are skipped unless `GITOPSRELAY_TEST_AZURITE=1`
and Azurite is running. To run them locally (Node.js required):

```powershell
npm.cmd install --prefix .\.local-azurite azurite@3.37.0 --save-exact --no-audit --no-fund
.\.local-azurite\node_modules\.bin\azurite.cmd --location .\.local-azurite\data --silent --disableTelemetry --blobHost 127.0.0.1 --queueHost 127.0.0.1 --tableHost 127.0.0.1
# in another terminal
$env:GITOPSRELAY_TEST_AZURITE = '1'; dotnet test -c Release
```

CI runs everything, including the Azurite tests. Each test creates and
removes its own tables, queues, repositories and database files.

## Guarantees and limits

- **At least once.** If the relay stops after the queue accepts a signal but
  before recording the send, the signal can be delivered again. Workers should
  tolerate duplicates; the `idempotencykey` identifies a transition.
- **Polling sees snapshots.** If a branch moves A→B→C between polls, the
  signal is A→C. Webhooks report each push.
- **A broken repository doesn't slow the others.** A repository that can't be
  read is logged and checked again next poll, which still starts after the
  normal interval. Only if every check in a poll fails and some of those
  repositories weren't already failing, which suggests a new shared problem
  such as storage or the network, does the next poll start sooner, after a
  short backoff.
- **Quiet repositories are checked less often** when
  `GITOPSRELAY_QUIET_INTERVAL` is set. A repository is checked every poll for
  `GITOPSRELAY_BUSY_WINDOW` after each change a poll or webhook saved, and
  otherwise once per quiet interval, at a time picked from its ID so the
  checks spread evenly. Each successful check is recorded, so a failed check
  is retried next poll, and checks missed while the relay was stopped, or
  between `--poll-once` runs, happen on the next poll. The cost: the first
  push to a quiet repository can take up to one quiet interval to be
  reported, after which the repository is busy again. A new repository counts
  as busy for one busy window, since its first poll saves its refs. Webhooks
  report pushes immediately either way.
- **Default-branch tracking** (`GITOPSRELAY_TRACKED_REFS=default-branch`)
  saves and reports only the branch HEAD points to; polls and webhooks apply
  the same rule, and pull request signals are unaffected. Refs that stop being
  tracked, after switching modes or a default branch rename, aren't reported
  as deleted; their saved rows stay until the repository is cleaned up. A
  renamed default branch is reported as created. A repository that has
  branches but doesn't name its default branch fails to poll rather than
  guessing. Switching a repository first seen in `default-branch` mode to
  `all` reports its other existing branches and tags as created, because they
  were never saved; to avoid that, remove the repository's saved state first
  so the next poll records a new baseline.
- **Keep polling on with webhooks.** GitHub doesn't retry a delivery that gets
  409; the next poll reconciles it.
- **Private repositories over HTTPS** aren't supported yet: the HTTP reader
  sends no credentials. Use an SSH remote with keys on the host.
- **Saved state is cleaned up.** At startup, every hour and after
  `--poll-once`, the relay first records that its repositories are still
  polled, so it keeps them even after being stopped for a long time. It then
  deletes expired publish reservations and poll leases, markers for refs
  deleted more than a day ago, and everything saved for a repository no relay
  has polled within `GITOPSRELAY_REPOSITORY_RETENTION`, such as one removed
  from the configuration. If that repository returns, its first poll records
  a new baseline without announcing what changed meanwhile. In Azure, each
  table row's `Kind` column says what it is: `ref`, `baseline`, `dedup` or
  `lock`.
- **Storage Queue limits.** Messages are at most 64 KiB and expire after seven days.

## License

[MIT](./LICENSE)
