using System.Text.Json;
using FluentAssertions;
using Xunit;

namespace Ferret.Migrations.Tests.Handlers;

public class FullTextGroupsDtoRoundTripTests
{
    [Fact]
    public void JoinPath_round_trips_through_serialize_deserialize_cycle()
    {
        var domain = new FullTextGroup
        {
            Name = "content",
            FullTextConfig = "english",
            Reindex = ReindexMode.Inline,
            Properties =
            [
                new FullTextGroupProperty
                {
                    PropertyName = "AuthorName",
                    ColumnName = "name",
                    Weight = FullTextWeightBucket.B,
                    FullTextConfigOverride = null,
                    Join = new JoinPath
                    {
                        Hops =
                        [
                            new JoinHop
                            {
                                TableName = "authors",
                                TableAlias = "a0",
                                ForeignKeyColumn = "author_id",
                                EntityType = typeof(ModelFixtures.Article),
                                Cardinality = JoinCardinality.ManyToOne,
                                ForeignKeyOwningSide = true,
                                Schema = "public",
                            },
                        ],
                    },
                },
            ],
        };

        var json = JsonSerializer.Serialize(FullTextGroupDto.FromDomain(domain));
        var roundTripped = JsonSerializer.Deserialize<FullTextGroupDto>(json)!.ToDomain();

        roundTripped.Should().BeEquivalentTo(domain, opts => opts.Excluding(p =>
            p.Path.EndsWith("EntityType")));

        var prop = roundTripped.Properties.Single();
        prop.Join.Should().NotBeNull();
        var hop = prop.Join!.Hops.Single();
        hop.TableName.Should().Be("authors");
        hop.Schema.Should().Be("public");
        hop.ForeignKeyColumn.Should().Be("author_id");
        hop.Cardinality.Should().Be(JoinCardinality.ManyToOne);
        hop.ForeignKeyOwningSide.Should().BeTrue();
    }
}
