# NVMe-драйвер для AMI Aptio X99 и страница «Жёсткий диск»

Документ описывает встроенный полноразмерный драйвер EDK2 `NvmExpressDxe_5`, алгоритм его
безопасной вставки/удаления в образ BIOS, границы применимости и страницу приложения
**Hard Drive** («Жёсткий диск»).

## 1. Источник, лицензия и закрепление ресурса

| Параметр | Значение |
| --- | --- |
| Файл | `src/XeonV3Control.Core/Firmware/Nvme/NvmExpressDxe_5.ffs` |
| Размер | 17 984 байта (несжатый PI FFS) |
| SHA-256 | `33454439907BC0CD2E9A57FE716C41A3E492481EAD63279D95F44FFFC2A8BC8E` |
| FILE_GUID | `5BE3BDF4-53CF-46A3-A6A9-73C34A6E5EE3` (EDK2 `NvmExpressDxe`) |
| Тип FFS | `0x07` (DXE driver), атрибуты `0x40` (контрольная сумма файла), состояние DataValid |
| Содержимое | PE32+ x86-64 EFI boot-service driver (subsystem 11) + UI-секция `NvmExpressDxe_5` |
| Происхождение | Win-RAID guide Fernando «[HowTo] Get full NVMe Support for all Systems with an AMI UEFI BIOS» (`winraid.level1techs.com/t/.../30901`), вариант **(a) `NvmExpressDxe_5.ffs` dated 09/20/2021** |
| Зеркало загрузки | MEGA `https://mega.nz/file/FoInlQTR#tQrRIjjA7aNCdU9SduDfUaYfzsOhMQlJrwNKf6QRJ-o` (архив `NvmExpressDxe_5.rar` → `NvmExpressDxe_5.ffs`), альтернатива OneDrive из руководства |
| Исходный код | EDK2 `MdeModulePkg/Bus/Pci/NvmExpressDxe` (сборка UDK2018/Clover для x64) |
| Лицензия | BSD-2-Clause-Patent (полный текст и provenance — в `Firmware/Nvme/LICENSE.txt`) |

Вариант `NvmExpressDxe_Small.ffs` (6 024 байта) из того же руководства **намеренно не
встраивается**: он меньше, но урезан по функциональности и рекомендован только при нехватке
места. Приложение всегда использует полный `NvmExpressDxe_5`, если он помещается в том;
вариант Small не подменяет его молча.

Закрепление проверяется в трёх местах:

- `NvmeCatalog.ExpectedSha256` / `NvmeCatalog.ExpectedSize` / `NvmeCatalog.FileGuid` в
  `src/XeonV3Control.Core/Features/Nvme/NvmeCatalog.cs`; каждая загрузка ресурса заново
  сверяет SHA-256, размер, GUID, тип, атрибуты и состояние FFS;
- `scripts/Verify-FirmwareResources.py` (`NVME_SHA256`, проверяется и в `--vendor-only`, и в
  полном прогоне `Run-Validation.py --native-only --verify-resources`);
- тесты `NvmeDriverTests.PinnedDriverResourceMatchesGuideAndHasValidFfsStructure` и
  `EmbeddedResourceTests.PinnedVendorFirmwareResourcesAreLoadable`.

## 2. Модель в Core

Код: `src/XeonV3Control.Core/Features/Nvme/`.

- `NvmeCatalog` — закреплённый ресурс, сборка FFS-шаблона под полярность стирания тома
  (`0xFF` — байты совпадают с файлом из руководства; `0x00` — меняется только байт состояния
  и контрольная сумма заголовка), проверка «наш ли это файл» по точному совпадению байтов,
  распознавание штатных NVMe-модулей (известные GUID AMI X99 + имена, содержащие `nvme` /
  `nvmexpress`), текст лицензии для UI.
- `NvmeImageUpdater` — инспекция и изменение образа:
  - `Inspect(ReadOnlySpan<byte> source, BiosImage image)` — точный отчёт: модули, целевой том,
    свободное место, адрес вставки, причины блокировки;
  - `Inspect(BiosImage image)` — инвентарный отчёт без проверки свободного места (используется,
    только если байты файла недоступны);
  - `InstallFileAsync(sourcePath, destinationPath, expectedSourceSha256, allowAlongsideNative, token)`;
  - `RemoveFileAsync(sourcePath, destinationPath, expectedSourceSha256, token)`;
  - внутренние `Install`/`Remove` для тестов.

