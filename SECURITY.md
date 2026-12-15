# Security model & threat model

MuseHands gives an AI assistant real control over a Windows desktop. That is
powerful and dangerous in equal measure, so the design starts from
"what must never happen" and works backwards.

## What it defends against

- **The public internet.** The listener only accepts source IPs in the
  Tailscale CGNAT range (100.64.0.0/10). Reaching the agent at all requires
  already being a device on your tailnet, which itself requires your
  Tailscale account credentials.
- **Unauthenticated commands.** Every command must carry the shared token
  from `agent.json`; the comparison is constant-time. A wrong token is
  dropped without executing anything.
- **Runaway sessions.** A hardware-level kill switch
  (Ctrl+Alt+Shift+Backspace), console `q`, window close, and a hard 3-hour
  auto-stop bound every session. Every command is written to `hands.log`.
- **Scope creep on files.** File commands resolve and canonicalise paths and
  require them to live under `file_roots`. Credential stores (`.ssh`, `.aws`,
  `.gnupg`, `.azure`, `.kube`) and `agent.json` itself are denied by name,
  even if an allowed root would otherwise include them. There is no delete
  command and no shell, so the worst file operation available is
  read/write/move inside folders you chose.

## What it does not defend against

- **A malicious or compromised controller that has your token.** Anyone with
  the token and tailnet access can drive the desktop within the limits above.
  Treat the token like a password: generate a long random one, never commit
  it, rotate it by editing both `agent.json` copies and restarting the agent.
- **What the human asks the assistant to do.** MuseHands is a hand, not a
  supervisor. Review `hands.log` if you want an audit trail.
- **A compromised PC.** If the machine itself is owned, no userspace agent
  helps. The agent also runs unsigned; verify release hashes if you download
  binaries instead of building from source.

## Revoking access

Remove the controlling device from the Tailscale admin console, or simply
stop running the agent. Either one ends all control immediately.

## Reporting

Open a GitHub issue for security concerns, or contact the maintainer
privately for anything sensitive.
