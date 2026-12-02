# Phase 7D. Сторонние компоненты и возможности Standalone и VSIX

Базовая ревизия — a596155. Использованы .NET 8 и Avalonia 11.1.1. Выбор компонента, Inspector, Toolbox, AXAML patch writer и Native Preview используют существующую архитектуру двух хостов.

**THIRD-PARTY CONTROLS & FUNCTIONAL PARITY — READY WITH CONDITIONS.** Структурная вставка, нативные снимки поддерживаемых типов и установка VSIX подтверждены в указанных ниже сценариях. Полная интерактивная матрица, стабильность запуска Generated Runtime и причина нативных сбоев UIA остаются открытыми.

| Критерий | Результат |
|---|---|
| AXN0002 STATUS | FIXED для проверенных вставок с генерируемым xmlns |
| NAMEGENERATOR COMPATIBILITY | PASS, сборка x:Class и x:Name, запуск AllInsertions |
| TOOLBOX PARITY | PASS, 64/64 карточки и пять поисковых запросов |
| STRUCTURAL EDITING COVERAGE | 56/64 без отдельного пакета, 57/64 с DataGrid |
| UNIVERSAL NATIVE PREVIEW | VERIFIED для восьми проверенных пользовательских типов |
| THIRD-PARTY CONTROL SUPPORT | PARTIAL, обнаружение, метаданные и проверенные сценарии LibraryButton и DataGrid |
| EREMEX SUPPORT | PASS на существующем пути плагина для двух типов. Вставка в AXAML и isolated native preview остаются вне подтверждённого объёма |
| INSTALLED VSIX VERIFICATION | VERIFIED для установки, запуска, распознавания, вставки DataGrid и CustomerCard, точного Undo/Redo и нативного снимка CustomerCard после согласия |
| PHYSICAL DPI/DND | NOT VERIFIED, тест выполнен через desktop automation при текущем масштабе |
| UIA CRASH STATUS | UNRESOLVED, два новых native Access Violation на одной инструкции |

## AXN0002 и сохранность AXAML

В отдельном проекте с x:Class и действующим Avalonia NameGenerator во вложенный элемент попало объявление xmlns. Компилятор вернул AXN0002 с указанием строки и позиции. Сбой воспроизведён до исправления. [Первый build](../artifacts/universal-phase7d/axn0002-first.log)

Writer проверяет namespace scope фактического места вставки. Совместимый префикс переиспользуется по XML URI и точной CLR-идентичности. Для новых объявлений проверяются коллизии между корнем, потомками и префиксами уже подготовленной правки. Свободный префикс объявляется на корне. Если default namespace в месте вставки отличается, новые элементы получают квалифицированное имя. Объявления из исходного файла сохраняются. В новом фрагменте x:Name остаётся директивой XAML даже при другом префиксе.

Операция возвращает одну группу text edits с исходным checksum. ACK, версия документа и обновление Source Map проходят по существующему протоколу. Проверены конфликт буфера, ACK после локального Undo, точное Undo/Redo с отдельными ACK, два компонента на одном префиксе, using: alias, затенение вложенной областью и исходник без xmlns:x. Writer удаляет созданное им объявление только при отсутствии употреблений. Обратная правка восстанавливает также форму самозакрывающегося исходного контейнера при проверенном совпадении результата. Более поздние конфликтующие изменения идут через обычный writer.

Исходник, вставка CustomerCard и вариант ещё с 14 новыми стандартными вставками скомпилированы с действующим NameGenerator. Вариант AllInsertions запущен. В Canvas проверены 16 нативных типов, включая исходный TextBlock, CustomerCard и DataGrid. [Сборки и runtime](../artifacts/universal-phase7d/namegenerator-final)

## Аудит и структурные операции

