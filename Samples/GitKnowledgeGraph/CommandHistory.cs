using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mobile.CQRS.Domain;

namespace Mobile.CQRS.Samples.GitKnowledgeGraph;

public sealed record CommandRequest(GraphCommand Command, string Author, string ObservedCommit,
    DateTime RequestedUtc, string Reason = null);

public sealed record CommandRecord(CommandRequest Request, int Clock, GraphEvent Effect, string Refusal, Guid[] Replaces)
{
    internal bool MatchesObservedState(GraphNode observed)
    {
        if (Clock != checked(observed.Clock + 1)) return false;
        if (Effect == null)
            return !string.IsNullOrWhiteSpace(Refusal) && Replaces.Length == 0;
        var command = Request.Command;
        if (Refusal != null || Effect.AggregateId != command.AggregateId || Effect.AggregateType != GraphNode.StreamType
            || Effect.CommandId != command.Identity || Effect.Identity != command.Identity || Effect.Timestamp != Request.RequestedUtc
            || Effect.Version != observed.Version + 1)
            return false;

        var names = Effect is NodeNamed ? observed.Names.Keys.Order().ToArray() : Array.Empty<Guid>();
        if (!Replaces.SequenceEqual(names)) return false;
        return (command, Effect) switch
        {
            (NameNode name, NodeNamed named) => name.Name == named.Name && !observed.HasNameConflict,
            (ResolveName resolve, NodeNamed named) => resolve.Name == named.Name && observed.HasNameConflict
                && resolve.Contenders != null && resolve.Contenders.Order().SequenceEqual(names),
            (AddComment add, CommentAdded comment) => add.Body == comment.Body,
            (AddLink add, LinkAdded link) => add.Target == link.Target && add.Relation == link.Relation,
            (RetireNode, NodeRetired) => true,
            _ => false
        };
    }

    internal static CommandRecord Decide(CommandRequest request, GraphNode observed)
    {
        // Capture the observed register before executing a rename or resolution.
        var names = observed.Names.Keys.Order().ToArray();
        var clock = checked(observed.Clock + 1);
        try
        {
            new ExecutingCommandExecutor(observed).Execute([request.Command], 0);
        }
        catch (TargetInvocationException ex) when (ex.GetBaseException() is GraphRefusal)
        {
            return new CommandRecord(request, clock, null, ex.GetBaseException().Message, []);
        }

        var effect = (GraphEvent)observed.UncommittedEvents.Single();
        // Each sample command emits one fact. Independent delivery of a frozen request must
        // produce identical bytes, including on branches that have never seen one another.
        effect.Identity = request.Command.Identity;
        effect.Timestamp = request.RequestedUtc;
        return new CommandRecord(request, clock, effect, null, effect is NodeNamed ? names : []);
    }
}

internal sealed class CommandHistory
{
    internal static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private readonly Dictionary<Guid, CommandRecord> records = [];
    internal IEnumerable<CommandRecord> Records => records.Values;
    internal IEnumerable<GraphNode> Nodes => Records.GroupBy(record => record.Request.Command.AggregateId)
        .Select(group => GraphNode.FromRecords(group.Key, group)).Where(node => node.Version > 0);

    internal static string PathFor(Guid id) => $"commands/v1/{id:D}.json";
    internal CommandRecord Find(Guid id) => records.GetValueOrDefault(id);
    internal GraphNode Node(Guid id) =>
        GraphNode.FromRecords(id, Records.Where(record => record.Request.Command.AggregateId == id));

    internal static void ValidateRequest(CommandRequest request)
    {
        if (request?.Command == null || request.Command.Identity == Guid.Empty || request.Command.AggregateId == Guid.Empty
            || string.IsNullOrWhiteSpace(request.Author) || request.RequestedUtc.Kind != DateTimeKind.Utc
            || request.ObservedCommit == null || request.ObservedCommit.Length is not (40 or 64)
            || !request.ObservedCommit.All(char.IsAsciiHexDigitLower))
            throw new InvalidDataException("A command requires stable IDs, an author, a UTC timestamp and a full observed commit hash.");
    }

    internal static void RequireAncestor(string repo, string observed, string head)
    {
        if (Git.TryRun(repo, "merge-base", "--is-ancestor", observed, head).ExitCode != 0)
            throw new InvalidDataException($"Observed commit {observed} is outside the history of {head}.");
        if (GitGraphRemote.ReadGraphId(repo, observed) != GitGraphRemote.ReadGraphId(repo, head))
            throw new InvalidDataException("The observed commit belongs to a different graph.");
    }

    internal static CommandHistory Load(string repo, string head)
    {
        if (Git.Run(repo, "ls-tree", "--name-only", head, "--", "batches").Length > 0)
            throw new InvalidDataException("This graph uses the earlier event-batch format. Command histories require a separate repository.");
        GraphHistory.CheckImmutable(repo, head);
        var history = new CommandHistory();
        foreach (var path in Paths(repo, head))
        {
            var record = JsonSerializer.Deserialize<CommandRecord>(Git.Run(repo, "show", $"{head}:{path}"), Json);
            ValidateRequest(record?.Request);
            if (path != PathFor(record.Request.Command.Identity) || record.Replaces == null)
                throw new InvalidDataException($"Invalid command record at {path}.");
            history.records.Add(record.Request.Command.Identity, record);
        }

        // Validate each receipt against the exact state its author observed. Files at any
        // ancestor must have the same contents here because the history is append-only.
        foreach (var group in history.Records.GroupBy(record => record.Request.ObservedCommit))
        {
            RequireAncestor(repo, group.Key, head);
            var prior = Paths(repo, group.Key).Select(path => history.records[Guid.Parse(Path.GetFileNameWithoutExtension(path))]).ToLookup(
                record => record.Request.Command.AggregateId);
            foreach (var record in group)
            {
                var command = record.Request.Command;
                var baseRecords = prior[command.AggregateId];
                if (baseRecords.Any(other => other.Request.Command.Identity == command.Identity))
                    throw new InvalidDataException("A command cannot observe itself.");
                var observed = GraphNode.FromRecords(command.AggregateId, baseRecords);
                if (!record.MatchesObservedState(observed))
                    throw new InvalidDataException($"Command {command.Identity} has an inconsistent recorded outcome.");
                if (record.Effect != null) observed.LoadFromEvents([record.Effect]);
            }
        }
        return history;
    }

    private static string[] Paths(string repo, string head) =>
        Git.Run(repo, "ls-tree", "-rz", "--name-only", head, "--", "commands").Split('\0', StringSplitOptions.RemoveEmptyEntries);
}
