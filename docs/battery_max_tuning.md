# Battery Max power tuning (ThrottleStop / ParkControl / Process Lasso / ZeroHook equivalents)

PreySense Pro's **Battery Max** mode combines the existing firmware Eco mode, power limits, RTX Guard and battery
savers with the battery-life settings people commonly apply with ThrottleStop, ParkControl, Process Lasso and
ZeroHook. Every setting is per mode (Mode settings → the mode), saved in `preysense.json`, and Battery Max gets
recommended defaults once (`Tuning.BatteryMaxDefaultsVersion`). Other modes are unchanged unless enabled by hand.

## Recommended settings

| Tool / idea | Setting used for Battery Max | PreySense control | Where it lives |
| --- | --- | --- | --- |
| ThrottleStop Speed Shift EPP | Energy preference 80% (Speed Shift EPP ≈ 204; 100% = 255). Biases light loads to lower clocks/voltage without a hard cap. | `CpuEnergyPerformancePreferencePercent` → Windows `PERFEPP` / `PERFEPP1` | Mode settings → CPU Frequency and Scheduling → Energy preference |
| ThrottleStop frequency / turbo caps | Optional: cap P-cores/E-cores (MHz). Battery Max leaves them unlimited by default; a base-clock cap (about 2700/2100 MHz on the 275HX) is the “disable turbo” equivalent. | `CpuPCoreMaxFrequencyMhz`, `CpuECoreMaxFrequencyMhz`, `CpuBoostMode` → `PROCFREQMAX*`, `PERFBOOSTMODE` | Mode settings → CPU Frequency and Scheduling |
| ThrottleStop TPL / thermal | Existing per-mode PL1, PL2, Tau and CPU thermal limit (TCC/PROCHOT). | `CpuPl1Watts`, `CpuPl2Watts`, `TauSeconds`, `CpuThermalLimit` | Mode settings → CPU Power Limits / CPU Thermal Limit |
| ThrottleStop C-states / C1E | Left to firmware. The PHN16S-71 BIOS already enables deep C-states; package C-state residency is blocked by drivers/devices, not by CPU state settings. Undervolting is locked on this platform. | — | — |
| ParkControl minimum processor state | 0% (frequency-scaling floor as low as hardware allows) | `CpuMinProcessorStatePercent` → `PROCTHROTTLEMIN` / `PROCTHROTTLEMIN1` | Mode settings → CPU Frequency and Scheduling |
| ParkControl core parking | Aggressive: minimum unparked 0%, park eagerly (unpark one core after sustained load, park quickly), maximum 100% | `ApplyCoreParking`, `CpuMinUnparkedCoresPercent`, `CpuMaxUnparkedCoresPercent`, `CpuParkEagerly` → `CPMINCORES*`, `CPMAXCORES*`, parking policy/time settings | Mode settings → Core parking |
| ParkControl hybrid scheduling | Prefer E-cores for threads, energy-first heterogeneous parking (**Hetero Parking**, policy 4) | `CpuCoreScheduling = 4` → `SCHEDPOLICY` + `SHORTSCHEDPOLICY`; `CpuHeteroParking` → `HETEROPOLICY = 4` | Mode settings → Core parking |
| Process Lasso rules | Everything not currently drawn on top — every process except the one owning the foreground window (and a Store app hosted in its frame): other windows, browser tabs and helper processes, other desktops, windowless apps and background services (session 0) get Efficiency Mode (EcoQoS), priority Normal → Below Normal and prefer E-cores (affinity mask of class-0 E-cores). | `ApplyProcessTuning`, `ProcessEfficiencyMode`, `ProcessLowerPriority`, `ProcessPreferECores` | Mode settings → Background app tuning |
| Process Lasso ProBalance / safety | Only Normal-priority processes are lowered. Protected are PreySense and its tree, Windows shell/security/system processes, and essential display/audio/networking vendors and Acer lighting/EC services (NVIDIA display container, Realtek/DTS audio, WireGuard, AcerLightingService/AcerService and siblings). Processes in other interactive sessions are never touched. The process owning the foreground window gets its own settings back when it comes to the foreground, and is tuned again when another window takes over. New processes are checked 2.5 s after start. | `ProcessTuner` + `Win32_ProcessStartTrace` watcher + foreground event hook | Automatic while the mode is active |
| ZeroHook-style keep-closed rules | Phone Link / Cross-Device background apps (`PhoneExperienceHost`, `CrossDeviceService`, `CrossDeviceResume`, `YourPhoneAppProxyHost`), Acer's AICO/Parallax stack (`AICO Parallax Wallpaper`, `AICO AC2S`, `AICO 2 AC2S`, `AICO Out Painting`) and the Windows Widgets stack (`WidgetBoard`, `WidgetService`, `MicrosoftStartFeedProvider`) are closed and kept closed while the mode is active; `AICO_svc` and `AICO2_svc` are stopped (and started again when the mode ends). `ProcessStopAcerServices` additionally stops every installed Acer OEM service (Acer*/Predator*/AICO* services such as Care Center, Quick Access, Device Info, System Monitor, Lighting, Agent/Hardware, Experience Zone, AICO; Windows audio/driver services and PreySense are excluded) and kills leftover Acer background processes while the mode is active. New starts are closed immediately by the process-start watcher, with a 15 s sweep as fallback; stopped services are persisted in `ProcessClosedStoppedServices` so a crash or next start restores them. Battery Max also keeps the Windows Widgets stack (`WidgetBoard`, `WidgetService`, `MicrosoftStartFeedProvider`) closed and unused vendor services (`DSAService`/`DSAUpdateService`, `XtuService`, `Killer Analytics Service`, `Futuremark SystemInfo Service`) stopped until the mode ends. Extra image/service names can be added with `ProcessClosedApps` / `ProcessClosedServices`. | `ApplyProcessTuning`, `ProcessClosePhoneLink`, `ProcessCloseAcerAico`, `ProcessStopAcerServices`, `ProcessClosedApps`, `ProcessClosedServices` → `BackgroundProcessCloser` | Mode settings → Background app tuning |
| ZeroHook Windows tweaks | Edge background mode and startup boost off, Xbox Game Bar capture (Game DVR) off, Windows 11 Dynamic Lighting off, MMCSS background CPU reserve 20% → 10% | `ApplyWindowsExtras`, `WindowsExtraEdgeBackgroundOff`, `WindowsExtraGameDvrOff`, `WindowsExtraDynamicLightingOff`, `WindowsExtraMmcReserveLow` | Mode settings → Extra Windows battery savers |
| ZeroHook-style cleanup | Existing Battery Max savers remain: Office/NVIDIA tasks paused, Intel Graphics service stopped, WebView2 DX12 info process flag, transparency/Bluetooth off when idle, Windows Energy Saver on, PCIe link power saving Maximum | `MainViewModel.BatteryMaxSavers`, `PcieSaving`, `BackgroundWakers` | Automatic in Battery Max |

