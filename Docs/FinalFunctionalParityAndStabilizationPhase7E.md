# Phase 7E — функциональный паритет и стабилизация VSIX

**FUNCTIONAL PARITY & VSIX STABILITY: READY WITH CONDITIONS.**

В импортированном AXAML доступна вставка **58 из 64 карточек (90,6%)** при наличии зависимости DataGrid. В Phase 7D было 57 из 64 (89,1%). Добавлен GridSplitter с проверкой допустимого трека. Исправлен Undo удаления, который мог восстанавливать узел с лишней пустой строкой. В Inspector снижены аллокации поиска метаданных. Установленный Release VSIX прошёл сценарий изменения свойства с подтверждением Visual Studio и сохранением AXAML. Расширенная интерактивная матрица открыта.

| Область | Статус |
|---|---|
| TOOLBOX PARITY | PASS · 64 упорядоченные карточки, 5 поисковых запросов |
| STRUCTURAL EDITING | PASS в поддерживаемом контексте · 58/64 |
| FUNCTIONAL PARITY | READY WITH CONDITIONS · общие адаптеры, ограничения операций сохранены в CSV |
| NATIVE PREVIEW | PASS в автоматическом наборе Phase 7D · 8 типов |
| PROPERTYGRID PERFORMANCE | P2 · сокращение аллокаций подтверждено, общий P95 остаётся открытым |
| UIA CRASH | UNRESOLVED |
| MEMORY STABILITY | Preview Memory 36/36 × 3 · проверенные окна и сессии освобождены после выхода owned UIA client |
| INSTALLED VSIX | PARTIALLY VERIFIED · сценарии ниже |
| PHYSICAL DPI/DND | NOT VERIFIED |
| RELEASE READINESS | NOT READY для публичного Beta |

Базовый checkout перед началом чистый, `main` на `6aab7d9`. Сопоставление опирается на [Phase 7A](UnifiedToolboxAndControlRecognitionPhase7A.md), [Phase 7B](ProjectAwareControlDiscoveryPhase7B.md), [Phase 7C](NativePreviewAndStructuralEditingPhase7C.md), [Phase 7D](ThirdPartyControlsAndFunctionalParityPhase7D.md), [матрицу Phase 7D](Phase7DFunctionalParity.csv), [Phase 4D](UniversalControlsAndPropertiesPhase4D.md), [Phase 4E](UniversalControlsAndPropertiesPhase4E.md), [Phase 4F](UniversalControlsAndPropertiesPhase4F.md), [Phase 6B](UniversalControlsAndPropertiesPhase6B.md), [Phase 6C](UniversalControlsAndPropertiesPhase6C.md) и [UIA reproducer](Phase4EUiAutomationRetentionReproducer.md).

## Семь карточек из Phase 7D

Полные CLR-имена, сборки, категории и возможности обеих сред для каждой операции указаны в [матрице 64 карточек](Phase7EFinalFunctionalParity.csv). Значение «условно» требует подходящего документа, родителя и проверенного Source Map. CSV содержит контракт по карточкам, а журналы ниже показывают сценарии, которые фактически исполнялись.

| ComponentId | Сборка и категория | Runtime и итог |
|---|---|---|
| GridSplitter | Avalonia.Controls · Макет | Поставляется. Insert в Grid с фиксированным промежуточным треком. Remove, Reorder, Reparent, Resize и Undo проверены в допустимом контексте. |
| Eremex.DataGridControl | Eremex.Avalonia.Controls · Data | Доступен через доверенный плагин в тестовой поставке. Для AXAML нет проверенного адаптера записи с контрактом коллекций и лицензируемой runtime-зависимостью. |
| Eremex.TextEditor | Eremex.Avalonia.Controls · Editors | Доступен через тот же плагин. AXAML-вставка ждёт подтверждения namespace, runtime и темы в проекте-потребителе. |
| Demo.GridControl | DemoDesignerPlugin · Demo Plugins | Design-time карточка, поставляемой нативной зависимости нет. |
| Minimal.HelloCard | MinimalDesignerPlugin · SDK Examples | Design-time карточка, поставляемой нативной зависимости нет. |
| Demo.DevButton | DemoDesignerPlugin · Ввод | Design-time карточка, поставляемой нативной зависимости нет. |
| Demo.TreeList | DemoDesignerPlugin · Данные | Design-time карточка, поставляемой нативной зависимости нет. |

Из 64 карточек 56 используют прежнюю общую вставку. GridSplitter и Avalonia DataGrid проходят отдельные условия. Для стандартного применимого набора с доступным DataGrid результат **57/58 → 58/58**. Если учитывать также две карточки Eremex с доступным плагином, показатель **57/60 → 58/60**. Четыре Demo/Minimal требуют поставляемого runtime. При отсутствии DataGrid в целевом проекте доступно 57 из 64 карточек. Счётчики относятся к каталогу, условие конкретного родителя проверяется для каждой вставки.

