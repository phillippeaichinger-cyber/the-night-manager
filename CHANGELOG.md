# Changelog

## 2.5.8 / 2.6.1 (30 Dec 2026)

- **Unpairing forgets the old account.** Pressing *Unpair*, pairing with another account, or pasting a key now deletes everything that was waiting to be sent (frames, previews, events, command results, recordings) and tonight's session, the night log, the recorder's memory and the stored best subs, for every NINA profile on the PC. What the old account's subscription includes and the limits for a sub set in its app go too, and a drive warning still open is given again to the new account. Before, what was waiting went to whichever account was paired next. Your images, NINA's own files and Target Scheduler's data are never touched, and measurements of your equipment (focus, sky, guiding) are kept on the PC: advice sent to the next account uses them. The Startup helper (off by default) keeps its last startup plan until the server next answers.
- **Nothing is queued while the PC is not paired.** What the PC keeps for itself meanwhile (tonight's session, the recorder, the best sub) is deleted at the next pairing. Before, events and frames were kept on disk and sent after pairing. Target Scheduler's history is still sent once after the first pairing, and when you ask for it in the app, whenever its subs were taken.
- **A remote action of the old account ends with it.** Commands that arrive or wait while the account changes are not run, and the answer to one that was already running is not sent to the next account.
- **Live data stops at once on Unpair**, and starts again only for the new pairing. The home Wi-Fi link gets a new key and certificate when the account changes, so phones of the old account can no longer connect.
- **Pairing again with the same account** without pressing *Unpair* first (after a reinstall, say) keeps what was waiting, as before. After *Unpair* it is gone, also for the same account.
- **NINA's list of installed plugins has the full description.** The plugin's own file now carries the same text as the plugin list, word for word; it was empty before.
- **The description and README name the features that are part of Pro.** Nothing changes in what is free; everything is open during the beta.

## 2.5.7 / 2.6.0 (29 Dec 2026)

- **Two version lines.** The NINA 3.2 build is 2.5.7 and stays on 2.5.x. The NINA 3.3 build is 2.6.0, on its own 2.6.x line, and needs NINA 3.3.0.1060 or later. Both are the same source, built from one tag.
- **Disks are sent as drive letters only.** The image folder is sent as its drive letter ("D:"), or as "Network share" for a network folder; the folder itself is no longer sent. Volume labels and the server and share names of network folders are no longer sent.
- **A missing script is named by its file name.** The readiness check no longer sends the script's folder or its arguments.
- **Startup helper:** the NINA program is named by its file name, also when it was not found, and the "NINA wasn't found" messages no longer say where it was looked for.
- **Home Wi-Fi link:** a restart that was waiting for the network to settle no longer opens the listener after the plugin has stopped or the profile has changed.

## 2.5.6 (29 Dec 2026)

- **Every remote action is off until you tick it.** On a new install the phone can change nothing on the PC: abort, pause and finish, plans from the app, stop guiding, park, roof, camera, safe shutdown, equipment, moving and sorting rejects each have a tick in the options, per NINA profile, shown again when you pair. Installs from before 2.5.6 keep the choices they had and see a notice, in NINA and at the top of the options page, until that page has been opened. The plugin's phone-dependent sequence items show a warning in NINA while their tick is off.
- **The roof never closes over an unparked mount.** Closing the roof or dome, and parking the dome, from the phone need the mount connected and reporting parked. If the park fails, safe shutdown leaves the roof alone and still warms the camera.
- **The home Wi-Fi link is off until you tick it**, and it now limits connections, drops slow requests and blocks an address after repeated failed sign-ins.
- **Less is sent.** The site's position goes to two decimals (about 1 km). The PC's network card and local addresses go only with the Guard wake tick or the home Wi-Fi link. Folder paths are cut to the file name in NINA log lines, events, command results and status texts, which takes the Windows user name in them out too. A new tick, *Data and privacy → Send NINA's log lines with failure reports* (on unless you untick it), stops log lines being kept or sent. Saved sequence files are sent as a short code and the file name. The names of the PC's NINA profiles and sequence files are sent only while the Startup helper is on. The Syncthing key is read from Syncthing's file only when you press the button, and control of Syncthing from the app is off on a new install.
- **Public parts of NINA only** for the sequencer: no private fields are read. Templates, starting a saved file, starting polar alignment and refreshing the instruction catalogue work once a sequence has started or finished since NINA opened. NINA's status-bar wording is no longer copied; the app shows the running instruction instead.
- **Builds:** release archives are built by GitHub Actions from the tagged public source, the NINA 3.3 build has its own version number (2.5.6.1), and the licence texts of the bundled libraries are in `licenses`.

## 2.5.5 (28 Dec 2026)

- **A switch for research data:** *Options → The Night Manager → Data and privacy → Share focus and optics data for research*. Ticked as before; untick it and this rig's focus and optics measurements are no longer copied into our research data, and what is held for the rig is deleted. A link beside it opens the page that says how research data is used.
- **The description says more exactly what is sent:** the plugin's description and help now name the rough latitude and the research data, state that your image files and full paths are never sent, and describe the pier camera helper that is installed with the plugin.
- **Third-party notices:** the licences of the libraries the plugin ships with are listed in `THIRD-PARTY-NOTICES.txt`.
- The plugin's copyright and author details name its maintainer, and the description says how the code is written and reviewed.

## 2.5.4 (24 Dec 2026)

- **Zoom into the newest sub from anywhere (Pro):** when you pinch into a sub in The Night Manager app away from home, the PC sends just the part you are looking at, at full resolution, and the server deletes it after a day. Nothing is sent until someone zooms. All the pieces of one sub are stretched the same way, so they join without visible edges.
- The night's best sub can be zoomed too, from the 2048 px copy this PC keeps.
- The PC keeps the newest sub's picture in memory for this (one sub, the one NINA already rendered) only when the observatory's plan includes zoom. Zooming never touches the equipment or the sequence. The Local Wi-Fi link works as before.

## 2.5.3 (24 Dec 2026, released with 2.5.4)

- **A sub is rejected when PHD2 reports the guide star lost during the exposure,** with "The guide star was lost during this sub". This also holds for the first three subs after an autofocus, which used to be taken unchecked. A sub that trailed without PHD2 reporting a lost star is not caught by this.
- **Your own limits:** in The Night Manager app you can set hard limits per rig for guiding RMS, FWHM, HFR, eccentricity and the fewest stars. A new sub over any of them is rejected and its grade says which limit. All are off until you set them; subs already graded are not changed.
- Fixed sanity rules exist as well (guiding RMS against the image scale, and star shape), but they are off by default.
- When the guide steps the plugin saw cover less than half of a sub, its grade says "Guiding figure covers only part of this sub". The grade itself is not changed by this.

## 2.5.2 (24 Dec 2026, released with 2.5.4)

- **The Launcher's start-up message says what went wrong:** when the Launcher can't get the startup plan at Windows logon, its log and status no longer always say "no network". They say there was no network only when no answer came back at all; when the server answered with an error, they say so with its code (for example HTTP 503); and when the server rejected this PC's sign-in, they say so and how to pair again: in NINA, Options → Plugins → The Night Manager → Pair, then type the code in The Night Manager app (Add observatory). A PC whose clock is off is told to correct the time instead, and a PC that isn't paired is told how to pair. The waiting, the retries and the fallback to the last saved plan are unchanged.

## 2.5.1 (24 Dec 2026, released with 2.5.4)

- **Live updates wait when the server says "too many":** when the server turns down a live session for now (its hourly limit), the plugin no longer asks again at once. It waits as long as the server says (at most an hour), plus up to 30 s more so the rigs don't all come back at the same moment; when the server doesn't say, it waits 30 s, then twice as long each time up to 15 minutes. Any other failure after asking for a session is retried after 2 s, doubling up to 2 minutes. Everything else the plugin sends is unchanged.
- **The Launcher at Windows logon, when the server says "too many":** the startup plan request waits as long as the server asks (at least 5 s) if that is within the Launcher's 3-minute wait for the network; if it is later, the Launcher goes straight on with the last saved plan (or, with none, doesn't start NINA) instead of asking again for nothing. Its log then says the server refused the plan for now, not "no network".

