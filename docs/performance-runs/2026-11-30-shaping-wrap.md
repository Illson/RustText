# TextRunCache и длинные строки — проверка гипотез

Связано с #153 (пункты 1 и 5), #158 и #143. Продолжение аудита #165.
Код приложения и зависимость AvaloniaEdit не изменяются.

Критерии этого эксперимента:

- Считать настоящие вызовы платформенного шейпера при полном форматировании,
  повторном wrap и resize с TextRunCache, а не выводить их из времени Render.
- Сравнить длины/границы TextLine, геометрию caret/hit testing и пиксели на
  кириллице, CJK, emoji/ZWJ, combining marks, bidi, табах и лигатурах.
- Проверить инвалидацию текста, шрифта/размера и палитры; воспроизвести риск
  InvalidateFrom с offset внутри paragraph и риск старого TextLineBreak.
- Снять baseline реального AvaloniaEdit для первого layout, прокрутки, resize,
  локальной правки/Undo/Redo, с обычным текстом и одной длинной строкой.
- Проверить независимый жизненный цикл cache/source и указать публичные границы
  интеграции. Не объявлять компонентный cache готовым инкрементальным редактором.

План: функциональный smoke → Release Native AOT → две независимые серии по
шесть пар без параллельных builds/tests → исходные TSV, manifest и вывод.
Фикстуры детерминированы: однострочный JSON 2 000/6 000 значений и ASCII 1/8 МиБ.
Для 8 МиБ закладывается до 3 ГБ временного расхода; сначала проверяется 1 МиБ.
Есть лимит времени отдельной раскладки, после превышения сохраняется явный отказ.

Все окна — Avalonia Headless на отдельном профиле. Это не готовый GPU-кадр,
не измерение VRAM и не проверка реального per-monitor DPI/IME/accessibility.
Окончательные числа пока не сняты. Интеграция выполняется root после отчёта.

## Функциональная проверка и границы прототипа

Стенд находится в `tools/Performance/Ideas/ShapingWrapExperiments.cs`, отдельный
entry point и инструкции — в `tools/Performance/ShapingWrapProbe/`.
Приложение, `Program.cs` общего Ideas и зависимости продукта не изменены.

36 случаев сравнивают полную раскладку без кэша с `TextRunCache`: четыре ширины,
вставка с инвалидацией от начала абзаца и смена размера/цвета с полным `Invalidate`.
Сравниваются число и длины всех `TextLine`, ширина/высота и четыре hit/caret позиции
на каждой строке. Дополнительно сравнивается SHA-256 BGRA-пикселей viewport
260×240 при 96 DPI. Входы включают кириллицу, CJK, surrogate emoji/ZWJ, combining
marks, арабский/иврит, bidi controls, табы, CRLF/LF/CR и Latin ligature-like text.
Это проверка сохранения поведения штатного formatter; она не доказывает полноту
Unicode-стандарта, все возможные fallback fonts или корректность IME.

Отрицательные контроли воспроизведены:

- `InvalidateFrom(20)` после вставки внутри абзаца с cached key 0 оставляет старую
  раскладку. Это действительное расхождение geometry/pixels при **0** новых вызовов
  `ShapeText`, а не только вывод из числа обращений к источнику.
- Старый wrapping `TextLineBreak` после редактирования несёт старые shaped runs;
  следующий `FormatLine` использует их, хотя передан новый `ITextSource`.

Узкий incremental-прототип хранит только offsets для одного ASCII-абзаца с
неизменными width/font. После вставки в 5%, 50% и 95% строки 84 000 UTF-16
границы совпали с полной раскладкой: достаточно трёх вновь вычисленных границ,
включая две последовательные стабильные границы. Однако свежий formatter при
этом всё равно шейпит 79 896 / 42 096 / 4 296 UTF-16. Таб, bidi, combining,
emoji и newline явно отправляются в fallback полного пересчёта.

У `WrappingTextLineBreak` нет публичного `Dispose` или передачи ownership остатка.
Стенд дочитывает и освобождает неиспользованный suffix после нахождения стабильных
границ. Поэтому этот прототип **не доказывает ранний выход по времени** и не является
готовым incremental editor. Нельзя сохранять старый `TextLineBreak` после edit или
делать вывод O(1) из малого числа новых offsets.

