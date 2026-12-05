# Status server (optional)

The left column of the panel can show your own server's load, a list of services, the weather and your
next appointments. DeskPanel does **not** ship a server: anything that returns one JSON document works,
including a static file written by a cron job.

Without a server URL the panel shows the clock, the date and the PC values only.

## Request

The phone sends `GET <your URL>` every few seconds while its screen is on, with the header
`X-Panel-Token: <your token>`. Your server should reject requests with a wrong token. Redirects are not
followed. The answer must be status 200, UTF-8 JSON, at most 512 KB.

## HTTP and HTTPS

- `https://` works with any address (the certificate must be valid for Android).
- `http://` is used **only** if the host resolves to private addresses exclusively: `10.0.0.0/8`,
  `172.16.0.0/12`, `192.168.0.0/16`, IPv6 `fc00::/7`, or loopback. The app then connects to the
  resolved IP address, so name-based virtual hosts do not work over HTTP.
- **Over HTTP the token and all data travel unencrypted.** Anyone who can read your network traffic can
  read them. Use a token that protects nothing else, or use HTTPS.

## Format

See [`examples/panel.example.json`](../examples/panel.example.json). Every part is optional; what is
missing is shown as `–`.

| Field | Meaning |
|---|---|
| `server.cpu_percent`, `server.cpu_temp_c` | numbers |
| `server.ram.used`, `server.ram.total` | bytes |
| `server.disks[]` | `used`, `total` in bytes and `label` (at most 7 characters are shown). The first two entries are shown |
| `services.online`, `services.total` | numbers |
| `services.list[]` | `name`, `up`; entries with `up: false` are named in red |
| `weather` | `temp`, `min`, `max` in °C, `code` = [WMO weather code](https://open-meteo.com/en/docs), `is_day` |
| `calendar[]` | `title`, `start` (`YYYY-MM-DD` or ISO 8601 with offset), `all_day`. The next three are shown |

Enter URL and token in the PC editor before pairing (they are handed to the phone encrypted during
pairing), or on the phone under *Einstellungen*.
