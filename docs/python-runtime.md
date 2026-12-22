# The Python runtime

How local-mcp gets and runs Python, how to move its pinned versions, and what to do when
it does not work. What Python may do and how agents use it is in SPEC 9.3; the plan and
its decisions are in PLAN 7h, 7i and 7j (portable projects). The code is in `src/LocalMcp.Scripting/Python/`
(runtime) and `src/LocalMcp.Core/Python/` (pins, uv download, settings, PEP 723).

## How it works

Nothing is installed for the user. When Python is installed (the Scripts page's Install
button), the app downloads uv from its GitHub release, checks the zip's SHA-256 and
`uv.exe`'s Authenticode signer against `PythonPins`, and lets uv install the pinned CPython.
Everything lives in the app's data folder (`AppPaths.DataDirectory`: `%LocalAppData%\local-mcp`,
or `project\` in a portable copy), under `python\`:

| Folder or file | What |
| --- | --- |
| `uv\uv.exe` | The pinned uv |
| `uv-new\` | Only during an update: the new uv, until it has installed the new CPython |
| `cpython\` | uv's managed CPython installs (`UV_PYTHON_INSTALL_DIR`), such as `cpython-3.14.10-windows-x86_64-none`; no links (see "A moved folder") |
| `cache\` | uv's package cache (`UV_CACHE_DIR`); also each run's environment, deleted after the run |
| `install.json` | The installed uv and CPython versions, and where the install was last used: the full path of `python\` (`folder`) and the id of the Windows account and computer (`machine`, `MachineIdentity`) |
| `runs\<id>\` | One folder per run (the script `main-<id>.py`, also the run's TEMP), deleted afterwards |
| `tmp\` | TEMP for uv's own commands |
| `tools\`, `bin\` | Set so uv never uses the user's own folders; stay empty |

uv runs with an environment built from scratch (`PythonEnvironment`): its folders above,
`UV_NO_CONFIG` (no user or system `uv.toml`), `UV_PYTHON_DOWNLOADS=never` except while
installing, PyPI as the only index, `UV_SYSTEM_CERTS` (the Windows certificate store), and
the system proxy as `HTTPS_PROXY`/`HTTP_PROXY`. Commands:

| When | Command |
| --- | --- |
| Install | `uv python install --no-config --no-bin --no-registry <PythonVersion>` (no shim in `~\.local\bin`, no `HKCU\Software\Python` key) |
| Run | `uv run --no-project --no-config --no-sources --managed-python --python <PythonVersion> --script main-<id>.py`, in a job object (memory cap, 32 processes, no UI) at Medium integrity |
| After an update | `uv python uninstall --no-config <old version>` |
| Clear the cache | `uv cache clean --no-config` |

**Time cap.** A run's time cap (60 s by default, up to 30 minutes) is wall-clock time
from the start of uv minus the time the script's host calls spent waiting for the user to
answer an approval prompt (`IScriptHost.ApprovalWait`, including a wait in progress).
Installing packages and database, API and workspace calls count. The timer does not fire
once: it wakes when the cap could first be reached, looks at the waits again and sleeps
again if they moved it (`RunTimeCap`). Whatever the waits, a run ends after its cap plus
10 minutes of wall-clock time. `TIMEOUT` says which limit ended the run and how much was
script time and how much approval waiting.

## A moved folder

A portable project's folder (PLAN 7j) is renamed, moved to another drive or computer,
zipped and handed on, and `python\` goes with it. uv 0.13.14 and CPython 3.14.10 work from
the new place, with the packages already in the cache. Two things need the runtime's
help, and it gives it in an installed copy too:

- **No link is left under `cpython\`.** `uv python install` leaves a junction
  `cpython-3.14-windows-x86_64-none` whose target is the absolute path of the patch
  version's folder (it makes it again even when the version is already installed). After a
  move it points nowhere, and copying or zipping the folder then fails on it. Runs name the
  full version (`--python 3.14.10`) and do not use it, and a run does not make it again. The
  runtime removes every junction and symbolic link directly under `cpython\` after every
  install and update, successful or not, and whenever it checks an install (at start and
  before an install), so installs made by older versions are cleaned too. Only the link
  itself is deleted, never its target, and nothing that is not a link.
- **A new place is noticed.** At each check the runtime compares `folder` and `machine` in
  `install.json` with where it is now. When either differs:
  1. `cache\environments-v2` is deleted without following links. uv names a script's
     environment from the script's path, so the old ones could never be used again. The
     packages themselves (`archive-v0`, `wheels-v8`) stay.
  2. `uv.exe` must pass the Authenticode check of the download again (a valid signature by
     `UvSigner`, `IUvDownloader.CheckSigner`). The pinned SHA-256 is the zip's, so it cannot
     be compared with `uv.exe`.
  3. If it passes, the new place is written to `install.json` and nothing else changes.
     If it fails, the state is **Failed** with the reason, no script runs, and that `uv.exe`
     is not started for anything (clearing the cache deletes the folder instead). Repair,
     or installing again, downloads uv again; the place is recorded only then, so the check
     is repeated at every start until it is fixed.

  An `install.json` without `folder` and `machine` (every install made before v0.10.0, and
  one with no `install.json` at all) counts as "this place": the fields are added and
  nobody is asked to install again. When the uv in a moved folder is not the pinned
  version, the signer check is skipped (the pinned signer belongs to the pinned version):
  the state is **Update needed** as usual, that uv is never started, and the update
  replaces it with a checked download.

What stays behind after a move and does no harm: `.pyc` files and `cache\interpreter-v6`
name the old path. Runs work all the same (`RealPythonMovedTests`).

The signer check runs once per move, when the runtime is first used, and includes
Windows' revocation check, so the first start in a new place can take a moment longer.

## The pins

`src/LocalMcp.Core/Python/PythonPins.cs` is the only place the versions are written:

| Constant | What |
| --- | --- |
| `UvVersion` | uv's release (a GitHub tag of `astral-sh/uv`) |
| `UvSha256` | SHA-256 of `uv-x86_64-pc-windows-msvc.zip` of that release |
| `UvAssetBytes` | Its size; a download growing beyond it is stopped |
| `UvSigner` | The subject common name of `uv.exe`'s Authenticode signer; the chain must be valid too |
| `PythonVersion` | The full CPython version (`3.14.10`), one the pinned uv can install |

At startup the app compares `install.json` and the `cpython\` folders with the pins. When
they differ, the state is **UpdateNeeded**: runs are refused with `USAGE` (the agent is told
the user can install the update in the app), and the Python section shows the installed
and the new versions. An install made before `install.json` existed (v0.8.0) counts as uv
0.13.14, the only uv pinned then; a damaged `install.json` counts as "needs an update".

### Moving the uv pin

1. Run the script, with a version or `latest`:

   ```
   ./build/update-uv-pin.ps1 -Version 0.13.15
   ```

   It downloads the zip and its `.sha256` into a temporary folder, checks the hash, extracts
   `uv.exe`, checks that its signature is valid and prints the signer, lists the newest
   CPython of the series this uv can install (offline, from uv's built-in list), prints the
   lines for `PythonPins` next to the current values, and deletes the folder. It never edits
   a file. It runs on Windows PowerShell 5.1 and PowerShell 7; `latest` uses `gh` when it is
   installed, else the GitHub API without a token.
2. Read uv's release notes between the two versions: changes to `uv run --script`, `uv python
   install`, the cache layout (`archive-v0`, `environments-v2`, which the runtime reads) or
   the environment variables above.
3. If the script warns that the signer changed, find out why before going on (uv's
   announcement, the certificate's subject and issuer). `UvSigner` changes only with a
   confirmed reason.
4. Paste the values into `PythonPins`. If you keep the CPython pin, check that the new uv
   can still install it (`uv python list <PythonVersion> --only-downloads`).
5. Run the real tests (they download uv and CPython into a temporary folder, about 100 MB):

   ```
   $env:LOCALMCP_PYTHON_TESTS = '1'
   $env:LOCALMCP_PYTHON_TESTS_LOG = "$env:TEMP\python-tests.log"   # optional: timings
   dotnet test --project tests/LocalMcp.Scripting.Tests -- --filter-class LocalMcp.Scripting.Tests.Python.RealPythonTests
   ```

   `An_update_replaces_uv_and_removes_the_older_Python` runs a real update (a new uv over an
   older install, then `uv python uninstall`). `RealPythonMovedTests` (add a second
   `--filter-class`) makes an install of its own, runs a script with a pure-Python package
   and one with a compiled module, moves the data folder, and runs it again behind a proxy
   that refuses every connection (the packages come from the cache that moved; the index
   pages are still fresh, see "Without a network"); it fails if a link is left under
   `cpython\`. Run it after
   every pin move: it is what tells whether a newer uv has come to need the junction the
   runtime removes, or names more things by absolute path.
6. Write a release note: "Python: uv X.Y.Z (and CPython A.B.C). Python shows 'Update needed'
   after the update; install it on the Scripts page." Users have to press Install once.

### Moving the CPython pin

1. The pin must be a version the pinned uv knows. The pin script prints the newest of the
   series (`-PythonSeries 3.14`); to see them all, use the new uv with
   `uv python list 3.14 --only-downloads --all-versions`.
2. A new series (3.15) is a bigger step: check that the device libraries users need have
   wheels for it (pyserial, bleak, pymodbus, asyncua, paho-mqtt, hidapi), and that the
   `localmcp` module still works (`tests/LocalMcp.Server.Tests/Tools/Python/`, opt-in with
   the same variable).
3. Set `PythonVersion`, run the real tests, write the release note as above.

Moving either pin moves the version in the approval prompt and in "Allow for this session"
(its hash covers the Python version), so scripts allowed for a session are asked again
after the update.

## What users see

- **Not installed**: Install downloads uv (16 MB) and CPython (about 60 MB installed); a few
  seconds on a fast connection.
- **Update needed**: after an app update that moved a pin. Install (the same button)
  downloads the new uv into `uv-new\`, lets it install the new CPython next to the old one,
  then replaces `uv\uv.exe`, writes `install.json` and removes the old CPython (with
  `uv python uninstall`, or by deleting its folder when uv cannot). The package cache stays,
  so packages are not downloaded again unless the new CPython needs other wheels.
- **Failed**: the reason, and after a failed update also whether the old install is still
  intact. A failure before the new uv is moved into place (a download, the hash or the
  signature, `uv python install`) leaves the old uv and CPython as they were; installing
  again later is safe. If the old install is no longer complete, Repair installs
  everything again.

## Troubleshooting

- **Behind a proxy.** The app reads the user's proxy settings (Internet Options; a PAC
  script is resolved for `https://pypi.org/`) and passes the proxy to uv as
  `HTTPS_PROXY`/`HTTP_PROXY`; the uv download itself uses the same settings. A proxy that
  asks for a password shows up as a 407 in the reason: uv gets no credentials from the app.
