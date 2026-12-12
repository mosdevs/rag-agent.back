using CRA.AuthService.Application.Contracts;
using CRA.Shared.Kernel.Cqrs;

namespace CRA.AuthService.Application.Queries;

public sealed record GetProfileQuery(Guid UserId) : IQuery<UserProfileResponse>;
