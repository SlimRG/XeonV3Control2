# TurboBoost Unlock: benchmark and performance roadmap (v000006)

## Measurement

The two optional actions on the TurboBoost page measure the running PC, not the selected BIOS file. Select the correct booted state manually. Run **Measure before unlock** with a stock configuration and **Measure after unlock** after flashing and restarting. Either order is supported. Use the same Windows installation, application build, CPU configuration, power plan, cooling and background load. Each action replaces only its own measurement; cancellation preserves the prior measurement. The pair is stored locally under the current user's application registry key; smoke tests do not persist settings. The older image-hash-bound results are not imported.

The existing workload v2 measures scalar and AVX2 (when available), one worker and Environment.ProcessorCount workers, five samples per mode, reporting median and spread. Runtime, CPU identifiers, thread count and AVX2 availability must match for percentage comparison. Gain is `(after / before - 1) * 100`; negative gains are retained. This check cannot authenticate actual BIOS state, thermal conditions or power plan. The short synthetic test is not a sustained thermal or stability test. Do not use it as proof of S3 restoration. Historical PowerShell/.NET 11 measurements are not automatically comparable to this application's .NET 10 measurements.

## Roadmap

1. Validate both sockets after actual S3 resume: effective frequency, ratio MSRs, long scalar and AVX2 performance, power and temperature. Keep current S3 logic as reference. The history records x28 stock all-core and x38 programmed on the 2S E5-2696 v3 system; 38/28 - 1 = 35.7% is a clock-ratio ceiling for a frequency-bound workload, not measured performance.
2. Read-only per-package telemetry: effective clocks (APERF/MPERF), package power/RAPL, limit reasons, temperatures, VRM temperature if exposed, microcode and topology. Add a sustained workload and per-socket tests; ensure processor groups and NUMA placement are verified on 72-thread machines.
3. Validate the per-package IA Core and CLR Cache offsets in v.11. Test each socket separately, then together, under scalar and AVX2 workloads, at idle and after S3. Check whether the offsets survive resume and verify rollback after Windows tuning.
4. Diagnose standard PL1/PL2, current limits and energy-efficient turbo first. Only consider explicitly supported, bounded controls within the board's thermal/electrical limits. Never disable thermal or overcurrent protection.
5. Research uncore scaling and NUMA/memory latency. Compare default vs validated uncore policy with memory-bandwidth and latency workloads; keep automatic scaling default. DDR4 timing tuning is separate from turbo ratio unlock. DDR4 >2133 on the relevant SKU remains unproven.
6. Study AVX sustained frequency as a result of power/current/temperature constraints, not a promised independent AVX unlock. BCLK and multiplier beyond fused maximum are separate, platform-specific investigations.
7. PowerCut/SVID/FIVR: research-only. Existing variants can distort package-power telemetry; no production implementation or bypass of current/thermal safeguards. On a dual-socket board, measure power externally before even considering such experiments.
8. Research preserving modern microcode and alternative unlock paths without claiming feasibility. Missing microcode updates can remove security and stability fixes.

Historical families and exact sample evidence: see `UnlockHistory.md`, sections “Семь семейств в каталоге XeonV3Control2” and “Опции, которые меняют результат под нагрузкой”. Public sources: https://github.com/freecableguy/v3x4 , https://oldrigrevive.com/lga-2011-3/s3turbotool-guide/ , https://winraid.level1techs.com/t/guide-haswell-e-ep-xeon-cpuid-306f2-turbo-unlock/32696 . No percentage gain is promised for individual options. Their effects overlap and depend on the bottleneck.
