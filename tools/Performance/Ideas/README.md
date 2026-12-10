# Лабораторная проверка идей

Стенд для частичного аудита #153–#164. Не меняет приложение и не является
готовой реализацией этих issues. [Результаты и границы](../../../docs/performance-runs/2026-11-30-optimization-ideas.md).

Windows x64, SDK .NET 11, Native AOT C++ toolchain. Из корня worktree:

```powershell
git worktree add --detach ../rusttext-ideas-baseline 99cf1dd
./tools/Performance/Ideas/Run.ps1 -AppSourceRoot ../rusttext-ideas-baseline -OutputDirectory target/ideas/run-1 -Headless
./tools/Performance/Ideas/Run.ps1 -AppSourceRoot ../rusttext-ideas-baseline -OutputDirectory target/ideas/run-2 -Headless
```

Каждый каталог должен быть новым. `Run.ps1` сохраняет manifest, исходные TSV,
stderr и лог сборки; удаляет собственный work/профили после успеха и сбоя.
Перед сборкой скрипт сверяет `ProjectReference` и blob фактического `Compile`
элемента `MultiCaretEditing.cs`, затем записывает их и ревизию в manifest.
`-Executable <path>` переиспользует ранее собранный EXE; его хеш записывается,
а ревизия источников остаётся неизвестной. `-ConfigFile` и
`-PackagesRoot` позволяют использовать разрешённый offline-кэш.
`-InstructionSet native` — только отдельный аппаратно зависимый эксперимент;
его результат нельзя молча переносить на стандартную поставку.

У baseline Normalize и SSE2 вызываются настоящие закрытые методы приложения
через делегаты, созданные до измерения. Ordered candidate сохраняет старые
правила merge/primary. Literal candidate — только case-sensitive non-overlapping
полный проход, без regex/whole-word/навигации/публикации результатов.
Encoder — только нормализованный UTF-8/LF, без дискового протокола сохранения.

`Single` обозначает повтор одного и того же baseline в обеих половинах пары:
это контрольные наблюдения JSON/minimap/resize, а не вариант ускорения.
Строки поиска/JSON создаются в памяти; fixture содержит длину UTF-16 и SHA-256
UTF-8. Данные JSON задаются в UTF-16 единицах, не байтах файла.

Время, managed allocations текущего потока и checksum сохраняются по каждой
паре. Проверки результата и GC находятся вне таймера. Прежде чем использовать
тайминги, сверить runtime/ISA, порядок, исходник и EXE hash, затем независимо
повторить серию без параллельных тестов/сборок. Headless не измеряет настоящие
GPU-кадры, VRAM, ввод/IME или отзывчивость окна. Не вводить timing thresholds в CI.

При ограничениях sandbox для локального baseline использовались отдельный
APPDATA для NuGet, явный packages path, `-p:UsedAvaloniaProducts=` для отключения
недоступной telemetry task и `-p:TargetPlatformMoniker=Windows%2cVersion=7.0`
для тестового проекта. Эти параметры не меняют код/пакеты приложения.

## Продолжение: snapshot, I/O, Nucleo и JSON-контроль

`BuildNative.ps1 -Fetch` скачивает закреплённые в `NativeSources.json` исходники
Tree-sitter/JSON/Nucleo и проверяет Git blob SHA-1 каждого файла. Для Nucleo
затем выполнить `BuildRust.ps1`: Rust shim использует nucleo-matcher 0.3.1,
commit `8c16d47cdfa9607d3e44df5f81c635c6f43c65ee`, MPL-2.0. Лицензия включена
в закреплённые входы; upstream не переносится в приложение. Cargo.lock закрепляет
memchr 2.8.3 и unicode-segmentation 1.13.3 с SHA-256 опубликованных crate-архивов.
Для offline-сборки нужен подготовленный Cargo cache; глобальную конфигурацию
Cargo стенд не меняет. Полученные две DLL скопировать рядом с лабораторным EXE.

Опубликовать `Ideas.csproj` в Release Native AOT для win-x64, указав
`-p:AppSourceRoot=<абсолютный путь к worktree 99cf1dd>`, отдельно стандартный
и `-p:IlcInstructionSet=native` варианты, затем выполнить:

```powershell
./tools/Performance/Ideas/RunMore.ps1 `
  -Executable target/validation/root-final-native/RustText.Tests.exe `
  -HardwareExecutable target/validation/root-final-hardware/RustText.Tests.exe `
  -OutputDirectory target/validation/root-final-series
```

Скрипт проверяет AMD64 PE без CLR header, сохраняет hashes EXE/DLL/исходников,
две независимые серии snapshot/F3, Nucleo top-K, текущего JSON и короткого SIMD,
а также две серии `RunIo.ps1`. Параллельные сборки и тесты на время серий остановить.
Функциональные отдельные входы: `--files <new-temp-path>`, `--snapshot-search`,
`--fuzzy`, `--json-control`, `--simd-boundaries`, `--tree-sitter`.

Snapshot-прототип поддерживает быстрый case-sensitive literal-путь; regex,
whole-word и ignore-case используют прежний matcher и одну кэшированную строку.
Это лабораторное ядро, без публикации результатов в UI и без изменения Ctrl+F.
Nucleo full-sort и bounded heap имеют один score; небольшой C# greedy matcher
служит только качественным контрпримером, его throughput с Nucleo не сравнивается.
JSON-контроль измеряет нынешние folding/validation на тех же ASCII JSON, что CST,
но эти алгоритмы выполняют разную работу. Микротайминги не заменяют input-to-frame.
