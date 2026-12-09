using System.Text.Json;
using Mobile.CQRS.SQLite;

namespace Mobile.CQRS.Samples.GitKnowledgeGraph;

public static class GraphProjection
{
    public static string Rebuild(string checkout, string database)
    {
        var commit = Git.Run(checkout, "rev-parse", "--verify", "HEAD^{commit}");
        GitGraphRemote.ReadGraphId(checkout, commit);
        var hasCommands = Git.Run(checkout, "ls-tree", "--name-only", commit, "--", "commands").Length > 0;
        var commands = hasCommands ? CommandHistory.Load(checkout, commit) : null;
        var nodes = commands?.Nodes ?? GraphHistory.Load(checkout, commit).Nodes;
        var live = nodes.Where(node => !node.Retired).ToDictionary(node => node.Identity);

        using var db = new SQLiteConnection(database);
        db.Execute("PRAGMA foreign_keys = ON");
        db.RunInTransaction(() =>
        {
            // Recreate these derived tables so projections made by the original sample can
            // represent an unresolved name (NULL). A failed rebuild rolls the schema back too.
            db.Execute("DROP TABLE IF EXISTS GraphLink");
            db.Execute("DROP TABLE IF EXISTS GraphNode");
            db.Execute("CREATE TABLE GraphNode (Id TEXT PRIMARY KEY, Name TEXT, Version INTEGER NOT NULL)");
            db.Execute("""
                CREATE TABLE GraphLink (
                    Source TEXT NOT NULL REFERENCES GraphNode(Id),
                    Relation TEXT NOT NULL,
                    Target TEXT NOT NULL REFERENCES GraphNode(Id),
                    PRIMARY KEY (Source, Relation, Target))
                """);
            db.Execute("CREATE INDEX GraphBacklinks ON GraphLink (Target, Relation)");
            db.Execute("CREATE TABLE IF NOT EXISTS GraphCommand (Id TEXT PRIMARY KEY, NodeId TEXT NOT NULL, Document TEXT NOT NULL)");
            db.Execute("CREATE INDEX IF NOT EXISTS CommandsByNode ON GraphCommand (NodeId, Id)");
            db.Execute("CREATE TABLE IF NOT EXISTS GraphNameConflict (CommandId TEXT PRIMARY KEY REFERENCES GraphCommand(Id))");
            db.Execute("DELETE FROM GraphNameConflict");
            db.Execute("DELETE FROM GraphCommand");
            if (commands != null)
                foreach (var record in commands.Records)
                    db.Execute("INSERT INTO GraphCommand VALUES (?, ?, ?)", record.Request.Command.Identity,
                        record.Request.Command.AggregateId, JsonSerializer.Serialize(record, CommandHistory.Json));

            foreach (var node in live.Values)
            {
                db.Execute("INSERT INTO GraphNode VALUES (?, ?, ?)", node.Identity, node.Name, node.Version);
                if (node.HasNameConflict)
                    foreach (var id in node.Names.Keys)
                        db.Execute("INSERT INTO GraphNameConflict VALUES (?)", id);
            }
            foreach (var node in live.Values)
                foreach (var link in node.Links)
                {
                    if (!live.ContainsKey(link.Target))
                        throw new InvalidDataException($"Node {node.Identity} has a '{link.Relation}' link to retired or missing node {link.Target}.");
                    db.Execute("INSERT INTO GraphLink VALUES (?, ?, ?)", node.Identity, link.Relation, link.Target);
                }
        });
        return commit;
    }

    private sealed class StoredCommand
    {
        public string Document { get; set; }
    }

    public static IReadOnlyList<CommandRecord> History(string database, Guid node, bool conflictingNamesOnly = false)
    {
        if (!File.Exists(database)) throw new FileNotFoundException("Rebuild the projection first.", database);
        using var db = new SQLiteConnection(database);
        var join = conflictingNamesOnly ? "JOIN GraphNameConflict f ON f.CommandId = c.Id" : "";
        return db.Query<StoredCommand>($"SELECT c.Document FROM GraphCommand c {join} WHERE c.NodeId = ?", node)
            .Select(row => JsonSerializer.Deserialize<CommandRecord>(row.Document, CommandHistory.Json))
            .OrderBy(record => record.Clock).ThenBy(record => record.Request.Command.Identity).ToArray();
    }

    public static IEnumerable<CommandRecord> Comments(string database, Guid node) =>
        History(database, node).Where(record => record.Effect is CommentAdded);

    public sealed class Backlink
    {
        public Guid Source { get; set; }
        public string Name { get; set; }
        public string Relation { get; set; }
    }

    public static IReadOnlyList<Backlink> Backlinks(string database, Guid target)
    {
        if (!File.Exists(database)) throw new FileNotFoundException("Rebuild the projection first.", database);
        using var db = new SQLiteConnection(database);
        return db.Query<Backlink>("""
            SELECT n.Id AS Source, n.Name, e.Relation FROM GraphLink e
            JOIN GraphNode n ON n.Id = e.Source
            WHERE e.Target = ? ORDER BY n.Name, e.Relation, n.Id
            """, target);
    }
}
