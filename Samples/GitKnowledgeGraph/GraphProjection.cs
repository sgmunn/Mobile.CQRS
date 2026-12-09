using Mobile.CQRS.SQLite;

namespace Mobile.CQRS.Samples.GitKnowledgeGraph;

public static class GraphProjection
{
    public static string Rebuild(string checkout, string database)
    {
        var commit = Git.Run(checkout, "rev-parse", "--verify", "HEAD^{commit}");
        GitGraphRemote.ReadGraphId(checkout, commit);
        var history = GraphHistory.Load(checkout, commit);
        var live = history.Nodes.Where(node => !node.Retired).ToDictionary(node => node.Identity);

        using var db = new SQLiteConnection(database);
        db.Execute("PRAGMA foreign_keys = ON");
        db.RunInTransaction(() =>
        {
            db.Execute("CREATE TABLE IF NOT EXISTS GraphNode (Id TEXT PRIMARY KEY, Name TEXT NOT NULL, Version INTEGER NOT NULL)");
            db.Execute("""
                CREATE TABLE IF NOT EXISTS GraphLink (
                    Source TEXT NOT NULL REFERENCES GraphNode(Id),
                    Relation TEXT NOT NULL,
                    Target TEXT NOT NULL REFERENCES GraphNode(Id),
                    PRIMARY KEY (Source, Relation, Target))
                """);
            db.Execute("CREATE INDEX IF NOT EXISTS GraphBacklinks ON GraphLink (Target, Relation)");
            db.Execute("DELETE FROM GraphLink");
            db.Execute("DELETE FROM GraphNode");
            foreach (var node in live.Values)
                db.Execute("INSERT INTO GraphNode VALUES (?, ?, ?)", node.Identity, node.Name, node.Version);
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
