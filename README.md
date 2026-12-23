<img src="docs/logo.png" width="128" alt="Doom's Magic symbol">

# doom's magic

doom's magic is an open-source version of skydive, the desktop assistant chatgpt launched. you talk or type, and it answers on screen, or out loud if you turn on speak replies. it points at things on your screen and works in your apps. you pick the model: a cloud one, a local one or your own endpoint. many everyday requests need no model at all.

it is a native mac app that lives in the menu bar, with a windows port.
# If you find this repo useful, please consider giving it a ⭐! It helps the project reach more people and gives me a better sense of how much interest there is in its continued development.
**on this page:** [download](#download) · [first steps](#first-steps) · [works with no model](#works-with-no-model) · [models](#models) · [faq](#faq) · [build](#build)

## download

| | mac | windows |
|---|---|---|
| **file** | [DoomsMagic-Mac.dmg](../../releases/latest/download/DoomsMagic-Mac.dmg) | [DoomsMagic-Windows.zip](../../releases) |
| **runs on** | apple silicon macs, macos 14 or later | x64 pcs, windows 10 (2004 or later) and windows 11 |
| **first run** | the build is ad hoc signed, so macos blocks it the first time. don't press return on that first dialog: its default button is move to trash. close it, then open system settings, privacy & security, scroll to the bottom and click open anyway. | unzip it and run `DoomsMagic.exe`. the build is unsigned, so windows smartscreen warns you the first time: more info, run anyway. |
| **more** | [all releases](../../releases) | setup is in [Windows/README.md](Windows/README.md). the source is in [Windows](Windows). |

there is no build for intel macs, linux, android or ios.

## first steps

| to | mac | windows |
|---|---|---|
| **type a request** | click the mark or press `⌥⌘G`, type and press return | click the mark or press `Ctrl+Alt+G`, type and press enter |
| **talk** | tap the mic | press `Ctrl+D` or the mic button and wait for "listening" |
| **stop** | press stop or esc, or say "stop" | press the square or esc, or say "stop" |
| **see what is missing** | say or type "check my setup", or pick check setup… in the menu | pick permissions… from the tray icon |
| **add a model** | settings | the grid button or the tray icon, under models and voice |

typed and spoken requests run the same commands.

## works with no model

opening apps, shortcuts like "new tab" or "scroll down", charts, sums, diagrams and clocks run on your computer with no model call. these examples are from the windows build:

| say | what happens |
|---|---|
| "open calculator" · "switch to edge" | opens the app or brings it to the front |
| "open a new tab" · "scroll down" · "close this tab" | presses the shortcut in the app in front |
| "make a bar chart with live 2, fixture 44, partial 20" · "make it a pie chart" | draws the chart, then redraws it as a pie |
| "what is 84 times 36" · "open calculator and add 2 and 2" | does the sum |
| "draw a clock" · "set the clock to 10:10" | draws a clock you can change and save |
| "draw what we talk about" · "add to diagram: speech under voice control" | starts a live diagram, then adds a part to it |
| "show my files" | shows the newest file it saved |

anything that has to read your screen, a summary, or a chart from a description needs a model.

## parallel assistants

ask while doom's magic is busy and the request waits its turn on the same assistant. say "meanwhile…" or "in parallel…" to run something alongside in another assistant, up to three at once. a finished extra assistant closes by itself after a few seconds, unless it still shows or plays something, like a panel on the other screen, the movie editor or music. hover over it to keep it open, or close it sooner with ×.

## models

none ships with it. you pick a provider in settings, then add your key and a model id. every provider takes your own url: https anywhere, or http on localhost.

| provider | what it is | notes |
|---|---|---|
| **openai compatible** | any chat completions endpoint, in the cloud or on your own machine | for screen help with a local model, point this at one that takes images |
| **anthropic messages** | anthropic's messages api | |
| **gemini** | google's generatecontent api | |
| **custom json** | your own request and response shape | |
| **mac tools** · **windows tools** | a text-only model server on your own machine, at `127.0.0.1:8080` unless you change the url | doom's magic starts no server, you run one yourself |

a model that takes images can use the screen. a text-only model can still act, from the list of controls the front app names.

## faq

### getting started

| question | answer |
|---|---|
| **it does nothing when i ask. why?** | **mac:** say or type "check my setup", or pick check setup… in the menu. it lists what is missing and how to fix it: a permission, a model, a key, dictation, or a switch that is off. a new model starts with screen context and actions off, so it can only answer in words until you turn them on in settings.<br>**windows:** pick permissions… from the tray icon to see what windows blocks. then look at the model under models and voice: with "use screen context" off it can't see the screen, and with desktop actions off it can still press shortcuts, type and open apps, but asks before each one. |
| **the mic does nothing.** | **mac:** doom's magic recognises speech on your mac, and macos allows that only when dictation is on. turn dictation on in system settings, under keyboard, then tap the mic again. or turn on apple's servers in doom's magic's voice settings, which sends what you say to apple.<br>**windows:** speech is recognised on your pc: by the bundled whisper model on an english windows, by the windows speech recognizer otherwise. if windows keeps the microphone off, the first-run window and the bar name the switch to turn on.<br>typing always works. |
| **can i type instead of talking?** | yes. see [first steps](#first-steps). |
| **can i stop it?** | press stop or esc, or say "stop". a model's actions are off by default.<br>**mac:** with them on, each one asks "allow once" first. turn on "run desktop actions without asking each time" and ordinary clicks, keys, tabs and typing just run. a message goes without asking when you said both the person and the exact words. it still asks before any other sending, deleting, paying or changing settings. moving the mouse or typing while it drives the pointer pauses the task: it goes on once you have let go for a second and a half and the app is in front again, and esc stops it. "send it", "allow once" or "no", said or typed, answers a question on the bar. it pauses after 24 actions.<br>**windows:** what you spell out yourself, like "click 7 in calculator" or "scroll down", runs at once. steps that can change or lose your work ask "allow once" first, and sending, deleting, passwords and terminals ask every time. if you move the mouse, click or type while it works, it gives control back to you. a request stops after ten steps. |
| **are the clips real?** | the windows clips are each one continuous take at real speed with every request spoken. the mac clips and the video at the top were recorded with an earlier build: their requests were played from recorded audio or typed, and the top video is sped up and cut. |

### models, speed and cost

| question | answer |
|---|---|
| **which model does it use?** | none ships with it. see [models](#models). |
| **can it run locally, or on my own endpoint?** | yes. every provider takes your own url, and with a local model nothing has to leave your computer. |
| **how fast is it?** | built-in commands run with no model call. on one mac on 2026-12-17, a command like "make it a pie chart" or "show my files" acted about 1.0 to 1.1 s after you stop talking, and most of that is the pause that decides you have finished.<br>everything else waits on your model: one call for an answer, and one per step when it acts. on the mac the model may return up to four steps it is already sure of in one reply, and the first runs while the rest are still arriving. on that mac's own recorded requests `gpt-6-luna` took a median 2.8 s a step, and 2.2 s at low reasoning effort.<br>`--timings` records the same times on your own machine, on the mac and on windows. |
| **what does it cost?** | doom's magic has no prices. you pay your model provider. in that mac replay a step sent about 2,100 tokens, nearly all of them cached after the first, and got about 150 to 200 back. commands that run on your computer cost nothing. |

### privacy

| question | answer |
|---|---|
| **what leaves my computer?** | only what goes to your model provider, plus reply text to elevenlabs if you use its voice.<br>**mac:** the model gets your request, any rules you saved, the current reply and your last three exchanges. with screen context on, each model call adds one screenshot, window titles and app names. when something showed up and went away again since the last screenshot, such as a short error message, a second, smaller picture of it goes along. when it works in the front app, the screenshot shows only that app's windows, and it is left out when the control list already names what you asked for. with actions on, it adds up to 48 control labels from the front window.<br>**windows:** the model gets your request and recent context. with screen context on, each step adds one screenshot of the display you chose, app names and up to 48 control labels from the front window.<br>speech is recognised on your own machine, unless you turn on apple's servers on a mac. no analytics, no update checks. with a local model and no elevenlabs key, doom's magic sends nothing off your computer. |
| **does it stream my screen?** | not to anyone. the model gets still pictures, and nothing is recorded or saved.<br>**mac:** with screen context on, doom's magic watches the screen on your own machine while a request runs, up to 20 times a second. so it notices a page that finished loading or a message that came and went, and it can wait for something, like a download. it keeps the newest picture and up to six smaller earlier ones in memory, and drops them when the request ends. macos may show its screen recording sign meanwhile. while it waits you can use other apps, and it sends the model nothing until its app is in front again.<br>**windows:** it takes one screenshot per model call while a request runs, kept in memory only.<br>on a mac it also reads the front window once while you are still saying or typing a request, so the first step starts sooner, and that is not sent anywhere. on a mac a screenshot is at most 1600 px on the long side. with screen context off it takes none.<br>the first time, macos asks whether doom's magic may "directly access your screen and audio". that is macos's wording for any app that takes screenshots this way. doom's magic never records your mac's audio. |

### platforms

| question | answer |
|---|---|
| **which systems does it run on?** | macos 14 or later on apple silicon, and x64 windows 10 (2004 or later) or windows 11. there is no build for intel macs, linux, android or ios. |
| **where are the known limits?** | in the notes of each [release](../../releases). |

## build

### mac

you need macos 14 or later and xcode 16 or newer. the package has no third-party dependencies. `./build.sh` also builds with only the command line tools, from 0.2.3 on. builds of 0.2.2 and earlier made that way crash when doom's magic opens an app.

```sh
./build.sh
open "dist/Doom's Magic.app"
```

if this mac has an apple development certificate, `./build.sh` signs with it, so macos keeps the app's permissions between builds. without one the build is ad hoc signed and macos asks again after each build. set `SIGN_IDENTITY` to pick another, or to `-` for ad hoc.

no api key yet? run `open "dist/Doom's Magic.app" --args --demo` for a short preview.

`swift test` runs the tests. `swift scripts/make-icon.swift` draws the symbol again in every size.

### windows

you need an x64 windows machine with the .net 8 sdk and powershell. from the [Windows](Windows) folder:

```powershell
.\build.ps1
.\dist\Get-Media.ps1 -Whisper
.\dist\DoomsMagic.exe
```

`.\release.ps1` builds the exact zip of a release, byte for byte, so you can compare its sha-256 with the one in the release notes. more is in [Windows/README.md](Windows/README.md).

## license

mit license, see [LICENSE](LICENSE). doom's magic is independent and has no affiliation with openai.
