# TurboBoost Unlock: benchmark and performance roadmap (v000006)

## Measurement

The two optional actions on the TurboBoost page measure the running PC, not the selected BIOS file. Select the correct booted state manually. Run **Measure before unlock** with a stock configuration and **Measure after unlock** after flashing and restarting. Either order is supported. Use the same Windows installation, application build, CPU configuration, power plan, cooling and background load. Each action replaces only its own measurement; cancellation preserves the prior measurement. The pair is stored locally under the current user's application registry key; smoke tests do not persist settings. The older image-hash-bound results are not imported.

Workload v3 retains scalar and AVX2 (when available), one worker and `Environment.ProcessorCount` workers, with five samples per mode. It adds three samples per extended mode:

| Mode | Measurement |
| --- | --- |
| L3-size working set | Randomized, dependent reads of a buffer at most half of the detected L3 and at least four times the detected L2 (ns/load). This measures observed read latency, including any TLB cost. |
| RAM read bandwidth | Sequential read of a buffer at least four times the applicable cache (GB/s). This measures one worker's read bandwidth. |
| RAM latency | Randomized, dependent reads over the RAM-size buffer (ns/load). |
| Game-like CPU | Fixed-seed simulation of 2,048 objects: movement, spatial occupancy, steering, and camera culling (simulation steps/s). There is no rendering or FPS estimate. |

The cache/RAM worker stays on one logical CPU selected from Windows cache topology. Page placement is controlled by Windows; these figures are not local/remote NUMA matrices. Modes without a supported working set or usable affinity are unavailable. Results record the workload protocol, CPU topology, affinity, working sets, and elapsed duration alongside median and spread. Older v2 results remain readable; gain is shown only for compatible measurements of the same version. For latency, a positive gain means that latency decreased.

These short synthetic workloads cannot authenticate BIOS state, thermal conditions, power plan, long-term stability, or S3 restoration. Historical PowerShell/.NET 11 measurements are not automatically comparable to the app's .NET 10 measurements.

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
