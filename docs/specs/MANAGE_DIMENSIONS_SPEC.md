# Спецификация и план реализации: `manage_dimensions`

**Ветка:** `feature/manage-dimensions` (от `main`)  
**Статус:** План / Спецификация (до начала реализации)  
**База разведки:** Autodesk Revit 2023.1, полигон `1-КЖ1.1_Пм-1.2_отсоединено.rvt` (виды `_RECON_Plan_Opalubka` `[3535172]` 1:100 и `_RECON_Section_43` `[3535250]` 1:50)

---

## 1. Контекст и цель

Цель — создать с чистого листа компактный, детерминированный и устойчивый MCP-инструмент **`manage_dimensions`** для работы ИИ с размерами в Autodesk Revit (планы, разрезы, фасады, фрагменты, узлы).

### Архитектурный принцип (граница «инструмент vs мозг агента»)
- **Инструмент `manage_dimensions`** берёт на себя всю низкоуровневую «грязную» механику Revit API:
  - проекцию точек и осей в локальную систему координат вида (работающую одинаково на планах и разрезах при `SketchPlane == null`);
  - корректную добычу `Reference` для хост-элементов, осей, опорных плоскостей, семейств (`FamilyInstance`) и элементов из связанных моделей (`RevitLinkInstance` с неединичной трансформацией и нормализацией `:RVTLINK/`);
  - расчёт метрик текста (ширина/высота в мм модели) и габаритных боксов (`get_BoundingBox(view)`) для обнаружения нахлёстов;
  - безопасные транзакции через `SmartFailuresPreprocessor` и мультиверсионность R2019–R2027.
- **Агент (LLM)** принимает проектные решения: какие конструкции образмеривать, с какой стороны выносить цепочку, куда сдвинуть тесные числа после анализа телеметрии и визуальной проверки через `export_view_image`.

### Осознанные ограничения v1
- **Системная арматура (`Rebar`, `RebarInSystem`) и `MultiReferenceAnnotation`** вынесены за рамки v1: разведка показала, что без активного вида геометрия `Rebar` пуста, а штатные цепочки шага хомутов используют внутренние скрытые sub-references вида `<uid>:2000000:1100000`.
- **Радиальные, диаметральные и угловые размеры** также не входят в v1 (приоритет — линейные размеры/цепочки, высотные отметки и правка положений текста).

---

## 2. Эмпирические наблюдения разведки — чек-лист ловушек Revit API

Все пункты ниже подтверждены живыми экспериментами в Revit 2023.1 и обязаны быть учтены в коде:

### Ловушка 1. `Options.View` vs `Options.DetailLevel = ViewDetailLevel.Fine`
- **Наблюдение:** Получение `PlanarFace.Reference` у хост-перекрытия `2808165` с `Options { ComputeReferences = true, View = testSec }` дало *внешне идентичную* строку `ConvertToStableRepresentation` (`...:2:SURFACE`), но:
  - `NewDimension` в паре со ссылкой из связи упал с `InvalidOperationException: Invalid number of references.`;
  - `NewSpotElevation` упал с `ArgumentNullException: Value cannot be null.`.
- **Правило в коде:** Базовый режим извлечения геометрии элементов (и в хосте, и в связях) — **строго `Options { ComputeReferences = true, DetailLevel = ViewDetailLevel.Fine }` без `View`**. `Options.View` использовать только как крайний fallback, дополнительно прогоняя полученную строку через `Reference.ParseFromStableRepresentation(doc, stable)`.

