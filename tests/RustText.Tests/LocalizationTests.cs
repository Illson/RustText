using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using RustText.Demo;
using Xunit;

namespace RustText.Tests;

public sealed class LocalizationTests
{
    [Theory]
    [InlineData(null, "ru-RU", "ru")]
    [InlineData(null, "pt-BR", "pt")]
    [InlineData(null, "zh-CN", "zh-Hans")]
    [InlineData(null, "zh-TW", "zh-Hant")]
    [InlineData(null, "zh-HK", "zh-Hant")]
    [InlineData("invalid", "de-AT", "de")]
    [InlineData("FR", "en-US", "fr")]
    [InlineData(null, "is-IS", "en")]
    [InlineData(null, "", "en")]
    public void LanguageUsesPreferenceThenWindowsThenEnglish(string? preference, string system, string expected) =>
        Assert.Equal(expected, Ui.Resolve(preference, CultureInfo.GetCultureInfo(system)));

    [Fact]
    public void TraditionalChineseWarningsExplainWhatWillBeDeletedAndWhenToSave()
    {
        var messages = Ui.Load("zh-Hant");
        var encrypt = messages["После записи новой копии .rte исходная вкладка закроется, а её запись и черновики будут удалены из истории. "];
        Assert.Contains("原始分頁將關閉", encrypt);
        Assert.Contains("歷史記錄與草稿也會被刪除", encrypt);
        var recycle = messages["Проводник переместит объект в корзину. Если корзина недоступна, Windows может предложить удаление без восстановления."];
        Assert.Contains("若無法使用資源回收筒", recycle);
        Assert.Contains("永久刪除", recycle);
        Assert.Contains("無法復原", recycle);
        Assert.Contains("請先儲存變更", messages["Если приложение предлагает сохранить изменения, сначала сохраните их."]);
    }

    [Fact]
    public void EmbeddedLanguagesCoverTheSameMessagesAndPreserveFormatArguments()
    {
        var english = Ui.Load("en");
        Assert.Equal("Settings…", english["Настройки…"]);
        foreach (var (code, _) in Ui.Languages)
        {
            if (code == "ru") continue;
            var messages = Ui.Load(code);
            Assert.Equal(english.Count, messages.Count);
            foreach (var key in english.Keys)
            {
                Assert.True(messages.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value), $"{code}: {key}");
                Assert.Equal(Tokens(key), Tokens(value));
                if (key.Contains("{0", StringComparison.Ordinal)) CompositeFormat.Parse(value);
            }
        }

        static string[] Tokens(string text) => Regex.Matches(text, @"\{[^}]+\}|(?:Ctrl\+|Shift\+)+(?:F3|[A-Z])|F3")
            .Select(m => m.Value).Order().ToArray();
    }
}
