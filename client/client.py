#!/usr/bin/env python3
"""Client for the MuseHands agent, reached over a Tailscale network.

Usage: client.py <host-ip> <cmd> [json-args]
Reads token/port from agent.json next to this script
(copy agent.json.example to agent.json and set the same token as the agent side).

If this machine is on the same Tailscale network as the agent, the connection
is a direct TCP connection. If your setup needs an HTTP CONNECT proxy, set
MUSEHANDS_PROXY=http://user:pass@host:port in the environment.
"""
import base64
import json
import os
import socket
import sys
import urllib.parse

HERE = os.path.dirname(os.path.abspath(__file__))
CFG = json.load(open(os.path.join(HERE, "agent.json")))
TOKEN = CFG["token"]
PORT = CFG.get("port", 47931)


def connect(host, port):
    proxy = os.environ.get("MUSEHANDS_PROXY")
    if not proxy:
        return socket.create_connection((host, port), timeout=30), b""
    u = urllib.parse.urlparse(proxy)
    auth = base64.b64encode(
        f"{urllib.parse.unquote(u.username or '')}:{urllib.parse.unquote(u.password or '')}".encode()
    ).decode()
    s = socket.create_connection((u.hostname, u.port or 3128), timeout=30)
    s.sendall(
        f"CONNECT {host}:{port} HTTP/1.1\r\nHost: {host}:{port}\r\nProxy-Authorization: Basic {auth}\r\n\r\n".encode()
    )
    buf = b""
    while b"\r\n\r\n" not in buf:
        chunk = s.recv(4096)
        if not chunk:
            raise RuntimeError("proxy closed during CONNECT")
        buf += chunk
    if b" 200 " not in buf.split(b"\r\n")[0]:
        raise RuntimeError("CONNECT failed: " + buf[:200].decode(errors="replace"))
    rest = buf.split(b"\r\n\r\n", 1)[1]
    return s, rest


class Conn:
    def __init__(self, host):
        self.s, self.buf = connect(host, PORT)

    def cmd(self, cmd, **kw):
        req = {"token": TOKEN, "cmd": cmd}
        req.update(kw)
        self.s.sendall((json.dumps(req) + "\n").encode())
        while b"\n" not in self.buf:
            chunk = self.s.recv(65536)
            if not chunk:
                raise RuntimeError("agent closed connection")
            self.buf += chunk
        line, self.buf = self.buf.split(b"\n", 1)
        return json.loads(line.decode())


def main():
    host, cmd = sys.argv[1], sys.argv[2]
    args = json.loads(sys.argv[3]) if len(sys.argv) > 3 else {}
    c = Conn(host)
    res = c.cmd(cmd, **args)
    if isinstance(res, dict) and res.get("base64"):
        raw = base64.b64decode(res.pop("base64"))
        os.makedirs(os.path.join(HERE, "shots"), exist_ok=True)
        path = os.path.join(HERE, "shots", f"shot-{os.getpid()}.jpg")
        with open(path, "wb") as f:
            f.write(raw)
        res["saved_to"] = path
        res["bytes"] = len(raw)
    print(json.dumps(res, ensure_ascii=False, indent=1)[:6000])


if __name__ == "__main__":
    main()
