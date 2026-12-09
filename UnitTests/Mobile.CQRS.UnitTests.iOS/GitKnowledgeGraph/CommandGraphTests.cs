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
public sealed class CommandGraphTests
{
    private DirectoryInfo root;
    private GitGraphRemote main;
    private readonly Guid node = Guid.NewGuid();
    private readonly Guid target = Guid.NewGuid();
    private string Origin => Path.Combine(root.FullName, "graph.git");
    private string Peer => Path.Combine(root.FullName, "peer.git");
    private string Database => Path.Combine(root.FullName, "projection.db");

    [SetUp]
    public void SetUp()
    {
        root = Directory.CreateTempSubdirectory("command-graph-");
        main = GitGraphRemote.Create(Origin);
        main.Submit(main.Prepare(new NameNode(node, "Application"), "initial author"));
        main.Submit(main.Prepare(new NameNode(target, "Library"), "initial author"));
    }

    [TearDown]
    public void TearDown() => root.Delete(true);

    [Test]
    public void FreshCloneOfMergedOfflineCommentsRetainsBothOnceWithProvenanceAndBacklink()
    {
        main.Submit(main.Prepare(new AddLink(node, "depends-on", target), "initial author"));
        var peer = Fork();
        var left = main.Prepare(new AddComment(node, "Needs a migration"), "Ada", "issue 27");
        var right = peer.Prepare(new AddComment(node, "I checked the API"), "Lin");
        Assert.AreEqual(left.ObservedCommit, right.ObservedCommit);
        main.Submit(left);
        peer.Submit(right);
        var merged = Merge();
        var fresh = Clone(merged, "fresh");
        Directory.Delete(Origin, true);
        Directory.Delete(Peer, true);
        Directory.Delete(merged, true);

        Assert.IsFalse(File.Exists(Database));
        Assert.IsEmpty(Directory.GetFiles(fresh, "*.db", SearchOption.AllDirectories));
        GraphProjection.Rebuild(fresh, Database);
        GraphProjection.Rebuild(fresh, Database);
        var comments = GraphProjection.Comments(Database, node).ToDictionary(row => row.Request.Command.Identity);
        CollectionAssert.AreEquivalent(new[] { left.Command.Identity, right.Command.Identity }, comments.Keys);
        foreach (var expected in new[] { left, right })
        {
            var actual = comments[expected.Command.Identity];
            Assert.AreEqual(expected, actual.Request);
            Assert.AreEqual(((AddComment)expected.Command).Body, ((CommentAdded)actual.Effect).Body);
            Assert.AreEqual(expected.RequestedUtc, actual.Effect.Timestamp);
        }
        var backlink = GraphProjection.Backlinks(Database, target).Single();
        Assert.AreEqual((node, "Application", "depends-on"), (backlink.Source, backlink.Name, backlink.Relation));
    }

