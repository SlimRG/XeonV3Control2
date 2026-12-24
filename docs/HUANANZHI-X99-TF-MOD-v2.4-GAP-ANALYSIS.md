# Huananzhi X99-TF BIOS Mod v2.4 — гэп-анализ относительно XeonV3Control2

**Дата:** 16.12.2026
**Источник сравнения:** `C:\Users\BBCCA\Downloads\Huananzhi_X99_TF_BIOS_Mod_v2.4_Detailed.md` (151 523 байт, 140 пунктов каталога).
**Сравниваемое:** текущее состояние `D:\Experiments\XeonV3Control2` (`README.md`, `TODO.md`, `PLAN.md`, `UnlockHistory.md`, `docs/*.md`, `src/**`, `firmware/**`, `tools/**`, `scripts/**`).
**Метод:** три параллельных агента-инвентаризации (документация, Core/App-код, firmware/tools/скрипты) + собственная перепроверка спорных утверждений по коду + независимое ревью через ChatGPT Bridge (`chatgpt-webui`, новая чат-сессия, high effort, ZIP с каталогом и `README/TODO/PLAN`).
**Изменения кода:** нет. Документ исключительно аналитический; сборка и тесты не затрагивались (последнее известное состояние — `552/552` тестов, `dotnet build` без предупреждений).

---

## 1. Как читать статусы

| Статус | Значение |
|---|---|
| ✅ **Есть** | В XeonV3Control2 существует функциональный эквивалент: правит образ и/или выполняет действие на железе. Значение параметра может отличаться от каталога. |
| 🟡 **Частично** | Реализовано частично, только чтение/детект, поддерживается лишь на части платформ, либо механизм другой и эквивалентность не доказана. |
| 📋 **В TODO** | Явно зафиксировано как открытая задача в `TODO.md`. |
| ❌ **Нет** | Кода нет и в планах не зафиксировано. |
| ⛔ **Не применимо** | Правка чужой платы, NO-OP-поле, процесс выпуска или намеренно исключённая функция (безопасность). |

Сводка по 140 пунктам:

| Статус | Кол-во |
|---|---:|
| ✅ Есть | 30 |
| 🟡 Частично | 34 |
| 📋 В TODO | 2 |
| ❌ Нет | 55 |
| ⛔ Не применимо | 19 |
| **Всего** | **140** |

Независимое ревью Bridge дало близкую, но более «оптимистичную» разбивку (A=22 покрыто, B=22 частично, C=43 кандидата, D=46 исключить, E=7 процесс), потому что классифицировало «потенциально полезное для исследования» как кандидата, а не как существующую возможность. Расхождение — в трактовке классов C/D, не в фактах.

---

## 2. Что уже есть (сводно по подсистемам)

| Подсистема | Состояние в XeonV3Control2 | Ключевое доказательство |
|---|---|---|
| All-core Turbo unlock (MSR 0x1AD–0x1AF, selector бит 63) | Реализовано, per-socket | `firmware/TurboUnlockDxe/TurboUnlockDxe.c:112-136`; `UnlockHistory.md:62` |
| Clamp под потолок SKU | Реализовано (из текущего 0x620, 30x/12x) | `TODO.md, чек-лист п.6` |
| S3 Turbo (таблица AMI S3 + PEIM) | Реализовано частично | `firmware/TurboUnlockDxe/AmiCpuS3.h:330-333`; `firmware/TurboS3Pei/TurboS3Pei.c:124-305`; `TODO.md, чек-лист п.3, п.5, п.9` |
| Ring/Uncore lock MSR 0x620 (min=max, readback, S3) | Реализовано и проверено на железе | `firmware/TurboUnlockDxe/Undervolt.h:168-199`; `TODO.md, чек-лист п.3` |
| IA/Cache/SA undervolt (домены 0/1/2, mailbox 3) | Реализовано; SA — экспериментально | `src/XeonV3Control.Core/Features/TurboBoost/Undervolt/UndervoltProfile.cs:8-11`; `TODO.md, чек-лист п.2` |
| Bug FIVR (VCCIN setpoint) | Реализовано | `UndervoltProfile.cs:106-111`; `TODO.md, чек-лист п.7 и журнал «Bug FIVR после сна»` |
| FIVR Efficiency Management (OC Mailbox 0x15) | Пишется (`UvBugFivr` payload 1/2) | `TODO.md, чек-лист п.7` |
| C-state defaults (package limit, C3, C6) + RAPL numeric defaults | Реализовано для фиксированного списка промптов | `src/XeonV3Control.Core/Bios/Setup/AmiCStateDefaultsEditor.cs:21-53` |
| FIT / удаление CPU-патча | Реализовано (канонический repack) | `CpuPatchImageUpdater.cs:494-569,620-793`; `VALIDATION.md:66-70` |
| ReBAR (ReBarDxe 0.3 / NvStrapsReBar 0.4) | Установка/обновление/удаление | `ReBarCatalog.cs:11-24`; `ReBarImageUpdater.cs:16-70` |
| SmartFan NCT5532D + S3-восстановление | Реализовано | `SmartFanDxe.c:193-255`; `SmartFanImageUpdater.cs:14-151` |
| Secure Boot: удаление тестового PK, генерация своего, KEK/db 2011+2023 | Реализовано | `SecureBootImageUpdater.cs:300-379,596-683` |
| TPM / Intel ME | Отчёт + ремонт (pinned) + Stage-60 | `TpmFirmware.cs`, `TpmBiosRepair.cs`; `VALIDATION.md:72` |
| Прошивка BIOS-региона, backup, SHA-256, TOCTOU | Реализовано, fail-closed | `X99SpiFlasher.cs:35-95`; `SaveView.cs:115-135`; `README.md:80` |
| UEFI-драйверы: инвентарь + каталог замен (RST/RSTe) | Реализовано | `UefiDriverUpdate.cs`, `X99UefiDriverUpdate.cs` |
| SmartFan/beep/logo персонализация | Реализовано частично (BMP, тот же размер) | `Personalization.cs:36-125`; `StartupLogoImageUpdater.cs:55-74` |

