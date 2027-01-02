# RAID0 из NVMe для Windows на X99: VROC, видимость из ОС, UEFI и Intel ME

Документ фиксирует исследование по вопросу «как сделать, чтобы Windows видела виртуальный
RAID0-диск из NVMe SSD» при действующих ограничениях:

- платформа LGA2011-3 / X99 (C610, Wellsburg), без VMD;
- собственный подписанный Windows-драйвер хранения **запрещён** (и не может быть получен без
  WDK, EV-сертификата и WHQL/attestation-подписи);
- уже есть UEFI DXE-драйвер `Raid0Dxe`, который создаёт виртуальный `BlockIo`-диск только на
  время UEFI (до `ExitBootServices`);
- критична скорость.

Ниже — разбор Intel VROC, типов UEFI-драйверов, всех найденных путей видимости диска в
Windows и интеграции в Intel ME. Практические выводы и матрица вариантов — в конце.

## 1. Краткий вывод

1. **Полностью программный аналог VROC на X99, загружающий Windows с NVMe RAID0 и не
   использующий самодельный Windows-драйвер, невозможен.** Для работы после
   `ExitBootServices` нужен драйвер хранения в ядре Windows, подписанный Microsoft или
   вендором. Наш UEFI-драйвер после передачи управления ядру исчезает вместе со всеми
   Boot Services.
2. **Готового подписанного Windows-драйвера, который бы собрал RAID0 из произвольных NVMe
   SSD на X99 и позволил с него загрузиться, нет.**
   - Intel RSTe NVMe RAID 4.5 для C610 умеет только **data volume** (не загрузочный) и только
     с Intel NVMe SSD (DC P3500/P3600/P3608/P3700).
   - Загрузочный Intel RST NVMe RAID требует платформы 100-й серии и новее (Z170+).
   - Intel VROC требует VMD в CPU (Xeon Scalable / Core X) либо Non-VMD-вариант, который
     тоже **data-only** и только для Intel NVMe.
3. **Единственный путь к загрузочному NVMe RAID0 на X99 без своего Windows-драйвера —
   аппаратный NVMe RAID-контроллер/HBA с собственным UEFI-драйвером и подписанным Windows-
   драйвером вендора** (HighPoint, Broadcom/LSI MegaRAID и аналоги). Это не программный
   аналог, но это работает, поддерживает загрузку, S3 и даёт максимальную скорость.
4. **Штатный программный RAID0, который Windows видит уже сейчас, — Storage Spaces
   (резидентность `Simple`, полоса).** Драйвер `spaceport.sys` входит в Windows и подписан
   Microsoft. Но штатный Storage Space **не используется как загрузочный том** (официальное
   ограничение Microsoft; исключение — Surface с фирменным UEFI-драйвером
   `MsHyperSpaceDriver`). Это реальный «программный аналог» для **диска данных**, а не для
   загрузки Windows.
5. **Исследовательская гипотеза для загрузки без своего Windows-драйвера:** написать
   собственный **UEFI DXE-драйвер**, который читает метаданные Storage Spaces и отдаёт
   `Simple`-пространство как `BlockIo` загрузчику Windows; после старта ядра пространство
   собирает штатный подписанный `spaceport.sys`. На Surface это делает Microsoft-драйвер
   `MsHyperSpaceDriver`; формат метаданных Storage Spaces уже разобран open-source
   проектами. Это небыстрый R&D с недоказанной загрузкой на не-Surface прошивках, но
   единственная теоретическая «программная» дорога к загрузке без своего Windows-драйвера.
6. **Интеграция в Intel ME невозможна.** ME/SPS на X99 (ME 9.1 / SPS 3.1) — отдельный
   ARC-процессор с подписанными Intel модулями; произвольный модуль туда не загрузить.
   Локального NVMe RAID-стека у ME нет; AMT-редирект (IDE-R/USB-R) — сетевое удалённое
   управление, не локальный RAID. ME можно только нейтрализовать/отключить, но не расширить.

## 2. Как работает Intel VROC

### 2.1 VROC с VMD (VMD NVMe RAID)

- **VMD (Intel Volume Management Device)** — интегрированный PCIe-эндпоинт/контроллер
  внутри корневого комплекса CPU (CPU PCIe root complex) с классом PCI «RAID controller».
  Он управляет группами (доменами) линий PCIe: один домен — до 16 линий PCIe, обычно до
  четырёх NVMe x4 на домен; доменов несколько (у Xeon Scalable — несколько CPU-доменов плюс
  домен PCH).
