# MuseHands

**Give your AI assistant hands on your own Windows PC — under your control.**

MuseHands is a tiny, single-file Windows agent that lets an AI assistant (it was
built for [Muse](https://muse.ai)) operate your desktop over a
[Tailscale](https://tailscale.com) private network: read UI controls, click,
type, take screenshots, drive the Windows file-open dialog, and — since v2 —
transfer files through a tightly scoped file channel.

Official computer-use tooling for AI assistants is Mac-only. MuseHands is the
Windows answer, written because the person who needed it wanted *their own*
assistant — the one that knows them and their work — at the keyboard, not a
stranger model running locally.

中文说明在下方。

---

## What it can do

| Area | Commands |
| --- | --- |
| Inspect | list windows, read the UI Automation control tree of any window |
| Act | invoke / set value / click by control index, click by coordinates, type Unicode text, send key combos, activate a window |
| See | full-screen screenshot (JPEG) |
| Launch | allow-listed programs only (`notepad.exe`, `explorer.exe`, `mspaint.exe`, `calc.exe` by default) |
| File dialog | one-shot: find the Windows file-open dialog, fill in a full path, confirm — the step that defeats most browser automation |
| Files (v2) | list / stat / read / write / mkdir / move, chunked base64 transfer, **only inside folders you allow** |

There is deliberately **no shell / command execution** and **no delete command**.

## Security model

Remote control is dangerous, so the guardrails come first:

- **Private network only.** The agent accepts connections solely from the
  Tailscale CGNAT range (`100.64.0.0/10`). Nothing is exposed to the public
  internet; no ports are opened on your router.
- **Shared token on every command**, compared in constant time. The token lives
  in `agent.json` next to the executable — it is never committed to this repo
  (`.gitignore` covers it, and only `agent.json.example` ships).
- **Kill switch.** `Ctrl+Alt+Shift+Backspace` stops the agent instantly. Typing
  `q` in its console, or closing the window, works too. It also **auto-stops
  after 3 hours**.
- **Scoped file channel.** File commands only work inside `file_roots`
  (default: Desktop, Downloads, Documents). Credential locations (`.ssh`,
  `.aws`, `.gnupg`, …) and `agent.json` itself are hard-denied even if a root
  would include them.
- **Everything is logged** to the console and `hands.log`.
- **You can revoke access at any time** by removing the controlling device
  from your Tailscale admin console.

See [SECURITY.md](SECURITY.md) for the threat model.

## Requirements

- Windows 10/11 PC (the agent), .NET 8 SDK only if you build from source
- [Tailscale](https://tailscale.com/download) on both the PC and the machine
  your assistant runs on, signed into the same tailnet
- Python 3 on the controlling side (for the reference client in `client/`)

## Quick start

1. **Get the agent.** Download a release build, or build it yourself (below).
2. **Configure.** Copy `agent.json.example` to `agent.json` next to
   `MuseHands.exe`, replace the token with a long random string, and adjust
   `file_roots` if you want more folders in scope.
3. **Run** `MuseHands.exe`. Note the `Local IP: 100.x.x.x` line it prints.
4. **Configure the client.** Copy the same `agent.json` next to `client.py`
   (same token — that is the point).
5. **Drive it:**

   ```bash
   python3 client/client.py 100.x.x.x ping
   python3 client/client.py 100.x.x.x windows
   python3 client/client.py 100.x.x.x screenshot
   python3 client/client.py 100.x.x.x launch '{"path": "notepad.exe"}'
   python3 client/client.py 100.x.x.x type '{"text": "hello"}'
   # file transfer (v2)
   python3 client/fsx.py 100.x.x.x roots
   python3 client/fsx.py 100.x.x.x put ./photo.png "C:\Users\you\Desktop\photo.png"
   python3 client/fsx.py 100.x.x.x get "C:\Users\you\Desktop\result.mp4" ./result.mp4
   ```

## Build from source

```bash
dotnet publish agent/MuseHands.csproj -c Release -r win-x64 --self-contained true \
  -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true \
  -p:IncludeNativeLibrariesForSelfExtract=true -o dist
```

Produces a single self-contained `MuseHands.exe` (~78 MB, no .NET install needed
on the target PC). The binary is unsigned, so Windows SmartScreen will warn on
first run — expected for a self-built tool.

## Configuration (`agent.json`)

```json
{
  "port": 47931,
  "token": "a long random string, identical on agent and client",
  "launch_allow": ["notepad.exe", "explorer.exe"],
  "file_roots": ["%DESKTOP%", "%DOWNLOADS%", "%DOCUMENTS%", "D:\\work"]
}
```

`%DESKTOP%`, `%DOWNLOADS%`, `%DOCUMENTS%` and `%USERPROFILE%` are expanded
automatically. Add any folder you want the assistant to reach; anything outside
`file_roots` is refused.

## Honest limitations

- Control-tree automation depends on apps exposing UI Automation. Canvas-style
  apps (games, some editors) expose little — there, the agent falls back to
  screenshots and coordinates.
- Screenshots over a relayed (DERP) Tailscale connection can be slow.
- It is a young, single-purpose tool built for one person's workflow, shared
  in case it helps yours. Expect rough edges; issues and PRs are welcome.

## License

MIT — see [LICENSE](LICENSE).

---

## 中文说明

MuseHands 是一个单文件 Windows 小代理：让你的 AI 助手（为
[Muse](https://muse.ai) 而做）通过 [Tailscale](https://tailscale.com)
私人内网直接操作你自己的电脑桌面——读控件、点击、打字、截图、填写 Windows
文件选择框，并可在你授权的文件夹范围内直接传文件。

**为什么做它**：主流 AI 助手的官方电脑操控只有 Mac 版，Windows 用户没份；
而本地跑一个陌生模型来操控，既烧额度、又不了解你的工作。MuseHands 的思路是
让「你自己的助手本人」来动手，同时把安全边界做死：

- 只接受 Tailscale 内网（100.64.0.0/10）连接，公网进不来，不开路由器端口
- 每条指令校验共享令牌（常量时间比对），令牌只存在你本地的 `agent.json`
- 掐断键 `Ctrl+Alt+Shift+Backspace` 立即退出；控制台输 `q` 或关窗口也行；
  运行满 3 小时自动停
- 文件通道只限 `file_roots` 列出的文件夹（默认桌面/下载/文档），
  `.ssh` 等存密钥的目录和 `agent.json` 本身硬拦
- **没有命令行执行、没有删除命令**；能启动的程序只有白名单
- 全程写日志（`hands.log`）；你随时可以在 Tailscale 控制台删掉对方设备收回权限

**用法**：把 `agent.json.example` 改名为 `agent.json` 放到 exe 旁边，换上你
自己的随机令牌；客户端一侧放同一份配置。运行 exe 后记下它打印的
`Local IP: 100.x.x.x`，即可用 `client/client.py` 和 `client/fsx.py` 驱动，
命令示例见上方英文部分。

**自己编译**：需要 .NET 8 SDK，命令见上方 “Build from source”。产物是单个
自包含 exe（约 78MB），目标电脑不用装 .NET；没有数字签名，首次运行
SmartScreen 会警告，自制工具属正常现象。
