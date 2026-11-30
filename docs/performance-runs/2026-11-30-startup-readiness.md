# Native AOT: карта старта и проверка model + raster marker

Связано с #164 и #143. Ускорение production startup не заявляется. Для текущей
RustText 2.8.6 получена воспроизводимая диагностическая карта; гипотеза о запуске
полного редактора за 10–15 мс этими измерениями не подтверждается. Перенос работы,
замена interop или оболочки по результату этой проверки не предлагаются.

Добавлены opt-in hooks и helpers в девять файлов приложения/проекта, включая
Program.cs, App.cs, MainWindow и NativePayloadBootstrap. Их вызовы исключаются
компилятором без `RustTextStartupAudit=true`; private API Avalonia включается
только этим свойством. Обычный runtime behavior не менялся. Диагностический код
зафиксирован в `cc1950c1dc90d6c646930433522698de908986fe`, база приложения
`99cf1dd`, зависимость стенда `6c304f3`. Код и команды находятся в
[StartupReadiness](../../tools/Performance/StartupReadiness/README.md).

## Что измерено

На выделенном общем слоте выполнены две самостоятельные серии. В каждой — шесть
пар с чередованием AB/BA для отсутствующего/валидного native DLL-кэша на empty,
text1, text40 и log256; ещё шесть пар new/initialized profile для empty при
валидном DLL-кэше. Это 60 запусков на серию, 120 всего. Группы профиля не являются
полным пересечением всех сценариев и cache-состояний.

Все 120 наблюдений имеют одновременно `raster-confirmed`, `probeRestored`,
`sourceUnchanged`, `normalClose`, `desktopClosed`, exit code 0 и ровно 256 пикселей
маркера. У 72 запусков с файлами SHA источника сравнивается до/после; 48 empty
запусков не имеют исходного файла. Подсчёт полей сохранён в [validation.json](2026-11-30-startup-readiness-data/validation.json).
Результаты подготовки не входят в итоговые медианы. Во время подготовки исправлены
ошибочный log-подобный текст fixture и диагностическое чтение TextLength после
передачи owner thread; эти прогоны не используются.

Стенд: Windows 11 22621, AMD Ryzen 7 5800X3D, 16 logical CPU. EnumDisplaySettingsW
показал текущий режим 2560×1440, 32 bpp, 144 Hz. Приложение работало на отдельном
неактивном Win32 desktop; input desktop не переключался. CreateDesktop/CloseDesktop
успешны. Обычные фоновые процессы ОС не контролировались; выбросы не удалялись.

Native AOT EXE — единственный файл в publish-каталоге, 51 503 104 bytes, SHA256:

```text
1fb7adad35b732e5dd9cdd30562c705b93170cd011781f202dda593c78b4412b
```

Встроенные DLL материализуются в отдельный task-owned профиль и проверяются SHA
обычным production кодом. Single instance и защита загрузки/обновления не менялись.
В тестовом профиле через штатные settings явно выбраны wrap=false и отключённая
автопроверка обновлений; применение/проверка архива обновления здесь не выполнялись.
Пустой профиль содержит эти settings до запуска. Initialized copy дополнительно
содержит созданные приложением каталог и сеанс с одной пустой untitled вкладкой.

Кэш ОС не сбрасывался. Перед запуском читались SHA EXE и fixture, а valid-cache
условие использовало проверенную копию DLL. «Absent» означает только отсутствие
кэша приложения RustText, а не холодный диск или холодный кэш ОС. Предварительная
оценка места — 8.5 GiB на серию, доступно примерно 350 GiB; в каждый момент создаётся
одна fixture. Источники удалялись runner после shutdown, профили и диагностический
publish оставлены для согласованной общей уборки после всех измерений.

