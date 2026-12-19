# Матрица регрессионных проверок

По [порядку ревью](review.md) выбери строки, варианты входа и их сочетания, на которые влияет изменение. Ссылки ведут к исходникам тестов. Конкретный тест подтверждает только те варианты, которые действительно подаёт на вход. Для ручных проверок используй копии файлов в отдельном профиле и [сценарии проверки](verification.md).

В отчёте или PR запиши ID и вариант, SHA, тест или ручные действия, фактический результат и статус «пройдено», «сбой», «не проверено» или «неприменимо». Для пропуска укажи причину. Один SHA и команду можно указать для группы строк.

## Логи

Для каждого из L1–L6 варианты выбираются независимо. Меняй один параметр, затем повторяй на пересечениях затронутых путей.

- **Кодировка.** UTF-8 без BOM и с BOM, UTF-16 LE и BE с BOM. Добавь кириллицу и символ за пределами BMP, например `😀`.
- **Граница.** Короткая строка, запись длиннее страницы с меткой в конце, CRLF на границе блока, одиночные CR и LF, последний фрагмент без перевода строки.
- **Файл.** Без изменений, дописывание, перезапись с теми же размером и временем, обрезка с повторным ростом, замена файла по тому же пути.

| ID | Действие | Ожидаемый результат | Где начать |
|---|---|---|---|
| L1 | Построить индекс целиком и по частям | Число разделителей одинаково, CRLF учитывается один раз | [LogTests](../tests/RustText.Tests/LogTests.cs) · `SparseScanCountsCrLfAcrossBlocksAndCanResume` |
| L2 | На паузе открыть фильтр, перейти в середину и возобновить индекс | Временные номера сменяются номерами исходных строк на той же странице | [LogIndexOptInTests](../tests/RustText.Tests/LogIndexOptInTests.cs) · `IndexReplacesUnknownNumbersOnAMixedFilterPage` |
| L3 | Отфильтровать ERR и пролистать длинную запись | Все части записи сохраняют уровень, текст собирается без пропусков и дублей | [LogLevelTests](../tests/RustText.Tests/LogLevelTests.cs) · `FilterKeepsMultiFrameRowsAcrossPagesAndFileEncodings` |
| L4 | Перейти по совпадениям через F3 и Shift+F3 | Выделен искомый текст, включая совпадение за первой страницей | [LogUiTests](../tests/RustText.Tests/LogUiTests.cs) · `SearchNavigatesAndHighlightsLongLineHitsWithF3InBothDirections` |
| L5 | Перезаписать фоновый лог и выбрать свежее совпадение во «Всех вкладках» | Открывается нужная вкладка, выделен новый текст даже при прежнем смещении | [WorkspaceTests](../tests/RustText.Tests/WorkspaceTests.cs) · `SearchAllTabsReloadsChangedLogPageAtSameOffsetBeforeHighlightingHit` |
| L6 | Изменить текст, переключить редактор в лог и обратно, сохранить | Правка сохранена в исходной кодировке с прежним BOM | [LogModeSwitchTests](../tests/RustText.Tests/LogModeSwitchTests.cs) · `DirtyNamedUtf16EditorKeepsEncodingAcrossLogModeAndSave` |

**Пример пересечения L2 + L3 + L4.** В UTF-16 LE с BOM и разделителем LF запиши 100 строк `[ERR] x`, затем строку `[ERR] ` со 100 000 букв `Ж` и меткой `needle` в конце. Приостанови индекс, включи ERR, найди метку и перейди к ней по F3. В копии на диске замени `x` в строке 51 на LF, сохранив размер и время файла. Возобнови индекс, повтори поиск. Метка встречается один раз, её исходный номер сменился со 101 на 102. Сверь также без перезаписи, где номер остаётся 101.

## Файлы, черновики и окна

