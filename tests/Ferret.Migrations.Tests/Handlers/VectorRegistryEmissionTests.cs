using FluentAssertions;
using Xunit;

namespace Ferret.Migrations.Tests.Handlers;

public class VectorRegistryEmissionTests
{
    [Fact]
    public void CSharp_handler_emits_registry_table_sql()
    {
        var op = new EnsureVectorVersionRegistryOperation();

        string.Concat(FerretSql.Render(op, "public").Select(s => s.Sql)).Should().Contain("ferret_vector_versions");
    }

    [Fact]
    public void CSharp_handler_versions_the_created_column()
    {
        var op = new CreateVectorIndexOperation
        {
            Entity = "Doc",
            SidecarTable = "docs_vec",
            SidecarSchema = null,
            SourceTable = "docs",
            SourceSchema = null,
            IdColumn = "id",
            ColumnSuffix = "_embedding",
            Group = new Ferret.Abstractions.Search.VectorGroup
            {
                Name = "title",
                Dimensions = 768,
                Properties = new[]
                {
                    new Ferret.Abstractions.Search.VectorGroupProperty
                    {
                        PropertyName = "Title", ColumnName = "title", EmbeddingSource = "Title",
                    },
                },
            },
            HnswM = 16,
            HnswEfConstruction = 64,
            ConcurrentBatchSize = 1000,
        };

        string.Concat(FerretSql.Render(op, "public").Select(s => s.Sql)).Should().Contain("title_embedding_v1");
    }
}
