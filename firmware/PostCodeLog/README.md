# PostCodeLog debug driver

Diagnostic DXE driver that samples port `0x80` with a periodic timer and stores
the sequence of POST codes in the NVRAM variable `PostCodeLog`
(`{6f2c9a51-3d47-4e8b-9a10-5c7e2d4b8f63}`) at `ReadyToBoot`.

It exists to explain POST code `73` after an S3 resume. It is a debugging aid and
is deliberately **not** embedded in the application or installed by it.

## Build

```powershell
python firmware\TurboCheckDxe\build_driver.py --driver postlog `
  --clang "C:\Program Files\LLVM\bin\clang.exe" `
  --lld-link "C:\Program Files\LLVM\bin\lld-link.exe" `
  --output-dir firmware\PostCodeLog\out `
  --ffs-output firmware\PostCodeLog\out\XeonV3PostCodeLog.ffs
```

The host test runs with clang:

```powershell
clang -std=c11 -Wall -Wextra -Werror firmware\PostCodeLog\PostCodeLog.test.c -o $env:TEMP\post-log-test.exe
& $env:TEMP\post-log-test.exe
```

## Use

1. Insert `XeonV3PostCodeLog.ffs` into a test image with UEFITool (DXE volume,
   no dependencies required) and flash it with a recovery method ready.
2. Boot, sleep and resume as needed.
3. Read the log from an elevated PowerShell: `tools\Read-PostCodeLog.ps1`.

The variable is overwritten on every boot, so it always describes the last boot
or resume. `initial` is the code already present when the DXE phase starts: if
it is `0x73`, the code was written before the DXE phase.