| Группа | Карточки из 21 оставшейся | Phase 7D |
|---|---|---|
| Items controls | Carousel, ComboBox, ItemsControl, Menu, TabControl, TabStrip, TreeView, ListBox | Вставка пустых нативных элементов. Плоские редакторы Items у шести типов |
| Текст, графика и ввод | Image, AccessText, ScrollBar | Вставка средствами общего pipeline. Image создаётся без URI |
| Кнопки с Flyout | DropDownButton, SplitButton | Вставка без Flyout. Существующее содержимое Flyout сохраняется |
| DataGrid | DataGrid | Вставка при подтверждённой runtime-сборке выбранного проекта. Поддерживаемые литералы колонок через Inspector |
| Специальный родитель | GridSplitter | Вставка отложена до адаптера соседних строк или столбцов |
| Сторонний плагин | Eremex.DataGridControl, Eremex.TextEditor | Существующие операции по доверенным дескрипторам. AXAML-вставка отложена |
| Demo и Minimal | Demo.GridControl, Minimal.HelloCard, Demo.DevButton, Demo.TreeList | Карточки сохранены. Поставляемых native runtime-зависимостей нет |

| Показатель | Phase 7C | Phase 7D |
|---|---:|---:|
| Базовые карточки Standalone / VsHost | 64 / 64 | 64 / 64 |
| Вставка без отдельного пакета в проекте | 43/64 | 56/64 |
| Структурная вставка при наличии пакета DataGrid | 43/64 (67,19%) | 57/64 (89,06%) |
| Вставка среди карточек с поставляемой runtime-зависимостью | 43/60 | 57/60 (95,00%) |
| Remove в поддерживаемом контексте | — | 58/64 по аудиту возможностей |
| Reorder в поддерживаемом контексте | — | 58/64 по аудиту возможностей |
| Reparent в поддерживаемом контексте | — | 58/64 по аудиту возможностей |
| Новые карточки с проверенным Remove | — | 14/14 в контролируемом сценарии |
| Новые карточки с проверенным Reorder | — | 14/14 в контролируемом сценарии |
| Новые карточки с проверенным Reparent | — | 14/14 из Canvas в Grid |

Grid, Canvas, StackPanel, DockPanel и WrapPanel используют прежние правила размещения. Expander и TransitioningContentControl добавлены к проверке свободного одиночного слота. Для шести коллекций использован действующий редактор Items и их нативные типы строк. Сценарии Add/Remove/Reorder и отказ при ItemsSource проверены отдельно. Вложенное меню, иерархический TreeView и нестандартный ItemTemplate требуют отдельного обхода дерева. Элементы коллекций проходят проверку родителя и writer. [Матрица 64 карточек](Phase7DFunctionalParity.csv)

58 карточек включают уже присутствующий в поддерживаемом дереве GridSplitter. Для Reorder нужен редактируемый родитель, для Reparent также проверяются целевой контейнер, namespace scope и занятость одиночного слота. Эти числа показывают возможности каталога при выполнении условий Source Map. Проверки полного цикла в Phase 7D покрывают 14 новых вставляемых карточек.

### DataGrid

Project discovery проверяет runtime-актив в выбранном target .deps.json, на диске или в точном каталоге восстановленного пакета из assets file. Вставка требует Avalonia.Controls.DataGrid. Она создаёт обычный DataGrid с именем, размерами и отключённой автогенерацией колонок. Designer не дописывает PackageReference или тему проекта.

В существующем Inspector у однозначно именованного DataGrid доступны уже заданные литералы Header, Width, SortMemberPath и CanUserSort у DataGridTextColumn/DataGridCheckBoxColumn. Редактор сохраняет исходные кавычки и экранирует значение. Колонки в проекции получают проверенные значения. Binding, ItemsSource и DataGridTemplateColumn остаются в AXAML. Изменение состава колонок, редактирование Binding колонок и подключение ресурсов DataGrid остаются отдельными задачами. JSON Designer сохраняет существующий редактор DataGrid, SQL и DLL BindingSource.

## Нативный Preview и ресурсы

Сервис получает точный тип и сборку из проектного каталога. В worker нет веток по именам fixture. В дополнение к трём типам Phase 7C проверены пять нативных типов: ResourceCard (Grid, Image, TextBlock, StaticResource, DynamicResource), StyledCard (пользовательский StyledProperty), NativeTextBox, NativeContent и собственный NativePanel. Проверки сверяют тип, потомков, размер PNG и контрольные пиксели. У ResourceCard подтверждены разные значения Light/Dark. Рендеринг изображения с внешним URI в этот тест не входит. [Снимки Phase 7D](../artifacts/universal-phase7d/phase7d-datagrid-results)

