# Матрица гипотез #143, #153–#164

База приложения `99cf1dd`, исследовательский PR #165. Для каждой гипотезы
указаны наблюдения, решение и незакрытые критерии. Успешный publish, headless
или CPU Render не заменяют проверку готового оконного кадра.

## Подпункты #153

| Пункт | Проверенная гипотеза и результат | Решение / остаток |
| --- | --- | --- |
| 1 | [TextRunCache](2026-11-30-shaping-wrap.md): 48/48 пар повторного wrap быстрее, C/B median 0, 33–0, 41; настоящий шейпер 1→0. Scroll внутри одной VisualLine уже переиспользует layout | Узкий cache перспективен; нужны владелец, budget, upstream API и DPI/IME. InvalidateFrom(editOffset) с paragraph key 0 даёт stale layout |
| 2 | [Миникарта](2026-11-30-minimap-renderer.md): exact replay warm быстрее примерно на 20–22%, cold выигрыш не подтверждён; bitmap/geometry имеют pixel differences | Сохранить renderer. Для replay нужны first-after-resize, DPI/eviction/retained проверки; bitmap под строгим pixel-контрактом отвергнут |
| 3 | [Буферы/arena/retention](2026-11-30-buffer-architectures.md) и [I/O](2026-11-30-optimization-search-fuzzy-io.md): стоимость копий подтверждена; полный host adapter увеличивает время/память; full-array COW дорог | Оставить AvaloniaEdit, улучшать snapshot/range потребителей. Whole-GC-live не равен точному retained graph; полный LOH/native heap профиль приложения открыт |
| 4 | [Реальное приложение](2026-11-30-app-multicaret.md): grouped 1000 edits дают один TextChanged/revision/JSON/fold/search; burst 500 сводится к одному core run | K полных прикладных анализов не воспроизвелись. GPU input-to-paint, IME/races и независимая сверка опубликованных search/folding ranges остаются |
| 5 | [Длинная строка](2026-11-30-shaping-wrap.md): 1/8 МиБ stress требует полного shaping на edit/resize; 8 МиБ layout около 4 с, scroll reuse около 30 мс | Это компонентный stress выше продуктового guard64 Ки, не обычное открытие такого файла. Product mode/поиск конца/прочие viewport сценарии отдельно |
| 6 | [Списки/вкладки](2026-11-30-app-multicaret.md): restore 1/20/100 около 43/54/99 мс; один editor+0/19/99 deferred, history 8 rows/page, search preview 100 | Существующая lazy loading/pagination подтверждена; synthetic100k ListBox не представляет эти поверхности. Будущий explorer/recycling не проверен |
| 7 | [Каретка](2026-11-30-app-multicaret.md): постоянный idle60Hz цикл не воспроизвёлся; focus loss 0 ticks, detach освобождает timer | Альтернативный scheduler и длинные physical60/120/240Hz серии не проверены; доступный 144Hz desktop не заменяет их |
| 8 | [Native AOT пути](2026-11-30-app-multicaret.md): bindings/serializer уже typed/source generated, обычные profile/theme/session пути проходят | Горячая прикладная reflection не найдена; универсальный cache не обоснован, blanket roots не добавлены |
| 9 | [Read-only renderer](2026-11-30-minimap-renderer.md): ASCII/Unicode 6/6 pixel exact, устойчивый submit выигрыш не доказан; wrapped scroll rejected | Миграция renderer не обоснована. Editable contracts, GPU/VRAM/device loss и physical presentation открыты |

## Отдельные issues

