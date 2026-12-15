#!/usr/bin/env python3
"""File transfer helper for the MuseHands v2 scoped file channel.
Usage:
  fsx.py <host> roots
  fsx.py <host> ls    <remote-dir>
  fsx.py <host> stat  <remote-path>
  fsx.py <host> get   <remote-path> <local-path>
  fsx.py <host> put   <local-path>  <remote-path>
  fsx.py <host> mkdir <remote-path>
  fsx.py <host> move  <remote-from> <remote-to>
Remote paths must live under the agent's file_roots (Desktop/Downloads/Documents by default).
"""
import base64
import json
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from client import Conn  # noqa: E402

CHUNK = 262144


def main():
    host, op = sys.argv[1], sys.argv[2]
    c = Conn(host)
    if op == "roots":
        print(json.dumps(c.cmd("fs_roots"), ensure_ascii=False))
    elif op == "ls":
        print(json.dumps(c.cmd("fs_list", path=sys.argv[3]), ensure_ascii=False))
    elif op == "stat":
        print(json.dumps(c.cmd("fs_stat", path=sys.argv[3]), ensure_ascii=False))
    elif op == "mkdir":
        print(json.dumps(c.cmd("fs_mkdir", path=sys.argv[3]), ensure_ascii=False))
    elif op == "move":
        print(json.dumps(c.cmd("fs_move", **{"from": sys.argv[3], "to": sys.argv[4]}), ensure_ascii=False))
    elif op == "get":
        remote, local = sys.argv[3], sys.argv[4]
        offset, total = 0, None
        with open(local, "wb") as f:
            while True:
                res = c.cmd("fs_read", path=remote, offset=offset, length=CHUNK)
                if not res.get("ok"):
                    print(json.dumps(res, ensure_ascii=False))
                    sys.exit(1)
                data = base64.b64decode(res["base64"])
                f.write(data)
                offset += len(data)
                total = res["size"]
                if res.get("eof") or len(data) == 0:
                    break
        print(json.dumps({"ok": True, "saved": local, "bytes": total}, ensure_ascii=False))
    elif op == "put":
        local, remote = sys.argv[3], sys.argv[4]
        sent, first, res = 0, True, {}
        with open(local, "rb") as f:
            while True:
                chunk = f.read(CHUNK)
                if not chunk and not first:
                    break
                res = c.cmd("fs_write", path=remote,
                            base64=base64.b64encode(chunk).decode(), append=not first)
                if not res.get("ok"):
                    print(json.dumps(res, ensure_ascii=False))
                    sys.exit(1)
                sent += len(chunk)
                first = False
                if len(chunk) < CHUNK:
                    break
        print(json.dumps({"ok": True, "sent": sent, "remote_size": res.get("size")}, ensure_ascii=False))
    else:
        print("unknown op:", op)
        sys.exit(2)


if __name__ == "__main__":
    main()
