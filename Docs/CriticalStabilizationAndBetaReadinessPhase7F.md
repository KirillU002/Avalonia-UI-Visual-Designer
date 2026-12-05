# Phase 7F — критическая стабилизация и готовность Beta

**CRITICAL STABILIZATION: READY WITH CONDITIONS. PUBLIC BETA: NOT READY.**

Работа начата с чистой `main` на `b9fdda1`. Исправлена гонка в проверке `Nested_ComboBox`. Публичный Beta остаётся заблокирован до решения по нативному AV и завершения обязательной приёмки. Новых возможностей дизайнера в этой фазе нет.

| Критерий | Статус |
|---|---|
| NESTED_COMBOBOX STATUS | FIXED для воспроизведённой ошибки теста |
| AXAML IMPORT STABILITY | 38/38 в финальной матрице |
| UIA CRASH STATUS | UNRESOLVED |
| PROPERTYGRID PERFORMANCE | UNRESOLVED |
| STARTUP PERFORMANCE | Исторические скачки P95 · UNRESOLVED |
| MEMORY STABILITY | 36/36 × 3 в изолированной серии · первый 32/36 сохранён |
| INSTALLED VSIX ACCEPTANCE | Частично подтверждена · см. матрицу |
| PHYSICAL DPI/DND | NOT VERIFIED |
| BETA PACKAGING | 12/12, native snapshots 20/20 |
| PUBLIC BETA READINESS | NOT READY |

## Хронология известных отказов

| Этап | Наблюдение |
|---|---|
| 4A | Добавлен AXAML Import suite. Первый дефект явного default был исправлен в writer. После исправления 38/38. |
| 4D–4E | Зафиксирован исторический `UIAutomationCore.dll → ProviderCallouts::GetPatternProvider`. Контролируемый reproducer отдельно подтвердил удержание Window внешним UIA client. Связь между retention и AV осталась неизвестной. |
| 6B | `UNIVERSAL4A_Nested_ComboBox` впервые дал 37/38 при других оконных прогонах. Исправление таймера DataGrid в Legacy Preview относится к другому defect и сохраняется. |
| 6C | Legacy_CancelledOwnerClose остался отдельным эпизодом. Тесты item template и binding прошли. |
| 7A | Повторился `Nested_ComboBox` с тем же assertion после 80 мс. Последовательный запуск 38/38 сохранён отдельно. |
| 7B–7C | Проблема перенесена в backlog. Проектный контекст, discovery и worker не получили подтверждённой связи с отказом. |
| 7D | Два новых full dumps `0xC0000005` на одном RVA. Дополнительно наблюдались таймауты проверки запуска экспортированного runtime. |
| 7E | AXAML Import 37/38 с тем же exception. Зафиксирован компромисс Inspector allocations/P95 и исправлено предварительное ожидание тестового forensic launcher. |

[4A](UniversalControlsAndPropertiesPhase4A.md) · [4D](UniversalControlsAndPropertiesPhase4D.md) · [4E](UniversalControlsAndPropertiesPhase4E.md) · [6B](UniversalControlsAndPropertiesPhase6B.md) · [6C](UniversalControlsAndPropertiesPhase6C.md) · [7A](UnifiedToolboxAndControlRecognitionPhase7A.md) · [7B](ProjectAwareControlDiscoveryPhase7B.md) · [7C](NativePreviewAndStructuralEditingPhase7C.md) · [7D](ThirdPartyControlsAndFunctionalParityPhase7D.md) · [7E](FinalFunctionalParityAndStabilizationPhase7E.md)

## Nested_ComboBox · воспроизведение и исправление

Для 6B, 7A и 7E оригинальные журналы фиксируют `InvalidOperationException: Combo item not attached to popup visual tree.` в `RunUniversal4AChecks`, следующий тест использует TreeView, предыдущий — `Nested_Menu`. Это журналы финальной матрицы соответствующей фазы, отдельной сборки DLL или снимка всех окон в момент каждого исторического отказа нет. До проверки Native Popup уже прошли точечная правка Content и Undo с проверкой исходного текста. Для исторических запусков события Dispatcher, значения модели, источник изменения фокуса и активные UIA clients в момент отказа не записаны. Исторический `Legacy_CancelledOwnerClose` имеет другой контракт проверки и отдельно **UNRESOLVED**.

