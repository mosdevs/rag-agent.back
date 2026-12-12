using CRA.AuthService.Api.Contracts;
using CRA.AuthService.Api.Middleware;
using CRA.AuthService.Api.RateLimiting;
using CRA.AuthService.Application.Commands;
using CRA.AuthService.Application.Contracts;
using CRA.AuthService.Application.Queries;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace CRA.AuthService.Api.Controllers;

/// <summary>Provides passwordless login, session refresh, and the current user's profile.</summary>
[ApiController]
[Route("api/auth")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class AuthController(ISender sender) : ControllerBase
{
    /// <summary>Requests a short-lived OTP. Successful responses do not disclose registration status.</summary>
    [HttpPost("otp/send")]
    [AllowAnonymous]
    [EnableRateLimiting(AuthRateLimiting.OtpSendPolicy)]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> SendOtp(SendOtpRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var result = await sender.Send(new SendOtpCommand(request.PhoneNumber), cancellationToken).ConfigureAwait(false);
        return result.IsSuccess ? Accepted() : AuthProblemResults.FromFailure(this, result.Errors);
    }

    /// <summary>Verifies an OTP once and returns a 15-minute access token and rotating 30-day refresh token.</summary>
    [HttpPost("otp/verify")]
    [AllowAnonymous]
    [EnableRateLimiting(AuthRateLimiting.OtpVerifyPolicy)]
    [ProducesResponseType<AuthTokensResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> VerifyOtp(VerifyOtpRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var result = await sender.Send(new VerifyOtpCommand(request.PhoneNumber, request.Code), cancellationToken).ConfigureAwait(false);
        return result.IsSuccess ? Ok(result.Value) : AuthProblemResults.FromFailure(this, result.Errors);
    }

    /// <summary>Rotates a refresh token. This endpoint also works when the access token has expired.</summary>
    [HttpPost("refresh")]
    [AllowAnonymous]
    [EnableRateLimiting(AuthRateLimiting.RefreshPolicy)]
    [ProducesResponseType<AuthTokensResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> Refresh(RefreshTokenRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var result = await sender.Send(new RefreshTokenCommand(request.RefreshToken), cancellationToken).ConfigureAwait(false);
        return result.IsSuccess ? Ok(result.Value) : AuthProblemResults.FromFailure(this, result.Errors);
    }

    /// <summary>Gets the profile identified by the validated JWT subject.</summary>
    [HttpGet("profile")]
    [Authorize]
    [ProducesResponseType<UserProfileResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetProfile(CancellationToken cancellationToken)
    {
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        var result = await sender.Send(new GetProfileQuery(userId), cancellationToken).ConfigureAwait(false);
        return result.IsSuccess ? Ok(result.Value) : AuthProblemResults.FromFailure(this, result.Errors);
    }

    /// <summary>Updates the profile identified by the validated JWT subject.</summary>
    [HttpPut("profile")]
    [Authorize]
    [ProducesResponseType<UserProfileResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UpdateProfile(UpdateProfileRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        var result = await sender.Send(new UpdateProfileCommand(userId, request.FullName, request.AvatarUrl,
            request.Locale, request.Theme), cancellationToken).ConfigureAwait(false);
        return result.IsSuccess ? Ok(result.Value) : AuthProblemResults.FromFailure(this, result.Errors);
    }

    private bool TryGetUserId(out Guid userId) => Guid.TryParse(User.FindFirst("sub")?.Value, out userId) && userId != Guid.Empty;
}