## 2.5.0 (10 Dec 2026)

- **A new address for the server:** the plugin now sends everything to `https://api.ninanightagent.com` instead of `https://nightmanager-77ad3.web.app`. A PC moves by itself when it updates: no pairing again, nothing to change in the options. The pairing page and the downloads stay where they were.
- **A PC clock that is off no longer says "pair again":** when the server refuses a request because the PC's clock is more than five minutes out, the plugin works out the difference from the server's time, sends the request again once with the corrected time, and keeps the correction. The NINA log and the options say "Your PC's clock is N minutes off. Night Manager corrected for it, but please fix the Windows time settings." If the server still refuses, the plugin shows Offline and keeps the data to send later.
- **A phone never keeps an old "Safe":** when a live update failed to send, a value that had not changed since (unsafe after safe, say) was never sent again, and the phone kept the old one. After a failed send the next update now carries everything.
- **A command NINA stopped in the middle of is answered:** if NINA closes or crashes while a command from the phone is running (a park, a roof close), the plugin answers it at the next start as "Interrupted: NINA stopped while this was running, so whether it finished is unknown. Check the PC before trying again." It is never run again by itself.
- **No more "Switch Filter failed" for a colour camera without a filter wheel:** Target Scheduler names a filter for every exposure, so a colour camera with no wheel (a piggybacked scope sharing projects with a mono one) had its filter change fail before each frame, and each failure went to the phone as a warning. Now, when the NINA profile has no filter wheel chosen, a filter change that fails with the sequence carrying on is not an alert: the timeline gets one line a night ("Filter changes skipped: no filter wheel in this profile"). When a wheel is chosen in the profile and is not connected, the first failed filter change of the night is sent as a warning and the later ones that night are not. A connected wheel that fails to move warns every time, as before, and so does any failure NINA stops the sequence or leaves the block for. For plugins already out, the server stops pushing these for rigs it has never seen with a filter wheel.
- **Dev plugin only: the hub link (dual-send), off until the server switches it on.** When the server's answer to a check-in carries `hub: { mode: "dual", url: "wss://…" }`, the plugin opens one WebSocket to the hub, signed with the pairing it already has (no new secret on the PC), and sends it a second copy of what goes to Firebase and the server today: the rig's full live state on every connect with the last 15 minutes of guiding, then changes at most once a second whether or not anyone has the app open; the night's ten-minute guide blocks; every record and command result (kept on disk until the hub confirms it stored them); and commands can arrive over it. Firebase, check-ins and the queue for the server work exactly as before and never wait for the hub: with the hub down, slow or restarting nothing is delayed, dropped or set aside for the server. Without the field (today's servers) nothing changes, and the normal plugin ignores it in this version. "Live updates" off means no hub connection at all, "Live guide graph" off means no guide steps or night blocks to it, and low bandwidth sends every 5 s (every 15 s while nobody watches). The NINA log gets one line when the hub goes, one when it is back and a summary every ten minutes. Details in docs/HUB-CLIENT-PLUGIN.md.
- **A command never runs twice:** a command's id is written to disk before the command runs (it was written after), so a command delivered again after NINA stopped half-way through it, by the server or by the hub, is not run a second time.

