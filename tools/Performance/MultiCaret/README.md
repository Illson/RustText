# Нормализация мультикурсора

Из корня worktree, Windows x64 и установленный Native AOT toolchain:

```powershell
$ErrorActionPreference = 'Stop'
dotnet publish tools/Performance/MultiCaret/MultiCaret.csproj -c Release -r win-x64 -o target/multicaret/publish
if ($LASTEXITCODE -ne 0) { throw "dotnet publish завершился с кодом $LASTEXITCODE" }
$source = git rev-parse HEAD
if ($LASTEXITCODE -ne 0) { throw "Не удалось получить SHA исходников" }
$hash = (Get-FileHash src/RustText/Editor/MultiCaretEditing.cs -Algorithm SHA256).Hash
foreach ($run in 1, 2) {
    ./target/multicaret/publish/RustText.Tests.exe "target/multicaret/run-$run.json" $source $hash
    if ($LASTEXITCODE -ne 0) { throw "Серия $run завершилась с кодом $LASTEXITCODE" }
}
```

Каталог результата должен существовать, каждый JSON — новый. Исходник приложения
должен быть без незакоммиченных изменений; перед сравнением сохранить SHA-256 EXE
и `Program.cs`. В ограниченном offline-окружении допустимы отдельный APPDATA,
`--configfile`, `-p:RestorePackagesPath=.../` и `-p:UsedAvaloniaProducts=`.

Baseline — неизменённый `Normalize` из `99cf1dd`, candidate — делегат настоящего
закрытого метода приложения. Оба вызываются через делегаты в одном EXE. По 20
прогревов, затем шесть пар с чередованием порядка; полный результат и primary
сверяются вне таймера, checksum — после каждой серии. GC перед наблюдением не
входит во время; GC во время повторных вызовов входит. Измеряются время вызова
и managed bytes текущего потока. Фикстуры генерируются в памяти: K =
1/10/100/1000/10000, непересекающиеся диапазоны длины 2 через 4 UTF-16 единицы,
чередование направлений, primary = K/2; sorted/reverse/shuffled (seed 157),
late-inversion (переставлены два последних диапазона).

Это стоимость нормализации, не задержка видимого ввода, GPU-кадра или всей
команды редактирования. Не запускать параллельно с тестами/сборками, не вводить
порог времени в CI. Проверки текста, Unicode, wrap, read-only и Undo/Redo
находятся в `MultiCaretNormalizationTests` и `MultiCaretCommandTests`.
