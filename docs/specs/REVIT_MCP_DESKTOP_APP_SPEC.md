# Спецификация: Настольное приложение Revit MCP (`RevitMCP.App`) и вынос UI из Revit

**Версия целевого релиза:** `v3.1.0` (или `v4.0.0` по решению при релизе)  
**Связанные задачи:** `#1` (CLI-режим), `#5` (One-click подключение AI-клиентов), вынос UI и апдейтера из Revit  
**Статус:** Черновик на согласование

---

## 1. Цели и мотивация

Сейчас пользовательский интерфейс Revit MCP раздроблен на две части:
- `AgentActivityDockablePane` — узкая WPF-панель внутри `Revit.exe` (ограничена .NET Framework 4.8 для Revit 2019–2024, зависит от UI-потока Revit, страдает от DPI/Wine/Idling-нюансов и не работает без открытого Revit).
- `RevitMCP.Updater` — отдельное тонкое WPF-приложение только для обновлений.

**Новая архитектура:**
1. **Полностью вырезать `DockablePane` и WPF из `RevitMCP.Plugin`.** Плагин в Revit становится чистым headless-агентом: только Named Pipe IPC, выполнение команд и одна кнопка на ленте Revit, которая открывает/поднимает внешнее окно `RevitMCP.App`.
2. **Объединить всё в единое desktop-приложение `RevitMCP.App`** (**Avalonia 11** на `.NET 8` + встроенный `TrayIcon` / `NativeMenu`):
   - Мониторинг всех запущенных окон Revit и единая лента активности агента (с кнопкой «Выбрать в Revit» через IPC).
   - Подключение AI-приложений в 1 клик (10 популярных клиентов с автодетекцией).
   - Встроенная система обновлений и «Что нового» (полностью заменяет `RevitMCP.Updater`).
   - Настройки (язык RU/EN, профиль `code`/`full`, автозапуск, очистка кэшей).
3. **Работа в системном трее + запуск из Revit:** приложение живёт в трее, не требует открытого Revit для настройки/обновлений, а по клику на кнопку в ленте Revit мгновенно поднимает главное окно на передний план.
4. **Новый UI с нуля:** полноценное настольное окно (~960×640) с боковой навигацией, современной тёмной темой и кастомным тонким скроллбаром.

---

## 2. Архитектура и взаимодействие процессов

```mermaid
flowchart LR
    subgraph Revit1["Revit.exe (2021/2025/...)"]
        Plugin["RevitMCP.Plugin (headless, no WPF)"]
        RibbonBtn["Кнопка на ленте Revit"]
    end

    CLI["RevitMCP.Cli.exe (.NET 8)"]

    subgraph App["RevitMCP.App.exe (.NET 8 Avalonia 11 + Tray)"]
        UI["Главное окно + Трей"]
        ControlPipe["Named Pipe: RevitMCP-App-Control"]
        Updater["Модуль обновлений"]
        Registrar["AiClientConfigRegistrar"]
    end

    Store["%LocalAppData%\\RevitMCP\\\n• sessions/*.json\n• activity.jsonl\n• settings.json\n• update-state.json"]

    CLI <-->|"JSON-RPC Named Pipe"| Plugin
    Plugin -->|"Сессии + события активности"| Store
    Plugin -.->|"Live push (fire-and-forget)"| ControlPipe
    CLI -.->|"Локальные события (SQL/CLI)"| Store
    RibbonBtn -->|"RevitMCP.App.exe --show"| ControlPipe
    UI <-->|"Чтение/подписка"| Store
    UI -->|"manage_selection по PID"| Plugin
    Registrar -->|"Патч конфигов (.bak)"| AI["AI-приложения (10 шт.)"]
```

### 2.1. Single-Instance и пробуждение из Revit
- `RevitMCP.App` удерживает `Mutex` (`Local\{McpName}-App`) и слушает локальный Named Pipe `RevitMCP-App-Control` (с учётом `{McpName}`).
- При повторном запуске `RevitMCP.App.exe --show` (из кнопки на ленте Revit, меню «Пуск» или ярлыка) второй процесс не открывает дублирующее окно, а отправляет команду `{"cmd":"show","tab":"activity"}` в `RevitMCP-App-Control` и сразу завершается.
- Работающий экземпляр разворачивает окно из трея/свёрнутого состояния и выводит его на передний план (`Activate()`).
- Если `RevitMCP.App` ещё не запущен — кнопка на ленте Revit просто стартует `RevitMCP.App.exe --show`.

