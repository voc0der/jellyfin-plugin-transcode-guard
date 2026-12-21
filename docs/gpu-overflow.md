# Overflow GPUs

When the [GPU resource guard](../FEATURES.md#gpu-resource-guard) has no room for a transcode, it can
send it to a GPU in another server instead of refusing it. Jellyfin launches
[ffmpeg-over-ip](https://github.com/steelbrain/ffmpeg-over-ip)'s client in FFmpeg's place, FFmpeg runs
on the other server, and all files are read and written back through the client. The other server needs
no access to your media.

In the examples, `192.168.1.20` is the server with the spare GPUs and `192.168.1.10` is Jellyfin's.

> [!WARNING]
> ffmpeg-over-ip does not encrypt its traffic, and anyone with its secret can run FFmpeg on the server
> and read Jellyfin's files. Keep it on a network you trust, and let only Jellyfin connect.

## What goes there

Transcodes of a file on the Jellyfin server, to the formats ticked for each GPU. H.264 and HEVC are ticked
by default. Tick AV1 for a card that encodes it, which NVIDIA cards do from the RTX 40 series on.

When this server is nearly full and a video starts, the formats those GPUs may take move to the front of
the player's list. So Jellyfin can keep encoding AV1 here and still send HEVC there. The format is set when a
video starts, so one already playing in AV1 can't move to a card without it.

Everything else is refused as before:

- videos for a player that only accepts formats no overflow GPU may take
- AV1 sources, unless AV1 is ticked, and 4:2:2 / 4:4:4 sources
- streams Jellyfin reads from a URL, such as most Live TV
- anything when Jellyfin itself is set to a GPU other than index 0

## On the server with the GPUs

These commands are for Debian and run as root.

**1. Driver libraries.** Persistence keeps `nvidia-smi` fast enough for the guard.

```bash
apt install nvidia-persistenced nvidia-modprobe libcuda1 libnvidia-encode1 libnvcuvid1 curl unzip
systemctl enable --now nvidia-persistenced
```

**2. ffmpeg-over-ip.** Its release should bundle the same FFmpeg version as your `jellyfin-ffmpeg`.

```bash
useradd --system --create-home --home-dir /var/lib/ffmpeg-over-ip --shell /usr/sbin/nologin -G video foip
mkdir -p /opt/ffmpeg-over-ip /etc/ffmpeg-over-ip && cd /opt/ffmpeg-over-ip
B=https://github.com/steelbrain/ffmpeg-over-ip/releases/download/v7.0.0
curl -fsSLO $B/SHA256SUMS && curl -fsSLO $B/linux-amd64-ffmpeg-over-ip-server.zip
sha256sum --ignore-missing -c SHA256SUMS && unzip -o linux-amd64-ffmpeg-over-ip-server.zip
```

**3. One instance per GPU.** Each has its own port and sees only its own GPU. For a second GPU, repeat
this with another name, port and index.

```bash
NAME=1080ti PORT=5050 INDEX=0
printf '{ "address": "0.0.0.0:%s", "authSecret": "%s", "log": "stdout" }\n' $PORT "$(openssl rand -hex 32)" > /etc/ffmpeg-over-ip/$NAME.jsonc
echo "CUDA_VISIBLE_DEVICES=$INDEX" > /etc/ffmpeg-over-ip/$NAME.env
chown root:foip /etc/ffmpeg-over-ip/$NAME.jsonc && chmod 640 /etc/ffmpeg-over-ip/$NAME.jsonc
```

`/etc/systemd/system/ffmpeg-over-ip@.service`:

```ini
[Unit]
Description=ffmpeg-over-ip server (%i)
Wants=network-online.target nvidia-persistenced.service
After=network-online.target nvidia-persistenced.service

[Service]
User=foip
Environment=CUDA_DEVICE_ORDER=PCI_BUS_ID
Environment=CUDA_CACHE_PATH=/var/lib/ffmpeg-over-ip/cuda-cache
EnvironmentFile=/etc/ffmpeg-over-ip/%i.env
StateDirectory=ffmpeg-over-ip
ExecStartPre=+/usr/bin/nvidia-modprobe -u -c=0
ExecStart=/opt/ffmpeg-over-ip/ffmpeg-over-ip-server --config /etc/ffmpeg-over-ip/%i.jsonc
Restart=on-failure
RestartSec=2
NoNewPrivileges=yes
ProtectSystem=strict
ProtectHome=yes
PrivateTmp=yes
IPAddressDeny=any
IPAddressAllow=localhost 192.168.1.10

[Install]
WantedBy=multi-user.target
```

**4. The stats port.** Each connection gets one reply: a row per GPU, and a `mac` row per network card so
that Transcode Guard can wake the server later.

`/usr/local/bin/gpu-stats`, made executable with `chmod 755`:

```sh
#!/bin/sh
nvidia-smi --query-gpu=index,memory.free,memory.total,encoder.stats.sessionCount,name --format=csv,noheader,nounits
for card in /sys/class/net/*; do
    if [ -e "$card/device" ]; then echo "mac, $(cat "$card/address")"; fi
done
```

`/etc/systemd/system/gpu-stats.socket`:

```ini
[Unit]
Description=GPU stats for Jellyfin

[Socket]
ListenStream=5051
Accept=yes
MaxConnections=8
IPAddressDeny=any
IPAddressAllow=localhost 192.168.1.10

[Install]
WantedBy=sockets.target
```

`/etc/systemd/system/gpu-stats@.service`:

```ini
[Unit]
Description=GPU stats reply
CollectMode=inactive-or-failed

[Service]
User=foip
ExecStart=/usr/local/bin/gpu-stats
StandardInput=socket
StandardOutput=socket
StandardError=journal
RuntimeMaxSec=5
```

```bash
systemctl daemon-reload
systemctl enable --now ffmpeg-over-ip@1080ti gpu-stats.socket
cat </dev/tcp/127.0.0.1/5051
```

## On the Jellyfin server

Put a copy of the client in a folder of its own for each GPU, somewhere Jellyfin can read, for example
`/config/foip/1080ti/ffmpeg`. Next to it, `ffmpeg-over-ip.client.jsonc` says where it leads:

```json
{ "address": "192.168.1.20:5050", "authSecret": "the secret from that instance" }
```

Leave `fallbackToLocal` off. It would run the transcode on the GPU that has no room for it. Then, as the
user Jellyfin runs as:

```bash
/config/foip/1080ti/ffmpeg -version
```

That should print a version, which comes from the other server.

In the plugin's **GPU Guard** tab, switch on **Use overflow GPUs** and add each GPU: the client's path,
`192.168.1.20:5051` as the stats address, and the GPU's index in that report. Each transcode goes to the card running the fewest, and to the first listed
when they are equal, so list the fastest card first.

**Maximum transcodes** matters more than memory. Encoders run out of speed first, and then every stream
on the card stutters. Divide the frames per second the card reaches on a 4K HDR file by 24, and stay
below that.

## Waking the server

Enter the **MAC address** of the network card that wakes the server on each of its GPUs. Left empty,
Transcode Guard uses the addresses the server reported while it was awake, so it has to have answered once.

A server that does not answer is sent a Wake-on-LAN packet when a transcode does not fit on Jellyfin's
own GPU, and not before: it is never woken in case it is needed. Waking takes
longer than players wait, so a transcode that finds it asleep does not start, and the viewer is shown
the **Waking Message**, which asks them to try the video again. Transcode Guard then checks every five
seconds, and sends the **Ready Message** once a GPU there has room and its client answers `-version`. If
that has not happened after three minutes, it sends the **Failed Message** instead.

The server has to allow it. Enable Wake-on-LAN in its firmware, then in the network card, which forgets
the setting at every boot:

```ini
# /etc/systemd/system/wol.service, with your interface's name
[Unit]
Description=Allow Wake-on-LAN
After=network.target

[Service]
Type=oneshot
ExecStart=/usr/sbin/ethtool -s eno1 wol g

[Install]
WantedBy=multi-user.target
```

If the server suspends itself when idle, what decides that has to count a transcode as activity. One is
running, or paused, while there is a connection to an ffmpeg-over-ip port:

```sh
ss -Htn state established '( sport = :5050 or sport = :5052 )' | grep -q .
```

**When to set a wake address.** On the same network as the server, Jellyfin sends an ordinary broadcast
and needs nothing more. In a container it does not: broadcasts never leave a Docker network, and a packet
to the server's own address only reaches the card that address belongs to, which may not be the one that
wakes it. Have the Docker host turn it into a broadcast instead:

1. Pick a LAN address that nothing uses, outside your router's DHCP range. Here it is `192.168.1.250`.
2. Tell the Docker host to deliver that address to every machine on the network:

   ```ini
   # /etc/systemd/system/wake-address.service, with your interface and address
   [Unit]
   Description=Deliver Wake-on-LAN packets to the whole network
   Wants=network-online.target
   After=network-online.target

   [Service]
   Type=oneshot
   ExecStart=/usr/sbin/ip neigh replace 192.168.1.250 lladdr ff:ff:ff:ff:ff:ff dev eth0 nud permanent

   [Install]
   WantedBy=multi-user.target
   ```
3. Enter `192.168.1.250` as the **Wake address** of each GPU in that server.

**Jellyfin behind a VPN container.** Its kill switch has to let through TCP to the server's ffmpeg-over-ip
and stats ports, and UDP to port 9 of the wake address.

## When it is not used

Jellyfin's log says why, for every transcode that could have gone and did not:

| Reason | Meaning |
| --- | --- |
| `is running 3 of at most 3 transcodes` | The card is at your maximum, counting everyone's encoder sessions |
| `could not be read` | The stats address did not answer, or does not list that index |
| `exited with code 1` | The client cannot reach its ffmpeg-over-ip instance, or the secret is wrong |
| `failed to start a transcode moments ago` | The last launch failed; the card is tried again after 30 seconds |
| `the video codec is av1_nvenc` | See [What goes there](#what-goes-there) |