## 2.4.1 (dev, 2 Dec 2026)

- **Dev plugin only: a new address for the dev server.** The dev build now sends everything to `https://dev-api.ninanightagent.com` instead of `https://nightmanager-dev.web.app`. A PC with the dev plugin moves by itself when it updates: no pairing again, nothing to change in the options. The pairing page and the downloads stay where they were. The normal plugin is unchanged.

## 2.4.0 (1 Dec 2026)

- **Restart a frozen NINA from the phone (Pro):** new tick under Startup, "Allow restarting NINA from the app" (off by default). The Launcher then stays running as a small watcher. When someone asks from the app it asks NINA to close, opens it again with the same profile and sequence, and the plugin starts the sequence again only when the safety monitor says safe. Forcing NINA closed is a separate second confirmation. It never restarts NINA by itself, and with two NINA instances on a PC it only touches the one asked for. Rules in docs/RESTART-NINA.md.
- **Windows checks in the readiness report (Pro):** a restart pending for updates, active hours against tonight's darkness, sleep and hibernate timeouts, the screen turning off on Modern Standby PCs, USB selective suspend and a clock out of step, each with the exact Windows setting to change. Read-only; settings that can't be read are listed as "couldn't check".
- **"Pause from my phone" trigger:** add it to a sequence and Pause in the app holds after the sub being taken, until Resume.
- **Skip this target:** NINA's own skip on the running target block, from the app (needs "Move the mount and dome from the app").
- **The owner's plan on the PC:** the plugin keeps the plan flags from the server and applies them to commands sent straight from a phone on the PC's Wi-Fi, to loop progress kept after a restart, and to the power box's port list. Emergency actions are never refused, and nothing is locked while the flags have never been received.
- **Move rejected subs (from the phone, Pro):** for a finished night, the app can ask this PC to move that night's rejected subs into a folder called `rejected` beside them (or the folder set under Remote actions: a name or path relative to each sub's folder, with `{night}`, `{target}` and `{filter}`). Off until you tick "Move rejected subs" in the options. Only when pressed, never while a sequence is running. Files are renamed on their own drive: nothing is deleted, copied or overwritten; a folder on another drive is refused; a file open in another program is left alone. Marginal subs are never moved. Subs Target Scheduler took and grades follow Target Scheduler's verdict (its database is only read; subs it has not graded yet are left alone). Undo from the app puts the files back, and every move is logged in `reject-moves.log` in the rig's data folder. Works for nights that end after this version is installed.