### 2.2. Канал событий активности (без блокировки Revit)
- **Хранилище истории:** `%LocalAppData%\RevitMCP\activity.jsonl` (append-only NDJSON, автоматическая ротация при > 500 записей / > 2 МБ). Записывается атомарно в фоне с коротким именованным мьютексом/файловым замком — даже если `RevitMCP.App` закрыт, история действий не теряется.
- **Live-доставка:** при появлении события `RevitMCP.Plugin` (и `RevitMCP.Cli` для локальных инструментов вроде `query_sql` / `stage_sql` / `launch_revit`) делает неблокирующий fire-and-forget push в `RevitMCP-App-Control` (таймаут подключения 50 мс — если приложение не запущено, мгновенный no-op).
- **Модель события (`ActivityEvent`):**
  - `Id`, `TimestampUtc`, `ProcessId`, `RevitVersion`, `DocumentTitle`, `AgentName`, `ToolName`, `Summary`, `Status` (`Running` / `Success` / `Error`), `DurationMs`, `AffectedElementIds` (`long[]`), `ErrorMessage`.
- **Выделение элементов в Revit:** кнопка «Выбрать в Revit (N)» на карточке в `RevitMCP.App` отправляет стандартный JSON-RPC запрос `manage_selection` (`action: "set"`, `elementIds`) в Named Pipe нужного `ProcessId` Revit.

### 2.3. Замена `RevitMCP.Updater`
- Все CLI-аргументы `RevitMCP.Updater.exe` переносятся 1-в-1 в `RevitMCP.App.exe`:
  - `--tray` — запуск свёрнутым в системный трей (для автозапуска Windows).
  - `--show [--tab activity|clients|updates|settings]` — открыть/поднять главное окно на нужной вкладке.
  - `--background` — тихая проверка обновлений (по расписанию Windows Task Scheduler); если найдено обновление — показывает уведомление в трее и обновляет бейдж.
  - `--manual` — открыть окно сразу на вкладке «Обновления» и запустить проверку.
  - `--install` — открыть вкладку «Обновления» и начать скачивание/установку.
  - `--post-install` — показать системное уведомление после установки/обновления.
  - `--register-task` / `--unregister-task` — регистрация/удаление задачи планировщика Windows.
  - `--repair` — завершение прерванного обновления.
- Проект `src/RevitMCP.Updater` удаляется из решения, а `UpdateStateStore.GetUpdaterExePath(...)` / `build-installer.ps1` / `installer/RevitMCP.iss` / `RevitMCP.Cli` переводятся на `bin\app\RevitMCP.App.exe`.

---

## 3. Дизайн нового UI (`RevitMCP.App`) — Material Design 3 (Минимализм)

### 3.1. Визуальная система (чистый MD3 на Avalonia 11)
Собственная лёгкая тема `Themes/MaterialDark.axaml` на **Avalonia 11** (FluentTheme base + кастомные MD3-токены и CSS-подобные селекторы):
- **Размер окна:** `920 × 620` по умолчанию (минимум `740 × 500`), запоминание положения/размера в `settings.json`.
- **Тональные поверхности (Elevation через цвет, минимум рамок):**
  - `Surface` (фон контента): `#111318`
  - `SurfaceContainerLow` (навигация): `#171A21`
  - `SurfaceContainer` (карточки): `#1E222B`
  - `SurfaceContainerHigh` (hover / пилюли): `#272C37`
  - `OutlineVariant` (едва заметные границы): `#2B303C`
  - `Primary` (акцент): `#60A5FA` / `PrimaryContainer`: `#1E3A5F` (`OnPrimaryContainer`: `#DBEAFE`)
  - Статусы (мягкие тональные бейджи): Ready/Connected `#34D399`, EditMode/Pending `#FBBF24`, Error/Busy `#F87171`, Muted `#8E95A6`
