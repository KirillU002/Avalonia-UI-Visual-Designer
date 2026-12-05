# Phase 8B — визуальные шаблоны DataGrid и привязки данных

**ADVANCED DATAGRID & DATA BINDING: READY WITH CONDITIONS.**

| Область | Статус |
|---|---|
| DataGrid Column Editor | Text, CheckBox, Template и Auto в Standalone. В импортированном AXAML доступны существующие локальные значения |
| DataGrid Template Column | Визуальное создание в Standalone, распознавание и сохранение в AXAML |
| Cell Template | Подтверждён нативный вывод данных, ресурсов и тем |
| Cell Editing Template | Подтверждено фактическое редактирование строки с TwoWay в Grid и Canvas |
| Binding Context | Подтверждены схема строки, выбранный объект, null и обе области шаблона |
| Master-Detail | Подтверждено обновление связанных полей при выборе и редактировании |
| SQL Server | PASS на изолированном LocalDB |
| PostgreSQL | Частичная поддержка. LIVE NOT VERIFIED |
| DLL Binding Source | Метаданные существующего импорта. Покрытие runtime зависит от адаптера |
| AXAML Round-trip | Точечные изменения исходных атрибутов штатных колонок. Импортированные шаблоны сохраняются |
| Generated Runtime | PASS в Grid и Canvas, NameGenerator включён |
| Standalone/VSIX Parity | PARTIAL. Автоматический VsHost/IPC. Installed VSIX NOT VERIFIED |
| Performance | Измерены конструктор редактора и нативный layout строк. Медиана и аллокации редактора выросли |
| Memory Stability | Preview Memory 36/36 × 3. Native UIA crash UNRESOLVED |
| Public Beta Readiness | NOT READY |

## Исходное состояние и аудит

Исходная ревизия ab07793 содержит Phase 8A и её проверенный layout-контракт. DataGrid уже имел карточку Toolbox, дескриптор, редактор полей, сортировку, фильтрацию, группировку, поставщиков данных и два основных режима Preview. Редактор колонок умел добавлять, удалять, дублировать, перемещать, скрывать колонки и настраивать форматирование. Тип колонки определялся по типу поля и настройкам отображения. Для переноса текста генератор уже создавал небольшой внутренний CellTemplate. [Phase 8A](AdvancedLayoutDesignerPhase8A.md) · [DataGrid Preview](DataGridPreviewRegression.md)

Основным пробелом P1 был отсутствующий путь от авторского шаблона ячейки до нативной колонки и экспортированного приложения. P1 также включал привязку текущей строки к панели деталей. Для P2 зафиксированы частичное редактирование DataGrid.Columns в исходном AXAML, зависимость колонок от общего BindingSource и цена синхронного открытия редакторов. P3 включает команды из ячейки, расширенное управление схемами и массовую генерацию без изменения пользовательских настроек. Подтверждённых дефектов с потерей исходного AXAML в проверенном подмножестве нет. [Матрица Standalone и VSIX](Phase8BDataGridCapabilities.csv)

## Как создать DataGrid с шаблоном и панелью деталей

1. Добавьте DataGrid, выберите BindingSource и откройте существующий редактор колонок. Выберите Text, CheckBox, Template или Auto. Auto сохраняет прежний выбор типа по полю.
2. Для Template откройте CellTemplate. В той же рабочей области Designer доступны Toolbox, Explorer, DesignerSurface и Inspector. Например, добавьте StackPanel и два TextBlock. Для свойств Text выберите в fx разные поля из сохранённой схемы строки.
3. Откройте CellEditingTemplate и добавьте TextBox. Выберите поле с доступной записью, установите TwoWay. Подтвердите шаблон, затем примените редактор колонок. Просмотр и редактирование остаются отдельными слотами. При отсутствии CellEditingTemplate шаблонная колонка доступна только для чтения.
4. Для панели деталей выберите свойство Text у TextBlock или TextBox, откройте fx, установите режим Binding и выберите поле в списке «Поле выбранной строки DataGrid». Редактор использует ElementName и SelectedItem с OneWay. Аналогичный путь применим к доступным типизированным свойствам, например IsChecked.
5. Сохраните JSON и используйте нативный режим DataGrid Export. Для примеров внутри редактора берутся сохранённые значения схемы. Производственные строки загружаются обычным источником проекта.

## Column Editor, типы и свойства

Модель поля BindingFieldModel расширена опциональным типом колонки, IsReadOnly, режимом Binding, fallback и двумя снимками ItemTemplateDesign. Старые JSON без этих полей используют прежние правила. Редактор использует рабочую копию полей. Изменения применяются одной транзакцией, а исходный документ и источник проверяются на устаревание перед применением. Width поддерживает Auto, Pixel, Star, SizeToCells и SizeToHeader. Сохраняются текущие MinWidth/MaxWidth, заголовок, видимость и порядок.

