using CRA.AuthService.Application.Contracts;
using CRA.AuthService.Domain.Entities;

namespace CRA.AuthService.Application.Interfaces;

public interface IJwtTokenGenerator
{
    AccessToken Generate(User user);
    string CreateRefreshToken();
    string HashRefreshToken(string token);
}