    [Test]
    public void ConcurrentNamesRemainVisibleUntilAnExplicitResolutionNamesBothCommands()
    {
        var peer = Fork();
        var left = main.Prepare(new NameNode(node, "Mobile"), "Ada", "short name");
        var right = peer.Prepare(new NameNode(node, "Mobile library"), "Lin", "search results");
        var offline = peer.Prepare(new NameNode(node, "Pocket graph"), "Jo");
        main.Submit(left);
        peer.Submit(right);
        var merged = Merge();
        var fresh = Clone(merged, "fresh");
        GraphProjection.Rebuild(fresh, Database);
        var ids = new[] { left.Command.Identity, right.Command.Identity };
        var choices = GraphProjection.History(Database, node, conflictingNamesOnly: true);
        CollectionAssert.AreEquivalent(new[] { left, right }, choices.Select(choice => choice.Request));
        using var db = new SQLiteConnection(Database);
        Assert.AreEqual(1, db.ExecuteScalar<int>("SELECT COUNT(*) FROM GraphNode WHERE Id = ? AND Name IS NULL", node));
        Git.Run(merged, "push", "origin", "HEAD:main");
        var originalFiles = Git.Run(Origin, "ls-tree", "-r", "main", "--", "commands").Split('\n');

        var implicitRename = main.Submit(main.Prepare(new NameNode(node, "Silent winner"), "Sam"));
        Assert.AreEqual("name-resolution-required", implicitRename.Refusal);
        var partial = main.Submit(main.Prepare(new ResolveName(node, "Mobile", [ids[0]]), "Sam"));
        Assert.AreEqual("resolution-must-identify-current-contenders", partial.Refusal);
        var decision = main.Submit(main.Prepare(new ResolveName(node, "Mobile CQRS", ids), "Sam", "team decision 12"));
        CollectionAssert.AreEquivalent(ids, decision.Replaces);
        CollectionAssert.IsSubsetOf(originalFiles, Git.Run(Origin, "ls-tree", "-r", "main", "--", "commands").Split('\n'));

        GraphProjection.Rebuild(Clone(Origin, "resolved"), Database);
        Assert.IsEmpty(GraphProjection.History(Database, node, conflictingNamesOnly: true));
        Assert.AreEqual("Mobile CQRS", db.ExecuteScalar<string>("SELECT Name FROM GraphNode WHERE Id = ?", node));
        var log = GraphProjection.History(Database, node);
        Assert.AreEqual(2, log.Count(record => record.Refusal != null && record.Effect == null));
        Assert.AreEqual("team decision 12", log.Last().Request.Reason);

        // A decision only settles names its author saw, even when another old request arrives later.
        main.Submit(offline);
        GraphProjection.Rebuild(Clone(Origin, "late-delivery"), Database);
        CollectionAssert.AreEquivalent(new[] { decision.Request.Command.Identity, offline.Command.Identity },
            GraphProjection.History(Database, node, conflictingNamesOnly: true).Select(row => row.Request.Command.Identity));
    }

    [Test]
    public void SameFrozenCommandProducesOneRecordAcrossRetriesAndIndependentBranches()
    {
        var request = main.Prepare(new AddComment(node, "Check the fixture"), "Ada", "issue 8");
        var peer = Fork();
        main.Submit(request);
        peer.Submit(request);
        main.Submit(main.Prepare(new NameNode(node, "New name"), "Ada"));
        peer.Submit(peer.Prepare(new NameNode(target, "New library name"), "Lin"));
        var head = Git.Run(Origin, "rev-parse", "main");
        new GitGraphRemote(Origin).Submit(request);
        Assert.Throws<ConflictException>(() => main.Submit(request with { Reason = "different reason" }));
        Assert.Throws<ConflictException>(() => main.Submit(request with
        {
            Command = new AddComment(node, "Different body") { Identity = request.Command.Identity }
        }));
        Assert.AreEqual(head, Git.Run(Origin, "rev-parse", "main"));
        GraphProjection.Rebuild(Merge(), Database);
        Assert.AreEqual(request, GraphProjection.Comments(Database, node).Single().Request);
    }

    [Test]
    public void ExplicitOlderBasePreservesRefusalAndUnknownBaseLeavesBranchUntouched()
    {
        var beforeCreation = Git.Run(Origin, "rev-list", "--max-parents=0", "main");
        var request = main.Prepare(new AddComment(node, "Can I comment yet?"), "Ada", observedCommit: beforeCreation);
        var receipt = main.Submit(request);
        Assert.AreEqual("comment-requires-live-node", receipt.Refusal);
        Assert.IsNull(receipt.Effect);
        var head = Git.Run(Origin, "rev-parse", "main");
        Assert.Throws<InvalidDataException>(() => main.Submit(main.Prepare(new AddComment(node, "Wrong graph"),
            "Ada", observedCommit: new string('0', 40))));
        Assert.AreEqual(head, Git.Run(Origin, "rev-parse", "main"));
        GraphProjection.Rebuild(Clone(Origin, "fresh"), Database);
        Assert.IsEmpty(GraphProjection.Comments(Database, node));
        Assert.AreEqual(receipt.Refusal, GraphProjection.History(Database, node)
            .Single(record => record.Request.Command.Identity == request.Command.Identity).Refusal);
    }

