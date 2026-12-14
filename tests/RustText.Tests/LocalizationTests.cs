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
    public void TurkishElevationNoticeReportsCancellation() =>
        Assert.Contains("iptal edildi", Ui.Load("tr")["Запуск от имени администратора отменён."]);

    [Fact]
    public void HindiPaletteDistinguishesPurpleFromYellow()
    {
        var messages = Ui.Load("hi");
        Assert.Equal("बैंगनी", messages["Фиолетовый"]);
        Assert.NotEqual(messages["Жёлтый"], messages["Фиолетовый"]);
    }

    [Fact]
    public void TurkishTrimCommandAndConfirmationIdentifyThePartBeingDeleted()
    {
        var messages = Ui.Load("tr");
        var action = messages["Удалить начало"];
        Assert.Equal("Dosyanın başını sil", action);
        Assert.Equal(action + "…", messages["Удалить начало…"]);
        Assert.Contains(action, messages["Подтверждение обрезки"]);
    }

    [Theory]
    [InlineData("fa", "نتوانست نشست خود را بازیابی کند", "ابتدا پنجرهٔ اصلی را ببندید")]
    [InlineData("zh-Hant", "無法還原工作階段", "請先關閉主視窗")]
    public void FailedSessionRecoverySaysToCloseTheMainWindowFirst(string code, string failure, string action)
    {
        var warning = Ui.Load(code)["Основное окно не восстановило сеанс. Закройте его перед повторным закрытием этого окна."];
        Assert.Contains(failure, warning);
        Assert.Contains(action, warning);
    }

    [Fact]
    public void PersianPendingSessionRecoveryDoesNotReportSuccess() =>
        Assert.Contains("هنوز نشست خود را بازیابی نکرده است", Ui.Load("fa")["Основное окно ещё не восстановило сеанс."]);

    [Fact]
    public void PersianRecycleWarningAndFailureIdentifyTheRecycleBin()
    {
        var messages = Ui.Load("fa");
        var warning = messages["Проводник переместит объект в корзину. Если корзина недоступна, Windows может предложить удаление без восстановления."];
        Assert.Contains("اگر سطل بازیافت در دسترس نباشد", warning);
        Assert.Contains("حذف دائمی و بدون امکان بازیابی", warning);
        Assert.Contains("سطل بازیافت", messages["Проводник не смог переместить объект в корзину."]);
    }

    [Theory]
    [InlineData("ar", "استعادة علامات التبويب والمسودات", "سجل مساحات العمل المحذوفة")]
    [InlineData("th", "กู้คืนแท็บและฉบับร่าง", "ประวัติพื้นที่ทำงานที่ถูกลบ")]
    [InlineData("uk", "вкладки й чернетки", "з історії видалених робочих просторів")]
    public void UnlimitedWorkspaceHistoryExplainsWhereDraftsCanBeRecovered(string code, string drafts, string history)
    {
        var notice = Ui.Load(code)["Сохранённые вкладки и черновики можно будет восстановить из истории удалённых пространств."];
        Assert.Contains(drafts, notice);
        Assert.Contains(history, notice);
    }

    [Theory]
    [InlineData("ar", "لن تتمكن من استعادة علامات التبويب والمسودات", "جميع النسخ السابقة من مساحات العمل المحذوفة", "نهائيًا")]
    [InlineData("th", "ไม่สามารถกู้คืนแท็บและฉบับร่าง", "สำเนาทั้งหมดของพื้นที่ทำงานที่เคยลบ", "จะถูกลบอย่างถาวร")]
    public void ZeroHistoryWarningCoversDraftsAndEarlierWorkspaceCopies(string code, string drafts, string copies, string permanent)
    {
        var warning = Ui.Load(code)["Вкладки и черновики этого пространства нельзя будет восстановить. Все прежние копии удалённых пространств тоже будут удалены без возможности восстановления."];
        Assert.Contains(drafts, warning);
        Assert.Contains(copies, warning);
        Assert.Contains(permanent, warning);
    }

    [Fact]
    public void BengaliWorkspaceLimitExplainsWhichDeletedWorkspacesWillBeKept()
    {
        var template = Ui.Load("bn")["В истории останется не более {0} последних удалённых пространств. Более старые копии будут удалены без возможности восстановления."];
        var warning = string.Format(CultureInfo.InvariantCulture, template, 12);
        Assert.Contains("সর্বশেষ মুছে ফেলা কর্মক্ষেত্রগুলির মধ্যে", warning);
        Assert.Contains("সর্বাধিক 12টি ইতিহাসে রাখা হবে", warning);
        Assert.Contains("পুরোনো কপিগুলি স্থায়ীভাবে মুছে ফেলা হবে", warning);
    }

    [Theory]
    [InlineData("ar", "إزالة الإدخال من السجل", "ملف المسودة محفوظًا في مجلد ملف تعريف المستخدم")]
    [InlineData("th", "ลบรายการออกจากประวัติแล้ว", "ไฟล์ฉบับร่างยังคงอยู่ในโปรไฟล์")]
    [InlineData("vi", "Đã xóa mục khỏi lịch sử", "Tệp bản nháp vẫn còn trong hồ sơ")]
    [InlineData("zh-Hant", "已從歷史記錄中移除該筆記錄", "草稿檔仍保留在 RustText 使用者設定檔資料夾中")]
    public void HistoryRemovalDistinguishesTheEntryFromTheDraftFile(string code, string entry, string draft)
    {
        var messages = Ui.Load(code);
        var removed = messages["Запись удалена."];
        var retained = messages["Запись удалена. Файл черновика пока остаётся в профиле."];
        Assert.Contains(entry, removed);
        Assert.StartsWith(removed, retained);
        Assert.Contains(draft, retained);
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
    [InlineData("fr", "Fermer")]
    public void GroupCloseAccessibleNameIncludesTheAction(string code, string action) =>
        Assert.Contains(action, Ui.Load(code)["Закрыть группу"]);

    [Fact]
    public void TraditionalChineseDraftMessagesExplainTheCauseAndRecovery()
    {
        var messages = Ui.Load("zh-Hant");
        Assert.Contains("封存的草稿已變更", messages["Архивный черновик изменился после открытия списка."]);
        Assert.Contains("草稿復原", messages["Дождитесь восстановления черновика и повторите закрытие."]);
    }

    [Theory]
    [InlineData("zh-Hant", "下次刪除會清除所有歷史記錄", "123 個工作區")]
    [InlineData("fa", "با حذف بعدی تمام سابقه پاک می‌شود", "تعداد فضاهای کاری 123")]
    public void ZeroWorkspaceLimitExplainsWhenHistoryWillBeCleared(string code, string consequence, string limit)
    {
        var template = Ui.Load(code)["0 — при следующем удалении очистится вся история. Максимальный лимит — {0}."];
        var hint = string.Format(CultureInfo.InvariantCulture, template, 123);
        Assert.Contains("0", hint);
        Assert.Contains(consequence, hint);
        Assert.Contains(limit, hint);
    }

    [Theory]
    [InlineData("nl", "deze toepassingen geforceerd afsluit", "niet-opgeslagen gegevens verloren gaan")]
    [InlineData("fr", "Forcer la fermeture de ces applications", "perte de données non enregistrées")]
    [InlineData("pl", "Wymuszenie zamknięcia tych aplikacji", "utratę niezapisanych danych")]
    public void ForceCloseWarningNamesApplicationsAndRiskToUnsavedData(string code, string action, string risk)
    {
        var template = Ui.Load(code)["{0}\n\nПринудительное завершение может уничтожить несохранённые данные в этих приложениях."];
        var warning = string.Format(CultureInfo.InvariantCulture, template, "editor.exe");
        Assert.StartsWith("editor.exe\n\n", warning);
        Assert.Contains(action, warning);
        Assert.Contains(risk, warning);
    }

    [Theory]
    [InlineData("ar", "فرض إنهاء التطبيقات")]
    [InlineData("bn", "জোর করে অ্যাপ্লিকেশন বন্ধ করা")]
    [InlineData("nl", "Toepassingen geforceerd afsluiten")]
    [InlineData("pl", "Wymuszenie zamknięcia aplikacji")]
    public void ForceCloseTitleNamesTheAction(string code, string action) =>
        Assert.Equal(action, Ui.Load(code)["Принудительное завершение"]);

    [Fact]
    public void CzechEncryptionWarningExplainsThatSessionRecoveryIsRequired()
    {
        var warning = Ui.Load("cs")["Шифрование недоступно до восстановления сеанса. Вкладка и история оставлены без изменений."];
        Assert.Contains("dokud nebude obnovena relace", warning);
        Assert.Contains("Karta a její historie zůstaly beze změny", warning);
    }

    [Fact]
    public void CzechPasswordHintIsMarkedAsUnverifiedBeforeDecryption()
    {
        var template = Ui.Load("cs")["Подсказка из файла (ещё не проверена):\n{0}"];
        var warning = string.Format(CultureInfo.InvariantCulture, template, "hint");
        Assert.Equal("Nápověda ze souboru (zatím neověřená):\nhint", warning);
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
    public void UkrainianWorkspaceMessagesDistinguishKeepingDraftsFromSavingFiles()
    {
        var messages = Ui.Load("uk");
        Assert.Equal("Залишити чернетки", messages["Оставить черновики"]);
        var warning = messages["Сеанс недоступен для записи. Перезапустите приложение после восстановления доступа."];
        Assert.Contains("Сеанс недоступний для запису", warning);
        Assert.Contains("Перезапустіть програму після відновлення доступу", warning);
    }

    [Fact]
    public void TurkishExternalChangeWarningReportsThatSavingWasCancelled()
    {
        var warning = Ui.Load("tr")["Файл изменился на диске. Сохранение отменено, чтобы не затереть внешние изменения."];
        Assert.Contains("Dosya diskte değişti", warning);
        Assert.Contains("kaydetme işlemi iptal edildi", warning);
    }

    [Theory]
    [InlineData("tr", "doğrulanamadı", "Önceki içerik previous.bak konumuna kaydedildi")]
    [InlineData("ja", "置き換えを確認できませんでした", "以前の内容は previous.bak に保存されました")]
    public void UnverifiedReplacementReportsWherePreviousContentsWereSaved(string code, string failure, string backup)
    {
        var template = Ui.Load(code)["Не удалось подтвердить замену файла. Предыдущее содержимое сохранено: {0}"];
        var warning = string.Format(CultureInfo.InvariantCulture, template, "previous.bak");
        Assert.Contains(failure, warning);
        Assert.Contains(backup, warning);
    }

    [Fact]
    public void FrenchTrimCommandAndConfirmationIdentifyThePartBeingDeleted()
    {
        var messages = Ui.Load("fr");
        var action = messages["Удалить начало"];
        Assert.Equal("Supprimer le début du fichier", action);
        Assert.Equal(action + "…", messages["Удалить начало…"]);
        Assert.Contains("suppression du début du fichier", messages["Подтверждение обрезки"]);
    }

    [Fact]
    public void FrenchDraftMessagesIdentifyTheOpenedAndRetainedDraft()
    {
        var messages = Ui.Load("fr");
        Assert.Contains("Brouillon ouvert", messages["Черновик открыт. Архивная копия сохранена до подтверждения записи сессии."]);
        Assert.Contains("fichier du brouillon", messages["Запись удалена. Файл черновика пока остаётся в профиле."]);
    }

    [Fact]
    public void UkrainianLogMessagesReportTheResetAndRetainedBackup()
    {
        var messages = Ui.Load("uk");
        Assert.Contains("Позицію та індекс скинуто", messages["Файл был заменён, очищен или перезаписан. Позиция и индекс сброшены."]);
        Assert.Contains("резервну копію збережено",
            messages["Файл изменился во время обрезки. Исходник оставлен без изменений, резервная копия сохранена."]);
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

    [Theory]
    [InlineData("ar", "اسم المستخدم", "كلمة المرور")]
    [InlineData("ko", "사용자 이름", "비밀번호")]
    [InlineData("uk", "ім’ям користувача", "паролем")]
    [InlineData("th", "ชื่อผู้ใช้", "รหัสผ่าน")]
    [InlineData("vi", "tên đăng nhập", "mật khẩu")]
    [InlineData("fa", "نام کاربری", "گذرواژه")]
    public void CopyProxyTooltipMentionsBothCredentials(string code, string username, string password)
    {
        var text = Ui.Load(code)["Копирует адреса со схемой и введёнными данными авторизации"];
        Assert.Contains(username, text, StringComparison.Ordinal);
        Assert.Contains(password, text, StringComparison.Ordinal);
    }

    [Fact]
    public void UkrainianHintWarningNamesThePublicField()
    {
        var messages = Ui.Load("uk");
        Assert.Contains("Підказку видно без пароля", messages["Подсказку видно без пароля: не помещайте в неё секреты."]);
        Assert.Equal("Підказку не збережено.", messages["Подсказка не сохранена."]);
        Assert.Contains("підказки", messages["Подсказка не должна превышать 1024 байта в UTF-8."]);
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
    public void ThaiDecryptionCommandMatchesTheDialog()
    {
        var messages = Ui.Load("th");
        Assert.Equal("ถอดรหัสไฟล์", messages["Расшифровать файл"]);
        Assert.Equal(messages["Расшифровать файл"] + "…", messages["Расшифровать файл…"]);
        Assert.Equal(messages["Расшифровать файл"] + " RustText", messages["Расшифровать файл RustText"]);
    }

    [Fact]
    public void KoreanProxyOptionsExplainTheDefaultAndUpperBound()
    {
        var messages = Ui.Load("ko");
        Assert.Contains("지정되지 않은", messages["Протокол для строк без http://, https:// или socks5://"]);
        Assert.Contains("주소 수를 초과할 수 없습니다", messages["Не больше числа адресов. Высокая параллельность увеличивает нагрузку на сеть."]);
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
    [InlineData("tr", "Şifresi çözülmüş metin")]
    [InlineData("nl", "Ontsleutelde tekst")]
    [InlineData("ar", "النص بعد فك التشفير")]
    public void DecryptedTextTitleIdentifiesPlaintext(string code, string title) =>
        Assert.Equal(title, Ui.Load(code)["Расшифрованный текст"]);

    [Theory]
    [InlineData("zh-Hans", "已删除文件开头的内容。备份路径：")]
    [InlineData("zh-Hant", "已刪除檔案開頭的內容。備份路徑：")]
    [InlineData("es", "Copia de seguridad: ")]
    [InlineData("id", "Cadangan: ")]
    [InlineData("nl", "Back-up: ")]
    [InlineData("pl", "Kopia zapasowa: ")]
    [InlineData("pt", "Cópia de segurança: ")]
    [InlineData("vi", "Bản sao lưu: ")]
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
    [InlineData("pl", "Голубой", "Jasnoniebieski")]
    [InlineData("cs", "Мятный", "Mátová")]
    [InlineData("cs", "Салатовый", "Limetkově zelená")]
    public void PaletteNamesIdentifySwatchColors(string code, string key, string name) =>
        Assert.Equal(name, Ui.Load(code)[key]);

    [Fact]
    public void PolishPageStatusIdentifiesTheSavedDocument()
    {
        var messages = Ui.Load("pl");
        Assert.Contains("pliku", messages["Страница сохранена."]);
        Assert.Contains("wersji roboczej", messages["Страница черновика сохранена."]);
        Assert.Equal("Edycja wersji roboczej", messages["Редактирование черновика"]);
        Assert.Equal("EDYCJA WERSJI ROBOCZEJ", messages["РЕДАКТИРОВАНИЕ ЧЕРНОВИКА"]);
    }

    [Theory]
    [InlineData("ja", "文字コード")]
    [InlineData("ar", "ترميز")]
    [InlineData("ko", "문자 인코딩")]
    public void FileMenuAndVersionsReferToCharacterEncoding(string code, string encoding)
    {
        var messages = Ui.Load(code);
        Assert.Contains(encoding, messages["Перечитать в кодировке"]);
        Assert.Contains(encoding, messages[" · кодировка неизвестна"]);
        Assert.Contains(encoding, messages["Кодировка снимка неизвестна. Первые байты в HEX:\n\n"]);
        Assert.Contains(encoding, messages["Кодировка старой версии неизвестна. Выберите другую версию."]);
    }

    [Theory]
    [InlineData("ja", "元のファイルを再読み込み")]
    [InlineData("th", "อ่านไฟล์ต้นฉบับจากดิสก์อีกครั้ง")]
    public void RestoreRequiresReloadingTheLocalFile(string code, string reload) =>
        Assert.Contains(reload, Ui.Load(code)["Перечитайте исходный файл перед восстановлением."]);

    [Fact]
    public void KoreanVersionLegendIdentifiesBothSides()
    {
        var legend = Ui.Load("ko")["«+» — только в текущем тексте, «−» — только в версии. Номер у «−» взят из версии, остальные — из текущего текста."];
        Assert.Contains("‘+’는 현재 텍스트", legend);
        Assert.Contains("‘−’는 저장된 버전", legend);
    }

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
    public void ThaiTrimResultConfirmsRemovalAndIdentifiesBackup()
    {
        var message = Ui.Load("th")["Начало удалено. Резервная копия: {0}"];
        Assert.Contains("ลบส่วนต้นของไฟล์แล้ว", message);
        Assert.Contains("สำเนาสำรอง: {0}", message);
    }

    [Fact]
    public void UkrainianAssociationNoticeNamesTheCheckboxAndOpenWithMenu()
    {
        var message = Ui.Load("uk")["Снятие галочки не меняет уже назначенное приложение; RustText остаётся в меню «Открыть с помощью»."];
        Assert.Contains("зняти прапорець", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Відкрити за допомогою", message);
    }

    [Fact]
    public void JapaneseRecoveryNoticeIdentifiesTheOpenedSnapshot()
    {
        var message = Ui.Load("ja")["Последний снимок не удалось прочитать полностью. Открыт предыдущий, файлы оставлены без изменений. Сохраните нужные черновики в отдельные файлы."];
        Assert.Contains("前のスナップショットを開きました", message);
        Assert.Contains("ファイルは変更されていません", message);
    }

    [Fact]
    public void ThaiSnapshotAndHistoryLimitsAreUpperBounds()
    {
        var messages = Ui.Load("th");
        foreach (var key in new[] { "Лимит снимка файла, МиБ", "Общий лимит снимков, МиБ",
            "Введите целый общий лимит от 0 до 1024 МиБ.", "Лимит истории изменился. Подтвердите удаление заново.",
            "Удалённые пространства можно восстановить через «Управление…». Лимит применяется при удалении. " })
            Assert.Contains("สูงสุด", messages[key]);
    }

    [Fact]
    public void ThaiPageAndArchiveMessagesIdentifyDrafts()
    {
        var messages = Ui.Load("th");
        Assert.Contains("ไฟล์", messages["Страница сохранена."]);
        foreach (var key in new[] { "Редактирование черновика", "Страница черновика сохранена.",
            "Черновик «{0}» перенесён в архив.", "Архивные закрытые черновики" })
            Assert.Contains("ฉบับร่าง", messages[key]);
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
    [InlineData("bn", "পূর্ণসংখ্যা")]
    [InlineData("ja", "整数")]
    [InlineData("tr", "tam sayı")]
    [InlineData("zh-Hant", "整數")]
    public void SnapshotValidationRequestsAnIntegerInTheSelectedLanguage(string code, string integer)
    {
        var messages = Ui.Load(code);
        Assert.Contains(integer, messages["Введите целый лимит снимка от 0 до 64 МиБ."]);
        Assert.Contains(integer, messages["Введите целый общий лимит от 0 до 1024 МиБ."]);
    }

    [Fact]
    public void UkrainianRecycleMessagesReferToTheObjectAndExplorer()
    {
        var messages = Ui.Load("uk");
        Assert.Contains("Провідник", messages["Удаление отменено или Проводник не смог его выполнить."]);
        foreach (var key in new[] { "Объект удалён с исходного пути.", "Объект больше не находится по исходному пути.",
            "Объект остаётся занят" })
            Assert.Contains("об’єкт", messages[key], StringComparison.OrdinalIgnoreCase);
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
                    "Выполнить одну команду в отдельном процессе с подтверждением UAC", "Переключить",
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
