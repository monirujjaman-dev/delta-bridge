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

var output = new Option<string?>("--output", "-o") { Description = "Write the script to this file instead of standard output." };
var noDrops = new Option<bool>("--no-drops") { Description = "Leave objects that exist only in the target alone." };
var preflight = new Option<bool>("--preflight") { Description = "Count the rows each risky change affects (read-only queries against the target)." };
var apply = new Option<bool>("--apply") { Description = "Run the script against the target, in one transaction. Requires --confirm-database." };
var confirmDatabase = new Option<string?>("--confirm-database") { Description = "Name of the target database, typed out to confirm a change to it." };

var script = new Command("script", "Generate a script that makes the target schema match the source, and optionally run it.")
{
    source, target, types, output, noDrops, preflight, apply, confirmDatabase,
};

script.SetAction((parseResult, cancellationToken) => ScriptCommand.RunAsync(
    new ScriptCommand.Settings(
        parseResult.GetValue(source)!,
        parseResult.GetValue(target)!,
        parseResult.GetValue(types) ?? ["all"],
        parseResult.GetValue(output),
        parseResult.GetValue(noDrops),
        parseResult.GetValue(preflight),
        parseResult.GetValue(apply),
        parseResult.GetValue(confirmDatabase)),
    Console.Out,
    Console.Error,
    cancellationToken));

var tables = new Option<string[]>("--tables")
{
    Description = "Tables to copy, e.g. dbo.Orders,Customer. Default: every table in both databases.",
    AllowMultipleArgumentsPerToken = true,
    DefaultValueFactory = _ => [],
};
var append = new Option<bool>("--append") { Description = "Keep the target's rows and add the source rows. Default: replace them." };
var parallel = new Option<int>("--parallel") { Description = "Tables copied at the same time.", DefaultValueFactory = _ => 4 };
var batchSize = new Option<int>("--batch-size") { Description = "Rows per round trip.", DefaultValueFactory = _ => 50_000 };

var transfer = new Command("transfer", "Copy table data from the source to the target with parallel bulk copy.")
{
    source, target, confirmDatabase, tables, append, parallel, batchSize,
};

transfer.SetAction((parseResult, cancellationToken) => TransferCommand.RunAsync(
    new TransferCommand.Settings(
        parseResult.GetValue(source)!,
        parseResult.GetValue(target)!,
        parseResult.GetValue(confirmDatabase),
        parseResult.GetValue(tables) ?? [],
        parseResult.GetValue(append),
        parseResult.GetValue(parallel),
        parseResult.GetValue(batchSize)),
    Console.Out,
    Console.Error,
    cancellationToken));

var exact = new Option<bool>("--exact") { Description = "Hash and compare every row. Default: compare chunk checksums first and read only chunks that differ." };
var chunkSize = new Option<int>("--chunk-size") { Description = "Rows per chunk in fast mode.", DefaultValueFactory = _ => DeltaBridge.Core.DataCompare.DataCompareOptions.Default.ChunkSize };
var ignoreColumns = new Option<string[]>("--ignore-columns")
{
    Description = "Columns to leave out in every table, e.g. ModifiedAt,RowVer.",
    AllowMultipleArgumentsPerToken = true,
    DefaultValueFactory = _ => [],
};
var dataOutput = new Option<string?>("--output", "-o") { Description = "Write a sync script (literal INSERT, UPDATE and DELETE statements) to this file." };
var dataApply = new Option<bool>("--apply") { Description = "Sync the target now, in one transaction. Requires --confirm-database." };
var delete = new Option<bool>("--delete") { Description = "Also delete rows that are only in the target." };
var noInsert = new Option<bool>("--no-insert") { Description = "Do not insert rows that are only in the source." };
var noUpdate = new Option<bool>("--no-update") { Description = "Do not update rows that differ." };
var dataTables = new Option<string[]>("--tables")
{
    Description = "Tables to compare, e.g. dbo.Orders,Customer. Default: every table.",
    AllowMultipleArgumentsPerToken = true,
    DefaultValueFactory = _ => [],
};

var data = new Command("data", "Compare table rows by key, and optionally sync them or write a sync script.")
{
    source, target, dataTables, exact, chunkSize, ignoreColumns, parallel, dataOutput, dataApply, confirmDatabase, delete, noInsert, noUpdate,
};

data.SetAction((parseResult, cancellationToken) => DataCommand.RunAsync(
    new DataCommand.Settings(
        parseResult.GetValue(source)!,
        parseResult.GetValue(target)!,
        parseResult.GetValue(dataTables) ?? [],
        parseResult.GetValue(exact),
        parseResult.GetValue(chunkSize),
        parseResult.GetValue(ignoreColumns) ?? [],
        parseResult.GetValue(parallel),
        parseResult.GetValue(dataOutput),
        parseResult.GetValue(dataApply),
        parseResult.GetValue(confirmDatabase),
        parseResult.GetValue(delete),
        parseResult.GetValue(noInsert),
        parseResult.GetValue(noUpdate)),
    Console.Out,
    Console.Error,
    cancellationToken));

var root = new RootCommand("DeltaBridge: compare and sync SQL Server schemas and data.") { compare, script, transfer, data };
return await root.Parse(args).InvokeAsync();
