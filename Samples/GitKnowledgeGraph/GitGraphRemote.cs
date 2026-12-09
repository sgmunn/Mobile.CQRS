using System.Text.Json;
using Mobile.CQRS.Domain;

namespace Mobile.CQRS.Samples.GitKnowledgeGraph;

/// <summary>A local bare Git repository exposes one canonical sync endpoint per branch.</summary>
public sealed class GitGraphRemote : ISyncRemote
{
    private readonly string repository;
    private readonly string branch;
    private readonly Guid graphId;
    private string BranchRef => $"refs/heads/{branch}";
    public string RemoteId => $"git-graph:{graphId:D}:{BranchRef}";

    public GitGraphRemote(string bareRepository, string branch = "main")
    {
        repository = Path.GetFullPath(bareRepository);
        this.branch = branch;
        Git.Run(repository, "check-ref-format", "--branch", branch);
        if (Git.Run(repository, "rev-parse", "--is-bare-repository") != "true")
            throw new ArgumentException("The writable endpoint requires a bare Git repository.", nameof(bareRepository));
        graphId = ReadGraphId(repository, BranchRef);
    }

    internal static Guid ReadGraphId(string repo, string revision)
        => Guid.ParseExact(Git.Run(repo, "show", $"{revision}:graph-id"), "D");

    public static GitGraphRemote Create(string bareRepository)
    {
        var seed = Directory.CreateTempSubdirectory("graph-seed-");
        try
        {
            Git.Run(seed.FullName, "init", "--initial-branch=main", ".");
            File.WriteAllText(Path.Combine(seed.FullName, "graph-id"), $"{Guid.NewGuid():D}\n");
            Git.Run(seed.FullName, "add", "--", "graph-id");
            Git.Run(seed.FullName, "commit", "-m", "Initialize graph");
            Git.Run(seed.FullName, "clone", "--bare", "--no-local", "--", ".", Path.GetFullPath(bareRepository));
            Git.Run(bareRepository, "remote", "remove", "origin");
        }
        finally { seed.Delete(true); }
        return new GitGraphRemote(bareRepository);
    }

    public Task<SyncStream> ReadAsync(Guid aggregateId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var head = Git.Run(repository, "rev-parse", "--verify", BranchRef);
        return Task.FromResult(Load(repository, head, cancellationToken).Read(aggregateId));
    }

    public Task AppendAsync(SyncBatch batch, CancellationToken cancellationToken = default)
    {
        Publish((repo, head) =>
        {
            var history = Load(repo, head, cancellationToken);
            return history.Accept(batch)
                ? (GraphHistory.BatchPath(batch), JsonSerializer.Serialize(batch, BatchJson))
                : null;
        }, $"Append graph operation {batch.OperationId:D}", cancellationToken);
        return Task.CompletedTask;
    }

    public CommandRequest Prepare(GraphCommand command, string author, string reason = null, string observedCommit = null) =>
        new(command, author, observedCommit ?? Git.Run(repository, "rev-parse", "--verify", BranchRef), DateTime.UtcNow, reason);

    public CommandRecord Submit(CommandRequest request, CancellationToken cancellationToken = default)
    {
        CommandHistory.ValidateRequest(request);
        var id = request.Command.Identity;
        CommandRecord result = null;
        Publish((repo, head) =>
        {
            var current = CommandHistory.Load(repo, head);
            result = current.Find(id);
            if (result != null)
            {
                if (JsonSerializer.Serialize(result.Request, CommandHistory.Json) != JsonSerializer.Serialize(request, CommandHistory.Json))
                    throw new ConflictException($"Command ID {id} was already used with a different request.");
                return null;
            }
            CommandHistory.RequireAncestor(repo, request.ObservedCommit, head);
            var observed = request.ObservedCommit == head ? current : CommandHistory.Load(repo, request.ObservedCommit);
            result = CommandRecord.Decide(request, observed.Node(request.Command.AggregateId));
            return (CommandHistory.PathFor(id), JsonSerializer.Serialize(result, CommandHistory.Json));
        }, $"Record {request.Command.GetType().Name} {id:D}", cancellationToken);
        return result;
    }

    private void Publish(Func<string, string, (string Path, string Contents)?> prepare, string message, CancellationToken token)
    {
        // Each attempt evaluates against a pinned tree and publishes one append-only file by compare-and-swap.
        var checkout = Directory.CreateTempSubdirectory("graph-append-");
        var repo = checkout.FullName;
        try
        {
            token.ThrowIfCancellationRequested();
            Git.Run(repo, "clone", "--no-local", "--single-branch", "--branch", branch, "--", repository, ".");
            for (var attempt = 0; attempt < 3; attempt++)
            {
                token.ThrowIfCancellationRequested();
                var head = Git.Run(repo, "rev-parse", "HEAD");
                if (ReadGraphId(repo, head) != graphId)
                    throw new InvalidDataException("The branch now identifies a different graph.");
                if (prepare(repo, head) is not { } change) return;
                var file = Path.Combine(repo, change.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, change.Contents + "\n");
                Git.Run(repo, "add", "--", change.Path);
                Git.Run(repo, "commit", "-m", message);
                token.ThrowIfCancellationRequested();
                var push = Git.TryRun(repo, "push", $"--force-with-lease={BranchRef}:{head}", "origin", $"HEAD:{BranchRef}");
                if (push.ExitCode == 0) return;

                Git.Run(repo, "fetch", "origin", BranchRef);
                var latest = Git.Run(repo, "rev-parse", "FETCH_HEAD");
                if (latest == head) throw new IOException($"Graph push failed: {push.Error.Trim()}");
                Git.Run(repo, "reset", "--hard", latest);
            }
            throw new IOException("The graph branch kept moving. Retry the same operation.");
        }
        finally { checkout.Delete(true); }
    }

    private static readonly JsonSerializerOptions BatchJson = new() { WriteIndented = true };

    private GraphHistory Load(string repo, string head, CancellationToken token)
    {
        if (ReadGraphId(repo, head) != graphId)
            throw new InvalidDataException("The branch now identifies a different graph.");
        return GraphHistory.Load(repo, head, token);
    }
}
