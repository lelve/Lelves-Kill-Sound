# Lelve — Kill Sounds

Lelve is a Windows tray application that plays sounds on Rainbow Six Siege kill events. It reads the game's
Game Events Provider (GEP) feed: when Overwolf has already injected GEP it attaches as a pipe client, and
otherwise it starts the embedded, signed `gep_rainbowsixsiege.dll` inside `RainbowSix.exe` itself via the
Windows hook path, keeps it alive with a detached `--hook-keeper` process, and consumes the resulting
`\\.\pipe\ow_pipeline_server_<pid>` stream.

## License

Copyright (C) 2026 the Lelve authors.

This project is free software: you can redistribute it and/or modify it under the terms of the
**GNU Affero General Public License, version 3 or (at your option) any later version**
(`AGPL-3.0-or-later`). See [`LICENSE`](LICENSE) for the full license text.

This program is distributed in the hope that it will be useful, but WITHOUT ANY WARRANTY; without even the
implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.

## Third-party components (not covered by the AGPL)

The following files under `libs/` are unmodified binaries produced by Overwolf Ltd, included only as runtime
dependencies required for the application to talk to the game's events provider. They are not authored by
this project and are **not** licensed under AGPL-3.0:

- `libs/gep_rainbowsixsiege.dll` — Overwolf GEP plugin for Rainbow Six Siege
- `libs/libowgameevents.dll` — Overwolf Game Events SDK (producer)
- `libs/OWGameEventsConsumer.dll` — Overwolf Game Events SDK (consumer)

Their use remains subject to Overwolf's own terms. `libs/Lelve.cer` and `signing/Lelve.cer` are this
project's self-signed code-signing certificate; `signing/sign.ps1` signs the built executable during
publish if the matching private key exists in the builder's `Cert:\CurrentUser\My` store (otherwise the
build completes with an unsigned executable, which GEP's pipe verifier will reject).

## Build

Requires the .NET 10 SDK on Windows x64.

```
dotnet publish Lelve.csproj -c Release
```

Output is written to `build/Lelve.exe` (self-contained single-file executable). The three Overwolf DLLs and
the public certificate are embedded as resources and extracted to `%LOCALAPPDATA%\Lelve\gep` on first run,
so the built executable is portable and does not require an Overwolf installation, Python, or OBS.

Runtime files next to the executable: `Lelve.ini` (sound settings) and `Lelve.log` (diagnostics).

## Notes

- AGPL-3.0 interactive-UI notice: distributions of the built application should expose an appropriate
  legal notice (copyright, no warranty, license terms) to users of the interface, per AGPL-3.0 section 5(d).
- The code contains no comments by project convention.
- Target game: `RainbowSix.exe` with the embedded `gep_rainbowsixsiege.dll`. Other GEP-supported games
  would need their `gep_<game>.dll` embedded/extracted and `GepInjector` started with that process name.