По запросу разрешённый worker читает литералы из App.axaml рядом с csproj через существующий каталог ресурсов. Поддержаны прямые Application.Resources и ThemeDictionaries. В App.axaml не выполняются App startup, Application.Styles, StyleInclude, ResourceInclude и пользовательская инициализация. Диагностика фиксирует использование Fluent и объём применённого контекста. Собственный скомпилированный AXAML компонента по-прежнему может использовать его шаблон и ресурсы. DataContext формы не передаётся.

Нативный тест Phase 7C проверяет TemplatedControl с собственным ControlTheme и TemplateBinding. Произвольный ControlTheme из App.axaml и темы, предоставляемые ResourceInclude, остаются за пределами загрузки контекста приложения. [Нативные проверки шаблона](../artifacts/universal-phase7d/final-matrix/phase7c.log)

При запросе снимка передаются ограниченные значения размеров, Margin, Alignment, Opacity, цветов, Text/Content, Padding, BorderBrush, BorderThickness, CornerRadius и FontSize. Для известных полей используются значения модели, где разрешена правка. Исходные выражения остаются в файле. Проектный StyledProperty попадает в запрос при наличии CLR-метаданных и соответствующего поля. Worker проверяет регистрацию, тип, поддерживаемый литерал и валидатор. Свойства произвольных объектов и методы IPC не передаёт. Inspector пользовательских свойств сохраняет правила Phase 7B. Изменение собственного Color-дескриптора подтверждено в worker, редактирование всех собственных свойств из Inspector не заявляется.

По умолчанию Designer остаётся в режиме метаданных. Разрешение выдаётся после явного запроса и привязано к текущему проектному снимку. Смена проекта и сброс разрешения отменяют запрос. Процесс принадлежит Designer, ограничен timeout и завершается после кадра. Код доверенного проекта выполняется с правами текущего пользователя. Ошибка возвращает диагностику и placeholder.

Общий диалог Standalone и VsHost показывает путь проекта, «Разрешить для открытого документа» и «Отмена». Фокус при открытии у «Отмены». Закрытие окна, Esc и отмена запроса возвращают `Cancelled`. Утверждение проверено в реальном диалоге, включая произвольную клавишу и явное подтверждение. [Тесты диалога](../artifacts/universal-phase7d/phase7d-consent.log)

## Сторонние библиотеки, плагины и экспорт

ProjectReference, PackageReference из выбранной цели и явно перечисленный runtime reference обнаруживаются по PE metadata. Toolbox показывает сборку, её версию, источник и идентификатор пакета, когда он доступен. Определение типов не запускает сборку и не исполняет их код. Поиск по всему NuGet cache отсутствует. Для автоматически обнаруженных сторонних компонентов сохранена консервативная вставка. Встроенный условный DataGrid и компилируемый LibraryButton проверены отдельно.

Текущий Plugin System и дескрипторы сохранились. Каталог плагинов поставляется в обоих хостах. Проверяются карточки Eremex, просмотр метаданных и существующий нативный путь. Для произвольного пакета Eremex в новом Preview worker и для физической AXAML-вставки Eremex отдельной приёмки нет. Лицензионные операции и распространение DLL не менялись.

Export использует существующие контракты зависимостей. Неподдерживаемый проектный тип блокирует Folder/ZIP до публикации. Подтверждённый контекст сборки VSIX используется для точечных правок открытого проекта. Обновление компонентов повторно читает доступные сборки. Тесты Phase 7C повторно проверяют DLL lock, замену сборки по одному пути и новый кадр без удержания прежнего worker.

## Идентификация и количественные показатели

| Показатель | Подтверждённое количество и область |
|---|---|
| Базовые карточки | 64 в каждом хосте, проверен порядок и пять поисковых запросов |
| Стандартные CLR-типы | 146/146 распознаны по квалифицированному имени, 67 имеют явный стандартный адаптер импорта |
| Распознанные проектные типы | 9 визуальных типов в ProjectReference fixture Phase 7B |
| Пользовательские типы с метаданными Inspector | 9 наборов метаданных в том же каталоге, UI Inspector проверен для CustomerCard |
| Пользовательские типы с подтверждённой редактируемостью исходного AXAML | 1, Width у CustomerCard |
| Вставляемые пользовательские типы | 2 подтверждённых сценария, CustomerCard и LibraryButton |
| Нативные пользовательские типы с проверенным кадром | 8, три из Phase 7C и пять из Phase 7D |
| Сторонние типы с проверенным runtime | 1 тип LibraryButton из тестовой внешней сборки в worker, 2 типа Eremex в действующем плагине, 1 пакетный DataGrid в AllInsertions |
| Базовые карточки только с placeholder | 4 Demo/Minimal без поставляемого runtime. Для динамического каталога количество зависит от проекта и его доверия |