| Fixture | Bytes | SHA256 |
| --- | ---: | --- |
| Обычный текст 1 MiB | 1 048 576 | `a2eca3adc74ce60946686c29ea542909959a65c8c4983d1fc6a2717ba91447f5` |
| Обычный текст 40 MiB | 41 943 040 | `46b0638745020037e0ffe12c73ee888a23a89fc54b88e09a33bc67dd9f2874de` |
| Лог 256 MiB | 268 435 456 | `e219fc84eca51240fd4d03a7ec2ec9a603da22c6ac6b692eca07c0a124249f94` |

## Границы сигнала готовности

Для текста проверяются BEGIN/END sentinel в модели, routed TextInput с уникальной
строкой и изменившееся содержимое. После этого добавляется отдельный solid 16×16
marker. PrintWindow должен найти все его пиксели в raster окна; затем внешний ACK
разрешает Undo, проверку исходной модели и закрытие. Для лога вместо редактирования
используется выбор sentinel в первой загруженной странице с последующим сбросом
selection. Empty сначала получает штатную команду создания пустой вкладки.

Автоматическая проверка **не сопоставляет glyphs вставленного текста**. Она
подтверждает модель и независимый raster marker, поэтому результат называется
**model + raster marker**, а не input-to-paint или точный первый редактируемый кадр.
Сохранённые примеры [empty](2026-11-30-startup-readiness-data/empty-example.png),
[text1](2026-11-30-startup-readiness-data/text1-example.png),
[text40](2026-11-30-startup-readiness-data/text40-example.png),
[log256](2026-11-30-startup-readiness-data/log256-example.png) позволяют осмотреть
содержимое, но не заменяют автоматическое glyph matching для 120 наблюдений.

`ready-draw-submitted` — CPU callback DrawingContext. PrintWindow может сам вызвать
перерисовку. Внешний raster timestamp включает polling, копирование и Python-скан
пикселей. Он является верхней границей наблюдения marker и не доказывает physical
presentation, GPU time или input-to-photon. WM_NULL, заголовок, запись истории и
RequestAnimationFrame callback для готовности не используются.

## Готовность модели и marker

Медианы шести наблюдений на ячейку, миллисекунды от начала CreateProcessW. Здесь
новый профиль и валидный DLL-кэш. S1/S2 — отдельные серии; glyph/present latency
в таблице отсутствуют.

| Сценарий | Model command S1 / S2 | CPU marker draw S1 / S2 | Raster marker observed S1 / S2 |
| --- | ---: | ---: | ---: |
| Empty + new tab | 503 / 507 | 532 / 543 | 643 / 663 |
| Text 1 MiB | 513 / 536 | 526 / 568 | 645 / 723 |
| Text 40 MiB | 977 / 956 | 993 / 974 | 1102 / 1089 |
| Log 256 MiB, selection | 501 / 571 | 536 / 590 | 654 / 720 |

Внешнее наблюдение добавляет заметную стоимость самого стенда: медиана интервала
CPU marker draw → raster observation составляет 108–202 мс по ячейкам; это нельзя
приписывать compositor или GPU. Следующий raster observation → ACK/Undo интервал
имеет медианы 3–17 мс. Ресурсное наблюдение продолжается до четырёх секунд от старта;
время закрытия в таблицу не входит.

10ms DispatcherTimer измерял только интервал Window.Opened → model command.
На valid-cache median максимального gap: empty 60/61 мс, text1 60/64 мс,
text40 127/119 мс, log256 59/60 мс. Это таймерный gap с планированием UI и ОС,
не чистая длительность одного обработчика и не p95/p99 задержек ввода. Между
наблюдениями text40 valid-cache gap лежал в 108–134 мс; у text1 во второй серии
model command имел выброс до 808 мс. Длительная серия ввода/кадров не выполнена.

## Бюджет этапов

В valid-cache группах медианы создания StorageService — 1.1–1.3 мс, single instance
обычно около 0.9–1.2 мс. Initialized profile для empty уменьшает создание storage
до 0.35–0.37 мс, но этот выигрыш не определяет общий startup.