- **Sub grading remembers the rig's usual:** next to the rolling comparison with recent subs (which starts empty after every autofocus and takes its first three subs unchecked), each rig now keeps a lasting reference on the PC: its star size through each filter over the last 30 nights (in arcseconds, brought to the zenith), and how bright each target's stars are on a clear night. A sub with stars 35 % bigger than usual, or 30 % dimmer than the target's clear nights, is marked marginal with the reason, also in the first subs after an autofocus. It never rejects a sub on its own, exists only after three nights, and is built from accepted subs. Grading sensitivity moves its thresholds too (Relaxed 50 % / 40 %, Strict 25 % / 20 %).
- **Star brightness that follows the same stars (`fieldFlux`):** each light frame's report carries the brightness of its field's reference stars, a list of up to 80 well-exposed stars kept per target, filter and camera setting, found again in every sub through dithers and meridian flips. The server uses it to count hazy subs for less. The older `starFlux` is still sent.

- **Read noise from pairs of bias frames (sub-length advice):** read noise is now measured from the difference of two frames at the same camera setting, where the sensor's fixed pattern (column offsets, each pixel's own offset, hot pixels, amplifier glow) cancels. A single frame counts the column and pixel pattern as noise, which read a few percent high and leaned the advice towards longer subs. Frames are paired as NINA takes them and from the calibration library on disk (same camera, gain, offset, binning, readout mode, frame type and size, sensor temperatures within 5 °C); three bias frames give three pairs and the middle one is used. A setting with only one frame still gets a figure from that frame, and the advice says it is less exact. Figures from earlier versions are kept until a pair replaces them: the library is looked through again once after the update.
- **Noise measured between the value steps:** background noise and read noise were taken with a plain median of whole-number differences, which lands on a step: half an ADU on a 16-bit camera (5 % at 10 ADU), and 8 ADU on a 12-bit camera such as the ASI1600, whose bias frames could only read 50, 67 or 84 ADU. The spread is now read between the steps, so the sub-length advice and each sub's background noise (`bgNoise`) are right on 12-bit and 14-bit cameras too.
- **Stacked masters are never mistaken for single frames:** a floating-point master (PixInsight keeps the type "Bias" and writes no frame count) is skipped when looking for read-noise frames.
- **No phone can receive alerts from this PC:** the options page says so in red, with the reason (nobody signed in with notifications allowed, the phone's registration was dropped, notifications switched off) and what to do. The state comes with the server's answer to each check-in: no extra request.
- **Send a test alert:** a button in the pairing card sends a test from this PC to every phone that gets this observatory's alerts and lists each step with a tick or the plain reason it failed ("Arrived on Phil's iPhone in 2 seconds"). It is marked as a test and starts nothing.

## 2.3.0 (26 Nov 2026)

Everything in 2.2.4–2.2.6, plus these fixes from the release review:

- **Dual-band grading keeps the whole frame's checks:** a sub rejected for guiding (RMS well above tonight's usual) or marked down for a bright sky (moon, dawn, high cloud) stays so even when its Hα and [O III] channels look fine; the reasons are kept.
- **Lighter on the PC while NINA saves:** the dual-band split only builds the two planes it grades; the target signal and dual-band measurements take turns instead of running together, the colour planes use at most half the cores, and a dual-band measurement that runs long is stopped (the sub is graded on the whole frame).
- **Tonight's plan:** the block Target Scheduler is imaging now carries its target id and a sub count from TS's database (never "0 subs"), and is dropped once NINA's sequence stops, so a stopped night doesn't show a stale "now".

