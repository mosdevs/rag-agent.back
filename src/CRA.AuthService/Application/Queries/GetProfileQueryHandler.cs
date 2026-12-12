using CRA.AuthService.Application.Contracts;
using CRA.AuthService.Application.Interfaces;
using CRA.Shared.Kernel.Cqrs;
using CRA.Shared.Kernel.Results;
using FluentResults;

namespace CRA.AuthService.Application.Queries;

public sealed class GetProfileQueryHandler(IUserRepository users) : IQueryHandler<GetProfileQuery, UserProfileResponse>
{
    public async Task<Result<UserProfileResponse>> Handle(GetProfileQuery request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var user = await users.FindByIdAsync(request.UserId, cancellationToken).ConfigureAwait(false);
        return user is null
            ? Result.Fail<UserProfileResponse>(Errors.NotFound("User"))
            : Result.Ok(UserProfileResponse.FromUser(user));
    }
}
