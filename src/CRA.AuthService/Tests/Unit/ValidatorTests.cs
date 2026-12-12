using CRA.AuthService.Application.Commands;
using CRA.AuthService.Application.Validators;
using Xunit;

namespace CRA.AuthService.Tests.Unit;

public sealed class ValidatorTests
{
    [Theory]
    [InlineData("123456", true)]
    [InlineData("012345", true)]
    [InlineData("12345", false)]
    [InlineData("1234567", false)]
    [InlineData("abcdef", false)]
    [InlineData("۱۲۳۴۵۶", false)]
    public void VerifyOtpRequiresExactlySixAsciiDigits(string code, bool valid)
    {
        var result = new VerifyOtpCommandValidator().Validate(new VerifyOtpCommand("09123456789", code));

        Assert.Equal(valid, result.IsValid);
    }

    [Fact]
    public void ProfileValidatorRejectsUnsafeInputAndMissingIdentity()
    {
        var result = new UpdateProfileCommandValidator().Validate(new UpdateProfileCommand(Guid.Empty,
            new string('x', 201), "javascript:alert(1)", "fr", "unknown"));

        Assert.False(result.IsValid);
        Assert.Equal(["UserId", "FullName", "AvatarUrl", "Locale", "Theme"], result.Errors.Select(error => error.PropertyName));
    }

    [Fact]
    public void ProfileValidatorAllowsClearingOptionalFieldsAndAllSupportedSettings()
    {
        var validator = new UpdateProfileCommandValidator();
        foreach (var locale in (string[])["fa", "en"])
        {
            foreach (var theme in (string[])["light", "dark", "system"])
            {
                Assert.True(validator.Validate(new UpdateProfileCommand(Guid.NewGuid(), null, null, locale, theme)).IsValid);
            }
        }
    }

    [Theory]
    [InlineData(31)]
    [InlineData(513)]
    public void RefreshValidatorRejectsCredentialsOutsideLengthBounds(int length)
    {
        Assert.False(new RefreshTokenCommandValidator().Validate(new RefreshTokenCommand(new string('x', length))).IsValid);
    }
}
