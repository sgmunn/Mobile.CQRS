using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Mobile.CQRS.Domain;
using Mobile.CQRS.Samples.GitKnowledgeGraph;
using Mobile.CQRS.SQLite;
using NUnit.Framework;

namespace Mobile.CQRS.UnitTests.GitKnowledgeGraph;

[TestFixture]
public class GitGraphTests
{
    private DirectoryInfo directory;
    private string Repository => Path.Combine(directory.FullName, "graph.git");
    private string Database => Path.Combine(directory.FullName, "projection.db");
    private GitGraphRemote main;
    private readonly Guid a = Guid.NewGuid();
    private readonly Guid b = Guid.NewGuid();

    [SetUp]
    public void SetUp()
    {
        directory = Directory.CreateTempSubdirectory("graph-test-");
        main = GitGraphRemote.Create(Repository);
    }

    [TearDown]
    public void TearDown() => directory.Delete(true);

    [Test]
    public async Task FreshCloneAloneRebuildsBothNodesAndTheBacklink()
    {
        var authorDatabase = Path.Combine(directory.FullName, "author.db");
        await using (var client = GraphNode.OpenClient(authorDatabase))
        {
            client.Execute<GraphNode>(new NameNode(b, "Library"));
            client.Execute<GraphNode>(new NameNode(a, "App"));
            client.Execute<GraphNode>(new AddLink(a, "depends-on", b));
            await client.SyncWithRemoteAsync<GraphNode>(main, b);
            await client.SyncWithRemoteAsync<GraphNode>(main, a);
        }
        var expected = Git.Run(Repository, "rev-parse", "main");
        var clone = Clone();
        Assert.IsFalse(Directory.EnumerateFiles(clone, "*.db", SearchOption.AllDirectories).Any());
        File.Delete(authorDatabase);
        Directory.Delete(Repository, true);
        Assert.IsFalse(File.Exists(Database));
        Assert.AreEqual(expected, GraphProjection.Rebuild(clone, Database));
        using var db = new SQLiteConnection(Database);
        Assert.AreEqual(2, db.ExecuteScalar<int>("SELECT COUNT(*) FROM GraphNode"));
        Assert.AreEqual("Library", db.ExecuteScalar<string>("SELECT Name FROM GraphNode WHERE Id = ?", b));
        Assert.AreEqual(2, db.ExecuteScalar<int>("SELECT Version FROM GraphNode WHERE Id = ?", a));
        var link = GraphProjection.Backlinks(Database, b).Single();
        Assert.AreEqual((a, "App", "depends-on"), (link.Source, link.Name, link.Relation));
        Assert.IsEmpty(GraphProjection.Backlinks(Database, a));

        GraphProjection.Rebuild(clone, Database);
        Assert.AreEqual(1, db.ExecuteScalar<int>("SELECT COUNT(*) FROM GraphLink"));
    }

    [Test]
    public async Task RetryingAnAcceptedBatchAfterAnotherAppendKeepsOneReceiptAndCommit()
    {
        var node = new GraphNode { Identity = a };
        node.Execute(new NameNode(a, "First"));
        var first = Batch(node, 0);
        await main.AppendAsync(first);
        node.Commit();
        node.Execute(new NameNode(a, "Second"));
        var second = Batch(node, 1);
        await main.AppendAsync(second);
        var head = Git.Run(Repository, "rev-parse", "main");

        var reopened = new GitGraphRemote(Repository);
        await reopened.AppendAsync(first);
        Assert.ThrowsAsync<ConflictException>(() => reopened.AppendAsync(second with { OperationId = first.OperationId }));
        Assert.ThrowsAsync<ConcurrencyException>(() => reopened.AppendAsync(first with { OperationId = Guid.NewGuid() }));
        Assert.AreEqual(head, Git.Run(Repository, "rev-parse", "main"));
        CollectionAssert.AreEqual(first.Events.Concat(second.Events), (await reopened.ReadAsync(a)).Events);
    }

    [Test]
    public async Task EmptyReceiptSurvivesTheFirstAppendWithoutCreatingANode()
    {
        var empty = new SyncBatch(Guid.NewGuid(), a, GraphNode.StreamType, 0, []);
        await main.AppendAsync(empty);
        Assert.IsNull((await main.ReadAsync(a)).AggregateType);
        await Edit(main, new NameNode(a, "First"));
        var head = Git.Run(Repository, "rev-parse", "main");
        await main.AppendAsync(empty);
        Assert.AreEqual(head, Git.Run(Repository, "rev-parse", "main"));
        Assert.AreEqual(1, (await main.ReadAsync(a)).Events.Length);
    }

