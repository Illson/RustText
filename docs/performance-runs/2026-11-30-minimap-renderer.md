# Миникарта и read-only submit: ограниченный эксперимент

Связано с #153 (пункты 2, 9) и #161; issues не закрываются. Приложение,
пользовательский интерфейс и dependency source не изменены. Код лаборатории:
[MinimapRendererExperiments.cs](../../tools/Performance/Ideas/MinimapRendererExperiments.cs),
отдельный [harness](../../tools/Performance/MinimapRenderer/README.md).

Точный position replay сократил повторный raster submit примерно на 20–22%,
сохранив O(N); ускорение холодной подготовки не подтвердилось. Bitmap сократил warm submit
до 0,04–0,043 мс, но нарушил строгую эквивалентность pixels. Для прямого
read-only submit устойчивый выигрыш не подтверждён. Основания для замены
редактора или собственного GPU atlas эти результаты не дают.

## Что сравнивается

Baseline — реальные DocumentMinimap и AvaloniaEdit TextView. Варианты миникарты:

- Bitmap: одна заранее отрисованная прозрачная карта всех статических search
  markers, поверх исходного preview/viewport и отдельно текущая метка. Порядок
  и число наложений исходных маркеров сохранены. При expanded viewport или
  полупрозрачной кисти используется исходный цикл рисования.
- Coverage geometry: для каждого уровня количества наложений строятся общие
  вертикальные интервалы. Число наложений сохраняется, но переход от rectangle
  к path меняет raster rounding. Этот вариант проверен и отклонён.
- Position replay: кэш fractions, повторное выполнение исходных draw-команд.
  Он убирает повторные document/offset/VisualLine lookups, но остаётся O(N).

Ключ кэша включает версию набора поиска/текста, число строк и высоту layout,
track height с пустой областью ниже EOF, ширину TextView, высоту строки, folding,
цвет/opacity кисти и ссылки/VisualTop реализованных VisualLine. Для expanded
viewport применяется исходная projection. Активная метка рисуется отдельно;
её offset не входит в ключ статического слоя. Это эксперимент при уже
рассчитанном layout.

Read-only вариант — один Control.Render, вызывающий TextLine.Draw для тех же
самых TextLine, которые принадлежат реальному TextView. Шрифты, fallback,
layout/cache, viewport и данные общие. Это стоимость CPU raster submit и дерева
контролов; самостоятельный layout, редактор или glyph atlas не реализованы.
Локальный transform VisualLine сохранён: перенос глобального Y в origin
TextLine.Draw менял округление glyph raster и был исправлен в лаборатории.

## Корректность

Четыре фикстуры: однострочный JSON с 2 000 и 6 000 `match`, 2 000 коротких
Unicode строк и JSON с 20 000 совпадений для expanded viewport. По 10 состояний:
initial, mid/end scroll, resize, zoom 13→17, edit, active-last, folding, theme,
alpha96. Каждое состояние сравнивается с текущим DocumentMinimap.

| Вариант | Состояния | Максимальная разница канала | Решение |
| --- | ---: | ---: | --- |
| Position replay | 40/40 точных | 0 | Возможен отдельный узкий эксперимент |
| Bitmap с fallback | 28 точных, 12 с разницей | 1 LSB | Не считать pixel-identical |
| Coverage geometry | 13 точных, 27 с разницей | 5 LSB | Отклонить для внедрения |

Во всех трёх режимах expanded viewport использует исходный цикл; точные
состояния в таблице включают такие fallback. Счётчик fallback сохранён в TSV.
`different` в сырых данных считает различающиеся BGRA **байты**, а не pixels.
Малые отличия bitmap — следствие промежуточного premultiplied compositing;
полупрозрачные markers в финальном варианте используют исходные draw-команды.
На EOF выявлен и исправлен дефект fixture: wrapper должен сохранять BitmapInterpolationMode.None
исходного DocumentMinimap, иначе менялось масштабирование preview.

Read-only ASCII и Unicode (Arabic, combining, emoji, CJK, tab) точно совпали при
start/mid/end scroll: 6/6 проверок. Wrapped JSON совпал в начале, но не прошёл
mid/end differential (361 046/745 BGRA bytes, max delta255). Дополнительный
UpdateLayout это не устранил. Причина ограничения fixture не установлена;
это не объявляется дефектом AvaloniaEdit. Его performance пропущена явно.