---

## 3. Полная таблица: 140 пунктов каталога против XeonV3Control2

Колонки: **№** — номер в каталоге; **Пункт (значение в каталоге)**; **Кат.** — как позиционирует каталог; **Наш** — статус у нас; **Что есть / чего нет** — доказательство или причина отсутствия. Пути сокращены: `AmiCState…` = `src/XeonV3Control.Core/Bios/Setup/AmiCStateDefaultsEditor.cs`, `TUDxe.c` = `firmware/TurboUnlockDxe/TurboUnlockDxe.c`, `UV.h` = `firmware/TurboUnlockDxe/Undervolt.h`, `VB.h` = `firmware/TurboUnlockDxe/VoltageMailbox.h`, `S3.h` = `firmware/TurboUnlockDxe/AmiCpuS3.h`, `PEI.c` = `firmware/TurboS3Pei/TurboS3Pei.c`, `HP/Program.cs` = `tools/HardwareProbe/Program.cs`.

Таблица разбита на подразделы; каждый из 140 пунктов входит ровно в один:

| Подраздел | Пункты каталога |
|---|---|
| 3.1 Turbo, Ring, напряжения | 1–7, 14, 120, 121 |
| 3.2 RAPL и политика питания/производительности | 8–13, 15–20, 132 |
| 3.3 C-states | 21–26 |
| 3.4 Память | 28–45, 126, 127, 135 |
| 3.5 PCIe / PCH / USB / SATA | 46–60 |
| 3.6 ReBAR, Above 4G, CSM, загрузка | 61, 62, 78–80, 108–111, 136, 137 |
| 3.7 NVRAM / IFR / Setup | 63–75, 77, 140 |
| 3.8 Microcode / FIT | 27, 76 |
| 3.9 Secure Boot / TPM / ME / VT-x | 81–90, 138 |
| 3.10 Защитные инварианты | 91–99, 128–131, 133–134 |
| 3.11 Процесс, backup, аудит, NO-OP-поля | 100–107, 112–119, 122–125, 139 |

Проверка: 140 пунктов каталога, 140 строк таблицы, без дублей и пропусков; соответствие диапазонов в заголовках и в этом индексе фактическим строкам проверено скриптом.

### 3.1 Turbo, Ring, напряжения (1–7, 14, 120, 121)

| № | Пункт (значение) | Кат. | Наш | Что есть / чего нет |
|---:|---|---|---|---|
| 1 | All-Core Turbo Unlock (Enabled) | бинарная доработка | ✅ | `TUDxe.c:112-136` пишет 0x1AD–0x1AF по сокетам, selector бит 63, readback; `UnlockHistory.md:62` |
| 2 | S3 Turbo Unlock (Enabled) | бинарная доработка | 🟡 | `S3.h:330-333` (таблица AMI S3) + `PEI.c:124-305`; Ring, Core/Cache/SA и FIVR после сна подтверждены на обоих пакетах (16.12.2026), автоопределение layout 10/12 образов (`TODO.md, чек-лист п.3, п.5, п.9`) |
| 3 | IA Core Undervolt (−50 мВ) | OC-профиль | ✅ | Домен 0, −120…0 мВ (`UndervoltProfile.cs:10-11`); рантайм-поиск с откатом (`Hardware/UndervoltSearch.cs:68-203`) |
| 4 | CLR/Ring Undervolt (−40 мВ) | OC-профиль | ✅ | Домен 1 (Cache), −150…0 мВ (там же) |
| 5 | SA Undervolt (настраиваемый) | заявлено, детали не раскрыты | 🟡 | Домен 2 / mailbox 3 проверен на обоих пакетах после S3 (`TODO.md, чек-лист п.2`, 16.12.2026), но исключён из профиля и описания (`UNDERVOLT.md:7-10`; `UnlockHistory.md:173`) |
| 6 | Ring Frequency Lock (MSR 0x620) | OC-профиль | ✅ | `UV.h:168-199`: MIN=MAX, readback, сохранение старших бит; после S3 `0x1E1E` на обоих пакетах (`TODO.md, чек-лист п.3`) |
| 7 | Automatic Ring Clamp (Enabled) | бинарная доработка | ✅ | `TODO.md, чек-лист п.6`: clamp из текущего `MSR 0x620`, потолок 30x, минимум 12x |
| 14 | FIVR Efficiency Management (Disabled) | OC-профиль | 🟡 | OC Mailbox 0x15 уже пишется `UvBugFivr` payload 1 (bit0 = FIVR faults/OVP/OCP, `TODO.md, чек-лист п.7`); отдельного UI-переключателя нет |
| 120 | CLR Min Ratio (игнорируется при Ring Lock) | NO-OP | ✅ | Совпадает: при lock задаётся MIN=MAX (`UV.h:168-178`) |
| 121 | CPU VCCIN Voltage Level (NO-OP) | NO-OP | ✅ | У нас VCCIN задаётся другим механизмом — Bug FIVR/SVID setpoint 1.600–2.100 В (`UndervoltProfile.cs:106-111`) |

### 3.2 RAPL и политика питания/производительности (8–13, 15–20, 132)

