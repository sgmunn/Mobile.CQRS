using System.Globalization;
using System.Text.Json;
using Mobile.CQRS.Domain;

namespace Mobile.CQRS.Samples.GitKnowledgeGraph;

// A snapshot of one Git tree. Read the commit object, including when the checkout has local edits.
internal sealed class GraphHistory
{
    private readonly Dictionary<Guid, GraphNode> nodes = [];
    private readonly Dictionary<Guid, List<SyncEvent>> streams = [];
    private readonly Dictionary<Guid, string> receipts = [];
    private readonly HashSet<Guid> eventIds = [];

    internal IEnumerable<GraphNode> Nodes => nodes.Values;
    internal static string BatchPath(SyncBatch batch)
    {
        var position = (1L + batch.ExpectedVersion).ToString("D10", CultureInfo.InvariantCulture);
        var suffix = batch.Events.Length == 0 ? $".empty-{batch.OperationId:D}.json" : ".json";
        return $"batches/{batch.AggregateId:D}/{position}{suffix}";
    }

    internal static void CheckImmutable(string repo, string commit)
    {
        // Compare merges to every parent: choosing "ours" can silently erase an acknowledged batch.
        var rewrites = Git.Run(repo, "log", "--full-history", "--diff-merges=separate", "--no-renames",
            "--format=", "--name-only", "--diff-filter=DMT", commit, "--", "graph-id", "batches", "commands");
        if (rewrites.Length != 0)
            throw new InvalidDataException($"Graph history changed or removed an immutable file: {rewrites.Split('\n')[0]}");
    }

    internal static GraphHistory Load(string repo, string commit, CancellationToken token = default)
    {
        if (Git.Run(repo, "ls-tree", "--name-only", commit, "--", "commands").Length > 0)
            throw new InvalidDataException("This graph stores commands. Use the command API to read and extend it.");
        CheckImmutable(repo, commit);
        var history = new GraphHistory();
        var paths = Git.Run(repo, "ls-tree", "-rz", "--name-only", commit, "--", "batches");
        // Git tree order puts each node's batches in version order, with empty receipts first at a position.
        foreach (var path in paths.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            token.ThrowIfCancellationRequested();
            var batch = JsonSerializer.Deserialize<SyncBatch>(Git.Run(repo, "show", $"{commit}:{path}"));
            try
            {
                if (batch?.Events == null || BatchPath(batch) != path || !history.Accept(batch))
                    throw new InvalidDataException($"Invalid graph batch at {path}.");
            }
            catch (ConcurrencyException error)
            {
                // A gap in committed history is corruption, not a definitive rejection of a pending append.
                throw new InvalidDataException($"Discontinuous graph history at {path}.", error);
            }
        }
        return history;
    }

    internal SyncStream Read(Guid id) => streams.TryGetValue(id, out var events)
        ? new SyncStream(id, GraphNode.StreamType, events.ToArray())
        : new SyncStream(id, null, []);

    internal bool Accept(SyncBatch batch)
    {
        if (batch.OperationId == Guid.Empty || batch.AggregateType != GraphNode.StreamType)
            throw new InvalidDataException("Expected a graph node batch with an operation ID.");
        var fingerprint = SyncProtocol.Fingerprint(batch);
        if (receipts.TryGetValue(batch.OperationId, out var previous))
        {
            if (previous != fingerprint)
                throw new ConflictException("The operation ID was already used with different data.");
            return false;
        }

        var events = SyncProtocol.Decode(batch.AggregateId, batch.AggregateType, batch.Events, batch.ExpectedVersion, GraphNode.EventCodec);
        nodes.TryGetValue(batch.AggregateId, out var node);
        var version = node?.Version ?? 0;
        if (version != batch.ExpectedVersion)
            throw new ConcurrencyException(batch.AggregateId, batch.ExpectedVersion, version);
        if (events.Any(evt => eventIds.Contains(evt.Identity)))
            throw new InvalidDataException("An event ID already exists in the graph.");

        if (events.Length > 0)
        {
            if (node == null)
            {
                node = new GraphNode { Identity = batch.AggregateId };
                nodes.Add(node.Identity, node);
                streams.Add(node.Identity, []);
            }
            node.LoadFromEvents(events);
            streams[node.Identity].AddRange(batch.Events);
            eventIds.UnionWith(events.Select(evt => evt.Identity));
        }
        receipts.Add(batch.OperationId, fingerprint);
        return true;
    }
}