- NVMe SSD, подключённые к линиям CPU, попадают под VMD-контроллер. В обычном режиме ОС
  видит VMD как RAID-контроллер, а не отдельные SSD.
- **Pre-OS:** Intel VROC UEFI-драйверы и HII-интерфейс в BIOS создают/конфигурируют RAID-
  тома, публикуют их загрузчику и передают ОС. Именно наличие UEFI-части обеспечивает
  загрузку с RAID-тома.
- **Runtime:** подписанный Intel VROC Windows-драйвер управляет VMD-контроллером и
  RAID-движком, отдаёт Windows RAID-тома (и pass-through диски), поддерживает загрузку,
  TRIM/deallocate, surprise hot-plug, LED-индикацию, error management, OOB-управление.
  В документации VROC есть настройка «CPU Utilization», ограничивающая долю CPU для
  RAID-движка, то есть значительная часть RAID-логики выполняется не отдельным ASIC, а
  платформенным стеком (VMD + драйвер/прошивка).
- **Лицензирование:** функции RAID включаются ключом VROC (Standard: RAID 0/1/10; Premium:
  0/1/5/10; Intel-SSD-only ключ и т. п.). Без ключа/активации — pass-through. Поддержка
  сторонних NVMe зависит от ключа/платформы.
- **Платформы:** Xeon Scalable (Skylake-SP и новее), Core X (X299 и новее) и серверные
  платформы с VMD. **На X99/C610 VMD отсутствует.**

### 2.2 VROC Non-VMD (и его предшественник RSTe NVMe)

- **VROC Non-VMD NVMe RAID** — отдельный sub-product для CPU, **не содержащих VMD**:
  - только **data RAID** (не загрузочный);
  - **Pre-OS UEFI-драйвера нет** (он не нужен, так как загрузка с RAID-тома не
    поддерживается);
  - только **Intel NVMe SSD** (для актуальных версий: Optane 900P/DC P4800X и т. п.);
  - диски только в слотах, управляемых CPU; нельзя смешивать CPU- и PCH-слоты;
  - без hot-plug; до 8 Intel NVMe; установка требует хотя бы одного Intel NVMe.
- Его исторический аналог для X99 — **Intel RSTe NVMe RAID 4.5** (C610/C230/C240, Xeon
  E5 v3/v4). Intel-руководство прямо называет создаваемые тома «Data Volume»; в списке
  ограничений релиза — загрузка только pass-through NVMe, без загрузки с RAID-тома.
  Поддерживались только Intel NVMe SSD DC P3500/P3600/P3608/P3700.

### 2.3 Что из этого есть на X99

| Механизм | Есть на X99/C610? | Загрузка Windows | Произвольные NVMe | Подписанный Windows-драйвер |
| --- | --- | --- | --- | --- |
| Intel VROC VMD NVMe RAID | Нет (нет VMD в CPU) | — | — | — |
| Intel VROC Non-VMD NVMe RAID | Нет в матрице платформ; идеологически только Intel NVMe | Нет (data-only) | Нет (Intel NVMe) | Intel VROC |
| Intel RSTe NVMe RAID 4.5 (C610) | Да, при установленном пакете | **Нет** (data-only, pass-through boot) | **Нет** (Intel DC P3xxx) | Intel RSTe NVMe |
| Intel RST NVMe RAID (клиентский, 100-series+) | Нет (X99 не поддерживается) | Да (Z170+, RST 14.8+) | Да (проверено на Samsung и др.) | Intel RST |
| Intel RST/RSTe SATA RAID | Да | Да | Только SATA SSD/HDD | Intel RST/RSTe |

## 3. Виды UEFI-драйверов и почему `Raid0Dxe` не виден Windows

