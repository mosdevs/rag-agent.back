using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using CRA.AuthService.Application.Contracts;
using CRA.AuthService.Application.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;
using Xunit;

namespace CRA.AuthService.Tests.Api;

public sealed class AuthEndpointTests(AuthApiFixture fixture) : IClassFixture<AuthApiFixture>
{
    [Fact]
    public async Task OtpLogin_IssuesRs256CredentialsAndAuthenticatedProfile()
    {
        var factory = fixture.CreateFactory();
        await using var factoryScope = factory.ConfigureAwait(true);
        using var client = factory.CreateHttpsClient();
        var phone = fixture.NewPhone();
        var before = DateTimeOffset.UtcNow;
        var tokens = await factory.LoginAsync(client, phone).ConfigureAwait(true);
        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(tokens.AccessToken);
        Assert.Equal("RS256", jwt.Header.Alg);
        Assert.Equal(tokens.User.Id.ToString(), jwt.Subject);
        Assert.Equal(phone, tokens.User.PhoneNumber);
        Assert.InRange(tokens.AccessTokenExpiresAt, before.AddMinutes(15), DateTimeOffset.UtcNow.AddMinutes(15));
        Assert.InRange(tokens.RefreshTokenExpiresAt, before.AddDays(30), DateTimeOffset.UtcNow.AddDays(30));
        Assert.Equal("fa", tokens.User.Settings.Locale);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokens.AccessToken);
        using var profile = await client.GetAsync("/api/auth/profile").ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, profile.StatusCode);
        Assert.True(profile.Headers.CacheControl?.NoStore);
        Assert.True(profile.Headers.CacheControl?.NoCache);
        var body = await profile.Content.ReadFromJsonAsync<UserProfileResponse>().ConfigureAwait(true);
        Assert.Equal(tokens.User, body);

        using var reused = await client.PostAsJsonAsync("/api/auth/otp/verify",
            new { phoneNumber = phone, code = factory.GetCode(phone) }).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Unauthorized, reused.StatusCode);
        Assert.Equal("application/problem+json", reused.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Refresh_WorksWithoutValidAccessTokenAndRejectsReuseFamily()
    {
        var factory = fixture.CreateFactory();
        await using var factoryScope = factory.ConfigureAwait(true);
        using var client = factory.CreateHttpsClient();
        var initial = await factory.LoginAsync(client, fixture.NewPhone()).ConfigureAwait(true);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.CreateToken(initial.User.Id, expired: true));

        using var refreshed = await client.PostAsJsonAsync("/api/auth/refresh", new { initial.RefreshToken }).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        var next = await refreshed.Content.ReadFromJsonAsync<AuthTokensResponse>().ConfigureAwait(true);
        Assert.NotNull(next);
        Assert.NotEqual(initial.RefreshToken, next.RefreshToken);
        Assert.Equal(initial.User.Id, next.User.Id);

        using var replay = await client.PostAsJsonAsync("/api/auth/refresh", new { initial.RefreshToken }).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
        using var revokedReplacement = await client.PostAsJsonAsync("/api/auth/refresh", new { next.RefreshToken }).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Unauthorized, revokedReplacement.StatusCode);
    }

    [Fact]
    public async Task ProfileUpdate_UsesJwtSubjectDespiteCallerSuppliedUserIdentifier()
    {
        var factory = fixture.CreateFactory();
        await using var factoryScope = factory.ConfigureAwait(true);
        using var client = factory.CreateHttpsClient();
        var first = await factory.LoginAsync(client, fixture.NewPhone()).ConfigureAwait(true);
        var second = await factory.LoginAsync(client, fixture.NewPhone()).ConfigureAwait(true);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", first.AccessToken);
        using var updated = await client.PutAsJsonAsync("/api/auth/profile", new
        {
            userId = second.User.Id,
            fullName = "کاربر اول",
            avatarUrl = "https://images.example/avatar.png",
            locale = "en",
            theme = "light"
        }).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        var profile = await updated.Content.ReadFromJsonAsync<UserProfileResponse>().ConfigureAwait(true);
        Assert.Equal(first.User.Id, profile?.Id);
        Assert.Equal("کاربر اول", profile?.FullName);
        Assert.Equal(new UserSettingsResponse("en", "light"), profile?.Settings);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", second.AccessToken);
        using var other = await client.GetAsync($"/api/auth/profile?userId={first.User.Id}").ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
        var untouched = await other.Content.ReadFromJsonAsync<UserProfileResponse>().ConfigureAwait(true);
        Assert.Equal(second.User, untouched);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("expired")]
    [InlineData("issuer")]
    [InlineData("audience")]
    [InlineData("signature")]
    [InlineData("algorithm")]
    [InlineData("subject")]
    public async Task Profile_RejectsInvalidAccessCredentials(string scenario)
    {
        var factory = fixture.CreateFactory();
        await using var factoryScope = factory.ConfigureAwait(true);
        using var client = factory.CreateHttpsClient();
        var id = Guid.NewGuid();
        var token = scenario switch
        {
            "missing" => null,
            "expired" => fixture.CreateToken(id, expired: true),
            "issuer" => fixture.CreateToken(id, issuer: "untrusted-issuer"),
            "audience" => fixture.CreateToken(id, audience: "another-service"),
            "signature" => fixture.CreateToken(id, wrongKey: true),
            "algorithm" => fixture.CreateWrongAlgorithmToken(id),
            "subject" => fixture.CreateToken(id, subject: "not-a-user-id"),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        using var response = await client.GetAsync("/api/auth/profile").ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>().ConfigureAwait(true);
        Assert.Equal(401, problem?.Status);
        Assert.Null(problem?.Detail);
    }

    [Fact]
    public async Task InvalidBodies_ReturnSanitizedValidationProblems()
    {
        var factory = fixture.CreateFactory();
        await using var factoryScope = factory.ConfigureAwait(true);
        using var client = factory.CreateHttpsClient();
        using var malformedBody = new StringContent("{\"phoneNumber\":", Encoding.UTF8, "application/json");
        using var malformed = await client.PostAsync("/api/auth/otp/send", malformedBody).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        Assert.Equal("application/problem+json", malformed.Content.Headers.ContentType?.MediaType);
        var problem = await malformed.Content.ReadFromJsonAsync<ValidationProblemDetails>().ConfigureAwait(true);
        Assert.NotNull(problem);
        Assert.Equal("The request body is invalid.", Assert.Single(problem.Errors["request"]));

        using var invalid = await client.PostAsJsonAsync("/api/auth/otp/verify", new { phoneNumber = "invalid", code = "123456" }).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal("application/problem+json", invalid.Content.Headers.ContentType?.MediaType);
        var text = await invalid.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.DoesNotContain("123456", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OtpSend_EnforcesRateLimitAcrossNormalizedPhoneFormats()
    {
        var factory = fixture.CreateFactory();
        await using var factoryScope = factory.ConfigureAwait(true);
        using var client = factory.CreateHttpsClient();
        var phone = fixture.NewPhone();
        var forms = new[] { phone, "0" + phone[3..], "0098" + phone[3..] };
        foreach (var form in forms)
        {
            using var response = await client.PostAsJsonAsync("/api/auth/otp/send", new { phoneNumber = form }).ConfigureAwait(true);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        }

        using var limited = await client.PostAsJsonAsync("/api/auth/otp/send", new { phoneNumber = phone }).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal("application/problem+json", limited.Content.Headers.ContentType?.MediaType);
        Assert.NotNull(limited.Headers.RetryAfter);
        var problem = await limited.Content.ReadFromJsonAsync<ProblemDetails>().ConfigureAwait(true);
        Assert.Equal("Too many requests", problem?.Title);
    }

    [Fact]
    public async Task UnexpectedRepositoryFailure_ReturnsSanitizedProblemDetails()
    {
        var userId = Guid.NewGuid();
        const string sensitiveMessage = "internal-sensitive-provider-message";
        var repository = new Mock<IUserRepository>();
        repository.Setup(store => store.FindByIdAsync(userId, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException(sensitiveMessage));
        var factory = fixture.CreateFactory();
        await using var factoryScope = factory.ConfigureAwait(true);
        var failingFactory = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IUserRepository>();
            services.AddSingleton(repository.Object);
        }));
        await using var failingFactoryScope = failingFactory.ConfigureAwait(true);
        using var client = failingFactory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.CreateToken(userId));

        using var response = await client.GetAsync("/api/auth/profile").ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
        Assert.DoesNotContain(sensitiveMessage, body, StringComparison.Ordinal);
        Assert.DoesNotContain(nameof(InvalidOperationException), body, StringComparison.Ordinal);
        var problem = JsonSerializer.Deserialize<ProblemDetails>(body, JsonSerializerOptions.Web);
        Assert.NotNull(problem);
        Assert.Equal(500, problem.Status);
        Assert.Equal("Unable to complete the request", problem.Title);
        Assert.Null(problem.Detail);
        Assert.True(problem.Extensions.ContainsKey("traceId"));
    }

    [Fact]
    public async Task OtpSend_EnforcesIpLimitBeforePhoneValidation()
    {
        var factory = fixture.CreateFactory();
        await using var factoryScope = factory.ConfigureAwait(true);
        using var client = factory.CreateHttpsClient();
        for (var request = 0; request < 10; request++)
        {
            using var invalid = await client.PostAsJsonAsync("/api/auth/otp/send", new { phoneNumber = "invalid" }).ConfigureAwait(true);
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        }

        using var response = await client.PostAsJsonAsync("/api/auth/otp/send", new { phoneNumber = "invalid" }).ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.NotNull(response.Headers.RetryAfter);
    }

    [Fact]
    public async Task OpenApi_DocumentsAllAuthRoutesAndProtectedProfile()
    {
        var factory = fixture.CreateFactory();
        await using var factoryScope = factory.ConfigureAwait(true);
        using var client = factory.CreateHttpsClient();
        using var response = await client.GetAsync("/swagger/v1/swagger.json").ConfigureAwait(true);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(true));
        var paths = json.RootElement.GetProperty("paths");
        Assert.True(paths.GetProperty("/api/auth/otp/send").TryGetProperty("post", out _));
        Assert.True(paths.GetProperty("/api/auth/otp/verify").TryGetProperty("post", out _));
        Assert.True(paths.GetProperty("/api/auth/refresh").TryGetProperty("post", out _));
        Assert.True(paths.GetProperty("/api/auth/profile").TryGetProperty("put", out _));
        Assert.Equal(1, paths.GetProperty("/api/auth/profile").GetProperty("get").GetProperty("security").GetArrayLength());
        Assert.False(paths.GetProperty("/api/auth/otp/send").GetProperty("post").TryGetProperty("security", out _));
    }
}