Проверка lifetime создаёт cache/source в отдельном non-inlined методе, освобождает
все линии и cache, затем проверяет `WeakReference` после GC: оба объекта собраны.
Она не задаёт production LRU/budget и не измеряет native retained buffers.

## Инструментация и исключённые попытки

`ITextShaperImpl` помечен `NotClientImplementable`; внешний C# proxy не компилируется.
Использован Mono.Cecil из установленного ILLink 10.0.11, который меняет только новую
scratch-копию `Avalonia.Base.dll`. Вызов счётчика вставлен непосредственно перед
реальным `TextShaper.ShapeText(ReadOnlyMemory<char>, ...)`, он считает calls и длину
входа UTF-16. Это single-thread diagnostic; call count не является glyph count или
числом GPU-команд. Исходный глобальный NuGet cache остаётся неизменным.

Неинструментированная сборка сообщает `-1` для отсутствующих счётчиков. Её времена
не смешиваются со временем trace-сборки. Два binary нужны, чтобы не принимать
overhead инструментации за изменение производительности.

Во время подготовки исправлена существенная ошибка стенда: в AvaloniaEdit 12.0
`TextEditor.ScrollToVerticalOffset` — пустая заглушка. Ранние smoke observations с
этим методом **целиком исключены** из результатов прокрутки и итоговых времён.
Окончательный стенд задаёт `((IScrollable)TextView).Offset` и проверяет фактический
`ScrollOffset.Y == 120`, затем возврат в 0.

Также исключены managed publish с Debug restore assets, неудачная попытка publish
с неполным `NuGetPackageRoot` и trace AOT без подстановки `IlcReference`. Рабочий
restore задаёт Release/AOT/SelfContained; publish задаёт `NuGetPackageRoot` с `/`.
Ошибочные попытки не считаются сериями Native AOT.

## Возможная интеграция

В pinned AvaloniaEdit `_formatter` и `BuildVisualLine` private. Штатный вызов
`FormatLine` передаёт `previousLineBreak`, но не `TextRunCache`. Нужен upstream patch
или ограниченный fork зависимости: владелец кэша должен переживать подходящий resize,
но инвалидироваться от начала затронутого paragraph при edit и на смене shaping/
token properties. Нельзя разделять кэш между разными `ITextSource` только по offset.
Закрытие/замена документа требует dispose и ограниченного lifetime/памяти.

Для #158 потребуется более глубокое изменение `VisualLine`/wrap ownership, ключей
revision/width/font/DPI/tab/folding и контекста bidi/лигатур; границы offsets сами
по себе не дают готовые новые `TextLine`, caret geometry и выделение. Background
formatter, реальные DPI transitions, folding, IME и input/frame latency здесь не
проверены. Соответствующие acceptance criteria #158 остаются открытыми.

Источники, сверенные с версиями зависимостей:

- [TextRunCache, Avalonia 12.1.6](https://github.com/AvaloniaUI/Avalonia/blob/cf8e564674700348947e93ab19105f27afe859a9/src/Avalonia.Base/Media/TextFormatting/TextRunCache.cs).
- [TextFormatterImpl](https://github.com/AvaloniaUI/Avalonia/blob/cf8e564674700348947e93ab19105f27afe859a9/src/Avalonia.Base/Media/TextFormatting/TextFormatterImpl.cs), [WrappingTextLineBreak](https://github.com/AvaloniaUI/Avalonia/blob/cf8e564674700348947e93ab19105f27afe859a9/src/Avalonia.Base/Media/TextFormatting/WrappingTextLineBreak.cs).
- [TextView, AvaloniaEdit 12.0.0](https://github.com/AvaloniaUI/AvaloniaEdit/blob/86fdebec4cff7affb0e14c7885df71d28edce777/src/AvaloniaEdit/Rendering/TextView.cs), [TextEditor scroll API](https://github.com/AvaloniaUI/AvaloniaEdit/blob/86fdebec4cff7affb0e14c7885df71d28edce777/src/AvaloniaEdit/TextEditor.cs).