    [Test]
    public async Task RacingSubmissionsOnOneBranchKeepTheirOriginalCausalBase()
    {
        var left = main.Prepare(new AddComment(node, "One"), "Ada");
        var right = main.Prepare(new AddComment(node, "Two"), "Lin");
        await Task.WhenAll(Task.Run(() => main.Submit(left)), Task.Run(() => main.Submit(right)));
        GraphProjection.Rebuild(Clone(Origin, "fresh"), Database);
        CollectionAssert.AreEquivalent(new[] { left, right }, GraphProjection.Comments(Database, node).Select(record => record.Request));
    }

    [Test]
    public void DanglingLinkFromCommandMergeRollsBackProjectionAndAuditLog()
    {
        var peer = Fork();
        main.Submit(main.Prepare(new AddLink(node, "depends-on", target), "Ada"));
        peer.Submit(peer.Prepare(new RetireNode(target), "Lin", "replaced"));
        GraphProjection.Rebuild(Clone(Origin, "before"), Database);
        var retired = Clone(Peer, "retired");
        Git.Run(retired, "switch", "topic");
        GraphProjection.Rebuild(retired, Path.Combine(root.FullName, "retired.db"));
        var error = Assert.Throws<InvalidDataException>(() => GraphProjection.Rebuild(Merge(), Database));
        StringAssert.Contains(target.ToString(), error.Message);
        Assert.AreEqual(node, GraphProjection.Backlinks(Database, target).Single().Source);
        Assert.IsFalse(GraphProjection.History(Database, target).Any(record => record.Effect is NodeRetired));
    }

    [Test]
    public void DifferentPayloadsReusingAnIdOnSeparateBranchesCannotBeSilentlyCombined()
    {
        var peer = Fork();
        var request = main.Prepare(new AddComment(node, "first body"), "Ada");
        main.Submit(request);
        peer.Submit(request with { Command = new AddComment(node, "second body") { Identity = request.Command.Identity } });
        var clone = Clone(Origin, "collision");
        Git.Run(clone, "fetch", Peer, "topic");
        Assert.AreEqual(1, Git.TryRun(clone, "merge", "--no-edit", "FETCH_HEAD").ExitCode);
        var path = CommandHistory.PathFor(request.Command.Identity);
        Assert.AreEqual(path, Git.Run(clone, "diff", "--name-only", "--diff-filter=U"));
        Git.Run(clone, "checkout", "--ours", "--", path);
        Git.Run(clone, "add", "--", path);
        Git.Run(clone, "commit", "--no-edit");
        Assert.Throws<InvalidDataException>(() => GraphProjection.Rebuild(clone, Database));
    }

    private GitGraphRemote Fork()
    {
        Git.Run(root.FullName, "clone", "--bare", "--no-local", "--", Origin, Peer);
        Git.Run(Peer, "branch", "topic", "main");
        // Both branch names are independent of the graph and command identities.
        return new GitGraphRemote(Peer, "topic");
    }

    private string Clone(string source, string name)
    {
        var path = Path.Combine(root.FullName, name);
        Git.Run(root.FullName, "clone", "--no-local", "--", source, path);
        return path;
    }

    private string Merge()
    {
        var path = Clone(Origin, "merge");
        Git.Run(path, "fetch", Peer, "topic");
        Git.Run(path, "merge", "--no-ff", "--no-edit", "FETCH_HEAD");
        Assert.AreEqual(2, Git.Run(path, "show", "-s", "--format=%P", "HEAD").Split(' ').Length);
        return path;
    }
}