### Ловушка 2. Ссылки на элементы в связях (`RevitLinkInstance`) в Revit 2023
- **Наблюдение 1 (трансформация):** У связей в проекте `linkInst.GetTotalTransform().IsIdentity` бывает `false` (например, `3488017` смещена на `(-90220, 0, -4220)` мм). Все нормали (`OfVector`) и точки (`OfPoint`) граней из `linkDoc` обязаны переводиться в координаты хост-документа до фильтрации и сортировки.
- **Наблюдение 2 (баг формата `CreateLinkReference` в Revit 2023):** Вызов `face.Reference.CreateLinkReference(linkInst)` возвращает строку вида `<instUid>:RVTLINK/<typeUid>:<elemId>:<faceId>:SURFACE`, которую `doc.Create.NewDimension(...)` отвергает с `Invalid number of references.`. Рабочие размеры в модели используют формат `<instUid>:0:RVTLINK:<elemId>:<faceId>:SURFACE`.
- **Правило в коде:** Выделить чистый хелпер `LinkReferenceNormalizer`: после `CreateLinkReference(linkInst)` заменять `:RVTLINK/<typeUid>:` на `:0:RVTLINK:` и восстанавливать `Reference.ParseFromStableRepresentation(doc, fixedStr)` (доказано на живом разрезе: размеры 250 мм по связанной плите, 200 мм по связанной стене и 50 мм между хост-плитой и связанной стеной создались успешно). Если `:RVTLINK/` отсутствует (другие версии Revit), строка возвращается без изменений.

### Ловушка 3. Разрезы и отсутствие `SketchPlane` (`SketchPlane == null`)
- **Наблюдение:** На видах типа `Section` (например, `3488385`, `_RECON_Section_43`) свойство `view.SketchPlane` равно `null`. Завязываться на мировые X/Y или `SketchPlane` нельзя.
- **Правило в коде:** Все расчёты ведутся в локальной ортонормированной системе координат вида `ViewCoordinateFrame`:
  - `Origin` (начало вида),
  - `RightDirection` (локальная ось **U** — «горизонталь» на виде),
  - `UpDirection` (локальная ось **V** — «вертикаль» на виде),
  - `ViewDirection` (нормаль плоскости вида).
  - Проекция любой мировой точки `p` на плоскость вида: `p' = p - dot(p - Origin, ViewDirection) * ViewDirection`.
  - Прямые линии размеров всегда строятся в плоскости вида через `Line.CreateBound(pStart, pEnd)`.

### Ловушка 4. Источники `Reference` по категориям элементов
- **`Grid`:** `new Reference(grid)` стабильно работает в одиночных размерах и цепочках на планах и разрезах.
- **`ReferencePlane`:** `refPlane.GetReference()`.
- **`Floor` / `Wall`:** планарные грани из `Solid` верхнего уровня при `DetailLevel = ViewDetailLevel.Fine` + `ComputeReferences = true`.
- **`FamilyInstance`** (отверстия, балки, колонны, обобщённые модели):
  - Семантические опорные плоскости: `fi.GetReferences(FamilyInstanceReferenceType.*)` (`Left`, `Right`, `Front`, `Back`, `CenterLeftRight`, `CenterFrontBack`, `Top`, `Bottom`, `CenterElevation`). Проверено на отверстии `2946906`: `Front` ↔ `Back` даёт точный размер `200 мм`.
  - Геометрические грани: обход верхнеуровневых `Solid` + `GeometryInstance.GetInstanceGeometry()` (с fallback на `GetSymbolGeometry()` с трансформацией `gi.Transform`). Важно: у семейств с вырезами в хост-плите `GetSymbolGeometry()` может возвращать `0` граней, а верхнеуровневый `Solid` / `GetInstanceGeometry()` даёт рабочие `PlanarFace.Reference`.

### Ловушка 5. Высотные отметки (`NewSpotElevation`)
- **Наблюдение 1:** Точка вставки `origin` обязана лежать **внутри реального полигона целевой грани**, иначе Revit выбрасывает `InvalidOperationException: Координаты точки не располагаются на опорном для неё объекте`.
- **Наблюдение 2:** На разрезах для горизонтальной грани точки `origin`, `bend` и `end` в `NewSpotElevation(view, ref, origin, bend, end, refPt, hasLeader)` обязаны лежать на **одной высоте `v`** (смещение `bend`/`end` вдоль `RightDirection`), а не сдвигаться по `UpDirection`.
- **Правило в коде:** Проверять точку через `planarFace.Project(pt)` (допуск ≤ 0.5 мм); если `origin` не задана, автоматически брать безопасную внутреннюю точку проекции/центроида грани в плоскости вида; смену типа отметки делать через `spot.ChangeTypeId(...)`.

