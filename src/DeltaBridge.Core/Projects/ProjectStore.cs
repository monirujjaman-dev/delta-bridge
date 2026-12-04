using System.Text.Json.Serialization;
using DeltaBridge.Core.Connections;
using DeltaBridge.Core.Storage;

namespace DeltaBridge.Core.Projects;

/// <summary>What a project does when it is opened.</summary>
public enum ProjectKind
{
    SchemaCompare,
    DataCompare,
    DataTransfer,
}

/// <summary>How a run of a project ended.</summary>
public enum RunOutcome
{
    /// <summary>Source and target match.</summary>
    Identical,

    /// <summary>Differences were found.</summary>
    Different,

    /// <summary>A transfer or sync finished.</summary>
    Completed,

    Failed,

    Cancelled,
}

public sealed record ProjectRun(DateTimeOffset At, RunOutcome Outcome, string Summary);

/// <summary>
/// A saved comparison: a source, a target and what to do with them. The connections are kept in the
/// project as they were when it was saved (without passwords), so it still opens after a saved connection is deleted.
/// </summary>
public sealed record ComparisonProject
{
    public Guid Id { get; init; } = Guid.NewGuid();

    public required string Name { get; init; }

    public ProjectKind Kind { get; init; }

    public required ConnectionProfile Source { get; init; }

    public required ConnectionProfile Target { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public ProjectRun? LastRun { get; init; }

    /// <summary>When the project was last run, or created if it never ran.</summary>
    [JsonIgnore]
    public DateTimeOffset LastActivity => LastRun?.At ?? CreatedAt;

    /// <summary>A name for a new project, e.g. "SalesDB DEV → PROD – schema".</summary>
    public static string SuggestName(ConnectionProfile source, ConnectionProfile target, ProjectKind kind)
    {
        var what = kind switch
        {
            ProjectKind.SchemaCompare => "schema",
            ProjectKind.DataCompare => "data",
            _ => "transfer",
        };
        var pair = string.Equals(source.Database, target.Database, StringComparison.OrdinalIgnoreCase)
            ? $"{source.Database} {Tag(source)} → {Tag(target)}"
            : $"{source.Database} → {target.Database}";
        return $"{pair} – {what}";

        static string Tag(ConnectionProfile p) => p.Environment.ToString().ToUpperInvariant();
    }
}

/// <summary>Saved projects, kept in <c>projects.json</c> in the given folder, most recently used first.</summary>
public sealed class ProjectStore
{
    private readonly Lock _lock = new();
    private readonly string _path;
    private readonly List<ComparisonProject> _items;

    public ProjectStore(string folder)
    {
        _path = Path.Combine(folder, "projects.json");
        _items = JsonFile.Read<ProjectFile>(_path)?.Projects ?? [];
    }

    public event EventHandler? Changed;

    public IReadOnlyList<ComparisonProject> All
    {
        get
        {
            lock (_lock)
            {
                return [.. _items.OrderByDescending(p => p.LastActivity)];
            }
        }
    }

    public ComparisonProject? Find(Guid id)
    {
        lock (_lock)
        {
            return _items.Find(p => p.Id == id);
        }
    }

    /// <summary>Adds or replaces a project.</summary>
    public ComparisonProject Save(ComparisonProject project)
    {
        lock (_lock)
        {
            var index = _items.FindIndex(p => p.Id == project.Id);
            if (index < 0)
            {
                _items.Add(project);
            }
            else
            {
                _items[index] = project;
            }

            Persist();
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return project;
    }

    public void RecordRun(Guid id, ProjectRun run) => Update(id, p => p with { LastRun = run });

    public void Rename(Guid id, string name) => Update(id, p => p with { Name = name.Trim() });

    public bool Delete(Guid id)
    {
        lock (_lock)
        {
            if (_items.RemoveAll(p => p.Id == id) == 0)
            {
                return false;
            }

            Persist();
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>Deletes every project. Returns how many there were.</summary>
    public int Clear()
    {
        int count;
        lock (_lock)
        {
            count = _items.Count;
            if (count == 0)
            {
                return 0;
            }

            _items.Clear();
            Persist();
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return count;
    }

    /// <summary>Keeps projects in step after a saved connection is edited, so they open with its new settings.</summary>
    public void UpdateConnection(ConnectionProfile profile)
    {
        var changed = false;
        lock (_lock)
        {
            for (var i = 0; i < _items.Count; i++)
            {
                var project = _items[i];
                var updated = project with
                {
                    Source = project.Source.Id == profile.Id ? profile : project.Source,
                    Target = project.Target.Id == profile.Id ? profile : project.Target,
                };
                if (updated != project)
                {
                    _items[i] = updated;
                    changed = true;
                }
            }

            if (changed)
            {
                Persist();
            }
        }

        if (changed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private void Update(Guid id, Func<ComparisonProject, ComparisonProject> change)
    {
        lock (_lock)
        {
            var index = _items.FindIndex(p => p.Id == id);
            if (index < 0)
            {
                return;
            }

            _items[index] = change(_items[index]);
            Persist();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void Persist() => JsonFile.Write(_path, new ProjectFile { Projects = _items });

    private sealed class ProjectFile
    {
        public int Version { get; init; } = 1;

        public List<ComparisonProject> Projects { get; init; } = [];
    }
}
