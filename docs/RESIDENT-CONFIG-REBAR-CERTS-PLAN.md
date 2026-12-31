# План: резидентный DXE-драйвер + конфигурационный раздел, ReBAR in-system, сертификаты 2011

Статус: **план, код не менялся**. Ветка-основа: `dev` (`dda3694`).
Изученные источники: `nv-uefi-unlocker` (ветка `dxe-driver-ffs`, PR #100, `f515a44`),
`xCuri0/ReBarUEFI`, `terminatorul/NvStrapsReBar`, `microsoft/secureboot_objects`
(`MostCompatible.toml`), Microsoft Support KB (истечение сертификатов 2011/2026).

---

## 0. TL;DR — принятые направления

1. **DXE-драйвер + конфиг-раздел.**
   - Не копировать Rust-код `nv-uefi-unlocker` (GPL-2.0-only несовместим с GPL-3.0
     нашего проекта) — берём только архитектуру и идеи, реализация своя на C.
   - В v1 **расширяем существующий `TurboUnlockDxe`** (тот же FFS GUID
     `11a1ef73-78b8-45db-828b-fd01667e7e46`, та же продуманная S3-машина) новым
     источником настроек — файлом на **авторизованном FAT32-разделе**. Отдельный
     `XeonV3CfgDxe` для будущих потребителей (SmartFan и т.п.) — опция фазы 2,
     не обязательна для запуска механизма.
   - Авторизация — по образцу `NVUX2`: NVRAM-переменная с идентификатором раздела
     (GPT GUID / MBR signature+LBA) + SHA-256 снимка конфигурации; без неё драйвер
     работает по-старому (настройки, зашитые в FFS / `TurboSettings`).
   - После прошивки BIOS и загрузки системы приложение, увидев драйвер в **живом
     дампе**, предлагает мастер **«Настроить систему»**: выбрать существующий
     FAT32-носитель (U-диск/раздел) либо создать небольшой FAT32-раздел в свободном
     (unallocated) месте, записать конфиг, привязать раздел в NVRAM.
2. **ReBAR in-system.**
   - Если в живом дампе уже есть `ReBarUEFI` или `NvStrapsReBar` (или распознанная
     версия), не нужно ничего перепрошивать: тот же мастер «Настроить систему»
     пишет «родную» NVRAM-переменную библиотеки (`ReBarState` для ReBarUEFI;
     `NvStrapsReBar` для NvStrapsReBar). После перезагрузки модуль применит BAR.
   - Это делается **напрямую из Windows** (как `ReBarState.exe`), потому что обе
     библиотеки читают переменную в `DriverEntry` в DXE — раньше любого
     `ReadyToBoot`-агента. Резидентный драйвер в этом не участвует (только может
     перепроверять/дублировать значение для следующей загрузки).
3. **Сертификаты 2011.**
   - **Не удалять** из `db` истёкшие `Microsoft Corporation UEFI CA 2011` и
     `Microsoft Windows Production PCA 2011`: истечение ≠ отзыв, Microsoft прямо
     не рекомендует удалять 2011 CA из `db`; старые shim/Option ROM/загрузчики
     продолжают работать. Текущая политика кода (`MustRemoveCertificate`) это уже
     соблюдает.
   - **В `KEK`** истёкший `Microsoft Corporation KEK CA 2011` (24.06.2026) не нужен:
     код уже удаляет известные Microsoft 2011 из KEK и добавляет `KEK 2K CA 2023`.
   - Нужно лишь поправить формулировки в UI (не называть оставленные 2011 в db
     «подлежащими удалению») и показывать даты истечения; `dbx` не трогать.

---

## 1. Что уже есть в XeonV3Control2 (проверено по коду)

- **Резидентные модули и сборка.** `firmware/TurboUnlockDxe`, `TurboS3Pei`,
  `SmartFanDxe`, `TurboCheckDxe`, `PostCodeLog`. Сборка FFS:
  `firmware/TurboCheckDxe/build_driver.py --driver smartfan|check|unlock|postlog`
  (clang → lld-link, PE32+ subsystem 0xB, LZMA-guided FFS, детерминированно,
  FFS GUID закреплены в `DRIVERS`). Ресурсы — в `src/XeonV3Control.Core/Firmware/`.
- **`TurboUnlockDxe`** (~0x51 версия, FFS GUID `11a1ef73-…`) уже:
  - регистрирует `ReadyToBoot` (`CreateEventEx`, TPL_CALLBACK) и `EndOfDxe`;
  - читает настройки из NVRAM-переменной `TurboSettings` (GUID
    `BD7941C3-593B-4FEC-807A-69917E843627`, NV|BS, 56 байт `SETUP_SETTINGS`,
    `SetupProtocol.h`/`SetupSettings.h`/`SetupValues.h`) либо из зашитых в образ
    дефолтов; поля покрывают Turbo/UV/RAPL/PL/ICC/C1e/EPB/Workload/T-states/
    PowerTechnology/FIVR;
  - на `EndOfDxe` (`PrepareS3`) строит AMI S3-таблицу восстановления (читает
    настройки через `SetupReadBoot`), на `ReadyToBoot` применяет настройки;
    `TurboS3Pei` восстанавливает их после S3;
  - уже умеет отдавать статус в NVRAM (`XV3BootDiag`, `XV3S3Diag`) и имеет
    HII-форму `TurboSettings` (Setup).
- **Приложение:** `TurboBoostUnlockImageUpdater` вшивает профиль в образ
  (`InstallFileAsync`, `UndervoltProfile.Customize`), `ReBarImageUpdater` +
  `ReBarCatalog` (ReBarUEFI 0.3 и NvStrapsReBar v0.4, SHA-256 закреплены),
  `AmiSetupEditor` умеет включать `Above 4G` и выключать `CSM` в NVAR.
- **Чего нет:**
  - драйверы не работают с файловой системой (SimpleFileSystem/DevicePath) и не
    умеют искать раздел;
  - в прошивочном C нет SHA-256 (нужен для авторизации конфига);
  - в Windows-части нет записи/удаления UEFI-переменных (`FirmwareVariableReader`
    только читает `GetFirmwareEnvironmentVariable`);
  - нет работы с разделами/томами (создание FAT32, определение GPT GUID/MBR);
  - нет «системного» сценария ReBAR (запись `ReBarState`/`NvStrapsReBar` из ОС).
- **Важные наблюдения с прошлых стендов (TODO.md):**
  - после прошивки BIOS NVRAM сбрасывается (`TurboSettings` теряется) — конфиг на
    диске переживает перепрошивку, это главный практический аргумент механизма;
  - ReBAR уже проверен: `ReBarState=10` → BAR1 1024 MiB, `ReBarState=32` →
    32768 MiB; после S3 BAR сохраняется; `Above 4G=Enabled`, `CSM=Disabled`
    выставляются в образе; `Load Defaults` может вернуть Setup-значения (NVAR-only);
  - `docs/VALIDATION.md` содержит жёсткие контракты (4 локали, parity ключей,
    статическая валидация, native C-тесты, FFS-ресурсы) — всё новое обязано им
    соответствовать.

---

## 2. Часть 1. Резидентный драйвер и мастер «Настроить систему»

### 2.1. Архитектура: какой драйвер и почему

| Вариант | Суть | Плюсы | Минусы |
| --- | --- | --- | --- |
| **A (рекомендуется)** | Расширить `TurboUnlockDxe` загрузкой настроек с конфиг-раздела; общий C-модуль `firmware/Common/volume_config.{c,h}`, `sha256.{c,h}` | Нет второго драйвера и гонки порядка событий; S3-машина уже готова; FFS GUID стабилен, все C#-распознавания профиля продолжают работать | Меняется существующий драйвер (нужны регрессии всех 800+ тестов и native-тестов) |
| B | Отдельный `XeonV3CfgDxe`, читающий файл и материализующий `TurboSettings` | Развязка; подходит для SmartFan и др. | Порядок `ReadyToBoot`-колбэков между двумя драйверами не гарантирован; для S3 (`EndOfDxe`) файловая система может быть ещё не подключена; два FFS вместо одного |
| C | Копировать Rust-реализацию `nv-uefi-unlocker` | Готовый код | **Нельзя**: лицензия GPL-2.0-only несовместима с GPL-3.0 проекта; другой тулчейн (uefi-rs), другой формат настроек; берём только идеи/форматы |

**Решение v1 — вариант A.** Если позже понадобятся другие потребители —
выделить `volume_config.c` в общий модуль и добавить тонкий `XeonV3CfgDxe`,
который на `ReadyToBoot` пишет `XV3CfgStatus`/передаёт данные (без изменения
последовательности Turbo-драйвера).

### 2.2. Конфигурационный том

- **ФС:** только **FAT32** (EDK2 `SimpleFileSystem` + FAT driver читают FAT12/16/32;
  NTFS/exFAT прошивкой не читаются). Метка тома по умолчанию `XEONV3CFG`.
- **Раскладка (фиксированная, без вложенных путей и без исполняемых файлов):**
  ```
  \XeonV3\config.bin        — канонический бинарный конфиг (см. 2.3)
  \XeonV3\manifest.txt      — SHA-256 config.bin + версия схемы (для человека/приложения)
  \XeonV3\README.txt        — краткая инструкция (генерируется приложением, опционально)
  ```
  Никаких ассетов/скриптов/исполняемых файлов драйвер с тома не запускает.
- **Размер:** конфиг ≤ 4 КиБ (жёсткий лимит драйвера, как 4 KiB control cap в
  `nv-uefi-unlocker`), чтение точного размера, без усечения; `manifest.txt` драйверу
  не нужен для доверия (источник истины — SHA-256 в NVRAM), но приложение его
  проверяет после записи.
- **Идентичность раздела:** GPT — 16-байтовый Unique Partition GUID из GPT-заголовка/
  записи (не ESP GUID, а именно уникальный GUID раздела) либо MBR — 4-байтовая
  disk signature + 64-битный StartLBA + тег типа (как в `nv-uefi-unlocker`
  `volumes::partition_guid`). Целые диски/CD/raw-устройства армить нельзя.
- **Где не допускается:** системный ESP (по умолчанию скрыт из списка), разделы
  BitLocker/ReFS/exFAT/NTFS, dynamic/spaces-диски, разделы, смонтированные как
  каталоги без буквы (в v1 — только буква диска).

### 2.3. Формат `config.bin` (канонический, версионируемый)

Фиксированный little-endian заголовок + тело; всё проверяется до применения:

```
Header (32 B):
  Magic        "XV3C" (4)
  Version      u16 = 1
  HeaderSize   u16 = 32
  TotalSize    u32 (<= 4096, == размеру файла)
  Schema/Flags u32
  PayloadCrc32 u32
  Reserved     [12] = 0
Payload:
  SETUP_SETTINGS (56 B, уже существующий формат Version=2, byte-for-byte как
                  TurboSettings; поля: Enabled, Undervolt, Display, Pause,
                  All[2], Socket[4][2], Reserved, PackageIds[4], LongLimit[2],
                  ShortLimit[2], Tau, BugFivr, PowerMask, Vccin[2], IccMax[2],
                  C1e, PowerCtlPolicy, Epb, Workload, TStates, PowerTechnology,
                  PerfPLimit, FivrEfficiency)
  Feature-extensions (TLV, версия схемы 1 — минимум):
    T=0x01 ReBarTarget:      u8 (0=не менять, 10/…/32 — для справки/применения
                                приложением, драйвер его не программирует)
    T=0x02 ReserveS3Mirror:  u8 (флаг «приложение уже синхронизировало
                                TurboSettings»; сервисная информация)
    T=0xFF End
```

- Никаких строк-путей, команд, кода; только числовые поля в уже существующих
  диапазонах `SetupSettingsValid` + дополнительные проверки:
  `Values.Enabled ∈ {0,1}`, `Undervolt ∈ {0,1,2,3}`, лимиты `Setup*`,
  `(LongLimit==0)==(ShortLimit==0)`, `LongLimit<=ShortLimit`,
  `PackageIds` уникальны, `Count<=4`, зарезервированные байты = 0.
- Неизвестная `Version`/`TotalSize`/`PayloadCrc32`/неизвестный TLV → **отказ**
  (fail-closed), статус в `XV3CfgStatus`, настройки не применяются.
- `config.bin` пишет только приложение (из текущей модели настроек TurboBoost/
  Undervolt); вручную отредактированный файл без переавторизации будет отвергнут
  по SHA-256 из NVRAM (это осознанное свойство).

### 2.4. NVRAM-переменные (новый vendor GUID проекта; фиксируется в Phase 0)

Новый GUID (например, `7A1D3C2E-…` — конкретное значение закрепить константой
в Core и в прошивке, продублировать тестом), имена и раскладки:

| Переменная | Атрибуты | Размер | Содержимое |
| --- | --- | --- | --- |
| `Xv3CfgArm` | NV\|BS\|RT | 64 B | `Magic "XV3A"` (4) + версия (2) + флаги (2) + partition identity (16) + SHA-256(`config.bin`) (32) + резерв (8) = 64 |
| `Xv3CfgFail` | NV\|BS\|RT | 1..20 B ASCII | счётчик неудачных применений (строгий разбор, попыток ≤ 2, как в nv-uu) |
| `Xv3CfgStatus` | NV\|BS\|RT | ≤ 256 B | результат последней попытки: код (`loaded`, `absent`, `volume-not-found`, `digest-mismatch`, `invalid`, `budget`, `legacy`, `applied`), digest, схема, поколение, счётчик, дата/время EFI (если доступно) |
| `TurboSettings` (существующая) | NV\|BS | 56 B | зеркало настроек из конфига для `EndOfDxe`/S3-пути; пишет приложение при сохранении конфига и драйвер при расхождении |
| `Xv3CfgAck` (или флаг в `Xv3CfgStatus`) | NV\|BS\|RT | 1 B | подтверждение успешной загрузки ОС приложением (сброс бюджета) |

- `Xv3CfgArm` пишет только приложение (через новый `FirmwareVariableWriter`,
  `SetFirmwareEnvironmentVariableEx`, `SeSystemEnvironmentPrivilege`), с read-back
  проверкой. Удаление переменной = штатное отключение механизма.
- **Бюджет попыток (важно для undervolt/PL — плохой профиль может подвесить CPU):**
  1. Перед применением конфига драйвер инкрементирует `Xv3CfgFail` (NV) и
     проверяет read-back; при значении ≥ 2 — конфиг не применяется, статус `budget`,
     драйвер работает в legacy-режиме (или безопасные дефолты, если legacy-профиль
     в образе отсутствует — решить в Phase 0; по умолчанию legacy-профиль).
  2. Приложение при успешном старте ОС и подтверждении, что драйвер отработал
     (`Xv3CfgStatus == applied`), сбрасывает `Xv3CfgFail` в `0`.
  3. Так «применили → зависли → ребут» дважды приводит к отказу от опасного
     конфига; пользователь видит причину в статусе и переармирует из приложения.
- При отсутствии `Xv3CfgArm` — **полная обратная совместимость**: драйвер ведёт
  себя ровно как сейчас (зашитый профиль/`TurboSettings`/Setup-форма).

### 2.5. Алгоритм драйвера (последовательность)

**Entry (`TurboUnlockEntry`, без изменений):** создать события `EndOfDxe` и
`ReadyToBoot`, вернуть EFI_SUCCESS. Никаких блокирующих чтений в entry.

**`EndOfDxe` → `PrepareS3` (уже есть; добавить):**
1. `SetupReadBoot`:
   - если `Xv3CfgArm` отсутствует/невалиден → как сейчас (`TurboSettings`/дефолты);
   - если `Xv3CfgArm` есть → пытаемся best-effort прочитать и проверить
     `config.bin` с закреплённого раздела (SFS может быть уже доступна на части
     платформ); при успехе — источник `SetupVolume`; при недоступности FS
     (типично для early EndOfDxe) — берём `TurboSettings`, который приложение
     синхронно записало вместе с конфигом (одинаковые значения → S3-таблица
     корректна с первой загрузки); при отсутствии/невалидности `TurboSettings` —
     безопасный отказ (не применять).
2. Дальше существующий код `PrepareS3` без изменений (PCD-токены, S3-таблица).

**`ReadyToBoot` (уже есть; добавить):**
1. Если `Xv3CfgArm` отсутствует → существующий путь.
2. Декодировать `Xv3CfgArm` (magic/версия/размер); при ошибке — статус, legacy.
3. `boot->LocateHandleBuffer(ByProtocol, gEfiSimpleFileSystemProtocolGuid)` →
   для каждого handle открыть `DevicePath`, разобрать узел HARDDRIVE
   (type 0x04/subtype 0x01): сравнить signature type/GUID или MBR signature+LBA+
   тег с identity; открыть `SimpleFileSystem` → `OpenVolume` → `Open` c
   `\XeonV3\config.bin` (только чтение, `EFI_FILE_MODE_READ`).
4. Прочитать точный размер (≤ 4096, `GetInfo`/`SetPosition`), без утечек и без
   доверия размеру из файла; буфер — статический/из пула с обязательным
   `FreePool` на всех выходах.
5. SHA-256 прочитанных байт (собственный компактный `sha256.c`, проверенный
   тест-векторами) == digest из `Xv3CfgArm`; иначе `digest-mismatch`, fail-closed.
6. Разобрать `config.bin`: magic/version/size/CRC32/TLV → `SETUP_SETTINGS` +
   `SetupSettingsValid` (+ доп. проверки). Ошибка → `invalid`, fail-closed.
7. Инкремент `Xv3CfgFail` (до применения!), проверка бюджета (`>=2` → `budget`).
8. Применить настройки: `mSetupBoot = config settings; mSetupSource = SetupVolume;
   mSetupBootRead = 1` → существующий `ReadyToBoot`-код (ProbeSockets/ApplySockets,
   HII-форма, бейдж, диагностика).
9. Если `config.bin` отличается от `TurboSettings` (ручная правка файла):
   записать `TurboSettings` = новые настройки (NV) для следующей загрузки;
   статус `applied-pending-s3` (S3-таблица текущей загрузки осталась от старого
   `TurboSettings` → предупредить «холодная перезагрузка перед S3»).
10. `Xv3CfgStatus` = `applied` + digest/счётчик; `XV3BootDiag` дополнить строкой
    `CFG: volume=ok digest=… attempts=N`.
11. Любая ошибка на шагах 2–7: статус, счётчик (если дошло до 7), настройки не
    применяются; если `Xv3CfgArm` был, но конфиг не прочитан — **не** откатываться
    молча на зашитый overclock-профиль (fail-closed: `Enabled=0`/без записи MSR),
    иначе поведение было бы непредсказуемым; legacy-режим — только при отсутствии
    `Xv3CfgArm`.

**Почему не отдельный `ReadyToBoot`-агент для Turbo:** оба колбэка на одном событии,
порядок не гарантирован; встраивание в существующий колбэк исключает гонку и
сохраняет EndOfDxe/S3-логику.

### 2.6. Безопасность и отказоустойчивость

- **Модель угроз:** конфиг лежит на разделе, доступном ОС/пользователю; доверие —
  только к точному SHA-256, закреплённому в NVRAM приложением. Изменение файла без
  переавторизации → отказ. Подмена раздела (клонирование GUID) — вне модели (как в
  nv-uu: «GUID раздела — не криптоидентичность»); администратор и так может писать
  NVRAM.
- **Fail-closed** на всех шагах; неизвестные версии/поля/пути → отказ; лимиты
  размеров; никакого исполнения кода/скриптов с тома; только чтение.
- **Бюджет попыток + подтверждение ОС** (см. 2.4) — главный предохранитель от
  boot-loop из-за неудачного undervolt/PL.
- **S3:** см. 2.5; главное — приложение синхронно пишет `TurboSettings` при
  изменении конфига, поэтому S3 корректен с первого холодного старта; ручные правки
  файла требуют перезагрузки (статус `pending-s3`).
- **Watchdog/зависание:** существующий драйвер не трогает watchdog (платформенный
  таймер остаётся); менять это не планируем.
- **Secure Boot:** резидентный FFS в FV исполняется до проверки ОС-загрузчика;
  запись неавторизованных NVRAM-переменных из Windows под Secure Boot может быть
  ограничена платформой/политиками (проверить на стенде; при отказе — fallback:
  запись через UEFI Shell/переменную из образа или отключение SB пользователем —
  задокументировать).
- **BitLocker:** перед прошивкой BIOS, изменением Secure Boot и (на всякий случай)
  изменением NVRAM-переменных — предупреждать и предлагать `Suspend-BitLocker`;
  смена PK/KEK/db и прошивка меняют PCR7/измерения. Приложение никогда не трогает
  системный диск/существующие разделы.
- **NVRAM переполнение/ошибки записи:** read-back после каждой записи; при
  ошибке — не армить, показать код ошибки; предусмотреть удаление своих переменных.
- **Восстановление:** «Отключить» в приложении = удалить `Xv3CfgArm` (+ при желании
  файлы/раздел); без переменной драйвер = legacy. Удалить драйвер из образа —
  существующий `RemoveFileAsync`. Полный сброс NVRAM/CMOS также отключает конфиг
  (переменных нет) — файлы на диске остаются, повторный мастер просто переармирует.

### 2.7. Мастер «Настроить систему» в приложении

**Когда предлагать:**
- Только для **живого дампа** (`activeOriginalSource`/`activeSource` ∈
  `FullSpi`, `PartialSpi`, `BiosRegion`); для произвольного файла образа
  in-system действия запрещены (показываем подсказку «прошейте образ и откройте
  дамп»). Для `PartialSpi`/`BiosRegion` — убедиться, что модуль/нужные данные
  попали в прочитанную область; иначе не утверждать «драйвер установлен».
- Триггеры:
  1. После `InstallFileAsync`/`InstallTurboButton` (драйвер вставлен в образ):
     в уведомлении/карточке — «Сохраните образ, прошейте, перезагрузитесь; после
     загрузки приложение предложит настроить систему». Сохранить флаг
     `pendingSystemSetup` в настройках сессии (не в NVRAM).
  2. При открытии живого дампа, в котором найден FFS драйвера
     (`TurboBoostUnlockImageUpdater.IsInstalled(image)` + источник = dump):
     неблокирующий `InfoBar`/диалог «Драйвер XeonV3 найден в BIOS. Настроить
     систему?» с кнопками «Настроить» / «Позже» (не чаще раза за сессию).
  3. Постоянная карточка «Настройка системы» на странице TurboBoost (и в
     ReBAR-странице для ReBAR-части) с текущим состоянием:
     `не настроено` / `настроено (раздел X, digest …, последний статус …)` /
     `раздел не найден` / `конфиг изменён` / `бюджет исчерпан` / `legacy`.
- **Шаги мастера:**
  1. **Проверка окружения:** драйвер подтверждён в дампе; версия/профиль
     распознаны; BitLocker-статус (`BitLockerReader`) → предупреждение/кнопка
     «Приостановить BitLocker» (или инструкция); предупреждение о рисках
     undervolt/PL; Secure Boot статус.
  2. **Выбор тома:** список FAT32-томов (буква, метка, ширина, свободно, съёмный/
     фиксированный; системный ESP скрыт) + «Создать новый раздел…».
     Рекомендация по умолчанию: существующий U-диск FAT32; если его нет —
     создание раздела (см. 2.8).
  3. **Настройки:** показать, что будет записано (текущая модель Turbo/UV/PL/…,
     опционально ReBAR-цель); кнопка «Сохранить конфигурацию» → запись
     `\XeonV3\config.bin`, `manifest.txt`, `README.txt`; проверка чтением и
     SHA-256; затем `Xv3CfgArm` (identity раздела + digest) + `TurboSettings` +
     сброс `Xv3CfgFail=0`; read-back всех переменных; `Xv3CfgStatus` — очистить
     или показать «ожидает перезагрузки».
  4. **Завершение:** «Настроено. Перезагрузитесь» + кнопки «Отключить»,
     «Перезаписать конфиг», «Проверить статус» (читает `Xv3CfgStatus`,
     `Xv3CfgFail`, `XV3BootDiag`). После перезагрузки — карточка с фактическим
     статусом; сброс `Xv3CfgFail` при успешном `applied`.
- **UI/локализация:** новые строки — во все 4 каталога (`en-US`, `ru-RU`,
  `uk-UA`, `zh-CN`) с равным числом ключей (сейчас 1217 в каждом — проверено
  `Validate-Static.py`; любое добавление синхронно во все 4);
  никаких хардкод-строк; стандартные WinUI `ContentDialog`/`InfoBar`/`Button`;
  один primary-action; automation names; smoke-сценарии в `UiSmoke.cs` и
  `Test-UI.ps1`.

### 2.8. Создание раздела (Windows-сторона)

**Матрица вариантов:**

| Вариант | Когда | Риск | Решение |
| --- | --- | --- | --- |
| Существующий FAT32 U-диск/раздел | есть свободный том | минимальный | **v1, основной**; только запись файлов в `\XeonV3` + NVRAM |
| Отформатировать пустой U-диск в FAT32 | пользователь явно выбрал «создать на флешке» и диск пуст/согласился | уничтожение данных на флешке | v1: только явное подтверждение, проверка «нет разделов/данных»; иначе предупредить |
| Новый раздел в **неразмеченном (unallocated)** месте внутреннего диска | есть unallocated-пространство ≥ 64 МиБ, диск basic | средний | v2 (после стабилизации v1): строгие guardrails ниже |
| Новый раздел на системном диске (сжатие/переразметка) | — | высокий (BitLocker/загрузчик) | **не делать** в обозримом плане |
| Использовать ESP | — | высокий | **не предлагать** |

**Требования к тому:** FAT32, ≥ 64 МиБ свободно (рекомендуется 128 МиБ), буква
диска, запись/чтение из приложения (оно elevated). Проверка, что том не занят
BitLocker/ReFS/exFAT/NTFS; для съёмных — `DriveType.Removable`.

**Создание раздела в unallocated (v2) — алгоритм и guardrails:**
1. Перечислить физические диски (`\\.\PhysicalDriveN`) и их разделы/неразмеченные
   области через Win32 IOCTL (`IOCTL_DISK_GET_DRIVE_LAYOUT_EX`,
   `IOCTL_DISK_GET_PARTITION_INFO_EX`) либо Storage Management WMI; отбрасывать
   dynamic/Spaces/readonly/offline, диски с BitLocker на системном томе, < 64 МиБ
   свободного непрерывного участка.
2. Пользователь выбирает **диск и неразмеченную область** явно; показываем
   «Диск N, модель, размер; будет создан раздел 128 МиБ FAT32 в свободном месте
   X…Y; существующие разделы не изменяются». Ввод-подтверждение (например,
   «СОЗДАТЬ») для необратимой операции.
3. Перед записью — повторно прочитать раскладку и убедиться, что она не менялась
   с момента выбора (сравнение по сигнатуре/смещениям/размерам); иначе отмена.
4. Создать GPT-запись (или MBR-раздел в свободном первичном слоте ≤4) только в
   выбранном unallocated-диапазоне; не трогать существующие записи; назначить
   букву; отформатировать FAT32 (`Format-Volume`/FMIFS/VDS через Win32; метка
   `XEONV3CFG`, allocation unit 4K, quick format); проверить чтение/запись.
5. Записать файлы и `Xv3CfgArm` с identity нового раздела.
6. При любой ошибке до записи arm-переменной — удалить только что созданный
   раздел/букву (если он был создан этим запуском), не трогая остальное; статус
   ошибки в UI.
7. **Идентичность раздела в Windows:** GPT GUID — из `PARTITION_INFORMATION_EX.
   Gpt.PartitionId`/`GUID`; MBR — disk signature (`IOCTL_DISK_GET_DRIVE_LAYOUT_EX`
   `Signature`/`MBR`) + `StartingOffset`; проверить на реальном диске, что байты
   совпадают с тем, что увидит UEFI `HARDDRIVE_DEVICE_PATH` (round-trip тест на
   стенде, включая 4Kn/512e и GPT).
8. **Тесты:** только VM (Hyper-V/VirtualBox with raw VHD/VMDK) для всех сценариев
   создания/отказа; на реальной машине — только на отдельном тестовом диске/флешке.
   Unit-тесты — на уровне абстракции storage-провайдера (mock), без реальных
   записей в тестах.

**Реализация:** отдельный сервис/класс в Core (`ConfigVolumeService`,
`PartitionManager`), Win32 P/Invoke в одном изолированном файле; никаких
`diskpart`/PowerShell-скриптов с парсингом локализованного вывода в основном
пути (допустимо только как fallback с явным предупреждением). Все операции —
под `RunOperation` с отображаемым прогрессом и отменой там, где безопасно.

### 2.9. Новые/изменяемые файлы (ориентир)

**Прошивка (C):**
- `firmware/Common/sha256.c`, `sha256.h` — SHA-256 (повторно использовать в
  native-тестах; без зависимостей).
- `firmware/Common/volume_config.c/.h` — поиск SFS-раздела по identity, чтение
  `config.bin`, проверка размера/CRC/TLV, конвертация в `SETUP_SETTINGS`; только
  boot services (`LocateHandleBuffer`, `HandleProtocol`, `OpenProtocol`), никаких
  `AllocatePool` без `FreePool`.
- `firmware/TurboUnlockDxe/SetupSettings.h` — новый `SetupVolume`, вызов
  загрузчика в `SetupReadBoot` (EndOfDxe — best-effort, ReadyToBoot — основной).
- `firmware/TurboUnlockDxe/AmiCpuS3.h` / `TurboUnlockDxe.c` — бюджет попыток,
  статус, запись `TurboSettings` при расхождении, `XV3BootDiag` + статус.
- `firmware/TurboUnlockDxe/TurboUnlockDxe.test.c` — native-тесты парсера/бюджета/
  identity/volume-ошибок (без реального FS — через инъекцию ридера).
- `firmware/TurboCheckDxe/build_driver.py` — при необходимости новые исходники в
  списке объектов `unlock`; версия драйвера/FFS пересобрать.
- `src/XeonV3Control.Core/Firmware/TurboUnlock/…ffs` — пересобранный ресурс
  (`scripts/Run-Validation.py --rebuild unlock` / `Verify-FirmwareResources.py`).

**Core (C#):**
- `Features/Resident/ConfigBinary.cs` — модель ↔ `config.bin` (encode/decode/
  validate/CRC), `ArmPayload.cs` — encode/decode `Xv3CfgArm`, `ConfigManifest.cs`.
- `Features/Resident/ConfigVolumeService.cs` — чтение/запись `\XeonV3`,
  верификация, статус, disarm.
- `Features/Resident/PartitionManager.cs` (+ `StorageInterop.cs`) — тома, identity,
  создание раздела (v2).
- `Platform/FirmwareVariables.cs` или расширение `Hardware/FirmwareVariableReader`
  (лучше в Core/App: writer с `SetFirmwareEnvironmentVariableEx`/delete/readback;
  P/Invoke в App.Hardware рядом с reader).
- `Features/TurboBoost/TurboUnlockImageUpdater.cs` — распознавание/установка
  нового драйвера остаётся совместимой (GUID тот же); чтение конфига для UI.
- `Features/ReBar/ReBarSystemConfigurator.cs` — см. часть 2.
- `Localization/{en-US,ru-RU,uk-UA,zh-CN}.json` — новые ключи ×4.

**App (WinUI):**
- `Views/SystemSetupView.cs` (мастер/карточки), правки `TurboBoostView.cs`,
  `ReBarView.cs`, `MainWindow.xaml(.cs)` (если новая страница/секция), `UiSmoke.cs`.
- `Diagnostics/Smoke/TurboBoostSmoke.cs`/`UiSmoke` — сценарии мастера без реальных
  записей (fake storage/variables).

**Docs/скрипты:**
- `docs/VALIDATION.md` — новый контракт «Resident config» (fail-closed, бюджет,
  dump-only in-system actions, partition guardrails, cert policy wording).
- `Validate-Static.py` — при необходимости проверки новых инвариантов (например,
  запрет изменения существующих разделов вне PartitionManager; parity ключей).
- Wiki/README/`docs/FAQ` — инструкция пользователя (после реализации).

### 2.10. Фазы и критерии приёмки

| Фаза | Содержание | Критерий готовности |
| --- | --- | --- |
| P0 | Спека: GUID/имена/бинарные раскладки `config.bin`, `Xv3CfgArm`, `Xv3CfgStatus`, коды статусов; константы в Core и C | Документ + тесты-константы; ревью |
| P1 | Core: encode/decode/validate конфига, manifest, identity, unit-тесты (round-trip, границы, CRC, malformed) | `dotnet test` 100% новых тестов зелёные |
| P2 | Прошивка: sha256 + volume_config + интеграция в TurboUnlockDxe (EndOfDxe/ReadyToBoot/S3-политика/бюджет/статус); native-тесты; пересборка FFS | `Run-Validation.py --native-only --verify-resources` PASS; `cargo`-независимые тесты; FFS SHA в ресурсе |
| P3 | Windows: writer переменных, сервис тома (существующий FAT32), мастер/карточки/статус/сброс бюджета, локализация ×4, UI-smoke | `dotnet test`, `Validate-Static`, `Build-Release`, `Test-UI` PASS |
| P4 | QEMU/OVMF harness (аналог `tools/dxe-smoke`): RAM FV / реальный SetVariable + FAT-образ; сценарии: armed/loaded, absent, tampered digest, invalid file, missing volume, budget=2, legacy fallback | QEMU-логи в `docs/evidence/…`; exit-код PASS |
| P5 | Стенд X99-F8D: прошивка образа с драйвером → дамп → мастер → перезагрузка → `HardwareProbe` подтверждает настройки; S3; отключение; удаление флешки; неверный конфиг; 2 неудачных применения | Протокол стенда в `docs/evidence/` |
| P6 | Создание раздела (unallocated) на VM и тестовом диске; guardrails; тесты отказа/отмены | VM-логи + тесты; без операций с существующими разделами |
| P7 | Документация, `VALIDATION.md`, запись в `PLAN.md`/`TODO.md` (после согласования с Codex) | Все ворота релиза PASS |

---

## 3. Часть 2. ReBAR-библиотеки и включение в системе

### 3.1. Как работают библиотеки (изучено по исходникам)

- **xCuri0/ReBarUEFI** (`ReBarDxe`, версия 0.3 в нашем каталоге; FFS GUID
  `a8ee1777-a4f5-4345-9da4-13742084d31e`):
  - DXE-драйвер в `DriverEntry` читает NVRAM-переменную **`ReBarState`**,
    GUID **`A3C5B77A-C88F-4A93-BF1C-4A92A32C65CE`**, 1 байт, атрибуты
    NV|BS|RT. Значение: `0` — выключено; `N` — максимальный размер BAR
    `2^N` МиБ (частые: 8=256 МиБ, 9=512 МиБ, 10=1 ГиБ, …, 32 — «unlimited»).
    Если `reBarState == 0`, драйвер вообще не хукает PCI (ранний выход).
  - При `reBarState != 0` подменяет `PciHostBridgeResourceAllocationProtocol→
    PreprocessController`; в фазе `EfiPciBeforeResourceCollection` читает
    capability Resizable BAR у каждого PCI-устройства и выставляет выбранный
    размер (ограничивая доступными `2^n`). Работает во время перечисления PCI
    (BDS ConnectAll / PciBusDxe), то есть **до** `ReadyToBoot`.
  - Требования: `Above 4G Decoding = Enabled`, `CSM = Disabled`; для старых
    платформ могут требоваться UEFIPatch-патчи (см. wiki ReBarUEFI, в т.ч.
    снятие лимитов BAR/MMIO). На нашем X99 стенде уже проверено: `10` → BAR1
    1024 МиБ, `32` → 32768 МиБ, S3 держит BAR.
  - Из ОС переменную пишет официальный **`ReBarState.exe`** (`SetFirmwareEnvironmentVariableEx`,
    SeSystemEnvironmentPrivilege).
- **terminatorul/NvStrapsReBar** (`ReBarDxe`, v0.4 в каталоге; FFS GUID
  `90d10790-bbfa-404b-873b-5bdb3ada3c56`):
  - Форк ReBarUEFI для Turing (GTX 16 / RTX 20), дополнительно меняет GPU-side
    STRAPS; читает в `DriverEntry` переменную **`NvStrapsReBar`**, GUID
    **`E3EE4A27-E2A2-4435-BBA3-184CCAD935A8`**: бинарная структура `NvStrapsConfig`
    (заголовок: PCI BAR size selector, option flags, SetupVar CRC64; далее
    массивы GPU-селекторов/GPU-конфигов/bridge-конфигов, до 8 GPU).
  - Из ОС настраивается официальным `NvStrapsReBar.exe` (интерактивное меню,
    `E` — enable auto для Turing, `P` — PCI BAR size, `S` — save variable).
  - Особенности: драйвер сам очищается при изменении BIOS Setup (опция
    `SetupVarCrc`), при сбросе CMOS, при смене оборудования/адреса BAR0; после
    изменений в Setup нужно включать заново; при смене GPU — сначала disable.
- **Родной ReBAR платы** (без сторонних модулей): живёт в Setup (опции
  `Above 4G`, `Re-Size BAR`, `Resizable BAR`, `CSM`), у нас уже распознаётся
  `UefiDriverInspection.SetupOptions`; текущий `ReBarImageUpdater` умеет править
  эти поля в образе через `AmiSetupEditor`, но не в живой NVRAM.

### 3.2. Новая функциональность: «включение в системе» для уже присутствующей библиотеки

**Условия доступности in-system действия:**
1. Образ — **живой дамп** (`FullSpi`/`PartialSpi`/`BiosRegion`), а не файл.
2. В образе ровно один распознанный модуль ReBAR (`ReBarReport.Modules` =
   один `ReBarUefi` или `NvStrapsReBar`, `BlockReason == null`,
   `IncompleteVolumes == 0`, контейнеры проверены). Неизвестный/несколько/
   неполный образ — как сейчас, только предупреждение.
3. ReBAR-часть мастера «Настроить систему» + кнопки на странице ReBAR.

**Матрица поведения:**

| Образ | Модуль в образе | Действие |
| --- | --- | --- |
| Файл (не дамп) | нет | как сейчас: «Установить ReBAR» (вставка FFS) → сохранить/прошить → перезагрузиться → открыть дамп → in-system enable |
| Файл | есть (ReBarUEFI/NvStraps) | показываем версию/статус; кнопка in-system **неактивна** с подсказкой «откройте дамп системы после прошивки» |
| Живой дамп | нет | in-system невозможно; предложить существующий путь «подготовить образ (вставить FFS + Above 4G/CSM) → прошить → перезагрузиться → дамп → включить» |
| Живой дамп | ReBarUEFI (0.1/0.2/0.3) | **Включить/изменить/выключить ReBAR в системе**: читаем `ReBarState`; выбор размера (по умолчанию 32? — показать риски; безопасный первый шаг 10; можно список 0/8/9/10/11/12/13/14/15/32); пишем 1 байт в переменную NV|BS|RT; read-back; статус «перезагрузитесь» |
| Живой дамп | NvStrapsReBar (v0.2–v0.4) | читаем/декодируем `NvStrapsReBar`; «Включить для Turing (авто)» / «Выключить» / при необходимости PCI BAR size; пишем структуру, read-back; предупреждения (Setup/GPU changes, disable first) |
| Живой дамп | vendor-native (Setup options) без сторонних модулей | в v1 только показать статус опций из дампа и, если нужно, существующий путь правки образа; live-запись AMI Setup NVAR — отдельная задача (нужен формат/CRC varstore, не делать наивно) |

**Почему «тот же механизм» = мастер из части 1:**
- Тот же экран/мастер «Настроить систему» после обнаружения драйвера/модуля в
  живом дампе; та же кнопка/подтверждения/BitLocker-предупреждение/чтение
  статуса; та же запись через новый `FirmwareVariableWriter` с read-back.
- `config.bin` конфиг-раздела может хранить целевое значение ReBAR (поле T=0x01)
  как декларацию, но **применяет его напрямую приложение** (в момент настройки),
  потому что:
  - `ReBarUEFI`/`NvStrapsReBar` читают переменную в `DriverEntry` при DXE
    dispatch — это раньше BDS ConnectAll, когда конфиг-раздел ещё не обязательно
    доступен, и раньше `ReadyToBoot`-агента;
  - попытка «резидентный драйвер прочитает файл на ReadyToBoot и выставит
    ReBarState» даст эффект только со следующей перезагрузки (после PCI
    enumeration текущей загрузки) и создаст неочевидную задержку.
- Поэтому в мастере: при сохранении настроек приложение пишет и `config.bin`, и
  `ReBarState`/`NvStrapsReBar`; при последующих ручных правках `config.bin` поле
  ReBAR — только справочное/для повторного применения кнопкой. Резидентный
  драйвер может на `ReadyToBoot` проверять соответствие `config.bin`→`ReBarState`
  и писать статус/переписывать переменную «на следующую загрузку», но не обязан
  для работы функции.

**Реализация в Core:**
- `ReBarCatalog`: добавить runtime-дескрипторы (`ReBarRuntimeConfig`):
  имя/GUID/формат переменной для каждого типа; список допустимых значений
  `ReBarState`; для NvStraps — структуры и функции `DecodeNvStrapsConfig`/
  `EncodeNvStrapsConfig`, минимальный сценарий «global enable auto для Turing» +
  `Disable`; строгая валидация размеров (как минимум 512 байт) и полей; CRC
  SetupVar — сохранять существующее значение при изменении только полей
  enable/size, не выдумывать; pinned-константы версии библиотеки.
- `ReBarSystemConfigurator`: `ReadState()` (через `FirmwareVariableReader`),
  `Enable(module, size)`, `Disable(module)`; проверка успеха read-back; для
  NvStraps — формат-тесты на байтовых фикстурах, снятых с официального
  `NvStrapsReBar.exe` на стенде (положить в `tests/…` по аналогии с другими
  pinned-фикстурами) и/или round-trip с декодером.
- `ReBarView`: карточки состояния: «модуль в образе», «версия», «в системе:
  включено/выключено/неизвестно», текущий `ReBarState`/NvStraps; кнопки
  `Включить в системе`, `Изменить размер`, `Выключить в системе` только для
  дампа; подсказки требований (`Above 4G`, `CSM`) и предупреждения.
- **Проверка после перезагрузки:** read-back переменной + (если доступно через
  существующий `HardwareProbe`/`ThrottleStopDriver` PCI-чтение) фактический
  размер BAR1; как минимум — отображение текущей переменной и статуса.

**Тесты ReBAR:**
- Unit: декодер/энкодер ReBarState (0, 8..15, 32; недопустимые значения),
  NvStraps encode/decode round-trip на фикстурах; `ReadState` с моком
  переменных; матрица доступности in-system (файл/дамп × модуль есть/нет ×
  unknown/conflict/incomplete/partial); локализация ×4; UI source-contract.
- Стенд X99-F8D: ReBarUEFI 0.3 уже в образе/дампе → кнопка «Включить в системе»
  → `10` (BAR1 1024 МиБ) и `32` (32768 МиБ) → S3 → «Выключить» (0, BAR
  возвращается); после `Load Defaults`/смены Setup — повторное включение;
  BitLocker-предупреждение. Для NvStraps — на Turing-стенде (если доступен):
  enable/disable, изменение Setup → авто-сброс, повторное включение.

**Риски ReBAR (обязательно отразить в UI):**
- Неверный/слишком большой BAR size может не загрузиться (лечение: сброс CMOS /
  безопасный режим; предупреждать и предлагать сначала 10/меньше).
- Требования Above 4G/CSM должны быть выполнены **в прошитом образе**; если в
  Setup их нет — сначала подготовка образа (уже есть).
- NvStrapsReBar: менять Setup/GPU только после disable.
- Не путать «модуль есть» и «ReBAR работает» (уже отражено в UI как
  `ReBarRuntimeNotVerified`); после записи переменной статус «включено» — это
  только переменная, фактический BAR проверяется отдельно.

---

## 4. Часть 3. Сертификаты Secure Boot 2011: удалять или нет

### 4.1. Факты (проверено по ресурсам и Microsoft)

Истёкшие 2011 (даты по Microsoft Support KB и DER-файлам/known identities):

| Сертификат | Где | Истёк | SHA-256 (наш реестр) | Что подписывает |
| --- | --- | --- | --- | --- |
| Microsoft Corporation KEK CA 2011 | KEK | **24.06.2026** | `A1117F516A32CEFCBA3F2D1ACE10A87972FD6BBE8FE0D0B996E09E65D802A503` | обновления db/dbx |
| Microsoft Corporation UEFI CA 2011 | db | **27.06.2026** | `48E99B991F57FC52F76149599BFF0A58C47154229B9F8D603AC40D3500248507` | сторонние загрузчики/Option ROM (Linux shim и т.п.) |
| Microsoft Windows Production PCA 2011 | db | **19.10.2026** | `E8E95F0733A55E8BAD7BE0A1413EE23C51FCEA64B3C8FA6A786935FDDCC71961` | старый Windows bootmgr |

Новые 2023 (лежат в `src/XeonV3Control.Core/Certificates/*.der`, проверены
`X509Certificate2` — даты до 2035–2038, SHA-256 совпадают с `catalog.json`):
`microsoft-corporation-kek-2k-ca-2023` (2038-03-02),
`windows-uefi-ca-2023` (2035-06-13), `microsoft-uefi-ca-2023` (2038-06-13),
`microsoft-option-rom-uefi-ca-2023` (2038-10-26).

Позиция Microsoft (Support KB «Windows Secure Boot certificate expiration and
CA updates», KB5132953, Microsoft TechCommunity «What IT teams need to know…»):
- **Истечение ≠ отзыв**: уже подписанные компоненты продолжают работать,
  немедленной поломки загрузки нет;
- `Microsoft UEFI CA 2011` **не отозван**, и Microsoft прямо пишет: **не удаляйте
  2011 CA из db** — это лишь отрежет доверие старым shim/Option ROM;
- для будущего нужны 2023: Windows UEFI CA 2023 (Windows bootmgr), Microsoft
  UEFI CA 2023 (третьи загрузчики/Linux), Microsoft Option ROM UEFI CA 2023
  (Option ROM), KEK 2K CA 2023 (обновления db/dbx);
- шаблон Microsoft **MostCompatible** (используется как эталон в нашем коде)
  содержит в `KEK` только KEK 2K CA 2023, а в `db` — 2023-сертификаты **и оба**
  2011 (`Windows Production PCA 2011`, `Microsoft Corporation UEFI CA 2011`).

### 4.2. Что уже делает наш код

`SecureBootImageUpdater` (`MustRemoveCertificate`, `ExpectedDbCertificates`,
`Update`):
- **KEK:** удаляет все известные official Microsoft non-Modern (2011) — т.е.
  KEK CA 2011; добавляет `microsoft-corporation-kek-2k-ca-2023`.
- **db:** сохраняет уже присутствующие `MicrosoftUefiCa2011` (48E99B…) и
  `WindowsProductionPca2011` (E8E95F…) — константы в
  `SecureBootImageUpdater.cs:17-18`; остальные official Microsoft non-Modern
  удаляет; добавляет `Windows UEFI CA 2023` всегда; `Microsoft UEFI CA 2023` и
  `Option ROM UEFI CA 2023` — только если в db уже был доверен
  `Microsoft UEFI CA 2011` (`ExpectedDbCertificates`), чтобы не расширять
  доверие третьим лицам молча.
- **dbx** не изменяется (кроме отдельной явной операции обновления dbx с pinned
  размером/SHA-256); 2011 в dbx не добавляются.
- Тесты: `SecureBootTests.OldX99ImageAddsMicrosoft2023AndKeepsExistingMicrosoft2011DbCertificates`,
  `Microsoft2023ThirdPartyCertificatesRequireExistingDbTrust`,
  `DbxUpdate...` и др.
- В `SecureBootView.cs` есть порог `ExpiryWarningMonths = 6` и показ срока —
  нужно проверить формулировки, чтобы «истёк» не читалось как «удалить».

### 4.3. Вывод и что делать

| Хранилище | 2011 | Рекомендация |
| --- | --- | --- |
| KEK | KEK CA 2011 (истёк 24.06.2026) | **Не нужен**; удалить (код уже делает), убедиться, что `KEK 2K CA 2023` установлен |
| db | Microsoft UEFI CA 2011 | **Оставить** (совместимость старых shim/Option ROM/Linux); не удалять без явной необходимости |
| db | Windows Production PCA 2011 | **Оставить** (старые Windows bootmgr/установочные носители); не удалять; в dbx не добавлять |
| db | остальные official Microsoft non-Modern (не эти два) | удалять (как сейчас) |
| db | 2023 набор | добавить недостающие (Windows UEFI CA 2023 — обязательно; MS UEFI CA 2023/Option ROM — по политике доверия третьим сторонам) |
| dbx | — | не трогать; 2011 не отзывать (опциональное отзывное обновление — отдельно) |

Дополнительные последствия именно для X99/нашего инструмента:
- После нашего ремонта PK заменяется самоподписанным `XeonV3Control2 Platform Key`
  (закрытый ключ выбрасывается) — Windows/OEM больше не могут сами обновлять
  KEK/db через Windows Update; поэтому установка 2023-сертификатов в образе при
  ремонте — единственный путь их появления; при будущих обновлениях сертификатов
  понадобится снова собрать/прошить образ (отразить в вики/UI).
- Смена PK/KEK/db меняет измерения Secure Boot (PCR7) → **BitLocker: suspend
  перед прошивкой**; в UI оставить/усилить предупреждение.
- Проверить лимит размера authenticated db (EDK2 ≈ 10 КиБ): 5 сертификатов
  (2×2011 + 3×2023) могут приблизиться к лимиту — при записи проверять размер
  и код возврата; при переполнении — приоритет: Windows UEFI CA 2023 +
  Microsoft UEFI CA 2023 (если нужен Linux) + 2011 совместимость; Option ROM
  CA 2023 — по необходимости.
- **Реализовано (требование пользователя):** после «Исправить Secure Boot» система
  не пишет об устаревших сертификатах. В `SecureBootReport` добавлены
  `RetainedCompatibilityCertificates`, `IsRetainedCompatibility` и
  `HasUnretainedLegacy`; `SecureBootImageUpdater` заполняет набор только для двух
  разрешённых 2011 CA в `db`. `SecureBootView` показывает уведомление
  «Устаревшие сертификаты» только при `HasUnretainedLegacy`, а для сохранённых
  2011 в `db` выводит нейтральную метку «Оставлен для совместимости»
  (`CertRetainedCompatibility`, 4 локали) и не ставит warning-рамку/«Срок истёк».
  Покрыто тестами `SecureBootTests` и `UiSourceContractTests`.
- Не считать два сохранённых 2011 подлежащими удалению; показывать `NotAfter`.
- Тесты: добавить/актуализировать проверки, что после `Update`:
  в KEK нет 2011 и есть KEK 2023; в db присутствуют оба 2011 (если были) и
  необходимые 2023; dbx байт-в-байт; при отсутствии 2011 UEFI CA в db не
  добавляются третьесторонние 2023 (уже есть).

---

## 5. Открытые вопросы (решить до/в начале реализации)

1. **Драйвер:** подтвердить вариант A (расширяем `TurboUnlockDxe`) или всё же
   отдельный `XeonV3CfgDxe` с общим модулем. Рекомендация — A.
2. **Создание раздела:** разрешать ли создание нового раздела на внутреннем
   диске в unallocated-месте (v2) или в первой версии только существующий
   FAT32-носитель/форматирование пустой флешки? Рекомендация: v1 — существующий
   том + пустая флешка; v2 — unallocated на отдельном (не системном) диске.
3. **ReBAR:** поддержка NvStrapsReBar записи в v1 или только ReBarUEFI?
   Рекомендация: декодер/чтение для обоих сразу, запись ReBarUefi — v1,
   NvStraps encoder — после снятия фикстур с официального тула.
4. **ReBAR размер по умолчанию:** предлагать `10` (1 ГиБ) как безопасный первый
   шаг или `32` (максимум, уже проверен на стенде)? Рекомендация: показывать
   оба, по умолчанию `10` с пояснением.
5. **Проверка после перезагрузки:** достаточно ли чтения переменной или нужен
   отчёт фактического BAR1 через `HardwareProbe`/PCI? Рекомендация: минимум
   переменная; фактический BAR1 — если доступен существующий путь чтения PCI.
6. **Тексты UI и wiki** — после утверждения плана синхронизировать 4 локали и
   документацию.

---

## 6. Проверочные ворота (обязательны для каждой фазы)

- `dotnet build XeonV3Control2.sln --no-restore` — 0 warnings/errors.
- `dotnet test tests/XeonV3Control.Tests/XeonV3Control.Tests.csproj -c Release`.
- `python scripts/Validate-Static.py` (паритет 4 локалей, XAML-контракты,
  запреты boot-logo/CMOS, write-surface, Stage-60 ABI).
- `python scripts/Run-Validation.py --native-only --verify-resources`
  (native C-тесты + побайтовая сверка FFS-ресурсов; после изменения C —
  `--rebuild unlock` и обновить встроенный FFS).
- `.\scripts\Test-UI.ps1 -Image tests\8DPV11.bin` — все 4 локали, включая новые
  сценарии мастера (с моками storage/NVRAM, без реальных записей в тестах).
- Отдельные стендовые протоколы (X99-F8D, плюс Turing для NvStraps) — в
  `docs/evidence/`; originals read-only, никаких изменений реальных разделов
  вне явно выбранного тестового диска.
