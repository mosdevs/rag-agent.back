using CRA.AuthService.Domain.ValueObjects;

namespace CRA.AuthService.Application.Interfaces;

public interface IPhoneHasher
{
    string Hash(PhoneNumber phoneNumber);
}