| № | Пункт (значение) | Кат. | Наш | Что есть / чего нет |
|---:|---|---|---|---|
| 8 | PERF_P_LIMIT_EN (Disabled) | OC-профиль | ❌ | MSR 0x1FC в прошивке не программируется (grep по `firmware/` — 0 совпадений). Косвенно правим «Turbo Pwr Limit Lock=Disable», «Long Pwr Limit Ovrd=Enable», «Short Dur Pwr Limit En=Enable» (`AmiCState…:26-28`) |
| 9 | Energy Efficient Turbo (Disabled) | OC-профиль | ❌ | бит 19 `0x1FC` не трогаем |
| 10 | Workload Configuration (I/O Sensitive) | OC-профиль | ❌ | `0xA01[2:0]` не программируется |
| 11 | Energy Performance BIAS / ALT_EPB (Performance) | OC-профиль | ❌ | `0xA01[6:3]` / `0x1B0` не пишутся и не читаются |
| 12 | Power/Performance Switch (Disabled) | OC-профиль | ❌ | `0x1FC` бит 24 |
| 13 | Package C-State Latency Negotiation (Disabled) | OC-профиль | ❌ | `0x1FC` бит 30 |
| 15 | PL1 (200 Вт) | общий профиль | 🟡 | NVAR-дефолт «Long Dur Pwr Limit»=255 (`AmiCState…:49`); boot-time 200/250 Вт подтверждён на двух пакетах (`TODO.md, журнал «PL1/PL2 после сна»`), после S3 — только пакет 0. Соответствие raw→Вт не доказано |
| 16 | PL2 (250 Вт) | общий профиль | 🟡 | «Short Dur Pwr Limit»=32767 (максимум, `AmiCState…:51`); см. п.15. Прямой записи `MSR 0x610` в продукте нет — только чтение (`HP/Program.cs:193-211`) |
| 17 | Tau (56 с) | общий профиль | 🟡 | «Long Dur Time Window»=56 (`AmiCState…:50`); кодировка времени IFR не доказана |
| 18 | IccMax (1280, кодировка BIOS) | общий профиль | ❌ | поля нет в управляемом списке; `0x610` не пишется |
| 19 | Package Clamp Limit 1 (0) | общий профиль | 🟡 | пишется «Bewtee P1/P0» (`AmiCState…:29`) — иное значение/семантика, чем «0» в каталоге |
| 20 | Package Clamp Limit 2 (0) | общий профиль | 🟡 | то же, `AmiCState…:30` |
| 132 | Current Config (Disable) | рекомендация | 🟡 | PP0 current-политику не трогаем; инвариант сохраняется самим бездействием |

### 3.3 C-states (21–26)

| № | Пункт (значение) | Кат. | Наш | Что есть / чего нет |
|---:|---|---|---|---|
| 21 | Package C-State Limit (C0/C1) | OC-профиль | ✅ | Возможность есть; пишется «C2 state» (`AmiCState…:23`) — иное значение, тот же механизм |
| 22 | CPU C3 (Disabled) | OC-профиль | ✅ | «CPU C3 report»=Enable (`AmiCState…:24`) — иное значение каталога |
| 23 | CPU C6 (Disabled) | OC-профиль | ✅ | «CPU C6 report»=Disable (`AmiCState…:25`) — совпадает |
| 24 | CPU C1E (Disabled) | OC-профиль | ❌ | C1E отсутствует в управляемом списке (`AmiCState…:21-31`) |
| 25 | ACPI T-States (не подтверждено) | не подтверждено | ❌ | нет; в каталоге тоже не подтверждено |
| 26 | Power Technology (Custom) | общий профиль | ❌ | Пресет `Power Technology` не редактируется; связанный сброс `PwrMgtCustConfig` (п.77) у нас не воспроизводится |

### 3.4 Память (28–45, 126, 127, 135)

| № | Пункт (значение) | Кат. | Наш | Что есть / чего нет |
|---:|---|---|---|---|
| 28 | DRAM VR Static Phase Shedding (Disabled) | OC-профиль | ❌ | управление VR DDR4 не реализовано |
| 29 | MC0 PKGC Clock Gating (Disabled) | OC-профиль | ❌ | CSR_SAPMCTL не трогаем |
| 30 | MC1 PKGC Clock Gating (Disabled) | OC-профиль | ❌ | то же |
| 31 | Cluster-on-Die (Disabled) | OC-профиль | ❌ | топологию NUMA не меняем; без проверки SRAT/SLIT опасно |
| 32 | Early Snoop (Enabled) | OC-профиль | ❌ | snoop-режим не настраивается |
| 33 | DRAM Page Policy (Open Page) | OC-профиль | ❌ | политика MRC не редактируется |
| 34 | Turnaround Optimization (Enabled) | OC-профиль | ❌ | то же |
| 35 | CKE Power Management (Disabled) | OC-профиль | ❌ | то же |
| 36 | Opportunistic Self Refresh (Disabled) | OC-профиль | ❌ | то же |
| 37 | MDLL Off (Disabled) | OC-профиль | ❌ | то же |
| 38 | Memory Throttling (Disabled) | OC-профиль | ⛔ | отключение тепловой защиты памяти противоречит инвариантам (`TURBO-PERFORMANCE-PLAN.md:14`) |
| 39 | Patrol Scrub (Disabled) | OC-профиль | ⛔ | отключение scrub ухудшает целостность данных; не реализуем |
| 40 | Demand Scrub (Enabled) | общий профиль | ❌ | ECC-политику не трогаем |
| 41 | Memory Test (Disabled) | OC-профиль | ❌ | POST-тест памяти не отключаем |
| 42 | Memory Timings & Voltage Override (меню открыто) | открытое поле | ❌ | IFR-меню не разблокируются: `AmiHii` используется только для трёх C-state вопросов (`AmiCState…:61-71`) |
| 43 | Command Timing (1N/2N) | открытое поле | ❌ | тайминги DRAM не редактируются |
| 44 | Refresh Rate / tREFI | открытое поле | ❌ | то же |
| 45 | Memory Frequency (Auto) | общий профиль | ❌ | частота/делители не задаются |
| 126 | Memory Voltage (фиксировано 1,20 В) | NO-OP | ⛔ | управление напряжением DRAM намеренно вне области |
| 127 | DDR4 выше 2133 МТ/с для v3 | не реализовано | ⛔ | вне области продукта (`TURBO-PERFORMANCE-PLAN.md:15`) |
| 135 | DIMM Manual Profile (Micron) | открытое поле | ❌ | ручных профилей DIMM нет |