## Структурные операции и сохранность AXAML

GridSplitter использует общую команду Toolbox и существующий writer. Для вставки требуется настоящий Avalonia Grid, простой локальный список `RowDefinitions` или `ColumnDefinitions` и одиночный фиксированный промежуточный трек с соседями по обе стороны. Выбирается явная ось, `ResizeBehavior=PreviousAndNext` и соответствующий размер разделителя. Неоднозначные определения, крайний трек и перенос в Canvas отклоняются. При переносе writer сверяет сохранённую ось и раскладку назначения. Размер разделителя и ширины треков остаются разными свойствами. [Документация GridSplitter](https://docs.avaloniaui.net/controls/layout/panels/gridsplitter)

Первый тест Phase 7E дал **2/3**. Undo удаления восстановил узел, добавив пустую строку. Причина в повторном вычислении форматирования стандартной вставки при восстановлении удалённого фрагмента. Writer теперь использует записанные обратные правки и позиции исходных идентификаторов для чистого удаления. Запись используется после проверки семантического соответствия результата целевой модели. Финальные **3/3** включают Insert, Remove, Reorder, Reparent, Resize, Undo и Redo, источник с комментарием и привязкой, обновление Source Map, реальный GridSplitter нативной проекции и побайтовое восстановление в проверенных циклах с ACK. Остальные сценарии сохранности, включая неизвестные атрибуты, выражения, пространства имён, стили и шаблоны, покрывает существующая матрица. [Первый прогон](../artifacts/universal-phase7e/phase7e-first.log) · [Финальный прогон](../artifacts/universal-phase7e/phase7e-final.log)

С длительной проверкой итог набора Phase 7E **4/4**. В одном процессе 100 загрузок с переключением между двумя разными AXAML, 100 правок Width со сравнением всего текста и 100 серий Insert, Remove и Undo со сверкой байтов. В этой проверке ACK применялся через контракт сессии, транспорт IPC и установленный VS проверялись отдельными группами. [Длительный прогон](../artifacts/universal-phase7e/phase7e-stress.log)

В отдельном собранном проекте с `x:Class` и `x:Name` Avalonia NameGenerator включён. Сгенерированный GridSplitter отрисовался и менял размеры соседних колонок при клавиатурном вводе, с 146 до 156 и 136. Это проверка нового адаптера. Phase 7D отдельно проверила компиляцию 43 вставок и корневые декларации для CustomerCard, сторонних типов и DataGrid. Standalone продолжает работать с JSON, где изменения проходят через историю модели. VSIX подтверждает точечные правки исходного текста через bridge. [Сборка](../artifacts/universal-phase7e/namegenerator-build.log) · [Runtime](../artifacts/universal-phase7e/namegenerator-runtime.log)

## Функциональный паритет и различия хостов

В обычной инициализации Standalone и VsHost из Release VSIX измерены одинаковые 64 записи, категории, названия, иконки, порядок и пять поисковых выдач. Сверена каждая строка CSV с обоими фактическими каталогами. Каждый хост вернул 146 записей framework-контролов и метаданных. Общий реестр, DesignerSurface, Inspector и Preview Worker обслуживают обе среды. [Журнал паритета](../artifacts/universal-phase7e/parity.log)

JSON позволяет менять модель, дочерние коллекции, ресурсы и стили в пределах поддерживаемых редакторов. AXAML применяет проверки Source Map, области выражения, родительского контракта, пространства имён и версии исходника. В частности, редактирование DataGrid columns в импортированном AXAML отличается от редактора коллекций JSON. Opaque-разметка остаётся в исходнике. Клетки CSV учитывают эти условия отдельно для выбора, Inspector, типизированных редакторов, Binding/Resource/Style, коллекций, Insert/Remove/Reorder/Reparent/Resize, layout, истории, Preview и экспорта. Для карточек со сторонним runtime статус зависит от поставки, проектного контекста и лицензируемых зависимостей.

## UI Automation и forensic diagnostics

Оба полных дампа Phase 7D перечитаны. SHA-256 исходных дампов и архивных копий совпали. Зафиксированы exception context, нативные и managed стеки, CLR threads, GC roots и видимые CCW. Старые дампы и pipeline сохранены. [SHA-256 первого](../artifacts/universal-phase7e/uia-1-sha256.json) · [SHA-256 второго](../artifacts/universal-phase7e/uia-2-sha256.json) · [Стек первого](../artifacts/universal-phase7e/uia-1-stack.log) · [Стек второго](../artifacts/universal-phase7e/uia-2-stack.log)

| Наблюдение | Дамп 1 | Дамп 2 |
|---|---|---|
| Сценарий | Последняя отмеченная проверка Legacy SQL DataGrid с контекстом строки. Точный UI callback в журнале отсутствует. | Legacy Preview после пяти циклов, UI Dispatcher внутри `NativeItemsUiWait`. |
| Ошибка | Read AV `0xC0000005` | Read AV `0xC0000005` |
| Модуль и инструкция | `UIAutomationCore.dll` 7.2.19041.5794, RVA `0x46455`, `mov rax,[r10]` | Та же версия, RVA и инструкция |
| Fault thread | TID 79044 (`0x134c4`), виден в CLR; прочитан адрес `0xA600A4` | TID 72924 (`0x11cdc`), виден в CLR; `r10=FEEEFEEEFEEEFEEE`, исключение сообщает адрес `FFFFFFFFFFFFFFFF` |
| Dispatcher | Отдельный UI-поток в `DispatchMessage` | Отдельный UI-поток в `GetMessage` во вложенном ожидании |
| Heap | 3 PreviewWindow, 2 WindowAutomationPeer и 2 RootAutomationNode | 3 PreviewWindow, 1 WindowAutomationPeer и 1 RootAutomationNode |
| Provider и владение | Два слабых CCW с refcount 0, уникальные managed roots для узлов не найдены. Один опубликованный `IRawElementProviderSimple` совпал с адресом в распечатке аргументов нативного кадра. | Один слабый CCW с refcount 0, 35 уникальных путей roots. Есть цепочка compositor → PreviewWindow → WindowAutomationPeer → dependent handle → RootAutomationNode. |

Heap показывает существование объектов в момент дампа. Для определения активного окна, последовательности разрушения Popup и COM-владельца нужны дополнительные наблюдения. Аргументы раскручиваемого x64 кадра недостаточны, чтобы связать указатель с самой инструкцией. Одинаковый fault site подтверждён для двух новых случаев. Для исторического `ProviderCallouts::GetPatternProvider` нет достаточной символизации, чтобы доказать тот же механизм. Закрашенный указатель во втором случае совместим с гипотезой lifetime, владелец и момент освобождения не установлены. Статус **UNRESOLVED**, исправление COM/Dispatcher не обосновано. [Managed 1](../artifacts/universal-phase7e/uia-1-managed.log) · [Managed 2](../artifacts/universal-phase7e/uia-2-managed.log) · [Roots 1](../artifacts/universal-phase7e/uia-1-provider-roots.log) · [Roots 2](../artifacts/universal-phase7e/uia-2-provider-roots.log)

Минимальная проба с owned UIA client завершила по 100 циклов TextBox, ComboBox, ContextMenu и Flyout. Попытка запуска DataGrid в минимальной пробе вернула ошибку, этот режим отсутствует в её наборе вариантов. В сценариях Designer Preview Legacy и Imported выполнено по 100 циклов. Plain/editor/mutations/project завершили по 100 циклов, затем получили managed exit `0xE0434352` в интервале остановки клиента и финальных проверок. NativeCapture не зафиксировал нативный сбой. [Минимальная проба](../artifacts/universal-phase7e/minimal-combo-uia.log) · [Plain](../artifacts/universal-phase7e/stress-plain.log) · [Legacy](../artifacts/universal-phase7e/stress-preview-legacy.log) · [Imported](../artifacts/universal-phase7e/stress-preview-imported.log)

После завершения принадлежащей диагностике интерактивной UIA-сессии plain повторён на 7D и 7E с тем же owned stress client и 100 циклами. В обоих процессах после остановки клиента осталось 0 окон. Повторены по 100 циклов editor, mutations и project на 7E, после выхода клиента во всех трёх процессах 0 живых окон и 0 сессий редактора. Результаты совместимы с влиянием внешнего UIA-клиента, описанным в Phase 4E. Владение ссылками в первых четырёх прогонах по этому сравнению остаётся неизвестным. [Plain 7D](../artifacts/universal-phase7e/managed-plain-7d/ComboBox/result.json) · [Plain 7E](../artifacts/universal-phase7e/managed-plain-7e/ComboBox/result.json) · [Editor](../artifacts/universal-phase7e/post-session-editor/ComboBox/result.json) · [Mutations](../artifacts/universal-phase7e/post-session-mutations/ComboBox/result.json) · [Project](../artifacts/universal-phase7e/post-session-project/ComboBox/result.json)

| Окружение | Проверенный уровень |
|---|---|
| Минимальный Avalonia probe | Owned UIA client, Show/Close и управляемые popup-сценарии. Native AV в этих прогонах не возник. |
| Standalone Designer | UI и lifecycle общего окна в изолированном smoke runner. Полная UIA-матрица обычного запущенного apphost открыта. |
| VsHost | Установленный сценарий выбора, применения, detach и disconnect, а также IPC smoke. Отдельная длинная серия активных UIA callbacks открыта. |
| Native Preview Worker | Выход, исключения и перезапуск проверены в worker tests. Контролируемый UIA-повтор прежнего AV в worker отсутствует. |
| Изолированные процессы | Preview Memory 36/36 × 3, отдельные серии со своим UIA client. Сохранены managed failures и результаты после закрытия интерактивной сессии. |

## Inspector и Startup

В трассировке Inspector обнаружено повторное построение перечислений и поиск одного свойства по списку свойств для каждой строки. Дополнительно повторялось построение префикса выражения. Использован индекс существующего кэша метаданных, поиск имени в готовом наборе и один префикс на обработку строки. Владельцем кэша остаётся живой экземпляр контрола. Работа binding, resource, style и template editor остаётся отложенной до вызова. Сокращение установлено для этапа метаданных. Хвост общего времени включает выбор, Measure/Arrange и работу Dispatcher.

Первый профиль сравнил архив 7D с 7E, по 30 наблюдений после 5 разогревочных. Времена в мс, аллокации этапа метаданных в KiB. Фоновая нагрузка на desktop различалась, поэтому результаты общего времени служат диагностикой.

| Контрол | Median 7D → 7E | P95 7D → 7E | Metadata KiB 7D → 7E |
|---|---:|---:|---:|
| Button | 67,64 → 52,82 | 128,25 → 96,98 | 286,1 → 41,6 |
| TextBox | 54,48 → 40,21 | 100,27 → 83,96 | 330,5 → 46,3 |
| MaskedTextBox | 94,92 → 156,05 | 125,31 → 291,46 | 429,4 → 72,8 |
| ComboBox | 82,81 → 136,34 | 139,09 → 264,46 | 295,9 → 41,5 |
| DataGrid | 57,08 → 107,86 | 102,86 → 228,09 | 386,6 → 30,3 |
| Calendar | 96,18 → 202,07 | 226,78 → 349,23 | 343,3 → 51,4 |

Детали GC, working set, selection/layout и общих аллокаций сохранены. Для Inspector пользовательского UserControl и стороннего контрола отдельной серии нет. Исторический Startup P95 остаётся без подтверждённого root cause. Для Startup, Toolbox, discovery, import и Native Preview пригодны отдельные этапы измерения, а профили холодной файловой загрузки и P99 требуют большей выборки. [Сводка профиля](../artifacts/universal-phase7e/inspector-summary.csv)

Парное измерение использовало одинаковую сборку harness и отдельные DLL продукта 7D и 7E. После пяти разогревочных итераций в каждой версии выполнено 30 новых выборов и 30 повторных выборов для каждого типа. Первый выбор в таблице относится к новому документу после разогрева процесса. Показатели времени учитывают обновление layout. Аллокации указаны для UI-потока.

| Контрол | Первый выбор Median / P95, мс · 7D → 7E | Повторный Median / P95, мс · 7D → 7E | Повторный выбор, MiB · 7D → 7E |
|---|---:|---:|---:|
| Button | 80,08 / 107,09 → 99,65 / 145,38 | 76,60 / 123,26 → 92,92 / 157,56 | 2,237 → 1,998 |
| TextBox | 68,23 / 156,64 → 83,37 / 152,63 | 60,98 / 92,55 → 78,73 / 116,41 | 1,751 → 1,477 |
| MaskedTextBox | 141,65 / 197,64 → 156,50 / 212,07 | 135,27 / 202,19 → 151,39 / 206,99 | 12,040 → 11,695 |
| ComboBox | 89,35 / 145,65 → 116,86 / 149,12 | 97,85 / 150,77 → 111,14 / 169,21 | 4,640 → 4,391 |
| DataGrid | 92,16 / 160,06 → 114,50 / 160,29 | 95,17 / 131,26 → 111,06 / 169,69 | 5,229 → 4,891 |
| Calendar | 129,04 / 194,74 → 139,97 / 212,64 | 114,38 / 170,10 → 139,31 / 194,29 | 9,810 → 9,526 |

Сокращение аллокаций воспроизвелось на всех шести типах. Общий P95 повторного выбора вырос на 2–29%. Для Button средний `RefreshPropertyInspector` по этапам составил 23,90 → 23,84 мс, при этом `Selection.Changed` вырос с 48,09 до 55,28 мс. Время реализации строк и привязок составляет заметную долю refresh. Одного выигрыша на поиске метаданных недостаточно для снижения P95. Статус P2 сохраняется, причинная связь с изменением поиска не установлена. GC и пиковый working set разнородны, полный CSV содержит значения каждого замера. Discovery для девяти проектных типов на 30 сканированиях дал Median 2,74 мс, P95 3,28 мс и 235 296 B средних аллокаций. [Парные замеры Inspector](../artifacts/universal-phase7e/paired/summary.csv) · [Discovery](../artifacts/universal-phase7e/matrix/phase7b.log)

Для startup применена одна проба с отдельным процессом на измерение. Версии чередовались в одной Windows-сессии. После первого разогревочного процесса выполнено по 30 запусков на комбинацию хоста и версии, всего 120 измеряемых запусков. UI включает инициализацию и создание каталога. Wall включает запуск процесса и завершение пробы. Файловый кэш ОС оставался рабочим. Замер холодной ОС, P99 и отдельное время запуска Preview Worker с этой методикой не получены.

| Хост | UI Median, мс · 7D → 7E | UI P95, мс · 7D → 7E | Wall P95, мс · 7D → 7E | UI MiB · 7D → 7E |
|---|---:|---:|---:|---:|
| Standalone | 1729,9 → 1731,5 | 1831,3 → 1862,6 | 1962,2 → 1998,0 | 150,712 → 150,480 |
| VsHost | 1767,1 → 1747,4 | 1858,6 → 1832,5 | 1997,0 → 1963,9 | 151,471 → 151,295 |

Все 120 процессов завершились штатно. Standalone P95 выше на 1,7%, VsHost ниже на 1,4%. Первые разогревочные наблюдения UI отдельно составили 6728 → 6836 мс для Standalone и 1742 → 1855 мс для VsHost. Исторические скачки P95 не получили объяснения. Запуски с полной интерактивной Visual Studio и с холодным дисковым кэшем остаются отдельными измерениями. [Startup Summary](../artifacts/universal-phase7e/startup/summary.csv) · [Исходные измерения](../artifacts/universal-phase7e/startup/samples.csv)

## Native Preview, доверие и lifecycle

На финальных битах Phase 7D smoke повторно подтвердил сумму **8** типов с нативным кадром и отдельные проверки источников зависимостей. Phase 7C smoke проверил metadata-only по умолчанию, явное доверие, отмену, сброс, таймаут, исключение конструктора, недоступную зависимость, несовместимость, два изолированных контекста, повторную загрузку сборки и проверку пикселей. Проверки свойств ограничены поддерживаемыми значениями. Отдельная матрица для смены тем, re-render после Undo и всех восьми типов ещё открыта. Проектная тема приложения и внешние сервисы требуют отдельной проверки. Лицензируемые Eremex-карточки имеют доверенный встроенный адаптер. Разрешение проекта на исполнение остаётся отдельной возможностью.

Вызов общих точек входа worker запускает отдельный процесс. Перезапуск и отзыв разрешения относятся к принадлежащим Designer процессам; пользовательская сборка читается worker. Тесты сопоставляют PID, отмену и выход контролируемого процесса с его запросом. Worker исполняет доверенный код с правами текущего пользователя, включая возможный доступ к сети и файлам. Отдельная песочница отсутствует. VSIX bridge в devenv передаёт документ и получает правки, Avalonia загружает отдельный VsHost. [Phase 7D](../artifacts/universal-phase7e/matrix/phase7d.log) · [Phase 7C](../artifacts/universal-phase7e/matrix/phase7c.log)

## Установленный Release VSIX

Проверка проведена в отдельном профиле VS 2022 `Codex7D20261202` на копии `Phase7EAcceptance`. SHA-256 установленного bridge, VsHost и Designer совпали с упакованными. На `Simple.axaml` выбран Button, изменён Content, применена правка. Bridge записал в Text Buffer версию 2 после версии 1, ACK обработан в VsHost. Сохранённый файл совпадает с SHA-256 подтверждённого Text Buffer. После закрытия окна Designer журнал зафиксировал отсоединение сессии и закрытие pipe, а VsHost завершился. В снимке 448 модулей тестового devenv после этого модулей Avalonia UI и Eremex нет. [Сверка пакета](../artifacts/universal-phase7e/installed-hashes.json) · [Журнал bridge](../artifacts/universal-phase7e/installed-bridge.log) · [Журнал VsHost](../artifacts/universal-phase7e/installed-vshost.log) · [Сверка сохранения](../artifacts/universal-phase7e/installed-source-check.json) · [Модули devenv](../artifacts/universal-phase7e/installed-vs-modules.json)

| № | Сценарий | Phase 7E |
|---:|---|---|
| 1 | Установка VSIX | PASS |
| 2 | Запуск Visual Studio | PASS |
| 3 | Открытие Avalonia Solution | PASS |
| 4 | Несколько AXAML в Designer | NOT VERIFIED |
| 5 | Запуск VsHost из установленного пакета | PASS |
| 6 | Весь Toolbox в установленном расширении | NOT VERIFIED |
| 7 | Обнаружение проектных компонентов | NOT VERIFIED |
| 8 | PropertyGrid, выбор Button `Accept` | PASS |
| 9 | Изменение Content с ACK | PASS |
| 10 | Binding Editor | NOT VERIFIED |
| 11 | Resource Editor | NOT VERIFIED |
| 12 | Style Editor | NOT VERIFIED |
| 13 | Вставка стандартного контрола | NOT VERIFIED |
| 14 | Вставка CustomerCard | NOT VERIFIED |
| 15 | Вставка стороннего контрола | NOT VERIFIED |
| 16 | Вставка DataGrid | NOT VERIFIED |
| 17 | Редактирование DataGrid columns | NOT VERIFIED |
| 18 | Native Preview | NOT VERIFIED |
| 19 | Remove | NOT VERIFIED |
| 20 | Reorder | NOT VERIFIED |
| 21 | Reparent | NOT VERIFIED |
| 22 | Undo/Redo | NOT VERIFIED |
| 23 | Сохранение AXAML | PASS |
| 24 | Сборка проекта после установленной правки | PASS из CLI на сохранённой копии · сборка командой меню VS остаётся открытой |
| 25 | Повторное открытие того же документа | NOT VERIFIED |
| 26 | Пересборка пользовательской assembly из VS | NOT VERIFIED |
| 27 | Обновление Toolbox после сборки | NOT VERIFIED |
| 28 | Закрытие Visual Studio и выход дочерних процессов | NOT VERIFIED |

Интерактивные CustomerCard, Native Preview, DataGrid и точное Undo/Redo из Phase 7D остаются историческим результатом установленной сборки той фазы. [Ручная проверка Phase 7D](ThirdPartyControlsAndFunctionalParityPhase7D.md#ручная-приёмка)

## Проекты и физический ввод

Простой проект A проверен через установленный VSIX на копии с Grid, Button, TextBox и Binding. MVVM-сценарий B покрывают fixtures Phase 6C с отдельным item context, шаблонами и ресурсами. Сложный сценарий C покрывают проектные fixtures Phase 7A–D с ProjectReference, DataGrid и сторонними типами. Историческая проверка рабочего большого MainWindow подтвердила 1521 узел Source Map в Phase 7A. Для финальной сборки повторная интерактивная матрица B/C остаётся открытой. Физические DPI/DnD, DPI 100/125/150% и перенос между мониторами **NOT VERIFIED**. [Ручной checklist](Phase7EManualAcceptanceChecklist.md)

## IPC, таймауты и память

Существующий IPC сохранён. Smoke 4/4 и VsHost 15/15 проверяют открытие, актуальность версии и checksum, отложенный и повторный ACK, единственный запрос в обработке, отключение без повторной отправки, закрытие в момент правки, восстановление и смену документа. В установленном bridge отдельно проверена запись text buffer с ACK. Неидемпотентный patch остаётся привязан к своей версии. [IPC](../artifacts/universal-phase7e/matrix/ipc.log) · [VsHost](../artifacts/universal-phase7e/matrix/universal4f-checks.log)

В старой пробе сгенерированного Runtime forensic preflight занял около 43,5 с до запуска процесса, почти весь общий таймаут 45 с. Пробе выделены раздельные бюджеты для подготовки, исполнения и завершения NativeCapture. Внутренний лимит целевого runtime остался 45 с. Это исправление тестовой инфраструктуры. Исторические таймауты после реального старта и скачки Startup P95 сохраняют отдельный статус. В IPC smoke встречалась ошибка удаления занятого каталога после успешной проверки, журнал оставлен.

Preview Memory прошла **36/36 в трёх независимых процессах**. Освобождение Window, DataGrid и контекстов проверено существующим критерием. Lifetime таймера DataGrid из Phase 6B сохранён. Два длительных сценария Preview завершили по 100 циклов. До выхода owned UIA client 100 окон в каждом процессе оставались доступны через WeakReference, после выхода и GC — 0. На последнем промежуточном checkpoint Legacy/Imported зафиксированы соответственно 43,3/44,9 МБ managed heap, 191,2/220,2 МБ private bytes, 868/884 handles и 90/92 потока. Для четырёх красных сценариев есть промежуточные измерения, итоговое число живых объектов отдельно требует разбора. Счётчики bitmap buffers и metadata snapshots в этих прогонах отсутствовали. [Legacy](../artifacts/universal-phase7e/stress-preview-legacy/ComboBox/result.json) · [Imported](../artifacts/universal-phase7e/stress-preview-imported/ComboBox/result.json) · [Memory, LocalDB и live runtime](../artifacts/universal-phase7e/localdb-final.log)

## Регрессия и готовность Beta

| Проверка | Результат |
|---|---|
| Release Build Solution и smoke runner | PASS |
| VSIX Packaging и установленный payload | PASS, 246 записей, 3 совпавших SHA-256 |
| Публичный профиль self-contained Beta | первый пакет 11/12 с новой регрессией, финальный 12/12 и два нативных снимка из пакетов |
| Phase 7E | первый 2/3, после исправления 3/3, финальный с длительной проверкой 4/4 |
| Phase 7D / 7C | 29/29 · 72/72. Версия 59/59 относится к ранней матрице Phase 7C. |
| Phase 7B / 7A | 17/17 · 17/17 |
| Phase 6C / 6B / 6A | 11/11 · 44/44 · 63/63 |
| Phase 5G | 85/85 |
| PropertyGrid / Collections / Layout7 | 30/30 · 30/30 · 15/15 |
| AXAML Import | **37/38**, `UNIVERSAL4A_Nested_ComboBox`, Combo item not attached to popup visual tree |
| Structural Editing | 85/85 |
| Broad | 72/72, отдельная ошибка уборки каталога |
| Generated Grid и Canvas Runtime | PASS оба. Реальные ItemTemplate, item context, динамические ресурсы Light/Dark, 9 дочерних типов, именованный стиль и Binding |
| Export Validation | PASS в Broad и целевых Folder/ZIP-проверках. Отдельно проверены экспорт и запуск LocalDB. |
| LocalDB | 47/47, отдельно подтверждён live export с фактическими строками данных |
| VSIX/VsHost / IPC | 15/15 · 4/4, у IPC есть отдельная ошибка уборки каталога |
| Preview Memory | 36/36 × 3 |
| NameGenerator-enabled Build и запуск GridSplitter | PASS |

Standalone покрыт JSON, Multi Form, layout Grid/Canvas, типизированными редакторами, Binding/Resource/Styles, DataTemplate, DataGrid, DLL metadata, SQL preview, экспортом и worker. Release Build выдал предупреждение NU1603 про установленную версию анализаторов Visual Studio SDK. Экспортированные проекты Grid и Canvas собраны и исполнили пробы, SDK выдал NETSDK1138 для прежнего net6.0. [Журнал матрицы](../artifacts/universal-phase7e/matrix.log) · [Release Build](../artifacts/universal-phase7e/solution-final.log) · [Grid Runtime](../artifacts/universal-phase7e/matrix/runtime-Grid.log) · [Canvas Runtime](../artifacts/universal-phase7e/matrix/runtime-Canvas.log)

Локальный проверенный developer VSIX рабочий. Установленный VsHost запустился из каталога расширения. Dev-пакет содержит 119 записей плагина Eremex с его runtime. Публичный профиль собирается без экспериментальных плагинов и проверяется отдельно. Первый запуск self-contained профиля остановился на `NU1301` при восстановлении runtime packs 8.0.32. После восстановления штатных пакетов NuGet сборка Standalone и VsHost прошла. Восстановление зависимостей VSIX затем выполнили из локального кэша с уже использованной в проекте версией SDK Analyzers. [Аудит developer VSIX](../artifacts/universal-phase7e/vsix-final-audit.json) · [Первый сбой restore](../artifacts/universal-phase7e/beta-candidate/evidence/publish-Standalone.log) · [Восстановление SDK из кэша](../artifacts/universal-phase7e/restore-cache.log) · [Beta packaging](Beta01ReleaseCandidate.md)

Старая пакетная проверка дала 11/11, затем реальный запуск worker из извлечённого self-contained VSIX выявил ошибку до рендеринга. При публикации проектной ссылки VsHost получал `FormDesigner.exe`, DLL и runtimeconfig, но не `FormDesigner.deps.json`. Standalone успешно отрисовал тот же CustomerCard. Контрольная копия VSIX с добавленным единственным файлом выдала PNG 196×88 с нативными дочерними контролами. Публикационный скрипт теперь сверяет идентичность DLL worker в обоих publish и берёт dependency manifest из того же Standalone publish. Пакетный тест дополнительно сверяет четыре файла worker. Точек входа, доверия и проекта Preview Worker это изменение не касается. [Первый отказ worker](../artifacts/universal-phase7e/beta-worker.log) · [Контроль добавления dependency manifest](../artifacts/universal-phase7e/beta-worker-deps-trial.log)

Новая пакетная регрессия дала **11/12** на первом self-contained VSIX и **12/12** на финальной сборке. Из обоих финальных пакетов worker с отключённым поиском общего .NET и без SDK на PATH сформировал кадр CustomerCard 196×88, показал нативный TextBlock и вложенный AccountBadge и штатно завершился. В JSON, runtimeconfig, manifest и списках файлов Standalone/VsHost не обнаружены проверяемые пути разработчика, дампы, ключи или пользовательские настройки. Тест Visual Studio относился к developer VSIX, установка self-contained кандидата на чистую Windows остаётся отдельной приёмкой. Публичный Beta остаётся **NOT READY** до согласованной оценки UIA, Inspector P95, расширенной интерактивной матрицы и DPI. [Первый пакетный тест](../artifacts/universal-phase7e/beta-first-worker-checks.log) · [Финальный пакетный тест](../artifacts/universal-phase7e/beta-final-checks.log) · [Запуск worker](../artifacts/universal-phase7e/beta-final-worker.log) · [Аудит](../artifacts/universal-phase7e/beta-final-audit.json) · [SHA-256 пакетов](../artifacts/universal-phase7e/beta-final/dist/SHA256SUMS.txt)

## Сводка Phase 7A–7E

«—» означает отсутствие сопоставимого подсчёта фазы. Числа пользовательских типов относятся к указанным наборам fixtures. Runtime встроенного каталога, распознавание CLR и нативный snapshot Worker измерены отдельно.

| Метрика | 7A | 7B | 7C | 7D | 7E |
|---|---:|---:|---:|---:|---:|
| Карточки / паритет | 64/64 | 64/64 | 64/64 | 64/64 | 64/64 |
| Распознанные стандартные CLR-типы | 146 | 146 | — | 146 | 146 в обоих хостах |
| Распознанные пользовательские типы | отдельная DLL | 9 | 8 кандидатов worker | 8 проверенных worker | 9 в 7B fixture; 8 в worker |
| Inspectable custom | — | 9 с metadata | — | — | 9 в прогоне прежней проверки 7B |
| Editable custom | — | 1 с подтверждённым изменением Width | — | — | 1 в прогоне прежней проверки 7B; новый учёт свойств всех 8 не выполнен |
| Структурно вставляемые карточки | 8 базовых | 13 | 43 | 57 | 58 |
| Remove / Reorder / Reparent | — | — | операции проверены на Ellipse | См. CSV 7D | 58 условных кандидатов по CSV; GridSplitter проверен целевым циклом |
| Нативные снимки пользовательских типов | — | 0 | 3 | 8 | 8 |
| Third-party Runtime Verified | DataGrid и два Eremex в каталоге | — | LibraryButton в worker | 8 совокупно с project/package, состав в 7D | сохранены раздельные проверки 7D; отдельного нового пересчёта нет |
| Placeholder-only | 4 Demo/Minimal | 8 custom карточек без Native Preview | 5 из набора 8 оставались fallback или непроверенными | 4 Demo/Minimal в базовом каталоге | 4 Demo/Minimal в базовом каталоге |
| Installed VSIX | NOT VERIFIED | NOT VERIFIED | NOT VERIFIED | CustomerCard, DataGrid, Preview и Undo/Redo; иной checklist | 8 интерактивных PASS из 28; сохранённый проект дополнительно собран из CLI |

## Файлы и следующие проверки

- `DesignerSystem/AxamlRoundTrip` · политика GridSplitter, команды правки и восстановление точных текстовых диапазонов.
- `DesignerSystem/Metadata/AvaloniaMetadataCatalog.cs`, `Models/ToolboxItem.cs`, partial-файлы `MainWindowViewModel` · индекс метаданных, подсказка Toolbox и контекст вставки.
- `smoke-tests/FormDesigner.ExportSmokeTests` · Phase 7E, подключение в runner и воспроизводимый профиль first/repeated selection.
- `smoke-tests/UniversalMetadata/ProbeRuntime.ps1` · независимые бюджеты подготовки и runtime.
- `tools/Prepare-Beta01RC.ps1` и `smoke-tests/FormDesigner.ExportSmokeTests/Program.ReleaseCandidate.cs` · комплектность worker в self-contained VsHost и пакетная регрессия.
- `Docs` · этот отчёт, итоговый CSV и открытые пункты ручной приёмки.

Для решения по Beta остаются повторное наблюдение UIA под отладчиком с символами поставщика, интерактивные сценарии на профиле VSIX, проверка физического DPI и квалификация чистого дистрибутива. Историческую нестабильность ComboBox следует измерять отдельно от нового GridSplitter. Version, tag и публикация в рамках Phase 7E не менялись.
