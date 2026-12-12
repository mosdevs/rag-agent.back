using CRA.AuthService.Domain.Entities;
using CRA.AuthService.Domain.Events;
using CRA.AuthService.Domain.ValueObjects;
using Xunit;

namespace CRA.AuthService.Tests.Unit;

public sealed class PhoneNumberTests
{
    [Theory]
    [InlineData("09123456789")]
    [InlineData("+989123456789")]
    [InlineData("00989123456789")]
    [InlineData("۰۹۱۲۳۴۵۶۷۸۹")]
    [InlineData("٠٩١٢٣٤٥٦٧٨٩")]
    [InlineData(" (+98) 912-345-6789 ")]
    public void CommonFormatsNormalizeToOneIdentity(string input)
    {
        var phoneNumber = PhoneNumber.Create(input);

        Assert.Equal("+989123456789", phoneNumber.Value);
        Assert.Equal(PhoneNumber.Create("09123456789"), phoneNumber);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("+12025550123")]
    [InlineData("02112345678")]
    [InlineData("0912345678")]
    [InlineData("091234567890")]
    [InlineData("0912345678x")]
    public void InvalidPhonesAreRejected(string? input)
    {
        Assert.False(PhoneNumber.TryCreate(input, out var phoneNumber));
        Assert.Null(phoneNumber);
        Assert.Throws<ArgumentException>(() => PhoneNumber.Create(input));
    }

    [Fact]
    public void InteriorControlCharactersAreRejected()
    {
        Assert.False(PhoneNumber.TryCreate("+98912345678\n9", out _));
    }
}

public sealed class UserTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly string PhoneHash = new('A', 64);

    [Fact]
    public void RegistrationCreatesDefaultProfileAndMinimalDomainEvent()
    {
        var user = User.Register(PhoneNumber.Create("09123456789"), PhoneHash, Now);

        Assert.NotEqual(Guid.Empty, user.Id);
        Assert.Equal("+989123456789", user.PhoneNumber);
        Assert.Equal(PhoneHash, user.PhoneHash);
        Assert.Null(user.FullName);
        Assert.Null(user.AvatarUrl);
        Assert.Equal(UserSettings.Default, user.Settings);
        Assert.Equal("{\"locale\":\"fa\",\"theme\":\"dark\"}", user.SettingsJson);
        Assert.Equal(Now, user.CreatedAt);
        Assert.Equal(Now, user.UpdatedAt);
        var registered = Assert.IsType<UserRegistered>(Assert.Single(user.DomainEvents));
        Assert.Equal(user.Id, registered.UserId);
        Assert.Equal(Now, registered.OccurredOn);
        Assert.NotEqual(Guid.Empty, registered.EventId);
    }

    [Fact]
    public void ProfileCanBeUpdatedAndOptionalFieldsCleared()
    {
        var user = User.Register(PhoneNumber.Create("09123456789"), PhoneHash, Now);

        user.UpdateProfile("  علی رضایی  ", "https://example.test/avatar.png", UserSettings.Create("en", "system"), Now.AddMinutes(1));

        Assert.Equal("علی رضایی", user.FullName);
        Assert.Equal("https://example.test/avatar.png", user.AvatarUrl);
        Assert.Equal(UserSettings.Create("en", "system"), user.Settings);
        Assert.Equal(Now, user.CreatedAt);
        Assert.Equal(Now.AddMinutes(1), user.UpdatedAt);

        user.UpdateProfile(" ", null, UserSettings.Default, Now.AddMinutes(2));

        Assert.Null(user.FullName);
        Assert.Null(user.AvatarUrl);
        Assert.Equal(UserSettings.Default, user.Settings);
    }

    [Theory]
    [InlineData("http://example.test/avatar.png")]
    [InlineData("javascript:alert(1)")]
    [InlineData("/avatar.png")]
    [InlineData("https://username:password@example.test/avatar.png")]
    public void ProfileRejectsUnsafeAvatarUrls(string avatarUrl)
    {
        var user = User.Register(PhoneNumber.Create("09123456789"), PhoneHash, Now);

        Assert.Throws<ArgumentException>(() => user.UpdateProfile("Name", avatarUrl, UserSettings.Default, Now));
        Assert.Null(user.FullName);
        Assert.Null(user.AvatarUrl);
        Assert.Equal(Now, user.UpdatedAt);
    }

    [Fact]
    public void ProfileRejectsOversizedOrControlCharacterNamesAndBackdatedUpdates()
    {
        var user = User.Register(PhoneNumber.Create("09123456789"), PhoneHash, Now);

        Assert.Throws<ArgumentException>(() => user.UpdateProfile(new string('x', 201), null, UserSettings.Default, Now));
        Assert.Throws<ArgumentException>(() => user.UpdateProfile("Name\r\n", null, UserSettings.Default, Now));
        Assert.Throws<ArgumentOutOfRangeException>(() => user.UpdateProfile("Name", null, UserSettings.Default, Now.AddSeconds(-1)));
        Assert.Null(user.FullName);
    }

    [Theory]
    [InlineData("fr", "dark")]
    [InlineData("fa", "custom")]
    public void UnsupportedSettingsAreRejected(string locale, string theme)
    {
        Assert.Throws<ArgumentException>(() => UserSettings.Create(locale, theme));
    }

    [Fact]
    public void SettingsRoundTripRetainsTheirValue()
    {
        var settings = UserSettings.Create("en", "light");

        Assert.Equal(settings, UserSettings.FromJson(settings.ToJson()));
        Assert.NotEqual(UserSettings.Default, settings);
    }
}