- **Формы и воздух (Shape & Spacing):**
  - Скругления: карточки `12px`, кнопки-пилюли (`CornerRadius="16"`), активный пункт навигации — мягкая MD3-пилюля (`PrimaryContainer`).
  - Типографика: `Segoe UI Variable` (fallback `Segoe UI`), щедрые отступы (`16–24px`), без визуального мусора, эмодзи и двойных рамок.
  - Контролы в стиле MD3: **Toggle Switch** вместо устаревших чекбоксов, **Segmented Buttons** для выбора языка (`RU | EN`) и профиля (`Code | Full`), **Filter Chips** для переключения между окнами Revit.
- **Скроллбар:** тонкий (`6px`), скруглённый (`CornerRadius="3"`), полупрозрачный ползунок без стрелок и светлого трека.
- **Компоновка:** чистый **левый Navigation Drawer (`200px`)** + **просторная рабочая область (`*`)**.

```text
+--------------------------------------------------------------------------+
|  Revit MCP                                                   _   []   x  |
+--------------------+-----------------------------------------------------+
|  Revit MCP         |  Активность                                         |
|  v3.1.0            |  [ ● Revit 2025 · Sample.rvt ]  [ Все окна ]        |
|                    |                                                     |
|  ( Активность  )   |  +-----------------------------------------------+  |
|    AI-клиенты      |  |  Antigravity  ·  14:22  ·  42 мс    Готово    |  |
|    Обновления  ●   |  |  Проверяю параметры стен                      |  |
|    Настройки       |  |  [ Выбрать в Revit (12) ]                     |  |
|                    |  +-----------------------------------------------+  |
|                    |                                                     |
|                    |  +-----------------------------------------------+  |
|                    |  |  OpenCode  ·  14:20  ·  1.2 с       Готово    |  |
|                    |  |  Синхронизирую базу модели                    |  |
|--------------------|  +-----------------------------------------------+  |
|  ● 1 Revit активен |                                                     |
+--------------------+-----------------------------------------------------+
```

### 3.2. Разделы приложения

#### 1. Вкладка «Активность» (`Activity`)
- **Фильтр-чипы запущенных Revit (MD3 Filter Chips):** компактные пилюли сверху (`● Revit 2025 · Sample.rvt`, `● Revit 2021 · AR.rvt`). Клик фильтрует ленту по выбранному окну; если Revit не запущен — спокойная карточка «Нет запущенных окон Revit».
- **Минималистичная панель действий:** фильтр (`Все` / `В работе` / `Ошибки`) и кнопка `Очистить`.
- **Карточки активности:** максимум смысла, минимум шума — агент, время, длительность, понятная сводка и мягкий тональный бейдж статуса. При наличии элементов — аккуратная кнопка-пилюля `Выбрать в Revit (N)` (через IPC `manage_selection`). При ошибке — раскрываемый блок с деталями.

#### 2. Вкладка «AI-клиенты» (`AI Apps`)
- В шапке: две спокойные кнопки — `Обновить` и `Подключить найденные`.
- **2-колоночная сетка карточек (10 приложений)**, сортировка: Подключено → Не подключено → Не установлено.
- На карточке только главное: название + мягкий тональный бейдж статуса + путь к конфигу приглушённым шрифтом + одна кнопка-пилюля (`Подключить` / `Отключить`).
- Уведомление об успехе/ошибке в виде аккуратного MD3 Snackbar внизу/сверху (исчезает само или по клику). Перед правкой всегда создаётся `.revitmcp.bak`.

#### 3. Вкладка «Обновления» (`Updates`)
- Одна главная карточка: текущая версия, дата проверки, кнопка `Проверить обновления` (или `Установить v...` с плавным прогресс-баром скачивания / SHA-256 / ожидания закрытия Revit).
- Ниже — чистая лента «Что нового» (Markdown, RU/EN) в карточках с большим количеством воздуха.

