# Техническая спецификация: Revit MCP (SQLite + Staged Apply + C# Execution)

## 1. Архитектурная концепция

Вместо десятков узкоспециализированных MCP-инструментов используется трёхуровневая гибридная модель:

1. **Чтение, поиск, аналитика и аудит (`sync_db` + `query_sql`)** — выполняются на локальном снимке модели в SQLite. Агент получает данные за 1–2 SQL-запроса без нагрузки на UI-поток Revit и без передачи громоздких JSON-простыней в контекст.
2. **Табличные правки без написания C#-кода (`stage_sql` + `apply_changes`)** — агент формирует пакет изменений в буферных таблицах SQLite (`staged_*`), проверяет дифф («было → станет») и вызывает `apply_changes`. Вся рутина Revit API (конвертация единиц и `StorageType`, проверка `IsReadOnly` и совместной работы, разбиение на чанки, подавление предупреждений, транзакции) выполняется детерминированным C#-кодом в плагине.
3. **Моделирование, геометрия и сложный API (`execute_csharp`)** — выполняются напрямую через Revit API (Roslyn) с хост-обёрткой, управляемой транзакцией и перехватом предупреждений.

### Разделение процессов (`RevitMCP.Cli` vs `RevitMCP.Plugin`)
* **SQLite живёт в процессе `RevitMCP.Cli` (.NET 8).** Плагин `RevitMCP.Plugin` (Revit 2019–2027, `.NET Framework 4.8` / `.NET 8`) не подгружает нативный `e_sqlite3.dll` внутрь `Revit.exe` — это исключает конфликты версий с другими плагинами (pyRevit и др.) и не нагружает UI-поток Revit при выполнении `SELECT`.
* **Потоковая выгрузка без нагрузки на память:** при `sync_db` плагин не сериализует миллионы строк в один гигантский JSON (что вызывает фрагментацию LOH и `OutOfMemoryException` в `.NET Framework 4.8`), а потоково пишет компактный временный файл (NDJSON/TSV в `%TEMP%`, расход памяти < 20 МБ) и передаёт путь по IPC. `RevitMCP.Cli` заливает его в SQLite одной транзакцией и удаляет файл.
* При `apply_changes` CLI отправляет в плагин только компактный пакет изменений со статусом `pending`.

### Цели архитектуры
* Снижение расхода токенов (`output` / `thinking`) за счёт исключения одноразовых C#-скриптов для сбора элементов и правки параметров.
* Безопасность массовых правок в рабочих моделях (Worksharing): предпросмотр диффа, `dry_run`, чанки и проверка занятости элементов.
* Стабильность prompt caching за счёт компактного и неизменного набора инструментов.

### Граница ответственности: Data (SQLite) vs Modeling (`execute_csharp`)
SQLite — это **не 3D-движок и не полное зеркало Revit API**, а табличный каталог данных модели (атрибуты, связи, пространственные метаданные и массовые табличные правки).

* **В SQLite (Data) кладём** всё, по чему агент делает `WHERE` / `GROUP BY` / `JOIN`, аудит или массовую классификацию/правку атрибутов:
  * элементы, типы, уровни, связанные RVT-файлы (`elements`, `levels`, `links`);
  * все параметры экземпляра и типа (`parameters`, `param_defs`, `lookup_elements`);
  * состав и связи документации (`views`, `sheets`, `viewports`, `schedule_instances` — без координат компоновки на листе);
  * реляционные связи элементов (`element_relations`: хосты, помещения `Room`/`FromRoom`/`ToRoom`, группы, сборки, вложенные семейства);
  * статусы помещений и компактные пространственные метаданные (`spatial_elements`, `geometry`: опорная точка/отрезок и `BoundingBox` в мм, строго `ReadOnly` — для расписки элементов по уровням/отметкам, разбивки по секциям/осям и поиска «улетевших» элементов).
* **В `execute_csharp` (Modeling & Actions) остаётся** всё, что меняет геометрию, компоновку, графику или схему проекта:
  * создание, перемещение, вращение, подрезка, соединение элементов и компоновка видовых экранов на листах;
  * точная 3D-геометрия (`Solid`, `Face`, `Mesh`, `CurveLoop`, точные коллизии `ElementIntersectsElementFilter`);
  * создание и привязка общих параметров, настройка фильтров видов, графики, размеров и марок.
* **Совместная работа:** для задач моделинга агент сначала за миллисекунды находит целевые `element_id` / `unique_id` через `query_sql`, а затем передаёт готовый список ID в короткий скрипт `execute_csharp`.

