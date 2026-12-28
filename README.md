# The Night Manager: NINA plugin

Watch your N.I.N.A. observatory from your phone (iPhone and Android): every sub as it lands with a preview and a grade,
the guiding graph, NINA's status and the sequence's progress, alerts only when something needs you, and a summary of
the night in the morning.

This repository is the **open-source NINA side** of [The Night Manager](https://www.ninanightagent.com). The plugin
talks only to The Night Manager's service, and only after you pair it with the app. The apps and the service are
separate and closed source; the plugin is the go-between, and everything it sends is in this code.

## Requirements

- N.I.N.A. **3.2** (.NET 8) or **3.3** nightly (.NET 10), on Windows. There's a build for each.
- The Night Manager app for iPhone or Android, to pair and to watch. The app is in public beta:
  [ninanightagent.com](https://www.ninanightagent.com/#beta).

## Install

Download the newest build from [Releases](https://github.com/phillippeaichinger-cyber/the-night-manager/releases/latest):

| Your NINA | Download |
|---|---|
| NINA 3.2 (the current release, most people) | [NightManager-NINA3.2.zip](https://github.com/phillippeaichinger-cyber/the-night-manager/releases/latest/download/NightManager-NINA3.2.zip) |
| NINA 3.3 nightly | [NightManager-NINA3.3.zip](https://github.com/phillippeaichinger-cyber/the-night-manager/releases/latest/download/NightManager-NINA3.3.zip) |

1. Close NINA (all instances).
2. Paste `%LOCALAPPDATA%\NINA\Plugins\3.0.0` into File Explorer's address bar.
3. Unzip the download there, so you get a folder called `The Night Manager`. If Windows blocked the zip, right-click
   it → Properties → Unblock first.
4. Start NINA, open *Options → Plugins → The Night Manager* and press **Pair**. Enter the code in the app, or on the
   pairing page in any browser.

Full guide: [ninanightagent.com/install](https://www.ninanightagent.com/install).

## What it does

| | |
|---|---|
| Live state | Camera, mount, guider, focuser, filter wheel, rotator, weather, safety monitor, dome and flat panel, as they change. Live updates every second only while someone is watching in the app. |
| Timeline | Sequence start and end, targets, filters, meridian flips, autofocus runs, dithers, guiding, parks, the dome, devices connecting and dropping out, download and save failures. |
| Sub grading | Each light frame against your own recent good frames of the same target, filter and exposure (HFR, stars, guiding, background): accept, marginal or reject, with the reason. |
| Dual-band grading | Colour cameras with a dual-band filter (NBZ, L-eXtreme, ALP-T, Duo, ...): each sub graded per channel, Hα and [O III], against tonight's subs of the same channel. |
| Night Watch | Clouds, focus drift, dew risk, guiding trouble, cooling lost and stalled sequences: one alert per problem, and one when it's resolved. |
| Readiness | Before dark: drive space, the sequence (no flip, no autofocus trigger, no dithering, no safe end?), and Target Scheduler. |
| Cull list | At the end of the night, a CSV of grades and a list of rejects next to your images. Nothing is ever deleted or moved. |
| Sequence instructions | Ten instructions: *Notify my phone*, *Ask my phone*, *Wait for go from phone*, *Wake me up*, *Send latest image*, *Note to timeline*, *Start Lock Screen tracking*, *Pause point*, *Night ending*, *Send night report*. Three triggers: *Failures to my phone*, *Progress to my phone*, *Pause from my phone*. One loop condition: *Loop until finished from phone*. (Category "The Night Manager".) |
| Remote actions | Allowed from the start: abort the sequence, and pause and resume, which act only at the plugin's own *Pause point* or *Pause from my phone* trigger in your sequence. Off until you tick them in the plugin's options: stop guiding, park, close the dome or roof, warm the camera, safe shutdown, hands-on equipment control, moving the mount and dome, starting a sequence, restarting NINA and moving rejected subs. These are confirmed with a slide on the phone, except the small hands-on controls (for example a focuser nudge, a filter change, a test shot, stopping something), which act on a tap once you have ticked hands-on control. Plans built in the app can be sent to NINA from the start: saved to the library, added to the end of the sequence, put straight after the target that is running, or, when no sequence is running, loaded in place of its targets with a backup; untick "Allow plans from the app" to stop that. Every one has its own switch in the options, except pause and resume. Each action runs once, expires after 5 minutes if the PC hasn't picked it up, and its result is reported back to the phone. |
| Home Wi-Fi link | With the phone on the same home network, live data and full-size previews come straight from the PC (HTTPS, pinned certificate, signed requests, never over a VPN). Can be switched off. |
| Startup helper | Optional, off until you turn it on: reopens NINA after a power cut or restart with the plan chosen in the app (`Launcher/NightManager.Launcher.exe`, registered at Windows logon; turning it off removes that). |
| Pier camera helper | Only for a ZWO camera plugged into the PC and chosen as a pier camera: a separate program (`PierCam/NightManager.PierCam.exe`) takes its pictures, so NINA's own ZWO camera never shares the driver with it. The plugin starts it the first time such a camera is used and it stops when NINA closes. It never runs otherwise. |
| Offline | Everything is queued on disk and sent when the internet returns. |

Works with the Advanced and classic sequencers, Target Scheduler, PHD2 and Hocus Focus.

### Dual-band grading

For one-shot-colour cameras shooting through a dual-band (Hα + [O III]) filter. A Bayer sensor's red pixels then
see almost only Hα and its green and blue pixels almost only [O III], so each light frame's raw mosaic is split by
pixel colour, without debayering: a half-size Hα image (the red pixel of every 2×2 cell) and a half-size [O III]
image (the cell's two greens and blue averaged). The pattern comes from the camera as NINA describes it (sensor type
and Bayer offsets; NINA's pixels are top-down). Each half gets:

- **sky and noise**: a sigma-clipped median, and the noise from neighbouring pixels' differences (blind to gradients
  and nebulae), both with a median that sees between a 12- or 14-bit camera's steps of 16 or 4;
- **SNR weight**: (mean deviation / noise)², the form of PixInsight's SNRWeight (pure noise reads 0.64);
- **stars**: the plugin's own star finder and shape measurement (as for FWHM on every frame), on the image with its
  large-scale light taken off so stars on nebulosity measure right; HFR, FWHM and eccentricity in half-size pixels
  (two sensor pixels), FWHM also in arcseconds;
- **score**: the median signal-to-noise of the 50 brightest stars. It follows transparency and seeing in that band:
  haze and thin cloud dim [O III] (blue-green) before Hα.

A channel with fewer than 20 stars, a star signal-to-noise under 15 or an SNR weight under 0.75 is reported as too
weak to trust, with the reason, and isn't used for the verdict. Each trusted channel is graded against a rolling
median of tonight's good subs of the same channel, target, filter and exposure (score drop, fewer stars, bigger or
more elongated stars, at the chosen grading sensitivity); the sub's grade is the worse of the two. When neither
channel can be trusted, the sub is graded on the whole frame as usual.

Which subs: colour cameras, unbinned light frames, through a filter that is dual-band. In the options (Sub grading)
each of the profile's filters is Auto (guessed from the name), Dual-band or Not dual-band. Without a filter wheel,
tick "My colour camera has a dual-band filter in front". Runs on a background thread while NINA saves, one sub at a
time (a sub is skipped rather than queued if the last is still being measured): about 6 s for a 24 MP sensor on a
desktop PC.

## Free and Pro

The plugin is free. The app is free for one rig: live view, every alert (safety ones included), the remote actions
and a few AI night reports a month. An optional Pro subscription adds several rigs and sites in one app, sharing,
coaching and nightly reports, and pays for running the service for everyone. NINA's own functions and other free
plugins' data (Target Scheduler, for example) are never behind the paywall.

## Privacy

- **Sent:** equipment state, events, frame numbers, small stretched JPEG previews of light frames (optional), file
  names (optional).
- **Never sent:** FITS or XISF files, or full paths.
- **Beta research data:** during the beta, focus runs, star measurements, temperatures and equipment
  specifications, and the site's latitude rounded to the nearest degree, are copied into our research data, filed
  under a random code and not under your account, to help build the focus and optics features (testers agree to this
  when they sign up). Never images, file names or personal details. Switch it off in *Options → The Night Manager →
  Data and privacy → Share focus and optics data for research*: the copying stops and what the research data holds
  for that rig is deleted. One exception: if the observatory's owner has switched on *Help improve SNR forecasts* in
  the app, the rig's SNR records stay until that is switched off. It is a switch per rig (per NINA profile).
- The pairing credential is stored encrypted with Windows DPAPI for your Windows user.
- Data folder: `%LOCALAPPDATA%\NINA\NightManager` (settings, the outbox queue, session state).
- Privacy policy: [ninanightagent.com/privacy](https://www.ninanightagent.com/privacy).

## Building

```powershell
# NinaTarget=3.2 (default, NINA 3.2) or 3.3 (NINA 3.3 nightly)
dotnet build -p:NinaTarget=3.2
dotnet test                                   # Core tests run on any OS; plugin tests need Windows
Copy-Item local.props.example local.props     # set NinaExecutable
dotnet build ./src/NightManager/NightManager.csproj -t:DeployPlugin
```

- `src/NightManager.Core`: everything that doesn't need NINA (contracts, outbox, sync, grading, Night Watch,
  sessions, commands, pairing, the home link). `net8.0`, so it loads in both NINA versions.
- `src/NightManager`: the NINA side (MEF exports, device consumers, events, previews, options page, sequence
  instructions).
- `src/NightManager.Launcher`: the optional Startup helper.
- `src/NightManager.PierCam`: the pier camera helper (below).

## The pier camera helper

The package includes a second small program, `PierCam/NightManager.PierCam.exe`. It is optional and is used only when
you choose a ZWO camera plugged into the PC as a pier camera (a camera that watches the kit, not NINA's imaging or
guide camera).

- **What it does:** it loads ZWO's camera driver (the `ASICamera2.dll` that comes with NINA) in its own process,
  lists the ZWO cameras, and takes pier pictures when the plugin asks. Each picture is written as a small file in
  the place the plugin names. The plugin talks to it over standard input and output only; the helper itself opens
  no network connection.
- **Why it is separate:** NINA's own ZWO imaging camera uses the same driver, and pier pictures taken inside NINA's
  process broke the imaging camera's downloads.
- **When it runs:** the plugin starts it the first time a ZWO pier camera is listed or used, keeps it running so
  the pier camera stays open, and stops it when the plugin stops. It also exits by itself when NINA's process goes
  away. It is never registered to start with Windows.
- **How to remove it:** don't choose a ZWO pier camera and it never runs. You can also delete the `PierCam` folder
  from the plugin's folder: everything else keeps working, and a ZWO pier camera then reports that the helper is
  missing.

## Support

Questions and bug reports: the [Night Manager Discord](https://discord.gg/yz2RNBPYYk) (please include NINA's log from
`%LOCALAPPDATA%\NINA\Logs`). This plugin is not supported by the N.I.N.A. team.

## AI-assisted development

Built and maintained by Phil Aichinger, with AI-assisted coding. All code has been reviewed and tested by the author.

## Licence

[Mozilla Public License 2.0](LICENSE.txt). Third-party components and their licences:
[THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt).