`NvmeReport` содержит:

- `Modules` — все активные NVMe-модули образа (внешние тома и вложенный TurboBoost-том):
  `OurDriver` (точный закреплённый `NvmExpressDxe_5`), `SameGuidVariant` (тот же GUID, но
  другое содержимое, например `NvmExpressDxe_Small`, изменённая сборка или копия во вложенном
  томе), `Native` (штатные/сторонние модули NVMe);
- `AnalysisComplete`, `HardBlockReason`, `TargetBlockReason`, `TargetVolumeOffset/Length/Source`,
  `SpaceKnown`, `FreeSpaceBytes`, `DestinationOffset`, `DriverSize`;
- `InstallBlockReason`, `InstallAlongsideNativeBlockReason`, `RemoveBlockReason` и свойства
  `CanInstall`, `CanInstallAlongsideNative`, `CanRemove`.

Причины (`NvmeReason`) локализованы в четырёх каталогах и показываются в UI как текст ошибки:
`NvmeAnalysisIncomplete`, `NvmeForeignModule`, `NvmeDuplicate`, `NvmeUnsupportedLayout`,
`NvmeTargetNotFound`, `NvmeTargetAmbiguous`, `NvmeNoSpace`, `NvmeSpaceUnknown`,
`NvmeNativeStackPresent`, `NvmeAlreadyInstalled`, `NvmeNotInstalled`.

## 3. Алгоритм вставки

1. **Проверка целостности.** `BiosImageLoader.Analyze` + `EnsureValidBiosImage`; SHA-256
   исходника сверяется с `expectedSourceSha256` (для файловых операций), для `Inspect(source,
   image)` проверяется совпадение байтов и `image.Sha256`. Отменённая операция прерывается до
   записи.
2. **Полнота анализа.** Если `UefiDrivers.Incomplete`, есть неполные тома, непроверенные
   контейнеры сверх одного вложенного TurboBoost-тома или неполный `NestedTurboDxe`, вставка и
   удаление блокируются (`NvmeAnalysisIncomplete`).
3. **Классификация модулей.** Все активные драйверы (DXE/combined/MM) внешних томов и
   вложенного тома делятся на `OurDriver`, `SameGuidVariant`, `Native`. Любой
   `SameGuidVariant` — жёсткий блок (`NvmeForeignModule`: чужой модуль не трогаем); несколько
   `OurDriver` — жёсткий блок (`NvmeDuplicate`).
4. **Выбор целевого тома.**
   - основное правило руководства WinRAID: уникальный активный DXE-модуль с UI-именем
     `CSMCORE` (без учёта регистра) задаёт свой том; несколько `CSMCORE` — отказ
     (`NvmeTargetAmbiguous`);
   - **документированный запасной вариант**, только если `CSMCORE` в образе отсутствует
     (например, образы Aptio V в тестовых фикстурах `8DPV11.bin` и
     `X9F8P012_F8D_PLUS_CURRENT.bin`): среди стандартных внешних FFS-томов выбирается том с
     уникально наибольшим числом валидных x64 DXE-драйверов (PE32/PE32+, `StructurallyValid`,
     `EfiBootServiceDriver`/`EfiRuntimeDriver`). Равенство лидеров или отсутствие кандидатов —
     отказ (`NvmeTargetAmbiguous` / `NvmeTargetNotFound`). В обоих тестовых образах это
     неоднозначно указывает на том `0x890000` (208/211 драйверов, остальные тома без драйверов).
5. **Проверка тома и свободного места.** `UefiFfsVolumeScanner.TryReadFiles` должен успешно
   разобрать том, все файлы тома (включая pad-файлы) должны быть в состоянии `DataValid`;
   иначе `NvmeUnsupportedLayout` (fail closed на переходных состояниях FFS). Свободное место —
   только стёртый хвост после последнего файла: `destination = files[^1].NextOffset`,
   `available = layout.End - destination`. Кандидат — `NvmeCatalog.CreateTemplate(eraseByte)`
   (17 984 байта). Через `UefiDriverMutationPlanner.PlanAdd` допускается **только** стратегия
   `InPlace` в конец тома; пересборка тома, сдвиг или перепаковка pad-файлов не выполняются.