## Метод и ограничения измерений

Финал выполнен в общем эксклюзивном слоте 14:42:57–14:43:22 UTC. Два Native AOT
worker завершились exit 0; слот освобождён до анализа. Сборки, другие агентские
tests/benchmarks и cleanup в это время не запускались.

Windows x64, Release Native AOT, SDK 11.0.100/.NET 11.0.0, Avalonia 12.1.6,
AvaloniaEdit 12.0.0, SkiaSharp native 3.119.4; Ryzen 7 5800X3D. Headless Skia,
96 DPI, Consolas 13, окно 900×600 DIP, миникарта 72×600 DIP. SHA-256 четырёх
minimap-фикстур печатаются в raw TSV; хэши read-only строк рассчитаны отдельно
из тех же source-формул и сохранены в manifest. PE32+ с нулевым CLR directory
проверен отдельно; dynamicCode flag
сам по себе не использован как доказательство AOT.

[Manifest](2026-11-30-minimap-renderer-manifest.json) содержит SHA исходного
коммита и EXE, хэши файлов и параметры сборки. Сохранены
[AOT publish log](2026-11-30-minimap-renderer-publish.log) и
[functional smoke](2026-11-30-minimap-renderer-smoke.tsv). Build завершился без
warnings/errors; при native compilation сохранены диагностические сообщения
ILC из pinned Avalonia Win32 о non-blittable Boolean COM signatures. Эти пути
не исполнялись в headless harness. Smoke завершился exit 0.

Две серии одного EXE, по шесть пар со сменой порядка. Warm:20 bitmap raster
renders на sample; search-invalidated:1, включая подготовку слоя/positions;
read-only:30. GC перед sample, вне интервала. Измеряется managed allocation
текущего потока. Нативные allocations, peak memory, VRAM, GPU execution,
presentation, input-to-frame и p95/p99 здесь не измеряются. Среднее время одного
offscreen RenderTargetBitmap.Render не является временем GPU-кадра.
Миллисекунды — Stopwatch elapsed синхронного raster-вызова; CPU utilization и
processor time отдельно не сняты.

