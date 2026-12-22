# Portable copies

A portable copy is local-mcp in one folder: the program and its project (profiles, API
sources, scripts, saved workspaces, files, the Python runtime) side by side. Nothing is
installed. You can keep the folder anywhere you can write, move it, keep several of them
for separate projects, and hand a copy to someone else as a zip.

Use one when:

- you want to give someone a ready project;
- you use the same project on several computers;
- you may not install anything on a computer;
- you want separate projects on one computer.

The installed app (`LocalMcp-win-Setup.exe`) is still the simplest choice for one person
on one computer: it updates itself and starts with Windows if you ask it to. A portable
copy does neither.

This page describes portable copies from v0.10.0. For older ones, see "Portable copies
from v0.9.0 and before" below.

## Getting one

1. Download `LocalMcp-win-Portable.zip` from the
   [latest release](https://github.com/wex/local-mcp/releases/latest). It is about
   100 MB, and about 225 MB unpacked.
2. Unpack it into a folder of your own, for example `C:\Work\sales-project`. Unpack the
   whole zip: do not start the program from inside the zip in Explorer.
3. Run `local-mcp.exe` in that folder. SmartScreen may warn the first time; see "Known
   limits".

It needs Windows 10 or 11, x64. It needs no administrator rights and no .NET install.

**The folder must be writable and your own.** The app keeps everything in the folder, so
it cannot run from a read-only folder or from a folder under Program Files. It also
refuses to run from a temporary folder, which is where some archive programs unpack a zip
when you start the program from inside it: Windows empties such folders later. Either
way it says so and exits.

The first start of a freshly unpacked copy opens an empty project. Its name is the
folder's name until you rename it on the About page. The window title, the tray icon's tooltip and the
About page show the name and say that the copy is portable.

You can also make a portable copy from an installed app, with your data in it: see
"Sharing a copy" below.

## The folder

```
<your folder>\
  local-mcp.exe      start this
  Update.exe         needed by local-mcp.exe; a portable copy never updates with it
  .portable          an empty marker file
  current\           the program
  project\           your project
    project.json     the project's id and name; this file makes the copy portable
    settings\        profiles, API sources, scripts, shared folders, other settings
    workspaces-saved\  saved workspaces
    workspaces\      session workspaces (temporary)
    files\           the project's own files (see "The project's files")
    python\          the Python runtime, if you installed it
    activity.db, logs\   the activity log and the app's own log
    machine\<id>\    what belongs to one Windows account on one computer
    project.lock     held open while the app runs
```

Keep the top-level files and `current\` together: `local-mcp.exe` does not start without
`Update.exe`. Do not edit files under `project\` by hand, except to put your own files in
`project\files\`.

The app writes nothing outside the folder, with two exceptions:

- a client's configuration file, when you click to write it on the Clients page;
- a short log that `local-mcp.exe` and `Update.exe` write (see "Known limits").

"Start with Windows" is not offered in a portable copy: the folder may move, and the
setting would leave an entry in the registry.

## What travels with the folder and what does not

Everything in the folder travels when you move or copy it. But the part under
`project\machine\<id>\` belongs to one Windows account on one computer and is of no use
anywhere else. `<id>` is made from the account and the computer's name.

| Travels and works elsewhere | Bound to one account on one computer |
| --- | --- |
| Database profiles and API sources (without their secrets) | Passwords, API keys and other secrets |
| Saved scripts and their settings | Tokens for local HTTP clients, and the HTTP switch and port |
| Saved workspaces | Remote access: its switch, remote tokens, OAuth clients and grants |
| Shared folders and files under `project\files\` | Tunnel settings and the tunnel's own secrets |
| Workspace and Python settings, and the Python runtime | Policies and lockout settings for cloud clients |
| The activity log | |

What this means in practice:

- **Secrets are typed again.** Secrets are encrypted with Windows DPAPI for your account,
  as in the installed app. On another computer, or for another Windows account, they
  cannot be opened, and the app asks for each password and key again. The first-use
  summary says how many.
- **Remote access is off elsewhere.** On a new computer there is no token, no OAuth
  grant and no tunnel. Set them up again on the Clients page if you need them there.
- **Back on the first computer, everything is as it was.** Each computer and account has
  its own `machine\<id>\` folder, and the folders do not disturb each other. Renaming a
  computer counts as a new computer.

Paths outside the folder do not travel either: see "The project's files".

## The project's files

`project\files\` is the place for data that should move with the project: SQLite
databases, CSV, Excel and Parquet files, exports.

- **Shared folders.** You can share `project\files\` or a folder inside it with agents,
  read-only or read-write, like any other folder. It is stored as a path relative to
  the project folder (`files`, `files\reports`), so it still works after the folder
  moves. The rest of `project\` and the program folder (`current\`) cannot be shared.
- **SQLite profiles.** A SQLite profile can name a database under `project\files\` by a
  path relative to the project folder, for example `files\data\sales.db`. A relative
  path that leaves `project\files\` is refused.
- **Absolute paths** (`D:\Data\sales.db`, a shared folder somewhere else on the disk)
  work as before, on the computer they belong to. On another computer they are taken
  out of use at first use (next section), because the same path there may be something
  else.

## First use on a computer

When a project that already has something in it is opened for the first time by a
Windows account on a computer, the app shows a summary before any agent can connect. It
cannot tell your own folder on your second computer from a folder someone sent you, so it
always asks. A new, empty project has nothing to ask about.

The summary shows:

- the project's name and what it holds: profiles, APIs, JavaScript and Python scripts,
  saved workspaces and shared folders;
- a warning listing whatever acts without asking you: profiles and APIs whose write mode
  is "allow", scripts marked to run or write without asking, and Python being on;
- how many profiles and APIs need their password or key typed again.

Then you choose:

- **Use as is** keeps the project as it is. Choose it for your own project, or one from
  someone you trust after reading the warning.
- **Review first** leaves the project as a `.lmcp` package import would: profiles and
  APIs are disabled for agents and their write mode is "never", scripts are disabled and
  marked for review, their pre-approvals are cleared, Python is off, and saved
  workspaces are marked as being of unknown origin. You then enable things one by one
  after looking at them.

Whichever you choose:

- shared folders outside `project\files\` are removed and listed;
- SQLite profiles whose database is outside `project\files\` are disabled for agents
  and listed.

Closing the summary exits the app and changes nothing.

The choice changes the project itself, not only this computer. If you choose "Review
first" on your second computer, your first computer finds the profiles disabled too. The
same goes for the absolute paths: back on the computer where they are right, add the
shared folders again and enable the SQLite profiles. A project that moves between computers is easier to live
with when its data is under `project\files\`.

## Sharing a copy

To give a project to someone else, use **Create a portable copy** on the Sharing page.
It is there in the installed app and in a portable copy. It writes a zip with the program
and a new project, and the receiver unpacks it and runs `local-mcp.exe`.

You tick what goes in:

- profiles, and whether their user names go along;
- APIs, with their default headers unless you untick them;
- scripts;
- saved workspaces;
- shared folders: each ticked folder's content is copied to `project\files\<name>\` and
  shared there under the same name and access. A SQLite profile whose database is inside
  a copied folder is changed to the relative path. Shared folders you do not tick are
  left out;
- the Python runtime and, separately, the packages it has downloaded.

The dialog shows the size before it writes the file.

You also choose the state the copy starts in:

- **Ready to use**: the project as it is now, with its enabled profiles, write modes,
  script approvals and Python setting.
- **Needs review**: everything waits for review, as after a `.lmcp` import.

The receiver sees the first-use summary in both cases and can still choose "Review
first".

Never in a copy:

- passwords, API keys and other secrets;
- tokens, OAuth clients and grants, remote access and tunnel settings, client policies
  (all of `machine\`);
- the activity log and session workspaces.

The receiver types the secrets they need themselves. Links and junctions inside a shared
folder are not followed and not copied.

**The data leaves your computer with the file.** Saved workspaces, the files in the
ticked folders and SQLite databases inside them are in the zip as they are.

**The copy holds the program itself.** The first-use summary protects the receiver from
a project's settings, not from a changed program. If you receive a copy from someone you
do not fully trust, do not run it: take local-mcp from
[GitHub](https://github.com/wex/local-mcp/releases/latest) yourself and ask the sender
for a `.lmcp` package instead (Sharing page, export). A package holds no program, and
everything in it arrives disabled.

**Your own project on another computer** needs none of this. Exit the app, then copy or
zip the whole folder. Do this only for yourself: the whole folder includes the activity
log and your `machine\` folders. The secrets in them cannot be opened anywhere else, but
they have no place on someone else's computer.

## One copy at a time, and clients

- **One copy runs at a time** for one Windows user, installed or portable. Starting a
  second copy does not open it: the app says which project is already running and from
  which folder. Exit that one first.
- **Clients reach whichever copy is running.** A client (Claude Code, Claude Desktop,
  GitHub Copilot) starts `local-mcp-bridge.exe`, and the bridge connects to the copy that
  is running, whichever folder that is. So you switch projects by exiting one copy and
  starting another, without touching the client. If no copy is running, the bridge starts
  the copy in its own folder.
- **Write the client's configuration again after the folder moves.** The configuration
  names the bridge by its full path (`<your folder>\current\local-mcp-bridge.exe`). The
  Clients page notices when a client points at a bridge in another folder, or at one that
  no longer exists, and offers to write the configuration again.
- **A folder on a network share** can be open on one computer at a time. A second
  computer is refused and told which computer and user has it open.

## Updating

A portable copy never checks for updates and never downloads one. The About page says
so. To update by hand:

1. Download the newer `LocalMcp-win-Portable.zip` and unpack it into a new folder. To
   check the download's signature, see
   [release.md](release.md#trusting-the-certificate).
2. Exit the app.
3. Delete the new folder's `project\` (it holds only an empty `project.json`) and move
   your `project\` from the old folder into the new one.
4. Run `local-mcp.exe` in the new folder.
5. If the folder's path changed, write the clients' configurations again on the Clients
   page. To avoid that, delete the old folder and give the new one the old one's name
   and place.

Nothing is typed again: `project\machine\` moves along with the project, and you are
still the same account on the same computer.

Do not go back to an older version with the same project. The app warns before it opens
a project that a newer version has opened, and refuses a project whose format is newer
than it knows.

## Python

Python is optional and off by default, as in the installed app. When you install it on
the Scripts page, the app downloads uv and CPython into `project\python\` (about 100 MB).

- **It travels.** uv, CPython and the downloaded packages keep working after the folder
  is renamed, moved to another drive or zipped and unpacked. In a new place or on
  another computer the app checks uv's signature again before anything runs. A move to a
  second computer has not been checked by hand yet.
- **Packages can travel too.** The packages your scripts have used are in
  `project\python\cache\`, and they are not downloaded again after a move. A script
  that needs a package that is not there downloads it from PyPI, as usual.
- **Without a network.** When Windows reports no network connection at all, a script
  whose packages are all in the cache runs. On a network that cannot reach PyPI (a
  firewall, for example) such a script fails after a few seconds once the cached package
  lists are more than ten minutes old. Scripts without packages always run.
- **The sender's folder path travels with Python.** The copied runtime and packages
  contain the full path of the folder they were installed in, which usually includes
  the sender's Windows user name.
- **In a shared copy** you choose: the runtime (about 40 MB in the zip), and separately
  the downloaded packages. Without the runtime, the receiver installs Python from the
  Scripts page if they want it.
- **For the receiver.** Python runs without a sandbox, as the Windows user. The
  first-use summary warns when Python is on, and "Review first" turns it off and marks
  every script for review.

## Portable copies from v0.9.0 and before

The portable zip of v0.9.0 and earlier only skipped the installer. Such a copy has no
`project\` folder. It keeps its data where the installed app does (`%AppData%\local-mcp`
and `%LocalAppData%\local-mcp`), shares that data with an installed copy on the same
account, and updates itself. It goes on working that way, also after it has updated
itself to a newer version: an update never adds `project\`.

To move its data into a portable project:

1. Let the old copy update itself to v0.10.0 or newer (About page).
2. Use "Create a portable copy" on the Sharing page, tick everything you want to keep and
   choose "Ready to use".
3. Unpack the zip it wrote into a new folder and run `local-mcp.exe` there.
4. Type the passwords and keys again, and set up local HTTP tokens and remote access
   again if you used them. Write the clients' configurations again on the Clients page.

The same steps turn an installed app's data into a portable project.

Do not unpack a new `LocalMcp-win-Portable.zip` over an old copy's folder. The zip
brings `project\project.json`, which makes the copy start as a new, empty portable
project. Your data in `%AppData%` is not lost, but the copy no longer shows it. If that
happened and the new project is still empty, exit the app and delete the `project\`
folder to get the old behaviour back.

## Known limits

- **SmartScreen** may warn when you start `local-mcp.exe` from a downloaded zip, as it
  does for the installer: choose "More info", then "Run anyway". Releases are signed with
  a self-signed certificate; see [release.md](release.md#trusting-the-certificate).
- **AppLocker and WDAC.** A computer that blocks unsigned or self-signed programs blocks a
  portable copy too. Being portable does not get around that.
- **OneDrive, Dropbox and other sync tools.** A sync tool may change or lock files while
  the app has them open, and the workspace database does not survive that well. Keep the
  folder outside synced folders, or pause syncing while the app runs.
- **USB sticks** work but are slow, most of all for session workspaces and Python
  packages. FAT32 and exFAT sticks have not been tried; on them uv copies package files
  instead of linking them, which is slower and takes more space.
- **A log outside the folder.** `local-mcp.exe` starts the program through `Update.exe`,
  which writes a few lines per start to `%LocalAppData%\velopack\velopack_LocalMcp.log`.
  Nothing else is written there. Starting `current\LocalMcp.exe` directly writes no log.
- **A network share** cannot be opened from two computers at once.
- **Two copies** cannot run at once for one Windows user.
