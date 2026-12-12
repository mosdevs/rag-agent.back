using CRA.AuthService.Application.Contracts;
using CRA.AuthService.Application.Interfaces;
using CRA.AuthService.Domain.ValueObjects;
using CRA.Shared.Kernel.Cqrs;
using CRA.Shared.Kernel.Results;
using FluentResults;

namespace CRA.AuthService.Application.Commands;

public sealed class UpdateProfileCommandHandler(IUserRepository users, TimeProvider timeProvider)
    : ICommandHandler<UpdateProfileCommand, UserProfileResponse>
{
    public async Task<Result<UserProfileResponse>> Handle(UpdateProfileCommand request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var user = await users.FindByIdAsync(request.UserId, cancellationToken).ConfigureAwait(false);
        if (user is null)
        {
            return Result.Fail<UserProfileResponse>(Errors.NotFound("User"));
        }

        user.UpdateProfile(request.FullName, request.AvatarUrl, UserSettings.Create(request.Locale, request.Theme), timeProvider.GetUtcNow());
        await users.UpdateAsync(user, cancellationToken).ConfigureAwait(false);
        return Result.Ok(UserProfileResponse.FromUser(user));
    }
}
