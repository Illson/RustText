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

## Покрытие производительности

Аудит [до расширения](tasks/performance-guardrails.md). В столбце CI «тест» означает функциональный тест или бюджет в `dotnet test`, «ядро» — ещё и две пары CoreBench на малых входах HEAD/HEAD. Замеры реального окна вручную запускают на одной машине. В столбце «Пробел» P0 — риск потери данных или ложного вывода, P1 — частые операции и ресурсы, P2 — специальные режимы. Названия классов относятся к [тестам .NET](../tests/RustText.Tests), ручные действия — к [проверкам](verification.md).

| Сценарий | Автоматизация на базе | CI | Метрики и действующие ограничения | Вручную | Пробел / приоритет |
|---|---|---|---|---|---|
| Старт с пустым/готовым кэшем DLL | NativePayloadBootstrapTests, GUI empty-cold/empty | тест | окно, WM_NULL, CPU, рабочий набор, пик и private; срез ±100 мс, кэш ОС общий | автономный EXE | CPU пропущен в таблице, нет managed / P1 |
| Открытие текста | OpenedFileTextTests, EditorRefreshTests, WorkspaceTests, GUI text | тест + проверка формата истории | те же срезы на 40 МиБ, проверка пути и режима; 4 МиБ — блочное чтение | Проводник поверх старой вкладки | нет времени до готового редактора, повторных запросов на границе / P1 |
| JSON и длинная строка | JsonTextTests, LongLineHighlightingTests, GUI json, CoreBench format, long-json-open.py | тест + ядро | 10 МиБ GUI, время и байты форматирования; 64 КиБ на проверку JSON и 4 КиБ на трансформацию длинной строки в отдельных тестах | свёртки, зум, перенос | отдельный скрипт длинной строки без общего отчёта / P1 |
| Лог, индекс, ротация (L1–L6) | LogTests, LogIndexOptInTests, LogUiTests, GUI log, CoreBench index | тест + ядро | 10 ГиБ GUI до первого кадра, индекс 64 МиБ, смещение и CRLF | пауза, усечение, фильтр, дописывание | первый кадр вне таблицы; полный проход 10 ГиБ вручную / P1 |
| Буквальный поиск и Regex | LogTests, SearchHighlightReplayTests, WholeWordSnapshotTests, CoreBench | тест + ядро | время и байты, диапазоны, остановка, 32 результата; промах в логе и целое слово <512 КиБ каждый | смена запроса и F3 во время счёта | задержка UI при фоновой выдаче / P2 |
| Замена, Undo/Redo | SnapshotReplacementTests, MixedLineEndingTests, TextOperationTests, CoreBench | тест + ядро | результат и число замен, байты и время; редкая замена <512 КиБ, карта <2 МиБ | CRLF/LF, emoji и сохранение | стоимость применения к окну / P1 |
| Ввод, выделение, вставка, удаление | DocumentSavePointTests, WorkspaceTests, WrappedSelectionTests, Caret, MultiCaret | тест | 4/8 правок дешевле копии текста в заданных тестах; ввод и простой Headless, отдельно нормализация AOT | Ctrl+V, Ctrl+X, быстрый набор | нет общей AOT-серии; неизменная вставка / P1 |
| Прокрутка, миникарта | DocumentMinimapReplayTests, WorkspaceTests | тест | пиксели, повторное использование строк; 512 образцов, 64–2048 меток, 128 строк | PageDown, тема, свёртки | нет парного времени и затрат на кадр / P1 |
| Подсветка и отмена | SyntaxPagesTests, SlowHighlightingTests | тест | цвет и инвалидация; страницы по 64 строки, кэш до 16 страниц | длинные скрипты, смена вкладки | повтор работы, лишняя разметка, завершение после отмены / P1 |
| Восстановление и закрытие (D1–W3) | SessionTests, DetachedSessionRecoveryTests, IdleUnloadTests, WorkspaceTests | тест | целостность, резервная копия, освобождение редактора; без бюджета времени | закрыть окна в разном порядке, снова открыть | нет парной серии многих вкладок и общей цепочки вид → правка → сеанс / P0 |
| Сохранение (S1–S3) | ConcurrentSaveTests, ConcurrentPageSaveTests, EditorRefreshTests | тест | байты, BOM, метка, конфликт, отсутствие временного файла; блок 32 Ки символов | печатать во время Ctrl+S | сбой после полной порции с повтором, нет общей серии AOT / P0 |
| Простой | IdleUnloadTests, WorkspaceTests, Caret/repeat-idle | тест | переиспользование checkpoint, выгрузка; CPU и managed за интервал Headless | мигать кареткой, оставить лог | нет интервала в окне AOT / P1 |
| Вывод о регрессии | Report.ps1, performance_readiness.ps1 | ядро + повтор Markdown | медиана и диапазон пар, корректность состава; пороги применяет человек | сверка независимых серий | нет автоматической классификации, отрицательного контроля и списка пропусков / P0 |

