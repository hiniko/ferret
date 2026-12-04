using Microsoft.EntityFrameworkCore;

namespace Ferret.Migrations.Tests.Scaffold;

[SearchableEntity(Table = "scaffold_articles")]
[SearchGroup("content", FullTextConfig = "english")]
public sealed class ScaffoldArticle
{
    public Guid Id { get; init; }

    [Searchable]
    public string Sku { get; init; } = "";

    [Searchable(Backend = SearchBackend.FullText, Group = "content")]
    public string Title { get; init; } = "";
}

[SearchableEntity(Table = "scaffold_notes")]
[SearchGroup("content", FullTextConfig = "english")]
public sealed class ScaffoldNote
{
    public Guid Id { get; init; }

    [Searchable(Backend = SearchBackend.FullText, Group = "content")]
    public string Body { get; init; } = "";
}

[SearchableEntity(Table = "scaffold_docs")]
public sealed class ScaffoldDoc
{
    public Guid Id { get; init; }

    [Searchable(Backend = SearchBackend.Vector, Group = "emb", EmbeddingDimensions = 8)]
    public string Body { get; init; } = "";
}

public sealed class ScaffoldDbContext(DbContextOptions<ScaffoldDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder mb)
    {
        mb.Entity<ScaffoldArticle>().ToTable("scaffold_articles").HasKey(e => e.Id);
        mb.Entity<ScaffoldNote>().ToTable("scaffold_notes").HasKey(e => e.Id);
        mb.Entity<ScaffoldDoc>().ToTable("scaffold_docs").HasKey(e => e.Id);
        mb.UseFerretSearchableAnnotations(typeof(ScaffoldDbContext).Assembly);
    }
}

public static class NestedScaffold
{
    [SearchableEntity(Table = "nested_articles")]
    [SearchGroup("content", FullTextConfig = "english")]
    public sealed class Article
    {
        public Guid Id { get; init; }

        [Searchable(Backend = SearchBackend.FullText, Group = "content")]
        public string Title { get; init; } = "";
    }

    [SearchableEntity(Table = "nested_docs")]
    public sealed class Doc
    {
        public Guid Id { get; init; }

        [Searchable(Backend = SearchBackend.Vector, Group = "emb", EmbeddingDimensions = 8)]
        public string Body { get; init; } = "";
    }
}

public sealed class NestedScaffoldDbContext(DbContextOptions<NestedScaffoldDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder mb)
    {
        mb.Entity<NestedScaffold.Article>().ToTable("nested_articles").HasKey(e => e.Id);
        mb.Entity<NestedScaffold.Doc>().ToTable("nested_docs").HasKey(e => e.Id);
        mb.UseFerretSearchableAnnotations(typeof(NestedScaffold.Article).Assembly);
    }
}

// NestedScaffold's entities renamed and moved to another declaring type, mapped to the same tables.
public static class RenamedScaffold
{
    [SearchableEntity(Table = "nested_articles")]
    [SearchGroup("content", FullTextConfig = "english")]
    public sealed class Story
    {
        public Guid Id { get; init; }

        [Searchable(Backend = SearchBackend.FullText, Group = "content")]
        public string Title { get; init; } = "";
    }

    [SearchableEntity(Table = "nested_docs")]
    public sealed class Passage
    {
        public Guid Id { get; init; }

        [Searchable(Backend = SearchBackend.Vector, Group = "emb", EmbeddingDimensions = 8)]
        public string Body { get; init; } = "";
    }
}

public sealed class RenamedScaffoldDbContext(DbContextOptions<RenamedScaffoldDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder mb)
    {
        mb.Entity<RenamedScaffold.Story>().ToTable("nested_articles").HasKey(e => e.Id);
        mb.Entity<RenamedScaffold.Passage>().ToTable("nested_docs").HasKey(e => e.Id);
        mb.UseFerretSearchableAnnotations(typeof(RenamedScaffold.Story).Assembly);
    }
}