    [Test]
    public async Task ConcurrentWritersPreserveBothStreamsAndArbitrateTheSameVersion()
    {
        SyncBatch Name(Guid id, string name)
        {
            var node = new GraphNode { Identity = id };
            node.Execute(new NameNode(id, name));
            return Batch(node, 0);
        }
        var first = Name(a, "A");
        var second = Name(b, "B");
        await Task.WhenAll(Task.Run(() => main.AppendAsync(first)), Task.Run(() => main.AppendAsync(second)));
        CollectionAssert.AreEqual(first.Events, (await main.ReadAsync(a)).Events);
        CollectionAssert.AreEqual(second.Events, (await main.ReadAsync(b)).Events);

        var contested = Guid.NewGuid();
        async Task<bool> Publish(SyncBatch batch)
        {
            try { await main.AppendAsync(batch); return true; }
            catch (ConcurrencyException) { return false; }
        }
        var outcomes = await Task.WhenAll(Task.Run(() => Publish(Name(contested, "One"))),
            Task.Run(() => Publish(Name(contested, "Two"))));
        Assert.AreEqual(1, outcomes.Count(accepted => accepted));
        Assert.AreEqual(1, (await main.ReadAsync(contested)).Events.Length);
    }

    [Test]
    public async Task IndependentNodeEditsMergeAndReplayBothParents()
    {
        var topic = await Fork();
        await Edit(main, new NameNode(a, "Main name"));
        await Edit(topic, new NameNode(b, "Topic name"));
        var clone = Clone();
        Git.Run(clone, "merge", "--no-ff", "--no-edit", "origin/topic");
        Assert.AreEqual(2, Git.Run(clone, "show", "-s", "--format=%P", "HEAD").Split(' ').Length);
        GraphProjection.Rebuild(clone, Database);
        using var db = new SQLiteConnection(Database);
        Assert.AreEqual("Main name", db.ExecuteScalar<string>("SELECT Name FROM GraphNode WHERE Id = ?", a));
        Assert.AreEqual("Topic name", db.ExecuteScalar<string>("SELECT Name FROM GraphNode WHERE Id = ?", b));
    }

    [Test]
    public async Task DivergentRenamesConflictAtTheSameStreamPosition()
    {
        var topic = await Fork();
        await Edit(main, new NameNode(a, "Main name"));
        await Edit(topic, new NameNode(a, "Topic name"));
        var clone = Clone();
        var before = Git.Run(clone, "rev-parse", "HEAD");
        var merge = Git.TryRun(clone, "merge", "--no-ff", "--no-edit", "origin/topic");
        Assert.AreEqual(1, merge.ExitCode, merge.Error);
        var path = $"batches/{a:D}/0000000002.json";
        Assert.AreEqual(path, Git.Run(clone, "diff", "--name-only", "--diff-filter=U"));
        Assert.AreEqual(before, Git.Run(clone, "rev-parse", "HEAD"));

        Git.Run(clone, "checkout", "--ours", "--", path);
        Git.Run(clone, "add", "--", path);
        Git.Run(clone, "commit", "--no-edit");
        var invalid = Assert.Throws<InvalidDataException>(() => GraphProjection.Rebuild(clone, Database));
        StringAssert.Contains(path, invalid.Message);
    }

    [Test]
    public async Task CleanGitMergeCanInvalidateALinkAndFailedRebuildPreservesPriorProjection()
    {
        var topic = await Fork();
        await Edit(main, new AddLink(a, "depends-on", b));
        await Edit(topic, new RetireNode(b));
        var clone = Clone();
        Git.Run(clone, "switch", "--detach", "origin/topic");
        GraphProjection.Rebuild(clone, Database);
        Git.Run(clone, "switch", "main");
        GraphProjection.Rebuild(clone, Database);
        Assert.AreEqual(a, GraphProjection.Backlinks(Database, b).Single().Source);

        Git.Run(clone, "merge", "--no-ff", "--no-edit", "origin/topic");
        var error = Assert.Throws<InvalidDataException>(() => GraphProjection.Rebuild(clone, Database));
        StringAssert.Contains(b.ToString(), error.Message);
        Assert.AreEqual(a, GraphProjection.Backlinks(Database, b).Single().Source);
    }

    private async Task<GitGraphRemote> Fork()
    {
        await Edit(main, new NameNode(a, "A"));
        await Edit(main, new NameNode(b, "B"));
        Git.Run(Repository, "branch", "topic", "main");
        return new GitGraphRemote(Repository, "topic");
    }

    private async Task Edit(GitGraphRemote branch, GraphCommand command)
    {
        // Start an independent client at this branch's acknowledged history.
        var path = Path.Combine(directory.FullName, $"{Guid.NewGuid():N}.db");
        await using var client = GraphNode.OpenClient(path);
        await client.SyncWithRemoteAsync<GraphNode>(branch, command.AggregateId);
        client.Execute<GraphNode>(command);
        await client.SyncWithRemoteAsync<GraphNode>(branch, command.AggregateId);
    }

    private string Clone()
    {
        var path = Path.Combine(directory.FullName, "reader");
        Git.Run(directory.FullName, "clone", "--no-local", "--", Repository, path);
        return path;
    }

    private static SyncBatch Batch(GraphNode node, int expectedVersion) =>
        new(Guid.NewGuid(), node.Identity, GraphNode.StreamType, expectedVersion,
            SyncProtocol.Encode(node.UncommittedEvents, GraphNode.EventCodec));
}