| Тип модуля | Когда работает | Что дает ОС после `ExitBootServices` | Может ли дать Windows виртуальный диск |
| --- | --- | --- | --- |
| PEI-модуль (PEIM) | SEC/PEI, до и во время инициализации памяти | Ничего: завершается до DXE | Нет |
| DXE-драйвер (UEFI Driver Model, Boot Services) | DXE и до `ExitBootServices` | Ничего: все его протоколы, handle, `BlockIo` уничтожаются спецификацией | Нет |
| DXE Runtime-драйвер | После `ExitBootServices` остаётся в runtime-памяти, доступны только Runtime Services (`GetVariable`, время, reset, capsule и т. п.) | Только runtime-сервисы | Нет: Windows не использует runtime-сервисы как блочное устройство |
| SMM-драйвер | В SMRAM по SMI, живёт всё время работы платформы | Ничего напрямую; общение только через SMI/аппаратный триггер | Нет без собственного Windows-драйвера или эмуляции реального PCI/MMIO/DMA-устройства |
| UEFI Application / загрузчик (`bootmgfw.efi`, GRUB, shell) | До `ExitBootServices` | Не является драйвером | Нет |
| Option ROM UEFI-драйвер PCI-устройства | DXE, до `ExitBootServices` | Только если это часть аппаратного устройства, у которого есть Windows-драйвер | Только вкупе с реальным устройством и его Windows-драйвером |
| ACPI-таблицы / SMBIOS / NVRAM | Формируются прошивкой, читаются ОС | Данные для PnP | Нет: нужен драйвер под описанное устройство и реальные ресурсы (MMIO, IRQ, DMA) |
| Windows kernel-драйвер (не UEFI) | После старта ядра | Основной стек хранения Windows | Да, но это ровно тот драйвер, который запрещён |

Ключевой момент: **`EFI_BLOCK_IO_PROTOCOL` — это Boot Services.** После
`ExitBootServices()` Windows строит собственную модель устройств из ACPI и PCI:
`stornvme.sys` обслуживает NVMe-контроллеры по PCI, `storahci.sys`/`iaStor*.sys` — SATA/
RAID-контроллеры, `spaceport.sys` — Storage Spaces, `disk.sys`/`partmgr.sys` — диски и
разделы. UEFI-протоколы в эту модель не входят. Поэтому `Raid0Dxe`:

- полезен **только до старта ядра**: UEFI shell, меню/загрузчик, установщик Linux, загрузка
  WIM/WinPE в память и т. п.;
- не виден установщику Windows как целевой диск и не виден ядру Windows;
- не участвует в Windows S3 (сон/пробуждение идёт через Windows-стек и его драйверы);
- даже Windows Boot Manager, способный прочитать файлы с такого диска до `ExitBootServices`,
  не поможет: как только `winload.efi` вызовет `ExitBootServices`, ядро не сможет открыть
  системный том без собственного драйвера этой раскладки (отказ `INACCESSIBLE_BOOT_DEVICE`).

## 4. Что нужно, чтобы Windows увидела RAID0-диск без нашего Windows-драйвера

Нужны одновременно три вещи:

1. **Устройство/интерфейс, который Windows умеет перечислять после загрузки ядра** (реальный
   PCI/ACPI-контроллер, Storage Space, USB-накопитель и т. п.), а не UEFI-протокол.
2. **Подписанный Windows-драйвер**, который умеет с этим устройством работать (встроенный
   Microsoft или вендорский).
3. **Механизм, который сохраняет работоспособность между `ExitBootServices` и загрузкой
   этого драйвера** (реальное железо, firmware/ME/SMM-эмуляция или диски, которые Windows
   собирает сам).

Чистый DXE-драйвер не удовлетворяет пунктам 1 и 3. Ниже переобраны все practically
доступные варианты.

### 4.1 Windows Storage Spaces `Simple` — штатный программный RAID0 для данных

- Storage Spaces — штатный менеджер виртуальных дисков Windows; резидентура `Simple`
  («простая») объединяет несколько физических дисков в один виртуальный диск с чередованием
  (фактически RAID0) и максимальной производительностью. Windows видит его как обычный
  диск; работает через встроенные подписанные компоненты (`spaceport.sys`, `storport.sys`,
  `disk.sys`).
- Создаётся без сторонних драйверов через PowerShell (`New-StoragePool`,
  `New-VirtualDisk -ResiliencySettingName Simple`) или «Панель управления → Диски и
  пространства хранения».
- Поддерживает SSD/TRIM, тонкое и фиксированное выделение, несколько колонок (дисков) с
  настраиваемым interleave; конкретные пределы зависят от редакции Windows и конфигурации.
