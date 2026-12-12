using CRA.AuthService.Domain.Entities;

namespace CRA.AuthService.Application.Contracts;

public sealed record AccessToken(string Value, DateTimeOffset ExpiresAt);

public sealed record AuthTokensResponse(
    string AccessToken,
    DateTimeOffset AccessTokenExpiresAt,
    string RefreshToken,
    DateTimeOffset RefreshTokenExpiresAt,
    UserProfileResponse User);

public sealed record UserProfileResponse(
    Guid Id,
    string PhoneNumber,
    string? FullName,
    string? AvatarUrl,
    UserSettingsResponse Settings,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public static UserProfileResponse FromUser(User user)
    {
        ArgumentNullException.ThrowIfNull(user);
        var settings = user.Settings;
        return new UserProfileResponse(user.Id, user.PhoneNumber, user.FullName, user.AvatarUrl,
            new UserSettingsResponse(settings.Locale, settings.Theme), AtContractPrecision(user.CreatedAt),
            AtContractPrecision(user.UpdatedAt));
    }

    // The public profile contract uses microseconds, matching timestamps after a PostgreSQL round trip.
    private static DateTimeOffset AtContractPrecision(DateTimeOffset value) =>
        new(value.UtcTicks - value.UtcTicks % 10, TimeSpan.Zero);
}

public sealed record UserSettingsResponse(string Locale, string Theme);