## RTX Guard in Battery Max

While Battery Max keeps the screen on Intel, RTX Guard stops NVIDIA's polling services (`NvContainerLocalSystem`,
`FvSvc`), disables the RTX HDMI/DisplayPort audio controller, sets the preferred GPU to Integrated, hides the NVIDIA
Vulkan driver from newly started apps and moves apps that wake the RTX to Power saving. It also stops NVIDIA's Display
Container (`NVDisplay.ContainerLocalSystem`) once DDS state is known, because that service otherwise polls the driver
and wakes the RTX. Stopped services are recorded in `Tuning.RtxGuardStoppedServices` so they are restarted when the
guard ends, on exit, or after a crash. Before any GPU mode switch (and when the RTX starts driving the screen), the
Display Container and stopped NVIDIA services are started again and stopped again once the switch settles.

## Restore and ownership

- **Processor policy** values (EPP, minimum state, parking, scheduling, heterogeneous policy) go through
  `WindowsProcessorPolicy` and the persisted `ProcessorPolicySnapshot`: turning the mode off restores the Windows
  values that were there before, unless the user changed them.
- **Background process tuning** is restored on mode change, on disabling the mode and at exit. Settings applied to a
  process are only reverted while they still equal what PreySense set. Keep-closed rules stop on mode change/exit and
  any services they stopped are started again (the recorded list survives a crash for the next start).
- **Windows extras** record each original value in `Tuning.WindowsExtraRegistryBackups`; they are restored when another
  mode is chosen, at exit, or on the next start after a crash, and a value changed by the user is left alone.
- If **Intel Dynamic Tuning EPO** is active it can overwrite `PERFEPP`/`PROCFREQMAX`; the existing Mode settings
  warning and EPO override apply here too.

## Trade-offs and measurement

- EPP 80% and E-core preference make Battery Max feel slower on heavy foreground work; lower Energy preference
  (e.g. 40–60%) or turn off core scheduling if needed.
- Hard E-core affinity for non-foreground processes is hybrid-only; only the process owning the foreground window
  keeps all cores, and its original priority/affinity/EcoQoS returns the moment it comes to the foreground. Because
  Windows does not tell an outside process which browser tab is visible, a browser's tab/helper processes (including
  the visible tab's renderer) are treated as background while the browser window is on top; the browser's UI process
  stays unthrottled.
- Real-world idle drain depends most on package C-state residency, RTX D3cold and the panel, not only CPU wakeups.
  Measure with the built-in battery widget and Settings → Power Diagnostics (battery rate, CPU package power,
  C-state residency) after switching to Battery Max and leaving the laptop idle for a minute.
