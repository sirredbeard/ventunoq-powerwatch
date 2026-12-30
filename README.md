# ventunoq-powerwatch

VENTUNO Q powerwatch records the board's power and sensor readings to help investigate unexpected shutdowns.

The service writes to the board's eMMC and keeps a second copy on `/data`. On the tested board, `/data` is a separate NVMe drive. The NVMe copy is not an off-board backup.

## Requirements

- Arduino VENTUNO Q running Linux on ARM64.
- The INA232 hwmon driver, `systemd`, `journalctl`, and the usual `/proc` and `/sys` mounts.
- A mounted `/data` with space for the archive.
- .NET 11 SDK to build. The tested SDK is `11.0.100-rc.3.26522.148`.

The published binary is self-contained and does not need a .NET runtime installation.

## Build and install

```sh
dotnet publish -c Release -r linux-arm64 --self-contained true -o publish
sudo groupadd --system powerwatch-archive
sudo install -d -m 2770 -o root -g powerwatch-archive /data/ventunoq-powerwatch-evidence
sudo install -d -m 755 /opt/ventunoq-powerwatch
sudo cp -a publish/. /opt/ventunoq-powerwatch/
sudo install -m 644 ventunoq-powerwatch.service /etc/systemd/system/
sudo systemctl daemon-reload
sudo systemctl enable --now ventunoq-powerwatch.service
```

Skip `groupadd` if `powerwatch-archive` already exists. Stop the service before replacing an installed binary.

```sh
systemctl status ventunoq-powerwatch.service
sudo tail -f /var/lib/ventunoq-powerwatch/powerwatch.jsonl
sudo ls -l /data/ventunoq-powerwatch-evidence/
```

The logs and archives grow without automatic deletion. Check free space on both filesystems. A write failure stops the service rather than silently dropping the archive copy.

## Samples

The one-second path records every INA232, UCSI source supply, CPU load and utilization, CPU frequency policy, thermal zone, and `/proc/meminfo`. The hwmon directory is found by its `name` on every sample.

A separate sweep starts at most once every 10 seconds. It reads the hwmon, power supply, and regulator class trees, including their real subdirectories, and records symlink targets without following the links. The sweep also records the exported reboot-reason cells, remote processor attributes, pstore backend parameters, RTC value, and Linux NTP clock state. The sweep has its own start and end times. `extended.latest` is present only when a new sweep completes; `null` on other samples does not mean the devices disappeared. Unreadable attributes are `null`.

The reboot-reason cell is a numeric firmware value. The service does not assign a meaning to it. `/dev/ttyACM0` and the Arduino router socket are recorded as present or absent; they are not MCU power readings. The [Arduino Bridge documentation](https://docs.arduino.cc/tutorials/ventuno-q/bridge/) describes application-provided RPC methods, not a standard MCU power telemetry method.

INA232 bus voltage is in millivolts, current in milliamps, and power in microwatts. UCSI voltage and current use microvolts and microamps. Frequencies are in kHz and thermal readings in millidegrees Celsius. `meminfo` retains the kernel's numeric values: most memory sizes are in kB, while counts such as `HugePages_Total` are not. Raw sysfs attributes retain their kernel-provided text and units.

Every log record carries `boot_id`, UTC `wall_time`, and `uptime_seconds` from `/proc/uptime`. A sample's time is taken at the beginning of its reads. The board's wall clock can be wrong before synchronization; use the boot ID and uptime to order records within one boot. The NTP reading comes from `ntp_gettimex`, and its structure layout is checked for Linux ARM64. The timesync marker is recorded separately and does not by itself prove current synchronization.

If consecutive sample starts are more than two seconds apart, a `gap` record gives the preceding and following uptime values. A gap does not identify its cause.

## Recovery and evidence

Every append is flushed and fsynced. At startup, the service truncates an incomplete final line and records the last complete record's timestamp, boot ID, type, clean status, and truncated byte count. Existing records from the original version remain readable. A `stop` record is written on SIGTERM or SIGINT. An invalid complete record stops startup rather than being replaced.

The archive under `/data/ventunoq-powerwatch-evidence` contains:

- `segments/`: a byte-for-byte copy of the complete log, split into numbered segments at approximately 64 MiB. Segments are retained.
- `incidents.jsonl`: unclean service stops, with up to five minutes of preceding rail, thermal, and CPU ranges. Existing start records are scanned for earlier unclean stops.
- `boot-verdicts.jsonl`: the last observed service-stop status for each previous boot.
- `journals/`: a JSON journal export for the previous boot, when the journal remains available. Export runs in the background.
- `pstore/`: startup captures of `/sys/fs/pstore` and files already saved by `systemd-pstore`, grouped by the boot and capture that observed them.

An unclean service stop is evidence of an interruption, not proof of a power cut. A clean service stop does not prove a clean shutdown. The boot verdict therefore leaves the shutdown cause unknown. A missing previous record also cannot establish a verdict.

The source is written before the archive. After an interruption, startup checks the archive against the source and copies any missing complete records. A mismatch or an archive longer than the source stops startup without replacing either file. `fsync` requests durability from the filesystem and storage device; actual power-loss behavior depends on both.

The previous boot's journal may already have been vacuumed. Pstore may be empty, unavailable, or already moved by `systemd-pstore`. Capture status and read errors are retained rather than treated as proof that no crash occurred.

## Incident bundle

Find an incident ID and create a ZIP outside the repository:

```sh
sudo cat /data/ventunoq-powerwatch-evidence/incidents.jsonl
sudo sh -c 'umask 077; /opt/ventunoq-powerwatch/ventunoq-powerwatch --bundle INCIDENT_ID --archive /data/ventunoq-powerwatch-evidence --output /data/incident.zip'
```

The bundle contains the incident record, the preceding five-minute raw log slice, the previous boot's journal if available, and the pstore capture from the boot that observed the interruption. Journals and sensor records can contain private information. Review the ZIP before sharing it.

## Test

The test uses live sensors and temporary logs, including a torn copy, a stopped sampler, a historical interruption, and enough records to rotate an archive:

```sh
python3 test-powerwatch.py publish/ventunoq-powerwatch
```

On the VENTUNO Q tested December 29, 2026, the service found 47 hwmon devices, one power supply, and 22 regulators. The original log was backed up before deployment and its complete records were checked against the live log. A recovered interruption produced a bundle with 300 raw records and the previous boot's journal.

## License

MIT. See [LICENSE](LICENSE).
