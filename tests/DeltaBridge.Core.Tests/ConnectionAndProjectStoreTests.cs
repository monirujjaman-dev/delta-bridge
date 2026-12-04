using DeltaBridge.Core.Connections;
using DeltaBridge.Core.Projects;

namespace DeltaBridge.Core.Tests;

public sealed class ConnectionAndProjectStoreTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "deltabridge-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    private static ConnectionProfile Profile(string server, string database, EnvironmentTag environment = EnvironmentTag.Dev, string? name = null) => new()
    {
        Server = server,
        Database = database,
        DisplayName = name,
        Environment = environment,
        Authentication = AuthenticationKind.SqlLogin,
        UserName = "deploy_svc",
    };

    [Fact]
    public void Connections_survive_a_restart_sorted_by_name_without_passwords()
    {
        var store = new ConnectionStore(_folder);
        var prod = store.Save(Profile("SQL-PROD02", "SalesDB", EnvironmentTag.Prod, "SalesDB – Production"));
        store.Save(Profile("SQL-DEV01\\SQL2019", "Reporting"));
        store.SetStatus(prod.Id, ConnectionStatus.Ok, "SQL Server 2022");
        store.MarkUsed(prod.Id, new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));

        var reloaded = new ConnectionStore(_folder);

        Assert.Equal(["Reporting on SQL-DEV01\\SQL2019", "SalesDB – Production"], reloaded.All.Select(c => c.Profile.Title));
        var again = reloaded.Find(prod.Id)!;
        Assert.Equal(prod.Profile, again.Profile);
        Assert.Equal(ConnectionStatus.Ok, again.Status);
        Assert.Equal("SQL Server 2022", again.Product);
        Assert.NotNull(again.LastUsedAt);
        Assert.DoesNotContain("password", File.ReadAllText(Path.Combine(_folder, "connections.json")), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Changing_where_a_connection_points_forgets_its_last_test()
    {
        var store = new ConnectionStore(_folder);
        var saved = store.Save(Profile("SQL-TEST01", "SalesDB_QA"));
        store.SetStatus(saved.Id, ConnectionStatus.Ok, "SQL Server 2019");

        store.Save(saved.Profile with { DisplayName = "QA", Environment = EnvironmentTag.Test });
        Assert.Equal(ConnectionStatus.Ok, store.Find(saved.Id)!.Status);

        store.Save(saved.Profile with { Server = "SQL-TEST02" });
        Assert.Equal(ConnectionStatus.Unknown, store.Find(saved.Id)!.Status);
        Assert.Null(store.Find(saved.Id)!.Product);
    }

    [Fact]
    public void Deleting_a_connection_deletes_its_remembered_password()
    {
        var credentials = new MemoryCredentials();
        var store = new ConnectionStore(_folder, credentials);
        var saved = store.Save(Profile("SQL-PROD02", "SalesDB"));
        credentials.SavePassword(saved.Id, "secret");
        var changes = 0;
        store.Changed += (_, _) => changes++;

        Assert.True(store.Delete(saved.Id));
        Assert.False(store.Delete(saved.Id));

        Assert.Empty(store.All);
        Assert.Null(credentials.GetPassword(saved.Id));
        Assert.Equal(1, changes);
    }

    [Fact]
    public void An_unreadable_file_is_set_aside_rather_than_lost()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(Path.Combine(_folder, "connections.json"), "{ not json");

        var store = new ConnectionStore(_folder);

        Assert.Empty(store.All);
        Assert.True(File.Exists(Path.Combine(_folder, "connections.json.broken")));
    }

    [Fact]
    public void Projects_are_listed_most_recently_run_first_and_follow_connection_edits()
    {
        var store = new ProjectStore(_folder);
        var dev = Profile("SQL-DEV01", "SalesDB");
        var prod = Profile("SQL-PROD02", "SalesDB", EnvironmentTag.Prod);
        var created = new DateTimeOffset(2026, 11, 1, 8, 0, 0, TimeSpan.Zero);
        var schema = store.Save(new ComparisonProject { Name = "Release 4.2 – schema", Source = dev, Target = prod, CreatedAt = created });
        var data = store.Save(new ComparisonProject { Name = "Reference data", Kind = ProjectKind.DataCompare, Source = prod, Target = dev, CreatedAt = created.AddDays(1) });
        Assert.Equal([data.Id, schema.Id], store.All.Select(p => p.Id));

        store.RecordRun(schema.Id, new ProjectRun(created.AddDays(2), RunOutcome.Different, "12 differences"));
        store.UpdateConnection(prod with { Server = "SQL-PROD03" });
        store.Rename(data.Id, "  Nightly reference data ");

        var reloaded = new ProjectStore(_folder);
        Assert.Equal([schema.Id, data.Id], reloaded.All.Select(p => p.Id));
        Assert.Equal(new ProjectRun(created.AddDays(2), RunOutcome.Different, "12 differences"), reloaded.Find(schema.Id)!.LastRun);
        Assert.Equal("SQL-PROD03", reloaded.Find(schema.Id)!.Target.Server);
        Assert.Equal("SQL-PROD03", reloaded.Find(data.Id)!.Source.Server);
        Assert.Equal("SQL-DEV01", reloaded.Find(data.Id)!.Target.Server);
        Assert.Equal("Nightly reference data", reloaded.Find(data.Id)!.Name);
        Assert.Equal(ProjectKind.DataCompare, reloaded.Find(data.Id)!.Kind);

        Assert.True(reloaded.Delete(schema.Id));
        Assert.Single(new ProjectStore(_folder).All);

        var changes = 0;
        reloaded.Changed += (_, _) => changes++;
        Assert.Equal(1, reloaded.Clear());
        Assert.Equal(0, reloaded.Clear());
        Assert.Equal(1, changes);
        Assert.Empty(new ProjectStore(_folder).All);
    }

    [Fact]
    public void Suggested_project_names_say_what_is_compared()
    {
        var dev = Profile("SQL-DEV01", "SalesDB");
        var prod = Profile("SQL-PROD02", "SalesDB", EnvironmentTag.Prod);
        var qa = Profile("SQL-TEST01", "SalesDB_QA", EnvironmentTag.Test);

        Assert.Equal("SalesDB DEV → PROD – schema", ComparisonProject.SuggestName(dev, prod, ProjectKind.SchemaCompare));
        Assert.Equal("SalesDB → SalesDB_QA – transfer", ComparisonProject.SuggestName(prod, qa, ProjectKind.DataTransfer));
    }

    [Theory]
    [InlineData("16.0.4135.4", 3, "SQL Server 2022 (16.0.4135)", "SQL Server 2022", false)]
    [InlineData("13.0.1601.5", 2, "SQL Server 2016 (13.0.1601)", "SQL Server 2016", false)]
    [InlineData("12.0.2000.8", 5, "Azure SQL Database", "Azure SQL Database", false)]
    [InlineData("12.0.6024.0", 3, "SQL Server 12.0.6024.0", "SQL Server 12.0.6024.0", true)]
    public void Test_results_name_the_product(string version, int engineEdition, string product, string family, bool unsupported)
    {
        var result = new ConnectionTestResult(true, version, "Developer Edition", 160, TimeSpan.FromMilliseconds(38), null, engineEdition);

        Assert.Equal(product, result.ProductName);
        Assert.Equal(family, result.ProductFamily);
        Assert.Equal(unsupported, result.IsUnsupportedVersion);
    }

    private sealed class MemoryCredentials : ICredentialStore
    {
        private readonly Dictionary<Guid, string> _passwords = [];

        public string? GetPassword(Guid profileId) => _passwords.GetValueOrDefault(profileId);

        public void SavePassword(Guid profileId, string password) => _passwords[profileId] = password;

        public void DeletePassword(Guid profileId) => _passwords.Remove(profileId);
    }
}