### 3.5 PCIe / PCH / USB / SATA (46–60)

| № | Пункт (значение) | Кат. | Наш | Что есть / чего нет |
|---:|---|---|---|---|
| 46 | APIC Physical Mode (FADT бит 19) | OC-профиль | ❌ | ACPI-таблицы не правятся |
| 47 | PCIe MRRS (2048 байт) | OC-профиль | ❌ | PCIe device control не настраивается |
| 48 | PCIe Relaxed Ordering (рекомендация) | рекомендация | ❌ | то же |
| 49 | PCIe Extended Tag (рекомендация) | рекомендация | ❌ | то же |
| 50 | PCH PCIe Clock Gating (Disabled) | OC-профиль | ❌ | PCH-политики не редактируются |
| 51 | DMI ASPM (не подтверждено) | не подтверждено | ❌ | нет |
| 52 | PCIe ASPM (не подтверждено) | не подтверждено | ❌ | нет |
| 53 | SATA AHCI ALPM (Disabled) | OC-профиль | ❌ | SATA-политики не меняются (кроме замены RST/RSTe OpROM) |
| 54 | sSATA AHCI ALPM (Disabled) | OC-профиль | ❌ | то же |
| 55 | SATA/sSATA LPM (Disabled) | OC-профиль | ❌ | то же |
| 56 | xHCI Mode (Smart Auto) | OC-профиль | ❌ | USB-политики не трогаем |
| 57 | USB Trunk Clock Gating (Disabled) | OC-профиль | ❌ | то же |
| 58 | USB Precondition (Enabled) | OC-профиль | ❌ | то же |
| 59 | Port 60/64 Emulation (Disabled) | OC-профиль | ❌ | KbcEmul не настраивается (наш beeper-патч — другая функция, `Personalization.cs:36-125`) |
| 60 | xHCI Idle L1 (не подтверждено) | не подтверждено | ❌ | нет |

### 3.6 ReBAR / Above 4G / CSM / загрузка (61, 62, 78–80, 108–111, 136, 137)

| № | Пункт (значение) | Кат. | Наш | Что есть / чего нет |
|---:|---|---|---|---|
| 61 | Above 4G Decoding (Enabled) | сборка/возможность | 🟡 | только детект имён опций (`UefiDriverInspection.cs:1389`); значения из NVRAM не читаются и не пишутся (`PLAN.md:40`) |
| 62 | Resizable BAR (ReBarDxe) | сборка/возможность | 🟡 | Установка/обновление/удаление модуля (`ReBarImageUpdater.cs:16-70`); «установлено ≠ работает», работа после S3 не проверяется (`PLAN.md:34-35`) |
| 78 | CsmDxe / CSM при Secure Boot | бинарная доработка | ❌ | CSM по образу не проверяется (`PLAN.md:34`) |
| 79 | PCH Thermal (не подтверждено) | не подтверждено | ❌ | thermal-политику не меняем |
| 80 | Boot Timeout (3 с) | общий профиль | ❌ | Setup-значение не редактируется |
| 108 | Enable_ReBAR_Windows.bat | процесс | 🟡 | Windows-скриптов нет: ReBAR управляется установкой модуля в образ |
| 109 | Enable_ReBAR_Windows.ps1 | процесс | 🟡 | то же; состояние BAR в ОС вне области (`ReBarView.cs:45`) |
| 110 | FirmwareType Detection | процесс | ✅ | Прошивка требует UEFI-boot-профиль (`FirmwareBootCompatibilityForFlash`, `Validate-Static.py:91-95`) |
| 111 | ReBarState DataSize (1 байт) | процесс | 🟡 | Контракт переменной ReBarState не управляется — только FFS модуля |
| 136 | Fast Boot (Disabled) | рекомендация | ⛔ | рекомендация каталога, к продукту не относится |
| 137 | ReBAR S3 Handling (через драйвер GPU) | ограничение | 🟡 | Та же оговорка: восстановление после S3 не проверяется (`PLAN.md:35`) |

### 3.7 NVRAM / IFR / Setup / компоненты платы (63–75, 77, 140)

