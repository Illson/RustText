# TextRunCache и длинные строки — проверка гипотез

Связано с #153 (пункты 1 и 5), #158 и #143. Продолжение аудита #165.
Код приложения и зависимость AvaloniaEdit не изменяются.

Критерии этого эксперимента:

- Считать настоящие вызовы платформенного шейпера при полном форматировании,
  повторном wrap и resize с TextRunCache, а не выводить их из времени Render.
- Сравнить длины/границы TextLine, геометрию caret/hit testing и пиксели на
  кириллице, CJK, emoji/ZWJ, combining marks, bidi, табах и лигатурах.
- Проверить инвалидацию текста, шрифта/размера и палитры; воспроизвести риск
  InvalidateFrom с offset внутри paragraph и риск старого TextLineBreak.
- Снять baseline реального AvaloniaEdit для первого layout, прокрутки, resize,
  локальной правки/Undo/Redo, с обычным текстом и одной длинной строкой.
- Проверить независимый жизненный цикл cache/source и указать публичные границы
  интеграции. Не объявлять компонентный cache готовым инкрементальным редактором.

Порядок: функциональный smoke → Release Native AOT → две независимые серии по
шесть пар без параллельных builds/tests → исходные TSV, manifest и вывод.
Фикстуры детерминированы: однострочный JSON 2 000/6 000 значений и ASCII 1/8 МиБ.
Первоначальная оценка 3 ГБ для 8 МиБ после smoke 1 МиБ была пересмотрена до
5–6 ГБ; окончательный процесс достиг 5,05 ГБ sampled private bytes. Отдельная
раскладка имеет бюджет 45 секунд; в завершённых сериях он не превышался.

Все окна — Avalonia Headless на отдельном профиле. Это не готовый GPU-кадр,
не измерение VRAM и не проверка реального per-monitor DPI/IME/accessibility.
Окончательные A/B/trace процессы завершились exit 0. Интеграции в продукт нет.

## Метод и окончательные результаты

2026-11-30 14:37:26–14:42:26 UTC: три последовательных процесса Windows x64,
.NET 11.0.0, SDK 11.0.100, Avalonia 12.1.6/AvaloniaEdit 12.0.0, Consolas 14,
96 DPI, Skia Headless. В каждом процессе выполняются все функциональные проверки
и четыре серии по шесть пар; итого **48 пар неинструментированного A/B** и
24 диагностические пары trace. Root выделил эксклюзивное окно без builds/tests
других агентов. Plain и trace прошли PE32+ AMD64/CLR directory = 0, а во время
работы — `DynamicCode=False`. EXE и исходники закреплены в manifest.

Стенд строит `TextEditor`/`TextDocument` до таймера. `first-layout` включает
`Window.Show`, `UpdateLayout`, `EnsureVisualLines`, а не открытие файла, создание
всей модели, готовый GPU-кадр или физический input latency. У standalone harness
нет продуктовых GC Gen0MaxBudget/RegionSize: ProjectReference не переносит runtime
конфигурацию приложения. ILC runtime knobs сохранены в manifest; выводы о времени
относятся к сравниваемым путям этого одинакового EXE.

**Граница применимости:** 1/8 МиБ, JSON 6 000 и ASCII incremental fixture превышают
продуктовый guard `MaxEditorLineLength = 64 * 1024`. Стенд намеренно задаёт
`WordWrap = true` напрямую у AvaloniaEdit и обходит маршрутизацию MainWindow.
Это stress-тест компонента, не воспроизведение обычного открытия такой строки
в поставляемом RustText. Существующий guard/режимы продукта не меняются.

Компонентный A/B форматирует один и тот же неизменный source с шириной 512/544,
чередуя порядок AB/BA. Оба пути прогреты, построение первоначального cache,
`Dispose`, генерация входа и проверка эквивалентности находятся вне таймера.
Это стоимость повторного wrap при уже готовом shaped cache; не выгода первого
layout. Перед каждым наблюдением выполняется forced GC. Managed bytes — только
аллокации текущего UI-потока; native allocations/retained cache footprint сюда
не входят.