AXAML Import использует единый Source Map, который отделяет проецируемые узлы от исходных property elements, шаблонов и неизвестного XML. Сохранность большого MainWindow.axaml, комментариев, Binding, Resources и Templates проверяется набором Phase 7A, AXAML Import и Structural Editing.

## Производительность и память

Один probe запускался попеременно в десяти новых Release-процессах на версию и хост после пробного запуска. Это холодный старт процесса с прогретой файловой системой, без открытия AXAML и проектного discovery. В ходе серии шли фоновые проверки. Значения приведены в миллисекундах, allocations усреднены для потока probe.

| Хост | Phase 7C Median / P95 | Phase 7D Median / P95 | Allocations 7C → 7D |
|---|---:|---:|---:|
| Standalone | 2 898,66 / 3 038,62 | 2 902,17 / 3 136,72 | 158,04 → 158,05 МБ |
| VsHost | 2 937,59 / 3 408,90 | 2 872,79 / 3 347,89 | 158,88 → 158,95 МБ |

P95 Standalone вырос на 98,10 мс, VsHost снизился на 61,01 мс. Прежний скачок не воспроизвёлся как однонаправленное изменение. Причина остаётся неустановленной. Данные не позволяют выделить вклад PluginLoader по отдельности. Повторный запуск в уже живом процессе, GC и пиковая нативная память старта отдельно не измерены. [Парные замеры](../artifacts/universal-phase7d/startup-7d/samples.json)

| Сценарий | 7C Median / P95, мс | 7D Median / P95, мс | Средние allocations 7C → 7D |
|---|---:|---:|---:|
| Registry, малая fixture | 14,55 / 22,66 | 14,99 / 18,96 | 1,39 → 1,39 МБ |
| Toolbox, малая fixture | 0,11 / 0,14 | 0,13 / 0,14 | 36,1 → 36,7 КБ |
| Поиск Toolbox | 0,04 / 0,04 | 0,04 / 0,06 | 9,1 → 9,1 КБ |
| AXAML Import, MainWindow | 99,15 / 235,62 | 117,19 / 276,63 | 48,69 → 52,43 МБ |
| Type Resolution, MainWindow | 1,05 / 7,89 | 1,16 / 8,22 | 279,5 → 279,5 КБ |
| Inspector, Button | 43,94 / 87,84 | 57,39 / 118,68 | 2,33 → 2,35 МБ |
| Inspector, MaskedTextBox | 97,37 / 128,38 | 165,77 / 463,53 | 12,57 → 12,62 МБ |
| Structural Insert, MainWindow | 704,67 / 771,58 | 812,74 / 940,61 | 319,21 → 324,56 МБ |
| Preview Refresh, MainWindow | 465,43 / 502,46 | 489,29 / 584,78 | 86,26 → 86,87 МБ |

Импорт и Toolbox измерены 20 раз после двух прогревов, Inspector и structural suite — по 30 раз после пяти прогревов. Результаты Inspector включают SelectSingleControl и layout. В серии MaskedTextBox высокий P95 остаётся риском. Результат получен под одновременной нагрузкой тестов. Подтверждённая причина замедления отсутствует. У MaskedTextBox за измеренные операции GC0/1/2 составили 25/25/0 → 24/24/1. Пиковый рабочий набор серии Inspector вырос с 1 039 до 1 664 МиБ, серии Structural — с 605 до 611 МиБ. Discovery для девяти типов занял 2,21 / 2,53 мс при 236 КБ на сканирование в 30 измерениях. [Импорт до](../artifacts/universal-phase7d/import-7c/samples.json) · [Импорт после](../artifacts/universal-phase7d/import-7d/samples.json) · [Inspector до](../artifacts/universal-phase7d/inspector-7c.json) · [Inspector после](../artifacts/universal-phase7d/inspector-7d.json) · [Структурные операции и GC](../artifacts/universal-phase7d/structural-7d.json)

