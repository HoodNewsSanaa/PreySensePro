# PreySense Pro: battery and RTX power additions

PreySense Pro is [PreySense](https://github.com/hammadzaigham/PreySense) with battery-life and RTX power additions. The app
shows the name PreySense Pro; its file is still `PreySense.exe` and its settings `preysense.json`, so updates, saved
settings and the startup tasks carry over.
Everything else is the original app, merged automatically from upstream every day.

**Download:** the latest [Release](../../releases/latest) (`PreySense.exe`). It replaces the original exe; your settings carry over.

## About the removed iGPU Only mode

Earlier builds had an **iGPU Only** GPU mode that disabled the RTX in Windows. It was removed: with the RTX disabled,
NVIDIA's driver is unloaded, and on Windows only that driver can put the RTX into its fully-off state (D3cold), so a
disabled RTX sat in the lighter D3hot sleep and saved nothing over Hybrid with the RTX asleep. If an earlier build
left the RTX disabled, PreySense switches it back on at start.

Use **Hybrid** with the per-mode **Preferred GPU = Integrated graphics** (which also moves apps off the RTX
automatically) to keep the RTX asleep on battery, and **Advanced Optimus** when plugged in for games.

## One GPU at a time

Running an app on one GPU while the other drives the screen means copying every frame across, which feels slower.
So when you change the GPU tile:

- NVIDIA's preferred GPU follows the screen: **NVIDIA processor** while the RTX drives it (Advanced Optimus,
  dGPU Only), otherwise each mode's own Preferred GPU setting.
- Apps PreySense set to "Power saving" go back to their own choice while the RTX drives the screen, and are set
  to Power saving again when you return to Hybrid.
