#!/usr/bin/env python3
"""
Minimal Evertz/Quartz ASCII router simulator for testing Zimam without hardware.

    python tools/quartz_sim.py --port 4000 --size 32 --levels V

Then add a device in Zimam: driver Evertz_Quartz, IP 127.0.0.1, port 4000.

Supported:  .S<levels><dest>,<src>   take (acks .A, broadcasts .U to every client)
            .I<level><dest>          interrogate (replies .A<level><dest>,<src>)
            .RS<n> / .RD<n>          name read (replies .RAS<n>,<name> / .RAD<n>,<name>)
            .L<dest>,<0|1>           lock / unlock (takes on a locked dest are refused with .E)
            .F<n>                    salvo (acks only)
            .#01                     ping (acks .A)
This is a test double, not a reference implementation of the Evertz protocol.
"""
import argparse, asyncio

parser = argparse.ArgumentParser()
parser.add_argument("--port", type=int, default=4000)
parser.add_argument("--size", type=int, default=32)
parser.add_argument("--levels", default="V")
args = parser.parse_args()

xpt = {lv: {d: d for d in range(1, args.size + 1)} for lv in args.levels}
locked = set()
clients = set()

def broadcast(line):
    for w in list(clients):
        try:
            w.write((line + "\r").encode())
        except Exception:
            clients.discard(w)

def handle(cmd):
    """Returns (reply, broadcast_list)."""
    try:
        if cmd == ".#01":
            return ".A", []
        if cmd.startswith(".S"):
            body = cmd[2:]
            lvls = "".join(c for c in body if c.isalpha())
            d, s = map(int, body[len(lvls):].split(","))
            if any(l not in xpt for l in lvls) or not (1 <= d <= args.size and 1 <= s <= args.size):
                return ".E", []
            if d in locked:
                return ".E", []
            for l in lvls:
                xpt[l][d] = s
            return ".A", [f".U{lvls}{d},{s}"]
        if cmd.startswith(".I"):
            l, d = cmd[2], int(cmd[3:])
            return f".A{l}{d},{xpt[l][d]}", []
        if cmd.startswith(".RS"):
            n = int(cmd[3:]); return f".RAS{n},SIM-SRC-{n}", []
        if cmd.startswith(".RD"):
            n = int(cmd[3:]); return f".RAD{n},SIM-DST-{n}", []
        if cmd.startswith(".L"):
            d, on = map(int, cmd[2:].split(","))
            (locked.add if on else locked.discard)(d)
            return ".A", []
        if cmd.startswith(".F"):
            return ".A", []
    except Exception:
        pass
    return ".E", []

async def client(reader, writer):
    clients.add(writer)
    peer = writer.get_extra_info("peername")
    print("connect", peer)
    buf = b""
    try:
        while data := await reader.read(1024):
            buf += data
            while b"\r" in buf:
                raw, buf = buf.split(b"\r", 1)
                cmd = raw.decode(errors="replace").strip()
                if not cmd:
                    continue
                reply, updates = handle(cmd)
                if not cmd.startswith((".I", ".#", ".R")):
                    print(f"{peer[1]} RX {cmd!r} -> {reply}")
                writer.write((reply + "\r").encode())
                for u in updates:
                    broadcast(u)
            await writer.drain()
    finally:
        clients.discard(writer)
        print("disconnect", peer)

async def main():
    srv = await asyncio.start_server(client, "0.0.0.0", args.port)
    print(f"Quartz simulator {args.size}x{args.size} levels={args.levels} on :{args.port}")
    async with srv:
        await srv.serve_forever()

asyncio.run(main())
