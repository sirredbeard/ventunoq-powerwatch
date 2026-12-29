# ventunoq-powerwatch

VENTUNO Q powerwatch records the board's INA232 rail readings and Linux sensor data once per second.

The service writes locally. It does not need a network connection or a .NET runtime installation.

## Requirements

- Arduino VENTUNO Q running Linux on ARM64.
- The INA232 hwmon driver, `systemd`, and the usual `/proc` and `/sys` mounts.
- .NET 11 SDK to build. The current build was tested with `11.0.100-rc.3.26522.148`.

## Build and install

Build the self-contained binary:

```sh
dotnet publish -c Release -r linux-arm64 --self-contained true -o publish
```

Install and start the service:

```sh
sudo install -d -m 755 /opt/ventunoq-powerwatch
sudo cp -a publish/. /opt/ventunoq-powerwatch/
sudo install -m 644 ventunoq-powerwatch.service /etc/systemd/system/
sudo systemctl daemon-reload
sudo systemctl enable --now ventunoq-powerwatch.service
```

Read the log and service status:

```sh
sudo tail -f /var/lib/ventunoq-powerwatch/powerwatch.jsonl
systemctl status ventunoq-powerwatch.service
```

The log grows continuously. Keep enough free space and archive it only while the service is stopped. A full disk stops the service rather than silently dropping samples.

## Records

Each JSON line carries `boot_id`, UTC `wall_time`, and `uptime_seconds` from `/proc/uptime`. Wall time can be wrong before clock synchronization; use the boot ID and uptime to order records within one boot.

Samples include every hwmon device named `ina232`, every UCSI source power supply, CPU load and utilization, each CPU frequency policy, every thermal zone, and `/proc/meminfo`. The hwmon directory is found by its `name` on every sample. Missing or unreadable values are `null`; a missing device produces an empty array.

INA232 bus voltage is in millivolts, current in milliamps, and power in microwatts. UCSI voltage and current use microvolts and microamps. Frequencies are in kHz and thermal readings in millidegrees Celsius. `meminfo` retains the kernel's numeric values: most memory sizes are in kB, while counts such as `HugePages_Total` are not.

Each append is flushed and fsynced. At startup, the service truncates an incomplete final line, then writes a `start` record with the previous complete record's timestamp, boot ID, type, clean status, and truncated byte count. A `stop` record is written on SIGTERM or SIGINT. A missing stop record or a torn tail is marked unclean. An empty log has an unknown previous status. Invalid complete JSON causes startup to fail rather than changing complete records.

`fsync` requests durability from the filesystem and storage device. The device and its power-loss behavior still determine whether the write reaches persistent media.

## Test

The test uses live sensors and a temporary log, including a deliberately torn copy:

```sh
python3 test-powerwatch.py publish/ventunoq-powerwatch
```

## License

MIT. See [LICENSE](LICENSE).