Первый снимок одинаковой fixture занял 935,68 → 835,60 мс по одному наблюдению. В серии из 50 новых worker end-to-end Median/P95 — 837,56/901,64 → 826,50/1 001,08 мс, время внутри worker — 706,84/765,45 → 696,83/845,90 мс. Время синхронного dispatch — 2,19/2,73 → 2,26/2,76 мс. Средние allocations клиента — 111 → 110 КБ, пиковый рабочий набор — 103,59 → 103,86 МиБ. Нативная память worker и холодная загрузка ОС отдельно не измерены. PNG в этом сценарии — 2 012 байт. [Профиль снимков](../artifacts/universal-phase7d/preview-performance.json)

Preview Memory прошёл 36/36 в трёх новых независимых процессах с прежними критериями и живым временным SQL Server LocalDB на ранней сборке Phase 7D. Исправление жизненного цикла DataGrid timer из Phase 6B сохранено. [Первый Memory Gate и LocalDB](../artifacts/universal-phase7d/localdb-first)

На сборке до исправления интерфейса Preview процесс `datagrid-preview-checks` завершился с `0xC0000005` до Memory Gate. Существующий NativeCapture сохранил полный dump размером 551 911 909 байт, список модулей, метаданные и копию в evidence vault. SHA-256 обеих копий совпал с `4089060322a90eea2ea08a3847e9f863d02ab30f463a2d4faed9dfe1da315a20`. В `UIAutomationCore.dll` версии 7.2.19041.5794 на RVA `0x46455` инструкция `mov rax,[r10]` получила нарушение доступа при чтении `0xA600A4`. [Первый manifest](../artifacts/universal-phase7d/localdb-final/datagrid-preview-checks-capture/dump-manifest.json) · [Первый нативный стек](../artifacts/universal-phase7d/localdb-final/datagrid-preview-checks-capture/native-stack.log)

После закрытия тестового Visual Studio та же сборка прошла LocalDB 47/47 и Preview Memory 36/36 в трёх новых процессах. Отдельно проверены SQL BindingSource, сборка и запуск экспортированного проекта с реальными строками LocalDB. [Контрольный прогон](../artifacts/universal-phase7d/localdb-isolated-review.log)

На промежуточной сборке с видимой кнопкой Preview второй процесс Memory Gate завершился с `0xC0000005`. Дамп 572 408 042 байт сохранён в двух копиях. Проверенный SHA-256 `adba3ad70f5a9a8fbf93b4752acf27d299038b01b1aacbf7860893693529c715`. В том же модуле и по тому же RVA в R10 было `0xFEEEFEEEFEEEFEEE`. Владение объектом, точное имя функции и связь с историческим `ProviderCallouts::GetPatternProvider` остаются неустановленными. Оба отказа отражены в результатах. UIA — UNRESOLVED. [Второй manifest](../artifacts/universal-phase7d/localdb-preview-ui/memory-2-capture/dump-manifest.json) · [Второй нативный стек](../artifacts/universal-phase7d/localdb-preview-ui/memory-2-capture/native-stack.log)

## Регрессии и сборка

| Проверка | Результат |
|---|---|
| Release Solution и VSIX Packaging | PASS, 0 ошибок. Сохранено предупреждение SDK NU1603 |
| Phase 7D | 29/29, включая доступность кнопки в Inspector и реальный диалог согласия |
| Phase 7C | 72/72, прежние 59 и 13 новых проверок без обязательного пакета |
| Phase 7B, 7A | 17/17 и 17/17 |
| Phase 6C, 6B, 6A, 5G | 11/11, 44/44, 63/63, 85/85 |
| PropertyGrid, Collections, Layout7 | 30/30, 30/30, 15/15 |
| AXAML Import, Structural Editing | 38/38 после обновления трёх утверждений, 85/85 |
| Broad и Eremex | 72/72, включая существующие нативные проверки Eremex |
| VSIX/VsHost и IPC | 15/15 и 4/4 |
| SQL Server LocalDB | 47/47 на финальной сборке, проверены BindingSource и runtime экспорта с живой БД |
| Preview Memory | 36/36 × 3 на финальной сборке, независимые процессы с действующим LocalDB. Промежуточный отказ сохранён |
| Export Validation | PASS, в том числе отказ до публикации Folder/ZIP для неподдерживаемой зависимости |
| Generated Grid/Canvas | Оба варианта финального экспорта собраны и прошли контролируемые запуски по отдельности. В каждом проверены три нативных ItemTemplate, девять типов потомков, item DataContext, Binding и ресурсы Light/Dark. Сохранены таймауты предыдущих запусков и предупреждение net6.0 |
| NameGenerator | Исходник, CustomerCard и AllInsertions собраны и запущены, 16 проверенных нативных детей в AllInsertions |

