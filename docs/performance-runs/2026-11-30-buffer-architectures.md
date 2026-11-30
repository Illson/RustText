# #160 — сравнение буферов, рабочие критерии

Продолжение PR #165, база приложения `99cf1dd`, зависимости стенда
`6c304f3a10b5ee5bd6f157b92b97f970a57030b9`. Изменений приложения и пользовательских
форматов нет. Эксперименты работают только с синтетическими данными.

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

Native EXE: PE32+ AMD64, CLR directory RVA = 0, 2 386 432 bytes;
SHA-256 `D78DF0B26B4FDFEB9DDC5852E581C6003884D675AB6AEF323A08613423C15C4E`.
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

Это проверки семантики, не данные производительности. Команды, сырые
наблюдения и окончательное adopt/reject будут добавлены после выделенного
эксклюзивного прогона.
