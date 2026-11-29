# OpenFill

Windows browser automation via Model Context Protocol (MCP), using WebView2.

## Current release: 1.75

- Source: [v1.75](https://github.com/Pawel-BoOssko/OpenFill/tree/v1.75), commit `b957c39` (2026-11-28).
- MCP: 21 tools, including task submission, progress, continuation and diagnostics.
- Changes: restored Telegram owner notifications; stricter task intake and account handling; deterministic one-shot chat-send evidence and navigation waits.
- Validation: 1760 main regression tests passed on 1.74; 39 guard and 24 HTTP smoke tests passed on 1.75. The one-shot send operation was accepted on a live browser, without independently checking delivery.

## Repository map

| Path | Contents |
| --- | --- |
| `src/` | Application, core, CLI |
| `tests/` | Regression and smoke tests |
| `tools/` | Build, deployment and operational helpers |
| `docs/` | Design, implementation and historical acceptance reports |
| `procedures/` | Browser procedures |

See the [versioned README](README__v0.18__2026-10-17_1130.md) for historical design context. The version in `Directory.Build.props` and release tag is authoritative; older plans and reports describe their own historical snapshots, not the current release.

The `main` branch is an earlier independent history, retained without rewriting. Other historical branches are retained when they contain unique commits. The default development branch is the current release lineage.

Private deployment configuration, access URLs, credentials and live logs belong outside the public repository.
