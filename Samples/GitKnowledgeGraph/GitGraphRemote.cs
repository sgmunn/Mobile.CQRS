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
        // A private checkout keeps staging and failed pushes invisible to other writers.
        var checkout = Directory.CreateTempSubdirectory("graph-append-");
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            Git.Run(checkout.FullName, "clone", "--no-local", "--single-branch", "--branch", branch, "--", repository, ".");
            for (var attempt = 0; attempt < 3; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var head = Git.Run(checkout.FullName, "rev-parse", "HEAD");
                var history = Load(checkout.FullName, head, cancellationToken);
                if (!history.Accept(batch)) return Task.CompletedTask;

                var path = GraphHistory.BatchPath(batch);
                var file = Path.Combine(checkout.FullName, path);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, JsonSerializer.Serialize(batch, BatchJson) + "\n");
                Git.Run(checkout.FullName, "add", "--", path);
                Git.Run(checkout.FullName, "commit", "-m", $"Append graph operation {batch.OperationId:D}");
                cancellationToken.ThrowIfCancellationRequested();
                var push = Git.TryRun(checkout.FullName, "push", $"--force-with-lease={BranchRef}:{head}", "origin", $"HEAD:{BranchRef}");
                if (push.ExitCode == 0) return Task.CompletedTask;

                // Only a subsequent receipt/version check can classify the outcome for the sync agent.
                Git.Run(checkout.FullName, "fetch", "origin", BranchRef);
                var latest = Git.Run(checkout.FullName, "rev-parse", "FETCH_HEAD");
                if (latest == head) throw new IOException($"Graph push failed: {push.Error.Trim()}");
                Git.Run(checkout.FullName, "reset", "--hard", latest);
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