---

## 2. Стратегия идентификации (устойчивость к Worksharing)

В моделях совместной работы `ElementId` **нельзя** использовать как единственный первичный ключ: при синхронизации с файлом хранилища (SWC) Revit может перенумеровать `ElementId` недавно созданных элементов. С другой стороны, `UniqueId` (строка ~45 байт) слишком тяжёл для таблицы `parameters` на миллионы строк, а `DocumentChanged.GetDeletedElementIds()` возвращает только `ElementId` (уже удалённого элемента нет в документе, его `UniqueId` из Revit не получить).

Поэтому в `elements` используется **тройка ключей**:

| Поле | Тип | Назначение |
| :--- | :--- | :--- |
| `row_id` | `INTEGER PRIMARY KEY` | Внутренний неизменный суррогатный ключ SQLite. На него ссылается `parameters` — быстрые `JOIN` и минимальный размер БД. При смене `element_id` после SWC не меняется. |
| `unique_id` | `TEXT NOT NULL UNIQUE` | **Канонический стабильный ключ элемента.** Переживает SWC и переоткрытие файла. Используется в `staged_*` и при поиске элемента в `apply_changes` через `doc.GetElement(uniqueId)`. |
| `element_id` | `INTEGER` (индекс) | Текущий `ElementId` в открытой сессии Revit. Нужен для `GetDeletedElementIds()`, выделения в интерфейсе (`Selection`), логов и `execute_csharp`. |

* **Исключения (не-элементы):** системные параметры (`BuiltInParameter`), системные категории (`BuiltInCategory`) и рабочие наборы (`Workset`) не имеют `Element.UniqueId`. Для параметров вводится отдельный справочник `param_defs` с ключом по `param_id` + `guid`.

---

## 3. Текущий статус и оставшиеся работы

### Реализовано (схема `model.db` v3)
* **Чтение и аналитика:** `sync_db` (NDJSON-поток, скоупы `categories`, `activeViewOnly`, `includeParams`, `paramNames` с масками, `includeLinks`/`linkNames`) + `query_sql` (`ReadOnly`, `limit` до 1000).
* **Связанные модели:** `links` и `link_row_id` (строго `ReadOnly`).
* **Табличная запись:** `stage_sql` (`staging.db` + `ATTACH model.db?mode=ro` + `sqlite3_set_authorizer`) → `apply_changes` (`staged_type_changes` → `staged_param_updates` → `staged_deletes`, конвертация единиц, проверка `WorksharingUtils.GetCheckoutStatus`, `dryRun`, `atomic`/`best_effort`, авто-батчинг 25/500/100, компактные `warnings`, панель активности `AgentActivityDockablePane`).
* **Модульные расширения 5А–5В (выключены по умолчанию):**
  * `includeViews`: `views`, `sheets`, `viewports`, `schedule_instances`, `v_sheet_views`.
  * `includeGeometry`: `geometry` (координаты и `BoundingBox` в мм, Internal Origin), `spatial_elements` (`Room`/`Space`/`Area`).
  * `includeRelations`: `element_relations` (хост, вложенное семейство, группа, сборка, `Room`/`FromRoom`/`ToRoom` по стадии создания).

### Оставшиеся работы

#### A. Улучшения описаний MCP-инструментов
1. **`query_sql`:** добавить компактную шпаргалку по ключевым колонкам (`elements.row_id`, `elements.unique_id`, `elements.element_id`, `param_defs.param_id`, `parameters.element_row_id`, и т. д.), чтобы агент не падал на первом запросе (`no such column: id`) и не тратил шаг на `sqlite_master`.
2. **`sync_db`:** явно указать в описании, что при прямом подключении к `dbPath` из внешних скриптов (например, Python `sqlite3` для генерации Excel-отчётов) файл нужно открывать в режиме только чтения (`file:<dbPath>?mode=ro`), чтобы не блокировать следующий `sync_db`.

#### B. Проверка актуальности снимка и ленивый дельта-синк (Этап 4)
* **Уровень 1 — Мгновенная проверка актуальности (`syncMode: "up_to_date"`, < 50 мс):**
  * В `meta` сохраняются: `doc_version_guid` и `doc_number_of_saves` (`Document.GetDocumentVersion(doc)` — есть во всех версиях Revit 2019–2027), `doc_is_modified`, `plugin_session_id`, `plugin_change_seq`, `scope_hash`, `units_hash`.
  * При вызове `sync_db` (при `forceFull: false`) CLI передаёт сохранённое состояние `meta` в плагин. Если совпадают `doc_version_guid`, `doc_number_of_saves`, `scope_hash`, `units_hash` и (либо та же сессия Revit и `plugin_change_seq` не вырос, либо документ открыт с `IsModified == false`) — экспорт не запускается, возвращается `syncMode: "up_to_date"`.