- Switching to dGPU from a battery mode (Eco, Battery Max, any mode with the RTX guard): before the switch starts,
  PreySense gives back High performance choices and NVIDIA's Vulkan driver and takes back its Power saving choices,
  so apps started from then on use the RTX (if the switch doesn't happen, they go back on). The mode's GPU clock
  cap and PCIe link saving are lifted once the switch has settled. While the RTX drives the screen (dGPU, or Auto routing it there)
  the RTX guard leaves apps alone instead of moving them to Intel.
- A few seconds after the switch (also when Auto has put the screen on the RTX), PreySense lists apps still
  running on the other GPU and offers to restart them (they close and open again, started as you, not as
  administrator). Apps that only hide to the tray when closed (Steam, Discord) are named so you can close them from
  their tray icon. Store apps (Phone Link, Photos) and, when moving to the RTX, Windows Explorer can't be restarted
  from PreySense, so they are named for you to close and reopen (Explorer: Task Manager → Restart).
- Switching to a mode that keeps apps on Intel (RTX guard, or Preferred GPU = Integrated graphics) while Intel
  drives the screen does the same for apps holding the RTX awake: they are set to Power saving and, if you agree,
  restarted on Intel. Not at PreySense's start, only when you change mode.

## Other additions in this fork

**Mode Extras** (in each mode's tuning window):

- **Max CPU frequency** (experimental): writes Windows' maximum processor frequency for every core type when the
  mode is selected, and puts it back if Windows rewrites it (it watches the power plan for changes; nothing polls).
  Intel's own power software can still lower clocks further. PreySense only removes a cap it set itself.

- **Max RTX clock**: caps the RTX's core clock in that mode (the same as `nvidia-smi -lgc`), which also keeps it off
  the high-voltage end of its curve, so it runs cooler and quieter. It's only sent while the RTX is awake; while it
  sleeps, PreySense waits for it to wake instead of waking it. It's sent again whenever the RTX restarts.

- **PCIe power saving**: Windows' PCIe Link State Power Management for that mode (Off, Moderate or Maximum
  savings). Maximum lets the SSD, Wi-Fi and other PCIe links sleep, which the processor needs before it can reach
  its deeper idle states. "Windows default" leaves Windows' own setting alone; the first time PreySense changes it,
  it saves Windows' values and writes them back when you switch to a mode set to "Windows default".

- **Max processor state (P-cores / E-cores)**: Windows' "Maximum processor state" for that mode, set separately
  for the performance and efficiency cores. 99% is the well-known way to turn Turbo Boost off; lower values cap
  further, but how a percentage maps to a clock speed is up to Windows and the CPU. For an exact clock limit, use
  Max CPU frequency instead. "Windows default" works the same way as for PCIe power saving: Windows' values are
  saved the first time and written back afterwards.

- **Preferred GPU (NVIDIA)**: NVIDIA Control Panel's global "Preferred graphics processor" for that mode
  (Integrated graphics, Auto-select or NVIDIA processor). "Integrated graphics" keeps new apps off the RTX so it can
  sleep in Optimus. Games with their own NVIDIA profile, and apps you set in Windows' graphics settings, keep their
  own choice. PreySense only talks to NVIDIA's driver when the value changes, and while the RTX is
  switched off in Device Manager it waits and sends it when the RTX comes back.

  **Automatic moving:** in every mode whose preferred GPU is Integrated graphics, PreySense watches the RTX the
  same way the RTX guard does (without stopping any services) and sets apps it finds on the RTX to "Power saving"
  in Windows' graphics settings, so they use Intel from their next start. It does not restart the RTX by itself:
  on this laptop a restart of the RTX can break the screen's brightness control until Windows restarts. Use
  Settings → Move apps off the RTX when you want them moved right away.

- **PhysX processor**: NVIDIA's PhysX processor for that mode: "CPU", or "NVIDIA default" to leave NVIDIA's own
  setting (normally Auto-select). It's a registry setting that PhysX games read when they start, so changing it
  never wakes the RTX. NVIDIA's own values are saved the first time and written back afterwards.

- **Energy preference (EPP)**: how eagerly the CPU raises its clocks, from 0% (max performance) to 100% (max
  efficiency), for both core types. Higher values keep everyday bursts at low clocks. 70–85% suits battery.

- **Core scheduling**: "Prefer E-cores" sends work to the efficient cores first; "E-cores only" keeps threads on
  them. Both are Windows' own scheduling policies.

- **Keyboard lighting**: "Off" turns the keyboard and lid lighting off while the mode is active and brings your
  lighting back when you switch to a mode set to "Your lighting". Your saved lighting is never changed. The Fn
  brightness keys may still light the keyboard briefly in an "Off" mode.

- **RTX guard**: keeps things from waking the RTX in that mode (Optimus). It stops NVIDIA's polling services
  (NVIDIA app container and FrameView; the NVIDIA app won't open
  meanwhile), and turns off the RTX's own HDMI/DisplayPort audio controller (it shares the RTX's power, and
  Windows' audio system touched it about twice as often as the GPU was awake; only sound through a monitor wired
  to the RTX is lost). Both come back when you switch to a mode without the guard or quit PreySense. Every 2 seconds
  it checks Windows' cached RTX state; when the RTX is awake it reads Windows' GPU counters to see which apps are
  on it and sets each to "Power saving" in Windows' graphics settings, so it won't use the RTX again after it
  restarts. Other running programs from the same install folder (helpers such as Steam's built-in browser) are
  set to Power saving with it. Windows' own apps and NVIDIA's are never moved.
  Settings → "Apps moved by RTX guard" lists them and gives them their old setting back.
  Short wakes between two checks are caught too: while the guard is on, PreySense (it runs elevated) listens to
  Windows' graphics kernel trace (DxgKrnl ETW) for programs that open the RTX or ask it to power up. A traced
  program only counts when the RTX was actually seen awake within 15 seconds of it, and only while Intel drives
  the screen; then it is set to Power saving like the others. If an app keeps the RTX awake for over a minute,
  PreySense offers once per session to restart it so it moves to Intel right away (save your work first).
- **High performance apps switched while guarded**: the RTX never reaches D3cold on this laptop, so it can't be
  switched off, only kept from being called. An app you set to "High performance" calls it every time it starts
  (Windows' per-app choice beats NVIDIA's global setting), so while the RTX guard or an Intel-preferred mode is
  active and Intel drives the screen, every such app, Store apps and games included, is switched to Power saving
  up front. Your choices come back when you switch to a mode that uses the RTX, move the screen to the RTX, quit
  PreySense, or at the next start after a crash; one you change yourself in the meantime is left as you set it.
  NVIDIA's own driver components keep theirs.
- **NVIDIA's Vulkan driver hidden while guarded**: Chromium and Electron apps (browsers, Discord, Steam's built-in
  browser) look at every Vulkan device when they start, which loads NVIDIA's driver and wakes the RTX even when
  the app then draws on Intel. Under the same conditions as above, PreySense sets the user variable
  `VK_LOADER_DRIVERS_DISABLE` to hide NVIDIA's Vulkan driver (`*nv-vk*`), keeping any filters of your own, and
  puts the variable back when that ends, when PreySense quits, or at the next start after a crash. It only affects
  apps started while it is set: a Vulkan game launched in Eco runs on Intel until you restart it in another mode.