В экспорте доступны DataGridTextColumn, DataGridCheckBoxColumn и DataGridTemplateColumn. Image, Border, StackPanel и другие уже поддерживаемые элементы можно размещать в шаблоне. Для ячеек добавлен TextBox из существующего Toolbox. Произвольные команды строки и обработчики Click остаются за пределами проверенного подмножества.

## Binding Context, схема и Master-Detail

Шаблон строится из модели Phase 6C. Контекст ячейки задаёт сам DataGrid. Внутренние Binding обращаются к текущей строке, а не к коллекции окна. При генерации типизированной строки существующие имена полей сопоставляются с её реальными свойствами. Отсутствующий путь в известной схеме выдаёт диагностику. x:DataType и CompiledBinding для неизвестного типа не генерируются.

Список путей использует сохранённую схему и показывает тип, nullable и доступность чтения и записи. Для поля с запретом записи редактор блокирует TwoWay. Поддерживаются OneWay, TwoWay, OneTime, StringFormat, FallbackValue и TargetNullValue в пределах существующего Binding API. Выбор пути не открывает соединение с базой и не вызывает пользовательские getters.

Master-Detail использует декларативную привязку ElementName и SelectedItem. В сгенерированном приложении подтверждено обновление панели при редактировании выбранной строки. Намеренная правка через TwoWay изменяет объект в памяти. Автоматическая запись в базу в этот сценарий не входит.

## Источники данных и генерация колонок

- **SQL Server.** Изолированный LocalDB подтвердил чтение схемы и фактических строк в Legacy и AXAML Preview. Генератор переиспользует текущий pipeline ViewModel. Нативный runtime-прогон шаблонов использует контролируемую коллекцию. [SQL и память](../artifacts/universal-phase8b/matrix/localdb-memory.log)
- **PostgreSQL.** Сохраняются существующие конфигурация, сопоставление имён и типов, контракты Preview и экспорта. В регрессии подтверждён смешанный экспорт нескольких форм, live PostgreSQL остаётся NOT VERIFIED. [PostgreSQL Phase 2](PostgreSqlIntegrationPhase2.md) · [Broad](../artifacts/universal-phase8b/matrix/broad.log)
- **DLL BindingSource.** Редактор использует метаданные существующего импорта. Регрессия покрыла освобождение кэша и отображение примерных и реальных строк в Preview. Сквозной запуск экспортированного шаблона с DLL BindingSource остаётся NOT VERIFIED. [Структурная приёмка и DLL](ThirdPartyControlsAndFunctionalParityPhase7D.md) · [Broad](../artifacts/universal-phase8b/matrix/broad.log)

Прежняя генерация колонок из схемы и runtime AutoGenerateColumns остаются отдельными действиями. Колонки принадлежали BindingSource и продолжают использовать общий набор настроек для контролов, ссылающихся на один источник. При удалении источника интерфейс показывает ссылающиеся компоненты активной формы и запрашивает подтверждение. Сохранённые выражения остаются в документе.

## Layout, оформление, Preview и экспорт

Существующие правила RowHeight, ColumnHeaderHeight, линий, кистей, скроллирования, сортировки, фильтрации и группировки переиспользуются. Для авторских шаблонов высота строки учитывает содержимое. StaticResource и DynamicResource разрешаются в проверенных Light/Dark сценариях.

В Legacy Preview создаются нативные колонки и шаблоны просмотра. Его режим редактирования остаётся read-only. AXAML Preview преобразует поддерживаемые пути строки к существующему словарному источнику Preview и сохраняет проверенное связывание с SelectedItem. Сгенерированное приложение использует обычные свойства runtime-строки. Отдельная модель исполняемых шаблонов в JSON отсутствует.

Шаблоны добавляются через существующий AXAML-генератор. При попытке экспортировать их в режиме переносимого placeholder экспорт останавливается с объяснением. Пакеты и TargetFramework сохраняют текущую конфигурацию. Запущенные приложения Grid и Canvas подтвердили Text, CheckBox и Template колонки, оба слота, Star/Auto, пустой начальный ItemsSource, контекст строки, TargetNullValue, две темы, ресурсы и TwoWay с обновлением панели деталей. Проверены сортировка по полю шаблонной колонки, изменение ширины и порядка текстовой колонки и переключение между строками. Тест назначает контролируемую коллекцию типизированных объектов при запуске. [Grid](../artifacts/universal-phase8b/matrix/generated-projects/Grid-runtime.txt) · [Canvas](../artifacts/universal-phase8b/matrix/generated-projects/Canvas-runtime.txt)

