# Лабораторная проверка идей

Стенд для частичного аудита #153–#164. Не меняет приложение и не является
готовой реализацией этих issues. [Результаты и границы](../../../docs/performance-runs/2026-11-30-optimization-ideas.md).

Windows x64, SDK .NET 11, Native AOT C++ toolchain. Из корня worktree:

```powershell
./tools/Performance/Ideas/Run.ps1 -OutputDirectory target/ideas/run-1 -Headless
./tools/Performance/Ideas/Run.ps1 -OutputDirectory target/ideas/run-2 -Headless
```

Каждый каталог должен быть новым. `Run.ps1` сохраняет manifest, исходные TSV,
stderr и лог сборки; удаляет собственный work/профили после успеха и сбоя.
`-Executable <path>` переиспользует ранее собранный EXE; `-ConfigFile` и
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
