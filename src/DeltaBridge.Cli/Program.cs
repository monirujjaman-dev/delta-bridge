using System.CommandLine;
using System.Text;
using DeltaBridge.Cli;

Console.OutputEncoding = Encoding.UTF8;

var source = new Option<string>("--source", "-s")
{
    Description = "Connection string of the source database (the desired state).",
    Required = true,
};
var target = new Option<string>("--target", "-t")
{
    Description = "Connection string of the target database (the one a sync would change).",
    Required = true,
};
var types = new Option<string[]>("--types")
{
    Description = "Object types to compare: tables, views, procedures, functions, triggers or all. Separate with commas.",
    AllowMultipleArgumentsPerToken = true,
    DefaultValueFactory = _ => ["all"],
};
var json = new Option<bool>("--json") { Description = "Write the result as JSON instead of a table." };
var showEqual = new Option<bool>("--show-equal") { Description = "Also list objects that are identical." };

var compare = new Command("compare", "Compare the schema of two databases.")
{
    source, target, types, json, showEqual,
};

compare.SetAction((parseResult, cancellationToken) => CompareCommand.RunAsync(
    parseResult.GetValue(source)!,
    parseResult.GetValue(target)!,
    parseResult.GetValue(types) ?? ["all"],
    parseResult.GetValue(json),
    parseResult.GetValue(showEqual),
    Console.Out,
    cancellationToken));

var root = new RootCommand("DeltaBridge: compare and sync SQL Server schemas and data.") { compare };
return await root.Parse(args).InvokeAsync();
