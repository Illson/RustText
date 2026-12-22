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

После [первоначального аудита](tasks/performance-guardrails.md) часть пробелов закрыли проверки P3–P9 и S4. В CI выполняются [тесты .NET](../tests/RustText.Tests), проверки стенда и две пары CoreBench на малых входах HEAD/HEAD. Столбец `-Extended` описывает отдельный [локальный прогон](performance.md#расширенная-серия) Native AOT с полными входами. Для всех запусков окна в нём есть время до разметки, CPU, рабочий набор, пик, частная память и выделения .NET.

| Сценарий | Автоматизация в CI | `-Extended` | Что проверить отдельно |
|---|---|---|---|
| Старт | NativePayloadBootstrapTests | `empty-cold` / `empty`: пустой и готовый кэш DLL, окно и ответ на WM_NULL | Автономный EXE, состояние кэша ОС |
| Открытие текста | OpenedFileTextTests (P5), EditorRefreshTests, WorkspaceTests | `text`: 40 МиБ, путь, режим и весь текст | Проводник поверх старой вкладки |
| JSON и длинная строка | JsonTextTests (до 64 КиБ на распознавание и 4 КиБ на трансформацию в отдельных тестах), LongLineHighlightingTests, LongLineLayoutTests, CoreBench | `json`: 10 МиБ; `single-line`: 1 048 591 байт; время и выделения при форматировании в ядре | [Границы длины и отрисовка](#длинные-строки), свёртки |
| Лог, индекс, ротация (L1–L6) | LogTests, LogIndexOptInTests, LogUiTests, CoreBench | `log`: 10 ГиБ, маркер первого кадра и первые 80 строк; индекс 64 МиБ в ядре | Полный проход, пауза, усечение, фильтр, дописывание |
| Поиск | LogTests, SearchHighlightReplayTests, WholeWordSnapshotTests, CoreBench. Промах в логе и поиск целого слова без совпадений — менее 512 КиБ каждый | `find`, `regex`: два поиска одной метки у EOF, диапазоны и отклик | Смена запроса и F3 во время счёта, другой порядок поиска |
| Замена, Undo/Redo | SnapshotReplacementTests (редкая замена <512 КиБ), MixedLineEndingTests (карта <2 МиБ), TextOperationTests, CoreBench, P7 | `replace`: применение замены в окне и весь текст | CRLF/LF, emoji и сохранение |
| Ввод и выделение | DocumentSavePointTests, WorkspaceTests (P6), WrappedSelectionTests | `type`, `select`, `paste`, `delete`: 64 ввода и вставка 8 192 строк | Системный буфер обмена, быстрый набор и смена ширины |
| Прокрутка и миникарта | DocumentMinimapReplayTests (P4), WorkspaceTests | `scroll`: 12 шагов; `minimap`: 32 отрисовки, пиксели последней | PageDown, тема, свёртки, физический показ кадра |
| Подсветка и отмена | SyntaxPagesTests (P3), SlowHighlightingTests | Отдельного замера подсветки нет | Длинные скрипты, смена вкладки |
| Восстановление и закрытие (D1–W3) | SessionTests, DetachedSessionRecoveryTests, IdleUnloadTests, WorkspaceTests (P7) | `restore`: 100 черновиков, сверка всех текстов | Разный порядок закрытия окон и повторный запуск |
| Сохранение (S1–S4) | ConcurrentSaveTests, ConcurrentPageSaveTests, EditorRefreshTests | `save`: состояние вкладки, байты в процессе и после выхода | Печатать во время Ctrl+S |
| Простой | IdleUnloadTests, WorkspaceTests | `idle`: 3 с с фокусом в редакторе | Многочасовой простой, активный лог |
| Вывод о регрессии | performance_readiness.ps1, performance_report.ps1 (P8), повтор Markdown | Парные отношения, классификация и список пропусков | Повтор в новой серии, объяснение потерь и неопределённых результатов |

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

### Длинные строки

Сравнивайте при одинаковом шрифте, масштабе и ширине. Выполните варианты с переносом и без него. В [LongLineLayoutTests](../tests/RustText.Tests/LongLineLayoutTests.cs) уже есть проверки выделения и повторной раскладки. Ссылки на экспериментальные тесты ниже ведут к конкретным ревизиям PR. Для других ревизий укажите, какие варианты проверили вручную.

Для P11 в #252 проверьте фактический шрифт: [AsciiLine](https://github.com/Illson/RustText/blob/76d39145631bb951af0529d61753584d69e01b69/src/AvaloniaEdit/AsciiLine.cs#L14-L41) проверяет глифы и ширины 95 печатных ASCII-символов в Cascadia Mono, Consolas или Lucida Console. При однородном оформлении и целом кегле (например, 12) проверьте `Virtual` в тесте: в контрольном окне — `false`, в опытном — `true` только от 65 536 символов. В [c1482c7](https://github.com/Illson/RustText/blob/c1482c76be6e7a90d108ebb520500970b66ac58b/tests/RustText.Tests/AsciiLineTests.cs#L24-L46) при кегле 12,88 с переносом на пороге ожидается `false` в обоих окнах. Совпадение двух снимков само по себе не подтверждает выбор форматтера.

| ID | Вход и действие | Ожидаемый результат | Где проверить |
|---|---|---|---|
| P10 | Первая строка из 65 535 / 65 536 / 65 537 букв `a`. Выключить перенос, вернуть, сократить строку до буквы и отменить. Отдельно 65 536 букв `x` в окне 3806×1880 DIP, Cascadia Mono 8: `Shift+End` из начала, снять выделение, расширить окно на 100 DIP и вернуть ширину | В #251 при переносе от порога резерв под полосу допустим только при гарантированном переполнении по высоте на полной ширине. При резервировании — одна начальная раскладка и возврат в `Auto`. При достаточной ширине полоса скрыта (83 ряда, 790 символов), ширина, переносы и выделение не меняются после возврата размера окна. Полоса исчезает и появляется по высоте | [WorkspaceTests в #251](https://github.com/Illson/RustText/blob/9fe1b2f9cf97ea10bade636c2f95d93a9444f662/tests/RustText.Tests/WorkspaceTests.cs#L5934-L6028): первая раскладка и стабильность после изменения ширины |
| P11 | Те же длины, печатный ASCII, пробелы и пунктуация. Изменить ширину и масштаб. Прокрутить в начало, середину и конец | В #252 проверить выбор форматтера по условиям выше. Сверить переносы, координаты каретки, границы выделения, пиксели и объём рисования за пределами окна | [AsciiLineTests в #252](https://github.com/Illson/RustText/blob/76d39145631bb951af0529d61753584d69e01b69/tests/RustText.Tests/AsciiLineTests.cs). Геометрия на трёх длинах с переносом, без него на пороге; снимки на отдельной строке в обоих режимах |
| P12 | Вставить `Ж`, арабский текст, emoji или табуляцию. Проверить `!=` в JetBrains Mono и смену цвета выделения | Штатное форматирование сохраняет глифы, цвет и диапазоны. После Undo сверить исходный текст и повторно проверить выбор алгоритма | `ComplexLinesKeepNormalFormatting`, `SelectionCanSplitAnAsciiLigature`; в #252 также `SelectionEditingAndUndoAtTheEnd`, `LigaturesAndMixedStylesStayWithTheFormatter` |
| P13 | Восстановить прямое выделение, заменить его. Изменить ширину во время ввода, закрыть окно без сохранения | Совпадают диапазон и текст, байты файла и ожидаемого черновика | `RestoredMainWindowSelectionKeepsItsVisualLine` и [сценарий EXE](verification.md#длинная-строка-ввод-и-черновики) |
