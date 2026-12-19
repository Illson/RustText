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
    [InlineData(null, "de-DE", "de")]
    [InlineData(null, "es-ES", "es")]
    [InlineData(null, "hi-IN", "hi")]
    [InlineData(null, "ja-JP", "ja")]
    [InlineData(null, "zh-CN", "zh-Hans")]
    [InlineData(null, "zh-TW", "zh-Hant")]
    [InlineData(null, "zh-HK", "zh-Hant")]
    [InlineData(null, "pt-BR", "en")]
    [InlineData("invalid", "de-AT", "de")]
    [InlineData("FR", "en-US", "en")]
    [InlineData("EN", "ru-RU", "en")]
    [InlineData(null, "is-IS", "en")]
    [InlineData(null, "", "en")]
    public void LanguageUsesPreferenceThenWindowsThenEnglish(string? preference, string system, string expected) =>
        Assert.Equal(expected, Ui.Resolve(preference, CultureInfo.GetCultureInfo(system)));

    [Fact]
    public void OnlySupportedLanguagesAreOffered()
    {
        Assert.Equal(["ru", "en", "de", "es", "hi", "ja", "zh-Hans", "zh-Hant"],
            Ui.Languages.Select(language => language.Code));
        Assert.Null(Ui.Normalize("fr"));
        Assert.Equal("en", Ui.Resolve("fr", CultureInfo.GetCultureInfo("en-US")));
    }

    [Fact]
    public void HindiPaletteDistinguishesPurpleFromYellow()
    {
        var messages = Ui.Load("hi");
        Assert.Equal("बैंगनी", messages["Фиолетовый"]);
        Assert.NotEqual(messages["Жёлтый"], messages["Фиолетовый"]);
    }

    [Fact]
    public void FailedSessionRecoverySaysToCloseTheMainWindowFirst()
    {
        var warning = Ui.Load("zh-Hant")["Основное окно не восстановило сеанс. Закройте его перед повторным закрытием этого окна."];
        Assert.Contains("無法還原工作階段", warning);
        Assert.Contains("請先關閉主視窗", warning);
    }

    [Fact]
    public void HistoryRemovalDistinguishesTheEntryFromTheDraftFile()
    {
        var messages = Ui.Load("zh-Hant");
        var removed = messages["Запись удалена."];
        var retained = messages["Запись удалена. Файл черновика пока остаётся в профиле."];
        Assert.Contains("已從歷史記錄中移除該筆記錄", removed);
        Assert.StartsWith(removed, retained);
        Assert.Contains("草稿檔仍保留在 RustText 使用者設定檔資料夾中", retained);
    }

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
    public void JapanesePortWarningDescribesOneProcessAndTheRiskOfLosingUnsavedData()
    {
        var warning = Ui.Load("ja")["Закроется весь процесс, а не только порт. Несохранённые данные могут быть потеряны."];
        Assert.Contains("ポート", warning);
        Assert.Contains("選択したプロセス全体", warning);
        Assert.Contains("保存されていないデータが失われる", warning);
        Assert.DoesNotContain("すべてのプロセス", warning);
    }

    [Theory]
    [InlineData("ja", "閉じる")]
    [InlineData("de", "schließen")]
    public void GroupCloseAccessibleNameIncludesTheAction(string code, string action) =>
        Assert.Contains(action, Ui.Load(code)["Закрыть группу"]);

    [Fact]
    public void TraditionalChineseDraftMessagesExplainTheCauseAndRecovery()
    {
        var messages = Ui.Load("zh-Hant");
        Assert.Contains("封存的草稿已變更", messages["Архивный черновик изменился после открытия списка."]);
        Assert.Contains("草稿復原", messages["Дождитесь восстановления черновика и повторите закрытие."]);
    }

    [Fact]
    public void ZeroWorkspaceLimitExplainsWhenHistoryWillBeCleared()
    {
        var template = Ui.Load("zh-Hant")["0 — при следующем удалении очистится вся история. Максимальный лимит — {0}."];
        var hint = string.Format(CultureInfo.InvariantCulture, template, 123);
        Assert.Contains("0", hint);
        Assert.Contains("下次刪除會清除所有歷史記錄", hint);
        Assert.Contains("123 個工作區", hint);
    }

    [Fact]
    public void TraditionalChineseEncryptionNoticeSaysTheChangedTabRemainsOpen()
    {
        var notice = Ui.Load("zh-Hant")["Зашифрованная копия сохранена. Вкладка изменена во время операции и оставлена открытой."];
        Assert.Contains("已儲存加密副本", notice);
        Assert.Contains("原始分頁在操作期間已變更", notice);
        Assert.Contains("仍保持開啟", notice);
    }

    [Fact]
    public void GermanEncryptionWarningIdentifiesTabHistoryAsTheCleanupTarget()
    {
        var warning = Ui.Load("de")["Зашифрованная копия сохранена, но не удалось полностью очистить историю вкладки. {0}"];
        Assert.Contains("Verschlüsselte Kopie gespeichert", warning);
        Assert.Contains("Verlauf der Registerkarte konnte nicht vollständig gelöscht werden", warning);
    }

    [Fact]
    public void UnverifiedReplacementReportsWherePreviousContentsWereSaved()
    {
        var template = Ui.Load("ja")["Не удалось подтвердить замену файла. Предыдущее содержимое сохранено: {0}"];
        var warning = string.Format(CultureInfo.InvariantCulture, template, "previous.bak");
        Assert.Contains("置き換えを確認できませんでした", warning);
        Assert.Contains("以前の内容は previous.bak に保存されました", warning);
    }

    [Fact]
    public void TraditionalChineseWarningsReportTheOutcomeOfTrimmingAndDeletion()
    {
        var messages = Ui.Load("zh-Hant");
        var trim = messages["Файл изменился во время обрезки. Исходник оставлен без изменений, резервная копия сохранена."];
        Assert.Contains("原始檔案未經修改", trim);
        Assert.Contains("備份已保留", trim);
        var deletion = messages["Удаление отменено или Проводник не смог его выполнить."];
        Assert.Contains("刪除已取消", deletion);
        Assert.Contains("檔案總管無法完成刪除", deletion);
    }

    [Fact]
    public void JapaneseTrimIdentifiesTheDeletedPartAndRetainedFiles()
    {
        var messages = Ui.Load("ja");
        Assert.Equal("ファイルの先頭を削除", messages["Удалить начало"]);
        Assert.Equal(messages["Удалить начало"] + "…", messages["Удалить начало…"]);
        var failure = messages["Файл изменился во время обрезки. Исходник оставлен без изменений, резервная копия сохранена."];
        Assert.Contains("元のファイルには変更を加えず", failure);
        Assert.Contains("バックアップを保持", failure);
    }

    [Fact]
    public void TraditionalChineseLimitCountsCaretsSeparatelyFromMatches()
    {
        var messages = Ui.Load("zh-Hant");
        var summary = messages["Найдено {0:N0} · максимум {1:N0} курсоров"];
        Assert.Contains("100,000 個游標", string.Format(CultureInfo.InvariantCulture, summary, 130000, 100000));
        Assert.Contains("{0} 個游標", messages["Слишком много курсоров. Допустимо до {0}."]);
    }

    [Fact]
    public void ChineseArchiveSettingsDistinguishDelayFromRetention()
    {
        var messages = Ui.Load("zh-Hans");
        Assert.Contains("自动归档的等待时间", messages["Архивировать закрытые черновики через"]);
        Assert.Contains("已归档草稿的保留期限", messages["Хранить архивные черновики"]);
        Assert.Equal("个月", messages["месяцев"]);
        Assert.Equal("小時", Ui.Load("zh-Hant")["часов"]);
    }

    [Theory]
    [InlineData("zh-Hans", "已删除文件开头的内容。备份路径：")]
    [InlineData("zh-Hant", "已刪除檔案開頭的內容。備份路徑：")]
    [InlineData("es", "Copia de seguridad: ")]
    public void CompletedTrimIdentifiesBackupPath(string code, string label)
    {
        var template = Ui.Load(code)["Начало удалено. Резервная копия: {0}"];
        Assert.Contains(label + "test.log.backup", string.Format(CultureInfo.InvariantCulture, template, "test.log.backup"));
    }

    [Fact]
    public void JapaneseRetryButtonNamesLoading() =>
        Assert.Equal("読み込みを再試行", Ui.Load("ja")["Повторить загрузку"]);

    [Theory]
    [InlineData("zh-Hans", "前 100 个匹配项")]
    [InlineData("zh-Hant", "前 100 個相符項目")]
    public void ChineseResultLimitDescribesFirstMatches(string code, string firstMatches)
    {
        var template = Ui.Load(code)["В списке первые {0:N0} совпадений"];
        Assert.Contains(firstMatches, string.Format(CultureInfo.InvariantCulture, template, 100));
    }

    [Theory]
    [InlineData("zh-Hant", "Бирюзовый", "青綠色")]
    [InlineData("zh-Hans", "Бирюзовый", "青绿色")]
    public void PaletteNamesIdentifySwatchColors(string code, string key, string name) =>
        Assert.Equal(name, Ui.Load(code)[key]);

    [Fact]
    public void FileMenuAndVersionsReferToCharacterEncoding()
    {
        var messages = Ui.Load("ja");
        Assert.Contains("文字コード", messages["Перечитать в кодировке"]);
        Assert.Contains("文字コード", messages[" · кодировка неизвестна"]);
        Assert.Contains("文字コード", messages["Кодировка снимка неизвестна. Первые байты в HEX:\n\n"]);
        Assert.Contains("文字コード", messages["Кодировка старой версии неизвестна. Выберите другую версию."]);
    }

    [Fact]
    public void RestoreRequiresReloadingTheLocalFile() =>
        Assert.Contains("元のファイルを再読み込み", Ui.Load("ja")["Перечитайте исходный файл перед восстановлением."]);

    [Fact]
    public void TraditionalChineseAssociationNoticeExplainsWhichCopyWillOpenFiles()
    {
        var messages = Ui.Load("zh-Hant");
        var notice = messages["Эта команда регистрирует запущенную копию RustText. Если RustText уже назначен, Windows будет открывать файлы в этой копии. "];
        Assert.Contains("Windows 將使用目前執行的這份 RustText 開啟檔案", notice);
        Assert.Contains("開啟檔案的程式", messages["Снятие галочки не меняет уже назначенное приложение; RustText остаётся в меню «Открыть с помощью»."]);
    }

    [Fact]
    public void GermanFileRewriteNoticeReportsReset()
    {
        var notice = Ui.Load("de")["Файл был заменён, очищен или перезаписан. Позиция и индекс сброшены."];
        Assert.Contains("Position und Index wurden zurückgesetzt", notice);
    }

    [Fact]
    public void JapaneseRecoveryNoticeIdentifiesTheOpenedSnapshot()
    {
        var message = Ui.Load("ja")["Последний снимок не удалось прочитать полностью. Открыт предыдущий, файлы оставлены без изменений. Сохраните нужные черновики в отдельные файлы."];
        Assert.Contains("前のスナップショットを開きました", message);
        Assert.Contains("ファイルは変更されていません", message);
    }

    [Theory]
    [InlineData("zh-Hans", "不小于 1", "行数")]
    [InlineData("zh-Hant", "不小於 1", "列數")]
    public void TabRowValidationIdentifiesMinimumAndField(string code, string minimum, string rows)
    {
        var template = Ui.Load(code)["Введите целое число рядов от {0}."];
        var message = string.Format(CultureInfo.InvariantCulture, template, UserSettings.MinimumTabRows);
        Assert.Contains(minimum, message);
        Assert.Contains(rows, message);
    }

    [Theory]
    [InlineData("ja", "整数")]
    [InlineData("zh-Hant", "整數")]
    public void SnapshotValidationRequestsAnIntegerInTheSelectedLanguage(string code, string integer)
    {
        var messages = Ui.Load(code);
        Assert.Contains(integer, messages["Введите целый лимит снимка от 0 до 64 МиБ."]);
        Assert.Contains(integer, messages["Введите целый общий лимит от 0 до 1024 МиБ."]);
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
            if (code != "en")
            {
                foreach (var key in new[] { "Закрыть группу", "По одному адресу на строку", "Добавьте хотя бы один адрес",
                    "Выполнить весь ввод в отдельном процессе с подтверждением UAC", "Переключить",
                    "Главный экран RustText", "Интенсивность Liquid Glass", "РЕДАКТИРОВАНИЕ ЧЕРНОВИКА" })
                    Assert.NotEqual(english[key], messages[key]);
            }
            void CheckCommand(string command, string hint) =>
                Assert.Contains(messages[command].Split('…')[0], messages[hint], StringComparison.OrdinalIgnoreCase);

            CheckCommand("Сохранить как…   Ctrl+Shift+S", "Проверьте исходник и сохраните черновик через «Сохранить как».");
            CheckCommand("Сохранить копию…", "Для переноса постраничного черновика в другой сеанс используйте «Сохранить копию…».");
            CheckCommand("В файл…", "Результат не помещается в одну строку .NET. Выберите «В файл…».");
            CheckCommand("В файл…", "Недостаточно памяти для открытия результата во вкладке. Выберите «В файл…».");
            CheckCommand("Найти", "Нажмите «Найти» для поиска по большому файлу");
            CheckCommand("Ещё", " · нажмите «Ещё»");
            CheckCommand("Управление…", "Удалённые пространства можно восстановить через «Управление…». Лимит применяется при удалении. ");
            var encryption = messages["_Инструменты"].TrimStart('_') + " → " + messages["Шифрование"];
            Assert.Contains(encryption, messages["Расширение .rte предназначено для шифрования. Выберите другое имя или используйте «Инструменты → Шифрование»."],
                StringComparison.OrdinalIgnoreCase);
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
