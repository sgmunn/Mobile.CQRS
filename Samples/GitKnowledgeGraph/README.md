# Git-backed knowledge graph

This .NET 10 sample uses Mobile.CQRS commands to name nodes, add directed relationships and retire nodes. Each node owns its outgoing links and has its own versioned event stream. A local bare Git repository stores the canonical history. A separate SQLite projection answers backlink queries.

## Run the fresh-clone example

With Git on PATH and the solution's usual SQLite dependency installed, run these commands from the solution root. Choose an empty directory for the demo.

```sh
dotnet run --project Samples/GitKnowledgeGraph -- demo /tmp/cqrs-graph-demo
```

The sample creates two nodes in an offline author's database, syncs them to `graph.git`, makes an independent Git clone and builds a new `projection.db`. It prints the source name, relationship and target ID for `Knowledge graph --depends-on--> Mobile.CQRS`. To repeat the rebuild from that clone and query it yourself, substitute the printed target UUID below.

```sh
dotnet run --project Samples/GitKnowledgeGraph -- rebuild /tmp/cqrs-graph-demo/clone /tmp/cqrs-graph-demo/second.db
dotnet run --project Samples/GitKnowledgeGraph -- backlinks /tmp/cqrs-graph-demo/second.db TARGET_UUID
```

Rebuild reads the checked-out commit by hash. It discovers nodes directly from Git and replaces the projection in one SQLite transaction. The fresh-clone test deletes both the origin and the author's database before the first query. The following filter runs the Git integration tests.

```sh
dotnet test Mobile.CQRS.sln --filter FullyQualifiedName~GitGraphTests
```

## What Git stores

Each accepted sync batch introduces a file such as `batches/<node-uuid>/0000000002.json`, where the number is the first event version in the batch. It contains the operation ID, expected stream version and frozen event envelopes. The committed batch also serves as the durable receipt. Retrying an identical operation succeeds even if the stream has advanced. Reusing its operation ID with different data fails.

A writer checks the receipt and expected version against one commit, appends in a private clone and pushes only if the branch still points to that commit. After a race it reads the new head and repeats the checks. The repository UUID and branch name together identify a sync endpoint. Use a separate local client database when trying another branch.

## Which branches can merge?

| Edits since the fork | Git result | Graph result |
| --- | --- | --- |
| Rename A on one branch and B on the other | Clean merge | Both names replay. |
| Rename A differently on both branches | Both add the file for A's next version. Git reports a conflict. | Picking either file drops an accepted batch from one parent. The history check rejects that resolution. |
| Retire B on one branch and add A → B on the other | Clean merge because the files belong to different nodes. | Each parent is valid. The merged graph has a dangling link, so rebuild rejects it and preserves the prior projection. |

Short-lived branches are practical for changes to distinct nodes or subgraphs. Before publishing, make a candidate merge commit on a disposable branch and run `rebuild` against that commit in a full clone. A successful replay checks stream integrity, preserves immutable batch files across both parents, and validates every live link target. The checked-out commit matters because an uncommitted merge still has the old `HEAD`.

For competing edits to the same node, start from the accepted history and apply the intended change as a new command. Two additions of different links on the same source might be safe to replay after checking the current graph. Two different names for one node need a choice. The sample detects these conflicts and leaves that choice to the caller. Force-pushing published graph branches can strand clients with an acknowledged history that no longer exists.

The adapter is sized for a proof of concept. It runs local Git processes, clones for each write and scans retained batches on reads. Shared branches need a publication check if every published tip must satisfy the graph-wide rules. Per-stream sync checks alone permit a temporary dangling target while several nodes are being imported.
