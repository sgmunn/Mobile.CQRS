# Git-backed knowledge graph

Each request to change a node gets one immutable Git file. Two people can comment on the same node from the same starting revision, merge their branches with ordinary Git, then rebuild both comments and their provenance in a fresh clone. Mobile.CQRS executes the typed commands. SQLite holds the disposable query tables.

## Run the example

With .NET 10, Git and native SQLite installed, run this from the solution root.

```sh
demo_dir=$(mktemp -d)
dotnet run --project Samples/GitKnowledgeGraph -- demo "$demo_dir"
```

The demo creates two nodes and a backlink, forks a topic branch, and records a comment and a proposed name on each branch. It merges them, rebuilds a fresh clone, and prints both comments and both proposed names. A final command resolves the name. The output includes the merged commit, node IDs and resolved commit so you can inspect either point in history.

To inspect the conflict as it was before resolution, use the printed merge hash and graph node ID in the commands below. Use the library node ID for the backlink query.

```sh
git -C "$demo_dir/clone" switch --detach MERGE_HASH
dotnet run --project Samples/GitKnowledgeGraph -- rebuild "$demo_dir/clone" "$demo_dir/at-merge.db"
dotnet run --project Samples/GitKnowledgeGraph -- conflicts "$demo_dir/at-merge.db" GRAPH_NODE_ID
dotnet run --project Samples/GitKnowledgeGraph -- comments "$demo_dir/at-merge.db" GRAPH_NODE_ID
dotnet run --project Samples/GitKnowledgeGraph -- backlinks "$demo_dir/at-merge.db" LIBRARY_NODE_ID
dotnet run --project Samples/GitKnowledgeGraph -- history "$demo_dir/projection.db" GRAPH_NODE_ID
```

## What a command records

`commands/v1/<command-id>.json` holds the typed request, target node, requester, UTC request time, exact Git commit they observed, and an optional reason or reference. The same file contains either the emitted event or a refusal code. For example, a rename issued while two different names are visible produces a durable `name-resolution-required` refusal. The author's text explains why they asked. The recorded outcome explains what the graph did. The requester field is supplied by the caller.

Prepare a request against the revision the caller actually viewed. Supply its full commit hash as `observedCommit` when working from an earlier checkout. Omitting it captures the branch head at preparation time. Keep that exact request for retries. The command ID also identifies the comment or other single effect. Accepted events use the request's ID and timestamp, so two disconnected branches accepting the same frozen request create identical files.

```csharp
var request = endpoint.Prepare(new AddComment(nodeId, "The backlink works."), "Lin", "review 8");
CommandRecord receipt = endpoint.Submit(request);
endpoint.Submit(request); // returns the stored outcome, even after later commits
```

Submitting the same ID with changed intent, author, rationale or base fails. If two disconnected repositories accepted different payloads under one ID, Git reports a file conflict. Taking one side would discard a parent's immutable record, so rebuild rejects that merge. Writers use a private clone and a compare-and-swap push. After a race the writer keeps the original observed commit when deciding a previously unseen request.

## How a merge reads

The sample borrows the union of immutable operations from git-bug. Per-node histories use a logical clock one greater than the maximum visible on the node at the observed commit, including refusals. Concurrent ties sort by command ID. This gives a reproducible display order while keeping the name decision explicit. [git-bug operation-based CRDT](https://github.com/git-bug/spec#operation-based-crdt)

| Edits since the fork | Result after Git merge and replay |
| --- | --- |
| Add two comments to one node | Both comments appear exactly once, with their respective authors, reasons and bases. |
| Add links to two different targets from one node | Both links appear. Identical relationships occupy one edge while the original requests remain in history. |
| Propose different names for one node | Both commands and their outcomes survive. The current name is NULL. The conflicts query returns the active proposals with provenance. |
| Resolve both name proposals | A new `ResolveName` identifies the contender IDs and supplies the chosen name. It supersedes exactly those observed proposals. A concurrent, unseen proposal remains a contender. |
| Retire B while another branch links A to B | Git can merge both records. Graph validation rejects the dangling link and rolls back the entire projection rebuild, including its audit tables. |

An accepted name records the proposal IDs it supersedes. Sequential renames replace the name their author saw. Concurrent proposals with identical text agree on a value. Concurrent proposals with different text require explicit resolution. Retirement removes a node and its outgoing links from the live graph. All command records remain available in its history.

## Scope and verification

Rebuild reads the committed tree from a full clone, checks append-only files across merge parents, verifies receipts against their recorded base, and applies the saved effects. SQLite is rebuilt in a single transaction. A legacy graph containing `batches/` still rebuilds with the original linear event-stream reader. New command histories and legacy event batches occupy separate repositories because the older records cannot supply the original request or its author.

The adapter uses local bare Git endpoints, scans retained records and clones for writes. The following filter runs the legacy batch and command-format integration tests.

```sh
dotnet test Mobile.CQRS.sln --filter FullyQualifiedName~GitKnowledgeGraph
```

The fresh-clone command test removes the origin, the offline peer and the merge checkout before rebuilding. It checks the two comments, both authors and reasons, their shared observed revision, and the backlink. Other tests cover concurrent writers, duplicate identities, refusal receipts, resolution, late delivery and rollback on a dangling link.