* **Уровень 2 — Ленивый дельта-синк через `Application.DocumentChanged` (без узкого горла):**
  * **Трекер в памяти плагина (`DocumentChangeTracker`):** подписывается на `DocumentChanged` и `DocumentClosed`. Внутри обработчика **запрещено** читать параметры, обращаться к диску или IPC — он только за < 1 мс инкрементирует `change_seq` и добавляет `ElementId` в `DirtyIds` (`Added ∪ Modified`) и `DeletedIds` (удаляя `Deleted` из `DirtyIds`).
  * **Предохранитель переполнения:** если `DirtyIds.Count + DeletedIds.Count > 10 000` (крупный `Undo`, массовый SWC), выставляется `RequiresFullSync = true`, `HashSet` очищается, и следующий `sync_db` делает полный снимок.
  * **Гранулярность обновления — уровень элемента:** `DocumentChanged` не сообщает конкретные изменённые параметры, только `ElementId`. При `syncMode: "delta"`:
    * `DeletedElementIds` удаляются из `elements` (`WHERE link_row_id = 0 AND element_id IN (...)`) — `ON DELETE CASCADE` автоматически чистит `parameters`, `geometry`, `views`, `element_relations`.
    * `DirtyIds` (включая их типоразмеры при необходимости) выгружаются заново в рамках текущего скоупа и обновляются через `UPSERT` по `(link_row_id, unique_id)` с сохранением `row_id` и заменой их строк в `parameters` / таблицах 5А–5В.
    * `levels` и `lookup_elements` обновляются целиком (объём минимальный).
  * **Совместная работа с `apply_changes`:** после коммита `apply_changes` либо прогоняет накопленный за транзакцию список `DocumentChanged` через тот же дельта-конвейер (ловя каскадные пересчёты Revit: формулы, зависимые элементы, авто-удаление марок/размеров), либо синхронизирует `plugin_change_seq` в `meta`, чтобы следующий `sync_db` не перевыгружал уже применённые правки.
  * **Защита от смены связей / скоупа:** при изменении `scope_hash`, `units_hash`, смене `doc_version_guid` (после чужого SWC или переоткрытия изменённого файла) или при `includeLinks: true` (изменения внутри связанных RVT не стреляют `DocumentChanged` хоста) выполняется полный `sync_db`.

---

## 4. Схема базы данных SQLite (схема v3)

База создаётся во временной директории под конкретный открытый документ по стабильному ключу `doc_key` на базе `doc.ProjectInformation.UniqueId` (работает во всех версиях Revit 2019–2027, включая ещё не сохранённые файлы с пустым `doc.PathName`). Включаются `PRAGMA foreign_keys = ON; PRAGMA journal_mode = WAL;`.

### 4.1. Основная база снимка (`model.db`, для агента — `ReadOnly`)

