# Полные команды, прикладные задачи и Native AOT

Связано с #143, #153 (пункты 4, 6, 7, 8), #157. Критерии и риски зафиксированы
в [плане](2026-11-30-app-multicaret-plan.md). Stand: [AppMulticaret](../../tools/Performance/AppMulticaret/README.md).
База `99cf1dd`, кандидат нормализации PR166 `74aebff`; этот отчёт не добавляет
изменений в production-код. Два независимых Native AOT source builds выполняют
одинаковый редакторный сценарий. Диагностическая копия MainWindow отдельно
считает фактические вызовы и не используется для заявления ускорения A/B.

Проверка воспроизведения (#165): прежняя команда на ветке PR без `AppSourceRoot`
брала текущий проект с тем же blob нормализации, что и у кандидата. При
проверке исправленной сборки MSBuild разрешил следующие входы из отдельных
worktree (в обоих случаях `src/RustText/RustText.csproj` и его `Compile`
элемент `Editor/MultiCaretEditing.cs`):

| Стенд | Фактическая ревизия | Blob `MultiCaretEditing.cs` |
| --- | --- | --- |
| AppMulticaret — baseline | `99cf1ddbdbfa47b7f17abed308733ca0f5de5c44` | `0ab04709146175cb3b3ef3e23bbd52f8a7ba45f0` |
| AppMulticaret — candidate | `74aebff58fc9357bc616de4c3b740fb684bed8bf` | `0673e27a04c810fbad3a8fa7cc71e56d4df410f6` |
| Ideas — baseline | `99cf1ddbdbfa47b7f17abed308733ca0f5de5c44` | `0ab04709146175cb3b3ef3e23bbd52f8a7ba45f0` |

Проверка относится к текущему воспроизведению, архивные наблюдения ниже не
перезаписаны. Для новых серий входы и SHA-256 EXE сохраняются вместе с отчётом.
Оба AppMulticaret EXE собраны в Native AOT и прошли сценарий с 1 000 курсоров;
ядро Ideas также собрано и запущено с проверенным эталоном. Полная архивная
серия команд и событий окна не повторялась.

## Что измеряется

Для K=1/10/100/1000/10000 выполняются Left, ShiftRight, ввод, Delete, Backspace,
распределённая построчная paste, Undo, Redo. Фикстура `a\t🙂z\n`, primary в
середине, viewport640×400, wrap включён. Сверяются весь текст, каждый диапазон,
primary, число курсоров и readonly. Одно Undo целиком снимает предыдущую
мультикурсорную вставку; Redo восстанавливает текст и диапазоны.

`command_ms` — длительность синхронного headless input/command вызова, включая
вызванную им работу editor/UI; это не изолированный Normalize. Managed bytes
относятся к этому потоку и этому вызову. Следующий явный
`UpdateLayout/EnsureVisualLines/RenderTargetBitmap.Render` измеряется отдельно.
Нативный compositor, OS clipboard transport и input-to-present не измеряются.
Paste вызывает действующий multi-paste handler; K=1 использует штатную замену
single selection. GC перед каждой наблюдаемой командой находится вне таймера.

Две серии, в каждой6 независимых process pairs на вариант/K, один измеряемый
повтор каждой команды внутри процесса и один прогрев. Порядок baseline/candidate
чередуется AB/BA внутри каждой серии. Это12 process-наблюдений на вариант/команду/K;
повторы внутри одного процесса не выдаются за независимые process pairs.
Median/p95 описательные; p95 — ближайший ранг. Профили APPDATA/TEMP и
RUSTTEXT_PROFILE_DIR изолированы в папке задачи. Подготовительные данные не
используются в итоговых числах.

## Реальное уведомление и прикладная работа

Счётчики внедряются точными проверяемыми заменами в архивированную копию исходников:
MainWindow ScheduleJsonValidation/ScheduleSearch, JsonFolding Schedule/read/core,
TextOperations ValidateJson/Find, DocumentMinimap.OnTextChanged, JsonColorizer,
EditorCaret schedule/tick, HistoryRow. Typed partial hooks не требуют private
reflection и не создают для неё дополнительные AOT roots.

Проверяются реальное окно с JSON и открытым поиском, один grouped input K=1000,
500 routed input events с dispatcher yields и 50 явными CPU update/render,
устаревшая невалидная версия, принадлежность результата вкладке, Undo/Redo и
закрытие до debounce. Отдельно проверяются реальные файловые сессии1/20/100,
полная материализация редакторов, механизм idle-unload и контроль числа вкладок
после сохранения/чтения source-generated checkpoint.

## Применимость списков и lazy views (#153.6)

Реальный поиск ограничивает preview100 элементами; при1000 совпадений actual
ListBox содержит100. История хранит до10000 recent entries, но `FillHistory`
создаёт `.Skip(page*8).Take(8)`: actual rows8. Создание100000 произвольных
ListBoxItems не представляет эти поверхности приложения и здесь не используется.
Строки10000-entry history проверяются через действующий source-generated формат.

Проверка sessions показывает уже имеющийся lazy restore:1 активный editor,
остальные deferred tabs. Прототип активирует все реальные tabs, затем вызывает
действующий idle-unload после искусственного старения `LastWorked` на10мин;
реальное ожидание5мин не требуется для проверки ветки. Активный editor остаётся,
все остальные возвращаются в deferred. Сохранённая сессия сохраняет все tabs.

## Caret scheduler и ограничения (#153.7)

Измеряются dispatcher tick/schedule counters и отсутствие повторной токенизации
или JSON/search во время idle. Проверены активное/focused окно, composition cursor,
отключение SmoothProperty, focus loss и detach. Глобальные параметры Windows
анимации/мигания не менялись. В коде16.7мс применяется только к100мс glide;
idle рассчитывает следующую фазу blink/fade и не имеет постоянного60Hz цикла.

Это функциональная проверка headless scheduler, не измерение GPU frames. Ни60,
ни120, ни240Hz, presentation jitter, VSync, физическая плавность движения и
потребление настоящего GPU этими наблюдениями не подтверждаются.

## Reflection и AOT (#153.8)

Поиск `ReflectionBinding`, динамических `new Binding`, Activator/CreateInstance,
GetMethod/GetField/GetProperties/MakeGeneric/Expression.Compile не находит
прикладного горячего binding/reflection пути. `PortOwners.Binding` — record с
данными netstat, `RoutedCommandBinding` — регистрация команды clipboard;
JsonElement.GetProperty — чтение JSON DOM. Это не reflective property binding.

В App.axaml уже четыре explicit CompiledBinding: три свойства header scrollbar
и watermark. Остальные найденные bindings — TemplateBinding к Avalonia properties.
StorageService, DraftArchiveService, VersionHistory, WorkspaceCatalog,
SingleInstanceCoordinator и BundleManifest используют свои JsonSerializerContext
или явно передаваемый JsonTypeInfo; baseline уже source generated.

Два `using System.Reflection` в production имеют холодные назначения:
NativePayloadBootstrap получает embedded resources единожды под Gate;
ShellTab.GetEntryAssembly выбирает executable для запуска shell. Shell process
этот probe не запускает. Новый generic reflection-cache/serializer-prototype
не имеет подтверждённого горячего участка для сравнения.

Native AOT проверяется PEReader: Machine=Amd64, CLR header отсутствует; флаг
IsDynamicCodeSupported отдельно доказательством не служит. Реальные styles,
watermark/editor, tab header, поиск, source-generated session/history/settings
и смены neon/vice_city/focus исполняются. Диагностика publish содержит две
известные Avalonia.Win32 DComposition сообщения о non-blittable bool; headless
проверка не заходит в этот Win32 presentation-путь и не объявляет его проверенным.

## Финальные результаты

Серия выполнена эксклюзивно, без параллельных сборок/тестов других агентов:
2026-11-30 13:57:25–14:01:12 UTC. Все 120 отдельных command-процессов и
66 application-процессов завершились с успешными функциональными проверками.
Получено 960 измеряемых command-наблюдений. PE каждого процесса — Amd64 без
CLR header. Windows 10.0.22621, .NET 11.0.0, 16 logical processors; EXE SHA-256
и точные параметры в [environment.json](2026-11-30-app-multicaret-data/environment.json).

Исходные наблюдения: [commands.tsv](2026-11-30-app-multicaret-data/commands.tsv),
[application.tsv](2026-11-30-app-multicaret-data/application.tsv),
[run.log](2026-11-30-app-multicaret-data/run.log).
Все 40 сочетаний K/команда: [таблица median/p95](2026-11-30-app-multicaret-data/summary.md),
[summary.json с отдельными сериями](2026-11-30-app-multicaret-data/summary.json).
При N=12 ближайший ранг p95 равен максимуму выборки; это описание небольшой
серии, не оценка production-tail и не проверка статистической значимости.

### Полная редакторная команда

Для K=10000 результаты следующие. Время — синхронный input/command call;
следующий CPU update/render сохраняется отдельно в полной таблице.

| Команда | Baseline median/p95, мс | Candidate median/p95, мс | Baseline/candidate allocations, KiB |
|---|---:|---:|---:|
| Left | 36.758/46.906 | 37.097/40.278 | 11110.7/10914.6 |
| ShiftRight | 37.876/41.836 | 38.806/43.621 | 11577.5/11381.8 |
| Ввод | 46.893/59.942 | 46.115/52.789 | 22027.1/21831.4 |
| Delete | 49.549/63.554 | 47.629/49.617 | 21321.8/20930.4 |
| Backspace | 48.755/54.969 | 47.485/53.785 | 20976.5/20585.1 |
| Paste lines | 12.628/15.872 | 11.416/12.683 | 13269.4/13073.7 |
| Undo | 11.650/12.042 | 11.785/14.100 | 9021.0/9021.0 |
| Redo | 10.190/12.803 | 10.074/11.699 | 9949.0/9949.0 |

У ordered Normalize подтверждено уменьшение allocations в 6 командах, примерно
196 KiB при K=10000 для move/shift/type/paste и 391 KiB для Delete/Backspace.
Undo/Redo allocation-выигрыша не показывают. Таблица выше содержит медианы
вариантов по отдельности; для сравнения внутри каждой process pair используются
отношения ниже. Общего многократного ускорения полной команды данные не подтверждают.
Следующий CPU update/render для K=10000 занимает ещё примерно 12–18 мс в обоих
вариантах. Это не физический кадр и не основание обещать интерактивность 60 Hz.

### Парное сравнение

Baseline/candidate сопоставлены по точному ключу `(Series, Process, K, Command)`:
480 пар, по 6 независимых пар в каждой из 80 групп серия/K/команда.
Process означает номер round в серии, не OS PID; для двух вариантов запускались
отдельные EXE. В каждом процессе одна измеряемая команда данного вида; повторы внутри процесса не
добавляют независимых наблюдений. Для каждой пары рассчитано время candidate /
время baseline. Значение меньше 1 означает более короткий вызов у кандидата.
Медиана отношений не равна отношению двух медиан; input и следующий CPU
update/render не складываются и не подменяют физический кадр.

Все парные отношения: [paired-ratios.tsv](2026-11-30-app-multicaret-data/paired-ratios.tsv).
Median/min/max отдельно каждой серии для обоих времён:
[paired-summary.md](2026-11-30-app-multicaret-data/paired-summary.md),
[paired-summary.json](2026-11-30-app-multicaret-data/paired-summary.json).
В JSON зафиксирован SHA-256 исходного commands.tsv. Воспроизведение на готовых
данных: `AnalyzePaired.ps1 -Directory <каталог-data>`; native-процессы не нужны.

K=10000, N=6 в каждой серии; ниже медианы именно парных отношений:

| Команда | Input ratio, серия 1 | Input ratio, серия 2 | CPU update/render ratio, серия 1 | CPU update/render ratio, серия 2 |
|---|---:|---:|---:|---:|
| Left | 0.9812 | 0.9970 | 1.0209 | 1.0200 |
| ShiftRight | 1.0341 | 1.0050 | 1.0751 | 0.9982 |
| Ввод | 0.9688 | 0.9903 | 0.9868 | 0.9699 |
| Delete | 0.9526 | 0.9748 | 0.9995 | 0.9957 |
| Backspace | 0.9496 | 0.9682 | 0.9837 | 0.9784 |
| Paste lines | 0.9179 | 0.8832 | 0.9729 | 1.0025 |
| Undo | 1.0176 | 0.9999 | 0.9925 | 1.0094 |
| Redo | 0.9909 | 0.9913 | 0.9858 | 1.0006 |

У paste input все 6 пар каждой серии ниже 1: диапазоны 0.7991–0.9755 и
0.8258–0.9573. Следующий CPU update/render у paste содержит отношения по обе
стороны 1 в обеих сериях. У ввода, Left/ShiftRight, Undo/Redo диапазоны input
также пересекают 1 в обеих сериях. Delete/Backspace пересекают 1 в первой серии,
во второй все 6 пар ниже 1. Вывод остаётся узким: allocations уменьшаются,
наблюдаемый выигрыш input неодинаков между командами, общего выигрыша render
и многократного ускорения редактора не показано. Median/min/max здесь
описательные, без заявления статистической значимости.

На всех K и в обоих вариантах каждая изменяющая команда породила K
`Document.Changed`, но только 1 `TextChanged` и 1 пару UpdateStarted/Finished;
движение/выделение — 0 document/text/update events. Поэтому K низкоуровневых
правок не равны K полным прикладным анализам.

### Реальные прикладные вызовы

Все 3 Native AOT functional-процесса дали одинаковую группировку:

| Сценарий | Document/TextChanged/revision | JSON/folding/search schedules | JSON/folding/search core | Minimap.OnTextChanged | JsonColorizer lines |
|---|---|---|---|---:|---:|
| Одна вставка K=1000 | 1000/1/1 | 1/1/1 | 1/1/1 | 1 | 33 |
| 500 событий ввода | —/500/500 | 500/500/500 | 1/1/1 | 500 | 15410 |
| Left/ShiftRight | —/—/— | 0/0/0 | 0/0/0 | 0 | 1 |
| Закрытие до debounce | одна последняя правка | 1/1/1 | 0/0/0 | 1 | 7 |

Это вызовы методов и число colorized lines, не layout passes или compositor
frames. 50 явных RenderTargetBitmap вызовов в burst не исключают дополнительную
работу, запускаемую самим headless input. Scroll этим сценарием не проверяется.
Тире означает, что этот app counter отдельно не выводился/не проверялся в данном
этапе; нулевые document/text events движения проверены в отдельной command matrix.
Superseded-invalid revision, перенос фокуса в другую вкладку, результат старой
вкладки, Undo/Redo и закрытие прошли. Baseline уже использует RunUpdate, debounce,
cancellation и проверку владельца. Предполагаемые K полных анализов не воспроизвелись.
500 schedules всё ещё создают краткоживущие задания/CTS; их стоимость здесь
отдельно не сравнивалась с другим scheduler-прототипом.

### Сессии, история и idle

Baseline actual-app наблюдения: 2 серии по 6 независимых процессов. Время включает
создание MainWindow/restore и ожидание готовности, но не создание входных файлов
и исходного checkpoint. Это component baseline, не запуск процесса до первого
показа, и не сравнение с новым UI-прототипом.

| Tabs | Restore median/p95, мс | Managed allocation median, MiB | Restored editor/deferred | All materialized | После idle-unload editor/deferred | Сохранено tabs |
|---:|---:|---:|---|---:|---|---:|
| 1 | 43.411/62.600 | 6.41 | 1/0 | 1 | 1/0 | 1 |
| 20 | 54.310/62.115 | 10.39 | 1/19 | 20 | 1/19 | 20 |
| 100 | 98.867/109.575 | 28.08 | 1/99 | 100 | 1/99 | 100 |

Allocation — process-wide managed bytes за фазу, включая диагностические
счётчики, не retained heap/RSS. После материализации 1/20/100 editors за 1.5 с idle
наблюдалось 11–12/12–14/15–16 caret ticks суммарно; 100 фоновых editor objects
не создали 100 постоянно тикающих caret timers. История 100/10000 entries создала
по 8 actual rows; baseline open median 46.944/111.878 мс (p95 50.579/124.223 мс).
Settings.RecentFileLimit нормализуется максимум до 100; сохранённые 10000 recent
entries здесь относятся к общей истории, не к 10000 UI menu items.

В 3 accepted-процессах smooth idle 2.2 с дал 20/23/20 ticks, discrete — 8/9/8;
JSON/search и повторная colorization в этих idle-интервалах отсутствовали.
Окно было active/focused, composition cursor существовал. После focus loss за
650 мс caret ticks=0; один search core/одна colorized line в этом интервале вызваны
намеренно открытым поиском. При закрытии timer остановлен и cursor освобождён.

## Решения по проверенным гипотезам

| Гипотеза | Наблюдаемый результат | Решение в этом аудите |
|---|---|---|
| #157 ordered Normalize ускорит весь multicaret | Экономия allocations подтверждена; общий latency-выигрыш неоднороден | Сохранить узкую правку PR166; не переносить micro speedup на UI latency |
| #153.4 K правок запускают K JSON/search/folding | Grouped K=1000 даёт по 1 core; burst 500 также по 1 | Предполагаемая амплификация не воспроизводится; новый scheduler здесь не обоснован |
| #153.6 приложение материализует огромные списки/views | Search preview 100, history 8/page, lazy restore 1 editor; idle-unload сохраняет активный view | Не переносить synthetic ListBox100k на эти поверхности; учитывать существующие ограничения |
| #153.7 idle caret держит постоянный 60 Hz цикл | 20–23 ticks за 2.2 с, 0 после focus loss, detach освобождает timer | Постоянный idle 60 Hz не воспроизводится; hardware 60/120/240 Hz остаётся непроверенным |
| #153.8 горячая reflection/обычная JSON сериализация требует замены | Уже CompiledBinding/source-generated contexts; Native AOT app paths проходят | Подтверждённого горячего объекта для cache/prototype не найдено; generic replacement не обоснован |

Production-файлы и пользовательские профили не менялись. Подготовительные
тайминги отброшены; HKCU FileAssociationsTests не запускались. Массовая уборка
временных task profiles/source copies/build outputs отложена до окончания
эксклюзивных измерений других агентов, чтобы не вносить файловую нагрузку в их серии.