## AXAML Round-trip, VSIX, Undo/Redo

Импорт распознаёт штатные DataGrid и их исходные колонки. Действие Columns в существующем Inspector открывает общий редактор в режиме AXAML. Доступны существующие литералы Header, Width, MinWidth, MaxWidth, IsReadOnly, IsVisible, CanUserSort, CanUserResize, CanUserReorder, SortMemberPath и проверенный Binding. Группа изменений применяется одним точечным патчем. CompiledBinding, сложные шаблоны, пространства имён, комментарии и неизвестные значения остаются в исходнике. Вставка, удаление и перестановка элементов DataGrid.Columns поддерживаются в JSON Designer.

Phase 8B подтверждает применение Binding и Width одним патчем, отказ всей операции при некорректной ширине, checksum conflict и точное Undo/Redo после ACK. Undo/Redo JSON восстанавливает поля и два шаблона из одного снимка документа. Автоматические VsHost/IPC проверяют транспорт. Приёмка установленного расширения имеет статус NOT VERIFIED по условиям фазы.

## Регрессия, производительность и память

Первые журналы Phase 8B сохранены отдельно. Ошибка AXAML Preview возникла из-за декларации namespace внутри дочерней разметки. После переноса сериализации под пространство имён корня окна Preview и NameGenerator используют тот же шаблон. Первый прогон импортированной колонки выявил ошибку теста при поиске модели по имени типа. Источник DataGrid использует адаптер Group, поэтому тест и вход в редактор используют identity из Source Map. Дополнительный UI-прогон выявил, что общий фильтр возможностей Inspector переводил действие на открытие редактора в read-only. Исправление ограничено действием `DataGrid.Columns` распознанного исходного DataGrid. [Первый целевой прогон](../artifacts/universal-phase8b/targeted-first.log) · [Первый отказ загрузки шаблона](../artifacts/universal-phase8b/targeted-runtime.log) · [Первый прогон UI](../artifacts/universal-phase8b/ui-first.log)

Release solution build и developer VSIX прошли с прежним предупреждением NU1603. Сборка экспортированных проектов с включённым NameGenerator дала 0 ошибок. В захваченных журналах экспортов есть прежнее предупреждение NETSDK1138 для net6.0 и предупреждения CS8618 для некоторых строковых полей сгенерированного DTO. После последней правки Inspector пересобраны Release, developer VSIX и локальные Beta-пакеты. Проверки упаковки прошли 12/12. Preview Worker из двух пакетов сформировал 20/20 снимков. [Финальная сборка](../artifacts/universal-phase8b/final-verification/build.log) · [Beta Packaging](../artifacts/universal-phase8b/final-verification/package-checks.log) · [Native Preview](../artifacts/universal-phase8b/final-verification/package-workers.json)

| Набор | Результат |
|---|---|
| Phase 8B | 6/6 на финальной сборке, включая UI-цикл в общем редакторе и пакетный AXAML Undo/Redo |
| Phase 8A / Phase 7F Nested_ComboBox | 9/9 · 30/30 |
| Phase 7E / 7D / 7C / 7B / 7A | 4/4 · 29/29 · 72/72 · 17/17 · 17/17 |
| Phase 6C / 6B / 6A | 11/11 · 44/44 · 63/63 |
| PropertyGrid / Collections / Layout7 | 30/30 · 30/30 · 15/15 |
| AXAML Import / Structural Editing | 38/38 · 85/85 |
| VSIX/VsHost / IPC | 15/15 · 4/4 |
| Broad Regression | 72/72 |
| LocalDB | 47/47 и дополнительная проверка привязки к реальным строкам |
| Generated Runtime Grid / Canvas | PASS · PASS |
| Preview Memory | 36/36 × 3 в независимых процессах |

Текущий Phase 7C runner включает 13 дополнительных проверок адаптеров и содержит 72 сценария. В IPC после 4/4 и в Broad после 72/72 зафиксированы предупреждения об очистке временных файлов. Все три процесса Memory Gate проверили закрытие DataGrid Preview и освобождение окон, контекстов и источников. Порог проверок и DataGrid timer lifecycle Phase 6B сохранены. Native UIA crash остаётся UNRESOLVED. Полная матрица пройдена до финальной корректировки видимости действия Inspector. После неё на итоговых бинарных файлах повторены Phase 8B, PropertyGrid, AXAML Import, Structural Editing и VsHost. [Матрица регрессии](../artifacts/universal-phase8b/matrix/results.json) · [Финальный повтор](../artifacts/universal-phase8b/final-verification/results.json) · [IPC](../artifacts/universal-phase8b/matrix/ipc.log) · [Broad](../artifacts/universal-phase8b/matrix/broad.log) · [SQL и память](../artifacts/universal-phase8b/matrix/localdb-memory.log)

