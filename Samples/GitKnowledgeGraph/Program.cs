namespace Mobile.CQRS.Samples.GitKnowledgeGraph;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        try
        {
            switch (args)
            {
                case ["demo", var directory]:
                    await RunDemo(directory);
                    break;
                case ["rebuild", var checkout, var database]:
                    Console.WriteLine($"Rebuilt graph at {GraphProjection.Rebuild(checkout, database)}");
                    break;
                case ["backlinks", var db, var id]:
                    foreach (var link in GraphProjection.Backlinks(db, Guid.Parse(id)))
                        Console.WriteLine($"{link.Source:D}  {link.Name}  {link.Relation}");
                    break;
                default:
                    Console.Error.WriteLine("Usage: demo <empty-directory> | rebuild <clone> <projection.db> | backlinks <projection.db> <target-id>");
                    return 2;
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static async Task RunDemo(string directory)
    {
        directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(directory);
        if (Directory.EnumerateFileSystemEntries(directory).Any())
            throw new IOException("Choose an empty directory for the demo.");

        var repository = Path.Combine(directory, "graph.git");
        var remote = GitGraphRemote.Create(repository);
        var graph = Guid.NewGuid();
        var library = Guid.NewGuid();
        await using (var author = GraphNode.OpenClient(Path.Combine(directory, "author.db")))
        {
            author.Execute<GraphNode>(new NameNode(library, "Mobile.CQRS"));
            author.Execute<GraphNode>(new NameNode(graph, "Knowledge graph"));
            author.Execute<GraphNode>(new AddLink(graph, "depends-on", library));
            await author.SyncWithRemoteAsync<GraphNode>(remote, library);
            await author.SyncWithRemoteAsync<GraphNode>(remote, graph);
        }

        var clone = Path.Combine(directory, "clone");
        Git.Run(directory, "clone", "--no-local", "--", repository, clone);
        var projection = Path.Combine(directory, "projection.db");
        var commit = GraphProjection.Rebuild(clone, projection);
        var backlink = GraphProjection.Backlinks(projection, library).Single();
        Console.WriteLine($"Rebuilt {commit} from {clone}");
        Console.WriteLine($"{backlink.Name} --{backlink.Relation}--> Mobile.CQRS ({library:D})");
    }
}