#### 4. Вкладка «Настройки» (`Settings`)
- Сгруппированные карточки настроек без лишних подписей:
  - **Язык:** Segmented Button (`Русский` | `English`).
  - **Профиль инструментов MCP:** Segmented Button (`Code` | `Full`) с краткой строкой-пояснением.
  - **Приложение:** Toggle Switch `Сворачивать в трей при закрытии`, Toggle Switch `Запускать в трее при старте Windows`.
  - **Обновления:** Toggle Switch `Проверять обновления автоматически`.
  - **Кэш:** размер временных файлов (`model.db`, `scripts`, `outputs`) + кнопка `Очистить кэш`.

### 3.3. Системный трей (`Avalonia.Controls.TrayIcon`)
- Иконка `RevitMCP.ico` в трее с динамическим tooltip (`Revit MCP — 1 Revit активен` / `Revit MCP — нет активных Revit`).
- Двойной клик по иконке → показать/поднять главное окно.
- Контекстное меню (ПКМ):
  - `Открыть Revit MCP` (жирным)
  - Сепаратор + список активных окон Revit (только чтение / клик открывает вкладку Активность с фильтром)
  - `Подключить AI-клиенты`
  - `Проверить обновления`
  - Сепаратор
  - `Выход` (полностью завершает приложение).

---

## 4. План реализации (шаги)

### Этап 1. Общее ядро в `RevitMCP.Shared` *(готово)*
- [x] Добавить модели и хранилище `ActivityEvent` + `ActivityFeedStore` (`%LocalAppData%\RevitMCP\activity.jsonl`, потокобезопасная запись, ротация 500 записей, чтение хвоста).
- [x] Добавить лёгкий клиент/сервер `AppControlPipe` (`RevitMCP-App-Control`) для команд `show` (с опциональной вкладкой) и live-уведомлений `activity`.
- [x] Обновить `UpdateStateStore` / `InstalledVersionProbe` — пути перенацелить на `bin\app\RevitMCP.App.exe` (с fallback на старый `updater` при миграции).
- [x] Довести `AiClientConfigRegistrar` (уже реализован, 10 приложений).

### Этап 2. Вырезание `DockablePane` и WPF из `RevitMCP.Plugin` *(готово)*
- [x] Удалить `AgentActivityDockablePane.xaml` и `AgentActivityDockablePane.xaml.cs`.
- [x] Убрать XAML-страницы локализации из `RevitMCP.Plugin.csproj`.
- [x] Заменить вызовы `_dockablePane.AddActivity(...)` в `IpcContext`, `NamedPipeIpcServer`, `ModelDbIpcHandler`, `IpcRequestHelper`, `ScriptingIpcHandler` и `RevitMcpApp` на `ActivityEventPublisher` (пишет в `ActivityFeedStore` + fire-and-forget в `AppControlPipe`).
- [x] Изменить кнопку на ленте Revit (`OpenRevitMcpAppCommand`): по нажатию шлёт `show` в `AppControlPipe`, а если приложение не запущено — стартует `RevitMCP.App.exe --show`.
- [x] Проверить сборку `RevitMCP.Plugin` под R2020 и R2025 (0 ошибок, 0 предупреждений).

### Этап 3. Каркас `RevitMCP.App` (Avalonia 11) + новый дизайн + системный трей *(готово)*
- [x] Создать проект `src/RevitMCP.App/RevitMCP.App.csproj` (`net8.0`, Avalonia 11 `Avalonia.Desktop` + `Avalonia.Themes.Fluent` + `Avalonia.Fonts.Inter`, ссылка на `RevitMCP.Shared`).
- [x] Реализовать single-instance `Mutex` + сервер `AppControlPipe` + базовые CLI-флаги (`--tray`, `--show`, `--tab`, `--pid`).
- [x] Создать новую тёмную дизайн-систему Material Design 3 (`Themes/MaterialDark.axaml`): кастомный тонкий `ScrollBar`, стили карточек (`BoxShadow`, `CornerRadius="12"`), кнопок-пилюль, бейджей, `ToggleSwitch`, `Segmented` переключателей, вкладок сайдбара.
- [x] Реализовать `MainWindow` (левый Navigation Drawer + 4 раздела + индикатор активных Revit) и системный трей (`TrayIcon` + `NativeMenu` + сворачивание в трей).