Медианы времени в миллисекундах. Отношение — median **cache/baseline внутри пар**;
min–max — наблюдаемый диапазон шести отношений, не доверительный интервал.

| Вход | A baseline → cache, мс | A отношение [min–max] | B baseline → cache, мс | B отношение [min–max] |
| --- | ---: | --- | ---: | --- |
| JSON 2 000, 28 001 UTF-16 | 11,45 → 4,16 | 0,356 [0,297–0,412] | 13,36 → 4,44 | 0,333 [0,275–0,405] |
| JSON 6 000, 84 001 UTF-16 | 34,43 → 12,85 | 0,366 [0,331–0,551] | 35,44 → 13,33 | 0,370 [0,329–0,477] |
| Одна строка ≈1 МиБ | 441,87 → 162,06 | 0,368 [0,364–0,419] | 506,28 → 181,48 | 0,356 [0,330–0,409] |
| Одна строка ≈8 МиБ | 4 360,32 → 1 644,98 | 0,386 [0,325–0,450] | 4 035,63 → 1 621,60 | 0,409 [0,373–0,448] |

Во всех 12 парах каждого входа повторная раскладка с cache быстрее baseline.
Диагностический trace на каждом из этих входов подтверждает **1 → 0** настоящих
вызовов `TextShaper.ShapeText`: baseline шейпит весь paragraph, cache — 0 UTF-16.
Отдельно source reads = 2 → 0; этот счётчик не подменяет счётчик шейпера.
Время trace не используется в таблицах latency.

| Вход | Медиана managed bytes baseline → cache, одинаково в A/B |
| --- | ---: |
| JSON 2 000 | 981 268 → 980 788 |
| JSON 6 000 | 2 949 892 → 2 949 412 |
| ≈1 МиБ | 86 019 140 → 35 686 964 |
| ≈8 МиБ | 696 535 544 → 285 494 568 |

Сокращение аллокаций у JSON всего 480 bytes/раскладку; значимого снижения там
не показано. У длинных строк снижение managed allocations ≈58,5–59,0%.
Это не измерение уменьшения peak memory: cache удерживает shaped buffers, и
production memory budget/LRU этим сравнением не проверен.

## Baseline настоящего AvaloniaEdit

По одному наблюдению операции в каждом plain процессе, а не шесть пар.
Таблица показывает A / B, мс. Счётчик взят из отдельного trace процесса;
для длинной строки `N` — весь paragraph UTF-16 (после edit N+1).

| Вход | First layout | Scroll / return | Resize | Edit | Undo / Redo | Font size |
| --- | --- | --- | --- | --- | --- | --- |
| JSON 2 000 | 14,26 / 19,74 | 0,095 / 0,130; 0,076 / 0,133 | 11,54 / 15,29 | 16,93 / 12,12 | 11,29 / 11,93; 11,50 / 11,84 | 15,93 / 15,19 |
| JSON 6 000 | 35,75 / 36,94 | 0,122 / 0,168; 0,110 / 0,119 | 32,87 / 35,77 | 35,47 / 37,62 | 36,66 / 35,16; 34,15 / 35,65 | 35,41 / 36,97 |
| ≈1 МиБ single | 453,68 / 521,27 | 1,07 / 3,23; 1,87 / 3,49 | 447,61 / 499,09 | 452,74 / 519,04 | 445,07 / 536,94; 451,70 / 499,88 | 504,37 / 536,57 |
| ≈1 МиБ multiline | 2,40 / 3,47 | 0,501 / 0,570; 0,599 / 0,703 | 1,56 / 1,10 | 0,524 / 0,461 | 0,461 / 0,505; 0,451 / 0,490 | 2,34 / 2,43 |
| ≈8 МиБ single | 3 988,52 / 4 114,34 | 30,79 / 31,09; 29,31 / 33,63 | 4 084,92 / 4 349,40 | 4 195,41 / 4 441,82 | 4 132,99 / 4 366,77; 4 321,90 / 4 226,64 | 4 279,07 / 4 139,53 |