```sql
-- Метаданные снимка (Этап 1)
CREATE TABLE meta (
    key   TEXT PRIMARY KEY,
    value TEXT NOT NULL
); -- doc_key, doc_title, doc_path, revit_version, is_workshared, synced_at_utc, db_revision, scope_json

-- Связанные файлы (Этап 2Б)
CREATE TABLE links (
    link_row_id INTEGER PRIMARY KEY AUTOINCREMENT,
    unique_id   TEXT NOT NULL UNIQUE,
    element_id  INTEGER NOT NULL,
    name        TEXT NOT NULL,
    doc_title   TEXT,
    doc_path    TEXT,
    is_loaded   INTEGER NOT NULL DEFAULT 0
);

-- Уровни (Этап 1 + 2Б)
CREATE TABLE levels (
    row_id      INTEGER PRIMARY KEY AUTOINCREMENT,
    link_row_id INTEGER NOT NULL DEFAULT 0, -- 0 = хост, >0 = links.link_row_id
    unique_id   TEXT NOT NULL,
    element_id  INTEGER NOT NULL,
    name        TEXT NOT NULL,
    elev_mm     REAL NOT NULL,
    UNIQUE(link_row_id, unique_id)
);

-- Элементы и типоразмеры модели (Этап 1 + 2Б)
-- Типоразмеры (ElementType) хранятся здесь же с is_type = 1,
-- чтобы parameters ссылалась на единую таблицу elements с ON DELETE CASCADE.
CREATE TABLE elements (
    row_id        INTEGER PRIMARY KEY AUTOINCREMENT,
    link_row_id   INTEGER NOT NULL DEFAULT 0, -- 0 = хост, >0 = links.link_row_id
    unique_id     TEXT NOT NULL,
    element_id    INTEGER NOT NULL,
    is_type       INTEGER NOT NULL DEFAULT 0, -- 0 = экземпляр, 1 = типоразмер
    category      TEXT NOT NULL,
    category_id   INTEGER NOT NULL,           -- BuiltInCategory int
    family_name   TEXT,
    type_name     TEXT,
    type_row_id   INTEGER REFERENCES elements(row_id) ON DELETE SET NULL,
    level_row_id  INTEGER REFERENCES levels(row_id)   ON DELETE SET NULL,
    workset_name  TEXT,
    UNIQUE(link_row_id, unique_id)
);

CREATE INDEX idx_elements_eid     ON elements(element_id);
CREATE INDEX idx_elements_cat_lvl ON elements(is_type, category, level_row_id);
CREATE INDEX idx_elements_type    ON elements(family_name, type_name);
CREATE INDEX idx_elements_typerow ON elements(type_row_id);
CREATE INDEX idx_elements_link    ON elements(link_row_id, is_type, category);

-- Удобное представление только по типоразмерам (Этап 1 + 2Б)
CREATE VIEW v_types AS
SELECT row_id, link_row_id, unique_id, element_id, category, category_id, family_name, type_name
FROM elements
WHERE is_type = 1;

-- Справочник определений параметров (Этап 2)
-- Устраняет коллизии одинаковых имён параметров и сокращает размер БД в 3-5 раз.
CREATE TABLE param_defs (
    param_id       INTEGER PRIMARY KEY, -- Parameter.Id (<0 BuiltInParameter, >0 Project/Shared)
    name           TEXT NOT NULL,
    guid           TEXT,                -- GUID для SharedParameter (NULL для системных/проектных)
    built_in_param TEXT,                -- Имя BuiltInParameter, если применимо
    storage_type   TEXT NOT NULL,       -- 'String' | 'Integer' | 'Double' | 'ElementId'
    spec_type_id   TEXT,                -- ForgeTypeId / ParameterType (тип физической величины)
    unit_type_id   TEXT,                -- Канонический ID единицы (ForgeTypeId.TypeId 2021+ / DisplayUnitType 2019-2020) из Project Units для точной обратной конвертации
    unit_symbol    TEXT                 -- Отображаемое обозначение ('мм', 'м²', 'м³', '°' и т.д.) для удобства агента
);

CREATE INDEX idx_param_defs_name ON param_defs(name);
CREATE INDEX idx_param_defs_guid ON param_defs(guid);

-- Справочник вспомогательных элементов для StorageType.ElementId (Этап 2)
CREATE TABLE lookup_elements (
    unique_id  TEXT PRIMARY KEY,        -- для Workset — строковый Guid
    element_id INTEGER NOT NULL,
    kind       TEXT NOT NULL,           -- 'material' | 'phase' | 'workset'
    name       TEXT NOT NULL
);

CREATE INDEX idx_lookup_kind_name ON lookup_elements(kind, name);

-- Значения параметров (Этап 2)
-- Для экземпляров хранятся только параметры экземпляра, для типов (is_type=1) — параметры типа.
CREATE TABLE parameters (
    element_row_id   INTEGER NOT NULL REFERENCES elements(row_id) ON DELETE CASCADE,
    param_id         INTEGER NOT NULL REFERENCES param_defs(param_id),
    value_text       TEXT,    -- Отображаемое значение (AsString / AsValueString)
    value_num        REAL,    -- Числовое значение в единицах unit_type_id (или Integer для Yes/No)
    value_element_id INTEGER, -- ElementId для StorageType.ElementId (материалы, уровни, фазы)
    is_readonly      INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY (element_row_id, param_id)
);

CREATE INDEX idx_params_param ON parameters(param_id);

-- Единое представление: параметры экземпляра + унаследованные параметры его типа (Этап 2)
-- Поле owner_unique_id всегда указывает на реального владельца параметра (экземпляр или тип),
-- чтобы агент передавал правильный target_unique_id в staged_param_updates.
CREATE VIEW v_element_params AS
SELECT
    e.row_id           AS element_row_id,
    e.link_row_id      AS link_row_id,
    e.unique_id        AS element_unique_id,
    e.unique_id        AS owner_unique_id,
    e.element_id       AS element_id,
    e.category         AS category,
    d.param_id         AS param_id,
    d.name             AS param_name,
    d.guid             AS param_guid,
    d.storage_type     AS storage_type,
    d.unit_symbol      AS unit_symbol,
    p.value_text       AS value_text,
    p.value_num        AS value_num,
    p.value_element_id AS value_element_id,
    p.is_readonly      AS is_readonly,
    0                  AS is_type_param
FROM elements e
JOIN parameters p ON p.element_row_id = e.row_id
JOIN param_defs d ON d.param_id = p.param_id
WHERE e.is_type = 0
UNION ALL
SELECT
    e.row_id           AS element_row_id,
    e.link_row_id      AS link_row_id,
    e.unique_id        AS element_unique_id,
    t.unique_id        AS owner_unique_id,
    e.element_id       AS element_id,
    e.category         AS category,
    d.param_id         AS param_id,
    d.name             AS param_name,
    d.guid             AS param_guid,
    d.storage_type     AS storage_type,
    d.unit_symbol      AS unit_symbol,
    p.value_text       AS value_text,
    p.value_num        AS value_num,
    p.value_element_id AS value_element_id,
    p.is_readonly      AS is_readonly,
    1                  AS is_type_param
FROM elements e
JOIN elements t   ON t.row_id = e.type_row_id
JOIN parameters p ON p.element_row_id = e.type_row_id
JOIN param_defs d ON d.param_id = p.param_id
WHERE e.is_type = 0 AND e.type_row_id IS NOT NULL;

-- Модульные таблицы-расширения 1-к-1 (включаются флагами sync_db: includeViews, includeGeometry, includeRelations)
-- views(element_row_id, name, view_type, scale, is_template, template_row_id, level_row_id, discipline)
-- sheets(element_row_id, sheet_number, sheet_name, is_placeholder)
-- viewports(element_row_id, sheet_row_id, view_row_id, detail_number)
-- schedule_instances(element_row_id, sheet_row_id, schedule_row_id)
-- v_sheet_views(sheet_row_id, sheet_number, sheet_name, viewport_row_id, detail_number, view_row_id, view_name, view_type, scale, template_row_id)
-- geometry(element_row_id, loc_kind, loc_x_mm, loc_y_mm, loc_z_mm, end_x_mm, end_y_mm, end_z_mm, rotation_deg, min_x_mm, min_y_mm, min_z_mm, max_x_mm, max_y_mm, max_z_mm)
-- spatial_elements(element_row_id, kind, number, name, area_m2, volume_m3, is_placed, is_enclosed)
-- element_relations(element_row_id, host_row_id, super_component_row_id, group_row_id, assembly_row_id, room_row_id, from_room_row_id, to_room_row_id)
```