### Что добавлено после аудита

| ID | Проверка | Где выполняется | Критерий и границы |
|---|---|---|---|
| P3 | [SyntaxPagesTests](../tests/RustText.Tests/SyntaxPagesTests.cs) | PR | Строки 63/64/65, страницы 15/16/17. После подсветки осталась та же неокрашенная визуальная строка. 256 попаданий в кэш тратят ≤1024 байт; при вытеснении запрашивается новая страница. Правка отменяет уже начатую фоновую работу, Dispose — следующий запрос. Обе операции освобождают источники отмены, старый результат не публикуется. |
| P4 | [DocumentMinimapReplayTests](../tests/RustText.Tests/DocumentMinimapReplayTests.cs) | PR | По обе стороны и на границах 64/2048 меток, 128 строк и 512 образцов. Проверки пикселей, очистки и повторного использования дополнены недостающими размерами. |
| P5 | [OpenedFileTextTests](../tests/RustText.Tests/OpenedFileTextTests.cs) | PR | 128 байт и 4 МиБ ±1 байт, включая сам порог. Повторный refresh не строит документ. При подмене байта с прежней длиной и датой ровно одно построение, затем снова ноль. |
| P6 | [WorkspaceTests](../tests/RustText.Tests/WorkspaceTests.cs) · `IdenticalPasteDoesNotCopyTheSelectionOrInvalidateUndo` | PR | 12 символов, 255–257, 1023–1025 и 1 Ми символов в коротких строках. Совпадающая вставка сохраняет версию; бюджет для большого выделения меньше одной UTF-16 копии. Изменение в конце отменяется. |
| P7 | [WorkspaceTests](../tests/RustText.Tests/WorkspaceTests.cs) · `ZoomThemeWrapAndTabSwitchKeepUndoAndRestoreTheEditedSession` | PR | Правка → зум и перенос → вторая вкладка → Saturn → возврат → Undo/Redo → закрытие и восстановление → сохранение. До явной записи исходник не меняется. |
| S4 | [ConcurrentSaveTests](../tests/RustText.Tests/ConcurrentSaveTests.cs) | PR | 32 767–32 769 символов и 2 Ми символов. Ошибка кодировщика, отмена на EOF и в процессе, повтор, конфликт одинаковой длины и даты. Проверяются байты, метка и очистка. |
| P8 | [performance_report.ps1](../tests/windows/performance_report.ps1) | PR | Точная граница времени и памяти, малая разница, ничья, нулевая база, smoke, 4/6/8 пар, неверный порядок, пропуски и несовместимый повтор. Проверка 161 показателя из сохранённой серии и отказ при опоздании разметки к срезу. |
| P9 | [Расширенная серия](performance.md#расширенная-серия) | отдельный запуск, перед выпуском — стабильная база | Окно, ввод, поиск, замена, прокрутка, миникарта, сохранение, простой, восстановление и ядро. Парные метрики и условия подтверждения — в руководстве. Физический показ кадра, ввод с клавиатуры ОС, многочасовой простой и полный проход по растущему логу остаются отдельными проверками. |