В multiline вход добавлен LF после каждого того же 42-char блока; длина
1 073 537 UTF-16 против 1 048 572 у single. Это сопоставимый масштаб, не побайтно
одинаковые тексты и не доказательство коэффициента ускорения равной операции.
Visible logical VisualLine: 1 у single и 22 у multiline до изменения размера.

| Операция | Single paragraph: actual shaper calls / UTF-16 | Multiline ≈1 МиБ |
| --- | --- | --- |
| First layout / resize | 1 / N | 22 / 924 |
| Scroll 0→120 / return | 0 / 0 | 6 / 252 |
| Edit / Undo / Redo | 1 / N+1; 1 / N; 1 / N+1 | 1 / 43; 1 / 42; 1 / 43 |
| Font size | 2 / N+2 | 20 / 800 |

При scroll внутри single paragraph прежний `VisualLine` сохраняется. У multiline
первый видимый экземпляр меняется; пересоздаются лишь входящие строки. Событие
`VisualLinesChanged = 1` в обоих случаях не является счётчиком полного rebuild.
Повторный scroll длинной строки не вызывает shaping, но не бесплатен: у 8 МиБ
в этих двух наблюдениях 29–34 мс layout/update и ≈3,56 МБ managed allocations.
Cache шейпинга сам по себе не устраняет эту работу.

Максимальные sampled private bytes всего plain процесса: A 5 052 571 648,
B 5 035 577 344; cumulative process peak working set: A 4 868 661 248,
B 4 851 769 344. Включены подготовка/прежние операции и проверки; это не peak
одной операции и не retained cache size. Private bytes сняты после операции,
временной sampler peak private нет. Проверка текста после edit/Undo/Redo
проходит вне таймера, Window.Close — в finally после всех операций.

Двух наблюдений недостаточно для p95/p99 или обещания пользовательской задержки.
Нет сравнения MainWindow/GPU/compositor/input pipeline/Sublime.

## Функциональная проверка и границы прототипа

Стенд находится в `tools/Performance/Ideas/ShapingWrapExperiments.cs`, отдельный
entry point и инструкции — в `tools/Performance/ShapingWrapProbe/`.
Приложение, `Program.cs` общего Ideas и зависимости продукта не изменены.

36 случаев сравнивают полную раскладку без кэша с `TextRunCache`: четыре ширины,
вставка с инвалидацией от начала абзаца и смена размера/цвета с полным `Invalidate`.
Сравниваются число и длины всех `TextLine`, ширина/высота и четыре hit/caret позиции
на каждой строке. Дополнительно сравнивается SHA-256 BGRA-пикселей viewport
260×240 при 96 DPI. Входы включают кириллицу, CJK, surrogate emoji/ZWJ, combining
marks, арабский/иврит, bidi controls, табы, CRLF/LF/CR и Latin ligature-like text.
Это проверка сохранения поведения штатного formatter; она не доказывает полноту
Unicode-стандарта, все возможные fallback fonts или корректность IME.

Отрицательные контроли воспроизведены:

- `InvalidateFrom(20)` после вставки внутри абзаца с cached key 0 оставляет старую
  раскладку. Это действительное расхождение geometry/pixels при **0** новых вызовов
  `ShapeText`, а не только вывод из числа обращений к источнику.
- Старый wrapping `TextLineBreak` после редактирования несёт старые shaped runs;
  следующий `FormatLine` использует их, хотя передан новый `ITextSource`.

Узкий incremental-прототип хранит только offsets для одного ASCII-абзаца с
неизменными width/font. После вставки в 5%, 50% и 95% строки 84 000 UTF-16
границы совпали с полной раскладкой: достаточно трёх вновь вычисленных границ,
включая две последовательные стабильные границы. Однако свежий formatter при
этом всё равно шейпит 79 896 / 42 096 / 4 296 UTF-16. Таб, bidi, combining,
emoji и newline явно отправляются в fallback полного пересчёта.

У `WrappingTextLineBreak` нет публичного `Dispose` или передачи ownership остатка.
Стенд дочитывает и освобождает неиспользованный suffix после нахождения стабильных
границ. Поэтому этот прототип **не доказывает ранний выход по времени** и не является
готовым incremental editor. Нельзя сохранять старый `TextLineBreak` после edit или
делать вывод O(1) из малого числа новых offsets.

