using System.Text.Json;

namespace Mobile.CQRS.Samples.GitKnowledgeGraph;

public static class Program
{
    public static int Main(string[] args)
    {
        try
        {
            switch (args)
            {
                case ["demo", var directory]:
                    RunDemo(directory);
                    break;
                case ["rebuild", var checkout, var database]:
                    Console.WriteLine($"Rebuilt graph at {GraphProjection.Rebuild(checkout, database)}");
                    break;
                case ["backlinks", var db, var id]:
                    foreach (var link in GraphProjection.Backlinks(db, Guid.Parse(id)))
                        Console.WriteLine($"{link.Source:D}  {link.Name ?? "(name conflict)"}  {link.Relation}");
                    break;
                case ["comments" or "history" or "conflicts", var db, var id]:
                    var node = Guid.Parse(id);
                    var records = args[0] == "comments" ? GraphProjection.Comments(db, node)
                        : GraphProjection.History(db, node, conflictingNamesOnly: args[0] == "conflicts");
                    foreach (var record in records)
                        Console.WriteLine(JsonSerializer.Serialize(record, CommandHistory.Json));
                    break;
                default:
                    Console.Error.WriteLine("Usage: demo <empty-directory> | rebuild <clone> <projection.db> | backlinks|comments|history|conflicts <projection.db> <node-id>");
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

    private static void RunDemo(string directory)
    {
        directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(directory);
        if (Directory.EnumerateFileSystemEntries(directory).Any())
            throw new IOException("Choose an empty directory for the demo.");

        var repository = Path.Combine(directory, "graph.git");
        var main = GitGraphRemote.Create(repository);
        var graph = Guid.NewGuid();
        var library = Guid.NewGuid();
        main.Submit(main.Prepare(new NameNode(library, "Mobile.CQRS"), "Alex"));
        main.Submit(main.Prepare(new NameNode(graph, "Knowledge graph"), "Alex"));
        main.Submit(main.Prepare(new AddLink(graph, "depends-on", library), "Alex", "architecture review"));
        Git.Run(repository, "branch", "topic", "main");
        var topic = new GitGraphRemote(repository, "topic");
        main.Submit(main.Prepare(new AddComment(graph, "Keep the original notes."), "Ada", "issue 27"));
        topic.Submit(topic.Prepare(new AddComment(graph, "I verified the backlink."), "Lin", "review 8"));
        main.Submit(main.Prepare(new NameNode(graph, "Project graph"), "Ada", "project glossary"));
        topic.Submit(topic.Prepare(new NameNode(graph, "Knowledge map"), "Lin", "reader feedback"));

        var integration = Path.Combine(directory, "integration");
        Git.Run(directory, "clone", "--no-local", "--", repository, integration);
        Git.Run(integration, "merge", "--no-ff", "--no-edit", "origin/topic");
        Git.Run(integration, "push", "origin", "HEAD:main");
        var clone = Path.Combine(directory, "clone");
        Git.Run(directory, "clone", "--no-local", "--", repository, clone);
        var database = Path.Combine(directory, "projection.db");
        var merged = GraphProjection.Rebuild(clone, database);
        Console.WriteLine($"Merged revision {merged}, graph node {graph:D}");
        foreach (var comment in GraphProjection.Comments(database, graph))
            Console.WriteLine($"{comment.Request.Author}: {((CommentAdded)comment.Effect).Body} ({comment.Request.Reason})");
        var choices = GraphProjection.History(database, graph, conflictingNamesOnly: true);
        foreach (var choice in choices)
            Console.WriteLine($"Name proposed by {choice.Request.Author}: {((NodeNamed)choice.Effect).Name}");
        var contenders = choices.Select(record => record.Request.Command.Identity).ToArray();
        var resolution = main.Submit(main.Prepare(new ResolveName(graph, "Knowledge graph", contenders),
            "Alex", "Use the name published in the design notes."));
        if (resolution.Refusal != null) throw new InvalidOperationException(resolution.Refusal);
        Git.Run(clone, "pull", "--ff-only");
        var resolved = GraphProjection.Rebuild(clone, database);
        var backlink = GraphProjection.Backlinks(database, library).Single();
        Console.WriteLine($"Resolved at {resolved}: {backlink.Name} --{backlink.Relation}--> Mobile.CQRS ({library:D})");
    }
}