В Phase 7F исходный suite на архивном runner дал 38/38, изолированный старый тест на тех же битах продукта — 30/30. В диагностическом режиме после `DropDownOpened` создавалось второе окно того же процесса. Старая проверка впервые дала 1/3, затем в заранее назначенной серии **4/30**. Все 26 красных трасс содержат `combo.opened → window.deactivated → combo.closed → after.wait`. Пример зафиксировал нативный `PopupRoot` на 5,6 мс, ширину элемента 318, деактивацию на 20,8 мс и закрытие на 42,3 мс. К моменту проверки root уже был пуст. Сохранились один импортированный элемент, SelectedIndex −1, выбранный `Child`, три записи Source Map и доступ к UI Dispatcher. В контролируемой серии не запрашивался отдельный UIA client. Состояние сторонних клиентов не измерялось.

Подтверждена гонка в test harness: чтение visual tree после фиксированного ожидания недостаточно, когда открывшийся ComboBox штатно закрывается раньше наблюдения. Тест подписывается на событие открытия и при необходимости на layout дочернего элемента. Он требует подключённый visual root и ненулевую ширину в период открытого popup, затем использует зафиксированный факт. Закрытие до того, как элемент прошёл layout, остаётся ошибкой. Проверяются исходные Content, FontStyle, индекс и после быстрого закрытия — неизменность коллекции и отцепление того же контейнера. Production ComboBox, импортер и политика popup сохранены. [Popup API](https://api-docs.avaloniaui.net/docs/P_Avalonia_Controls_Primitives_Popup_IsLightDismissEnabled) · [Исходный тест](../artifacts/universal-phase7f/import-baseline.log) · [Первый красный](../artifacts/universal-phase7f/lite-deactivate.log) · [Старая серия](../artifacts/universal-phase7f/combo-baseline-deactivate.log) · [30 обычных](../artifacts/universal-phase7f/combo-final-normal.log) · [30 быстрых закрытий](../artifacts/universal-phase7f/combo-final-close.log)

На исправленном runner повторён тот же управляемый сценарий с другим окном · **30/30**, в 28 сериях прослежено закрытие до прежней контрольной точки. По **30/30** выполнено после полного AXAML Import, Collection Editor и после отдельных трёхцикловых прелюдий Imported Preview, Multi Form и UIA с owned client. Также успешно завершились **30 независимых процессов** по одной проверке. Порядок задан скриптом, случайного seed нет. Эта серия подтверждает исправление наблюдаемой гонки. Для каждой исторической машины источник деактивации остаётся неизвестным. [Серия с деактивацией](../artifacts/universal-phase7f/combo-contexts/focus.log) · [Прелюдии](../artifacts/universal-phase7f/combo-contexts/results.csv) · [Независимые процессы](../artifacts/universal-phase7f/combo-independent/results.csv)

Для воспроизведения после Release-сборки smoke runner укажите режим `--phase7f-combo 30 focus`. Режим `close` закрывает popup сразу после подтверждённого layout, `normal` соответствует основному тесту. Дополнительный аргумент `after-import`, `after-collections`, `after-preview`, `after-multiform` или `after-uia` запускает выбранную прелюдию в том же процессе. Без заданного каталога использующие UIA runner прелюдии пишут свидетельства в отдельный каталог с уникальным идентификатором. После этого изменения runner пересобран, финальный Import ещё раз дал 38/38, прелюдия Imported Preview и три ComboBox-проверки прошли. [Финальный Import](../artifacts/universal-phase7f/terminal-confirmation/final-import.log) · [Проверка уникального каталога](../artifacts/universal-phase7f/terminal-confirmation/final-prelude.log)

## Native UI Automation и forensic

Хеши обоих оригинальных full dumps Phase 7D и обеих копий в vault проверены. Phase 7E заново проанализировала те же файлы. Сравнение в 7F обнаружило совпадение адреса интерфейса `IRawElementProviderSimple` с напечатанным аргументом первого нативного кадра в обоих дампах. Раскрутка x64 не подтверждает, что инструкция читала этот интерфейс или что именно он удерживался чужим клиентом.

| Факт | Первый dump | Второй dump |
|---|---|---|
| Сценарий | Последний checkpoint Legacy SQL DataGrid | Memory Gate, UI Dispatcher внутри `NativeItemsUiWait` после Legacy-циклов |
| Instruction | `0xC0000005`, `UIAutomationCore.dll` 7.2.19041.5794, RVA `0x46455`, `mov rax,[r10]` | Та же инструкция, RVA и версия |
| Ошибочный регистр | R10 = `0xA600A4` | R10 = `0xFEEEFEEEFEEEFEEE`, исключение сообщает чтение `0xFFFFFFFFFFFFFFFF` |
| Поток и стек | TID 79044, CLR видит поток, в нём нет managed кадров. Отдельный UI-поток в DispatchMessage. | TID 72924, CLR видит поток, в нём нет managed кадров. Отдельный UI-поток во вложенном GetMessage. |
| COM и peers | Два слабых CCW, refcount 0, уникальные managed roots для узлов не найдены. Напечатан интерфейс `0000022AACCBFEA0`. | Один слабый CCW, refcount 0. В roots есть цепочка compositor → PreviewWindow → WindowAutomationPeer → RootAutomationNode. Напечатан интерфейс `000002614755FD20`. |
| Window | Три PreviewWindow в heap | Три PreviewWindow в heap |

Совпадение fault site и формы стека подтверждено. В обоих нативных стеках есть последовательность из UIAutomationCore, затем системные вызовы. Публичные символы показывают ближайшие экспортированные имена со смещением. Связь с историческим `ProviderCallouts::GetPatternProvider`, активный HWND, источник освобождения и точный владелец COM reference остаются **UNRESOLVED**. Число объектов в heap не устанавливает число активных окон. Изменения AutomationPeer, COM, GCHandle или Dispatcher без такого доказательства не обоснованы. [Phase 7E forensic](FinalFunctionalParityAndStabilizationPhase7E.md#ui-automation-и-forensic-diagnostics) · [Сверка файлов](../artifacts/universal-phase7f/uia-dump-audit-final.json) · [Минимальный reproducer retention](Phase4EUiAutomationRetentionReproducer.md)

NativeCapture остаётся активным в оконных регрессиях и создаёт уникальные папки с журналом, модулем, версией Windows и SHA-256 при AV. Активность owned UIA client и его завершение учитываются отдельно. Исторические dump, heap и архивные копии остаются в локальном vault. Upstream issue целесообразен после воспроизведения того же AV вне Designer с символизацией. Минимальный reproducer из 4E подходит для наблюдения retention. Его сценарий не воспроизводит два AV.

Сравнение выполнено на Windows 10 build 19045, .NET 8.0.32 и Avalonia 11.1.1. Для TextBox, ComboBox, ContextMenu и Flyout проведено по 20 циклов в каждом режиме в отдельных процессах. Без запуска нашего UIA client все четыре серии дали 0 удержанных окон. С owned client каждая серия дала 20/20 живых WeakReference до STOP, затем 0/20 после выхода клиента и GC. Ambient clients отдельно не перечислялись. Минимальная проба завершила все 160 циклов и вышла из Dispatcher и процесса. Исторический AV в этих условиях **NOT REPRODUCED**, общий статус причины **UNRESOLVED**. Первая попытка запуска пробы получила отказ доступа к служебному pipe до запуска target, журналы сохранены. [Без owned client](../artifacts/universal-phase7f/minimal-final-no-owned-client/results.json) · [С owned client](../artifacts/universal-phase7f/minimal-final-owned-client/results.json) · [Первый отказ запуска](../artifacts/universal-phase7f/minimal-no-owned-client.log)

Сцены PreviewWindow, DataGrid, Collection Editor и PropertyGrid вошли в оконные и memory-прогоны Designer. Прелюдия UIA завершила принадлежащего тесту клиента и освободила окна перед тем, как в том же процессе проверился ComboBox. В VsHost наблюдался штатный disconnect и выход после закрытия тестового Visual Studio. Worker завершил 20 процессов после формирования снимка. Отдельная серия интенсивных UIA callbacks во время завершения установленного VsHost и внутри worker отсутствует. [Прелюдия UIA](../artifacts/universal-phase7f/combo-contexts/after-uia-stress/result.json) · [Lifecycle VsHost](../artifacts/universal-phase7f/installed-vshost.log)

## Inspector и Startup

В 7E одновременно снизились metadata и суммарные allocations, вырос P95 повторного выбора. Код разворачивает Inspector на новом selection через одну область `Selection.Changed`, собирает descriptors и Value Source и синхронизирует существующие представления строк. Выгода кэша обнаружена в `InspectorMetadataLookup`. Этапы `InspectorVisualProjection`, `InspectorRecycledBindings`, Measure/Arrange и прочие synchronous selection work рассматриваются отдельно. В старом парном профиле Button среднее `RefreshPropertyInspector` почти совпадало (23,90 → 23,84 мс), а `Selection.Changed` выросло (48,09 → 55,28 мс). Это недостаточно для причинной связи с caching.

Сопоставление использует один профилирующий runner с одинаковым SHA-256, три сборки Designer и по 30 измерений каждого режима и типа после пяти разогревочных. Первый выбор выполняется после подготовки нового документа в прогретом процессе. Selection включает синхронные операции UI-потока. Layout измерен по длительности `UpdateLayout`. Число внутренних Measure/Arrange не подсчитывалось. Для каждого режима и типа получилось ровно по одному `RefreshPropertyInspector` и `InspectorVisualProjection` на измерение. Дублированного refresh в этой серии нет.

| Контрол | Первый выбор Median/P95, мс · 7D → 7E → 7F | Повторный Median/P95, мс · 7D → 7E → 7F | Повторные аллокации, MiB · 7D → 7E → 7F |
|---|---:|---:|---:|
| Button | 69,93/102,92 → 73,00/115,22 → 73,43/98,71 | 71,37/116,54 → 76,50/102,94 → 69,17/134,46 | 2,237 → 1,999 → 1,999 |
| TextBox | 64,73/129,57 → 68,47/103,85 → 65,84/147,17 | 56,82/86,55 → 65,49/111,44 → 64,11/147,26 | 1,751 → 1,476 → 1,477 |
| MaskedTextBox | 145,67/212,39 → 131,40/193,41 → 149,15/211,21 | 141,14/204,33 → 127,07/164,64 → 134,80/216,31 | 12,039 → 11,709 → 11,709 |
| ComboBox | 105,19/162,79 → 93,21/136,83 → 87,14/117,56 | 105,28/167,74 → 88,25/129,35 → 86,73/166,95 | 4,637 → 4,391 → 4,392 |
| DataGrid | 113,63/171,87 → 84,97/138,81 → 84,10/122,69 | 116,63/170,91 → 89,99/130,28 → 82,62/146,95 | 5,239 → 4,888 → 4,886 |
| Calendar | 146,34/198,81 → 119,98/174,40 → 124,03/190,53 | 130,80/197,81 → 108,17/189,35 → 114,28/169,02 | 9,812 → 9,524 → 9,526 |

Архив 7E в новом окружении показал более низкий P95 повторного выбора на пяти из шести контролов. Между 7E и 7F код Inspector совпадает, его аллокации практически совпали, а P95 изменился в обе стороны. Выгода от metadata cache воспроизводится. Причинная связь со старым ростом P95 не установлена. Для Button и MaskedTextBox средние аллокации этапа metadata снизились с 286,1/430,0 до 41,6/72,8 KiB. В 7F этот этап занял 0,07/0,11 мс, визуальная проекция — 7,53/15,07 мс, layout — 7,04/58,99 мс. Среднее синхронное время выбора с остальными этапами составило 67,35/88,42 мс. Время проекции и layout заметнее экономии времени поиска метаданных. Устойчивый локальный выигрыш P95 не доказан, поэтому оптимизация оставлена открытой. GC по поколениям, время выбора и layout для каждого типа приведены в результатах. Отдельный профиль пользовательского UserControl отсутствует. [Сравнение трёх сборок](../artifacts/universal-phase7f/inspector/summary.csv)

Одинаковая проба Startup чередовала три сборки. На каждый хост и сборку выполнены один разогревочный и десять измеряемых независимых процессов, 60 измерений. UI-таймер заканчивается после `SetupWithLifetime` и создания каталога из 64 карточек. Wall time включает старт и выход процесса. N=10 позволяет сравнить медиану и максимум. Вложенное разбиение загрузки plugins, Registry и первого видимого кадра этой пробой не измерялось. Дисковый кэш ОС оставался доступным. Время первой пробы UI отдельно составило 10,39/11,20/8,61 с для Standalone и 1,74/1,85/1,79 с для VsHost. По одному первому значению причину скачков определить нельзя.

| Хост | UI Median, мс · 7D/7E/7F | UI максимум, мс · 7D/7E/7F | Wall Median, мс · 7D/7E/7F |
|---|---:|---:|---:|
| Standalone | 1698,6 / 1708,3 / 1694,1 | 1810,5 / 2062,8 / 1959,3 | 1834 / 1849 / 1828 |
| VsHost | 1670,2 / 1706,7 / 1685,1 | 1982,0 / 1888,6 / 1991,9 | 1801 / 1840 / 1810 |

Отдельный проектный профиль дал median 1,97 мс и P95 2,19 мс на 30 сканированиях девяти типов. В установленном VsHost от запроса подключения до IPC connected прошло 2,14 с. Это одиночная наблюдаемая точка, включающая ожидание запуска хоста. Историческая причина редких медленных запусков остаётся **UNRESOLVED**. [Startup 7F](../artifacts/universal-phase7f/startup/summary.csv) · [Наблюдения](../artifacts/universal-phase7f/startup/samples.csv) · [Project Discovery](../artifacts/universal-phase7f/matrix/phase7b.log)

## Установленный VSIX и физический ввод

Developer VSIX и self-contained кандидат проверяются раздельно. Для расширенной ручной матрицы применяется [существующий checklist](Phase7EManualAcceptanceChecklist.md). Настроена отдельная копия Avalonia-проекта с двумя AXAML, UTF-8 BOM, привязкой, стилем, ресурсом, клиентским CustomerCard и DataGrid dependency. Копия собрана с NameGenerator. Автоматический smoke VsHost учитывается только в транспортной матрице.

Release developer VSIX установлен в отдельный профиль `Codex4F20261117`. Три SHA-256 bridge, VsHost и Designer совпали. В установленном Visual Studio открыты `Simple.axaml` и `MainWindow.axaml`, изменены `AccentBrush` и `Button.verify.Padding`, переданы две правки с ACK версии 2. Сравнение подтверждает ровно два изменённых значения, UTF-8 BOM, 10 CRLF, сохранность комментария, Binding, DynamicResource и остальных байтов. VS Undo восстановил исходный SHA-256, Redo восстановил SHA-256 отредактированного файла. Во втором AXAML синтетический Drag & Drop добавил `DataGrid1` в Canvas. Подтверждены ACK версии 5 и успешная сборка из меню VS. Второе решение с пользовательскими изменениями не затрагивалось. [SHA-256 пакета](../artifacts/universal-phase7f/installed-hashes.json) · [Bridge и ACK](../artifacts/universal-phase7f/installed-bridge.log) · [Сессии и завершение VsHost](../artifacts/universal-phase7f/installed-vshost.log) · [Точная сверка](../artifacts/universal-phase7f/installed-acceptance.json)

| Сценарий в установленном расширении | Результат |
|---|---|
| Установка, запуск, два AXAML и переключение с сохранением | PASS |
| Toolbox | PASS для поиска LibraryButton и DataGrid, полного сравнения списка интерактивно нет |
| Project Component Discovery | PASS, каталог из 20 проектных записей, CustomerCard и LibraryButton видимы |
| PropertyGrid | PASS, выбран DataGrid1, видны Width, Height и координаты |
| Binding Editor | NOT VERIFIED, соседний Binding сохранён при правке |
| Resource Editor | PASS, AccentBrush Red → Blue |
| Style Editor | PASS, Padding 4 → 6,6,6,6. Некорректный ввод отклонён. |
| Стандартная вставка | PASS на DataGrid, остальные типы отдельно не проверены |
| Пользовательский и сторонний контрол | PASS для discovery и CustomerCard metadata placeholder. Вставка обоих NOT VERIFIED. |
| DataGrid columns | NOT VERIFIED |
| Native Preview с разрешением в установленном VSIX | NOT VERIFIED, до разрешения наблюдался placeholder |
| Remove, Reorder, Reparent | NOT VERIFIED интерактивно |
| Undo и Redo | PASS в буфере VS для style/resource patch |
| Сохранение AXAML и сборка проекта | PASS, включая сборку после DataGrid |
| Сборка и обновление компонентов | PASS, повторное обнаружение 20 записей. Смена содержимого DLL не проверялась. |
| Закрытие Visual Studio | PASS, завершились тестовый devenv и принадлежащий ему VsHost |

**PHYSICAL DPI/DND: NOT VERIFIED.** При масштабе рабочей области 100% синтетический перенос DataGrid сохранил Canvas.Left 697 и Canvas.Top 344, соответствующие видимой координате относительно начала формы. В checklist добавлены ожидаемые результаты и артефакты диагностики для физического дисплея при 100%, 125%, 150% и при переносе окна между дисплеями.

## Native Preview, исходный AXAML и IPC

Оба финальных self-contained пакета выдали восемь типов из доверенных тестовых сборок, включая CustomerCard, AccountBadge, LibraryButton, ResourceCard, StyledCard, NativeTextBox, NativeContent и NativePanel. В каждом пакете ещё два кадра охватили тёмный вариант CustomerCard с изменением Width и тёмный ResourceCard. Проверялись валидный PNG, размер, ожидаемый native type, дочерние визуалы у соответствующих fixtures и выход worker по собственному PID. Все 20 ответов прошли, при запуске использовались bundled CoreCLR и очищенный PATH. Полный сценарий согласия, сброса, отмены и placeholder покрывается групповыми тестами Phase 7C/7D. В рабочем режиме пользовательское разрешение предшествует запуску. Worker исполняется с правами текущего пользователя. [Фактические ответы worker](../artifacts/universal-phase7f/package-workers.json)

Текстовые проверки прежних редакторов покрывают Open/Save без изменений, соседние комментарии, mixed prefixes, Templates, Styles, Bindings и unknown attributes. Phase 7E целенаправленно покрывает exact ACK Undo удаления и 100 циклов. Phase 4C покрывает структурный Insert, Remove, Reorder, Reparent, Undo и Redo чётко заданных fixtures. Сохранность UTF-8 BOM и CRLF подтверждена реальным VS на Simple.axaml. NameGenerator собрал и запустил GridSplitter. Старый контракт корневых namespace и AXN0002 дополнительно имеется в Phase 7D suite. [Текстовая сверка](../artifacts/universal-phase7f/installed-resource-style.json) · [NameGenerator](../artifacts/universal-phase7f/namegenerator.log)

Smoke IPC проверяет отложенный и повторный ACK, актуальные version/checksum, закрытие, disconnect без повтора patch и восстановление. Исторический timeout до старта runtime имел установленную причину в общем бюджете harness: forensic preflight мог занять около 43,5 с. Внутренние таймауты после появления target PID отдельно остаются **UNRESOLVED**. [Описание таймаутов 7E](FinalFunctionalParityAndStabilizationPhase7E.md#ipc-таймауты-и-память)

## Память, регрессии и сборка

| Проверка | Результат |
|---|---|
| Release Build Solution | PASS, предупреждения NU1603 об SDK Analyzers |
| Beta package | 12/12, два Windows x64 self-contained пакета |
| Первые и целевые проверки Phase 7F | Архивный 4/30 при деактивации, финальный 30/30 normal и 30/30 explicit close |
| AXAML Import | 38/38 |
| Native Preview Packaging | 20/20 кадров |
| Phase 7E / 7D / 7C | 4/4 · 29/29 · 72/72. Указанные в задании 59 проверок относятся к раннему набору Phase 7C. |
| Phase 7B / 7A | 17/17 · 17/17 |
| Phase 6C / 6B / 6A / 5G | 11/11 · 44/44 · 63/63 · 85/85 |
| PropertyGrid / Collections / Layout7 | 30/30 · 30/30 · 15/15 |
| Structural Editing / VSIX-VsHost | 85/85 · 15/15 |
| Broad / IPC | 72/72 в полном контрольном запуске · 4/4 отдельно |
| LocalDB / Preview Memory | 47/47 · 36/36 × 3 в изолированной серии |
| Generated Grid и Canvas Runtime | PASS оба, 3 ItemTemplate владельца, контекст данных, Light/Dark, 9 дочерних нативных типов |
| NameGenerator | PASS · реальный GridSplitter изменил ширину трека 146 → 156 и 146 → 136 |

Первый полный Broad дал 68/72. Три проверки получили `UnauthorizedAccessException` в `NamedPipeClientStream.TryConnect`, ещё одна читала developer path после сборки self-contained VSIX без demo/Eremex. Первый IPC дал 0/4 на той же границе доступа. Изолированный запуск обошёл лабораторное ограничение, используя разрешённый тестовый процесс, VsHost из распакованного developer VSIX и исходный developer пакет для проверки под тем же путём. Лимиты IPC и рабочий код Named Pipes сохранены. [Первая матрица](../artifacts/universal-phase7f/matrix.log) · [Первый Broad](../artifacts/universal-phase7f/matrix/broad.log) · [Первый IPC](../artifacts/universal-phase7f/matrix/ipc.log) · [IPC на developer пакете](../artifacts/universal-phase7f/isolated/ipc.log)

Скорректированное окружение подтвердило **IPC 4/4**, **4/4** ранее упавших Broad-проверок и затем **72/72** в полном Broad. Первый монолитный результат **68/72** сохранён. Причина ошибки проверки состава установлена по точному архиву. Транспортный отказ воспроизводился при ограничении разрешений тестового процесса. В полном контрольном прогоне отдельные сообщения об очистке временных файлов по-прежнему присутствуют. [Целевой Broad](../artifacts/universal-phase7f/isolated/broad-targeted.log) · [Полный Broad](../artifacts/universal-phase7f/broad-final.log) · [IPC 4/4](../artifacts/universal-phase7f/isolated/ipc.log)

Первый LocalDB прогон дал **24/47**. У live case вызывались таймауты `SqlConnection.Open` на Post-Login около 3999 мс и пустые DataGrid с диагностическим баннером. Проверка discovery живых строк и экспорт с частями Grid и вложенного Grid на этой же тестовой базе прошли. Первый Memory Gate дал **32/36**, три из четырёх проблем связаны с live SQL, одна — со счётчиком animation subscriptions в AXAML NoDataGrid. Второй и третий процессы прошли **36/36**. Причина отдельных SQL таймаутов и единичного расхождения animation observer ещё требует доказательства. [Первая LocalDB и Memory](../artifacts/universal-phase7f/localdb.log) · [Ошибки первого Memory Gate](../artifacts/universal-phase7f/localdb-final/memory-1.log)

Изолированная серия после завершения интерактивного UIA-сеанса дала **47/47** на отдельной LocalDB и **36/36, 36/36, 36/36** в трёх отдельных процессах. Критерии окна, UI-контекста, элементов, DataGrid и animation observers сохранены. На финальных checkpoints не осталось наблюдаемых окон, контекстов, items, DataGrid или активных Preview. Полный долгосрочный census AutomationPeer, metadata snapshots, bitmap buffers и handles отсутствует. [Изолированные LocalDB и Memory](../artifacts/universal-phase7f/isolated/localdb.log)

Standalone smoke охватил JSON, Grid-first, Canvas, Multi Form, Binding/Styles/Resource/DataTemplate, DataGrid, DLL Import, локальные и live SQL, обе проекции Preview, Eremex из developer пакета и Folder/ZIP. Публичный self-contained профиль проходит отдельный комплект 12/12 без экспериментальных плагинов. Исторический контракт 64 карточек и 58 структурных вставок при наличии DataGrid сохранён. Development package использован для проверки Toolbox, которая соответствует прежней конфигурации с плагинами.

Два финальных пакета собраны с локальным штатным .NET 8 runtime pack. Проверки включили состав VsHost, manifest, dependency closure, PE-архитектуру, совпадение файлов Native Preview Worker и отдельную загрузку CustomerCard. В списках файлов и проверенных config, JSON и manifest не найдено дампов, временных файлов, ключей, пользовательских настроек или путей рабочего checkout. Документацию установки и известных ограничений составляют README, RC-описание и чеклист текущего профиля. Установка в чистой системе и физический DnD остаются отдельными этапами. [README](../README.md) · [Beta packaging](Beta01ReleaseCandidate.md) · [Пакетные проверки](../artifacts/universal-phase7f/package-checks.log) · [Аудит](../artifacts/universal-phase7f/package-audit.json)

## Публичный Beta и оставшиеся риски

Риски native crash и физического DPI/DnD остаются открытыми acceptance blockers. AV внутри Designer или VsHost может прервать работу до сохранения несогласованной правки. Стабильные Memory Gate и Worker Exit снижают риск удержания после закрытия проверенных окон и зависших принадлежащих процессов. Они не устанавливают безопасность всех UIA callbacks. Условные ограничения сторонних компонентов и доверия к worker остаются в документации.

| Риск | Решение |
|---|---|
| Потеря данных или повреждение AXAML | Точечные правки и существующий ACK/Undo контракт проверены автоматикой. Расширенная установленная приёмка остаётся отдельной. |
| Native crash | UNRESOLVED, публичный Beta заблокирован |
| Память | По измерениям gate, отдельно учитываются COM и ограниченность census |
| Исполнение кода | Указанный пользователем доверенный проект, отдельный процесс с правами пользователя |
| Доступность зависимостей | Публичный self-contained комплект проверяется без зависимости на Eremex. Сторонние runtime и SDK нужны по документации проекта. |
| DPI/DnD | NOT VERIFIED на физическом вводе |

| Проблема | Классификация Phase 7F |
|---|---|
| Nested_ComboBox после нормального закрытия popup | FIXED в тестовой инфраструктуре |
| Native UIA AV | UNRESOLVED. Атрибуция Avalonia или Windows остаётся недоказанной. |
| Влияние owned UIA client на lifetime | CONFIRMED EXTERNAL LIMITATION для контролируемого сценария Phase 4E. Гарантия по произвольным клиентам отсутствует. |
| Timeout runtime probe до старта дочернего процесса | FIXED в Phase 7E, разделение бюджетов подтверждено повторной проверкой Grid и Canvas |
| Отказы IPC при попытке подключения в первом прогоне 7F | CONFIRMED EXTERNAL LIMITATION в тестовом окружении |
| Проверка developer VSIX по пути пакета self-contained | FIXED порядок сборки и проверок текущего запуска. Исторический красный оставлен. |
| PropertyGrid P95 и исторические скачки Startup | UNRESOLVED |
| LocalDB после Post-Login и единичный animation observer | UNRESOLVED для первых отказов, условия повторных измерений указаны отдельно |
| DPI 100/125/150% и длительная установленная VSIX матрица | NOT VERIFIED за пределами отмеченных PASS |

## Изменённые файлы и следующее направление

- `smoke-tests/FormDesigner.ExportSmokeTests/Program.Universal4A.cs` · проверка нативного popup, диагностическая трасса и серии с прелюдиями.
- `smoke-tests/FormDesigner.ExportSmokeTests/Program.UiaStability.cs` и `Program.cs` · повторное использование существующего runner и диагностического UIA fixture.
- `Docs/Phase7EManualAcceptanceChecklist.md` · ожидания и диагностика по физическим DPI.
- `Docs/CriticalStabilizationAndBetaReadinessPhase7F.md` · итоговый отчёт.

До Phase 8A приоритетны физическая и установленная приёмка, контрольные прогоны Startup при разных условиях загрузки и отдельный анализ поздних UIA callbacks с доступной символизацией. Возможности дизайнера и версия продукта остаются прежними.