Проверка lifetime создаёт cache/source в отдельном non-inlined методе, освобождает
все линии и cache, затем проверяет `WeakReference` после GC: оба объекта собраны.
Она не задаёт production LRU/budget и не измеряет native retained buffers.

## Инструментация и исключённые попытки

`ITextShaperImpl` помечен `NotClientImplementable`; внешний C# proxy не компилируется.
Использован Mono.Cecil из установленного ILLink 10.0.11, который меняет только новую
scratch-копию `Avalonia.Base.dll`. Вызов счётчика вставлен непосредственно перед
реальным `TextShaper.ShapeText(ReadOnlyMemory<char>, ...)`, он считает calls и длину
входа UTF-16. Это single-thread diagnostic; call count не является glyph count или
числом GPU-команд. Исходный глобальный NuGet cache остаётся неизменным.

Неинструментированная сборка сообщает `-1` для отсутствующих счётчиков. Её времена
не смешиваются со временем trace-сборки. Два binary нужны, чтобы не принимать
overhead инструментации за изменение производительности.

Во время подготовки исправлена существенная ошибка стенда: в AvaloniaEdit 12.0
`TextEditor.ScrollToVerticalOffset` — пустая заглушка. Ранние smoke observations с
этим методом **целиком исключены** из результатов прокрутки и итоговых времён.
Окончательный стенд задаёт `((IScrollable)TextView).Offset` и проверяет фактический
`ScrollOffset.Y == 120`, затем возврат в 0.

Также исключены managed publish с Debug restore assets, неудачная попытка publish
с неполным `NuGetPackageRoot` и trace AOT без подстановки `IlcReference`. Рабочий
restore задаёт Release/AOT/SelfContained; publish задаёт `NuGetPackageRoot` с `/`.
Ошибочные попытки не считаются сериями Native AOT.

## Возможная интеграция

В pinned AvaloniaEdit `_formatter` и `BuildVisualLine` private. Штатный вызов
`FormatLine` передаёт `previousLineBreak`, но не `TextRunCache`. Нужен upstream patch
или ограниченный fork зависимости: владелец кэша должен переживать подходящий resize,
но инвалидироваться от начала затронутого paragraph при edit и на смене shaping/
token properties. Нельзя разделять кэш между разными `ITextSource` только по offset.
Закрытие/замена документа требует dispose и ограниченного lifetime/памяти.
Offset инвалидации должен быть в координатах самого `ITextSource`. Вызов
AvaloniaEdit форматирует отдельный `VisualLineTextSource` от 0; cache с владельцем
такого paragraph при его правке безопаснее инвалидировать целиком, а не передавать
глобальный offset документа.

Для #158 потребуется более глубокое изменение `VisualLine`/wrap ownership, ключей
revision/width/font/DPI/tab/folding и контекста bidi/лигатур; границы offsets сами
по себе не дают готовые новые `TextLine`, caret geometry и выделение. Background
formatter, реальные DPI transitions, folding, IME и input/frame latency здесь не
проверены. Соответствующие acceptance criteria #158 остаются открытыми.

## Решение по гипотезам

| Гипотеза | Проверенный результат | Решение |
| --- | --- | --- |
| #153 п.1, TextRunCache при повторном wrap/resize | Shaper 1→0; 48/48 plain пар быстрее; geometry/hit/pixels совпадают | Кандидат для узкого upstream/fork эксперимента с владельцем и budget. Не готовый патч приложения, #153 не закрывается. |
| #153 п.1, повторный scroll обязательно требует нового shaping | Внутри сохранённой single VisualLine shaper 0, identity та же; при multiline только входящие строки | Всеобщий новый LRU ради scroll не обоснован этим измерением. |
| #153 п.5, огромная logical line дороже обычных строк | Stress 1/8 МиБ даёт полный shaping при edit/resize; 8 МиБ update/layout ≈4 с | Проблема компонента подтверждена, но входы сверх guard не означают дефект штатного открытия RustText. |
| #158, остановка после стабилизации offsets | На трёх ASCII edits границы совпали после 3 шагов; весь suffix всё равно шейпится и дочитывается для dispose | Продолжать только с явным context/ownership API. Ускорение incremental editor не доказано. |
| #158, reuse старого TextLineBreak/InvalidateFrom(edit) безопасен | Два отрицательных контроля дают устаревший layout | Наивные варианты отвергнуты. |