### Ловушка 6. Сдвиг текста, масштаб вида и телеметрия для ИИ
- **Одиночный размер (`NumberOfSegments == 0`):** двигается `dim.TextPosition`, сброс через `dim.ResetTextPosition()`. Сдвиг строго вдоль размерной линии оставляет текст на её продолжении; перпендикулярный сдвиг автоматически формирует выноску/полку.
- **Цепочка (`NumberOfSegments > 0`):** каждый сегмент двигается через `seg.TextPosition` строго после `doc.Regenerate()` и проверки `seg.IsTextPositionAdjustable()`.
- **Масштаб и шаг разведения:** при масштабе `1:100` и шрифте `TEXT_SIZE = 2.5 мм` высота шрифта в модели равна `250 мм`. Сдвиг тесных соседних текстов на `60–120 мм` недостаточен — тексты наезжают. Безопасный шаг шахматного разведения: **`>= 1.3 × (TEXT_SIZE_mm × view.Scale)`** (при `1:100` → `>= 325 мм`).
- **Оценка ширины текста сегмента:** `textHeightModelMm = TEXT_SIZE_mm * view.Scale`; `estimatedTextWidthMm ≈ valueString.Length * textHeightModelMm * TEXT_WIDTH_SCALE * 0.65`.
- **BBox:** `Dimension.get_BoundingBox(view)` возвращает актуальный `BoundingBoxXYZ` в мире и реально расширяется при сдвиге `TextPosition`.