- **Ограничение:** Microsoft для автономного Storage Spaces явно указывает: «You can't use
  a storage space to host the Windows operating system». То есть это **диск данных**, не
  загрузочный. Windows на нём не устанавливается и с него не загружается на обычной
  прошивке.
- Исключение — Surface Pro 2017 (1 ТБ): Microsoft поставляет в UEFI DXE-драйвер
  `MsHyperSpaceDriver` («Storage Spaces EFI Driver»), который до старта Windows показывает
  `Simple`-пространство загрузчику; дальше работает штатный Windows-стек Storage Spaces.
  Это подтверждает, что **OS-часть Storage Spaces способна обслуживать загрузочный Simple-
  том**, если прошивка умеет отдать его загрузчику. Но драйвер Surface закрыт, в свободной
  поставке отсутствует и для чужих плат не предназначен.

**Вывод:** для «чтобы Windows видела виртуальный RAID0-диск» без загрузки — это готовый,
быстрый и легальный путь без своего драйвера. Для загрузки Windows на X99 — нет.

### 4.2 Intel RSTe NVMe RAID (C610) — data-only и только Intel NVMe

- Подписанный Intel-драйвер + Intel RSTe NVMe GUI действительно умеют собрать RAID0 из
  Intel NVMe SSD на C610/X99 в Windows.
- Но, по руководству Intel, это **Data Volume**; загрузка с NVMe RAID-тома не
  поддерживается (pass-through boot). Поддержка произвольных NVMe (Samsung, WD и т. п.)
  отсутствует.
- Даже если добавить в BIOS модули RSTe NVMe, это не даст ни загрузки, ни работы с
  не-Intel SSD. Как универсальный «программный аналог VROC» не подходит.

### 4.3 Intel RST NVMe RAID на 100-series+ — не про X99

- На Z170/H170/B150 и новее Intel RST 14.8+ (с соответствующими UEFI-модулями и
  включённым RST-контролем PCIe-слотов) умеет **загрузочный** NVMe RAID0 из разных SSD,
  включая Samsung. В Windows используется подписанный Intel RST-драйвер.
- На X99/C610 эта возможность не поддерживается: другая платформа/чипсет, RST-режим
  SATA-контроллера и remapping PCIe не дают нужного NVMe RAID-стека. Обновление BIOS-модулей
  это не меняет.

### 4.4 Свой UEFI-драйвер Storage Spaces + штатный `spaceport.sys` — R&D-гипотеза

Идея: не писать Windows-драйвер вообще. Взять **штатный Storage Spaces Windows** (он
подписан Microsoft и умеет загружаться на Surface) и добавить в BIOS **свой UEFI DXE-
драйвер**, который до `ExitBootServices` читает метаданные пула Storage Spaces и
экспонирует `Simple`-пространство как `EFI_BLOCK_IO_PROTOCOL` (аналог
`MsHyperSpaceDriver`, но наш).

Цепочка:

1. Пользователь создаёт в Windows `StoragePool` из NVMe SSD и `VirtualDisk` с
   `ResiliencySettingName Simple`, `Fixed` (или `Thin`), фиксированными колонками и
   interleave; создаёт GPT/ESP/раздел Windows (можно через WinPE/клонирование образа).
2. В BIOS встраивается наш UEFI-драйвер. Он, как `Raid0Dxe`, — модуль прошивки, **не**
   Windows-драйвер; ограничение пользователя не нарушается.
3. Наш драйвер разбирает метаданные Storage Spaces (pool/space, колонки, interleave,
   смещения данных, размеры секторов), собирает логическое отображение «LBA пространства →
   (диск, LBA)» и публикует `BlockIo` + `DevicePath`.
4. Прошивка/загрузчик Windows видит ESP и системный раздел на этом `BlockIo`. `bootmgfw.efi`
   загружает `winload.efi` с `Simple`-пространства.
5. Ядро Windows инициализирует физические NVMe через `stornvme.sys`, `spaceport.sys`
   обнаруживает пул и собирает то же пространство; `disk.sys/partmgr` видят тот же том;
   Windows продолжает загрузку уже через штатный стек Storage Spaces. Наш UEFI-драйвер
   больше не участвует.
6. S3/резюм, TRIM, износ, очередь I/O, многопоточность — на стороне штатного Windows-
   драйвера Storage Spaces; производительность та же, что у обычного `Simple`-пространства.

Что уже известно:

- Формат Storage Spaces не документирован Microsoft, но существуют open-source реализации
  разбора: `woffko/ms-storage-spaces-linux-project` (Rust, чтение/запись пулов Windows 11
  layouts 28/29), `nvaert1986/linux-storage-spaces` (C, read-only; Windows Server 2016–2025,
  Windows 10 22H2, Windows 11 24H2), пакет `LTRData.DiscUtils.StorageSpaces` (.NET).
  Для Windows 10 22H2/Windows 11 формат описан и проверен на пулах, созданных Windows.
- `MsHyperSpaceDriver` из Surface UEFI уже пробовали внедрять в чужие прошивки и VM
  (WinRAID, SuperUser): работоспособного результата нет; драйвер закрыт, распространять
  его в составе продукта нельзя.

Риски и неизвестные:

- **Загрузка на не-Surface прошивке не доказана.** Неизвестно, требует ли Windows/загрузчик
  чего-то ещё, кроме стандартного `BlockIo` от UEFI-драйвера (специальных UEFI-протоколов,
  NVRAM-переменных, подписи драйвера и т. п.). Нужен эксперимент в OVMF/VM и на реальной
  плате.
- Нужно реализовать разбор метаданных Storage Spaces для нужной версии раскладки (Windows 10
  и 11 различаются), только `Simple`-пространства с фиксированными/тонкими колонками, GPT,
  512/4Kn секторы, защита от неполного пула; объём работы — отдельный крупный проект.
- `spaceport.sys` должен загружаться как boot-start и успеть собрать пространство до
  открытия системного тома. На Surface это работает; для обычного Windows это требует
  проверки (возможны скрытые условия).
- Установка Windows на такое пространство: WinPE должен видеть том (наш UEFI-драйвер должен
  загрузиться и в установочной среде — драйвер прошивки это обеспечит, если он в BIOS);
  но Setup должен уметь работать с Storage Space. Иначе — применять образ Windows (DISM) на
  пространство и настраивать загрузку отдельно.
- Юридический аспект: формат Storage Spaces может быть предметом патентов Microsoft;
  реализация clean-room по открытым описаниям — обычная практика интероперабельности, но
  перед поставкой стоит оценить риски.

**Вывод:** это единственный известный путь к **загрузочному программному RAID0 без своего
Windows-драйвера**. Но это исследовательский проект с вероятным объёмом работ «недели+»,
требующий VM/железа и без гарантии результата; делать его имеет смысл отдельной веткой
после PoC.

### 4.5 Аппаратный NVMe RAID-контроллер/HBA с подписанным драйвером вендора

- PCIe-карта с NVMe-портами (M.2/U.2) и собственным RAID-движком/прошивкой: например,
  семейства HighPoint SSD7xxx/SSD710x, Broadcom/LSI MegaRAID 94xx/95xx (Tri-Mode) и аналоги.
- Карта сама собирает RAID0 из NVMe и отдаёт Windows один виртуальный диск; её UEFI-драйвер
  (в Option ROM карты) обеспечивает загрузку, а подписанный Windows-драйвер вендора —
  работу в Windows, S3, TRIM и мониторинг.
- **Это не программный аналог VROC, а аппаратный путь**, но при запрете своего Windows-
  драйвера он даёт нужный результат: Windows видит виртуальный RAID0-диск и может с него
  загружаться.
- Требования к выбору: загрузка UEFI (не только legacy Option ROM), Windows 10/11 x64,
  поддержка RAID0 из NVMe (не только SATA), TRIM/Deallocate, S3, подписанный WHQL/attestation
  драйвер, наличие CPU-линий PCIe 3.0 x8/x16 под карту. На X99 выгоднее 40-линейный CPU
  (i7-5930K/5960X/69xx или Xeon E5-26xx v3/v4), иначе карта отнимет линии у GPU.
- Ограничение: PCIe 3.0 (максимум ~7,8 ГБ/с на x8, ~15,8 ГБ/с на x16 теоретически; реальная
  пропускная способность зависит от контроллера и SSD).

### 4.6 Почему не сработают остальные «экзотические» пути

- **SMM-эмуляция NVMe/AHCI-контроллера.** SMM не перехватывает произвольные MMIO/PCI
  config-обращения Windows; для общения с SMM нужен свой Windows-драйвер (запрещён).
  Эмулировать PCIe-контроллер с DMA/прерываниями из SMM на X99 нельзя.