Не выполнены acceptance criteria production cache budget/retained native memory,
все реальные fallback fonts/активная ligature font feature, deletion в incremental
прототипе, editor selection/метки, DPI/folding, off-thread formatter contract и
длинная серия GUI input/frame latency. Latin `ffi/fi` на Consolas — текстовая
фикстура, а не отдельное доказательство наличия активной лигатуры у этого шрифта.
Эти ограничения оставлены открытыми; они не подменяются успешным headless smoke.

## Данные и повтор

- [Plain A](data/shaping-wrap-a.tsv), [plain B](data/shaping-wrap-b.tsv): все наблюдения времени/аллокаций.
- [Trace](data/shaping-wrap-trace.tsv): actual counts, отрицательные контроли, функциональные результаты. Его ms не входят в выводы о latency.
- [Summary](data/shaping-wrap-summary.json): все парные отношения с median/min/max и baseline операции отдельно A/B.
- [Manifest](data/shaping-wrap-manifest.json): source/EXE SHA-256, версии, ILC runtime knobs, статусы и время процессов.
- [Native build diagnostics](data/shaping-wrap-native-build.txt): успешные publish и две Avalonia.Win32 DComposition non-blittable callback diagnostics. Эти Win32 callbacks не используются Headless проверками; desktop rendering ими не проверен.

Повтор после подготовки frozen binaries:

```powershell
./tools/Performance/ShapingWrapProbe/Measure.ps1 -Series a
./tools/Performance/ShapingWrapProbe/Measure.ps1 -Series b
./tools/Performance/ShapingWrapProbe/Measure.ps1 -Series trace -Trace
```

Runner отвергает существующее имя серии и managed PE, не выполняет сборку или
удаление файлов. Полные build/instrument команды — в README рядом со стендом.
SHA файлов относятся к фактическим байтам worktree; Git может нормализовать EOL.
Во время preflight CIM memory query был недоступен; консервативный GC memory-load
sample дал ≈26,76 ГБ свободной RAM при 68,63 ГБ total available, что отмечено в
manifest как оценка. Фикстуры генерируются в памяти, пользовательские файлы не
открывались. Сборки/профили/кэш задачи оставлены до общей уборки по указанию root;
cleanup во время серий и после release не запускался. Полный `dotnet test` этим
агентом не повторялся; проверены сборки и перечисленные сценарии отдельного стенда.

Источники, сверенные с версиями зависимостей:

- [TextRunCache, Avalonia 12.1.6](https://github.com/AvaloniaUI/Avalonia/blob/cf8e564674700348947e93ab19105f27afe859a9/src/Avalonia.Base/Media/TextFormatting/TextRunCache.cs).
- [TextFormatterImpl](https://github.com/AvaloniaUI/Avalonia/blob/cf8e564674700348947e93ab19105f27afe859a9/src/Avalonia.Base/Media/TextFormatting/TextFormatterImpl.cs), [WrappingTextLineBreak](https://github.com/AvaloniaUI/Avalonia/blob/cf8e564674700348947e93ab19105f27afe859a9/src/Avalonia.Base/Media/TextFormatting/WrappingTextLineBreak.cs).
- [TextView, AvaloniaEdit 12.0.0](https://github.com/AvaloniaUI/AvaloniaEdit/blob/86fdebec4cff7affb0e14c7885df71d28edce777/src/AvaloniaEdit/Rendering/TextView.cs), [TextEditor scroll API](https://github.com/AvaloniaUI/AvaloniaEdit/blob/86fdebec4cff7affb0e14c7885df71d28edce777/src/AvaloniaEdit/TextEditor.cs).