| Этап | S1 | S2 | Условия |
| --- | ---: | ---: | --- |
| Native total | 22.0–22.5 | 22.3–23.2 | valid DLL-кэш, четыре сценария |
| Native total | 123.0–128.0 | 128.0–132.4 | DLL-кэш отсутствует |
| Проверка/материализация DLL | 7.9–8.1 | 7.7–8.2 | valid кэш |
| Проверка/материализация DLL | 117.2–123.0 | 123.0–126.8 | отсутствующий кэш |
| Сумма NativeLibrary.Load для трёх DLL | 13.7–14.2 | 14.0–15.1 | valid кэш |
| Avalonia start → application XAML start | 313–322 | 322–345 | valid кэш |
| Application XAML | около 1.5 | 1.5–1.7 | valid кэш |
| MainWindow constructor | 11.2–11.7 | 11.4–11.9 | valid кэш |
| Часть constructor после Window XAML | около 3.0 | около 3.0 | включает меню/подготовку UI |
| File read/decode, text40 | 186.7 | 184.5 | valid кэш |
| TextDocument worker, text40 | 178.6 | 176.5 | valid кэш |
| AttachEditor, text40 | 84.2 | 81.7 | valid кэш |

Это медианы диагностических фаз, не additive critical-path decomposition:
фоновая подготовка документа и event loop могут перекрываться. У text1 document
ниже порога фоновой модели после нормализации CRLF, поэтому отдельный model marker
отсутствует; read→attach включает синхронное создание модели. Log256 читает страницу,
а не все 256 MiB в редактируемый документ.

Для absent/valid native total медианы отношений внутри пар — 5.56–5.84 в S1 и
5.49–5.95 в S2. Это оценка уже существующего кэша, не новая оптимизация. Для CPU
marker draw отношения — 1.09–1.23 и 1.13–1.21 соответственно. У text1 S2 отдельные
пары дают 0.75–1.79: небольшое изменение полного старта на этом стенде нельзя
выдавать за гарантированный выигрыш. New/initialized-profile CPU marker draw
отношения имеют медианы 1.096/1.098, но диапазоны 0.918–1.123 и 0.980–1.232;
пути включают new-tab command и восстановление untitled соответственно.

## Ресурсы главного процесса

Медианы при valid кэше, MiB. Working set/private bytes — в конце наблюдения около
четырёх секунд; peak WS предоставлен ОС за жизнь процесса к этой точке, не maximum
одного редкого замера. Закрытие в этот peak не входит. CPU — сумма user+kernel
process time до этой точки, мс. Python
runner и DWM не входят. Эти значения не являются GPU VRAM.

| Сценарий | WS S1 / S2 | OS peak WS S1 / S2 | Private S1 / S2 | CPU S1 / S2 |
| --- | ---: | ---: | ---: | ---: |
| Empty | 107.8 / 107.7 | 108.9 / 108.9 | 111.0 / 111.6 | 273 / 289 |
| Text1 | 115.9 / 115.7 | 116.8 / 116.5 | 118.9 / 119.2 | 289 / 320 |
| Text40 | 342.1 / 341.9 | 344.0 / 343.2 | 350.2 / 349.3 | 484 / 500 |
| Log256 | 107.3 / 107.3 | 108.1 / 108.0 | 110.5 / 110.8 | 281 / 297 |

OS peak commit и sampled maximum private bytes сохранены отдельно в CSV/JSON.
Десятимиллисекундный sampling может пропустить краткий private peak. Cleaned raw
содержит число, first/last, min/max samples и все OS final counters; вся временная
лента периодических samples в репозиторий не перенесена. Аллокации marshaling и
объём GPU памяти этим способом не измеряются.

## Проверенные гипотезы и незакрытые границы