## 2.2.6 (dev, 23 Nov 2026)

- **Target signal per light frame (SNR outlook):** every light frame's report carries `tgt`, the target's signal in its faint and bright areas, the background noise and sky, measured on a 2×2 bin after the background's gradient and vignetting are flattened (a smooth fit to the sky, subtracted). The server adds these up into the target's real signal-to-noise per filter, and hours to a goal SNR. A colour camera also gets red, green and blue separately (Hα shows in red, [O III] in green and blue), using the Bayer pattern NINA reports. About 0.1 s per 26 MP frame on a background thread while NINA saves.
- **Dual-band grading (colour cameras):** a sub through a dual-band filter (Hα + [O III]: IDAS NBZ, Optolong L-eXtreme / L-eNhance / L-Ultimate, Antlia ALP-T, Askar ColorMagic / D1 / D2, STC Duo, Radian Triad / Quad, ZWO Duo-band...) is measured per channel: the raw mosaic split by pixel colour without debayering, Hα from the red pixels and [O III] from the greens and blue. Each channel gets its stars, HFR, FWHM, eccentricity, sky, noise and a score (median star signal-to-noise), and is graded against tonight's subs of the same channel and target ("[O III] stars 50 % weaker than tonight's usual"). The sub's grade is the worse of the two; a channel too weak to judge by never rejects a sub on its own, and says so. Measured on a background thread while NINA saves (one sub at a time; a few seconds for a 24 MP sensor). New options under Sub grading: a setting per filter (Auto from the name, Dual-band, Not dual-band) and "My colour camera has a dual-band filter in front" for rigs without a filter wheel. Noise and sky use a median that sees between a 12/14-bit camera's steps.

## 2.2.5 (dev, 21 Nov 2026)

- **Readout modes, any camera:** the rig state lists every readout mode the camera's driver reports (a QHY600's Photographic, High Gain, Extended Fullwell…), NINA's modes for snapshots and for sequences, and the camera's own gain, offset and binning limits.
- **Test shots in a readout mode:** a shot or loop from the phone can use any of the camera's modes, gain and offset; NINA's snapshot readout setting is put back afterwards.
- **Readout check before dark (Pro):** set a preferred mode for broadband and for narrowband filters in the app; the readiness check warns when NINA's readout mode for sequences differs for tonight's first target. It never changes the mode.

## 2.2.4 (dev, 21 Nov 2026)

- **Remote site:** the option is now just "Remote site" with one short status line; the Home Wi-Fi link above already explains the link.
- Tonight's plan no longer contradicts what Target Scheduler is imaging. TS's preview plans from scratch and doesn't know TS is part-way through a target (a mosaic panel, say), so it could name a different target for now. The target being imaged (from TS's live announcements) now leads the plan, marked `live`, until its block ends; TS's preview is asked from that time for the rest of the night. Same for tonight in the 7-night forecast.

## 2.2.3 (dev)

- Status-only check-ins at most every 20 s: wobbling readings (mount drifting, wind, power box) no longer make a twin-rig PC hit the server's limit and flicker "Offline". Frames, alerts and command results still go at once.

## 2.2.2 (dev, 12 Nov 2026)

