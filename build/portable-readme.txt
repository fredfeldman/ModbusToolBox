Modbus Tool Box $VERSION$ (portable)
====================================

Nothing to install: no .NET runtime needed. Unzip anywhere and run.

  ModbusToolBox.App.exe   The Windows app: master, simulator, bus monitor, discovery, emulation,
                          tests and dashboard.
  mbtb.exe                The same engine on the command line. Start with:  mbtb --help
  schemas\                JSON Schemas for device profiles, plant files and test sequences.
  sequences\              Example test sequence ('mbtb test run sequences\generic-vfd-start-stop.json').
  LICENSE.txt             MIT License.
  THIRD-PARTY-NOTICES.txt Licenses of the libraries included.

A few commands
--------------
  mbtb read --tcp 192.168.1.10 -a 0 -c 10          read 10 holding registers over Modbus/TCP
  mbtb read --serial COM3 -b 9600 -u 5 -a 100      the same over RTU
  mbtb simulate --tcp 1502 -u 1-3                  simulate three devices on port 1502
  mbtb test compliance --tcp 192.168.1.10          check a device against the spec
  mbtb scan --serial COM3                          find which addresses answer

Modbus/TCP Security (TLS, port 802)
-----------------------------------
  mbtb cert make -o certs --server localhost,127.0.0.1 --client hmi:operator
  mbtb simulate --tls 802 --cert certs\server.pfx --ca certs\ca.pem --role operator=read
  mbtb read --tls 127.0.0.1 --cert certs\client-hmi.pfx --ca certs\ca.pem
  mbtb cert check 192.168.1.10                     what a device's TLS port presents

The certificates 'mbtb cert make' writes are for testing. Keep ca.pfx private.