All of these save and apply as soon as you pick a value.

**Battery Max** (sixth mode tile, Predator + 0): a PreySense-only mode for the most battery. The firmware has
nothing below Eco, so Battery Max runs the firmware's Eco mode with its own tuning profile (power limits, boost,
Mode Extras) and its own fan curve, so Eco stays as it is. Its tuning starts out identical to stock Eco; set it up
in Mode settings. Its fan curve starts as a custom curve that keeps the fans off until the CPU reaches 70 °C (the
RTX 68 °C when awake), runs them at the slowest speed until it is back down to 58 °C, and ramps up to 3600 rpm by
94 °C. Silicon is fine at 70 °C (the CPU throttles itself near 100 °C); the trade-off is a warmer keyboard and
underside. Reset or Auto in the fan curve window gives Eco's firmware curve instead. In every custom curve, fans
now stop only 12 °C below the temperature that started them, so they don't start and stop every minute. The firmware sometimes takes the fans back by itself (after Modern Standby, which tells apps nothing, or a firmware mode change) and runs them at its own speed, about 1800 rpm, even when cool. So while the curve has a fan off, PreySense checks its measured speed every 2 minutes and sends the curve again if it's spinning; if the firmware keeps overriding it three times in a row, it checks only every 5 minutes. Factory defaults are shared with Eco. It can be picked as the battery or
AC mode, but isn't part of the Turbo-key cycle. If the firmware changes mode by itself (Mode key), PreySense
follows it and Battery Max is left. Moving between Eco and Battery Max doesn't change the firmware's mode, so
PreySense writes the CPU limits itself: the mode's own, or Eco's factory limits when it has none.