### 4.2. Буферная база изменений (`staging.db`, Этап 3)

Для `stage_sql` открывается **`staging.db` как основная база (`main`, `ReadWrite`)**, а снимок `model.db` подключается через `ATTACH 'file:model.db?mode=ro' AS model`. Дополнительно включается `sqlite3_set_authorizer` (разрешены только `SELECT` по `model.*` и `INSERT`/`UPDATE`/`DELETE` по `staged_*`; запрещены `DROP`, `ALTER`, `PRAGMA`, `ATTACH`). Таким образом `model.db` физически защищена от записи на уровне файлового дескриптора SQLite.

```sql
-- Очередь правок параметров
CREATE TABLE staged_param_updates (
    change_id             INTEGER PRIMARY KEY AUTOINCREMENT,
    target_unique_id      TEXT NOT NULL,     -- owner_unique_id экземпляра ИЛИ типоразмера
    param_id              INTEGER NOT NULL,  -- из model.param_defs (исключает неоднозначность имён)
    new_value_text        TEXT,              -- для String или SetValueString (например, "250 мм")
    new_value_num         REAL,              -- для Double (в unit_type_id) или Integer
    new_element_id        INTEGER,           -- ElementId для StorageType.ElementId (-1 для <Нет>)
    new_element_unique_id TEXT,              -- стабильный unique_id для StorageType.ElementId (приоритетнее new_element_id)
    value_mode            TEXT NOT NULL DEFAULT 'auto', -- 'auto' | 'value_string' | 'typed' | 'clear'
    note                  TEXT,              -- опциональный комментарий агента
    -- Служебные поля жизненного цикла и диагностики ошибок
    status                TEXT NOT NULL DEFAULT 'pending', -- 'pending' | 'applied' | 'skipped' | 'failed'
    error_code            TEXT,              -- not_found | checked_out | param_not_found | is_type_param_use_type_id | readonly | already_filled | unchanged | type_mismatch | set_failed | revit_error | chunk_rolled_back
    error_message         TEXT               -- человекочитаемое описание от C# / Revit
);

CREATE INDEX idx_staged_params_status ON staged_param_updates(status);
-- Исключает случайные дубли pending-правок одного и того же параметра одного элемента
CREATE UNIQUE INDEX ux_staged_params_pending
    ON staged_param_updates(target_unique_id, param_id)
    WHERE status = 'pending';

-- Очередь смены типоразмеров
CREATE TABLE staged_type_changes (
    change_id          INTEGER PRIMARY KEY AUTOINCREMENT,
    target_unique_id   TEXT NOT NULL,
    new_type_unique_id TEXT NOT NULL,
    status             TEXT NOT NULL DEFAULT 'pending',
    error_code         TEXT,
    error_message      TEXT
);

CREATE UNIQUE INDEX ux_staged_types_pending
    ON staged_type_changes(target_unique_id)
    WHERE status = 'pending';

-- Очередь удаления элементов
CREATE TABLE staged_deletes (
    change_id         INTEGER PRIMARY KEY AUTOINCREMENT,
    target_unique_id  TEXT NOT NULL,
    status            TEXT NOT NULL DEFAULT 'pending',
    error_code        TEXT,
    error_message     TEXT
);

CREATE UNIQUE INDEX ux_staged_deletes_pending
    ON staged_deletes(target_unique_id)
    WHERE status = 'pending';
```

