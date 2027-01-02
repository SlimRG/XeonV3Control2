# RAID0 из SSD: драйвер UEFI DXE, конфигурация и границы применимости

Исследование видимости RAID0 из NVMe в Windows без собственного Windows-драйвера (Intel VROC,
типы UEFI-драйверов, Storage Spaces, аппаратные HBA, Intel ME) — в отдельном документе
[RAID0-OS-VISIBILITY.md](RAID0-OS-VISIBILITY.md).

## Что сделано

Добавлен самостоятельный UEFI DXE-драйвер `firmware/Raid0Dxe/Raid0Dxe.c` (сборка через `firmware/TurboCheckDxe/build_driver.py --driver raid0`, FFS-ресурс `src/XeonV3Control.Core/Firmware/Raid0/XeonV3Raid0.ffs`). Драйвер объединяет 2–8 явно перечисленных целых диска `EFI_BLOCK_IO_PROTOCOL` (штатно NVMe/SATA SSD) в один виртуальный фиксированный `BlockIo`-диск:

- реальное чередование (striping) чтения, записи, сброса и flush по 2–8 участникам;
- настраиваемый размер полосы (`StripeBlocks`, степень двойки 8…2048 блоков, не более 4 МиБ);
- строгая проверка геометрии и отказ (fail closed) при любом несоответствии;
- запись сквозная (write-through): каждый `WriteBlocks` после записи всех срезов вызывает `FlushBlocks` затронутых участников; `Media.WriteCaching = FALSE`; `FlushBlocks` обходит всех участников и возвращает первую ошибку;
- запись только в пределах выбранных дисков: адрес участника всегда меньше `UsableBlocksPerMember`, перед каждым обращением проверяется актуальная геометрия `Media`, выход за границы невозможен (покрыто тестами с инъекцией ошибок и сменой геометрии);
- защита от рекурсии: собственный виртуальный `BlockIo` и собственный handle исключаются при выборе участников, путь с собственным vendor GUID отклоняется парсером, а атомарный флаг занятости возвращает `EFI_ACCESS_DENIED` при повторном входе из callback участника;
- включение только по явной конфигурации в NVRAM: без переменной `XV3Raid0` драйвер ничего не делает и не перечисляет диски (автострипинг чужих дисков невозможен);
- при ошибке входа/установки протокола событие и handle откатываются, пулы освобождаются, состояние сбрасывается; статус последней попытки публикуется в `XV3Raid0Status`.

Драйвер не является Windows-драйвером. Это прошивочный DXE-модуль для UEFI-загрузки; см. раздел «Границы: загрузка и сон Windows».

## Файлы

| Файл | Назначение |
| --- | --- |
| `firmware/Raid0Dxe/Raid0.h` | Зафиксированный ABI: формат `XV3Raid0`, `XV3Raid0Status`, GUID, коды причин |
| `firmware/Raid0Dxe/Raid0Dxe.c` | Драйвер `Raid0Entry` (x64 PE32+, freestanding, DEPEX по `EFI_BLOCK_IO_PROTOCOL`) |
| `firmware/Raid0Dxe/Raid0Dxe.test.c` | Автономный native-тест с симулятором Boot Services, BlockIo, NVRAM и S3 |
| `firmware/TurboCheckDxe/build_driver.py` | Цель `--driver raid0` (FFS с LZMA guided-секцией, как у остальных DXE) |
| `src/XeonV3Control.Core/Firmware/Raid0/XeonV3Raid0.ffs` | Готовый встраиваемый FFS-ресурс |
| `src/XeonV3Control.Core/Features/Raid/Raid0Config.cs` | Управляемая модель/кодек конфигурации (`Create`, `TryParse`, `ToBytes`) |
| `src/XeonV3Control.Core/Features/Raid/Raid0Status.cs` | Разбор `XV3Raid0Status` |
| `tests/XeonV3Control.Tests/Raid0ConfigTests.cs` | Тесты модели, общих wire-векторов и встроенного FFS |
| `scripts/Run-Validation.py`, `scripts/Validate-Static.py`, `scripts/Verify-FirmwareResources.py` | Native-тест, статические проверки, pin и сверка пересборки FFS |