**Battery Max on Intel only** (Settings, on by default): selecting Battery Max puts everything on the integrated
GPU in one go. PreySense checks its own record of the GPU mode (never NVIDIA's API, which would wake the RTX): on
Advanced Optimus or Auto it switches to Optimus, and the mode's NVIDIA and PCIe settings wait until that switch
has settled. Battery Max then runs the RTX guard and sets NVIDIA's preferred GPU to Integrated graphics whatever
its own Mode settings say, and PreySense offers to restart the apps still on the RTX so they move to Intel (they
close and reopen, so save your work first). Last, once any GPU switch has settled, it sets the screen's lowest refresh
rate, read again at that point because the rates on offer can change with the GPU driving the screen; it isn't put
back when you leave Battery Max (Auto Refresh Rate, if on, sets it when the power source changes). With firmware dGPU Only it can't switch without a restart, so it says
so instead. Leaving Battery Max keeps Optimus; pick another GPU mode yourself if you want it back. Turn the switch
off to have Battery Max use its own GPU settings again.

**Battery widget** (Settings, temporary): a small always-on-top readout of battery drain (now and 30-second
average), battery percent, estimated time left, CPU package power and whether the RTX is awake. It reads every
second while shown and never wakes the RTX. Battery drain comes straight from Windows' battery driver, which has
the firmware's latest reading about once a second; Windows' usual battery status (WMI) only refreshes when something
asks the driver, so it could lag 2 to 20 seconds. WMI is still used if the driver can't be read. Drag to move; double-click or right-click to close.

**Move apps off the RTX** (Settings): lists the apps using the RTX and, after you confirm, restarts it so they
move to the integrated GPU (like Legion Toolkit's "deactivate GPU"). Most apps carry on; games and some apps may
close. Set the mode's preferred GPU to Integrated graphics first, or apps may pick the RTX again. It isn't offered
while the RTX drives a screen. Use it sparingly: after a restart of the RTX, NVIDIA's display switching API
(NvCplApiGetInfo) and the screen's brightness control can stop working until Windows restarts, so the GPU tile
stays on its current mode. PreySense never restarts the RTX by itself, and no longer offers to after a mode switch.

**Predator key**: also minimizes PreySense when a settings page or dialog is open (it hides it otherwise). Hold it for about a second to black out every screen (on OLED the pixels are off, so it saves power and avoids burn-in): the laptop stays awake, apps, downloads and audio keep running, and any key, touchpad or mouse input brings the screen back without a sign-in. Settings → "Keep awake with black screen" sets how long the laptop and its black screen are kept from sleeping (5 to 60 minutes); "Windows decides" leaves it to your power settings, and the hold ends as soon as the screen comes back. A real display-off request isn't used because on Modern Standby laptops it puts the laptop to sleep.

**Power Diagnostics** (Settings → Power Diagnostics): battery drain, CPU package power, the rest of the system
(battery minus CPU), the RTX's power state, Intel's whole-platform power counter (Psys, a test line: near-live if
the board reports into it, "Not reported" when it doesn't), and how much of each second the CPU package spends in C2/C3/C6/C8/C10.
It reads once a second only while the window is open. The C-state counters are read only on Intel CPUs known to
have them (12th gen through Core Ultra 200).

**Background energy use** (window hidden in the tray). With only the fan curve asking, temperatures are read every
2 seconds instead of every second, and the RTX's temperature at most every 10 seconds: each read is three NVIDIA driver
calls, and a call every second kept resetting the RTX's idle timer. With Sleep in Background the RTX guard looks
every 5 seconds instead of 2 (the wake trace still sees programs as they open the RTX, and delivers its events every
5 seconds). The RTX clock cap, while waiting for an asleep RTX, checks every 30 seconds instead of 5. Software keyboard
effects don't rewrite a frame that hasn't changed, and the battery widget skips the C-state and Psys counters it doesn't
show. Event-based watchers (keyboard hook, Acer key events, HID, window events) cost nothing while idle.

**Windows power mode**: every mode switch PreySense makes also sets Windows' power mode (Settings → System → Power):
Eco, Quiet and Battery Max use Best power efficiency, Balanced uses Balanced, Performance and Turbo use Best
performance. So moving from Battery Max to Performance puts Windows back on Best performance.

**Updates** (Settings → Updates → Check now, and automatically once at startup): checks this fork's releases.
When a newer build is out it offers to install it: PreySense downloads `PreySense.exe` from the release, installs it
only if its SHA-256 matches the checksum GitHub lists for that file, keeps the current version next to it as
`PreySense.previous.exe` (rename it back to roll back), and restarts. Copies not built by the release workflow
don't update themselves.

**Quieter startup** (with Run at startup on): like PredatorSense's own services, PreySense now does its firmware
work at boot, before you sign in. A second scheduled task, "PreySense Boot", runs `PreySense.exe --boot-restore`,
which puts the firmware in the saved mode for AC or battery and exits (no window, no NVIDIA driver, no lighting; it
runs as you, elevated, never as SYSTEM, since the exe sits in a folder you can write to). At sign-in, PreySense then
leaves the firmware's mode alone when it's already right instead of sending it again (a resend made the firmware
reload the mode just as the desktop appeared), and the settings that talk to NVIDIA's driver, its services and the
PCIe link (clock cap, preferred GPU, RTX guard, PCIe link saving) wait until PreySense has been running for
20 seconds. The boot task is added the next time PreySense starts, and removed when Run at startup is turned off.
A full Windows service isn't used: services run in a separate session with no desktop, so the window, tray icon,
Predator key, refresh rate and your per-user graphics settings would all have to move into a second program.

**GPU switches and NVIDIA's driver**: nothing that talks to NVIDIA's driver, its services or the RTX's PCIe link
(clock cap, preferred GPU, PCIe link saving, the RTX guard's services, Mode Extras) runs during a GPU switch or in
the 6 seconds after one. Before switching to dGPU, only the per-app Windows settings are handed back. Driver work
next to a display switch was followed by full system lockups.

**Sleep in Background** (Settings, on by default): while PreySense's window is hidden or minimized, it runs in
Windows' efficiency mode, stops sensor polling (also when minimized), releases NVIDIA's monitoring library and checks
the RTX less often. Everything resumes when the window is shown.

The battery profile (a separate power mode on battery and on AC) and the automatic 60 Hz on battery already come
from PreySense: see Settings.

Developed on the Acer Predator Helios Neo 16S AI (PHN16S-71). Use at your own risk, as with PreySense itself.

## How this fork stays current

`.github/workflows/igpu-sync-build.yml` runs daily: it merges new commits from the original PreySense, builds them,
runs the test suite, and publishes a Release if everything passes. If an upstream change conflicts with this fork's changes,
nothing is published and the run fails (and opens an issue if Issues are enabled), so the last good release keeps working.
