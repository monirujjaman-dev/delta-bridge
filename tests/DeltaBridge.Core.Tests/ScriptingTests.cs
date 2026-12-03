using DeltaBridge.Core.Model;
using DeltaBridge.Core.Scripting;
using static DeltaBridge.Core.Tests.ModelBuilder;

namespace DeltaBridge.Core.Tests;

public class ScriptingTests
{
    [Theory]
    [InlineData("nvarchar", (short)200, (byte)0, (byte)0, "NVARCHAR(100)")]
    [InlineData("varchar", (short)-1, (byte)0, (byte)0, "VARCHAR(MAX)")]
    [InlineData("decimal", (short)9, (byte)19, (byte)4, "DECIMAL(19, 4)")]
    [InlineData("datetime2", (short)8, (byte)27, (byte)3, "DATETIME2(3)")]
    [InlineData("int", (short)4, (byte)10, (byte)0, "INT")]
    public void Formats_data_types(string name, short maxLength, byte precision, byte scale, string expected) =>
        Assert.Equal(expected, SqlTypeFormatter.Format(Type(name, maxLength, precision, scale)));

    [Fact]
    public void Quotes_identifiers_safely() =>
        Assert.Equal("[odd]]name]", SqlIdentifier.Quote("odd]name"));

    [Fact]
    public void Scripts_a_table_with_keys_and_indexes()
    {
        var table = Table("dbo.Customer",
            [
                Col("CustomerId", Type("int"), identity: new IdentitySpec(1, 1)),
                Col("Email", Type("nvarchar", 512)),
                Col("Tier", Type("tinyint"), @default: new DefaultConstraint("DF_Customer_Tier", "((0))", false)),
            ],
            [Pk("PK_Customer", "CustomerId"), Ix("IX_Customer_Email", unique: true, "Email")],
            [new ForeignKey("FK_Customer_Tier", ["Tier"], N("dbo.Tier"), ["TierId"], OnDelete: "CASCADE")]);

        var script = ObjectScripter.ScriptTable(table);

        Assert.Contains("CREATE TABLE [dbo].[Customer] (", script);
        Assert.Contains("[CustomerId] INT IDENTITY(1, 1) NOT NULL", script);
        Assert.Contains("[Email] NVARCHAR(256) NOT NULL", script);
        Assert.Contains("[Tier] TINYINT NOT NULL CONSTRAINT [DF_Customer_Tier] DEFAULT ((0))", script);
        Assert.Contains("CONSTRAINT [PK_Customer] PRIMARY KEY CLUSTERED ([CustomerId] ASC)", script);
        Assert.Contains("CREATE UNIQUE NONCLUSTERED INDEX [IX_Customer_Email]", script);
        Assert.Contains("REFERENCES [dbo].[Tier] ([TierId]) ON DELETE CASCADE;", script);
    }

    [Fact]
    public void Encrypted_modules_get_a_placeholder() =>
        Assert.StartsWith("--", ObjectScripter.Script(new SqlModule(N("dbo.secret"), SchemaObjectType.StoredProcedure, null)));
}
