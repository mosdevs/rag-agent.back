using CRA.Shared.Kernel.Domain;

namespace CRA.AuthService.Domain.Entities;

public sealed class RefreshToken : Entity<Guid>
{
    private RefreshToken() { }

    public Guid UserId { get; private set; }
    public Guid FamilyId { get; private set; }
    public string TokenHash { get; private set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset ExpiresAt { get; private set; }
    public DateTimeOffset? RevokedAt { get; private set; }
    public Guid? ReplacedByTokenId { get; private set; }

    public static RefreshToken Create(Guid userId, Guid familyId, string tokenHash, DateTimeOffset now, DateTimeOffset expiresAt)
    {
        if (userId == Guid.Empty || familyId == Guid.Empty)
        {
            throw new ArgumentException("A user and token family are required.");
        }

        User.ValidateHash(tokenHash, nameof(tokenHash));
        if (expiresAt <= now || expiresAt > now.AddDays(30))
        {
            throw new ArgumentOutOfRangeException(nameof(expiresAt), "Refresh credentials must expire within 30 days.");
        }

        return new RefreshToken
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            FamilyId = familyId,
            TokenHash = tokenHash,
            CreatedAt = now.ToUniversalTime(),
            ExpiresAt = expiresAt.ToUniversalTime()
        };
    }

    public bool IsActive(DateTimeOffset now) => RevokedAt is null && now >= CreatedAt && now < ExpiresAt;

    public void RotateTo(RefreshToken replacement, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(replacement);
        if (!IsActive(now))
        {
            throw new InvalidOperationException("An expired or revoked refresh credential cannot be rotated.");
        }

        if (replacement.Id == Id || replacement.UserId != UserId || replacement.FamilyId != FamilyId
            || replacement.TokenHash == TokenHash || !replacement.IsActive(now))
        {
            throw new InvalidOperationException("A replacement must be a new active credential in the same user family.");
        }

        ReplacedByTokenId = replacement.Id;
        RevokedAt = now.ToUniversalTime();
    }

    public void Revoke(DateTimeOffset now)
    {
        if (now < CreatedAt)
        {
            throw new ArgumentOutOfRangeException(nameof(now), "Revocation must not precede issuance.");
        }

        RevokedAt ??= now.ToUniversalTime();
    }
}
