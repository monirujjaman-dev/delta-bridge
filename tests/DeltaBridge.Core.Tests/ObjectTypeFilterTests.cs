using DeltaBridge.Core.Model;

namespace DeltaBridge.Core.Tests;

public class ObjectTypeFilterTests
{
    [Theory]
    [InlineData("all", ObjectTypeFilter.All)]
    [InlineData("tables,views", ObjectTypeFilter.Tables | ObjectTypeFilter.Views)]
    [InlineData("Procs Functions", ObjectTypeFilter.StoredProcedures | ObjectTypeFilter.Functions)]
    [InlineData("trigger;table", ObjectTypeFilter.Triggers | ObjectTypeFilter.Tables)]
    public void Parses_user_input(string input, ObjectTypeFilter expected) =>
        Assert.Equal(expected, ObjectTypeFilterExtensions.Parse([input]));

    [Fact]
    public void Unknown_type_is_rejected() =>
        Assert.Throws<FormatException>(() => ObjectTypeFilterExtensions.Parse(["sequences"]));

    [Fact]
    public void Includes_checks_the_matching_flag()
    {
        var filter = ObjectTypeFilter.Views | ObjectTypeFilter.Triggers;
        Assert.True(filter.Includes(SchemaObjectType.View));
        Assert.False(filter.Includes(SchemaObjectType.Table));
    }
}
