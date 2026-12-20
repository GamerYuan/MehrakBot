# Host monitoring

On a native Linux Docker host, use the monitoring override with the base Compose file:

```sh
docker compose --env-file .env.local -f docker-compose.yml -f docker-compose.host-monitoring.yml up -d
```

Compose defaults to `./otel`. For Dokploy, set `OTEL_CONFIG_DIR=../files/otel` in `.env` and place `otel-collector-config.yaml`, `otel-hostmetrics.yaml` and `otel-host-monitor-config.yaml` there.

Use Docker Engine 28 or newer on Linux kernel 5.12 or newer so Docker makes existing submounts read-only. The override requires host networking and a shared or slave root mount (`findmnt -no PROPAGATION /`). It is not intended to measure the Windows or macOS host behind Docker Desktop. Recreate `otel-host-monitor` after adding host mounts; mounts propagated after startup may not inherit the read-only flag.

The host monitor replaces the bridge collector's host scraper and forwards metrics every 30 seconds via loopback OTLP (`127.0.0.1:14317`). The bridge collector continues exporting to ClickHouse. App telemetry endpoints and pipelines are unchanged.

| What to chart | Metric | How to read it |
| --- | --- | --- |
| Used and free space per mount | `system.filesystem.usage` | Bytes by `mountpoint` and `state` |
| Filesystem utilization | `system.filesystem.utilization` | Fraction used, from 0 to 1 |
| Inode usage | `system.filesystem.inodes.usage` | Inodes by `mountpoint` and `state` |
| Network traffic | `system.network.io` | Use a rate of the cumulative bytes by `device` and `direction` |
| Open TCP connections | `system.network.connections` | Select `state=ESTABLISHED` for active connections; `LISTEN` counts listening sockets |

The override is opt-in because the monitor can read host files accessible to its unprivileged user through the read-only `/hostfs` mount. It runs without Linux capabilities or an OTLP listener. Ensure its UID (`10001`) does not have access to privileged sockets or sensitive host files. Without the override, there are no filesystem metrics, and the existing network scraper sees the collector's network namespace rather than the host's.
