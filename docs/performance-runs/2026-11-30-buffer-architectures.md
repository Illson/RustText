# #160 — сравнение буферов, рабочие критерии

Продолжение PR #165, база приложения `99cf1dd`, зависимости стенда
`6c304f3a10b5ee5bd6f157b92b97f970a57030b9`. Изменений приложения и пользовательских
форматов нет. Эксперименты работают только с синтетическими данными.

Решение: оставить AvaloniaEdit и отдельно сокращать полные копии текста.
Прототипы дешевле строят собственный индекс, однако перенос в действующий
редактор добавляет время и память; измеренные серии правок также не дают
основания для миграции. Это решение по данным конкретных реализаций и адаптера,
не оценка всех возможных B-tree/Piece Tree.

## Цель и критерии

Сравнить действующий AvaloniaEdit `TextDocument`/Rope/DocumentLine с настоящими
сбалансированными прототипами: persistent B-tree с суммами и persistent AVL Piece
Tree с неизменяемыми исходными чанками и append-only буфером изменений. Отдельный
вариант B-tree хранит UTF-8 bytes и включает стоимость UTF-16 адаптера.

- Differential последовательности Replace, snapshot, Undo/Redo, range reads и
  offset ↔ logical line/column; исходники LF-нормализованы как документы RustText.
- Unicode: кириллица, CJK, emoji, combining marks, границы чанков/CRLF и EOF.
  UTF-16 варианты сохраняют произвольные code units; UTF-8 вариант явно отклоняет
  невалидные surrogate sequences и позицию внутри пары.
- Агрегаты UTF-16 length, UTF-8 payload length, LF, prefix/suffix/max line
  сверяются с плоским эталоном, включая строку через границу дочерних узлов.
- 1/40 МиБ, много коротких строк и одна строка: open/index, 10 000 seeks/edits,
  snapshot, Undo/Redo, chunk save и перенос в AvaloniaEdit. Время и allocations
  не смешиваются с процессным peak/RSS/private bytes.
- Append-only retention и coalescing проверяются отдельно после удаления текста
  и освобождения истории. Пулинг без схемы владения не вводится. Read-only arena
  допускается как отдельный footprint/traversal эксперимент, не как готовая
  замена редактируемого дерева.
- MemoryMappedFile проверяется на изменение/ротацию исходного файла и на
  стабилизацию через отдельную неизменяемую копию; mmap не считается snapshot.

Порядок: реализация и дифференциальная корректность → managed smoke (не данные
производительности) → genuine Native AOT → эксклюзивные парные серии и повтор.
Все builds/замеры согласуются с root, чтобы не создавать конкуренцию на CPU.

Риски: одинаковые имена не означают одинаковые реализации; здесь независимые
лабораторные алгоритмы, а не порт production SumTree Zed или Piece Tree VS Code.
Чистые операции дерева не доказывают выигрыш приложения: адаптер может удвоить
хранимый payload. Логическая строка/колонка не заменяет pixels/wrap/tab/bidi.
LSP position encoding здесь не меняется: общий контракт использует UTF-16 units.

## Закреплённые референсы

