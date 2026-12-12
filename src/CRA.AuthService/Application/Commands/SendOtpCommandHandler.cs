using CRA.AuthService.Application.Interfaces;
using CRA.AuthService.Domain.ValueObjects;
using CRA.Shared.Kernel.Cqrs;
using CRA.Shared.Kernel.Results;
using FluentResults;

namespace CRA.AuthService.Application.Commands;

public sealed class SendOtpCommandHandler(IOtpProvider otpProvider) : ICommandHandler<SendOtpCommand>
{
    public Task<Result> Handle(SendOtpCommand request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!PhoneNumber.TryCreate(request.PhoneNumber, out var phoneNumber))
        {
            return Task.FromResult(Result.Fail(Errors.Validation(nameof(request.PhoneNumber), "A valid Iranian mobile number is required.")));
        }

        return otpProvider.SendAsync(phoneNumber, cancellationToken);
    }
}
