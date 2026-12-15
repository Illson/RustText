using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace RustText.Demo;

internal static class Ui
{
    internal static readonly (string Code, string Name)[] Languages =
    [
        ("ru", "Русский"), ("en", "English"),
        ("ar", "العربية"), ("bn", "বাংলা"), ("cs", "Čeština"), ("de", "Deutsch"),
        ("es", "Español"), ("fa", "فارسی"), ("fr", "Français"),
        ("hi", "हिन्दी"), ("id", "Bahasa Indonesia"), ("it", "Italiano"), ("ja", "日本語"),
        ("ko", "한국어"), ("nl", "Nederlands"), ("pl", "Polski"), ("pt", "Português"),
        ("th", "ไทย"), ("tr", "Türkçe"), ("uk", "Українська"),
        ("vi", "Tiếng Việt"), ("zh-Hans", "简体中文"), ("zh-Hant", "繁體中文")
    ];

    private static volatile IReadOnlyDictionary<string, string>? _messages;
    private static readonly ConcurrentDictionary<string, string> Russian = new();
    private static readonly ConditionalWeakTable<string, object> Sources = new();
    internal static string Language { get; private set; } = "ru";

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

    // Persistent Windows labels must ignore a language preview in another window.
    internal static IReadOnlyDictionary<string, string>? MessagesFor(string? preference)
    {
        var code = Resolve(preference, CultureInfo.CurrentUICulture);
        return code == Language ? _messages : code == "ru" ? null : Load(code);
    }

    internal static bool Initialize(string? preference)
    {
        var code = Resolve(preference, CultureInfo.CurrentUICulture);
        if (Language == code) return false;
        var messages = code == "ru" ? null : Load(code);
        if (messages is not null)
            foreach (var (source, translation) in messages) Sources.Add(translation, source);
        _messages = messages;
        Language = code;
        return true;
    }

    // Track by reference, never by value: user text can be identical to a caption.
    internal static string Text(string source) => _messages?.GetValueOrDefault(source)
        ?? Russian.GetOrAdd(source, static key =>
        {
            var label = new string(key.AsSpan());
            Sources.Add(label, key);
            return label;
        });

    internal static string Format(FormattableString message)
    {
        var label = string.Format(CultureInfo.CurrentCulture, Text(message.Format), message.GetArguments());
        Sources.Add(label, message);
        return label;
    }

    internal static bool IsLabel(string value) => Sources.TryGetValue(value, out _);

    internal static string Combine(string first, string second) => Format($"{first}{second}");

    internal static string Combine(string first, string second, string third, string fourth = "") =>
        Format($"{first}{second}{third}{fourth}");

    private sealed record JoinedLabels(string Separator, string[] Parts);

    internal static string Join(string separator, string[] parts)
    {
        if (parts.Length == 1) return parts[0];
        var label = string.Join(separator, parts);
        if (parts.Any(IsLabel)) Sources.Add(label, new JoinedLabels(separator, parts));
        return label;
    }

    internal static string TranslateLabel(string value)
    {
        if (!Sources.TryGetValue(value, out var source)) return value;
        if (source is string key) return Text(key);
        if (source is JoinedLabels list) return Join(list.Separator, list.Parts.Select(TranslateLabel).ToArray());
        var message = (FormattableString)source;
        var args = message.GetArguments().Select(arg => arg is string text ? TranslateLabel(text) : arg).ToArray();
        return Format(FormattableStringFactory.Create(message.Format, args));
    }
}
