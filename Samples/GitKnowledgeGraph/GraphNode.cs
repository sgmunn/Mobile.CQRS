using System.Text.Json;
using System.Text.Json.Serialization;
using Mobile.CQRS.Domain;
using Mobile.CQRS.Serialization;
using Mobile.CQRS.SQLite.Domain;

namespace Mobile.CQRS.Samples.GitKnowledgeGraph;

[JsonDerivedType(typeof(NameNode), "name-node.v1")]
[JsonDerivedType(typeof(AddLink), "add-link.v1")]
[JsonDerivedType(typeof(RetireNode), "retire-node.v1")]
public abstract record GraphCommand(Guid AggregateId) : IAggregateCommand
{
    public Guid Identity { get; set; } = Guid.NewGuid();
}

public sealed record NameNode(Guid AggregateId, string Name) : GraphCommand(AggregateId);
public sealed record AddLink(Guid AggregateId, string Relation, Guid Target) : GraphCommand(AggregateId);
public sealed record RetireNode(Guid AggregateId) : GraphCommand(AggregateId);

[JsonDerivedType(typeof(NodeNamed), "node-named.v1")]
[JsonDerivedType(typeof(LinkAdded), "link-added.v1")]
[JsonDerivedType(typeof(NodeRetired), "node-retired.v1")]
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

    public void Execute(NameNode command) => RaiseEvent(command.Identity, new NodeNamed { Name = command.Name });
    public void Execute(AddLink command) => RaiseEvent(command.Identity, new LinkAdded { Relation = command.Relation, Target = command.Target });
    public void Execute(RetireNode command) => RaiseEvent(command.Identity, new NodeRetired());

    public void Apply(NodeNamed evt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(evt.Name);
        if (Retired) throw new InvalidOperationException("A retired node cannot be renamed.");
        Name = evt.Name;
    }

    public void Apply(LinkAdded evt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(evt.Relation);
        if (Retired || Name == null || evt.Target == Guid.Empty)
            throw new InvalidOperationException("A link requires a live, named source and a target ID.");
        if (!links.Add(new Link(evt.Relation, evt.Target)))
            throw new InvalidOperationException("This node already has that link.");
    }

    public void Apply(NodeRetired evt)
    {
        if (Retired || Name == null) throw new InvalidOperationException("Only a live, named node can be retired.");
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