UI, навигация, XAML и локализация не изменялись: страница Hard Drive принадлежит другой ветке. Для неё подготовлены модель `Raid0Config`/`Raid0Status`, имена переменных, GUID и формат байтов.

## Переменные NVRAM

| Переменная | GUID | Атрибуты | Содержимое |
| --- | --- | --- | --- |
| `XV3Raid0` | `7d3a9c41-5e2b-4f18-9a6c-52d18e4730b5` | `NV\|BS\|RT` (7) | Конфигурация RAID0 (вход) |
| `XV3Raid0Status` | тот же | `NV\|BS\|RT` (7) | Статус последнего запуска/ReadyToBoot (выход) |

Атрибуты конфигурации проверяются на точное равенство 7: вольтатильная подмена или другой набор атрибутов отклоняются. Переменная статуса имеет NV-атрибут, чтобы приложение могло прочитать итог последней загрузки/резюма; при отсутствии конфигурации драйвер не пишет статус и вообще не обращается к NVRAM на запись.

### Формат `XV3Raid0` (little-endian, packed)

```
Смещение  Размер  Поле
0         8       Magic = "XV3RAID0"
8         2       Version = 1
10        2       HeaderSize = 28
12        4       Flags: бит 0 = Enabled (обязателен для работы), бит 1 = ReadOnly;
                  остальные биты обязаны быть 0
16        4       StripeBlocks: степень двойки, 8..2048 (размер полосы в блоках)
20        2       MemberCount: 2..8
22        2       Reserved = 0
24        4       TotalSize = полный размер переменной, включая CRC
28        ...     MemberCount записей в порядке полос:
                    u16 PathLength (4..256)
                    u16 Reserved = 0
                    Path[PathLength] — полный UEFI Device Path (с End-узлом)
TotalSize-4 4     Crc32 (IEEE, полином 0xEDB88320, init/xorout 0xFFFFFFFF)
                  по байтам [0, TotalSize-4)
```

Ограничения и проверки (любое нарушение — отклонение, массив не создаётся):

- `TotalSize` строго равен размеру переменной и не больше `RAID0_MAX_CONFIG_SIZE = 2112` байт (28 + 8·(4+256) + 4);
- magic, версия 1, `HeaderSize = 28`, `Reserved = 0`, неизвестные биты `Flags` запрещены, CRC проверяется до разбора участников;
- `StripeBlocks` — степень двойки в диапазоне 8…2048; при годном размере блока `StripeBlocks·BlockSize ≤ 4 МиБ`;
- `MemberCount` 2…8, после последней записи не должно оставаться лишних байт до CRC;
- каждый `Path`: длина 4…256, цепочка узлов корректна (длина узла ≥ 4, не выходит за границу, ровно один End-узел `7F FF 04 00` в самом конце); узлы с `Type=0x04, SubType=0x03` и vendor GUID `2e6d1a54-8c3f-4b77-b10d-639a55f27c18` (собственный виртуальный диск) запрещены;
- пути участников не должны повторяться (сравнение побайтовое);
- `Flags` без бита `Enabled` — структурно корректная, но намеренно отключённая конфигурация: массив не создаётся, статус `Disabled`.

