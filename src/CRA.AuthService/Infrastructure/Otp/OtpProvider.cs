using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using CRA.AuthService.Application.Interfaces;
using CRA.AuthService.Domain.ValueObjects;
using CRA.AuthService.Infrastructure.Authentication;
using CRA.AuthService.Infrastructure.Persistence;
using CRA.Shared.Kernel.Results;
using FluentResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CRA.AuthService.Infrastructure.Otp;

public sealed class OtpProvider(AuthDbContext db, SmsIrClient smsClient, IPhoneHasher phoneHasher,
    IOptions<SecretOptions> secrets, TimeProvider timeProvider) : IOtpProvider
{
    public async Task<Result> SendAsync(PhoneNumber phoneNumber, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(phoneNumber);
        var phoneHash = phoneHasher.Hash(phoneNumber);
        var now = timeProvider.GetUtcNow();
        var minuteAgo = now.AddMinutes(-1);
        var hourAgo = now.AddHours(-1);
        var code = RandomNumberGenerator.GetInt32(1_000_000).ToString("D6", CultureInfo.InvariantCulture);
        var challengeId = Guid.NewGuid();

        var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using (transaction.ConfigureAwait(false))
        {
            await PostgresLocks.AcquireAsync(db, "otp:" + phoneHash, cancellationToken).ConfigureAwait(false);
            // Reservations count even if SMS fails, bounding paid-provider calls across all service replicas.
            var sends = db.OtpSendAttempts.Where(x => x.PhoneHash == phoneHash && x.SentAt > hourAgo);
            if (await sends.CountAsync(cancellationToken).ConfigureAwait(false) >= 10
                || await sends.CountAsync(x => x.SentAt > minuteAgo, cancellationToken).ConfigureAwait(false) >= 3)
            {
                return Result.Fail(Errors.RateLimited("OTP request limit reached. Please try again later."));
            }

            await db.OtpSendAttempts.Where(x => x.PhoneHash == phoneHash && x.SentAt <= hourAgo)
                .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
            db.OtpSendAttempts.Add(new OtpSendAttempt { Id = Guid.NewGuid(), PhoneHash = phoneHash, SentAt = now });
            var challenge = await db.OtpChallenges.FindAsync([phoneHash], cancellationToken).ConfigureAwait(false);
            if (challenge is null)
            {
                challenge = new OtpChallenge { PhoneHash = phoneHash };
                db.OtpChallenges.Add(challenge);
            }

            challenge.Id = challengeId;
            challenge.CodeHash = HashCode(phoneHash, challengeId, code);
            challenge.ExpiresAt = now.AddMinutes(5);
            challenge.RemainingAttempts = 5;
            challenge.Consumed = false;
            challenge.Delivered = false;
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        var delivered = await smsClient.SendAsync(phoneNumber.Value, code, cancellationToken).ConfigureAwait(false);
        if (!delivered)
        {
            return Result.Fail(new Error("SMS delivery is currently unavailable.").WithMetadata("ErrorCode", "SERVICE_UNAVAILABLE"));
        }

        // A delayed response from an older send must never activate a newer challenge.
        await db.OtpChallenges.Where(x => x.PhoneHash == phoneHash && x.Id == challengeId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Delivered, true), cancellationToken).ConfigureAwait(false);
        return Result.Ok();
    }

    public async Task<Result> VerifyAsync(PhoneNumber phoneNumber, string code, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(phoneNumber);
        var phoneHash = phoneHasher.Hash(phoneNumber);
        var now = timeProvider.GetUtcNow();
        var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var transactionScope = transaction.ConfigureAwait(false);
        await PostgresLocks.AcquireAsync(db, "otp:" + phoneHash, cancellationToken).ConfigureAwait(false);
        // A context can be reused after SendAsync, whose database activation bypassed its change tracker.
        var challenge = await db.OtpChallenges.SingleOrDefaultAsync(x => x.PhoneHash == phoneHash, cancellationToken)
            .ConfigureAwait(false);
        if (challenge is not null)
        {
            await db.Entry(challenge).ReloadAsync(cancellationToken).ConfigureAwait(false);
        }

        if (challenge is null || !challenge.Delivered || challenge.Consumed || challenge.ExpiresAt <= now
            || challenge.RemainingAttempts <= 0)
        {
            return InvalidCode();
        }

        challenge.RemainingAttempts--;
        var actual = Convert.FromHexString(HashCode(phoneHash, challenge.Id, code));
        var expected = Convert.FromHexString(challenge.CodeHash);
        var valid = CryptographicOperations.FixedTimeEquals(actual, expected);
        if (valid)
        {
            // The challenge has no remaining purpose after a successful single-use verification.
            // Remove its code hash promptly instead of retaining it until another send replaces it.
            db.OtpChallenges.Remove(challenge);
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return valid ? Result.Ok() : InvalidCode();
    }

    private string HashCode(string phoneHash, Guid challengeId, string code) =>
        Convert.ToHexString(HMACSHA256.HashData(Convert.FromBase64String(secrets.Value.OtpHashKey),
            Encoding.UTF8.GetBytes($"{phoneHash}:{challengeId:N}:{code}")));

    private static Result InvalidCode() => Result.Fail(Errors.Unauthorized("Invalid or expired OTP."));
}