6. **Политика штатного стека.** Если найдены `Native`-модули NVMe, обычная вставка
   блокируется (`NvmeNativeStackPresent`) — в соответствии с руководством полный EDK2-драйвер
   предназначен для образов без штатной поддержки NVMe. Явный параметр
   `allowAlongsideNative: true` (в UI — отдельная кнопка «Добавить драйвер EDK2 рядом со штатным
   NVMe (дополнительно)» с отдельным подтверждением) разрешает добавить драйвер рядом, не
   изменяя штатные модули. Это осознанный выбор пользователя, по умолчанию он недоступен.
   Если наш драйвер уже установлен — `NvmeAlreadyInstalled`.
7. **Запись и проверка.** Кандидат копируется в клон массива по адресу `destination` (байты
   до и после должны быть стёртыми, проверяется повторно). Затем:
   - побайтовая проверка: изменился только диапазон `[destination, destination + 17984)`,
     внутри — ровно шаблон;
   - повторный `BiosImageLoader.Analyze` + `EnsureValidBiosImage` результата;
   - повторный `Inspect`: ровно один `OurDriver` в том же томе и по ожидаемому адресу, SHA-256
     файла равен хешу шаблона, нет `SameGuidVariant`, анализ полный;
   - `Regions`, `Volumes`, `UninspectedContainers` и наличие вложенного тома совпадают;
   - инвентарь всех остальных драйверов (GUID, том, тип, SHA-256) до и после совпадает.
   Любое расхождение — `OperationError.UefiDriverUpdateOutputInvalid` без записи файла.
8. **Публикация.** `FirmwareMutationFileIo.WriteNewVerifiedImageAsync` пишет результат во
   временный файл, сверяет SHA-256 и атомарно переименовывает в `destinationPath`. Исходный
   файл не изменяется; при ошибке/отмене целевой файл не появляется.

## 4. Алгоритм удаления

Удаляется только точный закреплённый модуль (`OurDriver`, GUID `5BE3BDF4-…` и байты шаблона):

1. `Inspect`: при `HardBlockReason` (неполный анализ, чужой вариант, дубликаты) или отсутствии
   нашего модуля — отказ (`NvmeNotInstalled`).
2. `UefiFfsMutationPlanner.PlanRemoveExact` с ожидаемым SHA-256 файла проверяет состояние
   `DataValid`, неизменность байтов и отсутствие копии `MarkedForUpdate`.
3. Если наш файл — последний в томе (обычный случай после нашей вставки), его диапазон
   заполняется байтом стирания тома: образ побайтово возвращается к состоянию до установки.
4. Если после нашего файла есть другие файлы, выполняется PI-переход состояния в `Deleted`
   (меняется только байт состояния FFS; все последующие файлы и pad-файлы не двигаются).
   Такой образ затем блокирует повторную вставку как переходный (`NvmeUnsupportedLayout`).
5. Проверка результата: изменений вне диапазона нашего файла нет, анализ валиден, активного
   нашего модуля нет, `SameGuidVariant` нет, остальные драйверы и структура томов не изменились.

## 5. Границы безопасности и ограничения

- Не изменяются: дескриптор Flash, регионы ME/GbE/PDR, микрокоды, существующие модули и
  pad-файлы, заголовки и размеры томов, `Regions`/`Volumes`. Нет пересборки тома, нет переноса
  файлов, нет автосоздания pad-файлов.
- Никаких внешних утилит (MMTool/UEFITool) во время работы: всё реализовано в управляемом коде.
- Требуется свободный стёртый хвост тома ≥ 17 984 байт после последнего файла. В тестовых
  образах `8DPV11.bin` и `X9F8P012` это ~1.96 МБ и ~1.84 МБ соответственно.
- Присутствие штатного стека NVMe (AMI `Nvme`, `NvmeInt13`, `NvmeDynamicSetup`, `NvmeSmm`)
  обнаруживается по GUID и именам; по умолчанию вставка блокируется.