Для предпросмотра перед `apply_changes` используется представление `v_staged_diff`, соединяющее `staged_param_updates` с `model.elements`, `model.param_defs` и текущими значениями из `model.parameters` («было → станет»).

---

## 5. Контракты MCP-инструментов

### 5.1. `sync_db` (Этап 1+)
* **Назначение:** выгрузить или обновить снимок открытого документа Revit в SQLite.
* **Входные параметры:**
  * `categories` (string[], optional) — фильтр категорий (если не указан — базовый модельный профиль без служебного мусора вроде `OST_Lines`/`OST_Cameras`).
  * `active_view_only` (bool, default: `false`) — выгрузить только элементы активного вида.
  * `include_params` (bool, default: `true` начиная с Этапа 2) — выгружать ли таблицу параметров.
  * `param_names` (string[], optional) — ограничить выгрузку конкретными именами или префиксами (например, `["ADSK_*", "Марка"]`).
  * `include_links` (bool, default: `false`, Этап 2Б) — выгружать ли элементы загруженных связанных RVT-файлов (`RevitLinkInstance`).
  * `link_names` (string[], optional, Этап 2Б) — ограничить выгрузку связей конкретными именами файлов/экземпляров.
  * `include_views` (bool, default: `false`, Этап 5А) — выгружать ли таблицы оформления (`views`, `sheets`, `viewports`, `schedule_instances`).
  * `include_geometry` (bool, default: `false`, Этап 5Б) — выгружать ли пространственные метаданные (`geometry` и `spatial_elements`).
  * `include_relations` (bool, default: `false`, Этап 5В) — выгружать ли реляционные связи (`element_relations`).
  * `force_full` (bool, default: `false`) — принудительная полная пересборка БД.
* **Выход:** `db_revision`, `doc_key`, `db_path`, `active_view_id`, `active_view_name`, количество выгруженных `elements` / `types` / `parameters`, время выгрузки/импорта в мс, применённый скоуп.
* **Примечание по прямому чтению `db_path`:** в описании инструмента явно указывать, что при прямом подключении к `db_path` из внешних скриптов (Python `sqlite3` для генерации Excel-отчётов и т. п.) файл следует открывать в режиме только чтения (`file:<dbPath>?mode=ro`), чтобы не блокировать последующий `sync_db`.

### 5.2. `query_sql` (Этап 1+)
* **Назначение:** чтение, фильтрация, агрегация, поиск `unique_id`/`element_id`, аудит параметров и просмотр `v_staged_diff`.
* **Режим доступа:** `ReadOnly` на `model.db` и `staging.db` (только `SELECT` / `WITH`).
* **Описание схемы в инструменте:** содержит компактную шпаргалку по ключевым колонкам (`elements(row_id, unique_id, element_id, link_row_id, is_type, category, ...)`, `param_defs(param_id, name, guid, ...)`, `parameters(element_row_id, param_id, value_text, value_num, ...)`, а также таблицам 5А–5В), чтобы агент не тратил лишние шаги на `sqlite_master` и не ошибался в именах ключей.
* **Входные параметры:**
  * `sql` (string, required) — SQL-запрос.
  * `limit` (int, default: `200`, max: `1000`) — защита от дампа таблицы в контекст.