- **UEFI Runtime-сервис как блочное устройство.** Windows не использует UEFI runtime как
  диск; к runtime-сервисам нет обращения из `stornvme`/`disk`.
- **ACPI NVDIMM/NFIT/RAM-диск.** Windows увидит регион памяти через `nvdimm.sys`, но
  запись в него не будет аппаратно попадать на NVMe RAID0; персистентности и RAID-логики
  без процессора/контроллера между ОС и SSD нет.
- **VHD/VHDX boot.** Загрузчик прочитает VHDX с нашего `BlockIo` до старта ядра, но ядро
  после `ExitBootServices` снова должно открыть файл VHDX через файловую систему на нашем
  виртуальном диске — без Windows-драйвера этого диска не будет. Не работает.
- **iSCSI/network boot.** Загрузка по сети требует NIC boot firmware/iBFT, отдельного
  iSCSI-таргета и сети; это не локальный NVMe RAID0, скорость и S3 хуже, и это не
  «программный аналог».
- **Сторонний подписанный виртуальный диск-драйвер (ImDisk и т. п.).** Не входит в Windows,
  обычно не boot-start и не поддерживает загрузку ОС; для загрузочного системного тома не
  подходит, для диска данных избыточен (есть штатный Storage Spaces).
- **Микропрограммная «имитация» Intel VMD/RST на X99.** VMD — аппаратный блок в CPU; на
  X99 его нет. Intel RST/RSTe Windows-драйверы проверяют платформу/PCI ID и работают с
  реальным SATA-контроллером; подсунуть им виртуальный NVMe-том без своего драйвера нельзя.

## 5. Интеграция в Intel ME: почему нет

- На X99 используется **Intel ME 9.1** (потребительские платы) либо **SPS 3.1** (серверные
  X99/C612-платы); в эталонных образах проекта встречаются ME 9.1.40.1000 и SPS 3.1.3.72.
  ME 9.x/SPS 3.x — ARC-процессор с ThreadX, отдельный от CPU, с собственной прошивкой в
  SPI-регионе ME.
- Прошивка ME состоит из разделов/модулей (FTPR, NFTP, MDMV и др.) с манифестами и
  RSA-подписями Intel. Загрузочный ROM ME проверяет подписи; произвольный модуль в ME не
  загрузить. В репозитории уже есть разбор и проверка этих подписей (IntelEngineFirmware/
  RegionVerifier), а обновление ME возможно только заменой Intel-подписанных code-разделов
  из официальных пакетов. Своей подписи Intel у нас нет.
- **У ME нет локального стека хранения NVMe и RAID.** NVMe в CPU-слотах висят на корневом
  комплексе CPU, а ME находится в PCH и не имеет документированного доступа к этим дискам
  как к блочным устройствам; RAID-движка и буферов для RAID0 у ME нет.
- **Intel AMT** (если он вообще есть и провижинен на конкретной плате) умеет только
  удалённую редирекцию носителей: IDE-R до AMT 11 и USB-R начиная с 11. Это виртуальный
  CD/диск, доставляемый по сети с консоли управления, а не локальный RAID из NVMe; для
  загрузки/работы требует AMT/vPro, сети и внешнего источника, медленный и не подходит для
  постоянного системного диска.
- «ME Cleaner»/HAP-бит может отключить часть ME, но не добавить в неё функциональность.
- **Вывод:** интеграция нашего RAID-стека в ME невозможна ни технически (подпись,
  архитектура, отсутствие доступа/стека), ни лицензионно; это тупик.

## 6. Скорость