- **Night readings in the blocks:** a reading a minute (temperatures, focus, altitude, weather, guiding) goes with each ten-minute guiding block, so the server writes its history only every 10 minutes.
- **14-day copy of the night (Pro):** once the night is over, its whole guiding and readings go to the cloud as one small file, so past nights show their guiding in the app.
- **Fewer live sends:** guide steps on their own go every 2 seconds, and a new "Slow or metered internet" option sends live updates every 5 seconds.
- **ZWO pier cameras:** a camera whose name matches another plugged-in camera isn't used as the pier camera, so it can never take NINA's camera by mistake.

## 2.2.1 (dev, 11 Nov 2026)

- **Guiding RMS matches NINA:** worked out as PHD2 and NINA do (the star's steady offset taken out, NINA's last 100 steps or your profile's history size, dithers left out until settled), with the unit NINA uses.
- **Guiding straight away:** when the app opens it gets the last 15 minutes of guide steps at once, so the graph and RMS are full immediately.
- **Whole night's guiding:** every guide step is kept on the PC and sent once in ten-minute blocks, so the app shows the whole night's guiding when it opens, and the morning after.
- **ZWO pier cameras:** pictures are taken by a separate helper program and only between the imaging camera's downloads, so they no longer break the imaging camera's downloads.

## 2.2.0 (dev, 8 Nov 2026)

- **Power ports:** power-cycle a switch port from the phone, with live gauges.
- **Triggers:** the phone shows each trigger's state (autofocus, dither, meridian flip time), read from NINA and PHD2 without changing anything.
- **Sequences:** reset a sequence from the phone (or automatically at dusk), a warning when the sequence file changed on disk, and loop progress kept across a NINA restart.
- **Flight recorder:** the last minutes before a failure (guiding, focus, mount, weather) kept in a small memory buffer and sent only when something goes wrong. Pro.
- **Night analysis:** declination drift samples for the polar alignment trend, and median star counts per frame for signal-to-noise per filter. Pro.
- **Full-size best sub:** one 2048 px picture of the night's best sub kept on the PC, sent only when someone taps Save full size (straight over Wi-Fi when the phone is at home). Pro.
- **Fix:** five commands the app can send (readiness check, exposure and focus advice, filter bandwidths, history import) were refused as "unknown command".

## 2.1.4 (unreleased)

- **Connect equipment shows its progress:** the phone sees which device NINA is on ("Connecting 3 of 6 · Focuser")
  and, at the end, which devices didn't connect and why. A device that's chosen in the profile but doesn't answer
  (unplugged, or a driver window open on the PC) gets 30 seconds, then the next one is tried. Stop works between
  devices.
- **Notify my phone and Send latest image never fail silently:** when the message can't reach the app at all (NINA
  not paired, The Night Manager switched off for this profile, the observatory unlinked, the rig over the plan's
  limit, the server refusing it) the instruction fails with the reason in NINA. When the internet is down it's
  queued as before, and NINA shows a warning saying so. Very long titles and messages are shortened instead of being
  dropped by the server.
- **Start a sequence from the phone:** the one loaded in the Advanced Sequencer, or a saved sequence from NINA's
  default sequence folder (loaded first; the sequence it replaces is kept in "NightManager backups"). Needs "Move the
  mount and dome" and "Allow starting the sequence from the app"; never while a sequence runs.
- **NINA status without leftovers:** status-bar lines NINA leaves behind ("Weather: Connecting" for a connected
  weather station, an autofocus from last night that never reported finishing) are no longer sent, so an idle NINA
  shows as idle. An autofocus that goes 45 minutes without a new point is given up even if NINA still marks it as
  running.

## 2.1.3 (2 Nov 2026)

- **Tonight's numbers count light subs only:** "Subs" is the lights taken and kept, "Usable" is the kept lights'
  exposure time (rejected subs no longer count), and flats, darks, dark flats and bias frames are counted on their
  own and shown as "Calibration: 30 flats · 20 darks · 50 bias".
- **Sub-length advice, guiding:** the app now shows what actually happened at each sub length you use (how many
  subs had guiding over the limit, out of how many), counts nights that were poor from start to finish separately
  and leaves them out of the estimate of how long subs can be, and labels that estimate as one.
