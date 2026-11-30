# Матрица гипотез #143, #153–#164

База приложения `99cf1dd`, исследовательский PR #165. Статусы относятся
к доказательствам эксперимента, а не к готовности производственного изменения.
Непроверенные критерии не закрываются чтением кода или успешным publish.

## Подпункты #153

| Пункт | Проверяемая гипотеза и установленная граница | Доказательство | Что остаётся |
| --- | --- | --- | --- |
| 1 | TextRunCache: повторная раскладка и безопасная инвалидация | [Shaping/wrap](2026-11-30-shaping-wrap.md): настоящий ShapeText counter, pixel/geometry differential; InvalidateFrom(editOffset) оставляет stale paragraph с ключом0 | Финальная серия A/B; общий cache eviction/retention и оконная latency |
| 2 | Кэшировать и агрегировать миникарту | [План и pixel-контракт](2026-11-30-minimap-renderer-plan.md): replay40/40 exact; bitmap/coverage имеют отклонения | Финальные время/allocations; GPU и первый кадр после invalidation |
| 3 | Снизить стоимость объектов/буферов и retained caches | [Архитектуры](2026-11-30-buffer-architectures.md), [I/O](2026-11-30-optimization-search-fuzzy-io.md): snapshots, ownership, UTF-8, arena/COW, allocation accounting | Финальная матрица дерева/arena; полный LOH/native heap профиль приложения |
| 4 | Локальная инвалидация и отмена устаревшей работы | [186 Native AOT процессов](2026-11-30-app-multicaret.md): grouped1000 changes дают один TextChanged/revision/JSON/fold/search; burst500 сводится к одному core run | GPU input-to-paint, полный набор IME/фоновых races и независимая проверка содержимого опубликованного search/folding |
| 5 | Длинная логическая строка требует отдельного алгоритма | [Shaping/wrap](2026-11-30-shaping-wrap.md): scroll reuse; resize/edit обрабатывают весь paragraph | Native AOT серии1/8МиБ, продуктовые пороги/поиск у конца строки и режим просмотра |
| 6 | Виртуализировать списки и отделить модель вкладки | [Приложение](2026-11-30-app-multicaret.md):100 tabs дают1editor+99deferred; restore1/20/100 около43/54/99мс, history8rows/page, search preview100 | Это baseline существующих ограничений, не сравнение нового списка;100k будущего explorer/recycling не измерены |
| 7 | Frame callback/composition вместо таймера каретки | [Приложение](2026-11-30-app-multicaret.md): постоянный idle60Hz цикл не воспроизвёлся; focus loss0ticks, detach освобождает timer | Альтернативный scheduler и длинные физические60/120/240Hz frame series; доступный desktop144Hz не заменяет эти данные |
| 8 | Типизированные Native AOT пути вместо реальной reflection | [Приложение](2026-11-30-app-multicaret.md): bindings/serializer уже typed/source generated, опубликованный EXE исполняет профиль/темы/сеансы | Горячая прикладная reflection не найдена; универсальный cache не обоснован, blanket roots не добавлялись |
| 9 | Ограниченный собственный renderer/Skia | [Renderer](2026-11-30-minimap-renderer-plan.md): read-only ASCII/Unicode6/6 pixel exact; wrapped scroll rejected; Avalonia уже кэширует SKTextBlob | Финальные CPU submit timings, GPU/VRAM/device loss, editable contracts |

## Отдельные issues

| Issue | Измерено / проверено | Решение и существенный остаток |
| --- | --- | --- |
| #154 I/O | [Две серииB](2026-11-30-optimization-search-fuzzy-io.md):1134 checks,144 child samples, все кодировки/EOL, finite reads/cancel/staging, time/managed/WS/private | Память ниже; save8/40 быстрее, open1 медленнее. Прототип требует quota/rollback/concurrent-save/revision/draft проверок перед внедрением |
| #155 snapshot Find/F3 | [1019 checks, две серии](2026-11-30-optimization-search-fuzzy-io.md): literal/overlap/EOF/longpattern/fallback/version/cancel, cold/full/warm navigation | Копии ниже; dense full/forward F3 не ускорены. UI publication/preview/version controller не подключён |
| #156 SIMD/SearchValues | [Большие блоки](2026-11-30-optimization-simd.md), [2062 boundary checks и short](2026-11-30-optimization-search-fuzzy-io.md) | AVX2 полезен на больших блоках, короткие хуже; SearchValues dense хуже. Portable dispatch и end-to-end decoding/levels ещё нужны |
| #157 multicaret | [PR166](https://github.com/Illson/RustText/pull/166) ordered fast path; [две серии полных команд](2026-11-30-app-multicaret.md),960 observations | При10k меньше allocations, общий latency выигрыш неоднороден; следующий CPU update ещё12–18мс. Visible input/frame не измерен |
| #158 incremental wrap | [API, counters, differential](2026-11-30-shaping-wrap.md) | Безопасное переиспользование tail ограничено публичным lifecycle API; локальная конвергенция не равна полной incremental работе |
| #159 Tree-sitter | [300 random edits×2, Native AOT CST](2026-11-30-optimization-io-tree.md), [нынешний JSON на том же входе](2026-11-30-optimization-search-fuzzy-io.md) | Full CST дорог и принимает комментарии иначе; default reject. Reuse timer исключает O(N) EditFor/PointAt и CopyTree/Edit; viewport/folding/diagnostic UI, большие edits/одна длинная строка и поставка ещё не готовы |
| #160 SumTree/PieceTree/UTF-8/mmap | [38 121 checks и настоящие balanced prototypes](2026-11-30-buffer-architectures.md) | Семантика/ownership проверены, performance series ожидается. UTF-8 не сохраняет произвольные transient UTF-16 units; живой mmap не immutable snapshot |
| #161 renderer/atlas | [Pixel-контракт и pinned cache audit](2026-11-30-minimap-renderer-plan.md), связанный #158 | Повторный atlas не обоснован отсутствием cache. CPU rendering/submit ещё измеряются; физический GPU bottleneck/presentation не установлен |
| #162 directory search | [Стенд](../../tools/Performance/DirectorySearch/README.md): real rg15.1.0 oracle, Native AOT38 functional checks,1000/100000/large corpora | End-to-end pipeline включает rg traversal; это не независимый C# ignore engine. Финальные2×6 пар и cancel ожидаются; UI/snapshot/поставка/UX открыты |
| #163 Nucleo fuzzy | [Реальный Rust ABI, top20 и quality rows](2026-11-30-optimization-search-fuzzy-io.md),10k/100k preprocessing/scoring/memory, native retained0 | Heap даёт умеренный выигрыш; greedy C# имеет иной ranking. Provider versions, быстрый ввод/rename/закрытие/UI и горячая клавиша не включены |
| #164 startup readiness | [Две серии,120/120 strict gates](2026-11-30-startup-readiness.md): valid native22–23мс, Avalonia до App XAML313–345мс; text40 decode/model/attach раздельно | Diagnostic model+rastermarker не exact edited glyphs/physical presentation. Cold RustText cache не cold OS cache; новый production candidate не измерялся |
| #143 сравнение с Sublime | Общая декомпозиция, подтверждённые локальные улучшения и отказы | Актуальное сопоставимое Sublime readiness/search/scroll/input/memory не измерено. WM_NULL и статистический шум не закрывают цель |

Все issues остаются открытыми. Для новой функции, форматов/контрактов и поставки
нужен отдельный конкретный выбор после исследования; этот PR не меняет их.