| Вариант | Где выполняется RAID/IO | Потенциальная скорость | Пригодность |
| --- | --- | --- | --- |
| `Raid0Dxe` (наш UEFI DXE) | CPU, синхронные вызовы `ReadBlocks`/`WriteBlocks` по участникам, write-through + flush | До уровня UEFI: один запрос обрабатывается последовательно по срезам; нет очередей/параллельных I/O; годится для загрузчиков, не для Windows-рантайма | Только UEFI-этап |
| Storage Spaces `Simple` (Windows) | Ядро Windows, `spaceport.sys`/`storport`, чередование по колонкам, многопоточный I/O, TRIM | Хорошая: близко к сумме SSD на последовательных операциях, выше на параллельных; накладные расходы CPU умеренные; Xeon E5 v3 справляется | **Данные**, не загрузка |
| Intel RSTe NVMe 4.5 (X99) | Драйвер Intel в Windows, Intel NVMe | Высокая для поддерживаемых Intel DC SSD; ограничено списком SSD и data-only | Данные, только Intel NVMe |
| Intel RST/VROC NVMe (Z170+/VMD) | CPU/VMD + подписанный Intel-драйвер, RAID-движок | Близко к нативному NVMe, CPU-линии | Загрузка+данные, но не X99 |
| Аппаратный NVMe RAID HBA | RAID-контроллер на карте, PCIe 3.0 x8/x16 | Высокая, до ~7+ ГБ/с на x8; CPU почти не тратится; зависит от карты | Загрузка+данные |
| Программный Storage Spaces boot через наш UEFI-драйвер (R&D) | Pre-OS — наш UEFI-драйвер; после старта — штатный `spaceport.sys` | После старта — как Storage Spaces `Simple` | Загрузка+данные, не доказано |

Важно для X99: **M.2/PCIe-слоты, подключённые к PCH, делят DMI 2.0 x4 (~2 ГБ/с на все
устройства PCH)**. Для RAID0 из NVMe нужно ставить SSD в слоты, идущие от CPU (обычно
PCIe x16-слоты через переходники/бифуркацию), иначе два быстрых NVMe упрутся в DMI. У
40-линейных CPU (i7-5930K/5960X/69xx, Xeon E5-26xx v3/v4) линий достаточно; у 28-линейных
(i7-5820K/6800K) придётся делить линии с GPU. Аппаратный HBA занимает x8/x16 от CPU.

## 7. Итоговая матрица

| Цель | Можно без своего Windows-драйвера? | Решение |
| --- | --- | --- |
| Windows видит RAID0-диск из NVMe для **данных** | Да | Storage Spaces `Simple` (встроенный `spaceport.sys`), при желании — скрипт/мастер в приложении |
| Windows **загружается** с NVMe RAID0 на X99 | Да, только с аппаратным NVMe RAID HBA и подписанным драйвером вендора | Купить совместимый HBA; либо перейти на платформу с RST/VROC NVMe boot |
| Windows **загружается** с NVMe RAID0 на X99 чисто программно (свой UEFI + штатный Windows-драйвер) | Теоретически да, не подтверждено | R&D: свой UEFI-драйвер Storage Spaces `Simple` + `spaceport.sys`; PoC в VM |
| `Raid0Dxe` как загрузочный диск Windows | Нет | После `ExitBootServices` он исчезает; нужен Windows-драйвер (запрещён) |
| Интеграция в Intel ME | Нет | ME 9.1/SPS 3.1 подписана Intel, без локального NVMe RAID-стека |
| S3-сон Windows на RAID0 | Только если Windows-стек хранения видит этот RAID0 (Storage Spaces, Intel RST/RSTe, HBA) | `Raid0Dxe` в S3 Windows не участвует |

## 8. Что можно сделать в проекте дальше

1. **Если нужен загрузочный NVMe RAID0 на X99 с минимальными рисками:** остановиться на
   аппаратном HBA с подписанным драйвером; в приложении можно добавить справочную карточку
   на странице «Жёсткий диск» с требованиями к HBA и проверкой, что модули NVMe/RST в образе
   не конфликтуют.
2. **Если достаточно диска данных:** добавить в приложение/скрипты безопасное создание
   Storage Spaces `Simple` из выбранных NVMe (только пустые диски, отказ для системных/
   загрузочных, явное подтверждение, фиксированный interleave/колонки, NTFS/ReFS). Это
   готовый «Windows-видимый RAID0» на штатных подписанных драйверах, скорость хорошая.
3. **Если нужна именно программная загрузка:** отдельная R&D-ветка «UEFI Storage Spaces
   Simple reader»:
   - этап 0: в Windows 11/10 в VM создать `Simple` пул из 2 NVMe, снять дампы метаданных,
     проверить разбор по открытым описаниям;
   - этап 1: UEFI-приложение/DXE для OVMF, читающее метаданные и публикующее `BlockIo`;
     проверить, видит ли загрузчик Windows ESP и запускает `winload.efi`;
   - этап 2: проверка старта ядра и сборки пространства `spaceport.sys` в VM;
   - этап 3: только после успеха — интеграция в AMI-образ X99 и тест на железе.
   Критерий выхода из этапа 1–2: Windows реально загружается с `Simple`-пространства.
   Если этап 1–2 не проходит, направление закрывается без затрат на железо.