- **Sub-length advice, read noise:** says exactly which frames are needed (single bias frames, dark flats or short
  darks at the gain, offset and binning you image with) and how many subs are still to come before the advice is
  ready. Stacked masters are never used for read noise, even when the stacker labels them "BIAS": a master's noise
  is far below the camera's read noise and would make every suggestion far too short.
- **Star FWHM and eccentricity on every sub,** whatever NINA version: the plugin now measures them itself (nine
  patches across the frame, in the background while NINA saves, a fraction of a second on a 26 MP sub) when NINA's
  star detector doesn't, so sub cards on NINA 3.2 show them too. NINA's own values are still used when it has them.

## 2.1.2 (31 Oct 2026)

- **Connect all** no longer gets stuck on rigs that don't have every kind of device: it skips anything with no
  device chosen in the NINA profile (a rotator, dome, flat panel, switch, weather or safety monitor you don't
  have) and connects the rest.

## 2.1.1 (30 Oct 2026)

- **Equipment control from the phone:** connect everything (or one device at a time), cool the camera, take a test
  shot or loop, focus and autofocus, change filter, guide, rotator, flat panel and power switches. Off until you
  tick **Equipment control** in the options; never while a sequence is running (except cooling, stopping and
  switches).
- **Move the mount and dome** (its own tick, off by default): unpark, slew, slew and centre, home, tracking, the
  dome, polar alignment (with the Three Point Polar Alignment plugin) and starting the sequence. Stop and close
  always work.
- Over the home Wi-Fi link these commands work without internet too.

## 2.1.0 (24 Oct 2026)

- **Home Wi-Fi link:** when your phone is on the same home network as the PC, it gets live data and full-size
  previews straight from the PC (HTTPS, pinned certificate, signed requests; never over a VPN), and keeps working
  without internet. Can be switched off for remote observatories.
- **Startup helper** (optional, off until you turn it on): opens NINA again after a power cut or restart, with the
  startup plan chosen in the app, and applies the Syncthing upload window at logon.
- Syncthing: pause, resume and "sync now" from the app act straight away.
- The startup plan lists the profile that's open in NINA (it was missed while NINA held it open).
- The night ends at astronomical dawn once the last subs and dawn flats are in, even while a looping sequence runs.
- Re-pairing says whether the PC reconnected to its existing observatory or made a new one.

## 2.0.1 (22 Oct 2026)

- Rig equipment (telescope, focal length and ratio, aperture, sensor, focuser step, filter wheel) is read from the
  NINA profile for the focus and optics models.

## 2.0.0 (15 Oct 2026)

- Observatory cameras in two sections: **pier cameras** (the kit: pictures on a schedule and on any warning or
  alarm) and **all-sky cameras** (the sky, run by their own software: pictures on a schedule and when the safety
  status changes). Existing cameras ticked "all-sky" move to that section by themselves.
- Pier cameras can be a **ZWO camera plugged into the PC** (not NINA's or the guide camera), through ZWO's driver that
  NINA installs: one short exposure in memory, shrunk, sent and never saved. Daylight and darkness settings switch at
  nautical twilight and find their own exposure; after dark it never exceeds the cap (default 2 s, at most 10 s).

Complete rebuild for NINA 3.3 / .NET 10.

- Pair with a short code from the app; no API keys to copy.
- API v2: one signed, batched, idempotent ingest endpoint; the secret never leaves the PC.
- Durable on-disk outbox: no data lost during internet outages or NINA restarts.
- Strongly typed, push-based equipment state (replaces 10 s reflection polling).
- Timeline events for sequence, target, filter, flips, autofocus, dithers, guiding, parking, dome, devices and failures.
- Sub grading with reasons, plus a cull list written next to the images at the end of the night.
- Night Watch incidents: clouds, focus drift, dew risk, guiding degraded, cooling lost, no frames.
- Plugin-owned sessions with per-target / per-filter totals (fixes always-zero exposure totals).
- Thumbnails from NINA's rendered preview (works for XISF; no SkiaSharp/SQLite native dependencies).
- Remote actions with an owner-controlled allow-list, expiry, de-duplication and confirmation.
- Sequencer instructions: "Notify my phone", "End night & send report".
- Real twilight times from NINA's ephemeris.