| № | Пункт (значение) | Кат. | Наш | Что есть / чего нет |
|---:|---|---|---|---|
| 63 | NvramDxe Setup Size Fix | бинарная доработка | ⛔ | `TODO.md, журнал «NvramDxe/NvramSmm»`: чужая правка `0x70→0x72` к нашим бинарникам не применима; наша проверка сравнивает размер с `0x17EC` (совпадает с HII), дефекта нет |
| 64 | NvramSmm Setup Size Fix | бинарная доработка | ⛔ | то же |
| 65 | NalexOverclock V4.2 (DXE) | бинарная доработка | ⛔ | чужой DXE не переносим; эквивалент — собственный `TurboUnlockDxe` (ratio/voltage/ring) |
| 66 | NalexOverclockPei | заявлено | ⛔ | частичный эквивалент — собственный `PEI.c:124-305` (FIVR после S3) |
| 67 | SmartFan V3 (порог T5) | бинарная доработка | ✅ | Собственный `SmartFanDxe` для NCT5532D, кривые и установка/удаление (`SmartFanImageUpdater.cs:14-151`); порог реализован иначе |
| 68 | SmartFan S3 Fix | бинарная доработка | ✅ | `SmartFanDxe.c:193-255` (save-state script + ReadyToBoot callback) |
| 69 | StdDefaults GUID (исправлен) | бинарная доработка | 🟡 | Правим `StdDefaults` и AMI-defaults GUID `4599d26f…` (`AmiCState…:19,337-348`), но только для известных переменных; общего «фикса GUID» нет |
| 70 | FV00/FV01 (синхронизированы) | бинарная доработка | 🟡 | Обновляются активная запись и вложенный `StdDefaults` (`AmiCState…:84-90,348-357`); банки FV00/FV01 как таковые не синхронизируются |
| 71 | Clear CMOS Recovery (Safe Stock) | бинарная доработка | ⛔ | CMOS не трогаем (`VALIDATION.md:11`); безопасность обеспечивается fail-closed валидацией образа |
| 72 | NVAR Cleanup (выполнено) | бинарная доработка | ❌ | NVAR только читается и точечно правится; очистки машинно-зависимых переменных нет |
| 73 | Platform IFR (14 патчей) | бинарная доработка | ❌ | Общего анхандинга меню нет, только 3 C-state вопроса |
| 74 | Setup IFR (2 патча) | бинарная доработка | ❌ | то же |
| 75 | AMITSESetupData (25 подменю) | бинарная доработка | ❌ | AMITSE-страницы не редактируются |
| 77 | PwrMgtCustConfig (исправлен сброс) | бинарная доработка | ❌ | Ручные параметры питания не удерживаются нашим кодом — у нас нет записи этой политики вообще |
| 140 | Live F10 Configuration | бинарная доработка | ✅ | `TODO.md, чек-лист п.4` — live-настройка оффсетов из BIOS Setup проверена на железе 16.12.2026 (Setup-поле → S3-таблица; в режиме `UvImage` приоритет у профиля образа) |

### 3.8 Microcode / FIT (27, 76)

| № | Пункт (значение) | Кат. | Наш | Что есть / чего нет |
|---:|---|---|---|---|
| 27 | Xeon v4 Compatibility (пропуск Unlock) | заявлено | 🟡 | Прошивка принимает только `TARGET_SIGNATURE 0x306F2` (`VB.h:85`; `TurboCheckDxe.c:25`), на v4 просто не применяется (fail-closed), но отдельного детекта/сообщения «v4 — пропуск» нет |
| 76 | Firmware Interface Table (исправлена) | бинарная доработка | ✅ | Канонический repack FIT при удалении CPU-патча (`CpuPatchImageUpdater.cs:494-569,620-793`; `VALIDATION.md:66-70`) |

### 3.9 Secure Boot / TPM / ME / VT-x (81–90, 138)

| № | Пункт (значение) | Кат. | Наш | Что есть / чего нет |
|---:|---|---|---|---|
| 81 | PKfail / CVE-2024-8105 | бинарная доработка | ✅ | Удаление тестового/MS2011 PK из AMI `PlatformKey` (`SecureBootImageUpdater.cs:300-379`; `VALIDATION.md:24-34`) |
| 82 | Community Platform Key (RSA-2048) | бинарная доработка | ✅ | Генерация и установка самоподписанного PK при пустом (`SecureBootImageUpdater.cs:596-683`) |
| 83 | Private Platform Key (уничтожен) | заявление автора | ⛔ | Утверждение о чужой сборке, проверить нельзя |
| 84 | Microsoft KEK 2011 + 2023 | бинарная доработка | ✅ | KEK пишется (`SecureBootImageUpdater.cs:59-60,165-177`) |
| 85 | Secure Boot db 2011 + 2023 | бинарная доработка | ✅ | db пишется (там же) |
| 86 | Secure Boot dbx (март 2026) | бинарная доработка | ❌ | dbx не поддерживается: обрабатываются только PK/KEK/db (`SecureBootImageUpdater.cs:43`) |
| 87 | dbtDefault (дубликат удалён) | бинарная доработка | ❌ | dbt не обрабатывается |
| 88 | AMI AuthVar ExtHeaders (43 байта) | бинарная доработка | 🟡 | Проверяется структурный размер заголовка FFS (`SecureBootImageUpdater.cs:167-168`), конкретный ext-header фикс не реализован |
| 89 | TPM 2.0 (отдельная сборка) | сборка | ✅ | Отчёт `TpmFirmware.cs`, ремонт FFS `TpmBiosRepair.cs`, Stage-60 route (`VALIDATION.md:72`) |
| 90 | Intel VT-x (восстановлено) | бинарная доработка | ❌ | VT-x не детектируется и не правится |
| 138 | Intel ME 9.1.37.1002 | сборка | 🟡 | Версия ME не обновляется; ремонт региона из pinned доноров (`README.md:31`; `TpmBiosRepairEngineProfiles.cs:19`) |

### 3.10 Защитные инварианты (91–99, 128–131, 133–134)