4. **Intel ME не трогать** — расширение невозможно.

## 9. Источники

- Intel VROC VMD NVMe RAID — ключевые функции (VMD в CPU root complex, UEFI-драйверы,
  загрузка, ключи, TRIM, CPU Utilization):
  <https://docs.graidtech.com/vroc/Technical_Product_Specifications/000101178_Key_Features_of_Intel_Virtual_RAID_on_CPU_Intel_VROC_VMD_NVMe_RAID_for_Windows>
- Intel VROC Non-VMD NVMe RAID — data-only, без pre-OS UEFI-драйвера, только Intel NVMe,
  до 8 дисков, без hot-plug:
  <https://docs.graidtech.com/vroc/Technical_Product_Specifications/000101198_Key_Features_of_Intel_Virtual_RAID_on_CPU_Intel_VROC_Non-VMD_NVMe_RAID_for_Windows>
- Intel VROC (обзор): <https://www.intel.com/content/www/us/en/software/virtual-raid-on-cpu-vroc.html>
- Intel RSTe NVMe for Windows User Guide (C610/C230/C240; Intel NVMe; «Data Volume»):
  <https://community.intel.com/uploads/short-url/19h0FJce9zTyblOBCa8pHTb2YjC.pdf>
- Intel RSTe NVMe 4.5.0.2123 release notes (ограничение «Booting from an NVMe RAID volume
  (Pass-Through only)», список Intel SSD DC P3500/P3600/P3608/P3700):
  <https://pci-db.com/driver/211982/intel-ssd-rste-nvme-raid-driver-4502123>
- Win-RAID: требования к загрузочному Intel NVMe RAID (100-series+, RST 14.8+; X99 не
  поддерживается): <https://winraid.level1techs.com/t/setting-up-nvme-raid-on-unsupported-hardware-possible/32582>
- Win-RAID: практика загрузочного RST NVMe RAID (Z170, Samsung и др.):
  <https://winraid.level1techs.com/t/no-nvme-pcie-raid-support-on-all-mainboards-how-can-i-mod-my-bios/35810>
- Microsoft Learn: Storage Spaces на автономном сервере — «You can't use a storage space to
  host the Windows operating system»:
  <https://learn.microsoft.com/en-us/windows-server/storage/storage-spaces/deploy-standalone-storage-spaces>
- Microsoft Learn: Basic and Dynamic Disks (динамические диски; boot/system — simple/mirror,
  не striped): <https://learn.microsoft.com/en-us/windows/win32/fileio/basic-and-dynamic-disks>
- Surface Pro 2017 и загрузка с Storage Spaces (Simple), `MsHyperSpaceDriver`:
  <https://www.thomasmaurer.ch/2017/10/boot-from-storage-spaces-virtual-disk-in-windows-10/>
  и <https://superuser.com/questions/1400960/is-it-possible-to-boot-windows-1809-system-from-storage-spaces/1402468>
- Win-RAID: попытки внедрить `MsHyperSpaceDriver` в чужие прошивки/VM не удались:
  <https://winraid.level1techs.com/t/windows-storage-spaces-mod/88693>
- Open-source разбор формата Storage Spaces:
  <https://github.com/woffko/ms-storage-spaces-linux-project>,
  <https://github.com/nvaert1986/linux-storage-spaces>,
  <https://www.nuget.org/packages/LTRData.DiscUtils.StorageSpaces>
- Intel X99 Chipset — ME firmware 9.1:
  <https://www.intel.com/content/www/us/en/products/sku/81761/intel-x99-chipset/specifications.html>
- Intel AMT Storage Redirection (IDE-R до AMT 11, USB-R с 11):
  <https://www.intel.com/content/www/us/en/docs/active-management-technology/developer-guide/2021/storage-redirection.html>
- Intel ME (архитектура, ARC до ME 11, EFFS, подписанные модули):
  <https://en.wikipedia.org/wiki/Intel_Management_Engine> и документация Intel CSME
  Security White Paper.
- UEFI Specification 2.11 (`ExitBootServices`, UEFI Driver Model):
  <https://uefi.org/specs/UEFI/2.11>
