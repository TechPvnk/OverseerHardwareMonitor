# Windows GPU Telemetry Proof of Concept

## Scope

This provider began as a diagnostic-only evaluation of Windows-native GPU telemetry. The validated usage path and temperature fallback are now integrated into production; the full diagnostic still runs once from `View > Debug > Log Windows GPU telemetry POC`, writes to the normal Overseer log, and leaves no additional sampler running.

No Intel IGCL, AMD ADLX/ADL/SMU, NVIDIA NVAPI, or extra monitoring executable is used.

## Production integration

- A persistent PDH query is opened once with Overseer and sampled on the existing one-second refresh. It is closed during application shutdown.
- The selected LibreHardwareMonitor GPU name is matched to a real DXGI adapter, then PDH engine data is joined by adapter LUID.
- Overall live usage is the busiest physical engine. It replaces ambiguous LHM aggregate sensors such as the Vega 8 `GPU Core = 100%` reading.
- If Windows telemetry is unavailable, the LHM fallback prefers `D3D 3D` before generic core/load sensors.
- D3DKMT temperature is queried only when LHM has no valid GPU temperature. Zero, implausible, empty, or rejected values remain unavailable.
- LHM remains the source for GPU clock and watts. The D3DKMT power field is not presented as watts.
- Multiple-adapter fuzzy matching must be unique; an ambiguous match is ignored rather than assigning one GPU's telemetry to another.

## Data sources and identity

| Source | Purpose |
| --- | --- |
| DXGI | Adapter enumeration, description, PCI IDs, memory sizes/budgets, and adapter LUID |
| D3DKMT | PCI bus/device/function, adapter flags, adapter temperature/power-limit telemetry, capability limits, and node frequency when supported |
| PDH `GPU Engine(*)\Utilization Percentage` | Per-process engine utilization used to derive adapter load |

The DXGI adapter LUID is the stable join key. GPU Engine instances are parsed for the same LUID, physical-adapter index, engine index, and engine type. Process values belonging to one physical engine are summed and clamped to `100%`; overall adapter usage is the busiest engine, not a sum or average across unrelated engines.

## D3DKMT queries

The provider opens each DXGI adapter with `D3DKMTOpenAdapterFromLuid`, queries it with `D3DKMTQueryAdapterInfo`, and always closes it with `D3DKMTCloseAdapter`.

- `KMTQAITYPE_ADAPTERADDRESS`
- `KMTQAITYPE_ADAPTERTYPE`
- `KMTQAITYPE_PHYSICALADAPTERCOUNT`
- `KMTQAITYPE_ADAPTERPERFDATA`
- `KMTQAITYPE_ADAPTERPERFDATA_CAPS`
- `KMTQAITYPE_NODEPERFDATA`

Each query is independent. Unsupported or rejected data is logged with its NTSTATUS and does not discard data from the other queries. A successful address query that returns the documented driver sentinel is logged as unavailable rather than as a real PCI address.

`D3DKMT_ADAPTER_PERFDATA.Power` is a percentage of the adapter power limit in 0.1% units. It is not watts and must not be presented as watts. Temperature is interpreted in 0.1 C units. Capability temperatures include the raw driver value because field behavior can vary by driver.

## Representative desktop result

The development desktop's AMD Radeon RX 9060 XT produced:

- Exact DXGI/PDH LUID match.
- PCI address `11:0:0`.
- D3DKMT adapter temperature `39.0 C`.
- Correctly low idle load from the busiest Windows engine instead of summed load.
- Separate 3D, Copy, Compute, Timer, Security, JPEG, and Video Codec engines.
- Successful adapter performance/capability queries.
- `STATUS_INVALID_PARAMETER` for node-frequency queries, while all other fields remained usable.

This confirms the failure-isolation behavior. AMD integrated-GPU validation is still required.

## Intel Iris Xe laptop result

An Intel Iris Xe adapter (`8086:9A49`) in a laptop produced:

- Exact DXGI/PDH LUID correlation and PCI address `0:2:0`.
- Correct integrated-adapter flags from D3DKMT.
- `0.512%` busiest-engine usage at idle, close to LibreHardwareMonitor's `0.596%` sample.
- A successful `KMTQAITYPE_ADAPTERPERFDATA` call whose entire telemetry payload was zero.
- A successful capabilities call whose entire payload was zero.
- `STATUS_INVALID_PARAMETER` for every node-frequency query, including node 0 and all nodes exposed by PDH.

The all-zero adapter payload is not a valid `0 C` temperature reading. It means this Intel driver does not publish meaningful adapter performance telemetry through this D3DKMT path. The provider therefore classifies all-zero performance, capability, and node payloads as unavailable.

## AMD Vega 8 laptop result

An AMD Radeon Vega 8 adapter (`1002:15D8`) in a Ryzen 5 3500U laptop produced:

- Exact DXGI/PDH LUID correlation and PCI address `5:0:0`.
- Correct integrated-adapter flags from D3DKMT.
- `1.628%` busiest-engine usage at idle, close to LibreHardwareMonitor's valid `D3D 3D` reading of `1.405%`.
- A believable D3DKMT temperature of `41.0 C` while production Overseer reported `N/A`.
- An unavailable watts reading. D3DKMT reported `0.0%` of the power limit, which is not watts.
- `STATUS_INVALID_PARAMETER` for every node-frequency query.
- An implausible documented-Hz memory-frequency payload of `120000`, while LibreHardwareMonitor reported `1200 MHz`; the native value is rejected rather than converted into a misleading `0.12 MHz` reading.

