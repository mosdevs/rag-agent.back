using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace CRA.ChatService.Infrastructure.Persistence;

/// <summary>Rebuildable read projections only; MongoDB owns the conversation.</summary>
public sealed class ChatDbContext(DbContextOptions<ChatDbContext> options) : DbContext(options)
{
    public DbSet<SessionProjection> Sessions => Set<SessionProjection>();
    public DbSet<MessageProjection> Messages => Set<MessageProjection>();
    public DbSet<ChatInboxEntry> Inbox => Set<ChatInboxEntry>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.HasDefaultSchema("chat");
        modelBuilder.Entity<SessionProjection>(entity =>
        {
            entity.ToTable("Sessions");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Title).HasMaxLength(200).IsRequired();
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasIndex(x => new { x.UserId, x.IsDeleted, x.CreatedAt, x.Id });
        });
        modelBuilder.Entity<MessageProjection>(entity =>
        {
            entity.ToTable("Messages");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Role).HasMaxLength(20).IsRequired();
            entity.Property(x => x.Content).HasMaxLength(32_000).IsRequired();
            entity.Property(x => x.MetadataJson).HasColumnType("jsonb");
            entity.HasOne<SessionProjection>().WithMany().HasForeignKey(x => x.SessionId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(x => new { x.SessionId, x.Sequence }).IsUnique();
            entity.HasIndex(x => new { x.UserId, x.CreatedAt, x.Id });
        });
        modelBuilder.Entity<ChatInboxEntry>(entity =>
        {
            entity.ToTable("Inbox");
            entity.HasKey(x => x.Id);
        });
    }
}

public sealed class SessionProjection
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public string Title { get; set; } = string.Empty;
    public long MessageCount { get; set; }
    public DateTimeOffset? LastMessageAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public long Version { get; set; }
    public bool IsDeleted { get; set; }
}

public sealed class MessageProjection
{
    public Guid Id { get; set; }
    public Guid SessionId { get; set; }
    public Guid UserId { get; set; }
    public string Role { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public long Sequence { get; set; }
    public int TokenCount { get; set; }
    public string? MetadataJson { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class ChatInboxEntry
{
    public Guid Id { get; set; }
    public DateTimeOffset ProcessedAt { get; set; }
}

public sealed class ChatDbContextFactory : IDesignTimeDbContextFactory<ChatDbContext>
{
    public ChatDbContext CreateDbContext(string[] args)
    {
        var connection = Environment.GetEnvironmentVariable("ConnectionStrings__ChatDatabase")
            ?? "Host=localhost;Database=cra_chat;Username=cra_chat";
        return new ChatDbContext(new DbContextOptionsBuilder<ChatDbContext>().UseNpgsql(connection,
            postgres => postgres.MigrationsHistoryTable("__EFMigrationsHistory", "chat")).Options);
    }
}