| ID | Действие | Ожидаемый результат | Где начать |
|---|---|---|---|
| S1 | Отменить запись до замены файла | Исходные байты целы, временного файла нет | [ConcurrentSaveTests](../tests/RustText.Tests/ConcurrentSaveTests.cs) · `CancelledSave_LeavesOriginalFileAndNoPendingFile` |
| S2 | Одновременно сохранить несколько версий по одной метке файла | Записана одна полная версия, остальные операции завершаются ошибкой | [ConcurrentSaveTests](../tests/RustText.Tests/ConcurrentSaveTests.cs) · `ConcurrentSavesWithSameStamp_OnlyOneCommitsAndReturnsItsPayloadStamp` |
| S3 | Сохранить правку страницы при занятом файле, затем при конкурентной записи всего документа | Заблокированная правка остаётся в редакторе, чужая запись не затёрта | [ConcurrentPageSaveTests](../tests/RustText.Tests/ConcurrentPageSaveTests.cs) · `PageSaveUsesTheCooperativeLockAndPreservesEditsOnConflict` |
| D1 | Повредить последнюю копию черновика и открыть сессию | Восстановлена предыдущая целая версия | [SessionTests](../tests/RustText.Tests/SessionTests.cs) · `CorruptLatestDraft_FallsBackToPreviousIntactSession` |
| D2 | Архивировать и вернуть черновик | Совпадают текст, метаданные и контрольная сумма | [DraftArchiveTests](../tests/RustText.Tests/DraftArchiveTests.cs) · `ArchiveAndRestorePreserveTextMetadataAndChecksum` |
| W1 | Открыть один файл в двух окнах, изменить, отменить и сохранить, затем при новой правке изменить файл извне | Оба окна показывают одни и те же правки и состояние сохранения, общая несохранённая версия остаётся в одном черновике | [WorkspaceTests](../tests/RustText.Tests/WorkspaceTests.cs) · `FileViewsShareEditsAndSaveStateAndPreserveOneDraftOnExternalChange` |
| W2 | Отделить окно с черновиком, сменить пространство и вернуться, закрыть окна в обоих порядках | Черновик доступен после восстановления при каждом порядке закрытия | [DetachedSessionRecoveryTests](../tests/RustText.Tests/DetachedSessionRecoveryTests.cs) · `DetachedPrimaryWorkspaceDraftSurvivesAtoBtoAAndEitherCloseOrder` |
| W3 | Изменить файл извне при несохранённых правках с включённым и выключенным флажком вкладки черновика, затем нажать `Ctrl+Z` и `Ctrl+Y` | Включено: рядом появляется связанный черновик и карточка перехода. Выключено: вкладка не разделяется, `Ctrl+Z` возвращает локальный текст, `Ctrl+Y` — обновлённый | [WorkspaceTests](../tests/RustText.Tests/WorkspaceTests.cs) · `ExternalRefreshLinksAdjacentDraftAndOpensItFromNotice`, `ExternalRefreshWithoutDraftTabReplacesTextUndoablyInSameTab` |

## Обновление, интерфейс и производительность

| ID | Действие | Ожидаемый результат | Где начать |
|---|---|---|---|
| U1 | Проверить ZIP с верным, отсутствующим и неверным SHA-256, затем совместимость старого комплекта | Для одиночного архива без верной суммы установка исключена, прежний комплект устанавливается полностью | [UpdaterTests](../tests/RustText.Tests/UpdaterTests.cs) · `SingleArchiveRequiresAndVerifiesGitHubDigest`, `LegacyFourFileBundleAppliesAllFiles` |
| U2 | Смоделировать отказ запуска после установки | Возвращён прежний EXE, запрошен повторный запуск после отката | [UpdaterTests](../tests/RustText.Tests/UpdaterTests.cs) · `FailedStartupRestoresPreviousExeAndInvokesRollbackRestart` |
| I1 | Если есть выбор языка, открыть два окна, выбрать English, отменить, затем выбрать снова, сохранить и перезапустить | Оба окна меняются сразу, отмена возвращает прежний язык, после сохранения остаётся английский | Вручную. Начать с русского интерфейса, сравнить меню и настройки в двух окнах на каждом шаге |
| I2 | Сменить тему в одном из двух окон и перезапустить | Меню и оформление согласованы в обоих окнах и после перезапуска | [ThemeMenuTests](../tests/RustText.Tests/ThemeMenuTests.cs) · `ThemeFollowsMenuAcrossWindowsAndRestarts` |
| P1 | Сравнить счётчик разделителей в трёх отдельных запусках .NET с обычными настройками, `DOTNET_EnableAVX2=0` и `DOTNET_EnableHWIntrinsic=0` | Результат совпадает с эталоном при каждом доступном пути | [LogTests](../tests/RustText.Tests/LogTests.cs) · `SparseScanHandlesDenseMixedSeparatorsAcrossVectorLanesAndPartialCheckpoints` |
| P2 | Сопоставить две ревизии на одинаковых входах, зафиксировать режим, время и память | Выход совпадает с эталоном, разница сверена с критерием задачи. Пробный запуск сам по себе не доказывает ускорение | [Парные замеры](performance.md#запуск) · `Measure-RustTextPerformance.ps1` |
