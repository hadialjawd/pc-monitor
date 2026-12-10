# PC Monitor

**A tiny live performance HUD that sits inside your Windows taskbar.** It shows GPU temperature, CPU load, power draw, RAM, network speed and ping at a glance, and it doesn't need a big overlay app like Afterburner or the Xbox Game Bar.

![PC Monitor docked in the Windows 11 taskbar](docs/screenshot.png)

- **About 27 KB** single `.exe`. No installer, no drivers, no admin rights.
- **About 45 MB RAM** and next to no CPU.
- **Traffic-light colours:** green is good, yellow is getting high, red is a problem.
- **Click-through:** it never steals focus or blocks your mouse, and it works over borderless-windowed games.
- **Crash logger:** writes every reading to a CSV once a second, so after a freeze or blue screen you can see exactly what the PC was doing right before.

## Download

1. Download `PCMonitor.zip` from the [latest release](../../releases/latest).
2. Unzip it somewhere permanent, like `C:\PCMonitor`. Logs and settings are saved next to the app, so don't run it from Downloads.
3. Run `PCMonitor.exe`.

The app isn't code-signed, so Windows SmartScreen may say *"Windows protected your PC"*. Click **More info → Run anyway**. If you'd rather not trust a downloaded `.exe`, [build it yourself](#build-it-yourself) from the source in this repo. It's one file.

## What it shows

| Item | Source | Green / yellow / red |
|---|---|---|
| **GPU** temperature (the bar shows GPU load) | `nvidia-smi` | < 70°C / 70–83°C / > 83°C |
| **CPU** usage | Windows | < 70% / 70–90% / > 90% |
| **POWER** estimate | GPU power + CPU package power + 45 W | < 350 W / 350–450 W / > 450 W |
| **RAM** in use | Windows | < 70% / 70–90% / > 90% |
| **NETWORK** download/upload speed | Your real network adapter, with VPNs and virtual adapters excluded | — |
| **PING** to 1.1.1.1 | Every 2 seconds | < 60 ms / 60–120 ms / > 120 ms |

If the GPU starts throttling because of heat or power, the GPU label changes to a red **THROTTLE**.

## Placement

The app docks on the left side of the taskbar on your **second monitor**, or on your main taskbar if you only have one. It picks up the taskbar's colour so it blends in.

To change it, right-click the tray icon (the blue **i** near the clock):

- **Dock on taskbar**: untick it to float the HUD in a screen corner instead.
- **Move to next screen** / **Move to next corner**
- **Start with Windows**: turns autostart on or off.
- **Open logs folder**
- **Exit**

## Logs

You'll find one CSV per day in `logs\`, kept for 14 days. Each row is one second:

```
time, gpu_temp_c, gpu_util_pct, gpu_power_w, gpu_power_limit_w, gpu_clock_mhz, vram_used_mb, vram_total_mb,
gpu_fan_pct, throttle_reasons, cpu_pct, ram_used_gb, cpu_power_w, est_pc_power_w, est_wall_power_w,
net_down_kbs, net_up_kbs, ping_ms, foreground_app
```

Every line is written to disk straight away, so the log survives a hard freeze or a power-button shutdown. The last rows show the state right before the crash, including which app was in focus. Open the file in Excel or Google Sheets.

## Requirements and limitations

- **Windows 10 or 11.** It uses .NET Framework 4, which is already built into Windows.
- **NVIDIA graphics card** for the GPU stats. On AMD or Intel graphics, GPU and POWER show `--`. Everything else still works.
- **CPU power** comes from the Intel RAPL counter in Windows. On AMD CPUs it isn't available, so POWER shows `--`.
- **POWER is an estimate,** not a wall-socket reading. The motherboard, drives and fans can't be measured in software, so the app adds a fixed 45 W for them.
- **Exclusive-fullscreen games draw over it,** like any other window. Use borderless or windowed mode if you want the HUD visible over a game.

## Build it yourself

You don't need Visual Studio. Windows already includes the C# compiler.

```bat
git clone https://github.com/hadialjawd/pc-monitor.git
cd pc-monitor
build.bat
```

## Privacy

The app has no telemetry and no accounts. The only network traffic it creates is a ping to `1.1.1.1` (Cloudflare DNS) to measure your latency. Logs stay on your PC.

## License

[MIT](LICENSE)