* **Выход:** компактный массив строк + `row_count` + `truncated: true/false`. При `truncated: true` — подсказка использовать `GROUP BY`, `WHERE` или `OFFSET`.

### 5.3. `stage_sql` (Этап 3)
* **Назначение:** формирование, редактирование и очистка пакета правок в буферных таблицах `staged_*`.
* **Режим доступа:** `staging.db` открыта как `main` (`ReadWrite`), `model.db` приаттачена как `model` (`mode=ro`), через `sqlite3_set_authorizer` разрешены только `SELECT` по `model.*` и `INSERT`/`UPDATE`/`DELETE` по `staged_*` (запрещены `DROP`, `ALTER`, `PRAGMA`, `ATTACH`).
* **Входные параметры:**
  * `sql` (string, required) — один или несколько DML-операторов над `staged_*` (например, `INSERT OR REPLACE INTO staged_param_updates (target_unique_id, param_id, new_value_text) SELECT owner_unique_id, param_id, ... FROM model.v_element_params ...`).
* **Выход:** `affected_rows` + текущие счётчики `pending`-очередей (`staged_param_updates`, `staged_type_changes`, `staged_deletes`).

### 5.4. `apply_changes` (Этап 3)
* **Назначение:** применить накопленные изменения со статусом `status = 'pending'` из `staging.db` к открытому документу Revit без написания C#-кода агентом. Изменяет только **уже существующие** параметры (создание и привязка новых общих параметров к категориям остаются за `execute_csharp`).
* **Входные параметры:**
  * `transaction_name` (string, required) — имя группы транзакций для Undo в Revit (вся операция видна как один шаг `Ctrl+Z`).
  * `error_policy` (string, default: `"best_effort"`) — `"best_effort"` (применять валидные, проблемные помечать и возвращать в отчёте) | `"atomic"` (откатить всю `TransactionGroup` при любой реальной ошибке).
  * `dry_run` (bool, default: `false`) — выполнить всю проверку и запись в `TransactionGroup` и принудительно откатить (`RollBack()`), не меняя статусы в `staging.db` (остаются `'pending'`).
  * `chunk_size` (int, default: `500`) — размер пакета на одну транзакцию внутри общей `TransactionGroup`.
  * `only_empty` (bool, default: `false`) — заполнять только пустые параметры, не перезаписывая существующие значения.
  * `clear_applied` (bool, default: `true`) — удалять из `staged_*` успешно применённые (`'applied'`) строки после коммита; строки `'failed'` и `'skipped'` **всегда сохраняются** для разбора агентом (при `dry_run: true` ничего не удаляется).
* **Порядок выполнения очередей:** строго **`staged_type_changes` → `staged_param_updates` → `staged_deletes`** (правки параметров для элементов, стоящих в `staged_deletes`, пропускаются).
* **Логика в `RevitMCP.Plugin`:**
  1. **Проверка документа:** сверка `doc_key` активного документа с `meta.doc_key` из `model.db` (если пользователь переключил вкладку на другой файл — немедленный отказ без изменений).
  2. Поиск целевого элемента через `doc.GetElement(target_unique_id)`.
  3. Проверка `WorksharingUtils.GetCheckoutStatus` (если элемент занят другим пользователем — пропуск с `checked_out`).
  4. Поиск параметра по `param_id` / `guid`. Если параметр не найден на экземпляре, но найден на его `ElementType` — **не менять тип молча**, а вернуть `is_type_param_use_type_id` с указанием `type_unique_id`.
  5. Проверка `param.IsReadOnly`, флага `only_empty` и совпадения с текущим значением (`unchanged`, чтобы не дёргать лишние изменения в Worksharing).
  6. Запись значения: при `value_mode = 'clear'` — явная очистка (`""` / `ElementId.InvalidElementId`); иначе — приведение типа и конвертация единиц по `unit_type_id` ↔ внутренние единицы Revit (для `ElementId` приоритет у `new_element_unique_id`) или `param.SetValueString(...)`.
  7. Подавление `Warning` и перехват `Error` через `IFailuresPreprocessor`.
  8. После `Commit()` — возврат обновлённых данных **только по реально применённым (`applied`) элементам** для точечного обновления `model.db` (база не расходится с Revit).