| № | Пункт (значение) | Кат. | Наш | Что есть / чего нет |
|---:|---|---|---|---|
| 91 | MSR Lock Control (Enabled) | инвариант | 🟡 | Feature Control не ослабляется, но OC_LOCK намеренно ставится (`TUDxe.c:296-301`), а PEIM временно снимает его на resume (`PEI.c:186`) |
| 92 | FIVR OVP (Enabled) | инвариант | 📋 | `TODO.md, чек-лист п.8` — гарантии «OVP=ON» нет |
| 93 | FIVR OCP (Enabled) | инвариант | 📋 | `TODO.md, чек-лист п.8` — то же |
| 94 | Bi-directional PROCHOT | инвариант | 🟡 | Термозащита не отключается (`TURBO-PERFORMANCE-PLAN.md:14`); политику PROCHOT не читаем |
| 95 | xHCI HSX116 Workaround (Enabled) | инвариант | 🟡 | Не трогаем — сохраняется как есть |
| 96 | Fast Break on Snoop (Enabled) | инвариант | 🟡 | не трогаем |
| 97 | Fast Break on Interrupt (Enabled) | инвариант | 🟡 | не трогаем |
| 98 | SPI/DMA Guards (сохранены) | инвариант | ✅ | `SMM_BWP`/`BIOS_CNTL` проверяются, стирание останавливается (`UnlockHistory.md:96-102`; `README.md:80`) |
| 99 | SATA/sSATA Controllers (Enabled) | инвариант | 🟡 | не трогаем (кроме каталогизированной замены RST/RSTe) |
| 128 | Uncore Frequency Scaling (Enabled) | инвариант | 🟡 | UFS-политику не меняем; Ring задаётся через 0x620 отдельно |
| 129 | OS EPB (политика зафиксирована) | инвариант | 🟡 | не трогаем |
| 130 | x2APIC (штатное поле) | инвариант | 🟡 | не трогаем |
| 131 | BDX P-State Policy (штатное) | инвариант | 🟡 | не трогаем |
| 133 | Energy Performance Tuning (ОС) | рекомендация | 🟡 | не трогаем |
| 134 | All Cores (все активны) | общий профиль | 🟡 | Число ядер не меняем; используется только для построения таблицы множителей (`TUDxe.c:112-136`) |

### 3.11 Процесс выпуска, backup, аудит, NO-OP-поля (100–107, 112–119, 122–125, 139)

| № | Пункт (значение) | Кат. | Наш | Что есть / чего нет |
|---:|---|---|---|---|
| 100 | flash.bat (обновлён) | процесс | ✅ | Эквивалент — верифицированная прошивка BIOS-региона в продукте (`X99SpiFlasher.cs:35-95`; `HP/Program.cs:52`) |
| 101 | SMBIOS Compatibility Check | процесс | ✅ | Эквивалент — гейт по структуре прошивки (Grantley/Wellsburg/C610/C99), без сравнения строк вендора (`Validate-Static.py:98-106`) |
| 102 | BitLocker Check | процесс | ❌ | Проверки BitLocker в продукте нет (grep: 0 совпадений) |
| 103 | BIOS Region Backup (8 МБ) | процесс | ✅ | Дамп региона с двумя чтениями и SHA-256 (`README.md:8,13`; `HP/Program.cs:87-95`) |
| 104 | Full SPI Backup (16 МБ) | процесс | ✅ | full-SPI-first, размер из Descriptor (`README.md:8`) |
| 105 | SHA256SUMS | процесс | ✅ | `Sha256Identity.cs`, `BinaryIntegrityManifest.cs`; SHA-256 в манифестах драйверов |
| 106 | TOCTOU Verification | процесс | ✅ | Повторная проверка точных байтов перед записью (`SaveView.cs:115-135`), `ReadVerifiedBytesAsync` |
| 107 | FPT Relative Paths (исправлено) | процесс | ⛔ | FPT не используется |
| 112 | Argument Validation (усилена) | процесс | ✅ | Типизированный разбор аргументов (`HP/Program.cs:18-60`), shell-проброса нет |
| 113 | UTF-8/CRLF (исправлено) | процесс | ✅ | UTF-8 без BOM (`AppLog.cs:13`), UTF-8 stdout в релизе (`Build-Release.ps1:11`) |
| 114 | Capstone Audit | процесс | ❌ | Дизассемблерного аудита бинарных правок нет |
| 115 | IFR Audit | процесс | 🟡 | `AmiHii` разбирает HII-формы, но только для C-state редактора; полного аудитора нет |
| 116 | OpenSSL CMS Audit | процесс | 🟡 | Криптопроверка сертификатов есть (`SecureBoot.cs`), CMS-парсера нет |
| 117 | NVRAM/FV/FIT Audit | процесс | ✅ | Парсеры и валидация NVAR/FV/FIT (`AmiLzmaFfsEditor.cs`, `UefiFfsFileParser.cs`, `FirmwareSpecification.cs:88-97`) |
| 118 | UEFITool NE Audit | процесс | ⛔ | Внешний инструмент; у нас свой парсер |
| 119 | ZIP Parity | процесс | ⛔ | Процесс выпуска, не функция продукта |
| 122 | VccIo Voltage Control (NO-OP) | NO-OP | ⛔ | у автора NO-OP, у нас нет |
| 123 | VCCU Voltage Offset (NO-OP) | NO-OP | ⛔ | NO-OP |
| 124 | AVX2 Negative Offset (NO-OP) | NO-OP | ⛔ | NO-OP |
| 125 | Energy Efficient P-State (NO-OP) | NO-OP | ⛔ | NO-OP |
| 139 | Матрица сборок (2×3) | сборка | ⛔ | Другая модель поставки: один exe + варианты образа, а не 6 сборок |

---

## 4. Чего действительно нет и что стоит добавить (приоритеты)

Ранжирование сведено из моего анализа и независимого ревью Bridge; критерии — корректность на 2S–4S, безопасность, переносимость, затем потенциальная производительность.

