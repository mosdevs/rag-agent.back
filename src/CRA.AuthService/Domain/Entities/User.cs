using CRA.AuthService.Domain.Events;
using CRA.AuthService.Domain.ValueObjects;
using CRA.Shared.Kernel.Domain;

namespace CRA.AuthService.Domain.Entities;

public sealed class User : AggregateRoot<Guid>
{
    private User() { }

    public string PhoneHash { get; private set; } = string.Empty;
    public string PhoneNumber { get; private set; } = string.Empty;
    public string? FullName { get; private set; }
    public string? AvatarUrl { get; private set; }
    public string SettingsJson { get; private set; } = UserSettings.Default.ToJson();
    public UserSettings Settings => UserSettings.FromJson(SettingsJson);
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public static User Register(PhoneNumber phoneNumber, string phoneHash, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(phoneNumber);
        ValidateHash(phoneHash, nameof(phoneHash));
        var user = new User
        {
            Id = Guid.NewGuid(),
            PhoneNumber = phoneNumber.Value,
            PhoneHash = phoneHash,
            CreatedAt = now.ToUniversalTime(),
            UpdatedAt = now.ToUniversalTime()
        };
        user.AddDomainEvent(new UserRegistered(user.Id) { OccurredOn = user.CreatedAt });
        return user;
    }

    public void UpdateProfile(string? fullName, string? avatarUrl, UserSettings settings, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!IsValidFullName(fullName))
        {
            throw new ArgumentException("Full name must contain at most 200 characters and no control characters.", nameof(fullName));
        }

        if (!IsValidAvatarUrl(avatarUrl))
        {
            throw new ArgumentException("Avatar URL must be an absolute HTTPS URL without credentials.", nameof(avatarUrl));
        }

        if (now < UpdatedAt)
        {
            throw new ArgumentOutOfRangeException(nameof(now), "Profile updates must not precede the last update.");
        }

        FullName = string.IsNullOrWhiteSpace(fullName) ? null : fullName.Trim();
        AvatarUrl = string.IsNullOrWhiteSpace(avatarUrl) ? null : avatarUrl.Trim();
        SettingsJson = settings.ToJson();
        UpdatedAt = now.ToUniversalTime();
    }

    public static bool IsValidFullName(string? fullName) =>
        fullName is null || (fullName.Length <= 200 && !fullName.Any(char.IsControl));

    public static bool IsValidAvatarUrl(string? avatarUrl) => string.IsNullOrWhiteSpace(avatarUrl)
        || (avatarUrl.Length <= 2048 && Uri.TryCreate(avatarUrl, UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0);

    internal static void ValidateHash(string hash, string parameterName)
    {
        if (hash is null || hash.Length != 64 || hash.Any(character => !char.IsAsciiHexDigit(character)))
        {
            throw new ArgumentException("A 256-bit hexadecimal hash is required.", parameterName);
        }
    }

}