### Производительность редактора колонок

Сравнение архивной 8A и 8B выполнено одним раннером и в одном окружении. Для каждого размера схемы сделано 5 прогревочных и 30 замеров. Интервал охватывает синхронное создание окна и модели на UI thread. Layout, отрисовка и обработка ввода находятся вне интервала.

| Колонки | Медиана, мс до → после | P95, мс до → после | Медиана аллокаций, байт до → после | GC Gen0 / Gen1 / Gen2 до → после | Пиковый working set, МиБ до → после |
|---:|---:|---:|---:|---:|---:|
| 5 | 4,95 → 5,06 | 29,85 → 8,24 | 471 680 → 484 304 | 1/1/0 → 0/0/0 | 157,4 → 156,9 |
| 20 | 4,34 → 5,03 | 14,18 → 7,29 | 489 096 → 523 808 | 2/2/1 → 0/0/0 | 161,0 → 168,2 |
| 50 | 5,28 → 5,77 | 10,67 → 10,07 | 518 712 → 601 416 | 1/0/0 → 1/1/0 | 179,0 → 186,1 |

Медиана выросла на 0,10–0,69 мс, аллокации — на 2,7–15,9%. P95 снизился в этой серии. GC и пиковая память относятся к измеренным интервалам и накопленному максимуму процесса соответственно. Общий P95 Inspector и Startup, форма с несколькими DataGrid, полный цикл Preview и Export требуют отдельных сравнительных измерений. [Замеры Column Editor](../artifacts/universal-phase8b/profile/summary.csv)

В запущенном Grid-приложении с шаблонной колонкой измерены смена набора и синхронный layout. Для каждого набора сделано 5 прогревочных и 30 замеров. На видимом участке во всех трёх случаях реализовано три визуальных строки. Сравнение с 8A для этого шаблона отсутствует, поскольку в 8A визуальная разметка ячейки ещё не поддерживалась. [Замеры по строкам](../artifacts/universal-phase8b/scale-current/rows-runtime.txt.metrics.csv)

| Строки | Медиана, мс | P95, мс | Медиана аллокаций, байт | GC Gen0 / Gen1 / Gen2 | Пиковый working set, МиБ |
|---:|---:|---:|---:|---:|---:|
| 10 | 10,20 | 63,40 | 1 662 528 | 4/2/1 | 173,0 |
| 100 | 6,37 | 29,08 | 1 664 392 | 4/2/0 | 212,7 |
| 1 000 | 5,64 | 29,12 | 1 677 264 | 5/3/1 | 250,7 |

## Изменённые файлы и оставшиеся границы

- Models/BindingFieldModel.cs, DesignerDocumentFileModel.cs и ItemTemplateDesign.cs — модель колонки и совместимый JSON.
- ViewModels/MainWindowViewModel.DataGridTemplates.cs, .ItemTemplates.cs, .Expressions.cs, .AxamlCollections.cs и MainWindowViewModel.cs — повторное использование редактора шаблонов, схема, привязки, экспорт и Undo.
- Views/DataGridColumnEditorWindow.axaml и .axaml.cs, Views/MainWindow.ItemTemplates.cs, MainWindow.axaml.cs, PropertyExpressionEditorWindow.cs — работа с колонкой и общий дизайнер шаблонов.
- Views/PreviewWindow.DataGrid.cs и PreviewWindow.axaml.cs — существующие native preview пути.
- DesignerSystem/AxamlRoundTrip/AxamlStyleValues.DataGrid.cs и AxamlPhase4Projection.cs, DesignerSystem/Metadata/PropertyExpressionProjection.cs — проверенные источники и безопасный Preview.
- smoke-tests/FormDesigner.ExportSmokeTests/Program.Phase8B.cs, Program.FunctionalParity.cs, Program.cs и smoke-tests/UniversalMetadata/Phase8BRuntimeProbe.cs.txt — целевые проверки. Проверка непрозрачности Phase 7D использует CompiledBinding и отдельно подтверждает сохранность содержимого исходного шаблона.

Следующие технические задачи — стабильная identity элементов DataGrid.Columns для структурного AXAML Undo/ACK, независимые настройки колонок для нескольких DataGrid на общем источнике, типизированный contract CommandParameter и дополнительные замеры под нагрузкой. Сохраняются открытые гейты UIA, физического DPI/DnD и установленного VSIX. Публичный Beta остаётся NOT READY.
