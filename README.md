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
| Cull list | At the end of the night, a CSV of grades and a list of rejects next to your images. None of your images or NINA's files is ever deleted, and none is moved unless you tick *Move rejected subs* (below). |
| Sequence instructions | Ten instructions: *Notify my phone*, *Ask my phone*, *Wait for go from phone*, *Wake me up*, *Send latest image*, *Note to timeline*, *Start Lock Screen tracking*, *Pause point*, *Night ending*, *Send night report*. Three triggers: *Failures to my phone*, *Progress to my phone*, *Pause from my phone*. One loop condition: *Loop until finished from phone*. (Category "The Night Manager".) |
| Remote actions | All off on a new install; ticked in the plugin's options, per NINA profile, shown again when you pair: abort the sequence; pause, resume, finish the night and answers to the sequence's phone instructions (one tick; pause acts only at the plugin's own *Pause point* or *Pause from my phone* trigger); plans from the app (a second tick lets a plan start the sequence); stop guiding; park; close the dome or roof; warm the camera; safe shutdown; hands-on equipment control; moving the mount and dome (one tick: unpark, slew, centre, home, tracking, opening the dome, polar alignment, and starting, resetting or skipping a target in the loaded sequence); moving rejected subs. NINA carries each out the normal way. Confirmed with a slide in the app, except the small hands-on controls (a focuser nudge, a filter change, a test shot, stopping something), which act on a tap. Installs from before 2.5.6 keep the choices they had and see a notice, in NINA and at the top of the options page, until that page has been opened. The plugin's phone-dependent sequence items show a warning in NINA while their tick is off. |
| Without a tick | Things that change nothing outside the plugin: refresh the status, run the readiness check, work out exposure or focus advice, send again past imaging history, the night's best sub or zoomed parts of a sub this PC holds, and the plugin's own settings set in the app (filter bandwidths, preferred readout modes, your grading limits, "my optics changed"). Restarting NINA is done by the Startup helper and has its own tick there. Pausing uploads needs Syncthing's own *Allow control from the app* tick, off by default. |
| Roof and dome | Never closed, and the dome never parked, from the phone unless the mount is connected and reports parked. If the park fails, safe shutdown leaves the roof alone, says so, and still warms the camera. |
| Move rejected subs | Only if ticked, and only when you press it in the app for a finished night: that night's rejects are renamed into a *rejected* folder beside them on the same drive, with Undo. Never deleted, copied or overwritten. |
| Home Wi-Fi link | Off until you tick *Let phones on this network connect to this PC* and the PC is paired. Then a phone on the same home network gets live data and full-size previews straight from the PC (HTTPS, pinned certificate, signed requests, never over a VPN). At most 16 connections (4 per address), a request's headers must arrive within 5 seconds, and an address is blocked for 5 minutes after 5 failed sign-ins in a minute. The link's key and the PC's addresses reach your observatory members' phones through the service, only while the link is on. |
| Sequencer | Public parts of NINA only, no private members. Some public ones are read by name: the public properties of sequence instructions, triggers and conditions (read for the app's sequence editor, readiness check and progress; set when you edit a sequence in the app or reset its progress), the image-prepared event and another plugin's polar alignment messages. Two kinds of item are recognised by their type name (date-time providers and the polar alignment instruction). NINA gives a plugin its list of instructions only once a sequence has started or finished since NINA opened, so until then building templates and sequences on the phone, starting a saved sequence file and starting polar alignment wait, and the instruction catalogue is the one saved last session. NINA's status-bar wording is not copied; the app shows the running instruction. |
| Startup helper | Optional, off until you turn it on: reopens NINA after a power cut or restart with the plan chosen in the app (`Launcher/NightManager.Launcher.exe`, registered at Windows logon; turning it off removes that). After a change of account it keeps its last startup plan until the server next answers. |
| Pier camera helper | Only for a ZWO camera plugged into the PC and chosen as a pier camera: a separate program (`PierCam/NightManager.PierCam.exe`) takes its pictures, so NINA's own ZWO camera never shares the driver with it. The plugin starts it the first time such a camera is used and it stops when NINA closes. It never runs otherwise. |
| Offline | Everything is queued on disk and sent when the internet returns. Nothing is queued while the PC is not paired, and unpairing or pairing with another account deletes what was waiting for the old one, tonight's session, the night log, the stored best subs and the limits for a sub set in its app. Your images, NINA's files and Target Scheduler's data are never touched; measurements of your equipment (focus, sky, guiding) are kept on the PC, and advice sent to the next account uses them. Target Scheduler's history can be sent to the next account too, whenever its subs were taken. |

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

The plugin is free. The app is free for one rig: live view, every alert (safety ones included), most remote
actions (stopping, parking, closing and warming always) and a few AI night reports a month. An optional Pro
subscription adds several rigs and sites in one app, sharing, coaching, nightly reports, power box ports, drawing a
horizon, sequence resets and progress kept after a restart, readiness checks and advice, the Startup helper,
observatory cameras, Syncthing, and zooming into subs away from home, and pays for running the service for everyone. NINA's own functions and other free
plugins' data (Target Scheduler, for example) are never behind the paywall.

## Privacy

- **Sent:** equipment state, events, frame numbers, small stretched JPEG previews of light frames (optional), each
  sub's file name (optional, never its folder), the PC's name, and the site's position to two decimals of a degree
  (about 1 km) with its elevation.
- **Each with its own switch:** pictures from pier cameras you add in the options (none unless you add one); Target
  Scheduler's projects, plan and history (the *Target Scheduler* tick); the loaded sequence and NINA's list of
  instructions (only with *Plans from the app* ticked).
- **Disks:** drive letters with their free and total space, and which one holds the images and which Windows. A
  network folder is called "Network share". Never a folder, a volume label, or a server or share name.
- **A missing script** the sequence runs is named in the readiness check by its file name only, without its folder
  or its arguments.
- **With Syncthing linked:** its folders (IDs and labels) and devices (IDs and names), with their sync state.
- **Only with the Startup helper on:** the names of this PC's NINA profiles and saved sequence files, and the NINA
  program's file name, so the app can offer its choices. Never the folders they are in. Off: the service is told only that it is off, which also replaces what an earlier version sent.
- **Only with a tick:** the PC's network card address (MAC) and local addresses, with *Let an Observatory Guard wake
  this PC* or the home Wi-Fi link.
- **Around a failure:** NINA's warning and error log lines of those minutes, with folder paths cut to the file name
  (the Windows user name in a path goes with it; an account written as `PC\user` or `user@PC` becomes placeholders).
  Untick *Options → The Night Manager → Data and privacy → Send NINA's log lines with failure reports* and no log line is
  kept or sent; the rest of the failure report (figures, events, devices) still goes. Folder paths are removed in the same way from events, command
  results and status texts.
- **Saved sequence files** are listed as a short code and the file name, never the full path; the plugin looks the
  code up in its own list to open one.
- **Only with the start-sequence tick on** (*Allow starting the sequence from the app*): saved sequences are also
  listed by their path inside NINA's sequence folder, so the names of subfolders there are sent ("Winter/M31.json").
- **Syncthing:** the API key is read from Syncthing's own file only when you press the button for it.
- **Never sent:** FITS or XISF files.
- **Beta research data:** during the beta, focus runs, star measurements, temperatures and equipment
  specifications, and the site's latitude rounded to the nearest degree, are copied into our research data, filed
  under a random code and not under your account, to help build the focus and optics features (testers agree to this
  when they sign up). Never images, file names or personal details. Switch it off in *Options → The Night Manager →
  Data and privacy → Share focus and optics data for research*: the copying stops and what the research data holds
  for that rig is deleted. One exception: if the observatory's owner has switched on *Help improve SNR forecasts* in
  the app, the rig's SNR records stay until that is switched off. It is a switch per rig (per NINA profile).
- The pairing credential is stored encrypted with Windows DPAPI for your Windows user.
- Data folder: `%LOCALAPPDATA%\NINA\NightManager` (settings, the outbox queue, session state, the night's best sub,
  the saved instruction catalogue). Backups made before a plan or sequence from the app replaces the loaded one go
  to `Documents\N.I.N.A\NightManager backups`.
- A horizon you draw in the app is saved in `Documents\N.I.N.A\Horizons` and chosen in the NINA profile's horizon
  setting (needs the hands-on equipment tick).
- Privacy policy: [ninanightagent.com/privacy](https://www.ninanightagent.com/privacy).

## Building

```powershell
# NinaTarget=3.2 (default, NINA 3.2) or 3.3 (NINA 3.3 nightly)
dotnet build -p:NinaTarget=3.2
dotnet test                                   # Core tests run on any OS; plugin tests need Windows
Copy-Item local.props.example local.props     # set NinaExecutable
dotnet build ./src/NightManager/NightManager.csproj -t:DeployPlugin
```

The tests include source guards (`tests/NightManager.Core.Tests/NinaRulesGuardTests.cs`): they fail on reflection
into non-public members, on a new blocking wait in the code that runs inside NINA, and if the description loses its
required lines or grows past NINA's length limit.

### Release archives

`build/package.sh` builds both NINA versions, runs the tests and writes the release archives with their checksums
(`artifacts/release`). It is plain bash (Git Bash on Windows, or Linux) and needs the .NET SDK named in `global.json`
and Python 3. The GitHub workflows run the same script: `.github/workflows/ci.yml` on every push, and
`.github/workflows/release.yml` on a version tag, which builds the archives from the tagged commit and creates the
release.

How a release is made: the source is pushed to `main`; once `ci.yml` is green on that commit, the commit is tagged
`va.b.c`; `release.yml` checks the tag against `Plugin.props`, builds, tests and packs from the tag and publishes the
archives with `SHA256SUMS.txt`. Nothing is built anywhere else and uploaded. Tags are never moved.

Versions: `Plugin.props` holds two lines. `Version` is the NINA 3.2 build, always `a.b.c.0` (the 2.5.x line);
`Nina33Version` is the NINA 3.3 build on its own higher line (2.6.x), with NINA 3.3.0.1060 as its minimum. Both are
built from the same commit; the tag is `va.b.c` of the NINA 3.2 line. Each assembly's informational version ends with the commit it was built from.

The licence texts of the libraries shipped alongside (LibVLC, LibVLCSharp, the .NET libraries) are in `licenses/` and
go into every archive; `THIRD-PARTY-NOTICES.txt` says which applies to what.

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
