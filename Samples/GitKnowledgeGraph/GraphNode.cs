using System.Text.Json;
using System.Text.Json.Serialization;
using Mobile.CQRS.Domain;
using Mobile.CQRS.Serialization;
using Mobile.CQRS.SQLite.Domain;

namespace Mobile.CQRS.Samples.GitKnowledgeGraph;

[JsonDerivedType(typeof(NameNode), "name-node.v1")]
[JsonDerivedType(typeof(AddLink), "add-link.v1")]
[JsonDerivedType(typeof(RetireNode), "retire-node.v1")]
[JsonDerivedType(typeof(AddComment), "add-comment.v1")]
[JsonDerivedType(typeof(ResolveName), "resolve-name.v1")]
public abstract record GraphCommand(Guid AggregateId) : IAggregateCommand
{
    public Guid Identity { get; set; } = Guid.NewGuid();
}

public sealed record NameNode(Guid AggregateId, string Name) : GraphCommand(AggregateId);
public sealed record AddLink(Guid AggregateId, string Relation, Guid Target) : GraphCommand(AggregateId);
public sealed record RetireNode(Guid AggregateId) : GraphCommand(AggregateId);
public sealed record AddComment(Guid AggregateId, string Body) : GraphCommand(AggregateId);
public sealed record ResolveName(Guid AggregateId, string Name, Guid[] Contenders) : GraphCommand(AggregateId);
internal sealed class GraphRefusal(string code) : InvalidOperationException(code);

[JsonDerivedType(typeof(NodeNamed), "node-named.v1")]
[JsonDerivedType(typeof(LinkAdded), "link-added.v1")]
[JsonDerivedType(typeof(NodeRetired), "node-retired.v1")]
[JsonDerivedType(typeof(CommentAdded), "comment-added.v1")]
public abstract class GraphEvent : IAggregateEvent
{
    public Guid Identity { get; set; }
    public Guid AggregateId { get; set; }
    public string AggregateType { get; set; }
    public int Version { get; set; }
    public DateTime Timestamp { get; set; }
    public Guid CommandId { get; set; }
    public bool ConflictsWith(IAggregateEvent other) => true;
}

public sealed class NodeNamed : GraphEvent
{
    public string Name { get; set; }
}

public sealed class LinkAdded : GraphEvent
{
    public string Relation { get; set; }
    public Guid Target { get; set; }
}

public sealed class CommentAdded : GraphEvent
{
    public string Body { get; set; }
}

public sealed record Link(string Relation, Guid Target);
public sealed class NodeRetired : GraphEvent { }

[AggregateType(StreamType)]
public sealed class GraphNode : AggregateRootBase
{
    public const string StreamType = "graph.node.v1";
    private readonly HashSet<Link> links = [];
    public string Name { get; private set; }
    public bool Retired { get; private set; }
    public IReadOnlyCollection<Link> Links => links;

    internal IReadOnlyDictionary<Guid, string> Names { get; private set; } = new Dictionary<Guid, string>();
    internal int Clock { get; private set; }
    internal bool HasNameConflict => Names.Values.Distinct(StringComparer.Ordinal).Skip(1).Any();
    private bool Exists => Name != null || Names.Count > 0;

    internal static GraphNode FromRecords(Guid id, IEnumerable<CommandRecord> records)
    {
        var history = records.ToArray();
        var applied = history.Where(record => record.Effect != null).ToArray();
        var replaced = applied.SelectMany(record => record.Replaces).ToHashSet();
        var names = applied.Where(record => record.Effect is NodeNamed && !replaced.Contains(record.Request.Command.Identity))
            .ToDictionary(record => record.Request.Command.Identity, record => ((NodeNamed)record.Effect).Name);
        var node = new GraphNode
        {
            Identity = id,
            Names = names,
            Clock = history.Length == 0 ? 0 : history.Max(record => record.Clock),
            Version = applied.Length,
            Retired = applied.Any(record => record.Effect is NodeRetired)
        };
        node.Name = node.HasNameConflict ? null : names.Values.FirstOrDefault();
        foreach (var link in applied.Select(record => record.Effect).OfType<LinkAdded>())
            node.links.Add(new Link(link.Relation, link.Target));
        return node;
    }

    public void Execute(NameNode command)
    {
        if (HasNameConflict) throw new GraphRefusal("name-resolution-required");
        RaiseEvent(command.Identity, new NodeNamed { Name = command.Name });
    }

    public void Execute(ResolveName command)
    {
        if (!HasNameConflict || command.Contenders == null || command.Contenders.Length != Names.Count
            || !Names.Keys.ToHashSet().SetEquals(command.Contenders))
            throw new GraphRefusal("resolution-must-identify-current-contenders");
        RaiseEvent(command.Identity, new NodeNamed { Name = command.Name });
    }

    public void Execute(AddComment command) => RaiseEvent(command.Identity, new CommentAdded { Body = command.Body });

    public void Apply(CommentAdded evt)
    {
        if (!Exists || Retired) throw new GraphRefusal("comment-requires-live-node");
        if (string.IsNullOrWhiteSpace(evt.Body)) throw new GraphRefusal("empty-comment");
    }
    public void Execute(AddLink command) => RaiseEvent(command.Identity, new LinkAdded { Relation = command.Relation, Target = command.Target });
    public void Execute(RetireNode command) => RaiseEvent(command.Identity, new NodeRetired());

    public void Apply(NodeNamed evt)
    {
        if (string.IsNullOrWhiteSpace(evt.Name)) throw new GraphRefusal("empty-name");
        if (Retired) throw new GraphRefusal("node-retired");
        Name = evt.Name;
    }

    public void Apply(LinkAdded evt)
    {
        if (string.IsNullOrWhiteSpace(evt.Relation)) throw new GraphRefusal("empty-relation");
        if (Retired || !Exists || evt.Target == Guid.Empty)
            throw new GraphRefusal("invalid-link-endpoint");
        if (!links.Add(new Link(evt.Relation, evt.Target)))
            throw new GraphRefusal("duplicate-link");
    }

    public void Apply(NodeRetired evt)
    {
        if (Retired || !Exists) throw new GraphRefusal("retirement-requires-live-node");
        Retired = true;
    }

    internal static readonly ISerializer<IAggregateEvent> EventCodec = new GraphJson<GraphEvent>();

    public static EventSourcedDomainContext OpenClient(string database)
    {
        var context = new EventSourcedDomainContext(database, EventCodec)
        {
            CommandSerializer = new GraphJson<GraphCommand>()
        };
        context.Register(AggregateRegistration.ForType<GraphNode>());
        return context;
    }

    private sealed class GraphJson<T> : ISerializer<T>
    {
        public string SerializeToString(object value) => JsonSerializer.Serialize((T)value);
        public T DeserializeFromString(string data) => JsonSerializer.Deserialize<T>(data);
    }
}
