# Исторический Sublime и новый ordinary RustText: WM_NULL и WS через 4с

По просьбе владельца используются сохранённые измерения Sublime Text 4 build4215
от 28–29.11.2026. Новая обычная RustText 2.8.6 измерена отдельно 30.11.2026.
**Это разновременное сопоставление, а не новые пары RustText/Sublime.** По имеющимся
данным преимущество текущего RustText по первому WM_NULL над архивным Sublime не
показано. Новый рабочий набор на text40 ниже старого RustText, но выше архивного
Sublime; на log256 RustText по-прежнему показывает страницы и занимает меньше WS.
Разницу нельзя приписать одному изменению или объявить точным размером выигрыша.

Живой Sublime по решению пользователя отложен. Каталог `C:/Program Files/Sublime Text`
существует, но чтение каталога/EXE получает AccessDenied; переносная копия не
использовалась. Сохранённый EXE в обеих исторических сериях: Sublime Text 4 x64
build4215, 7 978 104 bytes, SHA256
`b3bba60bf219501996fe5349ec659eff25daf0072c0ae81f2ceac8b0c06788f2`.

## Исторические наблюдения

Источник — [29.11 MD](2026-11-29-startup-response.md) и
[JSON](2026-11-29-startup-response.json), только measured pair1..6. Block0 исключён.
Внутри этого исторического опыта три приложения действительно чередовались.
Таблица сохраняет их медианы; «кандидат» здесь означает исторический `00ae67e`,
а не текущую сборку или диагностические hooks.

| Сценарий | WM_NULL/title, мс: 2.8.4 / кандидат / Sublime | WS через4с, MiB: 2.8.4 / кандидат / Sublime |
| --- | ---: | ---: |
| Empty | 240.0 / 245.9 / 134.8 | 95.6 / 95.6 / 57.2 |
| Text1 | 310.8 / 300.8 / 136.8 | 115.2 / 114.1 / 61.3 |
| Text40 | 312.0 / 318.4 / 138.4 | 540.8 / 543.2 / 89.9 |
| Log256 | 330.1 / 323.0 / 137.6 | 99.1 / 99.4 / 222.4 |

Более ранний [опыт28.11](2026-11-28-sublime-text.md) также содержит по шесть
измерений Sublime на сценарий. Его независимые архивные медианы:

| Сценарий | Sublime28.11 WM_NULL/title, мс | Sublime28.11 WS4с, MiB |
| --- | ---: | ---: |
| Empty | 132.9 | 58.0 |
| Text1 | 138.9 | 60.4 |
| Text40 | 138.8 | 90.4 |
| Log256 | 140.0 | 220.8 |

Эти два дня не объединены в12 запусков одной выборки. RustText2.8.4 имеет разные
EXE SHA у выпущенного файла28.11 и локальной пересборки29.11, хотя revision одинаковый;
обе идентичности сохранены в raw. Private bytes28.11 учитывают дерево процессов
Sublime; в новые таблицы сопоставления они не включены.

## Новый ordinary control30.11

Один frozen Release Native AOT win-x64 publish из `b88aa279274cddb443267ce1815c40e4653f1afa`,
явно `RustTextStartupAudit=false`, в отдельном новом каталоге. EXE51 489 280 bytes,
SHA256 `790fc45c086e9a131382952885a9aaf6553690f1d77651e88bdc8187c254b5ff`.
Предыдущий diagnostic EXE не изменился: SHA
`1fb7adad35b732e5dd9cdd30562c705b93170cd011781f202dda593c78b4412b`.
Никакие audit TextInput/marker/timer hooks здесь не включались.

Две независимые серии в разных output, каждая — четыре warmup и шесть блоков по
четыре сценария. Это48 measured observations и8 исключённых warmup. После каждого
запуска normalClose/desktopClosed/exit0 и history mode/line count прошли; для empty
history не требуется. Все три SHA fixture совпали до GUI и остались прежними после
обеих серий. Максимальное отклонение snapshot от4000мс —5.42мс.

| Сценарий | Новый ordinary WM_NULL/title S1, мс [мин–макс] | S2, мс [мин–макс] | Новый WS4с S1 / S2, MiB |
| --- | ---: | ---: | ---: |
| Empty | 459.1 [445.8–473.4] | 446.8 [437.7–480.7] | 102.9 / 102.6 |
| Text1 | 537.2 [502.5–546.9] | 520.6 [494.9–576.6] | 114.4 / 114.4 |
| Text40 | 519.1 [511.2–580.6] | 516.2 [497.8–532.1] | 306.0 / 308.9 |
| Log256 | 540.0 [499.6–554.2] | 530.6 [506.6–598.6] | 106.3 / 106.0 |