* **Выход:**
  * `status`: `"ok" | "partial" | "rolled_back" | "error"`
  * `summary`: `{ applied, skipped_readonly, skipped_checked_out, skipped_non_empty, skipped_unchanged, skipped_not_found, failed }`
  * `warnings`: массив предупреждений Revit (текст + `element_id`)
  * `errors`: сгруппированные ошибки по `error_code` с примерами `change_id` / `unique_id` / `param_id` и текстом.

#### Обработка ошибок и восстановление при `apply_changes`
Ошибки разделяются на три уровня:

1. **Локальная ошибка на одном элементе** (`not_found`, `checked_out`, `param_not_found`, `readonly`, `type_mismatch`, `set_failed`):
   * В режиме `best_effort` — строка пропускается, получает `status = 'failed'` (или `'skipped'` для `already_filled` / `unchanged` / `readonly`), цикл продолжает обработку остальных элементов.
   * В режиме `atomic` — любая реальная ошибка (`type_mismatch`, `set_failed`, `revit_error`, `checked_out`) вызывает `TransactionGroup.RollBack()` (пропуски `already_filled` и `unchanged` ошибкой не считаются).
2. **Ошибка Revit при коммите чанка** (`Error` в `IFailuresPreprocessor`, например, изменение размерного параметра сломало геометрию или зависимости):
   * `Warning` — не ошибка: записывается в `warnings` и подавляется (`DeleteWarning`), коммит проходит.
   * `Error` в режиме `best_effort`:
     * Из `FailureMessage.GetFailingElementIds()` извлекаются виновные элементы; соответствующие им строки помечаются `status = 'failed'`, `error_code = 'revit_error'`.
     * Чанк **один раз повторяется без виновных элементов** — остальные элементы чанка успешно коммитятся.
     * Если виновные элементы не определены или повторный коммит снова упал — чанк откатывается целиком, его строки получают `error_code = 'chunk_rolled_back'`.
   * По завершении всех чанков `TransactionGroup.Assimilate()` объединяет успешные чанки в одну запись Undo.
3. **Фатальная ошибка** (закрыт документ, файл только для чтения, обрыв IPC) — немедленный `TransactionGroup.RollBack()`, статусы в `staging.db` не меняются.

**Цикл восстановления агента после частичного успеха (`status: "partial"`):**
* Агент читает проблемные строки через `SELECT * FROM staging.staged_param_updates WHERE status = 'failed'`.
* Исправляет значения/формулу через `stage_sql` (`UPDATE staging.staged_param_updates SET ..., status = 'pending', error_code = NULL, error_message = NULL WHERE ...`).
* Повторно вызывает `apply_changes` — обрабатываются **только** строки со `status = 'pending'`, уже применённые элементы повторно не трогаются.

### 5.5. `execute_csharp` (существующий инструмент — геометрия и сложный API)
* **Назначение:** создание/перемещение/моделирование элементов, сложные геометрические проверки (`BoundingBoxIntersectsFilter`, `ReferenceIntersector` и т.д.) и любые операции, не покрываемые табличным `apply_changes`.
* **Ключевые требования:**
  * Исполнение в контексте `ScriptGlobals` (`Doc`, `UiDoc`, `Mm`/`ToMm`/`Pt`, кросс-версионный `Id(long)`, `Get(long/string)`, `Activate(long)`, `Log(string)`).
  * Управление `Transaction`, `dry_run` и `IFailuresPreprocessor` на стороне хоста.
  * Возврат `{ status, output, stats, warnings, error }`.

---

## 6. Правила маршрутизации в системном промпте агента

1. **Чтение и аудит — только `query_sql`:** любой поиск элементов, ID уровней/типоразмеров, подсчёт объёмов и проверка параметров выполняются через SQL (при необходимости предварительно вызвав `sync_db` с нужным скоупом).
2. **Параметры, смена типов и удаление — через `stage_sql` → `apply_changes`:** запрещено писать C#-скрипты в `execute_csharp` для массового заполнения или правки параметров. Перед применением крупного пакета агент проверяет `SELECT` по `v_staged_diff` и при сомнениях прогоняет `apply_changes(dry_run: true)`.
3. **Геометрия и моделирование — батчами в `execute_csharp`:** запрещено вызывать `execute_csharp` в цикле по одному элементу; однотипные операции объединяются в один скрипт.
4. **Стоп-кран на ошибках:** если `apply_changes` или `execute_csharp` вернули ошибку/откат 2 раза подряд — остановиться, проверить данные через `query_sql` или уточнить задачу у пользователя.
