using System.CommandLine;
using AskMyReport.Cli.Commands;

var rootCommand = new RootCommand("Ask My Report — compare RAG chunking and retrieval strategies over a long Markdown document.")
{
    IngestCommand.Create(),
    InspectCommand.Create(),
    AskCommand.Create(),
    EvalCommand.Create()
};

return await rootCommand.Parse(args).InvokeAsync();