### Этап 4. Вкладки «Активность» и «AI-клиенты» *(готово)*
- [x] Реализовать `ActivityView`: опрос `SessionRegistry` (раз в 2 с, `ToolTip` на нижней пилюле) + подписка на `AppControlPipe` / `ActivityFeedStore`, чипы фильтрации только по проектам с реальной активностью (`DocumentKey`), умная кнопка «Очистить проект / Очистить всё».
- [x] Реализовать кнопку «Выбрать в Revit (N)» через легковесный Named Pipe клиент (`manage_selection` в нужный `processId`).
- [x] Реализовать `AiClientsView`: 2-колоночная сетка 10 клиентов на `AiClientConfigRegistrar`, автодетекция, «Подключить найденные», «Подключить / Отключить», MD3 Snackbar.

### Этап 5. Перенос `RevitMCP.Updater` + вкладка «Настройки» *(готово)*
- [x] Перенести `UpdateService`, `UpdateTaskRegistrar`, `UpdateLog` из `RevitMCP.Updater` в `RevitMCP.App/Updates/`.
- [x] Реализовать `UpdatesView`: реальная проверка через `FetchManifestAsync`, прогресс-бар скачивания/SHA-256/ожидания Revit/установки, история «Что нового» (RU/EN).
- [x] Реализовать `SettingsView`: язык RU/EN, профиль `code`/`full`, сворачивание в трей, автозапуск Windows, автообновления (расписание Windows), очистка кэшей.
- [x] Удалить устаревший проект `src/RevitMCP.Updater` и заменить его на `src/RevitMCP.App` в `RevitMCP.sln`.

### Этап 6. Интеграция с `RevitMCP.Cli`, инсталлятором и CI *(готово)*
- [x] Обновить `build-installer.ps1` и `installer/RevitMCP.iss`: публиковать `RevitMCP.App` в `bin\app`, проверять `.NET 8 Runtime`, включать автозапуск в трей по умолчанию, создавать ярлык в меню «Пуск», запускать `RevitMCP.App.exe --show --tab clients` после интерактивной установки.
- [x] Обновить `.github/workflows/ci.yml` (добавить сборку `RevitMCP.App`, убрать `RevitMCP.Updater`).
- [x] Обновить `README.md`, `README.ru.md`, `CHANGELOG.md`, `docs/whats-new/*.md` и `Directory.Build.props` (`4.0.0`).

### Этап 7. Тестирование, превью и релиз
- [ ] Добавить unit-тесты для `ActivityFeedStore`, `AppControlPipe` (в дополнение к уже написанным `CliToolRunnerTests` и `AiClientConfigRegistrarTests`).
- [ ] Проверить сборку всех проектов (`R2019`–`R2027`, `RevitMCP.Cli`, `RevitMCP.App`, `RevitMCP.Tests`).
- [ ] Запустить `RevitMCP.App.exe` вживую и проверить все 4 вкладки, трей, переключение языка и поднятие окна по `--show`.
- [ ] Обновить `CHANGELOG.md`, `docs/whats-new/*.md`, `README*.md`, `Directory.Build.props`, открыть PR, дождаться зелёного CI, смержить (закрыв `#1` и `#5`) и выпустить релиз.

---

## 5. Принятые решения

1. **UI-фреймворк:** **Avalonia 11** (`net8.0`, `Avalonia.Desktop`) — современный Material Design 3 с CSS-подобными стилями, встроенный `TrayIcon` + `NativeMenu`, Skia-рендерер, кроссплатформенность и ~35 МБ RAM.
2. **Поставка `.NET 8`:** framework-dependent (лёгкая сборка) + проверка и автоматическое предложение/доустановка `.NET 8 Runtime` в инсталляторе (`installer/RevitMCP.iss`).
3. **Автозапуск в трей:** включён по умолчанию при установке (с переключателем в «Настройках»).
4. **Релиз и публикация:** поэтапная разработка с превью; версию и публикацию утверждаем отдельно по готовности.