Пример зафиксированного тестового вектора (`flags=3`, `StripeBlocks=16`, два участника; используется одновременно в C и C# тестах):

```
585633524149443001001C000300000010000000020000005800000018000000
01041400014142434445464748494A4B4C4D4E4F7FFF0400
1800000001041400024142434445464748494A4B4C4D4E4F7FFF0400
9970229B
```

### Выбор участников

Участники задаются только явным списком полных UEFI Device Path. Драйвер:

1. Перечисляет handle с `EFI_BLOCK_IO_PROTOCOL` (`LocateHandleBuffer(ByProtocol)`), пропуская свой handle и собственный экземпляр `BlockIo`.
2. Для каждого handle получает `BlockIo` и `DevicePath`, сравнивает путь побайтово с записью конфигурации (длина ограничена 256 байтами).
3. Требует ровно одно совпадение на запись: 0 — `MemberNotFound`, больше одного — `MemberAmbiguous`; один и тот же handle/`BlockIo` не может быть выбран дважды.
4. Проверяет геометрию каждого участника (см. ниже). Все проверки выполняются до создания виртуального handle.

Порядок участников в конфигурации — это порядок полос (участник 0, 1, …). Перечисление handle в прошивке может менять порядок между загрузками и после S3 — на раскладку это не влияет, так как сопоставление идёт по Device Path.

Требования к участнику:

| Проверка | Причина отказа |
| --- | --- |
| `ReadBlocks`, `WriteBlocks`, `FlushBlocks`, `Reset`, `Media` присутствуют | `MemberCallbacks` (нет `Media` — `MemberNoMedia`) |
| `MediaPresent = TRUE` | `MemberNoMedia` |
| `LogicalPartition = FALSE` (только целый диск, не раздел) | `MemberNotWholeDisk` |
| `RemovableMedia = FALSE` (съёмные диски запрещены) | `MemberRemovable` |
| для RW-массива `ReadOnly = FALSE` | `MemberReadOnly` |
| `BlockSize` — степень двойки 512…4096 | `MemberBlockSize` |
| `IoAlign = 0` или степень двойки `≤ BlockSize` | `MemberIoAlign` |
| `LastBlock + 1 ≥ StripeBlocks` и нет переполнения | `MemberCapacity` |
| `StripeBlocks·BlockSize ≤ 4 МиБ` | `StripeTooLarge` |
| `BlockSize` и `LastBlock` совпадают у всех участников | `GeometryMismatch` |

Одинаковый размер обязателен (fail closed). Хвост каждого диска, не кратный полосе, в массив не входит и не изменяется:

```
blocksPerMember   = LastBlock + 1
stripesPerMember  = blocksPerMember / StripeBlocks
usablePerMember   = stripesPerMember * StripeBlocks
totalBlocks       = usablePerMember * MemberCount
LastBlock (вирт.) = totalBlocks - 1
```

### Раскладка и I/O

Для виртуального LBA `lba` (`0 ≤ lba ≤ LastBlock`):

```
stripe     = lba / StripeBlocks
offset     = lba % StripeBlocks
member     = stripe % MemberCount
round      = stripe / MemberCount
memberLba  = round * StripeBlocks + offset
chunk      = min(remaining, StripeBlocks - offset)
```

Запрос разбивается на срезы в возрастающем порядке; каждый срез целиком лежит на одном участнике. `ReadBlocks`/`WriteBlocks` проверяют: `This` — наш экземпляр, массив активен, `MediaId` совпадает, `MediaPresent`, для записи — не `ReadOnly`; при `BufferSize == 0` возвращается `EFI_SUCCESS` без обращений к дискам; иначе `Buffer != NULL`, `BufferSize % BlockSize == 0`, выравнивание буфера по `IoAlign`, `Lba` и число блоков не выходят за `LastBlock` (без переполнения 64-битной арифметики).

Свойства виртуального `BlockIo`:

- `Revision = 0x00020001` (REVISION2); `Media.WriteCaching = FALSE`, `LogicalPartition = FALSE`, `RemovableMedia = FALSE`, `MediaPresent = TRUE`;
- `ReadOnly` — по биту `ReadOnly` конфигурации; при read-only массиве `WriteBlocks` сразу возвращает `EFI_WRITE_PROTECTED` и не трогает участников;
- `BlockSize` — общий размер блока участников; `IoAlign` — максимум `IoAlign` участников (≤ `BlockSize`, поэтому срезы, смещённые на кратное `BlockSize`, всегда выровнены для всех участников);
- `LastBlock = totalBlocks - 1`; `LowestAlignedLba = 0`; `LogicalBlocksPerPhysicalBlock = 1`; `OptimalTransferLengthGranularity = 0`;
- `MediaId` — CRC32 конфигурации (ненулевой; при нуле — `0x52414944`), т. е. детерминирован для одной конфигурации и меняется при её изменении;
- `EFI_DEVICE_PATH_PROTOCOL` — Media Vendor-Defined узел (`Type=0x04, SubType=0x03`, длина 28): GUID `2e6d1a54-8c3f-4b77-b10d-639a55f27c18`, `ConfigCrc32`, `MediaId`, затем End-узел; всего 32 байта.

Семантика ошибок и порядка:

- `ReadBlocks`: срезы читаются по порядку; первая ошибка участника прекращает запрос и возвращается вызывающему.
- `WriteBlocks`: срезы пишутся по порядку; первая ошибка записи прекращает дальнейшие записи, но уже затронутые участники досбрасываются (best effort), возвращается исходная ошибка. После успешной записи всех срезов вызываются `FlushBlocks` затронутых участников в порядке индексов; ошибка flush возвращается, если запись до этого была успешной.
- `FlushBlocks`: вызывается для всех участников по порядку; ошибка одного не останавливает остальные; возвращается первая ошибка.
- `Reset`: пересылается всем участникам; возвращается первая ошибка.
- Перед каждым срезом проверяется актуальная `Media` участника (`MediaPresent`, `BlockSize`, `LastBlock`, границы `UsableBlocksPerMember`). Если геометрия изменилась во время работы, запрос отклоняется с `EFI_DEVICE_ERROR` без обращения к участнику.
- Повторный вход (например, callback участника вызывает виртуальный диск) получает `EFI_ACCESS_DENIED`; повторный вызов `Raid0Entry` при уже активном массиве — `EFI_ALREADY_STARTED`.
- `WriteCaching = FALSE` и flush после каждой записи означают отсутствие собственного волатильного кэша: после успешного возврата `WriteBlocks` данные отправлены на участников и сброшены их `FlushBlocks`.

## Статус `XV3Raid0Status`

80 байт, packed, little-endian; CRC32 по первым 76 байтам лежит в последних 4 байтах.

```
0   8   Magic = "XV3RAIDS"
8   2   Version = 1
10  2   Size = 80
12  4   State: 1 Disabled, 2 Active, 3 Rejected (0 — не публиковалось)
16  4   Reason (см. Raid0.h / Raid0Reason в Core)
20  4   Detail: индекс участника (0..7) или 0xFFFFFFFF
24  4   ConfigCrc32
28  4   Flags
32  4   MediaId
36  4   StripeBlocks
40  4   BlockSize
44  4   IoAlign
48  2   MemberCount
50  2   Reserved = 0
52  8   LastBlock (виртуальный)
60  8   UsableBlocksPerMember
68  4   FlushResult: 0 — успех, 1 — ошибка (последний ReadyToBoot flush)
72  4   FlushDetail: индекс участника с первой ошибкой flush или 0xFFFFFFFF
76  4   Crc32
```

Коды `Reason`: 0 `None`; 1–18 — ошибки конфигурации (`ConfigRead`, `ConfigTooLarge`, `ConfigAttributes`, `ConfigTooShort`, `ConfigMagic`, `ConfigVersion`, `ConfigHeaderSize`, `ConfigReserved`, `ConfigFlags`, `ConfigStripe`, `ConfigMemberCount`, `ConfigTotalSize`, `ConfigCrc`, `ConfigEntry`, `ConfigDevicePath`, `ConfigSelfReference`, `ConfigDuplicateMember`, `ConfigTrailingData`); 19 `ServicesUnsupported`; 20 `AllocFailed`; 21–34 — ошибки участников/геометрии (`MemberNotFound`, `MemberAmbiguous`, `MemberDuplicate`, `MemberCallbacks`, `MemberNoMedia`, `MemberNotWholeDisk`, `MemberRemovable`, `MemberBlockSize`, `MemberCapacity`, `MemberReadOnly`, `MemberIoAlign`, `GeometryMismatch`, `StripeTooLarge`, `MemberSelf`); 35 `InstallFailed`; 36 `EventFailed`. Точные значения закреплены в `Raid0.h` и `Raid0Status.cs`.

Поведение входа:

- нет переменной `XV3Raid0` — `EFI_SUCCESS`, ничего не установлено, NVRAM не пишется;
- `Flags` без `Enabled` — `EFI_SUCCESS`, статус `Disabled`;
- ошибка формата/поиска/геометрии участников — `EFI_SUCCESS` (драйвер загружен, но неактивен), статус `Rejected` с причиной и деталью; виртуальный handle не создаётся;
- нехватка обязательных сервисов Boot Services — `EFI_UNSUPPORTED`, статус `Rejected/ServicesUnsupported`; ошибка выделения пула при чтении конфигурации — `EFI_OUT_OF_RESOURCES`; ошибка установки протокола/создания события возвращается как есть; во всех случаях события закрываются, handle не остаётся, пулы освобождаются;
- успех — устанавливается handle (`BlockIo` + `DevicePath`), создаётся событие `ReadyToBoot`, публикуется статус `Active`.

DXE-драйвер не поддерживает выгрузку (Unload) — как и остальные прошивочные модули проекта; после успешного старта массив живёт до перезагрузки.

## S3 / сон: что реализовано на уровне прошивки

Стратегия не требует PEIM и не пишет метаданные на диски:

1. **Конфигурация в NVRAM.** `XV3Raid0` — non-volatile переменная; она переживает S3 и обычную перезагрузку. При каждой загрузке/повторном запуске DXE массив строится заново из конфигурации и заново проверяет участников по Device Path и геометрии. Если участник пропал или его геометрия изменилась, массив не создаётся (fail closed), данные на дисках не изменяются.
2. **Согласованность данных.** Драйвер не кэширует записи: `WriteBlocks` пишет срезы и вызывает `FlushBlocks` затронутых участников до возврата, `FlushBlocks` сбрасывает всех участников. Дополнительно на `ReadyToBoot` драйвер закрывает своё событие, сбрасывает всех участников и обновляет `XV3Raid0Status` (`FlushResult`/`FlushDetail`). Даже если загрузчик не вызвал `FlushBlocks`, данные, записанные через виртуальный диск, уже сброшены. При ошибке `CloseEvent` flush всё равно выполняется.
3. **Восстановление после резюма.** Никакого PEI-состояния (регистров, таймеров, страниц памяти) у драйвера нет: раскладка полностью определяется `XV3Raid0` и геометрией участников. Поэтому отдельный PEIM не нужен и не добавлялся; UEFI-прошивка при необходимости сама вызовет DXE-драйвер в обычном или S3-пути. Если платформа не перезапускает DXE на S3-резюме, это не влияет на конфигурацию: она остаётся в NVRAM, а раскладка на дисках не меняется.
4. **Что проверено native-тестом.** Сценарий «сон/резюм» симулируется сбросом RAM-состояния драйвера при сохранении NVRAM и данных дисков; проверены: перестановка порядка handle, совпадение `MediaId`/`LastBlock`, побайтовое чтение записанных данных после резюма, ошибка flush на `ReadyToBoot`, отсутствие участника, изменение геометрии, очистка NVRAM, отключение флагом. Также проверено, что при ошибке возобновления драйвер не пишет на диски.

## OS-совместимый путь загрузки Windows: Intel RST/RSTe SATA RAID

Для загрузки и S3-сна Windows без самодельного неподписанного kernel-драйвера добавлен второй, независимый от `Raid0Dxe` путь: использовать штатный **аппаратный RAID0 Intel RST/RSTe** (SATA SSD) с подписанным Windows-драйвером Intel.

- В тестовых образах `tests/8DPV11.bin` и `tests/ReferenceBios/X9F8P012_F8D_PLUS_CURRENT.bin` уже найден модуль `Intel RST RAID EFI` версии `14.8.0.2377` (GUID `91B4D9C1-141C-4824-8D02-3C298E36EB3F`). Страница «Жёсткий диск» теперь показывает этот модуль, ветку (`RST`/`RSTe`), версию и доступность обновления на странице «Драйверы» (`WindowsRaid0Path`).
- Порядок настройки:
  1. Убедиться, что в образе BIOS есть Intel RST/RSTe EFI RAID (при необходимости обновить его на странице «Драйверы»).
  2. В BIOS включить RAID-режим SATA и создать RAID0 из SATA SSD в Intel RST/RSTe setup (Ctrl+I / BIOS RAID).
  3. Скачать с сайта Intel подходящий **подписанный** Windows-драйвер RST или RSTe для этой ветки (в поставку он не входит).
  4. Проверить подпись и внедрить драйвер:
     ```powershell
     powershell -ExecutionPolicy Bypass -File scripts\Prepare-Raid0Windows.ps1 `
       -DriverDirectory D:\IntelRSTe\Win64 -VerifyOnly
     powershell -ExecutionPolicy Bypass -File scripts\Prepare-Raid0Windows.ps1 `
       -DriverDirectory D:\IntelRSTe\Win64 -SetupMediaPath E:\ -InstallImageIndex 1,2
     ```
     Скрипт принимает только пакет с валидной Authenticode-подписью Intel или `Microsoft Windows Hardware Compatibility Publisher`, проверяет `.sys` и `.cat`, копирует драйвер в `Raid0WindowsDriver` и добавляет его в `sources\boot.wim` (и, по желанию, `sources\install.wim`) через DISM. Есть также `-InstallOnline` для установленной Windows. Скрипт **не** меняет прошивку, диски, разделы или загрузочную конфигурацию.
  5. Загрузиться с установочного носителя: Windows Setup увидит аппаратный RAID0 через подписанный драйвер Intel. После установки Windows и Intel-драйвер обслуживают обычный I/O и S3-сон; Secure Boot остаётся совместимым, если драйвер подписан WHQL/attestation.
- Это путь для **SATA SSD**. Для NVMe RAID0 на X99 подходящего подписанного Windows-драйвера в репозитории нет; самодельный `Raid0Dxe` остаётся UEFI-уровнем (см. границы ниже).
- Скрипт и его защита покрыты `scripts/test_prepare_raid0_windows.py` (синтаксис PowerShell, отказ неподписанному пакету, запрет опасных операций с дисками); проверка на реальной плате с созданием массива, установкой Windows и циклом S3 остаётся стендовой задачей.

## Границы: загрузка и сон Windows

Здесь важно разделять уровни; всё ниже — честная граница реализованного.

- **UEFI-уровень (до `ExitBootServices`).** Прошивка получает виртуальный `BlockIo` + `DevicePath`. Потенциально UEFI-загрузчик (Windows Boot Manager `bootmgfw.efi`, установщик Windows в UEFI-режиме, EFI Shell) может читать/писать этот том, а стандартный partition-драйвер прошивки — создать разделы по GPT/MBR. Это не проверялось на реальном оборудовании; в репозитории нет стенда с прошивкой, содержащей этот FFS.
- **Ядро Windows.** После `ExitBootServices` UEFI Boot Services и наш драйвер недоступны. Windows работает со своим стеком хранения (`stornvme`, `disk`, `partmgr`, `volmgr`, файловые системы) и видит только физические SSD, а не созданный нашим DXE-драйвером виртуальный том. Без **подписанного Windows-драйвера хранения**, который реализует ту же раскладку RAID0 (или иначе объединяет диски для Windows), ядро не найдёт системный том: установка/загрузка Windows с такого RAID0 закончится ошибкой доступа к загрузочному устройству (`INACCESSIBLE_BOOT_DEVICE` / `0x7B`). В репозитории нет WDK, сборки, подписи и тестирования Windows-драйверов; такой самодельный драйвер не реализован. Для SATA SSD выше добавлен OS-совместимый путь через штатный аппаратный RAID Intel RST/RSTe и подписанный Windows-драйвер Intel; для NVMe RAID0 на X99 такого подписанного драйвера нет.
- **S3-сон Windows.** При засыпании и пробуждении Windows использует собственный стек хранения: пишет/читает hiberfil/pagefile/дампы и системный том напрямую через свои драйверы. Наш firmware-DXE-драйвер не участвует в Windows S3-резюме и не может перехватывать эти обращения. Следовательно, для сна и пробуждения Windows с RAID0 нужен тот же **Windows-драйвер хранения с поддержкой S3/power callbacks**. Наши гарантии write-through + flush + NVRAM относятся к данным и конфигурации на UEFI-этапе (загрузчик/установщик/прошивка) и к сохранности конфигурации через сон; за записи, сделанные Windows в обход нашего драйвера, firmware-драйвер не отвечает.
- **Подпись и Secure Boot.** Windows-драйвер хранения должен быть подписан (WHQL/attestation) для загрузки при включённом Secure Boot. Наш FFS — модуль прошивки; он не подписывается как Windows-драйвер, но его внедрение меняет образ BIOS: на платах с Boot Guard/измеряемой загрузкой это может нарушить цепочку доверия, а запись BIOS требует штатной процедуры восстановления. Перед изменением BIOS нужен бэкап и понимание рисков.
- **Что нужно для достижения исходной цели полностью.** (1) Windows-драйвер виртуального RAID0/фильтра хранения с той же раскладкой и форматом конфигурации, с S3-восстановлением; (2) его подпись и интеграция в установку Windows; (3) стендовая проверка на реальных NVMe/SATA SSD: загрузка установщика, установка, загрузка Windows, S3-цикл, стресс, извлечение/подмена диска; (4) при необходимости — синхронизация раскладки с firmware-конфигурацией. Только UEFI-часть (этот драйвер) цель «загрузить Windows и пережить сон» не закрывает.

Дополнительные ограничения:

- RAID0 без избыточности: отказ любого участника теряет весь массив; деградации нет, массив не собирается.
- Нет записи метаданных на диски (superblock отсутствует): конфигурация хранится только в NVRAM; очистка NVRAM/сброс настроек делает массив неактивным до повторной настройки. Данные на дисках при этом не затрагиваются; для доступа к ним нужна та же конфигурация (пути и `StripeBlocks`).
- Нет TRIM/UNMAP, нет горячей замены, нет журналирования и атомарности: запрос, разбитый на несколько участников и прерванный ошибкой, может оставить частично записанные срезы (как у обычного RAID0).
- Драйвер рассчитан на целые несъёмные диски с `BlockSize` 512/4096 и одинаковым `LastBlock`; разделы, съёмные носители, разные размеры и `IoAlign > BlockSize` отклоняются.
- Изменение образа BIOS для включения FFS не входит в автоматику этой ветки; FFS-ресурс и managed-модель подготовлены как библиотечная часть.

## Сборка и проверка

Окружение (пример для данного рабочего дерева):

```powershell
$env:Path="C:\Users\BBCCA\OneDrive\Документы\ChatGPT\XeonV3Control2\buildcheck\llvm-mingw-20261215-ucrt-x86_64\bin;C:\Users\BBCCA\OneDrive\Документы\ChatGPT\XeonV3Control2\buildcheck\dotnet;$env:Path"
$env:INCLUDE="C:\Users\BBCCA\OneDrive\Документы\ChatGPT\XeonV3Control2\buildcheck\msvc-include;C:\Users\BBCCA\OneDrive\Документы\ChatGPT\XeonV3Control2\buildcheck\ucrt"
$env:PYTHONIOENCODING='utf-8'
```

Сборка FFS (детерминированная; `--output-dir` можно направить во временный каталог, чтобы не создавать `out/` в репозитории):

```powershell
python firmware/TurboCheckDxe/build_driver.py --driver raid0 \
  --output-dir "$env:TEMP\raid0-build" \
  --ffs-output src/XeonV3Control.Core/Firmware/Raid0/XeonV3Raid0.ffs
```

Зафиксированные результаты сборки (LLVM-MinGW `llvm-mingw-20261215-ucrt-x86_64`):

- `Raid0Dxe.efi`: 6944 байта, SHA-256 `3ECBD7E700F25B170F61847780ECC20861AFD674C6EE68814E963DC33A0B5075`;
- `XeonV3Raid0.ffs`: 4365 байт, SHA-256 `DA523814DECB6C5A2AFE9F149F8ACF7B15B28F8F46C087050E253738CE92845F` (pin в `scripts/Verify-FirmwareResources.py`, проверяется в `Validate-Static.py` и при `--verify-resources`).

Проверки:

```powershell
python scripts/Run-Validation.py --native-only --verify-resources
python scripts/Validate-Static.py
dotnet test tests/XeonV3Control.Tests/XeonV3Control.Tests.csproj -c Release
```

Native-тест `firmware/Raid0Dxe/Raid0Dxe.test.c` (собирается `Run-Validation.py` с `clang -std=c11 -Wall -Wextra -Werror`) проверяет:

- контрольный CRC32 (`123456789` → `0xCBF43926`), общий C/C# wire-вектор конфигурации и статуса, проверку и нормализацию Device Path (включая self-reference);
- отказ парсера на всех классах повреждений конфигурации (размер, magic, версия, заголовок, reserved, флаги, полоса, число участников, TotalSize, CRC, записи, пути, дубли, хвост, self);
- отсутствие конфигурации и отключённый флаг; отсутствие установки handle и записей NVRAM без opt-in;
- раскладку для 2 и 3 участников, неполный хвостовой блок (не используется, остаётся нетронутым), 4Kn-блоки 4096, частичные и невыровненные чтения/записи через границы полос, последний LBA, проверки размера/выравнивания/`MediaId`/границ;
- write-through: порядок «все записи → flush затронутых участников», ошибки записи/flush/чтения, продолжение flush остальных участников, ошибки `Reset`, отсутствие обращений за границы при изменении геометрии/`MediaPresent`/`ReadOnly` во время работы;
- read-only массив и read-only участник; отклонение некорректных геометрий и флагов;
- NVRAM: `GetVariable` в два вызова, неверные атрибуты, слишком большой размер, ошибки чтения/выделения, освобождение пулов, публикацию и разбор `XV3Raid0Status`;
- откат при ошибках установки протокола/создания события, отсутствие утечек и обязательные сервисы;
- защиту от рекурсии (read/write/flush/reset повторный вход → `EFI_ACCESS_DENIED`, собственный экземпляр не выбирается участником, повторный вход в драйвер → `EFI_ALREADY_STARTED`);
- S3-сценарий: flush на `ReadyToBoot`, сохранение данных после сброса состояния и перестановки handle, ошибка flush в статусе, отсутствующий участник, изменённая геометрия, очистка NVRAM, отключение.

`Raid0ConfigTests.cs` дополнительно проверяет общий wire-вектор, отказы `TryParse`/`Create`, разбор статуса, правила Device Path и идентичность встроенного FFS (GUID, тип, UI).

## Ручная настройка (без UI)

1. Получить полные UEFI Device Path выбранных дисков (например, в UEFI Shell: `dh -p DevicePath` или через инструмент, который умеет перечислять `BlockIo`/DevicePath; на стороне Windows прямого API для этого нет — это задача будущей страницы Hard Drive/утилиты).
2. Собрать конфигурацию через `Raid0Config.Create(flags, stripeBlocks, paths).ToBytes()` (в коде приложения) либо вручную по формату выше.
3. Записать `XV3Raid0` с атрибутами `NV|BS|RT` (7) через `SetFirmwareEnvironmentVariableEx`/`SetVariable` (нужны права администратора и `SeSystemEnvironmentPrivilege`) или через будущий UI; НЕ включать `Enabled`, пока не проверены пути и размер полосы.
4. Перезагрузиться, проверить `XV3Raid0Status` (`Raid0Status.TryParse`) и наличие виртуального диска в UEFI. Для отключения достаточно сбросить бит `Enabled` (или удалить переменную); данные на дисках не изменяются.