public sealed class RefreshTokenTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly string OriginalHash = new('A', 64);
    private static readonly string ReplacementHash = new('B', 64);

    [Fact]
    public void RotationRevokesPreviousTokenAndKeepsFamily()
    {
        var original = NewToken();
        var replacement = RefreshToken.Create(original.UserId, original.FamilyId, ReplacementHash, Now.AddMinutes(1), Now.AddDays(30));

        original.RotateTo(replacement, Now.AddMinutes(1));

        Assert.Equal(Now.AddMinutes(1), original.RevokedAt);
        Assert.Equal(replacement.Id, original.ReplacedByTokenId);
        Assert.False(original.IsActive(Now.AddMinutes(1)));
        Assert.True(replacement.IsActive(Now.AddMinutes(1)));
        Assert.Throws<InvalidOperationException>(() => original.RotateTo(replacement, Now.AddMinutes(2)));
    }

    [Fact]
    public void ExpiryBoundaryAndRevocationRejectFurtherUse()
    {
        var original = NewToken();

        Assert.False(original.IsActive(Now.AddTicks(-1)));
        Assert.True(original.IsActive(Now));
        Assert.True(original.IsActive(original.ExpiresAt.AddTicks(-1)));
        Assert.False(original.IsActive(original.ExpiresAt));
        original.Revoke(Now.AddMinutes(1));
        original.Revoke(Now.AddMinutes(2));
        Assert.Equal(Now.AddMinutes(1), original.RevokedAt);
        Assert.False(original.IsActive(Now.AddMinutes(3)));
    }

    [Fact]
    public void ExpiredTokenCannotBeRotated()
    {
        var original = NewToken();
        var replacement = RefreshToken.Create(original.UserId, original.FamilyId, ReplacementHash,
            original.ExpiresAt, original.ExpiresAt.AddDays(30));

        Assert.Throws<InvalidOperationException>(() => original.RotateTo(replacement, original.ExpiresAt));
        Assert.Null(original.ReplacedByTokenId);
    }

    [Fact]
    public void RotationRejectsAnotherUserOrFamily()
    {
        var original = NewToken();
        var anotherUser = RefreshToken.Create(Guid.NewGuid(), original.FamilyId, ReplacementHash, Now, Now.AddDays(30));
        var anotherFamily = RefreshToken.Create(original.UserId, Guid.NewGuid(), ReplacementHash, Now, Now.AddDays(30));

        Assert.Throws<InvalidOperationException>(() => original.RotateTo(anotherUser, Now));
        Assert.Throws<InvalidOperationException>(() => original.RotateTo(anotherFamily, Now));
        Assert.True(original.IsActive(Now));
    }

    [Fact]
    public void IssuanceRejectsNonHashesAndInvalidLifetime()
    {
        Assert.Throws<ArgumentException>(() => RefreshToken.Create(Guid.NewGuid(), Guid.NewGuid(), "raw-secret", Now, Now.AddDays(30)));
        Assert.Throws<ArgumentOutOfRangeException>(() => RefreshToken.Create(Guid.NewGuid(), Guid.NewGuid(), OriginalHash, Now, Now));
        Assert.Throws<ArgumentOutOfRangeException>(() => RefreshToken.Create(Guid.NewGuid(), Guid.NewGuid(), OriginalHash, Now, Now.AddDays(30).AddTicks(1)));
    }

    private static RefreshToken NewToken() => RefreshToken.Create(Guid.NewGuid(), Guid.NewGuid(), OriginalHash, Now, Now.AddDays(30));
}