[Release Solution](../artifacts/universal-phase7d/solution-consent.log) · [Первый полный прогон](../artifacts/universal-phase7d/final-matrix) · [Заключительная матрица](../artifacts/universal-phase7d/final-consent-matrix) · [Toolbox parity](../artifacts/universal-phase7d/parity-consent.log) · [Grid Runtime](../artifacts/universal-phase7d/runtime-final-grid-control/Grid-runtime.txt) · [Canvas Runtime](../artifacts/universal-phase7d/runtime-consent-direct/projects/Canvas-runtime.txt)

Финальные DLL из тестов совпадают по SHA-256 с DLL установленной сборки. Три независимых Memory Gate, LocalDB и запуск отдельного экспортированного приложения завершились кодом 0 после закрытия тестового Visual Studio. [Финальные прогоны LocalDB и памяти](../artifacts/universal-phase7d/localdb-consent.log)

Для воспроизведения новых smoke-тестов нужен Release smoke runner и собранный `Fixture.FunctionalParity.csproj` вместе с его проектными зависимостями и `.deps.json`. Запуск из корня репозитория принимает `--phase7d-checks <каталог fixture DLL> <новый каталог результатов>`. В испытаниях с UI использованы отдельные процессы через NativeCapture. Записи `ARTIFACT_CLEANUP_FAILED` относятся к очистке тестовых каталогов после завершения проверок. Эти каталоги сохранены рядом с логами.

## Первые отказы

