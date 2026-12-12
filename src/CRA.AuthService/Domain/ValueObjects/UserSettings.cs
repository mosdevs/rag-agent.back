using System.Text.Json;
using CRA.Shared.Kernel.Domain;

namespace CRA.AuthService.Domain.ValueObjects;

public sealed class UserSettings : ValueObject
{
    private UserSettings(string locale, string theme)
    {
        Locale = locale;
        Theme = theme;
    }

    public static UserSettings Default { get; } = new("fa", "dark");
    public string Locale { get; }
    public string Theme { get; }

    public static UserSettings Create(string locale, string theme)
    {
        if (locale is not ("fa" or "en"))
        {
            throw new ArgumentException("Locale must be fa or en.", nameof(locale));
        }

        if (theme is not ("light" or "dark" or "system"))
        {
            throw new ArgumentException("Theme must be light, dark or system.", nameof(theme));
        }

        return new UserSettings(locale, theme);
    }

    public string ToJson() => JsonSerializer.Serialize(new { locale = Locale, theme = Theme });

    public static UserSettings FromJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        return Create(document.RootElement.GetProperty("locale").GetString() ?? string.Empty,
            document.RootElement.GetProperty("theme").GetString() ?? string.Empty);
    }

    protected override IEnumerable<object?> GetEqualityComponents()
    {
        yield return Locale;
        yield return Theme;
    }
}