Каждая ячейка — медиана шести ordinary запусков, S1/S2 не объединены. Новые
отношения внутри пар с архивным Sublime не вычислялись. Таблица показывает,
какие величины наблюдались в разные дни при восстановленных условиях; сама по
себе она не устанавливает причину более позднего WM_NULL в текущем контроле.

## Совпадение входов и границы воспроизведения

Исторический128-byteCRLF генератор восстановлен из опубликованного описания:
first4096, повтор индексов4096..8191, последние4096 с фактическими индексами,
BENCH_FIRST/BENCH_LAST и дополнение точками до126 bytes. Совпало побайтно:

| Fixture | Bytes | SHA256 обоих новых повторов и архива |
| --- | ---: | --- |
| notes-1mib.txt | 1 048 576 | `b9c35c7644c9403bd417fc932dfb1021c8f584456d2ca4e674946256d336a29b` |
| notes-40mib.txt | 41 943 040 | `658f3ea664ef31074910ae433659e139f2485c0b1bb2702e70eb7040720addf1` |
| events-256mib.log | 268 435 456 | `378f036df9e5ce77217e2e295c47e6946aab6c54b62d9e9f38b83892c89a0940` |

Контракт сигнала восстановлен: таймер перед CreateProcessW, видимое главное окно
нужного PID без owner/NOACTIVATE, файл в title, WM_NULL с25ms timeout, polling5ms.
WS главного процесса читается около4с, затем окно закрывается. На каждом запуске
свежая сессия и копия прогретого native cache, отдельный inactive desktop без
переключения input desktop. Settings явно задают `open_large_files_as_log=true`,
`auto_check_updates=false`, `auto_check_updates_choice_made=true`; остальные —
обычные defaults этой версии. Режимы editor/editor/log и число строк текста
проверяются после закрытия; их время не выдаётся за readiness.

Архивный Python driver идентифицирован SHA, но его исходник и полные bytes settings
не сохранились в Git. Fonts/wrap/defaults, точный probe overhead и состояние ОС
нельзя объявить побайтно идентичными. Файловый кэш ОС не сбрасывался; EXE и fixture
SHA читались до запуска. Отсутствия native cache в этом контроле нет. После серий
прочитан High Performance power plan; архив описывает этот же план и Ryzen5800X3D /
Windows22621. Фоновые процессы ОС/тепловое состояние не фиксировались. Эти границы
сохраняются даже при совпадении всех fixture SHA.

## Это не готовность документа

WM_NULL/title подтверждает ответ окна и имя файла. Он не подтверждает ввод,
завершение загрузки или отрисовку текста. У исторического Sublime `readyMs=null`;
проверочный API-плагин когда-то подтвердил содержимое, но не исполнялся в timing
сериях и не определил timestamp готовности документа.

Диагностический [model + raster marker](2026-11-30-startup-readiness.md) использует
другие fixtures, executable и сигнал. Его числа сюда не переносятся. Ни exact
glyph frame, ни GPU presentation, ни готовность Sublime к редактированию этой
таблицей не измерены. Общая цель #143 и эти критерии #164 остаются открытыми.

## Проверки и артефакты

Ordinary Native AOT publish успешен, AVA3001 отсутствует. Две ILC диагностики
Avalonia MicroCom/Boolean в UnmanagedCallersOnly совпадают с diagnostic publish;
они сохранены в publish.log. Дополнительный полный dotnet test здесь не запускался.
Первый warmup до серии был отменён из-за EnumDesktopWindows FALSE/LastError0 на
пока пустом desktop; helper исправлен, own child завершён, никаких measured
наблюдений из этой попытки нет. Она сохранена отдельно, а не скрыта как выброс.

- [Архивные observations и EXE identities](2026-11-30-historical-sublime-control-data/archived-observations.json) — по6 measured на case, block0 исключён.
- [Source SHA256 архивных JSON](2026-11-30-historical-sublime-control-data/source-identities.json) — raw working-tree bytes и UTF-8/LF отдельно.
- [Новые48 observations CSV](2026-11-30-historical-sublime-control-data/ordinary-observations.csv) и [raw JSONL](2026-11-30-historical-sublime-control-data/ordinary-observations.jsonl).
- [Summary](2026-11-30-historical-sublime-control-data/summary.json), [validation](2026-11-30-historical-sublime-control-data/validation.json), [control manifests](2026-11-30-historical-sublime-control-data/control-manifests.json).
- [Исключённые warmups](2026-11-30-historical-sublime-control-data/warmups-excluded.jsonl), [исключённая попытка harness](2026-11-30-historical-sublime-control-data/excluded-harness-attempt.json).
- [Ordinary build identity](2026-11-30-historical-sublime-control-data/build.json) и [publish log](2026-11-30-historical-sublime-control-data/publish.log).

Синтетические fixtures/profiles и оба EXE принадлежат task output. Уборка остаётся
у root после сохранения результатов; в этом followup Remove-Item не запускался.
