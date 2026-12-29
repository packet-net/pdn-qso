# pdn-qso

A terminal tool for interactive two-way testing over the [pdn-soundmodem](https://github.com/packet-net/pdn-soundmodem) modems, including the adaptive OFDM-FM station, over the two modems built into a Tait TM8100/TM8200, and over a serial MHI modem. One radio, one correspondent, and a screen full of what actually happened: no AX.25 node in the way, no BBS, no routing. It is a test instrument with a friendly face.

Four things to do with it, in one full-screen keyboard-only UI that works over ssh and fits in 80x24:

| | What you see | What goes on air |
|---|---|---|
| **Monitor** (always on screen) | every frame heard, and every frame you send: time, callsigns, modem, SNR, carrier offset, quality, the payload as text or hex, with the modem's own diagnostic lines in the log pane | nothing of its own |
| **Chat** | a keyboard-to-keyboard conversation with delivery ticks | short acknowledged messages |
| **File** | a transfer in either direction, with the receiver's have/need count | rateless fountain-coded blocks and small status frames |
| **Perf** | frames sent, heard and delivered, goodput, mean and worst SNR, round-trip time, time on air | a scripted stream of numbered frames, or a ping-pong |

Five devices: a **FlexRadio** 6000-series over the LAN (DAX audio, PTT and power), any **sound card** with a CM108 PTT widget, a public **UberSDR** web receiver for listening only, a **Tait TM8100/TM8200** on its serial port running its own modem, and a **serial MHI modem**, currently the NinoTNC native host firmware. Any mode pdn-soundmodem ships: the packet modes, the FreeDV datac modes, the MIL-STD-188-110D waveforms, and the adaptive `ofdm-fm` station for fast data over an ordinary FM radio. On a Tait, its FFSK modem in Transparent mode, or its Short Data Messages. On an MHI modem, the modem's over-air mode through the Modem Host Interface.

Everything it sends is an ordinary AX.25 UI frame inside the modem's own framing, so a monitor, a node or the daemon's frame log sees well-formed traffic and this tool coexists on a shared channel rather than jamming it.

## Start here

pdn-qso is in the packet-net apt repository, for `amd64`, `arm64` and `armhf`. Add the repository once:

```
curl -fsSL https://packet-net.github.io/apt/pubkey.asc | sudo gpg --dearmor -o /usr/share/keyrings/packet-net.gpg
echo "deb [signed-by=/usr/share/keyrings/packet-net.gpg] https://packet-net.github.io/apt ./" | sudo tee /etc/apt/sources.list.d/packet-net.list
sudo apt update
```

Then install it and run it:

```
sudo apt install pdn-qso
pdn-qso
```

It is a program you run as yourself, not a service. The package is a self-contained build, so the target needs no .NET runtime. Updates arrive with everything else, through `sudo apt update && sudo apt upgrade`; the repository picks up each release within a minute or so of it being tagged. The `.deb` files are also attached to every [release](https://github.com/packet-net/pdn-qso/releases/latest) for a machine that cannot reach the repository.

The first run has no config, so it asks what it needs and writes the answers to `~/.config/pdn-qso/config.json`:

1. **The radio.** It lists this machine's sound cards, looks on the network for a FlexRadio, takes an UberSDR host if you would rather listen to somebody else's receiver, and offers a Tait radio or a serial MHI modem.
2. **Your callsign**, with an SSID if you want one (`M0LTE-7`).
3. **The mode**, from everything pdn-soundmodem ships plus the adaptive `ofdm-fm` station, on a Tait the radio's own two, or the modem's over-air mode on an MHI modem.
4. **Where in the audio passband to put it**, in Hz, and for a Flex or an UberSDR the RF frequency the audio centre is to land on. A fixed-centre mode, a Tait, an MHI modem or OFDM-FM has no centre to ask about.

Everything after that is the settings dialog on **F5**. Nothing is hidden in a file you have to hand-edit. For OFDM-FM the dialog also holds its occupied-bandwidth cap (11 kHz by default, 16 for a 25 kHz channel, 0 for no cap; the smallest whole-kHz cap is 9); the **Correspondent** field names the far station to address, or may be left blank to learn the peer from the first frame heard. **Carrier sense** is `audio` by default, or `tait:PORT[,BAUD[,RSSI_DBM]]` to use a Tait TM8100/TM8200 CCDI control port's own DCD events and RSSI meter (for example `tait:/dev/ttyUSB0,28800,-78`), falling back to audio with a logged reason when the port is missing or fails. **RX listen dB** sets the volume for local listening (clamped to -40 to 0 dB, never gain).

## The keys

| Key | |
|---|---|
| F1 / F2 / F3 | Chat, File, Perf |
| F4 | Monitor, full screen |
| F5 | Settings |
| F6 | payload as text or hex |
| F7 | listen to received audio on the computer's default output (toggle) |
| Ctrl+Q | quit |

Each activity puts the cursor where you are about to type. In Chat that is the line at the bottom: type and press Enter, and the tick beside the line says `sending`, then `ok` with the number of tries and the round trip, or `failed` with the reason. In File it is the path box: type a path, press Enter, and it goes. A receiver is always running, so the far end never has to accept anything by hand; files land in `~/pdn-qso-received` unless the settings say otherwise. In Perf it is the Start button.

## The command line

```
pdn-qso                                     start on the configured radio
pdn-qso --monitor-only                      listen and log, never transmit
pdn-qso --device flex:discover --mode qpsk2400 --callsign M0LTE-7
pdn-qso --config /etc/pdn-qso-test.json     a second instance with its own settings
pdn-qso --device tait:/dev/ttyUSB0 --mode tait-sdm
pdn-qso --device mhi:/dev/ttyACM0 --mode qpsk600
```

`--device`, `--mode` and `--callsign` are for that session only and are never written back.

## The devices, and what each one needs

- **Sound card plus CM108 widget** (`plughw:1,0`): the card, and the PTT line. PTT is `none`, `cm108` (with the device node and the GPIO pin) or `serial` (with RTS or DTR); nothing can guess which one is wired, so it is four settings. The card runs at its own rate (48000 is the default and works for every mode) and the audio is resampled by a whole number to the mode's rate.
- **OFDM-FM** (`--mode ofdm-fm` on any radio with audio, or `pipe:` for two instances on one machine): the adaptive modem built into pdn-soundmodem, embedded in this process at its fixed 48 kHz rate. It owns channel access, sends whole AX.25 frames as datagrams addressed unicast to the correspondent once one is known, adapts its rate and format per burst, identifies in band, and the modem learns its own channel occupancy. TXDELAY, persistence and slot time do not apply; keep the squelch open with receiver hiss around -24 dBFS rms. Its frame ceiling is 331 bytes, so chat lines, file blocks and Perf payloads are capped to fit the first-contact burst. Its host's flow and detail trace (measured signal, speed and format choices, path reports, lead learning and hiss hints) and link-state changes are written to the log pane; the status bar shows the active carrier source (`AUDIO` or `RADIO`) and the radio's RSSI when a Tait control port is used. OFDM-FM talks only to another OFDM-FM station.
- **FlexRadio** (`flex:discover`, `flex:<ip>`, `flex:<ip>:<slice>`, or a trailing `@station` to coexist with a running SmartSDR): audio over DAX, PTT and power over the LAN. Power is set in watts and the forward-power meter is read back beside it, so the status bar says both what you asked for and what the radio delivered. Give it the RF frequency, not the dial: the dial follows from the audio centre and the sideband.
- **UberSDR** (`ubersdr:<instance>`): a public web receiver, so **receive only**. Use it for Monitor, or as the receiving half of a two-way test with a transmitter somewhere else. There is no PTT and no power, and the status bar says so rather than showing a lamp that means nothing.
- **Tait TM8100/TM8200** (`tait:/dev/ttyUSB0`, or `tait:<port>,<baud>` if its CCDI port is not programmed for the usual 28800): the radio is the modem, so there is no audio, no audio centre, no Morse ident and no power setting; the radio does all of that from its own programming. Every frame still carries your callsign as its AX.25 source. It runs one of two modes, and both ends have to be on the same one:
  - **`tait-ffsk`**: the radio's FFSK modem in Transparent mode, as a byte pipe. Frames can be as big as on any other mode. The radio has to be programmed with Transparent mode enabled and "Ignore Escape Sequence" off, or it cannot be brought back out of Transparent mode and needs a power cycle. Both radios need the same FFSK over-air rate; set **Tait FFSK baud** in the settings to match (2400 by default), which is only used to work out air time. There is no carrier sense in Transparent mode, so the radio's own channel access is what keeps it off a busy channel.
  - **`tait-sdm`**: the radio's Short Data Messages. Each frame is one binary SDM, so it is small: 125 bytes at most, which is about 105 characters of chat and a 103-byte file block. Chat lines and file blocks are cut down to fit automatically; a Perf payload over 107 bytes, or a file name over 67 bytes, is refused with the limit. SDMs have to be enabled in both radios' programming, with CCDI SDM output on. Frames go to **Tait SDM to** in the settings, `********` (every radio) by default, or a radio's eight-character data identity. The radio's carrier sense works here, so the station waits for a clear channel as it does on audio.

  The support comes from packet.net's [`Packet.Ax25.Radio.Tait`](https://www.nuget.org/packages/Packet.Ax25.Radio.Tait) (Transparent mode) and [`M0LTE.Tait.Ccdi`](https://www.nuget.org/packages/M0LTE.Tait.Ccdi) (SDM).
- **MHI modem** (`mhi:/dev/ttyACM0`, or `mhi:<port>,<baud>` if its serial port does not run at 57600): a serial modem speaking the Modem Host Interface (MHI), the new binary host interface between a packet host and a modem, wired up through the packet.net [`Packet.ModemHost`](https://www.nuget.org/packages/Packet.ModemHost) contract. Set the mode to the modem's over-air mode under its normal pdn-soundmodem name; for the current NinoTNC firmware images that is `afsk1200` (mule), `qpsk600` (mode 9) or `qpsk3600` (mode 5). There is no audio, no PTT line, no audio centre and no Morse ident: the modem keys, sends and reports exact transmit completion itself. MHI supports frames up to 512 bytes and reports channel busy, congestion and occupancy. The modem keeps one identity per boot; if it already has a different callsign, reset it or use the callsign it has.

## Two stations on one machine, no radio at all

The `pipe:` device is a pair of named pipes standing in for the air, so two copies of the program on one machine hear each other. It is not a channel: no propagation, and every burst arrives exactly as it was written. Between bursts the receiving end hears a quiet noise floor (-45 dBFS) rather than digital silence, as a real receiver would; without it the modems held their carrier detect for about ten seconds after every frame and each reply waited that long. That makes it the right way to learn the screen and to prove two ends talk, and the wrong way to measure a modem.

In one terminal:

```
pdn-qso --config ~/a.json --device pipe:/tmp/qso-ab,/tmp/qso-ba,48000 --callsign M0LTE-1
```

In another, with the two paths the other way round:

```
pdn-qso --config ~/b.json --device pipe:/tmp/qso-ba,/tmp/qso-ab,48000 --callsign M0LTE-2
```

The rate at the end has to be a whole multiple of the mode's own rate; 48000 is a whole multiple of every mode this tool has. Press F1 on both, type a line on one, and it appears on the other with a tick beside it on the sender. F2 sends a file the same way, F3 measures the link.

## Without the screen

For scripts, tests over ssh, and a lab with two radios on one machine, pdn-qso runs without the terminal UI when given one of these. It prints plain text (every frame heard and sent, in the Monitor's format, then a summary) and exits 0 on success, 1 on loss or failure, and 2 for a bad command line or config. A missing config file is not an error here: it is the defaults plus what the command line says.

| | |
|---|---|
| `--respond` | answer chat lines, pings and streams, printing what is heard; prints `ready` once it is answering, and runs until Ctrl+C |
| `--listen` | print what is heard, never transmit |
| `--for <seconds>` | with `--respond` or `--listen`, stop after this long |
| `--ping <n>` | ping the far end `n` times, report round trips and loss |
| `--chat <text>` | send one chat line and wait for the acknowledgement |
| `--stream <n>` | send `n` numbered frames and report what the far end heard; `--payload <bytes>` sets the size |

Two Tait radios on one machine, one answering and one measuring:

```
pdn-qso --config ~/a.json --device tait:/dev/ttyUSB0 --mode tait-sdm --callsign M0LTE-7 --respond &
pdn-qso --config ~/b.json --device tait:/dev/ttyUSB1 --mode tait-sdm --callsign M0LTE-8 --ping 20
pdn-qso --config ~/b.json --device tait:/dev/ttyUSB1 --mode tait-sdm --callsign M0LTE-8 --chat "hello"
```

`--callsign` takes an SSID (`M0LTE-7`), and every frame carries it as its source.

## What the Perf numbers mean

- **sent / heard / delivered.** Sent is what this station put on air. Heard is what the far end decoded. Delivered is what it decoded and had not already seen, so heard minus delivered is duplicates.
- **frame errors.** The fraction of the stream that did not arrive. A frame either arrives with its CRC intact or does not arrive at all, so this is a frame error rate and not a bit error rate.
- **goodput.** Payload bytes per second of elapsed time, including the gaps and the turnarounds. It is the number to quote when comparing modes: the bit rate on the box is what the modem does, and this is what the link does. A ping-pong reports no goodput, because it is measuring turnaround rather than throughput.
- **snr mean / worst / last.** What the far end's demodulator made of the signal, as it reported it per frame. Modes that do not estimate SNR report `n/a`, and so does a noiseless pipe.
- **rtt mean / worst.** Round trip for the ping-pong: how long between putting a frame on air and hearing its answer, including both stations' TX delays and turnaround.
- **at.** When the run started, so a screenshot is a complete measurement: procedure, mode, centre, device, power and numbers are all on one screen.

**Export** appends the run as one row to `~/pdn-qso-perf.csv`, writing the header first if the file is new, and puts the text summary in the log pane. The row is RFC 4180 quoted, so a device string with commas in it stays one column.

## Where things are kept

| | |
|---|---|
| Settings | `~/.config/pdn-qso/config.json` |
| Frame log | `~/.local/share/pdn-qso/frames.db`, the daemon's own SQLite schema, so the existing tooling scores it |
| OFDM-FM ident time | `~/.local/share/pdn-qso/ofdm-fm/`, keyed by the licence callsign and device |
| Received files | `~/pdn-qso-received` |
| Perf CSV | `~/pdn-qso-perf.csv` |

## When it does not work

- **No audio device.** The wizard lists the cards it can see; if yours is not there, `arecord -l` will say whether the system can see it either. A card in use by something else will not open twice.
- **PTT does not key.** The CM108 GPIO pin is not standardised across widgets: 3 is the common one, but not universal. Check the device node is the widget's own `hidraw`, that you can write to it, and that the pin matches the widget. A serial line is RTS or DTR and never both. The Monitor pane shows your own transmissions, so if the pane says you transmitted and the radio did not key, the fault is on the PTT line and not in the modem.
- **Carrier sense falls back to audio.** The log line `carrier sense:` says why: the Tait control port could not be opened, would not enable PROGRESS messages, lost its link, or selected `tait` with no port. While it has no opinion, the audio detector (or modem detector) decides, and the DCD label stays `AUDIO`.
- **No RX audio on F7.** F7 opens the default ALSA playback device (`default`) at the receiver's rate; a headless box with no such device, or a Tait/MHI station with no receiver audio, says so in the log. Volume is `RX listen dB` in Settings.
- **Nothing is heard.** Almost always the dial, the centre or the mode. Both ends have to be on the same mode, and the far station's audio has to land inside your receiver's passband: check the RF frequency, the sideband, and that the audio centre is somewhere your filter passes. The waterfall in pdn-soundmodem's own daemon is the quickest way to see whether the signal is arriving at all and where.
- **Heard but never decoded.** Levels. Too little audio and the demodulator has nothing; too much and it clips. Set the input gain so a strong signal peaks below full scale, not at it.
- **A transfer finishes late.** Less so than it did. The receiver used to answer the instant it had the file, which over a half-duplex link is the instant the sender is transmitting, so its Done went into the sender's own transmission and the sender only learned on its next turn (issue 8). It now holds an answer until the channel has been quiet for a quarter of a second, which puts it in the gap the sender leaves to listen in; on the channel rig that took a clean transfer from twenty-nine seconds of air to thirteen and cost nothing where nothing was colliding. What is left is the honest part: the receiver reports on a status interval, so a small file can be on disc for a fraction of one before the sender stops. The file is intact either way.

## Building from source

```
dotnet build -c Release
tests/PdnQso.Tests/bin/Release/net10.0/PdnQso.Tests
```

Needs the .NET 10 SDK. The tests are hermetic: two stations joined through a simulated channel, no radio and no sound card involved.

[docs/plan.md](docs/plan.md) has the why, [docs/design.md](docs/design.md) the how.

## Licence

AGPL-3.0-or-later. See [LICENSE](LICENSE).

It links `M0LTE.Flex`, `M0LTE.Tait.Ccdi` and `Packet.Ax25.Radio.Tait` (all AGPL-3.0), `pdn-soundmodem` (GPL-3.0-or-later, which GPLv3 section 13 expressly permits to be combined with AGPL-3.0 code), and `Packet.ModemHost` and `System.IO.Ports` (MIT).