- **Certificates.** uv uses the Windows certificate store (`UV_SYSTEM_CERTS`), so a
  company's TLS inspection works when its root certificate is in the store, as for the
  browser. "invalid peer certificate" in the reason means it is not.
- **Hash or signature failures.** "does not match the SHA-256" means the download was
  changed on the way (a proxy rewriting it) or the pin is wrong; the file is deleted. A
  signature failure can also be a revocation check that cannot reach the certificate
  authority (an offline machine).
- **"Python was last used in another folder, on another computer or by another Windows
  account, and its uv did not pass the signature check here."** The folder moved (see "A
  moved folder") and `uv.exe` is not the signed file any more, or its signature could not
  be checked on this computer. Repair downloads uv and CPython again (the package cache
  stays); it needs the network.
- **Without a network.** A script without packages runs. A script with packages runs when
  every package is in the cache and Windows reports no network at all (no connected
  adapter): the runtime then sets `UV_OFFLINE=1` for the run, and uv 0.13.14 builds the
  environment from the cache (checked by hand, also after a move). A package that is not in
  the cache fails at once. With a network that cannot reach PyPI (a firewall, a virtual
  adapter that is always up) `UV_OFFLINE` is not set: uv asks PyPI again once its copies of
  the index pages are over 10 minutes old, and the run fails after about 12 seconds of
  retries ("Failed to fetch: https://pypi.org/simple/..."), even with everything cached.
- **A slow first run.** A virus scanner may check every file of a new CPython or package on
  its first use; later runs are fast (0.2-0.4 s with packages cached).
- **Clearing the cache** (Scripts page) runs `uv cache clean`; the next run of each package
  set downloads it again. It is refused while a script runs.
- **Repair** deletes `uv\`, `uv-new\`, `cpython\` and `install.json` (not the cache) and
  installs everything again. Use it when uv or CPython was damaged or deleted by hand.
- **Leftovers.** Run folders and run environments left by a crash are deleted at the next
  start, and so is an unfinished update's `uv-new\`. Nothing is written outside the data
  folder: no shims in `~\.local\bin`, no `HKCU\Software\Python\Astral` key (the opt-in tests
  check both).
- **The app's log** has uv's last lines when an install, an uninstall or a cache clean fails.
