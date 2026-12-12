using System.ComponentModel.DataAnnotations;

namespace CRA.AuthService.Api.Contracts;

/// <summary>Requests an OTP for an Iranian mobile phone number.</summary>
public sealed record SendOtpRequest([Required, MaxLength(32)] string PhoneNumber);

/// <summary>Exchanges a phone number and the received OTP for session credentials.</summary>
public sealed record VerifyOtpRequest(
    [Required, MaxLength(32)] string PhoneNumber,
    [Required, MaxLength(6)] string Code);

/// <summary>Exchanges a refresh credential for a new access and refresh token pair.</summary>
public sealed record RefreshTokenRequest([Required, MaxLength(512)] string RefreshToken);

/// <summary>Replaces the authenticated user's display profile and settings.</summary>
public sealed record UpdateProfileRequest(
    [MaxLength(200)] string? FullName,
    [MaxLength(2048)] string? AvatarUrl,
    [Required, MaxLength(10)] string Locale,
    [Required, MaxLength(10)] string Theme);
