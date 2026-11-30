# План проверки миникарты и read-only render

Связано с #153 (пункты 2, 9) и #161. База приложения 99cf1dd, лаборатории
6c304f3. Рабочая ветка codex/audit-minimap-renderer, отдельный worktree.

## Критерии

- Сравнить реальный DocumentMinimap с кэшем неизменного слоя search markers,
  сохранив порядок overdraw, alpha, active marker и projection expanded viewport.
- Проверить 2 000/6 000 совпадений, multiline, scroll, resize, zoom, edit, folding,
  theme/alpha. Для каждой картинки сохранить число отличающихся pixels/max delta.
- Измерить cold prepare отдельно от warm render, а также scroll/resize invalidation.
  Счётчики cache rebuild и fallback должны объяснять выигрыш/ограничения.
- Сравнить read-only submit видимых TextLine напрямую с реальным TextView при
  одинаковых layout/font/DPI/viewport. Этот прототип не заменяет layout/input.
- Отдельно перечислить отсутствующие selection/IME/accessibility/GPU presentation
  контракты; headless raster не считать input-to-frame, VRAM или 60/120 Hz.

## Риски и порядок

Простая дедупликация прямоугольников может менять alpha и antialias на их краях.
Кэш screen Y устаревает при expanded viewport и изменении realized VisualLine.
Сначала pixel differential и lifecycle, затем managed smoke, затем Native AOT.
Окончательные пары запускаются только в общем эксклюзивном измерительном слоте.
Приложение и пользовательские файлы не меняются. Все profiles/builds внутри target.

## Зафиксированная граница эксперимента

Подготовлены три варианта: растровый слой, coverage-level геометрия с сохранением
числа наложений и кэш рассчитанных позиций с исходными draw-командами. Последний
остаётся O(N), поэтому ускорение этого варианта не доказывает выполнение цели
«стоимость повторного render не растёт с числом совпадений».

Smoke Release Native AOT завершился exit 0. Кэш позиций совпал точно в 40
состояниях. Растровый слой меняет отдельные каналы до 1 LSB и использует исходный
цикл для alpha/expanded viewport. Coverage geometry меняет alpha-края до 5 LSB:
для внедрения отклонена. Read-only ASCII и Unicode совпадают точно; wrapped JSON
при прокрутке не прошёл differential, поэтому его timings исключены. Причина
этого ограничения fixture не установлена; дополнительный UpdateLayout её не
устранил. Это не доказанный дефект AvaloniaEdit.

Текущая матрица не проверяет DPI, закрытие вкладки через weak references/retained
heap, IME, selection, accessibility и device loss. Disposable raster освобождается
кодом прототипа, но отдельный memory/lifecycle профиль не выполнен. Отчёт обязан
сохранить эти ограничения. Дальнейшие изменения fixture после freeze не вносятся.

Две окончательные серии Native AOT выполнены в выделенном эксклюзивном слоте,
оба процесса завершились exit 0. Числа и решение сохранены в
[итоговом отчёте](2026-11-30-minimap-renderer.md). Cleanup по общей команде root
отложен до завершения всех benchmark-слотов.