| Гипотеза/критерий #164 | Результат |
| --- | --- |
| Остался значимый бюджет DLL/bootstrap/framework | Подтверждён диагностически: valid native около 22–23 мс, Avalonia до application XAML около 313–345 мс; это не production timing baseline |
| Новый профиль определяет общий startup | Не подтверждено: создание storage около 1 мс, initialized около 0.36 мс |
| Можно заметно выиграть переносом меню/панелей | Код не переносился: вся измеренная constructor-фаза после XAML около 3 мс; будущий перенос требует отдельной candidate/control серии и проверки поздних блокировок |
| LibraryImport само обеспечит резкое ускорение | Подтверждённого горячего marshaling-пути не найдено; bootstrap уже использует LibraryImport. Прямой P/Invoke/loader/lifetime эксперимент не запускался без обоснованного hot path |
| Отсутствующий и повреждённый DLL-кэш | Отсутствующий измерен; corrupt-copy smoke исправил libSkiaSharp в immutable `-repaired` sibling, все три DLL SHA совпали с исходными, испорченный каталог сохранён |
| Runtime Native AOT из одного EXE | Проверен диагностический publish в отдельном каталоге без adjacent DLL; extraction/verification работали |
| Настоящий backend/GPU | IPlatformGraphics = `Avalonia.Win32.OpenGl.Angle.D3D11AngleWin32PlatformGraphics`; render interface = `Avalonia.Skia.PlatformRenderInterface`. Physical present/GPU time/VRAM не измерены |
| Точный первый editable glyph frame | Открыто: есть model + raster marker, независимого glyph timestamp нет |
| Sublime same-signal сравнение | Открыто: сопоставимый readiness probe не подготовлен. Указанный владельцем `C:/Program Files/Sublime Text` существует, но чтение каталога/EXE получает AccessDenied. Пользователь отложил живой запуск; [сохранённые WM_NULL/WS и новый ordinary control](2026-11-30-historical-sublime-control.md) используются отдельно от model+raster метрик |
| Forwarded launch, несколько окон, session restore, update regressions | Проверена только копия empty restored session; полный набор multiwindow/forwarding/update здесь не выполнен, эти критерии открыты |
| Выигрыш production candidate | Не измерялся: production optimization не сделана, финальной пары control/candidate нет |

Следовательно, #164 и #143 этой работой не закрываются. Следующий обоснованный
эксперимент — минимальная оболочка с теми же backend/cache/display условиями и
независимой проверкой glyph/frame; считать её готовой заменой редактора нельзя.

Avalonia defaults: RenderingMode `AngleEgl,Software`, CompositionMode
`WinUIComposition,DirectComposition,RedirectionSurface`. Списки fallback не
доказывают реально выбранный composition mode. ISkiaGpu недоступен как internal
тип pinned Avalonia.Skia. При publish наблюдались ожидаемый opt-in AVA3001 и две ILC
диагностики Avalonia MicroCom CreateTargetForHwnd о Boolean в UnmanagedCallersOnly.
Они не проигнорированы как доказательство безопасного interop: Angle backend и
raster smoke работали, но конкретный DirectComposition callback/fallback и
production warning delta отдельно не проверялись. Новая managed compilation
ошибка или trimming warning собственных hooks после исправления не наблюдалась.

## Артефакты

- [Observations CSV](2026-11-30-startup-readiness-data/observations.csv) — 120 исходных наблюдений фаз/ресурсов и overhead.
- [Cleaned raw JSONL](2026-11-30-startup-readiness-data/raw.jsonl) — все phase QPC, values, cache SHA и проверочные поля; периодические samples сведены явно.
- [Summary и парные отношения](2026-11-30-startup-readiness-data/summary.json).
- [Desktop/display preflight](2026-11-30-startup-readiness-data/preflight.json), [backend trace](2026-11-30-startup-readiness-data/backend-trace.txt).
- [Corrupt cache smoke](2026-11-30-startup-readiness-data/smoke-final-corrupt.json), [initialized profile smoke](2026-11-30-startup-readiness-data/smoke-final-ready.json).

Целевые функциональные GUI smoke и 120 запусков завершились успешно. Полный
`dotnet test RustText.slnx` для этого diagnostic commit отдельно не запускался;
обычный disabled diagnostic CI command указан в README стенда. Новые timing-пороги
для CI не вводятся. Уборка тяжёлых артефактов координируется владельцем общего
измерительного слота после завершения остальных проверок.
