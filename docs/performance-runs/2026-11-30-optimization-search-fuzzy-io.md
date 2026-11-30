# Snapshot/F3, Nucleo, короткий SIMD и повтор I/O

Продолжение PR #165, база RustText 2.8.6 `99cf1dd`. Это лабораторные ядра;
производственные файловые операции, поиск и интерфейс приложения не менялись.

## Метод

Два независимых процесса на режим, внутри каждого шесть пар AB/BA. Для I/O
каждое наблюдение — отдельный процесс, две серии по 72 процесса. Windows x64,
.NET 11 Release Native AOT. Проверяется PE AMD64 без CLR header; feature switch
DynamicCode=False сам по себе недостаточен для такого доказательства.
Серии запускаются последовательно после остановки сборок и тестов всех агентов.
Исходник и EXE закрепляются SHA-256; тайминги подготовительных smoke исключены.

Аллокации search/fuzzy/JSON/SIMD — managed bytes текущего потока. I/O учитывает
общие managed bytes процесса, peak working set и private bytes после операции.
Peak working set включает подготовку входа; private bytes не является peak
private bytes. Результат сохранения проверяется по всей длине и SHA-256.

## Поиск по immutable snapshot

1019 differential-сценариев против действующего TextOperations.FindNext:
случайные UTF-16 code units, F3/Shift+F3 до и после построения индекса, EOF/wrap,
перекрывающиеся шаблоны, длина шаблона до 70 000, блоки 8/16/31/32768,
regex/lookbehind/backreference/zero-length, whole-word/ignore-case fallback,
разные revisions, отмена посреди прохода и повтор после неё.

Быстрый literal-путь читает bounded окна через snapshot.CreateReader. Полный
индекс ограничен 16 384 offsets; при переполнении используются sparse checkpoints
примерно на 64 Ки UTF-16 и ограниченное сканирование. Для подходящих литералов
обратный поиск использует reverse windows. UTF-16 offsets и правила non-overlap
обратного поиска сверяются с прежним алгоритмом. Regex/whole-word/ignore-case
используют прежний matcher с одной кэшированной строкой; произвольный regex
не разрезается фиксированным overlap.

Время полного прохода включает новую ревизию с материализацией editor.Text
у baseline; тёплая навигация baseline использует уже готовую строку. Подготовка
ревизии и прогрев находятся вне таймера. Индекс кандидата строится до тёплой
серии100 F3/Shift+F3; его стоимость показана отдельным полным проходом.

Публикация частичных результатов в UI, ограничение previews, реальная пауза
оконного UI и замена старого запроса этим ядром не реализованы. Проверки
совместимости matcher не означают добавления отмены внутрь одного regex вызова.

## Nucleo: качество отдельно от top-K

Реальный nucleo-matcher0.3.1, commit8c16d47, MPL-2.0, Rust C ABI и LibraryImport.
Upstream25 unit tests и9 doctests прошли. Cargo.lock закрепляет транзитивные
crate-архивы; версии/лицензия и Git blob hashes исходников в NativeSources.json.
Режимы: Config::DEFAULT.match_paths(), Smart case, Smart normalization, Fuzzy.

На12 эталонных Windows-путях проверены CamelCase/snake_case, basename/directory,
кириллица, emoji/ZWJ и combining marks. Raw содержит scores, порядок stable IDs
и перевод grapheme indices в UTF-16 ranges через StringInfo. Полный sort и heap
top20 имеют строго одинаковый порядок/score; индексы подсветки вычисляются
только для выбранных строк. Независимый небольшой C# greedy matcher даёт другую
семантику ранжирования: его throughput не выдаётся за сравнение равных алгоритмов.

На10k/100k имён отдельно показаны preprocessing, полный sort и top-K для нового,
уточнённого и отсутствующего запроса. Измеряется тёплый scoring с готовыми именами
и scratch. Счётчик Rust allocator — requested bytes/allocations, не RSS/native
heap overhead. После освобождения всех индексов live requested bytes равен0.
Проверена предварительная отмена; полноценный provider versions/rename/закрытие,
замещение быстрого ввода и UI latency ещё не реализованы. UX/горячая клавиша
продукта не выбирались. #163 остаётся открытой.

## I/O: второй прототип

Первый [I/O прототип](2026-11-30-optimization-io-tree.md) сокращал память,
но проигрывал по времени. Во втором scalar per-char нормализация заменена
существующим span.IndexOfAny подходом, добавлен fast path прямого Encoder.Convert
для LF без CR и карты EOL. Чтение ограничено исходным размером; рост не затягивает
первый проход. Повторная проверка полного stamp/hash сохраняется.

1134 проверки: пять кодировок, BOM/EOL/CRLF и multi-byte на границах буферов,
ошибочная кодировка/NUL, short reads, partial write, отмена до/во время чтения,
конфликт одинакового размера/времени, bounded рост файла, очистка staging.
Private/save locks и PublishReplacement остаются действующими примитивами.

Взаимное чтение кода до финальной серии выявило три ошибки прототипа:
повторное чтение длины между capture и decoder, verify до растущего EOF,
отсутствие проверки отмены после flush перед публикацией нового файла.
Исправлены initial-length cap, metadata checks до/после bounded hash и token
checks перед publish. Новые регрессии детерминированно воспроизводят эти окна.
Ранние1131-check результаты не относятся к окончательному EXE.

Сравнительные фикстуры — ASCII UTF-8 uniformLF, warm OS cache после создания
и хеширования. CandidateDecoded возвращает Rope/encoding/EOL array/stamp,
baseline дополнительно формирует EditorFileFormat (и ImmutableList для mixed).
Для mixedEOL эквивалентный output-контракт ещё не выровнен; результаты uniformLF
нельзя на него переносить. SHA в измерениях — всего файла на диске плюс длина
декодированного текста; decoded text/map/stamp сверяются в функциональной серии,
но не полным отдельным digest каждого измеренного decoded объекта.

Отдельно остаются полноценный quota/full-disk, все гонки rollback/replacement,
конкурентные сохранения и UI-ревизия во время сохранения, draft restore,
retained/LOH и peak private bytes. Этот лабораторный код не разрешён к замене
production I/O на основании одних микрозамеров; #154 остаётся открытой.

## SIMD и контроль JSON

2062 differential-проверки размеров0..512, random/denseCRLF/previousCR,
UTF-8 с кириллицей/emoji, блоки1/15/16/17/31/32/33/64/65536 и отмена прохода.
Короткие размеры используют SSE2 fallback; hardware EXE включает AVX2 для
больших блоков. Portable runtime dispatch в поставке этим не реализован:
IlcInstructionSet=native является только аппаратным экспериментом.

JsonFoldRanges/ValidateJson измеряются на тех же ASCII JSON1/10/40МиБ и той же
правке цифры у EOF, что [Tree-sitter](2026-11-30-optimization-io-tree.md).
SHA-256 входов закреплены в raw. Это действующие специализированные алгоритмы,
а не полный CST; время incremental reuse нельзя сравнивать с ними как равную
работу. При дорогом CST более узкий вариант — versioned lexer checkpoints
с состоянием string/escape и повторной токенизацией до совпадения старого
состояния/токенов; folding/диагностика нуждаются в отдельных агрегатах. Такой
lexer не введён и его ускорение не заявляется. #159 остаётся открытой.
