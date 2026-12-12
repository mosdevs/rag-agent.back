using System.Diagnostics.CodeAnalysis;
using System.Text;
using CRA.Shared.Kernel.Domain;

namespace CRA.AuthService.Domain.ValueObjects;

/// <summary>An Iranian mobile number in canonical E.164 form.</summary>
public sealed class PhoneNumber : ValueObject
{
    private PhoneNumber(string value) => Value = value;

    public string Value { get; }

    public static PhoneNumber Create(string? value)
    {
        if (!TryCreate(value, out var phoneNumber))
        {
            throw new ArgumentException("A valid Iranian mobile number is required.", nameof(value));
        }

        return phoneNumber;
    }

    public static bool TryCreate(string? value, [NotNullWhen(true)] out PhoneNumber? phoneNumber)
    {
        phoneNumber = null;
        if (string.IsNullOrWhiteSpace(value) || value.Length > 32)
        {
            return false;
        }

        var normalized = new StringBuilder(value.Length);
        foreach (var character in value.Trim())
        {
            var digit = character switch
            {
                >= '\u06f0' and <= '\u06f9' => (char)('0' + character - '\u06f0'),
                >= '\u0660' and <= '\u0669' => (char)('0' + character - '\u0660'),
                _ => character
            };
            if (digit is not (' ' or '-' or '(' or ')'))
            {
                normalized.Append(digit);
            }
        }

        var canonical = normalized.ToString();
        if (canonical.StartsWith("0098", StringComparison.Ordinal))
        {
            canonical = "+" + canonical[2..];
        }
        else if (canonical.StartsWith("09", StringComparison.Ordinal))
        {
            canonical = "+98" + canonical[1..];
        }

        if (canonical.Length != 13 || !canonical.StartsWith("+989", StringComparison.Ordinal)
            || canonical.AsSpan(3).ContainsAnyExceptInRange('0', '9'))
        {
            return false;
        }

        phoneNumber = new PhoneNumber(canonical);
        return true;
    }

    protected override IEnumerable<object?> GetEqualityComponents()
    {
        yield return Value;
    }
}