### Ловушка 7. Мультиверсионность и правила репозитория
- Все `ElementId` конвертируются только через `ElementIdExtensions.ToLongId()` / `FromLongId()` (поддержка `R2019`–`R2027`, `.IntegerValue` vs `.Value`).
- Конвертация единиц — строго через `RevitUnitConverter.MmToFeet` / `FeetToMm`.
- Все изменяющие операции выполняются внутри `Transaction` с `SmartFailuresPreprocessor` и `HumanFriendlyNaming`.
- В [RemainingToolsTests.cs](file:///c:/Users/User/Desktop/Проекты/Revit%20MCP/tests/RevitMCP.Tests/RemainingToolsTests.cs) присутствует жёсткая проверка общего количества MCP-инструментов (`Assert.Equal(25, allTools.Count)` и `Assert.Equal(25, schemas.Length)`) — необходимо обновить до `26` и добавить `"manage_dimensions"`.

---

## 3. Детальный контракт инструмента `manage_dimensions`

Инструмент реализует `IAgentAction` / `IAgentTransactionAction` (`actionSummary`, `agentName`, `transactionName`) и поддерживает 6 действий (`action`):

### 3.1. `action: "inspect"` *(read-only, без транзакции)*
Назначение: получить локальную СК вида, готовность видимости категорий, шаблон и диапазон вида (`ViewPlan`), список типов с частотой использования в проекте (`usedInProjectCount`), видимые базовые элементы (`grids`, `levels`, `referencePlanes`), связи (`links`), существующие размеры с их сегментами/BBox и 2D-наложения текстовых подписей (`textOverlaps`).

**Входные параметры:**
- `viewId` (`integer?`): ID целевого вида; если не указан, используется `doc.ActiveView`.
- `includeExistingDimensions` (`boolean`, default `true`): включать ли список существующих размеров на виде.
- `includeDimensionTypes` (`boolean`, default `true`): включать ли доступные стили `Linear` и `SpotElevation` (с `usedInProjectCount`).
- `includeUnusedDimensionTypes` (`boolean`, default `false`): включать ли неиспользуемые в проекте стили (`usedInProjectCount == 0`); при `false` возвращаются все используемые стили (или до 5 fallback-стилей на группу в пустой модели).
- `maxExistingDimensions` (`integer`, default `100`): лимит выгрузки существующих размеров.
- `includeDatums` (`boolean`, default `true`): включать ли видимые оси (`grids`), уровни (`levels` на разрезах/фасадах) и опорные плоскости (`referencePlanes`) в UV-координатах.
- `includeLinks` (`boolean`, default `true`): включать ли список связей `RevitLinkInstance` (статус загрузки, видимость на виде, смещение).
- `detectOverlaps` (`boolean`, default `true`): сканировать все линейные размеры на виде на предмет пересечений 2D-боксов подписей (`textOverlaps`).
- `maxOverlaps` (`integer`, default `50`): максимум возвращаемых пар в `textOverlaps` (полное число всегда в `totalOverlapCount`).

**Выходные данные (`InspectResult`):**
- `viewId`, `viewName`, `viewType`, `scale` (`integer`),
- `viewFrame`: `{ originMm: {x,y,z}, rightDirection: {x,y,z}, upDirection: {x,y,z}, viewDirection: {x,y,z}, cropUvMm: { minU, minV, maxU, maxV } }` (если `CropBoxActive` или `CropBox` задан),
- `dimensionsCategoryHidden` (`bool?`), `spotElevationsCategoryHidden` (`bool?`), `viewTemplateName` (`string?`), `viewRangeMm` (`{ topMm, cutPlaneMm, bottomMm, viewDepthMm }`, для `ViewPlan`),
- `dimensionTypes[]`: `{ id, name, styleType ("Linear" | "SpotElevation"), textSizePaperMm, textHeightModelMm, textWidthScale, fontName, usedInProjectCount }`,
- `grids[]` / `levels[]` / `referencePlanes[]`: `{ id, name, orientation, coordAxis, coordUvMm, elevationMm }` (возвращаются при наличии),
- `links[]`: `{ linkInstanceId, name, isLoaded, visibleInView, originMm }` (при наличии связей в проекте),
- `existingDimensions[]`: `{ id, styleType, typeName, numberOfSegments, bboxUvMm: { minU, minV, maxU, maxV }, segments[] }`,
- `textOverlaps[]`: `{ dimensionIdA, segmentIndexA, valueA, dimensionIdB, segmentIndexB, valueB, isSameDimension, overlapDepthMm, midpointUvMm }`,
- `totalOverlapCount` (`integer`).

---

### 3.2. `action: "create_linear"` *(одиночный размер или цепочка)*
Назначение: создать линейный размер или многосегментную цепочку по явным опорам (`witnesses`), вернуть точные значения и метрики каждого сегмента.

**Входные параметры:**
- `viewId` (`integer?`): ID вида (допускаются планы, разрезы, фасады, фрагменты, узлы/drafting/legend; по умолчанию `ActiveView`).
- `direction` (`string`, `"horizontal" | "vertical"`, default `"horizontal"`): ось измерения в координатах вида (`horizontal` = вдоль `RightDirection`, `vertical` = вдоль `UpDirection`). Игнорируется только если заданы явные `lineStartMm`+`lineEndMm` или `lineStartUvMm`+`lineEndUvMm`.
- Положение размерной линии (одно из трёх):
  - `lineOffsetMm` (`number?`): координата линии по перпендикулярной оси вида (`V` для `horizontal`, `U` для `vertical`) в мм от `view.Origin`.
  - `lineStartUvMm` + `lineEndUvMm` (`{ u, v }`): явные концы линии в локальных UV-координатах вида (мм).
  - `lineStartMm` + `lineEndMm` (`{ x, y, z }`): явные мировые точки (будут спроецированы на плоскость вида).
- `witnesses` (`array`, обязательно, после раскрытия `side: "both"` должно быть ≥ 2 опор):
  - `source` (`"grid" | "level" | "reference_plane" | "face" | "family_ref"`, обязательное):
    - `"grid"`: `elementId` (ось `Grid`).
    - `"level"`: `elementId` (+ опционально `linkInstanceId`, уровень `Level` через `level.GetPlaneReference()` — для разрезов и фасадов).
    - `"reference_plane"`: `elementId` (опорная плоскость `ReferencePlane`).
    - `"face"`: `elementId` (+ опционально `linkInstanceId`) + правило отбора грани с нормалью, параллельной оси измерения:
      - `faceIndex` (`integer?`): точный индекс грани (приоритет №1);
      - `side` (`"min" | "max" | "both"`): крайние грани вдоль оси измерения (`"both"` разворачивается в пару `min` + `max` для габарита элемента);
      - `nearUvMm` (`number?`): позиция вдоль оси измерения (в UV-координате вида в мм) для выбора ближайшей грани;
      - `nearPointMm` (`{ x, y, z }?`): мировая точка для выбора ближайшей грани;
      - `toleranceMm` (`number`, default `60.0`): допуск при поиске ближайшей грани.
    - `"family_ref"`: `elementId` + `familyRefType` (`"Left" | "Right" | "Front" | "Back" | "CenterLeftRight" | "CenterFrontBack" | "Top" | "Bottom" | "CenterElevation"`).
  - `label` (`string?`): пользовательская метка, возвращаемая в `resolvedWitnesses`.
- `sortWitnesses` (`boolean`, default `true`): сортировать опоры по возрастанию вдоль оси измерения.
- `deduplicateToleranceMm` (`number`, default `0.5`): отфильтровывать совпадающие плоскости (с разницей вдоль оси меньше допуска), чтобы не создавать нулевые сегменты.
- `dimensionTypeId` (`integer?`) / `dimensionTypeName` (`string?`): выбор стиля размера.
- Опциональные подписи (применяются ко всем сегментам, если заданы): `prefix`, `suffix`, `above`, `below`.
- `autoStagger` (`boolean`, default `true` для `create_linear`): автоматическая детерминированная разводка тесных/перекрывающихся подписей внутри цепочки. Приоритет: сначала сдвиг строго вдоль размерной линии (`dv = 0` для горизонтали / `du = 0` для вертикали) в свободный соседний сегмент или наружу от края; если сегмент зажат с двух сторон — увод на выноску с обязательным боковым вылетом `|dAlong| >= 0.55*W + 0.20*H` (выноска не перечёркивает цифры) и асимметричным перпендикулярным отступом (`+1.5*H` вверх / `-2.0*H` вниз).
- `textAdjustments` (`array?`): сразу применить явные сдвиги текста (имеют приоритет над `autoStagger` для указанных `segmentIndex`, формат как в `adjust_text`).

**Выходные данные:**
- `success`, `dimensionId`, `typeName`, `numberOfSegments`, `isChain`,
- `lineUvMm`: `{ startU, startV, endU, endV }`,
- `bboxUvMm`: `{ minU, minV, maxU, maxV }`,
- `resolvedWitnesses[]`: `{ index, label, source, elementId, linkInstanceId, axisPositionUvMm, stableRepresentation }`,
- `segments[]`: `{ index, valueMm, valueString, originUvMm, textPositionUvMm, leaderEndUvMm, isTextAdjustable, estimatedTextWidthMm, textHeightModelMm, fitsInSegment, recommendedStaggerStepMm }`.

---

### 3.3. `action: "create_spot_elevation"` *(высотная отметка)*
Назначение: поставить высотную отметку на грань элемента (хост или связь) на разрезе, фасаде или плане.

**Входные параметры:**
- `viewId` (`integer?`): ID вида (по умолчанию `ActiveView`).
- `elementId` (`integer`, обязательное), `linkInstanceId` (`integer?`).
- `side` (`"top" | "bottom"`, default `"top"`): верхняя или нижняя грань (при отсутствии явной `nearPointMm`).
- `nearPointMm` (`{ x, y, z }?`): опциональная точка для выбора ближайшей грани.
- `originUvMm` (`{ u, v }?`) или `originMm` (`{ x, y, z }?`): желаемая точка привязки на грани; если не задана, вычисляется как безопасная внутренняя точка грани в плоскости вида.
- `hasLeader` (`boolean`, default `true`): наличие выноски.
- `bendOffsetUvMm` (`{ du, dv }?`): смещение точки изгиба выноски относительно `origin` (масштабно-адаптивный дефолт: для разреза/фасада `du = 9 × Scale, dv = 0` — т.е. `450 мм` при `1:50`; для плана `du = 6 × Scale, dv = 6 × Scale`).
- `endOffsetUvMm` (`{ du, dv }?`): смещение конца полки относительно `origin` (масштабно-адаптивный дефолт: для разреза/фасада `du = 21 × Scale, dv = 0` — т.е. `1050 мм` при `1:50`; для плана `du = 18 × Scale, dv = 6 × Scale`).
- `dimensionTypeId` (`integer?`) / `dimensionTypeName` (`string?`).

**Выходные данные:**
- `success`, `dimensionId`, `typeName`, `valueString`,
- `originUvMm`, `shoulderUvMm`, `endUvMm`, `bboxUvMm`.

---

### 3.4. `action: "adjust_text"` *(правка текста существующего размера)*
Назначение: точечно сдвинуть/сбросить текст или изменить `above`/`below`/`prefix`/`suffix` у существующего одиночного размера или у отдельных сегментов цепочки без пересоздания элемента.

**Входные параметры:**
- `viewId` (`integer?`): ID вида (по умолчанию `OwnerViewId` самого размера).
- `dimensionId` (`integer`, обязательное).
- `autoStagger` (`boolean`, default `false` для `adjust_text`): пересчитать и применить детерминированную разводку тесных сегментов после сброса неисключённых сегментов в дефолт (можно сочетать с точечными `adjustments` для отдельных сегментов).
- `adjustments` (`array?`, обязательно, если `autoStagger != true`):
  - `segmentIndex` (`integer?`, default `0`): индекс сегмента для цепочки (для одиночного размера игнорируется или `0`).
  - `offsetUvMm` (`{ du, dv }?`): относительный сдвиг от **текущего** `TextPosition` (или от восстановленной дефолтной позиции на размерной линии, если `fromOrigin: true`) в плоскости вида.
  - `fromOrigin` (`boolean`, default `false`): предварительно сбросить текст сегмента на размерную линию с сохранением нативного отступа Revit (`TEXT_DIST_FROM_LINE * Scale`) и применить `offsetUvMm` уже от него.
  - `positionUvMm` (`{ u, v }?`): абсолютная позиция текста в UV-координате вида (мм).
  - `positionMm` (`{ x, y, z }?`): абсолютная мировая точка (проецируется в плоскость вида).
  - `reset` (`boolean`, default `false`): вызвать `ResetTextPosition()`.
  - `prefix`, `suffix`, `above`, `below` (`string?`).

**Выходные данные:**
- `success`, `dimensionId`, `bboxUvMm`, `segments[]` (обновлённая телеметрия всех сегментов).

---

### 3.5. `action: "create_linear_batch"` и `action: "adjust_text_batch"` *(пакетные операции в одной транзакции)*
Назначение: создавать десятки/сотни линейных размеров и цепочек (`create_linear_batch`) или массово править/разводить подписи существующих размеров (`adjust_text_batch`) за один MCP-вызов и одну транзакцию Revit Undo, с пакетным `doc.Regenerate()`, автоматическим `autoStagger` и сводкой межразмерных пересечений `textOverlaps`.

**Входные параметры:**
- Для `create_linear_batch`: `items[]` (объекты с полями `label`, `direction`, `lineOffsetMm` / `lineStart*`+`lineEnd*`, `witnesses`, `dimensionTypeId`/`dimensionTypeName`, `prefix`/`suffix`/`above`/`below`, `autoStagger`, `textAdjustments`), а также верхнеуровневые дефолты (`viewId`, `dimensionTypeId`/`dimensionTypeName`, `sortWitnesses`, `deduplicateToleranceMm`, `autoStagger`).
- Для `adjust_text_batch`: `adjustItems[]` (`label`, `dimensionId`, `autoStagger`, `adjustments`), плюс верхнеуровневый дефолт `autoStagger` (default `false`).
- Общие опции пакета: `continueOnError` (`boolean`, default `true`), `detectOverlaps` (`boolean`, default `true`), `maxOverlaps` (`integer`, default `50`).

**Выходные данные:**
- `totalRequested`, `succeededCount`, `failedCount`,
- `batchResults[]`: `{ index, label, success, dimensionId, numberOfSegments, valueString, segmentValues[], autoStaggered, errorMessage }`,
- `textOverlaps[]`, `totalOverlapCount`.

---

## 4. Пофайловый план изменений (4 слоя)

### Слой 1 — `RevitMCP.Shared` (чистые DTO, математика, без зависимости от Revit API)
1. `src/RevitMCP.Shared/Commands/ManageDimensionsModels.cs` *(новый)* — все Request/Result DTO, вложенные модели (`ViewFrameInfo`, `DimensionWitnessSpec`, `DimensionSegmentInfo`, `DimensionTextAdjustmentSpec`, `UvBoxMm`, `UvPointMm`, `DimensionTypeInfo`, `ExistingDimensionInfo`, `ResolvedWitnessInfo`).
2. `src/RevitMCP.Shared/Dimensions/ViewCoordinateFrame.cs` *(новый)* — чистый `struct/class` (на `double`, без `XYZ` из Revit API, чтобы тестироваться в `xUnit`):
   - перевод world ↔ UV вида,
   - проекция точки на плоскость вида,
   - вычисление 2D UV-габарита из набора точек.
3. `src/RevitMCP.Shared/Dimensions/DimensionTextMetrics.cs` *(новый)* — расчёт `textHeightModelMm`, `estimatedTextWidthMm`, `fitsInSegment`, `recommendedStaggerStepMm`.
4. `src/RevitMCP.Shared/Dimensions/LinkReferenceNormalizer.cs` *(новый)* — чистая строковая функция нормализации `:RVTLINK/<typeUid>:` → `:0:RVTLINK:` для `StableRepresentation`.
5. `src/RevitMCP.Shared/Utils/HumanFriendlyNaming.cs` *(обновление)* — ветки `"dimensions"` / `"manage_dimensions"` для Activity Pane и Transaction Undo.

### Слой 2 — `RevitMCP.Plugin` (Revit API, геометрия, ссылки, IPC)
1. `src/RevitMCP.Plugin/Commands/Dimensions/DimensionReferenceResolver.cs` *(новый)*:
   - Построение `ViewCoordinateFrame` из `Autodesk.Revit.DB.View`.
   - Резолвинг опор (`grid`, `reference_plane`, `face`, `family_ref`) в хосте и в связях (`RevitLinkInstance`) с `DetailLevel.Fine`, обходом `topSolids` + `GetInstanceGeometry()` + `GetSymbolGeometry()`, трансформацией `GetTotalTransform()` и `LinkReferenceNormalizer`.
   - Сортировка опор вдоль оси и дедупликация совпадающих плоскостей.
   - Поиск точки на грани для `SpotElevation` с проверкой `PlanarFace.Project(pt)`.
2. `src/RevitMCP.Plugin/Commands/Dimensions/ManageDimensionsHandler.cs` *(новый)*:
   - Диспетчер по `action`: `inspect` (без транзакции!), `create_linear`, `create_spot_elevation`, `adjust_text`.
   - Транзакции с `SmartFailuresPreprocessor`, `doc.Regenerate()`, сбор телеметрии сегментов и `bboxUvMm`.
   - Все ID через `ElementIdExtensions`.
3. `src/RevitMCP.Plugin/Ipc/Handlers/DimensionsIpcHandler.cs` *(новый)* — `ManageDimensionsIpcHandler : IIpcHandler` (`Method => "manage_dimensions"`).
4. `src/RevitMCP.Plugin/Ipc/NamedPipeIpcServer.cs` *(обновление)* — регистрация `new ManageDimensionsIpcHandler(context)`.

### Слой 3 — `RevitMCP.Cli` (MCP-клиент и схема инструмента)
1. `src/RevitMCP.Cli/Client/RevitMcpClient.cs` *(обновление)* — добавить `ManageDimensionsAsync(ManageDimensionsRequest, CancellationToken)`.
2. `src/RevitMCP.Cli/Mcp/Tools/DimensionTools.cs` *(новый)* — `ManageDimensionsTool : IMcpTool` с чистой, лаконичной JSON Schema.
3. `src/RevitMCP.Cli/Mcp/McpToolRegistry.cs` *(обновление)* — регистрация `new ManageDimensionsTool()`.

### Слой 4 — `RevitMCP.Tests` (автотесты)
1. `tests/RevitMCP.Tests/ManageDimensionsTests.cs` *(новый)* — сериализация/десериализация всех 4 режимов `ManageDimensionsRequest`/`Result`, тесты `ViewCoordinateFrame` (план, разрез по X, разрез под 45°), тесты `LinkReferenceNormalizer` (форматы Revit 2023 и обычные строки), тесты `DimensionTextMetrics`.
2. `tests/RevitMCP.Tests/RemainingToolsTests.cs` *(обновление)* — обновить ожидание количества тулов `25 → 26` и добавить `"manage_dimensions"`.

---

## 5. Поэтапный план выполнения и верификации

1. **Этап 1 (Shared + Unit-тесты):** реализовать модели, `ViewCoordinateFrame`, `DimensionTextMetrics`, `LinkReferenceNormalizer`, `HumanFriendlyNaming` и `ManageDimensionsTests.cs`. Прогнать `dotnet test`.
2. **Этап 2 (Plugin):** реализовать `DimensionReferenceResolver`, `ManageDimensionsHandler`, `DimensionsIpcHandler`, подключить в `NamedPipeIpcServer`.
3. **Этап 3 (CLI + Registry):** реализовать `RevitMcpClient.ManageDimensionsAsync`, `ManageDimensionsTool`, зарегистрировать в `McpToolRegistry`, обновить `RemainingToolsTests`.
4. **Этап 4 (Полная сборка и тесты):**
   - `dotnet build RevitMCP.sln -c R2023` (проверка .NET Framework 4.8 + Revit 2023 API)
   - `dotnet build RevitMCP.sln -c Release` (проверка .NET 8 / Revit 2025 API на кросс-версионную совместимость)
   - `dotnet test RevitMCP.sln -c Release`
5. **Этап 5 (Деплой и живая E2E-проверка на полигоне в Revit 2023):**
   - Выполнить `.\deploy-addin.ps1 -RevitYear 2023` (при необходимости перезапустить Revit, чтобы подхватить новый DLL и CLI).
   - На живой модели прогнать все 4 `action` инструмента `manage_dimensions` (инспекция плана и разреза → создание осевых цепочек, габарита, привязки плиты, цепочки отверстий, размеров со связью и высотных отметок → `adjust_text` с разведением нахлёстов) и проверить результат через `export_view_image`.