- `CSMCORE` распознаётся как активный DXE-совместимый FFS-модуль в инвентаре драйверов. Если в
  конкретном образе `CSMCORE` имеет не-драйверный тип FFS и потому не попадает в инвентарь,
  применяется запасное правило; при двух равнозначных томах вставка отклоняется.
- Не поддерживается: вставка/удаление во вложенном LZMA-томе TurboBoost (копия нашего GUID там
  считается конфликтом), автоматическое обновление чужого варианта `SameGuidVariant`,
  «замена» штатного стека, образы без пригодного DXE-тома.
- Операция меняет только рабочую копию в памяти/временном файле приложения; запись на SPI
  выполняется отдельно на странице «Прошивка / сохранение» после подтверждения.

## 6. Страница «Hard Drive» в приложении

- Новый пункт навигации `DriveNavigationItem` (уникальная векторная иконка M.2) и страница
  `DrivePage`; локализованные заголовок/подзаголовок (`NavDrive`, `DriveTitle`, `DriveSubtitle`),
  уведомления — `DriveNoticeBar`. Пункт скрыт до загрузки образа, включается вместе с остальными
  страницами и блокируется на время длительных операций.
- Карточка «Поддержка NVMe в образе BIOS» показывает:
  - статус: штатная поддержка / установлен `NvmExpressDxe_5` / установлен вместе со штатным /
    поддержка отсутствует / конфликт / неполный анализ;
  - список обнаруженных NVMe-модулей (имя, классификация, вложенность, по «Подробнее» — GUID,
    том, смещение, SHA-256);
  - целевой том DXE: смещение/размер, правило выбора (`CSMCORE` или запасное), свободное стёртое
    место;
  - предупреждения и причины блокировки, примечание о проверке только образа, пояснение выбора
    полного драйвера для производительности, требования к загрузке (UEFI, GPT/ESP);
  - действия: «Добавить полную поддержку загрузки с NVMe» (основная кнопка), «Добавить драйвер
    EDK2 рядом со штатным NVMe (дополнительно)» (только при штатном стеке), «Удалить драйвер EDK2
    NVMe» (когда установлен наш модуль). Каждое действие — с диалогом подтверждения; результат
    открывается как новая рабочая копия (`ImageSourceKind.UpdatedImage`) и проверяется повторно;
  - раскрывающийся блок «Происхождение драйвера и лицензия» с текстом из `LICENSE.txt`.
- Информация о дисках самой системы Windows на страницу не выводится: страница работает только с
  BIOS-образом и не обращается к накопителям/службам ОС.

## 7. Проверка

Тесты: `tests/XeonV3Control.Tests/NvmeDriverTests.cs` (ресурс и pin; штатный стек в
`8DPV11.bin` и `X9F8P012_F8D_PLUS_CURRENT.bin`; явная вставка рядом со штатным стеком,
повторный анализ, побайтовый diff только в целевом диапазоне, удаление с восстановлением
исходного SHA-256; приоритет тома `CSMCORE` и запасное правило; недостаток места; чужой вариант
с тем же GUID; дубликаты; переходные состояния FFS; удаление не-последнего файла; файловые
операции с проверкой SHA-256, отменой и неизменностью исходника), `EmbeddedResourceTests`,
`UiSourceContractTests.HardDrivePageShowsNvmeStatusAndAppliesDriverOnlyToTheWorkspaceCopy`,
обновлённые тесты навигации/глифов и `LocalizationCatalogTests`.

Выполненные проверки:

- `python scripts/Validate-Static.py` — PASS (1388 ключей × 4 каталога);
- `python scripts/Run-Validation.py --native-only --verify-resources` — PASS (статическая
  валидация, проверка ресурсов, 5 локально собранных FFS совпадают, нативные C-тесты);
- `dotnet test tests/XeonV3Control.Tests/XeonV3Control.Tests.csproj -c Release --no-restore` —
  PASS: 972 теста (951 пройдено, 21 пропущено, 0 ошибок);
- `dotnet build XeonV3Control2.sln --no-restore` и
  `dotnet build src/XeonV3Control.App/XeonV3Control.App.csproj -c Release --no-restore` —
  0 предупреждений, 0 ошибок.