LibreHardwareMonitor exposed both `D3D 3D = 1.405%` and `GPU Core = 100%`. Overseer's previous production sensor selection chose the latter, explaining the false constant `100%` reading. The Windows busiest-engine result avoids this ambiguity.

## Availability and overhead

- Expected Windows baseline: WDDM 2.x for GPU Engine counters; adapter performance queries are documented for Windows 10 version 1803 / WDDM 2.4 and later.
- Capture cost: one on-demand PDH query, two samples one second apart, and a small number of synchronous DXGI/D3DKMT calls.
- Permanent overhead: none. No timer, service, background process, or resident query is created.

## Recommendation

Keep this as a supplementary provider until laptop results are collected. The likely production path is hybrid:

| Field | Candidate source | Recommendation |
| --- | --- | --- |
| Overall GPU usage | PDH GPU Engine, busiest physical engine | Strong candidate after Intel/AMD laptop validation |
| Per-engine usage | PDH GPU Engine | Strong candidate for diagnostics; optional UI use |
| Temperature | D3DKMT adapter performance | Use only after plausibility checks and per-driver validation |
| Power | D3DKMT adapter performance | Supplemental percentage only; never label as watts |
| GPU/node frequency | D3DKMT node performance | Conditional fallback because drivers may reject it |
| Memory budget/usage | DXGI adapter 3 | Strong supplementary source |
| PCI location | D3DKMT adapter address | Use when not a sentinel value |

## POC conclusions

| Question | Current answer |
| --- | --- |
| GPU Engine counters as primary usage | Validated on Intel Iris Xe, AMD Vega 8, and the desktop AMD adapter. LUID correlation and busiest-engine load are reliable candidates for production. |
| Intel iGPU temperature | Not available through D3DKMT on the tested Iris Xe driver; the query succeeds but returns only zeros. |
| Vega 8 temperature | Available through D3DKMT on the tested Ryzen 5 3500U system (`41.0 C`). |
| Desktop dGPU temperature | Available on the tested AMD desktop GPU. |
| GPU core frequency | Not reliable through the tested D3DKMT node path; both tested drivers reject node queries. |
| Memory frequency | Available on the tested desktop driver, unavailable on Intel, and implausibly encoded by the Vega driver. It requires per-driver validation. |
| GPU power in watts | Not provided by this D3DKMT structure. Its `Power` field is utilization of the adapter power limit in tenths of a percent, not watts. |
| PCI bus/location | Strong candidate. It returned valid B:D:F values for the desktop GPU and Intel iGPU and a sentinel for the software adapter. |
| Integrated/discrete classification | D3DKMT adapter flags correctly identified the Intel adapter as hybrid-integrated and the Microsoft adapter as software. |
| Immediate migration candidates | PCI location and PDH busiest-engine usage. D3DKMT temperature is suitable as a validated fallback where it is nonzero and plausible. |
| Values still needing another source | Intel temperature/clock require Intel telemetry or low-level sensor access; Vega 8 core clock remains available from LibreHardwareMonitor; actual watts remain vendor/LHM-specific. |

### Proposed production priority

| Metric | Preferred source | Fallback |
| --- | --- | --- |
| GPU Usage | Windows PDH busiest engine | Validated LibreHardwareMonitor D3D engine load |
| GPU Temperature | Validated D3DKMT adapter data | LibreHardwareMonitor, then vendor API |
| GPU Core Clock | LibreHardwareMonitor or vendor API | D3DKMT node data only when validated and nonzero |
| GPU Memory Clock | Validated D3DKMT adapter data | LibreHardwareMonitor or vendor API |
| GPU Power | LibreHardwareMonitor/vendor API in watts | D3DKMT power-limit percentage, clearly labeled |
| GPU Memory Usage | DXGI adapter memory budgets | LibreHardwareMonitor |
| GPU Bus | D3DKMT adapter address | Existing PnP heuristic |

The Intel diagnostic completed in `1388 ms`, including the deliberate one-second PDH sample interval and one-shot setup/teardown. This is wall-clock latency, not measured CPU usage. A production once-per-second sampler should keep its PDH query open instead of recreating it for every sample.

## Validation priority

| Priority | Hardware | Main questions |
| --- | --- | --- |
| 1 | HP EliteBook 840 G8 Intel Iris Xe | Does D3DKMT expose temperature, and does PDH usage follow Task Manager/OCCT? |
| 1 | Lenovo T14-class Intel integrated GPU | Is behavior consistent across OEMs with the same Intel generation? |
| 1 | ThinkPad T495s Ryzen 5 3500U / Vega 8 | Does busiest-engine usage remove the false `100%`, and which temperature/power fields are exposed? |
| 2 | AMD/NVIDIA desktop GPU | Confirm PCI location, memory, and no regression from multiple logical adapters |
| 2 | Hybrid iGPU + dGPU laptop | Confirm exact LUID association and independent engine readings for both adapters |

For each target, run the diagnostic at idle and under a known GPU load, then compare the resulting log with Task Manager and OCCT/HWiNFO.