Этот API использует
[ImmediateRenderer](https://github.com/AvaloniaUI/Avalonia/blob/cf8e564674700348947e93ab19105f27afe859a9/src/Avalonia.Base/Media/Imaging/RenderTargetBitmap.cs),
то есть каждый sample принудительно повторяет рисование. Эксперимент не
показывает, сколько такой работы требуется retained compositor в обычном окне.
В pinned Skia
[RenderTargetBitmapImpl](https://github.com/AvaloniaUI/Avalonia/blob/cf8e564674700348947e93ab19105f27afe859a9/src/Skia/Avalonia.Skia/RenderTargetBitmapImpl.cs)
создаёт FramebufferRenderTarget: измеряемый target не является GPU swapchain.

Для read-only timing используется заполненный средний viewport; end-of-file
проверка с почти пустым viewport не используется для объявления ускорения.
Resize/zoom/folding проверены на корректность, но первый render после resize
отдельно не измерен. Не проверены другие DPI, retained heap/weak-reference
освобождение закрытой вкладки, IME, selection, accessibility и device loss.
Прототип отписывает события, освобождает bitmap и сбрасывает массивы при Dispose;
это проверка кода владения, не замер retained memory.
Folding в лабораторном ключе представлен числовым fingerprint; для production
понадобится проверяемая версия/структурное равенство вместо доверия одному хэшу.

## Результаты двух серий

Сохранены [series1](2026-11-30-minimap-renderer-series1.tsv),
[series2](2026-11-30-minimap-renderer-series2.tsv),
[полная сводка](2026-11-30-minimap-renderer-summary.json) и
[статус workers](2026-11-30-minimap-renderer-run-status.json).
Всего 336 observations: 14 сценариев × 12 пар × 2 варианта. В таблице медианы
12 значений каждого варианта; C/B — медиана отношений внутри пар, в скобках
их min–max. Значение меньше 1 означает меньший elapsed submit.

| Вариант / состояние | N | Baseline, мс | Candidate, мс | C/B [min–max] |
| --- | ---: | ---: | ---: | ---: |
| Bitmap warm | 2 000 | 1,087 | 0,040 | 0,037 [0,032–0,043] |
| Bitmap warm | 6 000 | 3,211 | 0,043 | 0,013 [0,012–0,015] |
| Bitmap mid-scroll, повторный | 2 000 | 1,073 | 0,040 | 0,038 [0,033–0,047] |
| Bitmap mid-scroll, повторный | 6 000 | 3,271 | 0,044 | 0,013 [0,011–0,014] |
| Bitmap search-invalidated | 2 000 | 5,133 | 5,266 | 1,030 [0,966–1,162] |
| Bitmap search-invalidated | 6 000 | 37,116 | 36,819 | 0,975 [0,905–1,114] |
| Exact positions warm | 2 000 | 1,070 | 0,856 | 0,797 [0,693–0,826] |
| Exact positions warm | 6 000 | 3,219 | 2,535 | 0,785 [0,692–0,850] |
| Exact positions mid-scroll, повторный | 2 000 | 1,074 | 0,850 | 0,792 [0,762–0,814] |
| Exact positions mid-scroll, повторный | 6 000 | 3,353 | 2,655 | 0,789 [0,677–0,997] |
| Exact positions search-invalidated | 2 000 | 5,188 | 5,088 | 0,988 [0,915–1,095] |
| Exact positions search-invalidated | 6 000 | 37,640 | 38,524 | 1,030 [0,810–1,147] |
| Read-only ASCII, около 34 видимых строк | — | 0,286 | 0,268 | 0,946 [0,652–1,274] |
| Read-only Unicode, около 31 видимой строки | — | 0,307 | 0,288 | 0,939 [0,592–1,394] |

Во всех измеренных warm/повторных scroll sample кэш перестроен 0 раз, fallback
не вызывался. Каждый candidate search-invalidated sample включал ровно одну
подготовку. Bitmap показывает почти постоянный warm submit при росте N с 2 000
до 6 000, но его pixel contract не выполнен. Точный replay сохраняет заметный
рост стоимости с N. Cold ratios пересекают 1: улучшение не подтверждено.
Read-only ratios также пересекают 1 и имеют большой разброс; маленькое
различие медиан не считается устойчивым ускорением.

Независимый повтор показан отдельно ниже: в каждой ячейке медиана C/B внутри
шести пар этой серии и их min–max. Это не отношение медиан baseline/candidate.
В JSON каждому элементу `series[]` добавлены `pairs=6`,
`pairedCandidateBaselineMedian`, `pairedRatioMin` и `pairedRatioMax`.

| Сценарий | Серия 1: C/B [min–max] | Серия 2: C/B [min–max] |
| --- | ---: | ---: |
| Bitmap warm, 2k | 0,037 [0,032–0,043] | 0,037 [0,036–0,038] |
| Bitmap warm, 6k | 0,013 [0,013–0,015] | 0,014 [0,012–0,014] |
| Bitmap mid-scroll, 2k | 0,037 [0,037–0,047] | 0,038 [0,033–0,040] |
| Bitmap mid-scroll, 6k | 0,013 [0,012–0,014] | 0,013 [0,011–0,014] |
| Bitmap search-invalidated, 2k | 1,020 [0,966–1,147] | 1,030 [0,978–1,162] |
| Bitmap search-invalidated, 6k | 0,981 [0,905–1,040] | 0,975 [0,924–1,114] |
| Exact positions warm, 2k | 0,782 [0,693–0,802] | 0,800 [0,770–0,826] |
| Exact positions warm, 6k | 0,792 [0,759–0,850] | 0,772 [0,692–0,816] |
| Exact positions mid-scroll, 2k | 0,789 [0,762–0,814] | 0,795 [0,782–0,797] |
| Exact positions mid-scroll, 6k | 0,794 [0,740–0,861] | 0,783 [0,677–0,997] |
| Exact positions search-invalidated, 2k | 0,988 [0,915–1,095] | 0,989 [0,963–1,014] |
| Exact positions search-invalidated, 6k | 1,029 [1,013–1,067] | 1,032 [0,810–1,147] |
| Read-only ASCII | 0,946 [0,921–1,125] | 0,943 [0,652–1,274] |
| Read-only Unicode | 0,927 [0,592–1,182] | 0,976 [0,718–1,394] |

Направление warm/повторного scroll выигрыша replay повторилось в обеих сериях.
Для cold вывод остаётся консервативным; в серии 1 exact positions 6k даже
медленнее во всех шести парах. Read-only диапазоны пересекают 1 в каждой серии.
Эта разбивка не меняет решения по pixel contract и GPU renderer.

| Managed bytes/op, медиана | Baseline | Candidate |
| --- | ---: | ---: |
| Любой warm marker вариант | 864 | 992 |
| Bitmap invalidated, 2k / 6k | 376 504 / 932 288 | 381 576 / 937 360 |
| Positions invalidated, 2k / 6k | 376 504 / 932 288 | 393 072 / 980 856 |
| Read-only ASCII | 6 712 | 4 896 |
| Read-only Unicode | 19 192 | 17 456 |

Холодный replay добавляет примерно 16,6/48,6 КБ managed allocations для 2k/6k;
уменьшение lookup cost в warm не является уменьшением памяти кэша. Нативная
память bitmap этим счётчиком не охватывается.

Решение: bitmap и coverage geometry не внедрять под текущий строгий pixel
contract. Для отдельного P1 изменения можно исследовать точный cache/replay и
дорогую холодную подготовку координат, сохранив renderer. До такого PR нужны
first-after-resize, DPI и измерение освобождения старых layouts. Read-only
renderer и GPU atlas не обоснованы; #161 остаётся частично исследованной.

## Граница #161

Реальный Native AOT GUI preflight выполнен отдельным startup-экспериментом на
inactive desktop: backend D3D11AngleWin32PlatformGraphics и
Avalonia.Skia.PlatformRenderInterface, Win32.WindowImpl; режим дисплея
2560×1440×32/144Hz. PrintWindow подтвердил raster marker после TextInput/Undo.
Это подтверждает backend и содержимое окна, но не физическую presentation.
Маркер не сравнивает glyph raster текста. Выбранный composition backend этим
не установлен. 60/120Hz распределения,
dropped frames, CPU/GPU tracing всей цепочки и VRAM остаются открыты.
См. [startup report](2026-11-30-startup-readiness.md),
[preflight.json](2026-11-30-startup-readiness-data/preflight.json) и
[backend trace](2026-11-30-startup-readiness-data/backend-trace.txt).

Смежный [профиль приложения](2026-11-30-app-multicaret.md) и его
[application.tsv](2026-11-30-app-multicaret-data/application.tsv) дают прикладные
счётчики в реальном MainWindow под Headless Skia, одинаковые в трёх AOT workers:
групповой ввод K=1 000 вызывает minimap OnTextChanged один раз и colorization
33 строк; burst из 500 routed inputs — 500 обновлений миникарты и 15 410
colorized lines. Left/ShiftRight дают 0 обновлений миникарты и одну colorized
line. Это охватывает часть invalidation-гипотезы, но не scroll/layout passes
и не количество compositor frames.

Pinned Avalonia уже кэширует SKTextBlob по TextOptions в
[GlyphRunImpl](https://github.com/AvaloniaUI/Avalonia/blob/cf8e564674700348947e93ab19105f27afe859a9/src/Skia/Avalonia.Skia/GlyphRunImpl.cs)
(основной слот и вторичный кэш3, eviction освобождает blob).
[DrawGlyphRun](https://github.com/AvaloniaUI/Avalonia/blob/cf8e564674700348947e93ab19105f27afe859a9/src/Skia/Avalonia.Skia/DrawingContextImpl.cs)
получает blob и отправляет его в Canvas.DrawText. Поэтому отсутствие XAML или
собственный atlas сами по себе не объясняют возможный выигрыш. До полного
GPU/presentation профиля новый GPU renderer не обоснован. Наличие wpr.exe в
окружении проверено, но ETW capture и его права в этой задаче не проверялись.
SKTextBlob — кэш draw-data; размер/eviction текстур GPU glyph atlas этой
проверкой исходников не установлен.