| Issue | Измерено / проверено | Решение и существенный остаток |
| --- | --- | --- |
| #154 I/O | [1134 checks, две серииB](2026-11-30-optimization-search-fuzzy-io.md), 144 child samples: кодировки/EOL, finite read/hash, cancellation/staging, time/managed/WS/private | Память ниже; save 8/40 быстрее, open 1 медленнее. Quota/rollback/concurrent-save/revision/draft и единый mixed-EOL output-контракт до внедрения |
| #155 snapshot Find/F3 | [1019 checks и две серии](2026-11-30-optimization-search-fuzzy-io.md): overlap/EOF/long pattern/fallback/version/cancel, cold/full/warm navigation | Копии ниже; dense full/forward F3 не ускорены. UI/preview/latest-query controller не подключён, mid-operation fallback cancel не доказан |
| #156 SIMD/SearchValues | [Большие блоки](2026-11-30-optimization-simd.md), [2062 boundary checks и short](2026-11-30-optimization-search-fuzzy-io.md) | AVX2 полезен на 4096/4 МиБ, короткие хуже; SearchValues dense хуже. Portable dispatch и end-to-end decoding/levels ещё нужны |
| #157 multicaret | [PR166](https://github.com/Illson/RustText/pull/166) ordered fast path; [две серии полных команд](2026-11-30-app-multicaret.md), 960 observations / 480 пар | При 10k меньше allocations, общий latency выигрыш неоднороден; следующий CPU update ещё 12–18 мс. Visible input/frame не измерен |
| #158 incremental wrap | [API, real counters, differential и 48 plain пар](2026-11-30-shaping-wrap.md) | Наивные cache/старый linebreak отвергнуты. Три ASCII convergence случая не устраняют полный suffix shaping/disposal; нужны context/ownership API |
| #159 Tree-sitter | [300 random edits×2, Native AOT CST](2026-11-30-optimization-io-tree.md), [текущий JSON на том же входе](2026-11-30-optimization-search-fuzzy-io.md) | Default CST reject: дорого и иная семантика комментариев. Reuse timer исключает O(N) EditFor/PointAt и CopyTree/Edit; viewport/folding/diagnostic UI/большие edits/поставка открыты |
| #160 SumTree/PieceTree/UTF-8/mmap | [38121 checks, 2880 core/576 process/192 arena observations](2026-11-30-buffer-architectures.md), repeated/unique retention | Оставить AvaloniaEdit: open+adapter хуже во всех парах; UTF-8 не сохраняет произвольные transient UTF-16 units, live mmap не snapshot. Прототипы не объявлены production Zed/VS Code |
| #161 renderer/atlas | [336 observations, pixel-контракт, cache audit](2026-11-30-minimap-renderer.md), связанный #158 | Exact replay перспективен только для warm; новый GPU atlas не обоснован отсутствием cache. Физический GPU/presentation bottleneck не установлен |
| #162 directory search | [40 изолированных проверок, 144 complete + 24 cancel](../../tools/Performance/DirectorySearch/RESULTS.md): rg 15.1.0 oracle, 1000/100000/large corpora | Pipeline медленнее rg, traversal делегирован rg. После измерений исправлены attribution/ACL ошибки тестовых fixtures; measured EXE сохранён отдельно. UI/поставка открыты |
| #163 Nucleo fuzzy | [Реальный Rust ABI, quality rows, top20](2026-11-30-optimization-search-fuzzy-io.md), 10k/100k, native retained 0 | Умеренный top-K выигрыш; greedy C# имеет иной ranking. Preprocessing описательный; Unicode range oracle, mid-run/latest generation/provider/UX открыты |
| #164 startup readiness | [120 strict model+rastermarker gates](2026-11-30-startup-readiness.md): valid native 22–23 мс, Avalonia до App XAML 313–345 мс, text 40 фазы раздельно | Диагностический marker не exact edited glyphs/physical presentation. Cold app cache не cold OS cache; нового production candidate нет |
| #143 Sublime | [Архивные данные и 48 ordinary RustText observations](2026-11-30-historical-sublime-control.md), SHA всех фикстур совпали | По указанию владельца используется исторический Sublime. Разновременные WM_NULL/WS не являются новой парной серией или готовностью редактирования; search/scroll/input сравнение открыто |

Все issues остаются открытыми. Новые функции, форматы/контракты и поставка
не включены в продукт этим исследованием. Для старта добавлены opt-in hooks:
без `RustTextStartupAudit=true` компилятор исключает их вызовы.
