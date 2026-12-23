# MsSqlOperator.ClusterQa

Dedicated **cluster QA** suite: real HA / resilience scenarios run against a **live Kubernetes
cluster** with a deployed operator and **real SQL Server databases holding real data**. This is
not a unit or per-PR integration test — it deploys an Always On Availability Group, drives a
continuous writer and a write load through the listener, triggers failovers, and asserts
**no committed-row loss** and a **bounded write interruption**.

## Failover scenarios

| Scenario | What happens to the primary | Bound on the write interruption |
|---|---|---|
| Planned failover | the operator moves it (`failover-to` annotation) | `QA_MAX_FAILOVER_GAP_S` |
| Pod killed | `kubectl delete pod --grace-period=0 --force` | `QA_MAX_POD_KILLED_GAP_S` |
| Process frozen | `SIGSTOP` on `sqlservr`: its connections stay open, nothing answers | `QA_MAX_FROZEN_GAP_S` |
| Isolated | a NetworkPolicy denies all its traffic | `QA_MAX_ISOLATED_GAP_S` |

The interruption is the longest interval between two commits of the writer, which tries every 100 ms.
The default bounds are about twice the durations reported in
[Failure modes](../../docs/failure-modes.md), or measured since: tighten them on a cluster of your own,
raise them on a slow or shared one. The isolation needs a CNI that enforces NetworkPolicy, such as
Cilium; the scenario is skipped when the writes go on.

## Why it is separate

These scenarios need a multi-node cluster, real `mssql/server` pods (amd64), minutes of runtime,
and cluster credentials. They must never run on every PR. The project is part of
`MsSqlOperator.sln` so it is **built and format-checked** in CI, but the CI test steps only run
`MsSqlOperator.Tests` and `MsSqlOperator.IntegrationTests`, so these scenarios never execute there.
Every scenario is also guarded by `[ClusterFact]`, which **skips** unless `QA_CLUSTER=1`.

## Running it

```bash
QA_CLUSTER=1 \
QA_KUBE_CONTEXT=<context> \
QA_NAMESPACE=mssql-ha-qa \
dotnet test tests/MsSqlOperator.ClusterQa/MsSqlOperator.ClusterQa.csproj
```

Requirements on the runner: `kubectl` on PATH with access to the target context, and an operator
already installed. SQL Server is amd64-only, so the cluster must have at least one schedulable
`amd64` node (and, for *node*-fault tolerance, three — see below), with 1.5 CPU and 6 GiB to request for
the three replicas.

### Configuration (env vars)

| Var | Default | Meaning |
|---|---|---|
| `QA_CLUSTER` | _(off)_ | Master gate. `1` to run; otherwise every scenario is skipped. |
| `QA_KUBE_CONTEXT` | current | kubeconfig context to target. |
| `QA_NAMESPACE` | `mssql-ha-qa` | Namespace the QA workloads live in (wiped on teardown). |
| `QA_MAX_FAILOVER_GAP_S` | `8` | Max tolerated write interruption (s) on a planned failover. |
| `QA_MAX_POD_KILLED_GAP_S` | `35` | Same, when the pod of the primary is killed. |
| `QA_MAX_FROZEN_GAP_S` | `120` | Same, when its process is frozen. |
| `QA_MAX_ISOLATED_GAP_S` | `120` | Same, when it is cut off from the network. |
| `QA_SEED_MB` | `512` | Size of the database besides its business tables. The data volumes are 8 GiB. |
| `QA_LOAD_MB_S` | `2` | Data rewritten per second during the failovers, for about twice as much log. Nothing backs the log up: its volume (8 GiB) keeps that of the whole run. |
| `QA_STORAGE_CLASS` | _(cluster default)_ | StorageClass of the AG volumes; needed on a cluster without a default StorageClass. |
| `QA_ANTIAFFINITY` | _(off)_ | `1` spreads the replicas one per node. |
| `QA_KEEP` | _(off)_ | `1` keeps the namespace after the run for post-mortem. |

## Topology caveat (node-fault tolerance)

A faithful "survives a node loss" test needs **three schedulable amd64 nodes** so the AG replicas
land on different hosts (`requiredSelfAntiAffinity: topologyKey=hostname`). On a single-amd64-node
cluster the replicas co-locate, so the suite still validates the operator's **failover
orchestration and listener repointing** (process-level no-interruption) but cannot exercise a
physical node failure — that node is a single point of failure. On a multi-node cluster, set
`QA_ANTIAFFINITY=1` so the replicas spread one-per-node and a node fault becomes a real test.

## Assets

`assets/` holds the manifests and seed SQL (AG, AG-database membership, the in-cluster writer
probe, the write load, real-data seed) consumed by the QA fixture, and the standalone instance of the
full-text scenario, which is skipped unless the image has the Full-Text Search package.
