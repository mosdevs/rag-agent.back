using CRA.AuthService.Domain.ValueObjects;
using FluentResults;

namespace CRA.AuthService.Application.Interfaces;

public interface IOtpProvider
{
    Task<Result> SendAsync(PhoneNumber phoneNumber, CancellationToken cancellationToken);
    Task<Result> VerifyAsync(PhoneNumber phoneNumber, string code, CancellationToken cancellationToken);
}
