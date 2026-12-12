using System.Globalization;
using System.Text.Json;
using Avalonia.Markup.Xaml;

namespace RustText.Demo;

internal static class Ui
{
    internal static readonly (string Code, string Name)[] Languages =
    [
        ("ar", "العربية"), ("bn", "বাংলা"), ("cs", "Čeština"), ("de", "Deutsch"),
        ("en", "English"), ("es", "Español"), ("fa", "فارسی"), ("fr", "Français"),
        ("hi", "हिन्दी"), ("id", "Bahasa Indonesia"), ("it", "Italiano"), ("ja", "日本語"),
        ("ko", "한국어"), ("nl", "Nederlands"), ("pl", "Polski"), ("pt", "Português"),
        ("ru", "Русский"), ("th", "ไทย"), ("tr", "Türkçe"), ("uk", "Українська"),
        ("vi", "Tiếng Việt"), ("zh-Hans", "简体中文"), ("zh-Hant", "繁體中文")
    ];

    private static IReadOnlyDictionary<string, string>? _messages;

    internal static string? Normalize(string? language) =>
        Languages.FirstOrDefault(item => string.Equals(item.Code, language, StringComparison.OrdinalIgnoreCase)).Code;

    internal static string Resolve(string? preference, CultureInfo systemLanguage)
    {
        if (Normalize(preference) is { } selected) return selected;
        for (var culture = systemLanguage; culture != CultureInfo.InvariantCulture; culture = culture.Parent)
        {
            if (Normalize(culture.Name) is { } code) return code;
            if (culture.Name == "zh") return "zh-Hans";
        }
        return "en";
    }

    internal static IReadOnlyDictionary<string, string> Load(string code)
    {
        using var stream = typeof(Ui).Assembly.GetManifestResourceStream($"RustText.Languages.{code}.json")
            ?? throw new InvalidOperationException($"Missing UI language: {code}");
        using var document = JsonDocument.Parse(stream);
        return document.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!);
    }

    // Choose once before Avalonia creates any controls, including shared templates.
    internal static void Initialize(string? preference)
    {
        var code = Resolve(preference, CultureInfo.CurrentUICulture);
        _messages = code == "ru" ? null : Load(code);
    }

    internal static string Text(string source) => _messages?.GetValueOrDefault(source) ?? source;

    internal static string Format(FormattableString message) =>
        string.Format(CultureInfo.CurrentCulture, Text(message.Format), message.GetArguments());
}

internal sealed class TranslateExtension(string source) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider) => Ui.Text(source);
}