- AXN0002 подтверждён до изменения writer. Первоначальный исходник и лог сохранены.
- Первый прототип smoke-теста запрашивал вставку без выбранного родителя в non-Canvas root. Исправлен тестовый документ. [Первый функциональный прогон](../artifacts/universal-phase7d/namespace-first.log)
- В расширенном прогоне 10/13 выявлены форма самозакрывающегося Canvas после Undo, seed-значения Image/DataGrid и лишние стартовые строки ListBox. В 25/27 оставалось несогласованное начальное Background у DataGrid. Для Image/DataGrid используются исходные defaults с размерами дескриптора. В режиме AXAML у новых ListBox и кнопок с Flyout начальная коллекция пуста. [10/13](../artifacts/universal-phase7d/review-7d.log) · [25/27](../artifacts/universal-phase7d/acceptance/phase7d.log) · [27/27](../artifacts/universal-phase7d/phase7d-datagrid.log)
- Первый NameGenerator-прогон с цепочкой ProjectReference не смог записать cache в obj исходной fixture. Изолированная сборка использовала те же предварительно собранные DLL как Reference и тот же NameGenerator. [Ошибка стенда](../artifacts/universal-phase7d/namegenerator.log)
- AXAML Import сначала завершился 35/38. Три проверки ожидали запрет редактирования плоских Menu, TreeView и TabControl. Утверждения обновлены под расширенный контракт с проверкой реальной строки коллекции и неизменного текста при открытии. Отказ для ItemsSource сохраняется отдельными проверками Phase 7D. [35/38](../artifacts/universal-phase7d/final-matrix/universal4a-checks.log) · [38/38 после обновления проверок](../artifacts/universal-phase7d/updated-4a.log)
- При контрольном запуске из ограниченной оболочки LocalDB не смог обратиться к конфигурации экземпляра. Основной прогон LocalDB использует отдельный экземпляр и файловую базу в каталоге Phase 7D. [Ошибка старта стенда](../artifacts/universal-phase7d/localdb-isolated-sandbox-first/database.log)
- В установленном VSIX кнопки Native Preview находились внутри скрытого контейнера Inspector. Кнопки перенесены в видимый Inspector. Они появляются при выборе подходящего проектного компонента и отсутствуют у обычных контролов. Native Preview запрашивает согласие, после отказа разрешение не сохраняется. [Регрессия UI](../artifacts/universal-phase7d/phase7d-preview-ui.log)
- Первый реальный диалог согласия показывал предупреждение без кнопок и принимал произвольную клавишу. Этот общий путь заменён явными действиями. Проверки отказа, закрытия, отмены операции и явного согласия выполнены на реальном диалоге обоих хостов через общий сервис. [Финальный smoke](../artifacts/universal-phase7d/phase7d-consent.log)
- В промежуточной матрице Phase 6B завершилась 43/44, Phase 6A — 62/63. WeakReference к окнам редакторов остались живы в контрольной точке. Заключительная матрица дала 44/44 и 63/63 соответственно. Причина промежуточного удержания не установлена. [Первый отказ Phase 6B](../artifacts/universal-phase7d/final-ui-matrix/universal6b-checks.log) · [Первый отказ Phase 6A](../artifacts/universal-phase7d/final-ui-matrix/universal6a-checks.log)
- В заключительной матрице обёртка Generated Runtime остановила Grid по общему лимиту 45 секунд, Canvas в этой матрице не запустился. По отметкам `StartedUtc` и `LAUNCHED` NativeCapture потратил 43,5 секунды на подготовку и проверку уже сохранённых дампов. Контрольная обёртка в отдельном каталоге даёт 120 секунд на весь процесс, при этом NativeCapture ограничивает само приложение 30 секундами. Исходный сценарий, код приложения и репозиторный скрипт сохранены. [Первый таймаут](../artifacts/universal-phase7d/final-consent-matrix.log) · [Диагностика запуска](../artifacts/universal-phase7d/final-consent-matrix/runtime-Grid-capture)
- С отдельным лимитом подготовки оба приложения стартовали, затем достигли 30-секундного лимита NativeCapture без нового дампа. При запуске без отладчика Canvas прошёл, Grid сначала достиг лимита 45 секунд. Контрольный Grid из ранее проверенного прогона и изолированный Grid из финального экспорта прошли с тем же probe. Исходные файлы и `.csproj` Grid совпали по SHA-256. Точная причина intermittent timeout остаётся открытой. [Результаты с NativeCapture](../artifacts/universal-phase7d/runtime-consent-budget/results.json) · [Запуск без отладчика](../artifacts/universal-phase7d/runtime-consent-direct/results.json) · [Сравнение исходников Grid](../artifacts/universal-phase7d/runtime-final-grid-control/source-comparison.json)

## Ручная приёмка

Сборку Phase 7D установили в отдельный профиль Visual Studio 2022 `Codex7D20261202`. SHA-256 четырёх проверенных файлов установленного пакета совпали с VSIX. На первом запуске команда отсутствовала. После обновления конфигурации и повторного запуска отдельного профиля команда открыла AXAML из `Phase7DIsolated`. VSIX запустил VsHost из каталога установленного расширения и установил IPC. В Toolbox видны DataGrid, Eremex.DataGridControl, CustomerCard и LibraryButton. [Сверка файлов](../artifacts/universal-phase7d/installed-hashes.json) · [Журнал моста](../artifacts/universal-phase7d/installed-interactive-bridge.log)

Перетаскивание DataGrid из Toolbox добавило `DataGrid2` в Canvas. VS применил одну текстовую правку, VsHost подтвердил версию 2. Сохранённый файл содержит новый элемент и Canvas.Left/Top. Diff показывает только область вставки у конца Canvas. Проект повторно собран с включённым NameGenerator, без ошибок и предупреждений. После закрытия тестового VS процессы этого VS и его VsHost завершились. [Diff AXAML](../artifacts/universal-phase7d/installed-axaml.diff) · [Сборка](../artifacts/universal-phase7d/installed-axaml-build.log)

