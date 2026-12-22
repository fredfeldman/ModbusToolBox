# Modbus Tool Box — Plan

One Windows tool for testing and troubleshooting **Modbus RTU**, **Modbus ASCII** and **Modbus TCP**:
act as master or slave, watch a live bus, find devices, fault-inject, and prove a device
against the specifications.

Status: M1 (protocol + framing core), M2 (transports + `mbtb` CLI master), M3 (slave simulator +
fault injection, `mbtb simulate` / `mbtb profile`) and M4 (WPF app: master with poll groups and an
editable live grid, simulator with data view and fault list, frame decoder/builder with checksum and
timing calculators, value converter) and M5 (bus monitor for serial taps, Npcap capture and capture files;
proxy TCP↔TCP / serial↔serial / TCP↔RTU with fault injection; PCAPNG, CSV and JSON-lines export;
`mbtb monitor` / `mbtb proxy`; Monitor tab in the app) and M6 (unit scan, serial auto-detect, subnet
sweep, per-device FC/range/identity probe that never writes, TCP→serial gateway with 0A/0B;
`mbtb scan` / `detect` / `sweep` / `probe` / `gateway`; Discovery tab and Gateway monitor source in the
app) and M7 (device profiles v2 with typed and scaled points, value sources, formulas, state machine,
write rules, power cycle and quirks; JSON Schemas; plant files on TCP, UDP and serial multi-drop;
learn-from-device and from captures; record/replay of proxy captures; SunSpec profile builder;
`mbtb emulate` / `profile list|show|check|schema` / `learn` / `sunspec`; 6 library profiles; Emulation tab
with a live panel per device and a profile editor in the app) and M8 (test sequences with profile point names,
variables, loops and waits; built-in compliance check; soak test; link statistics with plain-language hints;
JUnit XML and HTML reports; `mbtb test run|compliance|soak|schema`; Tests and Dashboard tabs in the app)
and M9 (Modbus/TCP Security: TLS 1.2/1.3 client and server with mutual certificates and [MB-SEC] roles,
`mbtb cert make|show|check`, `--tls` on every master command and on `simulate`/`emulate`, TLS plant endpoints,
a TLS link in the app; TLS probing of port 802 in discovery; version 1.0.0, app icon; portable zip and signed
MSIX from `build/package.ps1`) and M10 (project files with the setup of every tab and paths relative to the
project, `--project` on the CLI, `mbtb project new|show|check|schema`; a device profile as the Master tab's tag
map and `read`/`write --point`, `mbtb poll`; register map CSV import/export, `mbtb map import|export` and in the
profile editor; rolling JSON-lines traffic log for the master and the monitor, `--log`) implemented, plus
simulator value sources (counter, ramp, sine, random or a formula per address range, in the Simulator tab, `mbtb simulate --source`,
project files and profile blocks), and vendor register map import (column choice, title/heading/reserved rows,
ranges, function codes, Excel workbooks read directly; `mbtb map columns`, the profile editor's import dialog), and the C# script hook of profiles (`"script"`, run only when allowed), and the first three steps of M11 (integration API server with `/status`, token and OpenAPI; `mbtb serve`, `mbtb api schema`; master read/write/raw/points over pooled links with allow-writes; emulation and simulator control and the event WebSocket), 770 tests passing. The [MB-SEC] code has only been run against
our own TLS server, not a third-party device. The compliance check passes our simulator with 0 failures on TCP,
RTU-over-TCP, UDP, RTU and ASCII, and catches every injected fault type; it has not yet been run against
third-party devices. Serial auto-detect is tested against a simulated mismatched line
only, not yet on real RS-485 hardware. The app's view
models are tested headless against the simulator over loopback TCP, and the app was driven by hand end
to end over TCP. RTU frame splitting is tested at 9600–115200 baud with exact byte times and with
USB-style bursts; exported files are checked with tshark when Wireshark is installed. Npcap capture
was tried live on the loopback adapter only.
The simulator runs
on the first version of the device-profile schema (§3.3), with the generic device as the default
profile. Serial code paths are tested over an in-memory pipe; the serial port itself is still untried
on real hardware or a com0com pair. Simulator values follow functions, formulas or a profile's C# script
(§3.3). Date: 2026-12-16.

---

## 1. Reference standards

Every protocol rule in the tool cites one of these documents. The free Modbus Organization
specs (modbus.org → Specs) are the primary source; the IEC documents are the formal
equivalents and are only needed for edge-case disputes.

| ID | Document | What we take from it |
|----|----------|----------------------|
| **[MB-AP]** | *MODBUS Application Protocol Specification* V1.1b3 (Modbus Organization, 2012) | PDU format (max 253 bytes), data model (coils, discrete inputs, input/holding registers), big-endian encoding, every public function code (§6), exception codes (§7), quantity limits |
| **[MB-SL]** | *MODBUS over Serial Line Specification and Implementation Guide* V1.02 (2006) | RTU and ASCII framing, t1.5/t3.5 character timing, CRC-16 and LRC (with the reference code in the appendix), addressing 0–247, broadcast, serial defaults (19200, even parity), master/slave state diagrams, RS-485 2-wire/4-wire wiring, biasing and termination |
| **[MB-TCP]** | *MODBUS Messaging on TCP/IP Implementation Guide* V1.0b (2006) | MBAP header (Transaction ID, Protocol ID = 0, Length, Unit ID), port 502, connection management, gateway/Unit-ID routing |
| **[MB-SEC]** | *MODBUS/TCP Security Protocol Specification* (Modbus Organization, 2018) | Modbus over TLS (port 802), mutual X.509v3 certificate authentication, role-based authorization via a certificate extension |
| **[IEC-61158]** | IEC 61158-5-15 / IEC 61158-6-15 (Type 15 fieldbus = Modbus) | Formal versions of the application and transport layers |
| **[IEC-61784]** | IEC 61784-1 / -2, Communication Profile Family 15 | Profiles that bundle Modbus for industrial networks |
| **[TIA-485]** | TIA/EIA-485-A | Electrical layer for RS-485 (what [MB-SL] builds on) |
| **[TIA-232]** | TIA/EIA-232-F | Electrical layer for RS-232 point-to-point links |
| **[RFC-9293]** | RFC 9293, Transmission Control Protocol | TCP behaviour behind [MB-TCP] (keep-alive, half-open connections, resets) |
| **[RFC-8446]** | RFC 8446, TLS 1.3 (with RFC 5246 TLS 1.2 also allowed by [MB-SEC]) | Transport for [MB-SEC] |
| **[IEEE-754]** | IEEE 754-2019 | 32/64-bit float decoding of register pairs/quads |
| **[SUNSPEC]** | SunSpec Alliance *Information Model Specification* and the published SunSpec model definitions (JSON) | Standard Modbus register maps for solar inverters, meters and storage; used to generate emulation profiles (§3.3) |

**Not covered by any standard (vendor practice; the tool must make these configurable and say so in the UI):**
- Word order of 32/64-bit values across registers (ABCD, CDAB, BADC, DCBA). [MB-AP] only defines byte order *inside* one 16-bit register (big-endian).
- 0-based protocol addresses vs. 1-based "4xxxx / 40001" register notation (a Modicon convention, not part of [MB-AP]).
- **RTU-over-TCP** and **ASCII-over-TCP** (serial frames carried raw in a TCP stream, no MBAP) — common in serial-to-Ethernet converters.
- **Modbus UDP** (MBAP over UDP/502) — IANA-registered port, but [MB-TCP] specifies only TCP.
- Inter-frame timing above 19200 baud: [MB-SL] recommends fixed t1.5 = 750 µs and t3.5 = 1.75 ms; many devices ignore this, so the tool must allow overrides.

**Conformance:** the Modbus Organization runs a conformance test program. Our "Compliance check" feature (§3.8) is self-assessment against [MB-AP]/[MB-SL]/[MB-TCP], not a certification.

---

## 2. Technology

| Choice | Recommendation | Why |
|--------|----------------|-----|
| Runtime | **.NET 10** (SDK 10.0.404 installed) | Matches the other C# projects; LTS |
| UI | **WPF** (MVVM, CommunityToolkit.Mvvm) | Dense data grids, real-time charts, docking; Windows-only is fine for a bench tool |
| Serial | `System.IO.Ports` plus a native Win32 path for precise timing | `SerialPort` events are too coarse to split RTU frames by t3.5 when sniffing |
| Packet capture | SharpPcap + Npcap (optional) | Passive Modbus TCP monitoring without being in the connection |
| Charts | ScottPlot 5 (WPF) | Fast live trending of register values |
| Tests | xUnit + com0com virtual null-modem pairs for serial loopback | Runs on one PC with no hardware |
| CLI | `System.CommandLine` | Same engine scriptable from a terminal or CI |
| Profiles | JSON with a published JSON Schema | Editable by hand or in the UI, validated on load, diff-friendly in git |
| Emulation scripts | Roslyn (`Microsoft.CodeAnalysis.CSharp`), C# script syntax (.csx) | Same language as the rest; only for behaviour the profile can't declare. Compiled from in-memory references, since the single-file exe has no assembly paths for Roslyn's scripting host |

**Existing code nearby:** `..\ModbusTool` is a clone of ClassicDIY/ModbusTool (Apache-2.0, WinForms, RTU + TCP only, no ASCII), and `..\MyModbusTool` is a partial port of it to net8.0.
Recommendation: **write a new protocol core** (that code has no ASCII support, no timing-accurate framing and no sniffer), and borrow only UI ideas from it. Any copied file keeps its Apache-2.0 notice.

---

## 3. Features

### 3.1 Master (client)
- Transports: RTU serial, ASCII serial, TCP, TLS (port 802 [MB-SEC]), RTU-over-TCP, ASCII-over-TCP, UDP.
- All public function codes from [MB-AP] §6:

| FC | Name | Request limits [MB-AP] | Serial only |
|----|------|------------------------|-------------|
| 01 | Read Coils | 1–2000 | |
| 02 | Read Discrete Inputs | 1–2000 | |
| 03 | Read Holding Registers | 1–125 | |
| 04 | Read Input Registers | 1–125 | |
| 05 | Write Single Coil | value 0xFF00 / 0x0000 only | |
| 06 | Write Single Register | | |
| 07 | Read Exception Status | | ✔ |
| 08 | Diagnostics (all sub-functions, incl. counters, Return Query Data, Restart, Force Listen Only, Change ASCII Delimiter) | | ✔ |
| 11 | Get Comm Event Counter | | ✔ |
| 12 | Get Comm Event Log | | ✔ |
| 15 | Write Multiple Coils | 1–1968 | |
| 16 | Write Multiple Registers | 1–123 | |
| 17 | Report Server ID | | ✔ |
| 20 | Read File Record | | |
| 21 | Write File Record | | |
| 22 | Mask Write Register | | |
| 23 | Read/Write Multiple Registers | read 1–125, write 1–121 | |
| 24 | Read FIFO Queue | ≤ 31 values | |
| 43/14 | Read Device Identification (MEI) — basic, regular, extended, individual | | |
| 43/13 | CANopen General Reference (send/receive raw) | | |
| any | **Raw / user-defined PDU** (FC 65–72 and 100–110 are reserved for user functions) | | |

- Polling: multiple poll groups, each with its own interval, slave ID and transport; round-robin or burst.
- Broadcast (slave address 0) for write functions, with the turnaround delay from [MB-SL].
- Timeouts, retries, inter-poll delay, and per-device timing overrides.
- Data views: hex, unsigned/signed 16, 32/64-bit int, float/double [IEEE-754] in all four word orders, BCD, ASCII string, bit fields; user-defined tag names and scaling.

Done in M9 (Modbus/TCP Security [MB-SEC]):
- TLS over the TCP transport (`--tls host[:802]`): TLS 1.2 or 1.3, our certificate from `--cert` (.pfx, or PEM with `--key`), the server checked against `--ca` (default: Windows trusted roots), including IP-address SANs, which SslStream doesn't check itself. `--insecure` accepts any server certificate. No revocation check (test CAs have no CRL).
- Server side in the simulator, emulator and plant files (`"tls"` + `"security"`): client certificate required by default; the role comes from extension 1.3.6.1.4.1.50316.802.1 (DER UTF8String). Role rules (`--role viewer=read`, `engineer=*`, codes or `read`/`write`/`diag`) are checked before any device sees the request; a refused request gets exception 01, as [MB-SEC] says. Without rules any trusted client may do anything. A client certificate with no role, or a role not listed, is refused everything.
- Cipher suites aren't restricted: .NET can't set them on Windows (CipherSuitesPolicy isn't supported there), so Schannel's defaults apply. TLS 1.0/1.1 are never offered.
- In TLS 1.3 the server checks the client certificate after the client thinks the handshake is done, so a refused client only notices when the session ends before the first reply; the transport says so in its error.
- `mbtb cert make` writes a test CA, server and client certificates (ECDSA P-256) as .pfx and .pem/.key; nothing goes into a certificate store. `mbtb cert check host` handshakes without trusting anything and reports the TLS version, the server certificate, whether a client certificate is requested and whether a read is answered; `mbtb sweep` does the same on port 802.
- UDP needed nothing new in M9: the UDP transport, simulator endpoint, plant endpoints and compliance check over UDP were done in M2–M8.
- Seen on the development PC: some full test runs failed several TLS tests because the client got a server certificate that didn't chain to the test CA; other runs passed them all. `mbtb cert check` once showed the same loopback certificate re-signed by "Norton Web/Mail Shield Untrusted Root", and a later failing test run reported the server certificate as "issued by 'Norton Web/Mail Shield Untrusted Root'": the antivirus TLS scanner intercepts loopback TLS now and then. Trust errors name the certificate's issuer, which shows such interception.
- The TLS probe (`mbtb cert check`, sweeps of port 802) offers what Windows allows by default, which for clients here is TLS 1.2 and below; a server that only speaks TLS 1.3 answers with a ProtocolVersion alert, and the probe then tries again offering TLS 1.3. Over TLS 1.3 the probe can't tell whether the server asked for a client certificate, and says so.

### 3.2 Slave (server) simulator
- Simulate any number of slave IDs on serial, or Unit IDs behind one TCP server (multiple simultaneous TCP clients).
- Four data tables per slave, editable live; values can follow functions (ramp, sine, random, counter) or a script.
  Done: a value source per address range, `TABLE:ADDRESS[-END]=SOURCE` (tables hr, ir, coil, di), where SOURCE is
  `counter|ramp|sine|random[,min=N][,max=N][,period=MS]` or a formula (§3.3 formula language) with `t`, `value`
  (what was last written to the address), `hr(n)`, `ir(n)`, `coil(n)`, `di(n)` (raw values of other addresses) and
  `s16()`. Set in the Simulator tab (applies live to every unit; the data grid shows each address's source), with
  `mbtb simulate --source`, saved in project files, and as a block `source` in profiles (`kind: formula`). Worked out
  on every read; a formula that reads its own address, directly or through others, sees the stored value there,
  chains stop 32 deep, and a formula with no number (0/0, an address out of range) leaves the stored value.
- Answers every FC in §3.1; FC08 counters and FC11/12 event log kept as [MB-SL] describes.
- **Fault injection** (the main troubleshooting lever):
  - Return any exception code: 01 Illegal Function, 02 Illegal Data Address, 03 Illegal Data Value, 04 Server Device Failure, 05 Acknowledge, 06 Server Device Busy, 08 Memory Parity Error, 0A Gateway Path Unavailable, 0B Gateway Target Failed to Respond [MB-AP §7].
  - Delay replies, drop replies, reply twice, bad CRC/LRC, wrong slave ID, wrong byte count, truncated frame, inter-character gaps over t1.5, wrong MBAP length or Transaction ID, close the TCP connection.
  - Fire faults by rule (every Nth request, a given FC or address, a percentage).

### 3.3 Device emulation
The simulator (§3.2) answers with generic data tables. Device emulation goes further: it
behaves like a **specific device model**, so a master, SCADA or PLC program can be built and
tested before the real hardware is on the bench, and field problems can be reproduced in the lab.

**Device profile** (one JSON file per device model; a library of profiles ships with the tool):
- **Identity:** FC43/14 objects (VendorName, ProductCode, MajorMinorRevision, VendorUrl, ProductName, ModelName, plus private objects 0x80–0xFF) [MB-AP]; FC17 server ID and run indicator; FC07 exception status byte.
- **Link behaviour:** supported transports and default serial settings; default slave/Unit ID; which FCs are supported (others → exception 01); the device's own quantity limits per FC, which are often lower than [MB-AP] allows (over the limit → exception 03); reply delay as fixed, range or distribution; minimum gap between requests.
- **Register map:** address ranges for each of the four tables. Addresses not in the map → exception 02. Per point:
  - name, description, unit, data type, word order, scaling, enumerations and bit fields;
  - access (read-only, read/write, write-only), with writes to read-only points → exception 02 or 03, whichever the real device does;
  - allowed range for writes (outside → exception 03, or silently clamped if the device does that);
  - multi-register values that must be read or written as a whole block (partial access → exception, as some meters do);
  - default value and value source: fixed, ramp, sine, random walk, formula over other points, or playback of a recorded CSV.
- **Behaviour:**
  - write side effects: command registers that trigger an action, then clear themselves; registers that mirror or latch others; "write then read back" confirmation;
  - a state machine (e.g. Starting → Running → Fault) driven by timers, writes or values, which can change register values and make the device reply with exception 06 (Busy) or 04 (Failure) while in a state;
  - FC08 diagnostics: counters, Restart Communications, Force Listen Only Mode behave as [MB-SL] describes;
  - power-cycle: reset volatile values, keep "non-volatile" ones.
- **Known quirks** (each one marked as non-compliant, with the rule it breaks): ignores Unit ID on TCP, answers broadcast, needs a Unit ID of 1 or 255, extra delay after a write, wrong byte count on large reads, drops the TCP connection after N seconds idle, accepts only one TCP client.
- Optional **script hook** (C#) for behaviour the declarative profile can't express.
  Done: `"script": "device.csx"` (relative to the profile) in `ModbusToolBox.Scripting`. The top-level code runs once
  when the device starts, after the start values and initial state, and registers handlers: `OnUpdate` (before every
  request), `Every(ms, …)` (checked before every request; missed runs catch up, up to 1000), `OnWrite(point, v => …)`
  (after the write rules), `OnRequest(r => …)` (sees every request first; returns `ScriptReply.Pdu(…)`,
  `.Exception(code)`, `.None` or null for the usual handling, so vendor function codes work) and `OnPowerCycle`.
  Functions: `Get`/`Set`/`GetText`/`SetText` by point name, `Hr`/`Ir`/`Coil`/`Di` and `SetHr`/… by address, `T`,
  `State`, `StateSeconds`, `GoTo`, `PowerCycle`, `Log`, `Random`. A handler that throws is noted in the activity log
  (`OnRequest` then answers 04); the device keeps running. Compiled once per file version and shared by every device
  using it; `#load` works, `#r` doesn't. `mbtb profile check` compiles the script without running it. Example:
  `examples/scripted-pump` (an unlock sequence and a vendor function code 0x41). A script runs in the device's lock
  and isn't time-limited: an endless loop stops that device.

**Building profiles:**
- Write by hand in the profile editor (grid of points + identity + behaviour).
- Import a register map from a vendor CSV/Excel sheet with column mapping.
- **Learn from a real device:** run Discovery (§3.6) and Monitor/Proxy (§3.4) against it, then generate a draft profile with the supported FCs, valid address ranges, identity, observed limits, reply timing and recorded values. The user then names points and fills in types.
- **Record & replay:** capture a real conversation through the proxy and replay the device side exactly, including timing and errors, to reproduce an intermittent field fault.
- **SunSpec devices** (solar inverters, meters, batteries): generate a profile from the SunSpec model definitions, including the "SunS" marker at the base address and the model chain [SUNSPEC].

**Running emulations:**
- A **plant file** puts many emulated devices together: several slave IDs on one RS-485 port (multi-drop), several Unit IDs behind one TCP gateway, or each on its own TCP port/IP.
- Every emulated device can still use the fault injection from §3.2 on top of its profile.
- Live panel per device: current values, state, recent requests, and controls to change values or force a state by hand.
- Emulations can be started headless from the CLI (`mbtb emulate plant.json`) for automated testing of master software.

Done in M7:
- Profile schema v2 (`schemas/device-profile.schema.json`, `schemas/plant.schema.json`, generated with `mbtb profile schema`); v1 profiles still load. Profiles record `source`, `checked` and `draft`; `mbtb profile check` and the editor list every problem (names, overlaps, ranges, formulas that don't parse or name unknown points, state machine, write rules, quirk parameters).
- Formulas: numbers, point names (engineering values), `t`, `ts` (seconds in state), `value` (in write rules), `state == "X"`, `+ - * / % ^`, comparisons, `&& || !`, `?:`, min/max/abs/sqrt/sin/cos/round (half away from zero)/floor/ceil/clamp/pow/if/rand, `pi`; later also `hr(n)`/`ir(n)`/`coil(n)`/`di(n)` (raw value at an address; the profile check flags addresses outside the map; not in test sequences) and `s16(x)` (a raw register as signed). Value sources are computed when a request arrives (and by the live panel), not on a timer.
- Requests sooner than `minRequestGapMs` after the previous one to the same unit are ignored. Reply delay is fixed plus uniform jitter; other distributions are not done.
- Learned profiles (`mbtb learn`, live or `--capture`) are drafts with points named HR_n/IR_n/C_n/DI_n; FC06 is assumed when FC03 works, because the probe never writes.
- Replay matches each request to the next recorded exchange with the same PDU (wrapping around), with the recorded reply time; garbled replies are replayed on serial only. Unmatched requests get no reply, or the profile's answer with `--replay-fallback`.
- SunSpec: models 1 and 103 are built in; other models load from the SunSpec models repository's JSON files. Scale-factor points set the scale of the points that use them.
- Vendor CSV and Excel import: done (see §3.10). The C# script hook: done (above).

### 3.4 Bus monitor (sniffer)
- **Serial (passive):** listen on an RS-485 tap; split frames by t1.5/t3.5 silent intervals (RTU) or `:` … CR LF (ASCII); µs timestamps; match each request to its response; flag CRC/LRC errors, timing violations, orphan replies, and two masters talking at once.
- **TCP:** capture with Npcap, reassemble TCP streams, decode MBAP + PDU, pair by Transaction ID; latency per request.
- **Proxy/man-in-the-middle mode:** sit between a master and a slave (TCP↔TCP, serial↔serial with two ports, TCP↔RTU) and log everything that passes, optionally injecting faults (§3.2).
- Export to PCAPNG: TCP as-is (opens in Wireshark's Modbus/TCP dissector); serial frames wrapped so Wireshark's Modbus RTU dissector can read them; also CSV and the tool's own log format.

### 3.5 Gateway
- Modbus TCP → RTU/ASCII gateway following [MB-TCP]'s Unit-ID routing, with exceptions 0A/0B when the serial side fails. Useful for reproducing gateway problems without the customer's hardware.
- Done in M6: `mbtb gateway --route 1-10=COM3 --route 20-30=host:502` and the Monitor tab's Gateway source. Every exchange is recorded like the proxy; unrouted Unit IDs and links that won't open get 0A, a silent device gets 0B [MB-AP §7].

### 3.6 Device discovery
- Scan slave IDs 1–247 [MB-SL] on serial, or Unit IDs on TCP.
- **Serial settings auto-detect:** cycle baud rates (1200–115200 and custom), parity (even/odd/none, with 2 stop bits for none per [MB-SL]) and RTU vs. ASCII (7E1 is the common ASCII setting) until a valid reply arrives.
- TCP subnet sweep for port 502 / 802.
- Per device: which FCs are supported (exception 01 vs. a real reply), readable address ranges (binary search on exception 02), FC43/14 device identity, FC17 server ID.
- Done in M6: the probe never writes. Write codes are tested with requests a device must reject with exception 03 (FC05 value 0x1234, FC0F/10/15/17 with a zero count); FC06 and FC16 can't be tested that way and are reported as "not tried". Range search reads a grid (default stride 100), confirms runs with block reads, binary-searches the edges and the largest accepted quantity, within a request budget per table. Port 802 was reported as TLS and not probed until M9; now it gets a TLS handshake and one read (see §3.1).

### 3.7 Frame & data tools
- Frame builder: build a PDU, get the RTU/ASCII/TCP ADU with CRC/LRC/MBAP filled in; send it raw.
- Frame decoder: paste hex (or ASCII text) from any log and get a field-by-field breakdown with errors highlighted and the spec section quoted.
- CRC-16 (polynomial 0xA001 reflected, initial 0xFFFF, low byte first) and LRC calculators, checked against the worked examples in [MB-SL].
- Value converter: one register set shown in every type and word order at once.
- Timing calculator: character time, t1.5, t3.5 and expected round-trip for a baud rate and frame size.

### 3.8 Test automation & compliance
- Test sequences (JSON/YAML): steps of request → expected reply/value/exception/time limit; loops and variables; PASS/FAIL report (HTML + JUnit XML for CI).
- Built-in **compliance check** against a device: correct exception codes for bad FC/address/quantity, quantity limits from [MB-AP], broadcast handling, MBAP echoing of Transaction ID and Unit ID, behaviour on bad CRC (must stay silent per [MB-SL]), turnaround timing.
- Long-running soak test: hours of polling with statistics (success rate, latency min/avg/max/percentiles, error counts by type).

Done in M8:
- Sequences are JSON only (`schemas/test-sequence.schema.json`, from `mbtb test schema`); YAML is deferred, since it would add the first third-party parser. Example: `sequences/generic-vfd-start-stop.json`, which passes against the emulated drive.
- Steps: `read`/`write` by profile point name (scaled, typed, enum labels) or by table/address/type/word order; `raw` PDUs; `delayMs`; `repeat` (variable `i`); `set`; `log`. Expectations: value ± tolerance, min/max, raw registers, text, exception code, no reply, reply PDU, `maxMs`. `waitMs` repeats a step until it passes (e.g. a drive reaching speed); `save` keeps a value read for later formulas. Formulas use the emulation formula language. `stopOnFailure` is off by default.
- Compliance check (reads only unless `--allow-writes`, and then it only writes back the value it read): a plain read; one reply per request; 125-register read (skipped when the map ends sooner); exception 01 for unassigned FC 0x37; 03 for quantity 0 and 126, and 2001 coils; 02 for start + quantity past 65535 and for a given unmapped address; with writes, FC 06/16 echo, FC 16 byte-count mismatch and FC 05 value 0x1234 → 03. Serial framing: silent on a bad CRC/LRC and on a broadcast read. MBAP: transaction ID, protocol ID and Unit ID echoed, and two back-to-back requests both answered. Reply time over N reads against a limit. If the plain read fails, the rest is skipped.
- Not checked: turnaround and t3.5 timing on the wire (USB adapters blur it), FC 08 sub-function errors, a device answering an address that isn't its own on a shared bus.
- Soak test: requests sent in turn, by duration, count or until stopped; criteria: success rate (answered normally or with an exception), optional p99 limit, optional "no exceptions". Latency percentiles are exact up to a million replies, then from a reservoir sample. Ctrl+C or Stop still writes the report.
- Exit code 4 when a test fails, so CI can gate on it.

### 3.9 Diagnostics dashboard
- Live counters per link: requests, replies, timeouts, CRC/LRC errors, exceptions by code, retries.
- Latency histogram and trend; per-register value trends.
- Plain-language hints for common faults (e.g. "CRC errors at high rate + correct replies at lower baud → check termination/biasing [MB-SL] / [TIA-485]"; "no reply on any ID → check A/B polarity").
- Done in M8: the Dashboard tab shows the Master tab's link or the Tests tab's run: counters, exceptions by code, histogram, a per-second trend of reply time and errors for the last 5 minutes, sparklines of up to 64 registers read, and hints. Hints wait for 10 requests and cover: total silence (serial: settings/polarity; TCP: Unit ID), link failures, CRC/LRC errors (wiring, or parity when every reply is bad), checksum errors on a network link, broken frames, unexpected frames, timeouts near the timeout or intermittent, each exception code, retries and link drops. The hints are rules on counters; they can't tell noise from a wrong baud rate on their own, so they say what to try.

### 3.10 Projects & logging
- A project file holds connections, devices, tag maps, poll groups, simulator setups, device profiles, plant files and test sequences.
- A device profile also works as a **tag map for the master**: point the master at a real device using the same profile and get named, scaled values with no extra setup.
- Import/export register maps from CSV.
- Rolling traffic log to disk with size limits.

Done in M10:
- Project files (`*.mbtb.json`, `schemas/project.schema.json` from `mbtb project schema`, in the new `ModbusToolBox.Project` assembly) hold named connections (TCP, UDP, TLS with certificate paths, serial), devices (connection, unit, profile, optional point list, interval), the Master tab (connection, tag map device, poll groups), the Simulator tab, the Emulation tab (a plant file, or a profile/replay on one listener), the Tests tab (connection, unit, sequences), the Monitor tab (mode and its links) and the log settings. Paths are stored relative to the project file (kept absolute when more than two folders up); `library:id` profile references are kept as they are. Passwords are never written by the app. Opening a project sets every tab and starts nothing. `mbtb project check` loads everything the project points to (profiles and the points devices name, plant, sequences, certificates) and exits 4 on problems.
- CLI: `--project` with `--connection`/`--device` on `read`, `write`, `poll`, `test run` (its connection, unit and default sequence), `emulate` and `monitor`/`proxy`/`gateway` (its log settings). Options given on the command line win.
- Tag map: the profile's readable points are read in blocks merged across gaps of up to 8 registers, at most 125 registers or 2000 bits per read, per table. When a device refuses a merged read with exception 02/03, the block is split into runs of adjacent points, then into single points. Values are decoded by the emulation runtime (type, word order, scale/offset), shown with unit, enum label and named bits. The Master tab has a "Tag map" view next to the poll group values; editing a writable tag writes it (FC 05/06, or 15/16 for wider types). `read --point`, `write --point` (number, enum label, ON/OFF or text) and `mbtb poll` (all devices of a project, or one; `--changes`) use the same code.
- CSV: columns name, table, address, type, order, scale, offset, unit, access, size, description, enum, with common aliases from vendor sheets (Tag, Register Type, Data Type, UOM, R/W …), comma/semicolon/tab auto-detected, decimal commas, quoted multi-line cells, 0-based addresses or `--one-based`, and Modicon references (40001, 300010) when there is no table column. Every row is checked and reported by line; overlaps are warnings. Export writes UTF-8 with BOM for Excel. Every library profile survives export → import.
- Vendor sheets (after M10): the header row is found among the first 30 rows (title rows above it skipped); columns can be chosen by header text, letter or `#N` (`--column FIELD=COLUMN`, `FIELD=` leaves one out; `--header-line N`), and `mbtb map columns` shows what each column fills, with a sample. Rows with a single cell or no address (section headings) and Reserved/Spare rows are skipped with one warning each. Names become formula names ("Voltage L1-N" → `Voltage_L1_N`, the original kept in the description). Addresses may be ranges (`30001-30002`, `100..103`, which also give a text point its size), hex under a "hex" header; tables may be function codes (`03`, `FC4`, `3/6/16`) or words such as "Holding Register (4x)" and "Analog Input"; scales may be `x0.1`, `/10`, `1/1000`, `10^-2` or carry the unit (`0.1 V`); more type and access spellings (`Float 32-bit (2 registers)`, `R/O`). With a table column, 5/6-digit addresses stay plain addresses unless `--modicon` (checked against the row's table); the import warns when every address looks like a reference. The separator is taken from the widest of the first lines. In the app, the profile editor's "Import map…" opens a dialog with the sheet, the header line, a field per column, one-based/Modicon switches and a live preview of the points and problems.
- Excel workbooks (.xlsx, .xlsm) are read directly, without Excel or a third-party library (the file is a zip of XML parts): cell values as stored (shared, inline and rich strings, numbers in invariant form, TRUE/FALSE, formulas by their last calculated value), with the sheet's row numbers as line numbers. The first visible sheet with a header row is read unless `--sheet NAME|N` (or the dialog) chooses another; hidden sheets can be named. A cell merged down several rows fills each of them (a table name beside a block), and rows under a merged name cell are skipped as part of the point above. Workbooks are recognised by content, whatever the extension; an old .xls says to save as .xlsx or CSV. Files Excel has open are read alongside it. Checked against a workbook written by Excel itself.
- Traffic log: JSON lines with the same fields as the monitor's `.jsonl` export, files named `master-`/`monitor-yyyyMMdd-HHmmss-fffZ.jsonl` in UTC (local time repeats an hour when daylight saving ends; names without the Z, from before, are left alone), a new file at the size limit (default 10 MB) and the oldest deleted past the file count (default 10), except a file another program is still writing (a viewer reading one doesn't count); files are never renamed, so a reader can tail the newest. The monitor log holds each record until its reply or "no reply" issue is known. In the app each tab has a Log switch with folder and limits; on the CLI `--log <folder> --log-size <MB> --log-files <n>`.
- Opening a project in the app: the Master tab takes the master's connection, else its tag-map device's, else the project's only one (and saves back to it); a device on another connection than the master's, or whose profile won't load, isn't loaded as the tag map but is kept unchanged when the project is saved. The device's point list limits the tag map in the app as on the CLI. `mbtb poll --project --groups` polls the master's poll groups on the master's connection, chosen the same way.
- Not done: YAML sequences stay deferred; a project doesn't hold the Discovery tab or the frame tools.

### 3.11 Integration API and MCP (M11, in progress)
Lets other programs drive the tool: a Python or pytest suite, a CI job, LabVIEW, Node-RED, a SCADA test harness. Today they can only start `mbtb` once per action, which reconnects every time and can't hold an emulator running while a test changes its values.

**Shape.** ASP.NET Core (Kestrel, minimal APIs; open decision 6). HTTP + JSON on `127.0.0.1`, versioned under `/api/v1`, with an OpenAPI document; a WebSocket at `/api/v1/events` for live data. HTTP because every language and test tool can call it with no client library; JSON because profiles, plants, sequences and reports already are JSON with schemas. Errors are `application/problem+json`, with `modbusException` (code and name) when a device answered with one, so a client can tell "device said 02" from "no reply" and from "bad request".

**Two hosts, one API.**
- In the app: off by default; switched on in a Settings dialog or with `ModbusToolBox.App.exe --api [port]`. The API acts on the tabs the person sees: starting the emulator through the API starts it on the Emulation tab, a write shows in the Master tab's traffic. Calls are marshalled to the UI thread only for view-model state; Modbus I/O stays off it.
- Headless: `mbtb serve [--port N] [--project file]`, the same endpoints without the app, for CI agents and servers. Ctrl+C stops it and everything it started.
- Both use a new `ModbusToolBox.Api` assembly that maps routes onto an `IApiHost` interface; the app and the CLI each implement it (the app over its view models, `mbtb serve` over the engine directly). The route code, the JSON contracts and the tests are shared.

**Resources (v1).**
- `GET /status`: version, host (app or serve), project, what is running.
- `POST /project/open`, `GET /project`: open a `.mbtb.json`; its connections and devices become addressable by name.
- Master, on a named connection or an inline one (the same fields as a project connection): `POST /connections/{name}/read` and `/write` (table, address, count or values, data type and word order, as `mbtb read/write`), `/points/{point}` read and write through a device's profile, `/raw` (a PDU in hex, reply PDU back), `POST /devices/{name}/poll` (the tag map once). Links stay open between calls and close after an idle time; one link per connection, requests on it in turn, as in `ModbusMaster`.
- Simulator and emulation: `POST /emulation/start` (a plant file, a profile + listener, or the project's Emulation setup), `/stop`; `GET/PUT /emulation/devices/{id}/points/{point}` (read or force a value as the device sees it), `POST …/state` (force a state-machine state), `…/power-cycle`, `…/faults` (add/clear fault rules, as the Simulator tab's fault list), `GET …/activity` (the activity log). `PUT /simulator/registers` for the plain simulator's tables.
- Tests: `POST /tests/run` (a sequence file or an inline sequence), `/tests/compliance`, `/tests/soak`. These are **jobs**: the call returns `202` with `/jobs/{id}`; `GET` gives progress and, when done, the report (the same JSON as the CLI's, plus the JUnit and HTML files on request); `DELETE` cancels and still keeps the report so far, as Stop does today.
- Monitor (v1 if time allows, else v1.1): start/stop a monitor or proxy from the project's Monitor setup, download the capture as PCAPNG or JSON lines.
- Discovery (v1.1): unit scan, sweep and probe as jobs.

**Events.** One WebSocket per client; the client subscribes to topics: `traffic` (each request/reply with timing, same fields as the `.jsonl` log), `values` (tag-map and poll-group values as they change), `emulation` (activity, state changes, point writes), `jobs` (progress), `stats` (the dashboard's counters once a second). Messages are JSON lines with a topic, a timestamp from the same clock as the logs and a payload. A slow client is dropped with a reason rather than slowing the engine.

**Safety.**
- Listens on loopback only. Listening on another address needs `--api-listen ADDR:PORT` and then requires TLS (the existing certificate code) as well as the token.
- Every call needs a bearer token. It is made at first start, kept in `%LOCALAPPDATA%\ModbusToolBox\api-token` (readable only by the user), shown in the app's Settings; `mbtb serve` prints the file's path, not the token, so it doesn't end up in CI logs; `--api-token-file` points at another one for CI.
- The API can write to field devices, so a connection takes writes only if it was opened with `"allowWrites": true` or the project's connection says so; otherwise writes get `403`. Emulator and simulator writes are always allowed (they are ours).
- Profile scripts keep their trust rule: the app asks the person, as it does today; `mbtb serve` runs scripts only with `--allow-scripts`. The API can't grant it.
- No endpoint reads or writes arbitrary files: paths in requests must be under the project's folder or a folder given with `--api-root`; reports and captures are returned in the response, not written where the client says.

**MCP server for AI assistants.** The same operations are offered over the Model Context Protocol, so an assistant such as Claude Desktop, Claude Code or an IDE agent can read a device, start an emulator, run a test and explain the report. Built with the official C# SDK (`ModelContextProtocol`, `ModelContextProtocol.AspNetCore`; check its license and version when adding it, as for the other packages) on top of `IApiHost`, so MCP and HTTP can't drift apart.
- Transports: stdio with `mbtb mcp [--project file]` (what desktop assistants start themselves; a config snippet goes in `docs/mcp.md`), and Streamable HTTP at `/mcp` on the same server as the HTTP API, for the app and `mbtb serve`, behind the same token.
- Tools (small, with plain descriptions and JSON Schemas from the same contracts): `status`, `list_connections`, `list_devices`, `list_profiles`, `describe_profile`; `read`, `read_points`, `write`, `write_point`, `send_raw`; `emulation_start`, `emulation_stop`, `emulation_set_point`, `emulation_force_state`, `emulation_power_cycle`, `emulation_faults`; `run_sequence`, `run_compliance`, `run_soak`, `job_status`, `job_cancel`; `decode_frame`, `crc`, `convert_value` (the frame tools, which need no device); later `scan_units` and `probe_device`. Long tests report MCP progress notifications and return the report; replies carry both readable text and the structured JSON.
- Resources: the project, each profile and plant file, the latest reports and the dashboard's hints (`mbtb://profiles/{id}`, `mbtb://reports/{job}` …), so an assistant can read them without a tool call. Prompts: "diagnose this link" (counters + hints + a few reads), "check this device against the spec" (compliance + explanation), "draft a profile from this register map".
- Safety, stricter than the HTTP API since a model chooses the calls: tools that change something are marked with MCP's destructive/read-only hints so the client asks the person first; writes to real devices are refused unless the server was started with `--allow-writes` *and* the connection allows writes; `send_raw` with a write function code counts as a write. The emulator and the frame tools are always allowed. Scripts keep their trust rule. Tool output is data from devices and files: descriptions tell the model not to treat text from a device (identity strings, file records) as instructions.
- Tests: the SDK's in-memory client against the server: tool list and schemas, a read, an emulator run, a job with progress, and the write refusals; plus one run of `mbtb mcp` over stdio from a test process.

**Clients and docs.** The OpenAPI document is generated (`mbtb api schema`, checked into `schemas/openapi.json`, with a test that it is up to date, as for the other schemas). `docs/api.md` walks through the common jobs with `curl` and PowerShell. `examples/api/` has a short Python script (pytest style: start an emulated drive, run a sequence, assert on the report) using only `requests` and `websockets`; no generated client library is shipped.

**Tests.** Route tests run the API in-process (ASP.NET Core TestHost) against a fake `IApiHost`; integration tests run `mbtb serve`'s host against the emulator over loopback TCP: read/write by point, a job run to its report, cancel, the event stream, token and allow-writes refusals, and the OpenAPI document. The app host is tested headless over its view models, as the other app tests are.

**Order of work.**
1. `ModbusToolBox.Api` with `/status`, the token, problem details, OpenAPI; `mbtb serve`.
2. Master read/write/raw/points on named and inline connections, link pooling, allow-writes.
3. Emulation and simulator control; the event WebSocket with `traffic` and `emulation`.
4. Test jobs with reports; `jobs`, `values`, `stats` events.
5. The app host: Settings dialog, `--api`, the tabs following API actions.
6. The MCP server: `mbtb mcp` over stdio, then `/mcp` on the HTTP host; tools, resources, prompts; `docs/mcp.md`.
7. Docs, the Python example, then monitor and discovery (for the API and MCP together).

Done (step 1): `ModbusToolBox.Api` (ASP.NET Core slim builder, Kestrel on `localhost:8502`, 127.0.0.1 and ::1) with `GET /api/v1/status` and the OpenAPI document at `/api/v1/openapi.json`, descriptions taken from the doc comments. Every route, the OpenAPI document and unknown paths included, needs the bearer token; a missing or wrong one gets `401` problem details naming the token file, with `WWW-Authenticate: Bearer`. Unknown routes are `404` problem details, unhandled errors `500` ones. Host names other than `localhost`, `127.0.0.1` and `[::1]` get `400`, against DNS rebinding. No `appsettings.json` or `ASPNETCORE_*` variables are read, so nothing outside the code can add an endpoint; Ctrl+C stays with the program. The token file is made with owner-only access from the start (Windows ACL not inherited; mode 600 elsewhere), and tokens are compared in constant time. `mbtb serve [--port N] [--api-token-file F] [--project P]` (port 0 picks a free one; a taken port is an error) and `mbtb api schema [-o file]`, whose output is `schemas/openapi.json`, checked by a test. JSON sends nulls rather than leaving them out, so every property the document marks as required is present. 21 tests in the new `ModbusToolBox.Api.Tests` (TestHost for routes, real sockets for `serve`).

Done (step 2): an `ApiWorkspace` behind `IApiHost` holds the project, the connections added through the API and a `LinkPool`: one master per connection, opened on first use, closed after 30 s without a call, calls on one link in turn (a tag-map read isn't interleaved), a changed connection gets a new link, opening a project closes the old links. Routes: `GET /project`, `POST /project/open`; `GET/POST /connections` (a body with the fields of a project connection adds one for the session), `DELETE /connections/{name}` (API-added only); `POST /connections/{name}/read` (table, address, count, type, word order; registers or bits plus decoded `values`, or `text`), `/write` (exactly one of `registers`, `values` with a type, `text` or `coils`; FC 05/06 for one, 15/16 for several or with `multiple`), `/raw` (a hex PDU, sent byte for byte; an exception reply is a `200` with `modbusException`); `GET /devices`, `GET /devices/{d}/points[?name=…]`, `POST /devices/{d}/poll` (its tag map), `GET`/`PUT /devices/{d}/points/{p}` (engineering units, enum labels, ON/OFF, text). A device's exception is `502` problem details with `outcome` and `modbusException` (code, name), no reply `504`, a link failure or bad reply `502`; requests over a spec limit are `400` ("use /raw to send it anyway"). Writes need `"allowWrites": true` on the connection (a new project-file field, kept by the app when it saves the project; the CLI and the app write regardless), else `403`; raw PDUs count as writes unless they are FC 01–04, 07, 0B, 0C, 11, 14, 18, the reading sub-functions of 08, or 43/14. Files (projects, certificates of added connections) open only under `--api-root` folders or the `--project`'s folder, else `403`; relative paths start at the first. `mbtb serve` prints which connections allow writes and the allowed folders. JSON numbers are strict (no "5" for 5). Devices come from the project only; adding devices through the API, and a per-call timeout, are left for later. 53 tests (a simulator on loopback TCP behind the in-memory server, plus a real `mbtb serve` read and write).

Done (step 3): the workspace holds two plant slots, `/emulation` and `/simulator`, each running at most one plant (a `PlantRunner`) at a time; they share the routes. `POST …/start` takes a plant file (under the allowed folders), or `tcp`/`udp` with a profile (library IDs pass, profile files must be under the allowed folders) and units, or with an empty body the project's Emulation or Simulator setup; `faults` and value `sources` go on top. A second start is `409`, as is a taken port; a profile script that isn't trusted is `400` (`mbtb serve --allow-scripts` trusts them, as `emulate` does). `POST …/stop`, `GET …` (endpoints with the port they got, devices). Devices are named by their plant name, else their unit, with `-e2` … when two endpoints share one: `GET …/devices/{id}`, `GET …/points`, `GET`/`PUT …/points/{p}` (force a value as the device holds it; write rules don't run), `POST …/state`, `POST …/power-cycle`, `GET`/`POST`/`DELETE …/faults` (rules for that unit; the endpoint's are listed, not removed), `GET`/`PUT …/registers` (any of the four tables, straight into the data store; this is where the plan's `PUT /simulator/registers` went, per device), `GET …/activity` and `…/devices/{id}/activity` (the last 1000 entries, `?after=SEQ`). Emulator writes need no `allowWrites`. `GET /api/v1/events` is the WebSocket: topics from `?topic=` or `{"subscribe": [...]}` / `{"unsubscribe": [...]}`, answered with a `subscribed` message; each message is `{topic, time, data}`: `traffic` carries every request, reply and timeout of the API's links in the `.jsonl` log's shape (`MasterTrafficRecords`, now shared with the log writer), `emulation` the activity entries of both slots (requests, connects, faults that fired, state changes and write-rule notes). `values`, `jobs` and `stats` are refused as coming later. A client more than 1000 messages behind is closed with PolicyViolation and a reason. `GET /status` lists the running plants. 11 tests (64 in all), one of them through a real `mbtb serve` and a `ClientWebSocket`.

---

## 4. Architecture

```
ModbusToolBox.sln
├─ src/
│  ├─ ModbusToolBox.Protocol     PDU model, all FC encoders/decoders, exceptions, data-type
│  │                             conversion. Pure, no I/O. Every rule tagged with its spec ref.
│  ├─ ModbusToolBox.Framing      RTU (CRC + t1.5/t3.5), ASCII (LRC, ':'/CRLF, changeable LF),
│  │                             MBAP; streaming frame parsers for live and sniffed data.
│  ├─ ModbusToolBox.Transport    Serial (incl. high-resolution timing path), TCP, TLS, UDP,
│  │                             RTU/ASCII-over-TCP, pcap source; one ITransport interface.
│  ├─ ModbusToolBox.Engine       Master, Slave simulator, Gateway, Proxy, Monitor, Scanner,
│  │                             fault injection, test runner, statistics.
│  │  └─ Emulation/              (namespace ModbusToolBox.Engine.Emulation, inside Engine rather
│  │                             than its own project, since the simulator calls the runtime on
│  │                             every request) Profile model + JSON Schema, profile runtime
│  │                             (points, value sources, state machine, quirks), plant runner,
│  │                             profile learner, record/replay, SunSpec import.
│  │  └─ Testing/                Test sequences + runner, compliance check, soak test, link
│  │                             statistics, fault hints, JUnit/HTML reports.
│  ├─ ModbusToolBox.Project      Project file model and checker, register map CSV import/export.
│  │                             (The PCAPNG writer lives in Engine/Monitoring; the tag map in
│  │                             Engine/Tags and the rolling log in Engine/Logging.)
│  ├─ ModbusToolBox.Api          (M11, in progress) HTTP/WebSocket integration API and MCP server
│  │                             (ASP.NET Core): routes, MCP tools, JSON contracts and token
│  │                             check over an IApiHost the app and the CLI each implement.
│  ├─ ModbusToolBox.App          WPF UI (MVVM).
│  └─ ModbusToolBox.Cli          `mbtb read|write|scan|sim|emulate|monitor|test …`
├─ profiles/                     Shipped device profile library (generic meter, VFD, PLC I/O,
│                                temperature controller, SunSpec inverter, …), embedded in Engine
├─ schemas/                      JSON Schemas for profiles, plant files and test sequences
├─ sequences/                    Example test sequences
└─ tests/
   ├─ Protocol.Tests             Examples from [MB-AP] §6 byte for byte; limits; exceptions.
   ├─ Framing.Tests              [MB-SL] CRC/LRC examples; split/joined/noisy byte streams.
   ├─ Integration.Tests          Master ↔ own simulator over TCP, com0com, TLS.
   ├─ Emulation.Tests            Every shipped profile loads, validates, and gives the exceptions
   │                             its map promises; record → replay gives identical traffic.
   └─ Interop.Tests (optional)   Against pymodbus / libmodbus servers and clients.
```

Rules:
- Protocol and Framing have no dependency on I/O or UI, so the same code decodes live traffic, sniffed traffic and pasted hex.
- Everything is async with cancellation; the UI never blocks on a port.
- Timestamps come from `Stopwatch` (high-resolution), not `DateTime`.

---

## 5. Milestones

| # | Milestone | Done when |
|---|-----------|-----------|
| M1 | Protocol + Framing core | All FCs encode/decode; CRC/LRC/MBAP pass the spec examples; streaming RTU/ASCII parsers pass split/merged/noisy tests |
| M2 | Transports + CLI master | `mbtb read` works over RTU, ASCII, TCP, RTU-over-TCP against a real or com0com device |
| M3 | Slave simulator + fault injection | Master ↔ simulator integration tests pass on every transport; every exception code and fault type reproducible |
| M4 | WPF app: master, simulator, frame tools | Poll groups, live grid, value converter, frame builder/decoder usable end to end |
| M5 | Bus monitor + proxy + PCAPNG export | Passive RS-485 sniffing with correct frame splitting at 9600–115200; TCP capture; files open in Wireshark |
| M6 | Discovery + gateway | ID scan, serial auto-detect, FC/range probing, TCP→RTU gateway |
| M7 | Device emulation | Profile schema + editor; profile runtime with state machine and quirks; plant files on serial multi-drop and TCP; learn-from-device and record/replay; SunSpec import; `mbtb emulate` headless; 5+ profiles in the library |
| M8 | Test sequences, compliance check, soak, dashboard | JUnit report from CLI; compliance report on the simulator lists 0 failures, and injected faults are caught |
| M9 | TLS ([MB-SEC]), UDP, polish, installer | Mutual-TLS session against a test server; signed installer/portable exe |
| M10 | Projects & logging | Project files open/save in the app and drive the CLI; profile as master tag map; CSV register maps; rolling traffic log |
| M11 | Integration API + MCP | `mbtb serve` and the app's `--api` answer the same `/api/v1` routes; a Python script starts an emulated drive, writes by point name, runs a sequence as a job and reads its report, and follows the event stream; writes to a connection without `allowWrites` are refused; the OpenAPI document is generated and checked; an MCP client (stdio `mbtb mcp` and HTTP `/mcp`) lists the tools, reads a device, runs a compliance check on the emulator with progress, and is refused a field-device write without `--allow-writes` |

Done in M9 (release build): `powershell -File build/package.ps1 [-CertificatePath x.pfx | -DevCertificate]` publishes the app
and `mbtb` as self-contained single-file x64 executables (no .NET install needed; about 88 MB together), signs them, zips them
with the schemas, the sample sequence and a readme (`artifacts/ModbusToolBox-1.0.0-win-x64-portable.zip`), and packs a signed
MSIX (`…-win-x64.msix`) whose `mbtb` alias works in any terminal. Version 1.0.0 comes from `Directory.Build.props` and shows
in the window title and `mbtb --version`; `build/make-icons.ps1` draws the icon and MSIX logos. The MSIX was built and signed
with a development certificate but not installed, since that needs the certificate trusted on the PC first.

The profile **schema and runtime core** of M7 should be designed during M3, so the
simulator's data tables are just a "generic device" profile rather than a separate system.

---

## 6. Risks

- **RTU timing on Windows:** USB-serial adapters buffer and add latency (often 1–16 ms), which breaks t3.5 frame splitting at high baud. Mitigation: set the FTDI latency timer to 1 ms where possible, fall back to CRC-validated splitting when gaps are unreliable, and show a "timing confidence" indicator.
- **Passive serial sniffing** needs a receive-only RS-485 tap; document wiring and biasing ([TIA-485]).
- **Npcap** is a separate install with its own license; make TCP capture optional (proxy mode works without it). Done in M5: the tool loads `wpcap.dll` from the Npcap folder at run time and reports when it's missing.
- **Emulation fidelity:** a profile is only as accurate as its source (vendor manual or a learned capture). Mark each profile with its source and how it was checked, and flag learned profiles as drafts until verified against the real device.
- **Vendor names in profiles:** shipped profiles stay generic ("Generic 3-phase meter"); profiles of named vendor products are user-created and kept in the user's project, not the shipped library.
- **Script hooks** run user C# code in-process; load only scripts from the user's own project and never from received files without asking.
  Done: a script never runs unless allowed: `--allow-scripts` on `mbtb emulate`/`simulate` (for that command only), or a
  Yes to the app's question, which names the script file and holds until the app closes. Loading, showing and checking
  a profile never runs its script. There is no sandbox: an allowed script can do anything the user can.
- **[MB-SEC] test partners** are rare; build our own TLS server in the simulator for loopback tests. Done in M9; no third-party [MB-SEC] device or client has been tried yet.
- **Integration API (M11):** it can write to real plant equipment from a script nobody is watching; writes are off per connection unless allowed, and the server is loopback-only with a token. Driving the app's tabs from another thread risks UI races; only view-model state goes through the dispatcher, and each API call is one dispatcher hop. Adding ASP.NET Core grows both executables (to be measured, open decision 6). Through MCP a model picks the calls, so it may try writes nobody intended, or follow text a device returned; writes need two separate allows, and changing tools are marked so the client asks first. The MCP spec and the C# SDK still change between versions; keep the SDK pinned and the tool surface small.
- **Code signing:** `build/package.ps1` signs the executables and the MSIX with signtool. A release needs a real code-signing certificate (`-CertificatePath`, plus `-TimestampUrl`); `-DevCertificate` makes a self-signed one for testing, and that MSIX only installs where the person has trusted its certificate themselves.

---

## 7. Open decisions

1. UI framework: WPF (recommended) vs. Avalonia if Linux/macOS is ever wanted.
2. License for this project (Apache-2.0 would match the code nearby). Decided: MIT (`LICENSE`); the libraries the builds include are listed in `THIRD-PARTY-NOTICES.txt`, and both ship in the portable zip and the MSIX.
3. ~~Whether the PCAPNG serial wrapping should target Wireshark's existing dissector or a custom Lua dissector.~~ Decided in M5: Wireshark's built-in dissectors through exported PDUs (link type 252): serial frames go to `mbrtu` (ASCII frames as their RTU equivalent, original text in the packet comment), TCP to `mbtcp` with the server port written as 502. No Lua needed. Raw captures on another port need Preferences › Protocols › Modbus/TCP port (tshark `-o mbtcp.tcp.port:N`); the export adds a comment saying so.
4. Which device types to include first in the shipped profile library.
5. Whether emulation scripting is C# (recommended) or a sandboxed language such as Lua, if profiles will be shared between users. Decided: C#, with the allow step above instead of a sandbox.
6. Integration API server (§3.11): ASP.NET Core (Kestrel, minimal APIs) vs. `HttpListener`. Decided: ASP.NET Core, for real HTTP/1.1 and WebSocket handling, OpenAPI generation, TestHost for tests and the MCP SDK's HTTP transport (MIT, from Microsoft). Its cost is executable size: the compressed single-file `mbtb.exe` went from 39.9 MB to 52.4 MB (+13.1 MB) with step 1; the app will grow about the same when it gets the API.
7. Whether the app's API should also control the app windows (open a tab, show a dialog), or only the tools behind them, as planned.