| # | Пробел (пункты каталога) | Почему важно | Как проверить | Статус |
|---:|---|---|---|---|
| 1 | **Гарантия FIVR OVP/OCP = ON** (92, 93) | Электрическая безопасность важнее любого разгона | Читать состояние защит на каждом пакете до/после загрузки и после S3, плюс WHEA-контроль | `TODO.md, чек-лист п.8` |
| 2 | **Per-package RAPL после S3** (15–20) | Реальный дефект: пакет 1 откатывается к 145/174 Вт | Сравнить полное состояние `0x610`/`0x606` на всех пакетах после нескольких циклов S3 | `TODO.md, журнал «PL1/PL2 после сна»` |
| 3 | **Per-package FIVR/SA после S3 + длительный стресс** (5, 66) | FIVR/SA восстановлены на обоих пакетах 16.12.2026; SA вне профиля, длительного стресса нет | Readback по доменам на всех пакетах, WHEA + длительный стресс | `TODO.md, чек-лист п.2 и п.5` |
| 4 | **Переносимость S3 на весь датасет** (2, 66, 68) | 3 layout + автоопределение, 10/12 образов | Offline-цикл подготовка→установка→удаление на 343+ образах, затем железо | `TODO.md, чек-лист п.9 и журнал «Расширить на весь датасет»` |
| 5 | **Live-настройка из BIOS Setup (F10)** (140, 77) | Сделано 16.12.2026 (чек-лист п.4); остаётся проверка после холодной загрузки и повторных S3 | Setup-поле → F10 → сравнить домены и S3-таблицу | `TODO.md, чек-лист п.4` |
| 6 | **Расширение редактора RAPL за фиксированный список** (18–20) | IccMax и clamps сейчас не управляются; значения каталога не переносимы, но поля нужны | Найти потребителя поля в IFR/HII, затем confirm по `0x610` | нет |
| 7 | **Generic IFR/HII/NVAR-редактор и аудит** (73–75, 115) | Основа для переносимого редактирования Setup без чужих патчей | Валидировать FormSet/VarStore/QuestionId/FormId, сверить с AMITSESetupData | нет |
| 8 | **NUMA/COD/Early Snoop, сначала только чтение** (31, 32) | Для 2S–4S даёт заметный эффект на remote-latency | Матрица local/remote bandwidth+latency, SRAT/SLIT до и после | нет |
| 9 | **Above 4G / CSM: чтение и запись значений** (61, 78) | Сейчас только имена опций; ReBAR без Above 4G бесполезен | Прочитать NVRAM-значение опции и подтвердить фактическое MMIO-распределение | `PLAN.md:40` |
| 10 | **BitLocker-preflight перед прошивкой** (102) | Дешёвая защита от recovery-key инцидентов | Тесты: шифрованный / нешифрованный / неизвестный статус | нет |
| — | dbx/dbt (86, 87), ReBAR S3 (137), тайминги памяти (42–45, 135) | Полезно, но требует отдельной проработки и данных | — | нет |

Отдельно: **не стоит** догонять каталог по пунктам 46–60 (PCIe/PCH/USB/SATA-политики), 28–41 (память/scrub) и 122–127 (NO-OP-поля). Это либо чужие значения для чужой платы, либо отключение защит, либо поля без исполняемого потребителя.

---

## 5. Что нельзя переносить (safety)

1. **63–64 (NvramDxe/NvramSmm `0x70→0x72`)** — `TODO.md, журнал «NvramDxe/NvramSmm»` прямо фиксирует: наши бинарники другие, по тем же RVA лежат иные байты, дефект не воспроизводится.
2. **65–66 (NalexOverclock DXE/PEI)** — чужой компонент с собственной политикой Turbo/voltage; дублирование владения CPU-конфигурацией ломает наши инварианты и порядок EndOfDxe/ReadyToBoot.
3. **38–41, 91–99, 128–132** — отключение memory throttling/scrub, ослабление locks, «оптимизация» инвариантов. Наш продукт обязан сохранять thermal/electrical/memory-integrity защиты (`TURBO-PERFORMANCE-PLAN.md:14`).
4. **71 (Clear CMOS Recovery) и любые CMOS-операции** — прямой запрет в `VALIDATION.md:11`; безопасность достигается fail-closed валидацией, а не defaults.
5. **69–75, 87–88 (NVRAM/IFR/AuthVar-структуры)** — нельзя переносить банки, GUID, оффсеты и структуры аутентифицированных переменных без платформенной проверки.
6. **82–86, 138 (trust material, ME)** — нельзя копировать чужие ключи и подменять серверный SPS клиентским ME.
7. **Значения 15–20, 121** — 200/250 Вт и IccMax автора относятся к его VRM и его SKU; универсальными дефолтами быть не могут.

Незыблемые инварианты проекта, которые новый функционал не должен нарушать: fail-closed при неизвестном layout, транзакционная правка образа, авторизация записи только BIOS-региона, сохранение оригинального образа и микрокодов.

---

## 6. Утверждения каталога, требующие независимой проверки

| Пункты | Что не доказано |
|---|---|
| 5, 14, 65, 66 | Точное поведение Nalex для SA/FIVR/PEI не раскрыто |
| 8, 12, 18 | Семантика регистров, физические единицы и выигрыш не установлены |
| 42, 126 | Наличие поля напряжения в IFR не доказывает реальную регулировку |
| 63, 64 | Происхождение и необходимость правки Setup 112→114 байт не объяснены |
| 67, 68 | Эквивалентность Nalex SmartFan и нашего `SmartFanDxe` не доказана |
| 83 | Уничтожение приватного ключа по публичному сертификату не проверяется |
| 86 | «dbx март 2026» не доказывает актуальность и полноту |
| 89 | Успех TPM на одном сокете ≠ совместимость с multi-socket |
| 104, 106 | Обязательность полного backup и реальность TOCTOU-защиты не подтверждены |
| 128–131 | Нулевые коды полей не доказывают семантику UFS/EPB/x2APIC/BDX |
| 137 | Восстановление ReBAR через драйвер GPU — не универсальная гарантия S3 |
| 140 | «Live F10» = применение сохранённых Setup-значений на следующей загрузке, не рантайм-тюнинг |

