using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace GosKnowledge;

public sealed class KnowledgeDb(DbContextOptions<KnowledgeDb> options) : IdentityDbContext<IdentityUser>(options)
{
    public DbSet<Category> Categories => Set<Category>();
    public DbSet<KnowledgeDocument> Documents => Set<KnowledgeDocument>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.Entity<Category>(entity =>
        {
            entity.Property(x => x.Name).HasMaxLength(80);
            entity.Property(x => x.NormalizedName).HasMaxLength(160);
            entity.HasIndex(x => x.NormalizedName).IsUnique();
        });
        builder.Entity<KnowledgeDocument>(entity =>
        {
            entity.Property(x => x.Title).HasMaxLength(200);
            entity.Property(x => x.BlobName).HasMaxLength(80);
            entity.Property(x => x.UploadedBy).HasMaxLength(450);
            entity.HasOne<Category>().WithMany().HasForeignKey(x => x.CategoryId).OnDelete(DeleteBehavior.Restrict);
        });
    }
}

public sealed class Category
{
    public Guid Id { get; set; }
    public required string Name { get; set; }
    public required string NormalizedName { get; set; }
}

public sealed class KnowledgeDocument
{
    public Guid Id { get; set; }
    public Guid CategoryId { get; set; }
    public required string Title { get; set; }
    public required string BlobName { get; set; }
    public required string UploadedBy { get; set; }
    public DateTimeOffset UploadedAt { get; set; }
    public bool Uploaded { get; set; }
}

public sealed record CategoryDto(Guid Id, string Name);