В копии `Phase7DCustomer` при открытом VsHost собран одноимённый CustomerCard из исходников проекта. «Обновить компоненты» показало его отдельно от CustomerCard из Reference DLL. Два изменения одной транзакции добавили `xmlns:project2` на корень и элемент в Canvas. Исходный `project`, комментарий и `x:Name` существующего TextBlock сохранены. После Apply и Ctrl+S проект собрался с NameGenerator. Undo и Redo через Designer с ACK версий 4 и 5 дали точное совпадение SHA-256 исходного и вставленного файлов соответственно. [Журнал моста](../artifacts/universal-phase7d/installed-customer-bridge.log) · [Сравнение AXAML](../artifacts/universal-phase7d/installed-customer-axaml.diff) · [SHA-256](../artifacts/universal-phase7d/installed-customer-checksums.json) · [Сборка](../artifacts/universal-phase7d/installed-customer-axaml-build.log)

Сборка с исправленным запросом согласия повторно установлена в тот же профиль. SHA-256 четырёх файлов совпали с упакованным VSIX. На выбранном CustomerCard до согласия виден placeholder. Пользователь явно разрешил Preview, после чего на Canvas появился нативный кадр с диагностикой 96 DPI и Fluent. Сброс разрешения вернул placeholder. Сохранённый AXAML сохранил SHA-256 после снимка, тестовые Visual Studio и VsHost завершились. [Финальные хеши](../artifacts/universal-phase7d/installed-consent-hashes.json) · [Журнал моста](../artifacts/universal-phase7d/installed-consent-bridge.log) · [Наблюдения](../artifacts/universal-phase7d/installed-consent-observations.json)

Правка колонок, нативные кадры дополнительных типов, ресурсы Light/Dark и обновление кадра после пересборки подтверждены автоматическими проверками. Для полной интерактивной приёмки остаются сценарии со свойствами, переключением темы, обновлением кадра после пересборки и физическим DPI.

1. В отдельном профиле открыть собранный Avalonia-проект под .NET 8 и AXAML с x:Class. Сравнить Toolbox, открыть дерево исходного AXAML и Inspector выбранных стандартного, проектного и стороннего типов.
2. Использовать документ без декларации namespace CustomerCard, оставив занятый префикс `project`. Перетащить CustomerCard в Canvas и применить. Убедиться, что объявление нового префикса находится на корне, существующий префикс и существующие `x:Name` сохранены. После ACK сохранить файл и собрать с NameGenerator.
3. Изменить Width/Height CustomerCard и Header уже существующей текстовой колонки DataGrid. После каждой операции сверить выбранный объект, ACK и минимальный diff. Выполнить Undo/Redo и проверить точное возвращение исходного текста.
4. Запросить снимок CustomerCard и разрешить выполнение кода только для тестового проекта. Сверить внешний вид, применить Width и параметры Light/Dark, сбросить доверие. Изменить исходный UserControl, пересобрать проект, обновить компоненты и сверить новый кадр.
5. Проверить перетаскивание и позиционирование при 100%, 125% и 150% DPI. Закрыть Designer во время снимка и убедиться в завершении принадлежащего ему worker, затем закрыть тестовый VS и сверить сохранённый AXAML.

## Изменённые файлы и оставшиеся работы

- AXAML: AxamlInsertionNamespaces, AxamlPatchWriter.Structure, AxamlStructuralPolicy, AxamlRoundTripModels, AxamlImportService, AxamlTypeRecognition, ProjectAssemblyDiscovery, AxamlStyleValues и AxamlPhase4Projection.
- Native Preview: NativePreviewProtocol, NativePreviewWorker, MainWindow.axaml, MainWindow.NativePreview, StandaloneDesignerHostServices и существующая PE metadata инспекция.
- Toolbox и редактирование: ToolboxItem, MainWindowViewModel и его файлы AxamlStructure, AxamlCollections, StandardItems, ProjectComponents, а также FormStyleEditorWindow.
- Тесты: Program.FunctionalParity, Program.ProjectControls, Program.Universal4A, регистрация сценария в smoke runner и контролируемый FunctionalParityFixture.

Phase 7E может расширить редактирование колонок и шаблонов, разработать отдельный контракт GridSplitter и проверить проектные темы и пакеты со сложными runtime-зависимостями. Пакеты с неподтверждёнными правами и произвольная загрузка приложения остаются вне этого Preview.

До полной приёмки нужны повторные изолированные замеры P95 Inspector, разбор нового UIA dump, интерактивная матрица DPI и сценарии сторонних пакетов с их реальными темами и runtime. Исторический intermittent `Nested_ComboBox` остаётся без установленной причины.
