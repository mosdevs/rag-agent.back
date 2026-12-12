using CRA.AuthService.Domain.Entities;
using CRA.Shared.Observability.Tracing;
using Microsoft.EntityFrameworkCore;

namespace CRA.AuthService.Infrastructure.Persistence;

public sealed class AuthDbContext(DbContextOptions<AuthDbContext> options) : DbContext(options)
{
    public DbSet<User> Users => Set<User>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<OtpChallenge> OtpChallenges => Set<OtpChallenge>();
    public DbSet<OtpSendAttempt> OtpSendAttempts => Set<OtpSendAttempt>();
    public DbSet<AuthOutboxMessage> OutboxMessages => Set<AuthOutboxMessage>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.HasDefaultSchema("auth");
        var users = modelBuilder.Entity<User>();
        users.ToTable("Users");
        users.HasKey(x => x.Id);
        users.Property(x => x.Id).ValueGeneratedNever();
        users.Property(x => x.PhoneHash).HasMaxLength(64).IsRequired();
        users.HasIndex(x => x.PhoneHash).IsUnique();
        users.Property(x => x.PhoneNumber).HasMaxLength(13).IsRequired();
        users.Property(x => x.FullName).HasMaxLength(200);
        users.Property(x => x.AvatarUrl).HasMaxLength(2048);
        users.Property(x => x.SettingsJson).HasColumnType("jsonb").IsRequired();
        users.Ignore(x => x.Settings);
        users.Ignore(x => x.DomainEvents);

        var tokens = modelBuilder.Entity<RefreshToken>();
        tokens.ToTable("RefreshTokens");
        tokens.HasKey(x => x.Id);
        tokens.Property(x => x.Id).ValueGeneratedNever();
        tokens.Property(x => x.TokenHash).HasMaxLength(64).IsRequired();
        tokens.HasIndex(x => x.TokenHash).IsUnique();
        tokens.HasIndex(x => x.FamilyId);
        tokens.HasIndex(x => x.UserId);
        tokens.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);

        var challenges = modelBuilder.Entity<OtpChallenge>();
        challenges.ToTable("OtpChallenges");
        challenges.HasKey(x => x.PhoneHash);
        challenges.Property(x => x.PhoneHash).HasMaxLength(64);
        challenges.Property(x => x.CodeHash).HasMaxLength(64).IsRequired();
        challenges.HasIndex(x => x.ExpiresAt);

        var attempts = modelBuilder.Entity<OtpSendAttempt>();
        attempts.ToTable("OtpSendAttempts");
        attempts.HasKey(x => x.Id);
        attempts.Property(x => x.Id).ValueGeneratedNever();
        attempts.Property(x => x.PhoneHash).HasMaxLength(64).IsRequired();
        attempts.HasIndex(x => new { x.PhoneHash, x.SentAt });

        var outbox = modelBuilder.Entity<AuthOutboxMessage>();
        outbox.ToTable("OutboxMessages");
        outbox.Property(x => x.TraceParent).HasMaxLength(DurableTraceContext.MaxLength);
        outbox.HasKey(x => x.Id);
        outbox.Property(x => x.Id).ValueGeneratedNever();
        outbox.Property(x => x.Payload).HasColumnType("jsonb").IsRequired();
        outbox.HasIndex(x => new { x.DispatchedAt, x.OccurredAt });
    }
}

public sealed class OtpChallenge
{
    public string PhoneHash { get; set; } = string.Empty;
    public Guid Id { get; set; }
    public string CodeHash { get; set; } = string.Empty;
    public DateTimeOffset ExpiresAt { get; set; }
    public int RemainingAttempts { get; set; }
    public bool Delivered { get; set; }
    public bool Consumed { get; set; }
}

public sealed class OtpSendAttempt
{
    public Guid Id { get; set; }
    public string PhoneHash { get; set; } = string.Empty;
    public DateTimeOffset SentAt { get; set; }
}

public sealed class AuthOutboxMessage
{
    public string? TraceParent { get; set; }
    public Guid Id { get; set; }
    public string Payload { get; set; } = string.Empty;
    public DateTimeOffset OccurredAt { get; set; }
    public DateTimeOffset? DispatchedAt { get; set; }
}
