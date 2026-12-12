using CRA.FileService.Domain.Entities;
using CRA.Shared.Observability.Tracing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace CRA.FileService.Infrastructure.Persistence;

/// <summary>Canonical file metadata and durable work. Blobs and broker deliveries are separate effects.</summary>
public sealed class FileDbContext(DbContextOptions<FileDbContext> options) : DbContext(options)
{
    public DbSet<UploadedFile> Files => Set<UploadedFile>();
    public DbSet<FileWork> Work => Set<FileWork>();
    public DbSet<FileOutboxEntry> Outbox => Set<FileOutboxEntry>();
    public DbSet<FileInboxEntry> Inbox => Set<FileInboxEntry>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.HasDefaultSchema("files");
        modelBuilder.Entity<UploadedFile>(entity =>
        {
            entity.ToTable("UploadedFiles");
            entity.HasKey(x => x.Id);
            entity.Ignore(x => x.DomainEvents);
            entity.Ignore(x => x.CanDownload);
            entity.Property(x => x.OriginalName).HasMaxLength(255).IsRequired();
            entity.Property(x => x.MimeType).HasMaxLength(100).IsRequired();
            entity.Property(x => x.GridFsId).HasMaxLength(64).IsRequired();
            entity.Property(x => x.ExtractedTextId).HasMaxLength(64).IsRequired();
            entity.Property(x => x.ExtractedTextHash).HasMaxLength(64);
            entity.Property(x => x.ErrorCode).HasMaxLength(100);
            entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasIndex(x => new { x.UserId, x.Status, x.CreatedAt, x.Id });
            entity.HasIndex(x => new { x.Status, x.CreatedAt });
        });
        modelBuilder.Entity<FileWork>(entity =>
        {
            entity.ToTable("Work");
            entity.Property(x => x.TraceParent).HasMaxLength(DurableTraceContext.MaxLength);
            entity.HasKey(x => x.FileId);
            entity.HasOne<UploadedFile>().WithOne().HasForeignKey<FileWork>(x => x.FileId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(x => new { x.NextAttemptAt, x.LeaseUntil });
            entity.HasIndex(x => new { x.CleanupCompletedAt, x.CleanupAfter });
            entity.HasIndex(x => x.MirroredVersion);
        });
        modelBuilder.Entity<FileOutboxEntry>(entity =>
        {
            entity.ToTable("Outbox");
            entity.Property(x => x.TraceParent).HasMaxLength(DurableTraceContext.MaxLength);
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Kind).HasMaxLength(60).IsRequired();
            entity.Property(x => x.Payload).HasColumnType("jsonb").IsRequired();
            entity.HasIndex(x => new { x.DispatchedAt, x.Quarantined, x.NextAttemptAt });
        });
        modelBuilder.Entity<FileInboxEntry>(entity =>
        {
            entity.ToTable("Inbox");
            entity.HasKey(x => x.Id);
        });
    }
}

public sealed class FileWork
{
    public string? TraceParent { get; set; }
    public Guid FileId { get; set; }
    public Guid? LeaseId { get; set; }
    public DateTimeOffset? LeaseUntil { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset NextAttemptAt { get; set; }
    public DateTimeOffset? CleanupAfter { get; set; }
    public DateTimeOffset? CleanupCompletedAt { get; set; }
    public long MirroredVersion { get; set; }
    public int CleanupAttempts { get; set; }
    public bool CleanupQuarantined { get; set; }
}

public sealed class FileOutboxEntry
{
    public string? TraceParent { get; set; }
    public Guid Id { get; set; }
    public Guid FileId { get; set; }
    public string Kind { get; set; } = string.Empty;
    public string Payload { get; set; } = string.Empty;
    public DateTimeOffset OccurredAt { get; set; }
    public DateTimeOffset NextAttemptAt { get; set; }
    public DateTimeOffset? DispatchedAt { get; set; }
    public Guid? LeaseId { get; set; }
    public DateTimeOffset? LeaseUntil { get; set; }
    public int Attempts { get; set; }
    public bool Quarantined { get; set; }
}

public sealed class FileInboxEntry
{
    public Guid Id { get; set; }
    public DateTimeOffset ProcessedAt { get; set; }
}

public sealed class FileDbContextFactory : IDesignTimeDbContextFactory<FileDbContext>
{
    public FileDbContext CreateDbContext(string[] args)
    {
        var connection = Environment.GetEnvironmentVariable("ConnectionStrings__FileDatabase")
            ?? "Host=localhost;Database=cra_files;Username=cra;Password=design-time-only";
        return new(new DbContextOptionsBuilder<FileDbContext>().UseNpgsql(connection,
            options => options.MigrationsHistoryTable("__EFMigrationsHistory", "files")).Options);
    }
}
