using Ferret.Core.Engine;
using Ferret.EntityFrameworkCore.DependencyInjection;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ferret.EntityFrameworkCore.Tests;

public sealed class EfModelNamingTests
{
    // Private nested entities are skipped by AddFerret's assembly scan, so the deliberately
    // mismatched ones below cannot poison other tests that scan this assembly.
    [SearchableEntity]
    [SearchGroup("content", FullTextConfig = "simple")]
    private sealed class Campaign
    {
        public Guid Id { get; init; }
        [Searchable(Backend = SearchBackend.FullText, Group = "content")]
        public string Body { get; init; } = "";
        public string Status { get; init; } = "";
    }

    [SearchableEntity(Table = "camps")]
    private sealed class WrongTableCampaign
    {
        public Guid Id { get; init; }
        public string Body { get; init; } = "";
    }

    [SearchableEntity]
    [SearchGroup("content", FullTextConfig = "simple")]
    private sealed class WrongColumnCampaign
    {
        public Guid Id { get; init; }
        [Searchable(Backend = SearchBackend.FullText, Group = "content")]
        [SearchColumn(Name = "body_text")]
        public string Body { get; init; } = "";
    }

    [SearchableEntity(Schema = "public")]
    private sealed class PublicSchemaDoc
    {
        public Guid Id { get; init; }
    }

    [SearchableEntity]
    private sealed class Owner
    {
        public Guid Id { get; init; }
        [Searchable(Backend = SearchBackend.FullText, Group = "content")]
        public string Name { get; init; } = "";
    }

    [SearchableEntity]
    [SearchGroup("content", FullTextConfig = "simple")]
    private sealed class Child
    {
        public Guid Id { get; init; }
        [SearchJoin]
        public Owner? Owner { get; init; }
    }

    private sealed class Ctx(DbContextOptions<Ctx> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder b)
        {
            b.Entity<Campaign>().ToTable("Campaigns", "traffic");
            b.Entity<PublicSchemaDoc>().ToTable("PublicSchemaDocs");
            // Shadow FK: no CLR "OwnerId" property, EF names the column.
            b.Entity<Child>().HasOne(c => c.Owner).WithMany().HasForeignKey("OwnerRef");
            b.Entity<WrongTableCampaign>().ToTable("CampaignsB", "traffic");
            b.Entity<WrongColumnCampaign>().ToTable("Campaigns2", "traffic");
        }
    }

    private static EntityRegistry Registry(bool useEfNaming, params Type[] types)
    {
        var services = new ServiceCollection();
        services.AddDbContext<Ctx>(o => o.UseNpgsql("Host=localhost"));
        services.AddFerretEntityFrameworkCore<Ctx>(useEfNaming ? o => o.UseEfModelNaming() : null);
        using var sp = services.BuildServiceProvider();

        var naming = new Dictionary<Type, EntityNaming>();
        foreach (var source in sp.GetServices<IEntityNamingSource>())
            foreach (var (t, n) in source.GetNaming(types))
                naming[t] = n;

        return EntityRegistry.Build(types, new SnakeCaseNamingStrategy(), null, null, naming.Count > 0 ? naming : null);
    }

    [Fact]
    public void Registry_takes_table_schema_and_columns_from_EF()
    {
        var m = Registry(true, typeof(Campaign)).Get<Campaign>();

        m.TableName.Should().Be("Campaigns");
        m.Schema.Should().Be("traffic");
        m.Key[0].ColumnName.Should().Be("Id");
        m.ColumnByPropertyName["Status"].Should().Be("Status");
        m.FullTextGroups.Single().Properties.Single().ColumnName.Should().Be("Body");
    }

    [Fact]
    public void Without_UseEfModelNaming_attributes_and_strategy_win()
    {
        var m = Registry(false, typeof(Campaign)).Get<Campaign>();

        m.TableName.Should().Be("campaigns");
        m.Schema.Should().BeNull();
        m.Key[0].ColumnName.Should().Be("id");
    }

    [Fact]
    public void Attribute_disagreeing_with_EF_fails_at_registry_build()
    {
        var table = () => Registry(true, typeof(WrongTableCampaign));
        table.Should().Throw<InvalidOperationException>().WithMessage("*camps*CampaignsB*");

        var column = () => Registry(true, typeof(WrongColumnCampaign));
        column.Should().Throw<InvalidOperationException>().WithMessage("*body_text*Body*");
    }

    [Fact]
    public void Explicit_public_schema_agrees_with_EF_default_schema()
    {
        var m = Registry(true, typeof(PublicSchemaDoc)).Get<PublicSchemaDoc>();

        m.TableName.Should().Be("PublicSchemaDocs");
        m.Schema.Should().BeNull();
    }

    [Fact]
    public void Join_hop_takes_shadow_foreign_key_column_from_EF()
    {
        var m = Registry(true, typeof(Child), typeof(Owner)).Get<Child>();

        m.FullTextGroups.Single().Properties.Single().Join!.Hops.Single().ForeignKeyColumn.Should().Be("OwnerRef");
    }
}