Отдельно: **заявление каталога об «IccMax 1280» и «PL1 200 Вт»** нельзя использовать как эталон — у нас нет доказанного соответствия raw-кода и ватт, а у автора нет опубликованной кодировки.

---

## 7. Замечания к нашей собственной документации

Обнаружено при инвентаризации; на гэп-анализ не влияет, но мешает читателю:

1. `docs/VALIDATION.md:18,78` утверждает, что записи/стирания flash «в текущем продукте отсутствуют», что противоречит `README.md:80`, `UnlockHistory.md:96-105,218` и `X99SpiFlasher.cs:35-95`.
2. Список страниц в `README.md:16,90` устарел: нет ReBAR, S3 и SmartFan, хотя `PLAN.md:14,34,41,58` на них ссылается.
3. SA undervolt: `TODO.md, чек-лист п.2` — реализовано и проверено; `UNDERVOLT.md:7-10` перечисляет только IA/CLR; `UnlockHistory.md:173` — SA исключён из профиля v.11.
4. Числа покрытия S3 расходятся: `TODO.md, чек-лист п.9` (10/12, 3 layout), `UnlockHistory.md:82` (27/30), `UnlockHistory.md:222` (170 из 343).
5. `OpenCode.md:78-79` ссылается на отсутствующий `docs/pin-probes/P04_P07_PLAN.md`.

---

## 8. Методика и воспроизводимость

Что было сделано (все шаги повторяемы):

```powershell
# 1. Разбор каталога: 140 строк таблицы, 11 колонок
Select-String -Path 'C:\Users\BBCCA\Downloads\Huananzhi_X99_TF_BIOS_Mod_v2.4_Detailed.md' -Pattern '^\| \d+ \|' | Measure-Object   # Count = 140

# 2. Извлечение пунктов в JSON/TSV (UTF-8), дальнейший разбор — по no/name/value/status
python -c "..."   # -> C:\Users\BBCCA\AppData\Local\Temp\opencode\huananzhi_items.json (167 165 байт)

# 3. Инвентаризация реализации
Get-ChildItem src/XeonV3Control.Core -File                      # 50+ модулей
Select-String -Path src/**/*.cs -Pattern 'RAPL|0x610|0x606|Tau'
Select-String -Path firmware/TurboUnlockDxe/*.c,firmware/TurboUnlockDxe/*.h -Pattern '0x620|0x1AD|0x150|0x194|FIVR'
Select-String -Path firmware/SmartFanDxe/*.c -Pattern 'S3|ReadyToBoot|NCT5532'
Select-String -Path firmware/TurboS3Pei/*.c -Pattern 'FIVR|Dispatch|Profile'

# 4. Перепроверка спорных утверждений
Select-String -Path firmware/TurboUnlockDxe/*.h,firmware/TurboUnlockDxe/*.c -Pattern '0x620|UvUncore'  # запись 0x620 есть: Undervolt.h:178
Select-String -Path src/**/*.cs,docs/*.md,TODO.md,PLAN.md -Pattern 'BitLocker|ReBarState|Above 4G'    # BitLocker отсутствует
```

Перепроверено и отклонено как ошибочное: утверждение субагента, что запись `MSR 0x620` в прошивке отсутствует — она есть (`firmware/TurboUnlockDxe/Undervolt.h:168-199`) и дополнительно восстанавливается через таблицу S3 (`AmiCpuS3.h:330-333`). Подтверждено: записи `MSR 0x610` в продукте нет, только чтение (`tools/HardwareProbe/Program.cs:193-211`).

Bridge-ревью: отдельная обычная сессия, high effort, ZIP с каталогом и `README.md`/`TODO.md`/`PLAN.md`; чат удалён после получения ответа. Его выводы использованы как второе мнение по приоритетам (пп. 1–3, 6–10 раздела 4) и по списку «не переносить»; фактические утверждения о коде взяты только из локальной проверки.

---

## 9. Итог

- Из 140 пунктов каталога **30 имеют прямой эквивалент**, **34 закрыты частично**, **2 зафиксированы в TODO**, **55 отсутствуют**, **19 неприменимы** к нашему продукту или намеренно исключены.
- Сильные стороны совпадения: Turbo unlock, Ring lock, IA/CLR undervolt, FIT/CPU-патч, SmartFan + S3, Secure Boot PK/KEK/db, прошивка/backup/верификация, UEFI-драйверы.
- Крупнейший **реальный** разрыв — не в количестве функций, а в трёх местах: per-package восстановление после S3 (RAPL и FIVR/SA), гарантия FIVR OVP/OCP и отсутствие портируемого IFR/Setup-редактора (включая live F10).
- Всё, что относится к памяти, PCIe/PCH/USB/SATA-политикам и NO-OP-полям, копировать не следует: это чужие значения для чужой платы, а часть — прямое отключение защит.
- Следующий практический шаг — закрыть пункты 1–3 из раздела 4 (безопасность и per-package S3), затем 5 (live F10) и 7 (generic IFR/NVAR), не расширяя поверхность правок в области памяти и питания сверх доказанного.