- Zed [`sum_tree.rs`](https://github.com/zed-industries/zed/blob/e442ac5b7dd64dba7b898dcce325ec5ef79b0d11/crates/sum_tree/src/sum_tree.rs):
  summary/dimension и B-tree являются референсом принципа. Код не копировался;
  текущий TREE_BASE Zed не подменяется выбранным fanout нашего прототипа.
  Конкретный crate `sum_tree` 0.1.0 объявляет Apache-2.0 в
  [`Cargo.toml`](https://github.com/zed-industries/zed/blob/e442ac5b7dd64dba7b898dcce325ec5ef79b0d11/crates/sum_tree/Cargo.toml),
  blob `fc94adc371b78dc4c06d807f31c81bd4ecdc4bf8`; лицензия всего репозитория
  не подменяет метаданные этого crate.
- VS Code [`pieceTreeBase.ts`](https://github.com/microsoft/vscode/blob/cf7a09b1dd5353824ac4f91cb44247f364aaec34/src/vs/editor/common/model/pieceTreeTextBuffer/pieceTreeBase.ts):
  immutable string buffers/pieces и сбалансированное дерево — референс.
  Прототип использует persistent AVL, не объявляется портом red-black дерева.
  [`LICENSE.txt`](https://github.com/microsoft/vscode/blob/cf7a09b1dd5353824ac4f91cb44247f364aaec34/LICENSE.txt):
  MIT, blob `0ac28ee234d232ac0691f39cebf95bf6b2a763a5`.

## Проверка корректности

Managed Release и genuine Native AOT прошли differential verify: 38 121 счётных
проверок, четыре backend × 3 000 случайных Replace с полным Undo/Redo и
сохранёнными snapshots, плюс граничные/Unicode/map/save/adapter сценарии.
На каждом изменении сравнивается весь текст и весь набор агрегатов; для Piece
Tree дополнительно проверяются AVL balance, высоты и суммы всех узлов.

Итоговый Native EXE: PE32+ AMD64, CLR directory RVA = 0, 2 387 456 bytes;
SHA-256 `1E6A4AA01908D03C948D7F889D655DD6BB1C7831719CAD6E3076A10B508EEE3C`.
`publish` действительно выполнил `Generating native code`; просто успешный
managed publish здесь не считается AOT. GC Gen0MaxBudget = 4 194 304 и RegionSize
= 1 048 576 заданы как в приложении.

Функционально подтверждены mmap external write visibility, ротация с сохранением
старого file object, отдельная private copy, запрет несовместимого writer на
снимок, побайтное сохранение, отмена bounded copy, удаление временного файла и
ошибка недоступного места копии. Для стабильной копии источник открыт с
FileShare.Read: активный несовместимый writer приводит к явному отказу. Это
не backend для произвольно меняющегося live log. View явно ограничен длиной
файла: в первой проверке view с size = 0 включил округлённый хвост и нарушил
побайтную проверку сохранения; исправленный случай проходит.

Таблица payload не включает индексы, object headers, историю, исходный input и
адаптер:

| Строка | UTF-16 bytes | UTF-8 bytes |
| --- | ---: | ---: |
| ASCII | 10 | 5 |
| Кириллица | 18 | 18 |
| 漢字中文 | 8 | 12 |
| 🙂🚀 | 8 | 8 |
| e + combining acute | 4 | 3 |

## Протокол и охват измерений

Код зафиксирован в `4c58069` + исправление `f5d98dd`; EXE собран из этого
содержимого. Сам исправляющий commit создан после завершения серий, поэтому
`probeCommit` в manifest остаётся `4c58069`; точные SHA-256 каждого исходника и
EXE включены в raw. После измерений добавлен только скрипт сводки Python.

SDK 11.0.100, Native AOT Windows x64, OS kernel 10.0.22621, 16 logical CPUs.
Тяжёлые процессы других участников остановлены на всю серию. Core выполнялся
14:18:16–14:32:00 UTC 30 ноября 2026. Каждый кандидат сравнивается с собственными
повторно измеренными Rope observations; порядок AB/BA чередуется. Для core,
process и arena выполнены **две отдельные серии по шесть пар**, они не слиты в
одну статистику. Нет p95/p99, GUI claims и порогов CI.

1/40 МиБ — ASCII LF, 128 символов на строку либо одна строка. Хеши обоих входов
каждого размера сохранены в raw; Unicode проверялся функционально, его timings
здесь не измерялись. 256 МиБ+ и многогигабайтные fixtures не создавались.

Принято 2 880 core observations, 576 isolated process observations, 192 arena
observations и 72 descriptive retention rows. Все native процессы завершились
с кодом 0; result/checksum gates проверяли данные за пределами таймера.
Полные результаты:

- [Очищенные observations и manifests](2026-11-30-buffer-architectures.raw.json).
- [Все сводки 1/40 МиБ: время, allocations, GC, память и парные отношения](2026-11-30-buffer-architectures.summary.tsv).
- [Воспроизводимый расчёт сводки](../../tools/Performance/BufferArchitectures/Summarize.py).

В таблицах ниже ratio < 1 означает меньшее значение у кандидата. Все отношения
считаются **внутри пары**, затем берутся median/min/max; это не отношение медиан.
Полные абсолютные median/min/max для обеих сторон и обеих серий есть в TSV.

Core прогрет отдельно. Allocations относятся к текущему потоку; GC columns
считают изменения CollectionCount(0/1/2) только внутри измеренной операции.
Подготовка, forced GC и проверка результата вне таймера. Monolithic core
удерживает warm/reference buffers, его process peak не сравнивается между
кандидатами. Process rows создают свежий процесс; их время не выдаётся за
прогретое core-время. Private bytes — commit процесса, не размер retained graph.
Lifetime peak WS включает построение общего fixture; sampled private/WS снимаются
каждые примерно 2 мс плюс обязательные initial/final samples. Короткий пик между
ними можно пропустить. KeepAlive удерживает буфер и адаптер до окончания sampler.

В process и retention входят общие fixture/runtime/pool caches и input roots,
поэтому абсолютные величины не являются памятью RustText GUI либо только дерева.
Разности и отношения относятся к этому контролируемому процессу. Большой общий
фон может уменьшать относительный эффект; точный размер графа не измерен.

## Архитектурные выводы и границы

- Собственные open/index прототипов на 40 МиБ заметно дешевле TextDocument,
  но open+adapter во всех парах обеих серий медленнее. Для many-lines отношения
  времени Piece 1.326/1.319, UTF-16 Sum 1.378/1.492, UTF-8 1.529/1.493;
  для single-line — 1.354/1.467, 1.612/1.639 и 1.763/1.814 соответственно.
  Одновременное хранение кандидата и host TextDocument увеличивает private bytes.
  Это аргумент оставить текущий редактор и сокращать лишние полные materializations.
- Все три прототипа медленнее в random/local replace10000 на 40 МиБ.
  Snapshots/Undo/Redo работают и используют structural sharing, однако текущий
  AvaloniaEdit тоже умеет immutable snapshots; история и удалённые данные всё
  равно удерживают память. Чистый root snapshot не делает полную историю бесплатной.
  Время Undo/Redo кандидатов — root swaps без host events/DocumentLine updates;
  baseline выполняет настоящий TextDocument Undo/Redo. Это сравнение внутренних
  примитивов, его большой выигрыш не переносится на встроенный редактор без
  отдельной интеграции и обработки уведомлений.
- `seek10000` читает 8 UTF-16 units через общий CopyTo. У baseline используется
  public CreateReader/ReadBlock, создающий reader на каждый запрос. Это не direct
  Rope/GetCharAt путь UI, и его allocations нельзя приписывать самой архитектуре
  Rope. Перед оптимизацией такого чтения нужен отдельный bulk/direct baseline.
- `map10000` включает Locate и OffsetAt. В Piece Tree LF ищется сканированием
  внутри immutable chunks до 4096 chars, поэтому результат существенно хуже
  TextDocument. Production VS Code хранит line starts; этот прототип их не
  реализует и его число не является оценкой production Piece Tree. B-tree тоже
  сканирует лист до 1024 UTF-16 units. Размеры chunk/fanout не подбирались.
- `save-utf8` — encoding/chunk transfer в Stream.Null, не disk save, atomic
  replace или восстановление EOL. Прямая запись UTF-8 leaves убирает encoding,
  но не решает стоимость host adapter. Тесты сохранения сравнивают точные bytes
  валидного Unicode. EOL metadata, invalid-UTF16 save policy, syntax/layout,
  rendering, фоновые задачи и доступность окна в эти timings не входят.
- UTF-8 payload полезен для ASCII и не даёт универсального выигрыша Unicode.
  Публичные координаты прототипа остаются UTF-16; границы внутри пары допускаются
  при чтении, но UTF-8 Replace их отвергает. Для будущего LSP нужна явная
  согласованная position encoding и отдельное преобразование, а не замена units
  байтами. Pixel/wrap/tab/bidi по-прежнему требуют layout/shaping.
- `payload-counter` имеет разные определения: Rope = current Length×2,
  Sum = current leaf payload, Piece = все owned append buffers. Это **не**
  общий объём history-kept ownership. Retention ниже — только whole-process
  GC-live после полной GC, два независимых запуска, без парных performance ratios
  и без доказательства отсутствия native leak. Repeated/unique control показывает
  эффект sharing: UTF-16 Sum и Rope могут удерживать одну повторяемую строку,
  UTF-8 и Piece создают собственный payload каждой вставки.
- После ClearHistory Piece всё ещё владеет 5000 удалёнными вставками: payload
  counter на 40 МиБ = 94 126 080 bytes против 83 886 080 после compaction.
  Whole-GC-live уменьшается примерно на 9.88 МиБ при compaction. Coalescing
  возвращает число исходных pieces, но не освобождает append ownership.
  Отдельные snapshots остаются валидными и могут удерживать старые roots.
- Array arena — read-only flat UTF-16 payload и struct entries; опыт point edit
  копирует массивы целиком, а не реализует persistent arena. На 40 МиБ десять
  таких правок выделяют 863 328 720 bytes против 173 680 у managed B-tree;
  практического основания для такой COW схемы нет. Map ratios меняют направление
  между сериями/формами; устойчивый выигрыш traversal не установлен. Array payload
  86 507 536 bytes не включает headers/GC, не равен total graph footprint.
  Пулинг shared nodes отклонён до схемы владения/поколений/снимков; временные
  ArrayPool buffers в адаптере и save не разделяются со snapshots.
- Mmap не принят как immutable live backend: обычная внешняя запись видна,
  после rotation старый view относится к старому file object. Частная копия
  требует disk space, доступной временной папки, bounded cancellation и полного
  копирования; показанная FileShare.Read policy отказывает при обычном active
  writer. Она не доказывает atomic snapshot против pre-existing writable mappings
  или нестандартных writers. Пустые файлы, truncation живых mapped pages и полный
  production lifecycle требуют отдельного дизайна; опасное truncation не запускалось.

## План возможного продолжения

Текущий data/session/file-format contract и лимит 50 МиБ сохраняются. Ближайшее
обоснованное направление — snapshot/range APIs и устранение полных копий в
конкретных потребителях существующего Rope с отдельными профилями и тестами.
Для нового ядра сначала нужны line-start index и пригодный прямой host adapter,
политика transient surrogate units, история/compaction с активными snapshots,
ошибки/отмена/ротация и проверка EOL/сессий. Только после end-to-end измерения
готовности документа/окна и памяти можно обсуждать staged migration с fallback
на прежний backend. Здесь миграция не начата и выигрыша UI не заявлено.

## Воспроизведение

Из корня worktree; использовать новый output directory. Restore выполняется с
Release/PublishAot, иначе `--no-restore publish` может дать managed publish без
Native AOT targets. Offline NuGet.Config должен перечислять только доступные
источники/кэш; обычная машина может использовать стандартный restore.

```powershell
dotnet restore tools/Performance/BufferArchitectures/BufferArchitectures.csproj -r win-x64 -p:Configuration=Release -p:PublishAot=true -p:SelfContained=true
dotnet publish tools/Performance/BufferArchitectures/BufferArchitectures.csproj -c Release -r win-x64 --no-restore -p:PublishAot=true -p:SelfContained=true -p:UsedAvaloniaProducts= -o target/buffers/native
& target/buffers/native/RustText.Tests.exe verify target/buffers/verify-new
foreach ($mode in 'core','process','arena','retention') {
    & tools/Performance/BufferArchitectures/Run.ps1 -Executable target/buffers/native/RustText.Tests.exe -OutputDirectory "target/buffers/new-$mode" -Mode $mode -Sizes '1,40' -Pairs 6 -Repeats 2
}
python tools/Performance/BufferArchitectures/Summarize.py docs/performance-runs/2026-11-30-buffer-architectures.raw.json
```

Runner проверяет PE32+ AMD64/отсутствие CLR directory, сохраняет source/EXE hashes,
порядок пар и status. Никакие production files или пользовательские профили
не используются. Успешный verify закрывает/удаляет свои синтетические mmap files;
артефакты ранних неуспешных проб, build и raw logs остались в target до общей
разрешённой уборки рабочей задачи. Пересчёт опубликованной TSV из raw JSON
проверен побайтно: SHA-256
`139D175160CB3FB07E1E7A1E055722468EFAFC3A7E677D7CB053F011A2073B25`.

## Таблицы измерений

### 40 МиБ, lines: отношения времени candidate / Rope

Каждая ячейка: серия 1; серия 2, median [min; max] парных отношений.

| Операция | UTF-16 SumTree | UTF-16 Piece Tree | UTF-8 SumTree |
| --- | ---: | ---: | ---: |
| open-index | 0.27 [0.20; 0.29]; 0.27 [0.22; 0.29] | 0.24 [0.21; 0.25]; 0.23 [0.21; 0.28] | 0.38 [0.35; 0.42]; 0.37 [0.33; 0.39] |
| seek10000 | 0.13 [0.10; 0.15]; 0.14 [0.12; 0.17] | 0.16 [0.15; 0.26]; 0.15 [0.13; 0.19] | 0.21 [0.16; 0.31]; 0.25 [0.18; 0.31] |
| map10000 | 2.62 [2.22; 2.88]; 2.74 [2.23; 3.08] | 89.57 [72.33; 100.23]; 87.21 [70.82; 118.40] | 2.56 [2.24; 2.85]; 2.95 [1.87; 3.35] |
| replace10000 | 1.63 [1.39; 1.93]; 1.72 [1.61; 2.14] | 1.80 [1.68; 2.06]; 1.86 [1.57; 2.06] | 1.56 [1.40; 1.62]; 1.55 [1.38; 1.63] |
| local10000 | 4.02 [3.36; 4.93]; 4.11 [3.03; 7.58] | 2.27 [2.18; 2.44]; 2.17 [2.07; 2.20] | 4.15 [3.37; 4.84]; 4.11 [2.98; 4.29] |
| insert-delete10000 | 2.07 [1.97; 2.41]; 2.14 [1.83; 2.46] | 2.17 [1.77; 3.50]; 2.30 [1.99; 2.81] | 2.01 [1.94; 2.14]; 1.95 [1.63; 2.16] |
| snapshots1000 | 0.00191247 [0.00127597; 0.00260524]; 0.00154452 [0.00123849; 0.00168209] | 0.00153147 [0.00130709; 0.00196388]; 0.00164447 [0.00145985; 0.00216022] | 0.00152634 [0.00108337; 0.00256124]; 0.00159789 [0.00136191; 0.00229933] |
| undo-redo1000 | 0.00717777 [0.00405848; 0.00967356]; 0.00525787 [0.00418584; 0.00582747] | 0.00684261 [0.00539068; 0.02]; 0.00686023 [0.00628115; 0.02] | 0.00615198 [0.0046883; 0.01]; 0.00500291 [0.0042427; 0.00837281] |
| save-utf8 | 0.27 [0.26; 0.29]; 0.28 [0.24; 0.33] | 0.26 [0.20; 0.48]; 0.24 [0.18; 0.51] | 0.14 [0.10; 0.15]; 0.13 [0.11; 0.15] |
| open-and-adapt | 1.38 [1.30; 1.53]; 1.49 [1.35; 1.56] | 1.33 [1.22; 1.61]; 1.32 [1.15; 1.45] | 1.53 [1.44; 1.77]; 1.49 [1.25; 1.55] |

### 40 МиБ, single: отношения времени candidate / Rope

Каждая ячейка: серия 1; серия 2, median [min; max] парных отношений.

| Операция | UTF-16 SumTree | UTF-16 Piece Tree | UTF-8 SumTree |
| --- | ---: | ---: | ---: |
| open-index | 0.42 [0.38; 0.53]; 0.42 [0.39; 0.49] | 0.35 [0.33; 0.38]; 0.35 [0.31; 0.40] | 0.55 [0.30; 0.60]; 0.55 [0.39; 0.61] |
| seek10000 | 0.12 [0.11; 0.17]; 0.16 [0.13; 0.20] | 0.14 [0.08; 0.15]; 0.16 [0.11; 0.19] | 0.22 [0.18; 0.26]; 0.22 [0.13; 0.38] |
| map10000 | 43.21 [28.05; 48.85]; 46.24 [29.88; 50.24] | 594.72 [469.76; 631.13]; 610.49 [371.55; 670.49] | 42.62 [33.35; 49.77]; 45.23 [32.51; 49.53] |
| replace10000 | 1.87 [1.68; 2.39]; 2.03 [1.54; 2.12] | 2.22 [2.03; 2.37]; 2.14 [2.01; 2.70] | 1.78 [1.71; 1.92]; 1.84 [1.77; 2.01] |
| local10000 | 3.74 [3.12; 3.99]; 3.95 [3.23; 5.11] | 2.38 [2.14; 2.80]; 2.22 [1.87; 2.63] | 3.93 [3.48; 4.50]; 4.30 [4.05; 4.90] |
| insert-delete10000 | 2.59 [1.84; 3.01]; 2.85 [2.23; 4.33] | 2.81 [1.97; 3.46]; 2.75 [2.52; 3.53] | 2.47 [2.15; 2.92]; 2.40 [1.97; 2.64] |
| snapshots1000 | 0.0013532 [0.000844651; 0.00159806]; 0.00159558 [0.00123424; 0.00261043] | 0.00166306 [0.00133686; 0.00313693]; 0.00216134 [0.00169012; 0.00242938] | 0.00149562 [0.00135893; 0.00165776]; 0.00170608 [0.0013523; 0.00212647] |
| undo-redo1000 | 0.00820485 [0.00793072; 0.01]; 0.00750137 [0.00432068; 0.01] | 0.00998705 [0.00723892; 0.01]; 0.01 [0.00959965; 0.02] | 0.00858804 [0.00776943; 0.00979856]; 0.00731272 [0.00570355; 0.00914086] |
| save-utf8 | 0.30 [0.26; 0.43]; 0.31 [0.24; 0.35] | 0.25 [0.21; 0.31]; 0.27 [0.21; 0.35] | 0.14 [0.11; 0.15]; 0.12 [0.12; 0.15] |
| open-and-adapt | 1.61 [1.54; 1.95]; 1.64 [1.32; 1.91] | 1.35 [1.03; 1.54]; 1.47 [1.30; 1.69] | 1.76 [1.56; 1.98]; 1.81 [1.63; 1.94] |

### Открытие с адаптером, абсолютное время (40 МиБ)

| Форма | Вариант | Серия | Rope, мс median [min; max] | Candidate, мс median [min; max] |
| --- | --- | ---: | ---: | ---: |
| lines | sum | 1 | 164.81 [159.85; 179.29] | 229.10 [214.35; 255.66] |
| lines | sum | 2 | 168.21 [163.30; 175.83] | 251.90 [229.14; 264.78] |
| lines | piece | 1 | 173.62 [163.16; 189.14] | 234.21 [217.09; 277.74] |
| lines | piece | 2 | 160.23 [158.71; 194.00] | 217.92 [208.69; 230.80] |
| lines | utf8 | 1 | 168.92 [162.64; 172.74] | 258.14 [246.69; 287.07] |
| lines | utf8 | 2 | 166.62 [161.39; 198.14] | 250.87 [242.87; 261.57] |
| single | sum | 1 | 115.09 [109.98; 117.59] | 186.16 [172.56; 228.77] |
| single | sum | 2 | 113.22 [108.90; 134.79] | 187.78 [171.59; 209.24] |
| single | piece | 1 | 123.02 [115.23; 150.99] | 164.63 [156.12; 181.85] |
| single | piece | 2 | 118.21 [111.99; 133.19] | 174.08 [159.29; 189.00] |
| single | utf8 | 1 | 108.81 [105.36; 162.66] | 196.86 [185.14; 254.09] |
| single | utf8 | 2 | 113.35 [107.77; 124.24] | 204.10 [202.65; 214.10] |

### Процесс с адаптером (40 МиБ)

Значения — median private / lifetime peak working set, МиБ. Отношения — private bytes внутри пар.

| Форма | Вариант | Серия | Rope private / peak WS | Candidate private / peak WS | Private ratio median [min; max] |
| --- | --- | ---: | ---: | ---: | ---: |
| lines | sum | 1 | 482.7 / 434.9 | 569.6 / 521.3 | 1.18 [1.18; 1.18] |
| lines | sum | 2 | 482.8 / 435.1 | 570.7 / 521.9 | 1.18 [1.18; 1.18] |
| lines | piece | 1 | 479.8 / 432.1 | 564.5 / 516.3 | 1.18 [1.17; 1.18] |
| lines | piece | 2 | 482.6 / 434.8 | 564.7 / 516.4 | 1.17 [1.17; 1.18] |
| lines | utf8 | 1 | 482.8 / 435.1 | 530.7 / 483.1 | 1.10 [1.10; 1.11] |
| lines | utf8 | 2 | 482.8 / 435.1 | 530.7 / 483.1 | 1.10 [1.10; 1.11] |
| single | sum | 1 | 197.9 / 201.2 | 282.7 / 287.1 | 1.43 [1.42; 1.44] |
| single | sum | 2 | 197.4 / 200.7 | 282.4 / 286.7 | 1.44 [1.42; 1.44] |
| single | piece | 1 | 198.3 / 201.6 | 279.8 / 283.0 | 1.41 [1.39; 1.43] |
| single | piece | 2 | 198.2 / 201.6 | 278.9 / 282.7 | 1.41 [1.40; 1.42] |
| single | utf8 | 1 | 197.9 / 201.2 | 253.1 / 257.1 | 1.28 [1.27; 1.29] |
| single | utf8 | 2 | 198.2 / 201.6 | 251.1 / 255.6 | 1.27 [1.26; 1.28] |

### Retention: описательное владение (40 МиБ)

Whole-process GC live после полной GC, МиБ; в каждой ячейке два независимых запуска. Это не парные performance ratios.

| Вставки | Вариант | History kept | History cleared | Compacted |
| --- | --- | ---: | ---: | ---: |
| repeated | rope | 385.629 / 385.629 | 372.305 / 372.305 | — |
| repeated | sum | 352.049 / 352.049 | 343.847 / 343.847 | — |
| repeated | piece | 369.566 / 369.558 | 347.976 / 347.976 | 338.100 / 338.100 |
| repeated | utf8 | 317.044 / 317.044 | 303.847 / 303.847 | — |
| unique | rope | 395.507 / 395.507 | 372.305 / 372.305 | — |
| unique | sum | 361.927 / 361.927 | 343.847 / 343.847 | — |
| unique | piece | 369.566 / 369.566 | 347.976 / 347.976 | 338.100 / 338.100 |
| unique | utf8 | 317.044 / 317.044 | 303.847 / 303.847 | — |

### Struct/array arena (40 МиБ)

| Форма | Операция | Серия | Managed nodes, мс median [min; max] | Array, мс median [min; max] | Парное отношение median [min; max] |
| --- | --- | ---: | ---: | ---: | ---: |
| lines | map10000 | 1 | 9.52 [8.97; 10.43] | 9.10 [8.54; 11.82] | 0.97 [0.82; 1.28] |
| lines | map10000 | 2 | 9.73 [9.10; 10.27] | 9.16 [8.75; 10.11] | 0.93 [0.86; 1.05] |
| lines | copy-edit10 | 1 | 0.09 [0.08; 0.12] | 96.08 [84.18; 117.62] | 1054.57 [753.30; 1344.72] |
| lines | copy-edit10 | 2 | 0.09 [0.08; 0.10] | 88.95 [81.69; 107.89] | 1025.54 [922.00; 1247.29] |
| single | map10000 | 1 | 9.02 [8.85; 9.94] | 10.42 [9.74; 12.10] | 1.12 [1.03; 1.37] |
| single | map10000 | 2 | 9.61 [8.64; 11.13] | 8.85 [8.56; 12.27] | 0.93 [0.79; 1.28] |
| single | copy-edit10 | 1 | 0.08 [0.08; 0.12] | 86.33 [83.26; 120.35] | 1041.91 [956.25; 1419.23] |
| single | copy-edit10 | 2 | 0.09 [0.08; 0.12] | 85.22 [82.12; 104.87] | 976.12 [847.10; 1213.41] |
