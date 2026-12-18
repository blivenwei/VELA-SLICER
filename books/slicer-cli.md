# slicer-cli: command-line control of Vela Slicer.NET

`slicer-cli.exe` sits beside `Vela.Desktop.exe` in the program folder. It drives a **running** Vela Slicer.NET the way a
user would: open a project, change settings, slice, export G-code, paint a model, take pictures, and read back what the app
shows. Every command goes through the same entry points as the buttons and boxes of the window, so the app behaves exactly
as if a person had clicked.

It is meant for scripts, automated tests and AI coding assistants. Every reply is one line of JSON.

Contents:

1. [Quick start](#quick-start)
2. [How it works](#how-it-works)
3. [Recipes](#recipes)
4. [Commands handled by slicer-cli itself](#commands-handled-by-slicer-cli-itself)
5. [Command reference](#command-reference)

The examples are PowerShell. They assume the program folder is on `PATH` (or that you run them from it) and that a model
`cube.stl` is in the current folder. Every example in this document has been run as written.

## Quick start

Start a separate app instance for the script, with its own empty data folder, so your own window and settings are not
touched (the instance starts behind your other windows and never takes the focus):

```powershell
$data = "$env:TEMP\vela-script"
slicer-cli instance start --data-dir $data --idle-exit 30
```

```
{"v":1,"ok":true,"exit":0,"data":{"data_root":"C:\\Users\\me\\AppData\\Local\\Temp\\vela-script","pid":352124,"session":"b78a61fc-1272-4246-a95e-cb121f1ace93"}}
```

Open a model, slice it and export the G-code:

```powershell
$env:VELA_DATA_DIR = $data                      # every following command goes to that instance
slicer-cli project open "$PWD\cube.stl"
$op = (slicer-cli slice run | ConvertFrom-Json).data.op
slicer-cli wait --op $op --timeout 600
slicer-cli slice result --op $op
slicer-cli wait --until idle --timeout 120
slicer-cli slice export "$PWD\cube.gcode"
```

Close the instance when you are done (closing its last tab quits it):

```powershell
slicer-cli project close --discard
Remove-Item Env:VELA_DATA_DIR
```

To see every command of the running app with its arguments: `slicer-cli list`; one group: `slicer-cli list slice`; one
command: `slicer-cli slice run --help`.

## How it works

### Which app a command goes to

Each running app listens on a named pipe that only the current Windows user can open. The pipe belongs to the app's data
folder, so slicer-cli picks the app by data folder, using the same rule as the app itself:

1. `--data-dir <folder>` on the command line;
2. else the environment variable `VELA_DATA_DIR`;
3. else a `data_dir` folder beside the program (portable use), or an older `user-data` folder there;
4. else the per-user folder `%APPDATA%\Vela Slicer.NET`.

So without `--data-dir`, slicer-cli talks to the app you normally use. That instance is called the **owner's instance** in
replies and in the reference below; any instance started with `slicer-cli instance start` is an **isolated instance**.

`slicer-cli instances` lists every running app on this computer that has command-line control on: its data folder, process
id, pipe, version, executable and start time.

> Setting `VELA_DATA_DIR` in a shell also changes where `Vela.Desktop.exe` keeps its data if you start the app from that
> shell. Remove it (`Remove-Item Env:VELA_DATA_DIR`) when the script is done, or pass `--data-dir` on each command instead.

### Isolated instances for scripts

```powershell
slicer-cli instance start --data-dir <new folder> [--model <file>] [--idle-exit <minutes>]
slicer-cli instance stop --data-dir <same folder>
```

- `instance start` starts `Vela.Desktop.exe` from slicer-cli's folder on that data folder, with command-line control on,
  and replies once the app answers (`data_root`, `pid`, `session` of its first tab). The data folder is created if it does
  not exist; it starts with default settings. It refuses the default data folder (your own) and a folder another app already
  runs on.
- The instance stays behind your other windows and does not take the focus; click it to bring it to the front.
- `--model <file>` opens that file at start.
- `--idle-exit <minutes>`: an instance that receives no command for this long quits by itself (default 30; `0` = never).
  A forgotten instance does not run for ever.
- `instance stop` closes only an app that slicer-cli started on that folder, and only when it is idle and has no unsaved
  changes. A tab with unsaved changes answers `needs_answer`: close it first with `project close --discard` (closing the last
  tab quits the app; a later `instance stop` then answers `not_started_here` because the app is gone).
- Delete the data folder yourself when you no longer need it.

### Turning command-line control on and off

Command-line control is **on** by default. To turn it off, tick **Preferences > Other > Disable command-line control
(slicer-cli)**; it takes effect at the next start. The environment variable `SLICER_CLI` overrides the preference for one
run of the app: `SLICER_CLI=0` turns it off, `SLICER_CLI=1` turns it on. When control is off the app has no pipe and every
command answers exit code 3 (`no_instance`). `instance start` always turns it on for the instance it starts.

### Command line syntax

```
slicer-cli [--data-dir <folder>] [--human] <group> <name> [words] [--option value] [--flag]
```

- A command is `<group> <name>`, e.g. `slicer-cli slice run`. The dotted id works too: `slicer-cli slice.run`.
- Shortcuts: `list` = `app commands`, `status` = `app status`, `version` = `app version`, `wait` = `op wait`.
- Arguments are words (positional, in the order the reference lists them) or options. **Every argument can also be given as
  an option**: `slicer-cli param set layer_height 0.12` and `slicer-cli param set --key layer_height --value 0.12` are the
  same.
- An option that is not a flag takes the next word as its value unless that word starts with `--`. `--name=value` always works. In option
  names `-` and `_` are the same: `--allow-owner-instance` = `--allow_owner_instance`.
- A flag is an option without a value (`flag` in the reference tables below). A flag never takes the next word, wherever it
  stands; a word after a flag stays a word. `slicer-cli --human project info` and `slicer-cli project info --human` are the
  same, and so are `slicer-cli --all slice run` and `slicer-cli slice run --all`. Whether a command's option is a flag is
  known to the app: when an option is followed by a plain word, slicer-cli first reads the command's arguments from the app
  (one extra `app commands` call). `--name=value` skips that call.
- Options every command accepts besides its own: `--session <id>` (which tab, see below) and `--answer <Dialog>=<Button>`
  (see [Dialogs and questions](#dialogs-and-questions)). Options slicer-cli handles itself: `--data-dir`, `--human`,
  `--help`. An option the command does not know is a usage error.
- **File paths are read by the app, not by slicer-cli.** A relative path is taken from the app's program folder. Always
  give full paths, e.g. `"$PWD\cube.stl"` or `(Resolve-Path cube.stl).Path`.

### Replies

Every reply is one line of UTF-8 JSON on standard output:

```
{"v":1,"ok":true,"exit":0,"data":{"key":"layer_height","previous":"0.2","value":"0.12"}}
```

```
{"v":1,"ok":false,"exit":5,"error":{"code":"Cancelled","reason":"needs_answer","message":"The command needs an answer: UnsavedChangesPrompt.","detail":{"dialog":"UnsavedChangesPrompt", ...}}}
```

| Field | Meaning |
|---|---|
| `v` | Protocol version (1). |
| `ok` | `true` when the command succeeded. |
| `exit` | The exit code slicer-cli ends with (below). |
| `data` | The result, when `ok` is true. Its fields depend on the command. |
| `error.code` | The app's error code, e.g. `InvalidArgument`, `Busy`, `Cancelled`, `Unsupported`. |
| `error.reason` | The situation in words a script can test, e.g. `usage`, `busy`, `blocked_by_dialog`, `needs_answer`, `session_closed`, `no_instance`, `not_found`. Not every error has one. |
| `error.message` | A sentence for people. |
| `error.detail` | More data when there is any, e.g. the dialog and its buttons for `needs_answer`. |

With `--human` the data is printed as indented JSON, and an error as one line on standard error:
`error 1 InvalidArgument (usage): Missing <value> for param.set.`

In PowerShell, `slicer-cli ... | ConvertFrom-Json` gives an object: `(slicer-cli slice run | ConvertFrom-Json).data.op`.

### Exit codes

| Code | Meaning | What to do |
|---|---|---|
| 0 | Success. | |
| 1 | Usage error: unknown command or option, missing argument, bad value. | Fix the command line. |
| 2 | Busy, or a wait timed out. | Wait (`slicer-cli wait --until idle`) and try again. |
| 3 | No app answers on that data folder (not running, or command-line control is off). | Start one (`instance start`) or check `--data-dir`. |
| 4 | The command failed, or the operation ended failed or cancelled. | Read `error`. |
| 5 | Refused: a dialog is open, a question needs an answer, the tab is closed, a test-only command on the owner's instance, a printer-sending button. | Read `error.reason`. |
| 6 | `test run`: a scenario did not meet its expectations. | Read the report. |

### Tabs and sessions

Each project tab of the window is a **session** with an id. `project open` replies with the session of the tab the file is
shown in, `slicer-cli status` lists every tab (`sessions`) and the one in front (`active_session`).

A command without `--session` acts on the tab in front when it arrives. A script that opens several files, or shares the
app with a person, should pass `--session <id>` on every command. A command for a tab that has been closed answers exit
code 5 with `session_closed`.

`project open` opens a model in the front tab when that tab is empty, otherwise in a new tab; a project file always gets a
tab of its own. `project close` closes a tab; closing the last tab quits the app.

### Operations and waiting

Slicing takes time, so `slice run` replies at once with an **operation id** (`op`) and the state `running`:

```
{"v":1,"ok":true,"exit":0,"data":{"op":"4c3c8b97-...","session":"511dcc52-...","kind":"slice_plate","state":"running","plates":[0],"results":[],"stopped_at":null,"error":null,"seconds":0.1}}
```

| Command | Waits for |
|---|---|
| `slicer-cli wait --op <id> [--timeout <s>]` | The operation's end state: `succeeded` (exit 0), `failed` or `cancelled` (exit 4). Exit 2 if it has not ended within the timeout (default 600 s). |
| `slicer-cli wait --until idle [--session <id>] [--timeout <s>]` | The tab no longer busy. |
| `slicer-cli wait --until dialog [--session <id>] [--timeout <s>]` | A dialog opening. |
| `slicer-cli wait --preview --op <id> --plate <n> [--timeout <s>]` | The operation's result on plate `n` loaded in the preview. The plate must be the active one and the tab on the Preview page (`plate select`, `view tab preview`). |

`slice status --op <id>` reads an operation's state without waiting; `slice result --op <id>` reads its result (G-code
file, layers, time, warnings). An old result never satisfies a wait for a new operation.

**An operation's end is not the end of the work.** After the slice result is published the app still loads the preview, and
the tab stays busy until it is drawn. Commands that change something (export, close, settings) answer exit 2 `busy` during
that time. So after `wait --op`, run `wait --until idle` before the next change, or retry on exit code 2.

### Dialogs and questions

Commands never leave a dialog on the screen that nobody is waiting for. Where the app would ask a question, the command
needs the answer up front:

- some commands have options for it, e.g. `project close --save` or `--discard`;
- any command accepts `--answer <Dialog>=<Button>[,<Dialog>=<Button>]`: the dialog the command would open is not shown and
  the named button is pressed instead.

Without an answer the command stops and replies exit code 5 with `needs_answer`; `error.detail` names the dialog and its
buttons:

```
{"v":1,"ok":false,"exit":5,"error":{"code":"Cancelled","reason":"needs_answer","message":"The command needs an answer: UnsavedChangesPrompt.","detail":{"dialog":"UnsavedChangesPrompt","title":"...","text":"...","buttons":["UnsavedSave","UnsavedDontSave","UnsavedCancel"],"given":null}}}
```

So `slicer-cli project close --answer UnsavedChangesPrompt=UnsavedDontSave` closes without saving. Error messages the app
would show are not questions: their text goes into the reply.

### Working alongside a person

The command line is a second user of the same window, with no priority over the person in front of it: things happen in
the order they arrive, and a later change replaces an earlier one. A command is blocked exactly where a person would be:

- while the tab is busy (loading, slicing, applying a change), a change answers exit 2 `busy`; reading commands, `wait`
  and `slice cancel` still work;
- while a dialog is open in the window, a change answers exit 5 `blocked_by_dialog` with the dialog's name; reading
  commands still work;
- text a person is typing into a settings box is not touched; if they press Enter later, their value wins.

The window shows no sign that a script is driving it.

### Safety

- **slicer-cli never sends anything to a printer.** There is no upload, print, temperature or motion command. The
  `printer` commands only read what the device page last received; `printer camera` saves the device page's camera picture.
  Dialog buttons that would send to a printer (such as the send button of the print dialog) are never pressed, whatever the
  command (exit 5, `refused_device`).
- **Test-only commands** (tag `test`, mostly in the `ui` group: clicks, key presses, drags, dialog answers) are refused on the
  owner's instance unless the command is given `--allow-owner-instance`. Use them on isolated instances.
- Commands tagged `destructive` (`app quit`, `project close`) can lose unsaved work only when you say so (`--discard`);
  `app quit` quits only when nothing is busy, open or unsaved.

### slicer-cli and slicecore

The program folder has two command lines:

| | `slicer-cli.exe` | `slicecore\slicecore.exe` |
|---|---|---|
| What it drives | The running app, like a user. | The slicing engine alone, no app. |
| Needs the app running | Yes. | No. |
| Settings | The app's presets, project and sidebar, exactly as the window has them. | Given on its command line (presets, config file, `--set`). |
| Good for | Testing the app, scripting what you would do by hand, reading what the app shows, pictures. | Batch slicing on a server, checking G-code (`validate`, `collide`). |

Run `slicecore\slicecore.exe --help` for the engine's own options.

## Recipes

All recipes use an isolated instance started as in the [quick start](#quick-start):

```powershell
$data = "$env:TEMP\vela-script"
slicer-cli instance start --data-dir $data --idle-exit 30
$env:VELA_DATA_DIR = $data
```

Scripts that check every reply are easier with a small helper that stops on the first error:

```powershell
function Invoke-Slicer {
    $reply = slicer-cli @args | ConvertFrom-Json
    if (-not $reply.ok) { throw "slicer-cli $args -> $($reply.error.reason): $($reply.error.message)" }
    $reply.data
}
```

### Slice a model and export G-code

```powershell
$session = (Invoke-Slicer project open "$PWD\cube.stl").session
Invoke-Slicer param set layer_height 0.12 --session $session | Out-Null
$op = (Invoke-Slicer slice run --session $session).op
Invoke-Slicer wait --op $op --timeout 600 | Out-Null
$result = Invoke-Slicer slice result --op $op
"{0} layers, {1:N1} min" -f $result.layers, ($result.time_s / 60)
Invoke-Slicer wait --until idle --session $session --timeout 120 | Out-Null
Invoke-Slicer slice export "$PWD\cube.gcode" --session $session | Out-Null
```

```
166 layers, 18.7 min
```

`slice result` gives the G-code file in the app's work folder (`gcode`), `layers`, `moves`, `time_s` (estimated print time
in seconds), the bounding box of the moves (`min`, `max`), `warnings` and the list of files the slice produced (`files`;
`--raw <name>` prints one of them). `slice export` copies the active plate's G-code to your file.

For a project with several plates: `slice run --all` slices every plate (one operation); `plate list` shows each plate's
slice state (`current`, `stale`, `none`); `plate select <n>` makes a plate active before `slice export`.

### Change a setting and compare time and filament

```powershell
foreach ($density in '10%', '25%', '50%') {
    Invoke-Slicer param set sparse_infill_density $density | Out-Null
    $op = (Invoke-Slicer slice run).op
    Invoke-Slicer wait --op $op --timeout 600 | Out-Null
    $result = Invoke-Slicer slice result --op $op
    Invoke-Slicer wait --until idle --timeout 120 | Out-Null
    $file = "$PWD\infill-$($density.TrimEnd('%')).gcode"
    Invoke-Slicer slice export $file | Out-Null
    $grams = (Select-String -Path $file -Pattern '^; total filament used \[g\] = (.+)$').Matches[0].Groups[1].Value
    [pscustomobject]@{ infill = $density; minutes = [math]::Round($result.time_s / 60, 1); grams = $grams }
}
```

```
infill minutes grams
------ ------- -----
10%      18.50 3.37
25%      19.20 4.35
50%      20.80 6.22
```

The filament amounts are in the G-code's closing comments (`; filament used [g] = ...` per filament and
`; total filament used [g] = ...`). Useful setting commands:

- `param get <key>`: the project's value and the preset's value (`modified` tells whether they differ);
- `param schema <key>`: type, range, choices, whether objects may override it;
- `param diff`: every project setting that differs from the selected presets;
- `param set <key> <value> --object <i> [--part <j>]`: an object's or a part's own value;
- `preset list` / `preset select --process "<name>"`: the presets the sidebar offers, and switching them.

Setting keys are the names the settings have in saved projects and exported G-code (e.g. `layer_height`,
`sparse_infill_density`, `wall_loops`); `param diff` lists the keys you have changed.

### Batch over a folder

Each file is opened in its own tab and closed again, so one bad file does not affect the next. The first tab of the
instance stays open, so the app does not quit in between.

```powershell
$out = New-Item -ItemType Directory -Force "$PWD\gcode"
Get-ChildItem "$PWD\models" -Include *.stl, *.3mf -Recurse | ForEach-Object {
    $session = (Invoke-Slicer project open $_.FullName).session
    try {
        $op = (Invoke-Slicer slice run --session $session).op
        Invoke-Slicer wait --op $op --timeout 900 | Out-Null
        $result = Invoke-Slicer slice result --op $op
        Invoke-Slicer wait --until idle --session $session --timeout 120 | Out-Null
        Invoke-Slicer slice export (Join-Path $out "$($_.BaseName).gcode") --session $session | Out-Null
        [pscustomobject]@{ model = $_.Name; minutes = [math]::Round($result.time_s / 60, 1); warnings = $result.warnings.Count }
    } finally {
        slicer-cli project close --session $session --discard | Out-Null
    }
}
```

```
model minutes warnings
----- ------- --------
a.stl   13.70        0
b.stl   13.70        0
```

### Paint a model triangle by triangle

`object mesh_export` writes a part's mesh as the app holds it to a binary STL; triangle *k* of that file is paint triangle
*k*. A script decides a filament for each triangle, writes one number per triangle to a text file and hands it to
`object paint_set`, which applies it as one undoable step, like the end of a brush stroke. This example paints every face
that points up with filament 2 and the rest with filament 1:

```powershell
slicer-cli filament colors                      # filament numbers and colours
slicer-cli object list                          # object and part numbers
slicer-cli object mesh_export --object 0 --path "$PWD\part.stl"

$bytes = [IO.File]::ReadAllBytes("$PWD\part.stl")
$count = [BitConverter]::ToUInt32($bytes, 80)
$states = for ($k = 0; $k -lt $count; $k++) {
    $nz = [BitConverter]::ToSingle($bytes, 84 + 50 * $k + 8)   # z of the facet normal
    if ($nz -gt 0.9) { 2 } else { 1 }
}
Set-Content "$PWD\states.txt" ($states -join ' ')

slicer-cli object paint_set --object 0 --path "$PWD\states.txt"
slicer-cli object paint_get --object 0
```

```
{"v":1,"ok":true,"exit":0,"data":{"object":0,"part":0,"triangles":12,"changed":true,"counts":{"1":10,"2":2},"revision_before":3,"revision":4,"can_undo":true,"ms":52}}
{"v":1,"ok":true,"exit":0,"data":{"object":0,"part":0,"triangles":12,"path":null,"counts":{"1":10,"2":2}}}
```

- The file must hold exactly one number per triangle (separated by spaces, line breaks or commas); `0` means unpainted.
  With `--keep`, `0` keeps the triangle's current paint instead.
- `object paint_get --path <file>` writes the current paint in the same order (`-1` = a triangle painted in several
  colours).
- `--part <j>` picks the part when the object has more than one; `object list` shows them.
- `edit undo` takes the paint back; `edit redo` restores it.
- `view render <png> --object 0 --paint <states.txt>` draws a paint file on the model without applying it, to check it
  first.
- `object mesh_replace` puts a changed mesh back into the part (same coordinates as `mesh_export`).

### Render pictures

`view render` draws the model off screen from a fixed side, with its colour paint, without touching the window or its camera
(it also works while the window is minimized):

```powershell
slicer-cli view render "$PWD\iso.png" --from iso --size 800x600
slicer-cli view render "$PWD\top.png" --from top --size 400x400 --background '#FFFFFF'
```

`--from` is `front`, `back`, `left`, `right`, `top`, `bottom` or `iso`; `--object <i>` draws one object only. The reply
gives the projection (`center`, `right`, `up`, `mm_per_pixel`), so a pixel can be traced back to a point of the model.

`ui screenshot` saves what a person would see: the whole window, or only the 3D view with `--viewport`. In the Preview page
it waits for the toolpaths to be on screen and answers exit 2 `preview_not_drawn` when there are none (for example when the
slice is out of date), so slice and wait for the preview first:

```powershell
$op = (Invoke-Slicer slice run).op
Invoke-Slicer wait --op $op --timeout 600 | Out-Null
slicer-cli view tab preview
slicer-cli wait --preview --op $op --plate 0 --timeout 120
slicer-cli ui screenshot "$PWD\preview.png" --timeout 60
```

### Scenario tests

`slicer-cli test run` runs test scenarios: JSON files listing commands and what each reply must contain. Each scenario
gets its own isolated instance in a temporary folder, which is closed and deleted at the end.

```json
{
  "name": "slice a cube at 0.12 mm",
  "instance": "isolated",
  "steps": [
    { "run": "project.open", "args": { "path": "cube.stl" }, "save": { "s": "session" }, "expect": { "objects": 1 } },
    { "run": "param.set", "args": { "session": "$s", "key": "layer_height", "value": "0.12" }, "expect": { "value": "0.12" } },
    { "run": "slice.run", "args": { "session": "$s" }, "save": { "o": "op" } },
    { "run": "wait", "args": { "op": "$o", "timeout": "600" }, "expect": { "state": "succeeded" } },
    { "run": "slice.result", "args": { "op": "$o" }, "expect": { "layers": { ">": 150 }, "time_s": { ">": 0 } } },
    { "run": "param.set", "args": { "session": "$s", "key": "no_such_setting", "value": "1" }, "expect": { "exit_code": 4 } }
  ]
}
```

```powershell
slicer-cli test run "$PWD\scenarios" --report "$PWD\report.json" --human
```

```
  ok   1 project.open
  ok   2 param.set
  ok   3 slice.run
  ok   4 op.wait
  ok   5 slice.result
  ok   6 param.set
```

- `run`: the command id (`wait` = `op.wait`). `args`: sent as options (every argument can be an option); a relative
  `path` is taken from the scenario file's folder.
- `save`: keeps fields of the reply's `data` as variables (`"s": "session"`, or a path such as `"plates[0].slice"`); later
  steps use them as `$s`.
- `expect`: fields of `data` that must match: a value (equal), or an object of tests: `"=="`, `"!="`, `">"`, `">="`, `"<"`,
  `"<="`, `"contains"`, `"exists"`. `"exit_code"` is the expected exit code (default 0); `"error.reason"` and other
  `error.` fields test the error. Only the fields written are compared.
- The first step that does not match ends that scenario. The argument can be one file or a folder of them (run in name
  order). The exit code is 6 when any scenario failed; `--report` writes every step with its reply and time.
- `"instance": "owner"` runs on the owner's instance instead, only with `--allow-owner-instance`.

## Commands handled by slicer-cli itself

These work without asking the app, so they are not in `slicer-cli list`:

| Command | What it does |
|---|---|
| `slicer-cli --help` | Short usage. |
| `slicer-cli instances` (also `instance list`) | The running apps with command-line control on. |
| `slicer-cli instance start --data-dir <folder> [--model <file>] [--idle-exit <minutes>]` | Start an isolated instance (see [Isolated instances](#isolated-instances-for-scripts)). |
| `slicer-cli instance stop --data-dir <folder>` | Close an instance slicer-cli started, when idle and saved. |
| `slicer-cli test run <scenario.json \| folder> [--report <file>] [--allow-owner-instance]` | Run scenario tests (see [Scenario tests](#scenario-tests)). |
| `slicer-cli <group> <name> --help` | One command's description and arguments, from the running app. |

## Command reference

This part lists the commands of the app as `slicer-cli list` reports them. The running app is always the authority: an
app of another version may have other commands; ask it with `slicer-cli list`.

How to read an entry:

- The first line shows the command with its arguments: `<word>` is positional, `--name <value>` an option, `--name` a flag;
  arguments in `[ ]` are optional. Every positional word can also be given as `--name <value>`.
- `--session <id>` and `--answer <Dialog>=<Button>` are accepted by every command and not repeated.
- Tags: `read` reads only; `mutating` changes the project or the app's state; `destructive` can close or discard; `long`
  replies with an operation to wait for; `network` contacts GitHub or another web service; `test` is test-only (refused on the owner's instance unless
  `--allow-owner-instance`).

<!-- BEGIN COMMAND REFERENCE: generated by tools/CliDocs/gen_reference.py, do not edit by hand -->

99 commands in 20 groups (33 of them test-only).

| Group | Commands |
|---|---|
| [`agent`](#group-agent) | [`action`](#agentaction), [`list`](#agentlist), [`start`](#agentstart), [`status`](#agentstatus) |
| [`app`](#group-app) | [`commands`](#appcommands), [`quit`](#appquit), [`status`](#appstatus), [`version`](#appversion) |
| [`diag`](#group-diag) | [`export`](#diagexport) |
| [`edit`](#group-edit) | [`redo`](#editredo), [`undo`](#editundo) |
| [`filament`](#group-filament) | [`colors`](#filamentcolors) |
| [`log`](#group-log) | [`tail`](#logtail) |
| [`object`](#group-object) | [`assemble`](#objectassemble), [`delete`](#objectdelete), [`interference`](#objectinterference), [`list`](#objectlist), [`mesh_export`](#objectmesh_export), [`mesh_replace`](#objectmesh_replace), [`mirror`](#objectmirror), [`move`](#objectmove), [`paint_get`](#objectpaint_get), [`paint_set`](#objectpaint_set), [`rotate`](#objectrotate), [`scale`](#objectscale), [`stretch`](#objectstretch), [`transform`](#objecttransform) |
| [`op`](#group-op) | [`wait`](#opwait) |
| [`param`](#group-param) | [`diff`](#paramdiff), [`get`](#paramget), [`schema`](#paramschema), [`set`](#paramset) |
| [`plate`](#group-plate) | [`list`](#platelist), [`select`](#plateselect) |
| [`plugin`](#group-plugin) | [`install`](#plugininstall) |
| [`preset`](#group-preset) | [`get`](#presetget), [`list`](#presetlist), [`select`](#presetselect) |
| [`printer`](#group-printer) | [`camera`](#printercamera), [`filaments`](#printerfilaments), [`status`](#printerstatus) |
| [`project`](#group-project) | [`close`](#projectclose), [`info`](#projectinfo), [`open`](#projectopen), [`save`](#projectsave) |
| [`selection`](#group-selection) | [`get`](#selectionget), [`set`](#selectionset) |
| [`slice`](#group-slice) | [`cancel`](#slicecancel), [`export`](#sliceexport), [`result`](#sliceresult), [`run`](#slicerun), [`status`](#slicestatus) |
| [`tco`](#group-tco) | [`get`](#tcoget), [`set`](#tcoset) |
| [`ui`](#group-ui) | [`activation_probe`](#uiactivation_probe), [`answer_export`](#uianswer_export), [`answer_model_file`](#uianswer_model_file), [`assemble`](#uiassemble), [`assembly_view`](#uiassembly_view), [`camera`](#uicamera), [`click`](#uiclick), [`context`](#uicontext), [`cut_handles`](#uicut_handles), [`device_filament`](#uidevice_filament), [`dialog_answer`](#uidialog_answer), [`drag_control`](#uidrag_control), [`drop`](#uidrop), [`export_wait`](#uiexport_wait), [`filament_settings`](#uifilament_settings), [`flatten_faces`](#uiflatten_faces), [`get`](#uiget), [`history`](#uihistory), [`hover`](#uihover), [`image_viewer`](#uiimage_viewer), [`key`](#uikey), [`language`](#uilanguage), [`model_file_wait`](#uimodel_file_wait), [`param_tip`](#uiparam_tip), [`preferences`](#uipreferences), [`preset_menu`](#uipreset_menu), [`render`](#uirender), [`rotate_rings`](#uirotate_rings), [`screenshot`](#uiscreenshot), [`tower`](#uitower), [`tower_move`](#uitower_move), [`tree`](#uitree), [`tree_click`](#uitree_click), [`tree_search`](#uitree_search), [`type`](#uitype), [`view_click`](#uiview_click), [`window`](#uiwindow) |
| [`update`](#group-update) | [`check`](#updatecheck), [`download`](#updatedownload), [`install`](#updateinstall), [`prepare`](#updateprepare), [`status`](#updatestatus) |
| [`view`](#group-view) | [`camera`](#viewcamera), [`render`](#viewrender), [`tab`](#viewtab) |

### Group `agent`

Printer agents (built-in and plugin-provided printer connections). Read-only towards printers.

#### `agent.action`

```
slicer-cli agent action --agent <value> --name <value> [--yes]
```

Tags: `mutating`, `long` (**changes the project or the app**)

Run a setup action a plugin agent offers (e.g. installing a component it needs). Needs --yes when the action asks the user (that question is answered yes).

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--agent` | yes | option | The agent id. |
| `--name` | yes | option | The action id (agent.status lists them). |
| `--yes` | no | flag | Answer the action's questions with yes. |

#### `agent.list`

```
slicer-cli agent list
```

Tags: `read`

Printer agents: built-in and plugin-provided (id, name, plugin, capabilities, state). Starts nothing.

#### `agent.start`

```
slicer-cli agent start --agent <value>
```

Tags: `read`, `long`

Start a plugin agent (as opening its device page section): its discovery listens for printers.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--agent` | yes | option | The agent id. |

#### `agent.status`

```
slicer-cli agent status --agent <value>
```

Tags: `read`

A plugin agent's state: setup texts, printers found by its discovery, connected printer and its read-only status. Starts nothing.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--agent` | yes | option | The agent id (agent.list). |

### Group `app`

The app itself: commands, state, version, quitting.

#### `app.commands`

```
slicer-cli app commands [<group>]
```

Tags: `read`

List the commands (all, or one group) with their arguments and tags.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `<group>` | no | word (or `--group`) | Only this group. |

#### `app.quit`

```
slicer-cli app quit --if_idle
```

Tags: `destructive` (**changes the project or the app**)

Close the app like its close button, only when nothing is busy, no dialog is open and nothing is unsaved.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--if_idle` | yes | flag | Required: quit only when idle (there is no other mode). |

#### `app.status`

```
slicer-cli app status
```

Tags: `read`

State of every project tab: busy, open dialog, tool, tab, project, plates and their slice state.

#### `app.version`

```
slicer-cli app version
```

Tags: `read`

App build, engine build, message table hash and the validator versions the app accepts.

### Group `diag`

Diagnostics.

#### `diag.export`

```
slicer-cli diag export <path> [--gcode]
```

Tags: `read`

Write the diagnostic bundle (Export diagnostic bundle) to a .zip.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `<path>` | yes | word (or `--path`) | Target .zip file. |
| `--gcode` | no | flag | Include the active plate's G-code. |

### Group `edit`

Undo and redo.

#### `edit.redo`

```
slicer-cli edit redo [--steps <value>]
```

Tags: `mutating` (**changes the project or the app**)

Redo like Ctrl+Y (one step, or --steps n). Replies once the steps are shown.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--steps` | no | option | How many steps (default 1, at most 100). |

#### `edit.undo`

```
slicer-cli edit undo [--steps <value>]
```

Tags: `mutating` (**changes the project or the app**)

Undo like Ctrl+Z (one step, or --steps n). Replies once the steps are shown, with the revision and what can still be undone or redone.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--steps` | no | option | How many steps (default 1, at most 100). |

### Group `filament`

The project's filaments.

#### `filament.colors`

```
slicer-cli filament colors
```

Tags: `read`

The filaments of the project tab: number (as object.paint_set uses it), colour (#RRGGBB), type and kind: physical (a loaded spool) or mixed (a mixed filament the printer makes by alternating physical ones). nozzles: how many nozzles the printer has (on a tool changer each physical filament has a nozzle of its own).

### Group `log`

The app log.

#### `log.tail`

```
slicer-cli log tail [--lines <value>] [--grep <value>]
```

Tags: `read`

Last lines of today's app log.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--lines` | no | option | How many lines (default 50, at most 2000). |
| `--grep` | no | option | Only lines containing this text. |

### Group `object`

Objects on the plate: list, move, scale, rotate, mirror, batch transform, interference check, stretch, mesh and colour paint.

#### `object.assemble`

```
slicer-cli object assemble --objects <value> [--name <value>]
```

Tags: `mutating` (**changes the project or the app**)

Assemble several objects into ONE object like the multi-selection menu's Assemble: every part keeps its place, its filament and its colour paint; parts may then be moved freely inside the new object (object.transform with "part"), only the whole object stays on the bed. One undo step. Replies with the new object's index, its parts in order and, per part, the object (and its part) it came from.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--objects` | yes | option | The objects: indices and ranges, e.g. 1,3,5-9 (at least two). |
| `--name` | no | option | Name of the new object (default the translated "Assembly", as the menu names it). |

#### `object.delete`

```
slicer-cli object delete --objects <value>
```

Tags: `mutating` (**changes the project or the app**)

Delete objects like selecting their rows and pressing Delete: one undo step. The objects after them move up in the list (indices change).

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--objects` | yes | option | The objects: indices and ranges, e.g. 1,3,5-9, or all. |

#### `object.interference`

```
slicer-cli object interference [--objects <value>] [--by <value>] [--tolerance <value>] [--cell <value>]
```

Tags: `read`

Which parts (or objects) overlap each other, read only: per overlapping pair the overlap volume (mm³), its thickness (the thinnest of the three axis directions, mm: how deep the two go into each other) and the box it lies in, largest first. Shown positions (moves not yet synchronised included). Every pair of model parts, also within one object, unless --by object (an object's parts count as one solid). Ray parity on a grid of --cell mm: closed meshes give the overlap to about one cell.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--objects` | no | option | The objects to check: indices and ranges (1,3,5-9) or all (default). |
| `--by` | no | option | part (default) \| object. |
| `--tolerance` | no | option | Overlaps no thicker than this (mm) are counted under within_tolerance, not listed (default 0). |
| `--cell` | no | option | Grid cell in mm (default 0.25; larger is faster). |

#### `object.list`

```
slicer-cli object list
```

Tags: `read`

Objects: name, parts (type: model_part, negative_volume, modifier, ...; the box each is drawn in), filament, plate (and plate_origin: where its bed sits in world coordinates), world bounding box and whether it is inside the bed.

#### `object.mesh_export`

```
slicer-cli object mesh_export --object <value> [--part <value>] [--path <value>] [--world] [--all] [--dir <value>]
```

Tags: `read`

Write a model part's mesh as the app holds it to a binary STL: triangle k of the file is paint triangle k (object.paint_set / paint_get). Part coordinates unless --world. Replies with the triangle count and the part's world transform (where it is shown, moves not yet synchronised with the engine included). --all writes every model part of the object(s) in one call into --dir as o<object>_p<part>.stl and lists them.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--object` | yes | option | Object index (object.list); with --all also several (1,3,5-9) or all. |
| `--part` | no | option | Part index within the object; may be left out when the object has one model part. |
| `--path` | no | option | The .stl file to write (replaced if it exists); not with --all. |
| `--world` | no | flag | Write world coordinates (instance 0) instead of part coordinates. |
| `--all` | no | flag | Every model part of the object(s), one file each, into --dir. |
| `--dir` | no | option | With --all: the folder the files go to (created if missing; files of the same name replaced). |

#### `object.mesh_replace`

```
slicer-cli object mesh_replace --object <value> [--part <value>] --path <value> [--world] [--paint <value>]
```

Tags: `mutating` (**changes the project or the app**)

Replace a model part's mesh with an STL file as one undoable step, the part staying in place: the file is in part coordinates (as object.mesh_export writes them) unless --world. The part keeps its settings and filament; its paint is carried by triangle number, so a file with the triangles of mesh_export in the same order keeps the paint. A painted part whose triangle count would change is refused and nothing stays changed.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--object` | yes | option | Object index (object.list). |
| `--part` | no | option | Part index within the object; may be left out when the object has one model part. |
| `--path` | yes | option | The STL file (binary or text). |
| `--world` | no | flag | The file is in world coordinates (object.mesh_export --world), not part coordinates. |
| `--paint` | no | option | The new mesh's colour paint, one filament number per triangle of the file (as object.paint_set takes it); set after the replace as a second undo step. Needed when a painted part gets a different number of triangles. |

#### `object.mirror`

```
slicer-cli object mirror --object <value> [--part <value>] --axis <value>
```

Tags: `mutating` (**changes the project or the app**)

Mirror like the context menu row Mirror > Along X / Y / Z axis on the selected object (or part). An engine operation: replies when the mirrored model is shown.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--object` | yes | option | Object index (object.list). |
| `--part` | no | option | Part index within the object. |
| `--axis` | yes | option | x \| y \| z |

#### `object.move`

```
slicer-cli object move --object <value> [--part <value>] [--to <value>] [--by <value>] [--coords <value>] [--wait]
```

Tags: `mutating` (**changes the project or the app**)

Move like the Move panel: select the object (or part), open the Move tool, type the position plus an offset into its fields and press Enter, X, Y, Z: --by DX,DY,DZ moves by that much, --to X,Y,Z moves the bounding box centre (the min / max the reply reports) to that point. Empty entries are skipped. Objects stay on the bed as in the original: an object lifted above the bed drops back onto it and one cannot sink completely (its top stays 0.05 mm above the bed); the reply's "adjusted" then says how far it ended up from where it was asked to go (to stack objects, assemble them into one object and move its parts). Replies when the change is applied in the app (drawn, one undo step per field entered; the engine gets it with the next synchronisation); --wait also synchronises with the engine now and waits until the view shows its scene.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--object` | yes | option | Object index (object.list). |
| `--part` | no | option | Part index within the object. |
| `--to` | no | option | Where the bounding box centre goes, X,Y,Z in mm (empty entries skipped). World coordinates only. The panel's own Position of a whole object is its origin, which is not the box centre for a cut half or a model whose origin is off centre. |
| `--by` | no | option | Offset DX,DY,DZ in mm added to the position the panel shows. |
| `--coords` | no | option | The panel's coordinate system: world \| object \| part. |
| `--wait` | no | flag | Synchronise with the engine before replying. |

#### `object.paint_get`

```
slicer-cli object paint_get --object <value> [--part <value>] [--path <value>]
```

Tags: `read`

A model part's colour paint, one number per triangle in object.mesh_export order, written to --path (0 unpainted, -1 painted in pieces, else the filament). Replies with the count per number.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--object` | yes | option | Object index (object.list). |
| `--part` | no | option | Part index within the object; may be left out when the object has one model part. |
| `--path` | no | option | Text file to write; left out: only the counts. |

#### `object.paint_set`

```
slicer-cli object paint_set --object <value> [--part <value>] --path <value> [--keep]
```

Tags: `mutating` (**changes the project or the app**)

Colour-paint a model part triangle by triangle as one undoable step (like the end of a stroke). --path is a text file with one filament number per triangle, in object.mesh_export order (whitespace or comma separated; 0 = unpainted). The whole part's colour paint is replaced unless --keep (then 0 leaves a triangle as it is). Numbers above the last filament the paint tool offers are refused.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--object` | yes | option | Object index (object.list). |
| `--part` | no | option | Part index within the object; may be left out when the object has one model part. |
| `--path` | yes | option | Text file of filament numbers, one per triangle. |
| `--keep` | no | flag | 0 keeps a triangle's current paint instead of clearing it. |

#### `object.rotate`

```
slicer-cli object rotate --object <value> [--part <value>] [--deg <value>] [--absolute <value>] [--coords <value>] [--wait]
```

Tags: `mutating` (**changes the project or the app**)

Rotate like the Rotate panel: select the object (or part), open the Rotate tool, type degrees into the Relative fields (--deg X,Y,Z, applied one after the other X, Y, Z) or the Absolute fields (--absolute) and press Enter. Empty entries are skipped. Replies when the change is applied in the app (drawn, one undo step per field entered; the engine gets it with the next synchronisation); --wait also synchronises with the engine now and waits until the view shows its scene.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--object` | yes | option | Object index (object.list). |
| `--part` | no | option | Part index within the object. |
| `--deg` | no | option | Relative rotation X,Y,Z in degrees. |
| `--absolute` | no | option | Absolute rotation X,Y,Z in degrees: one object or part ends exactly at these angles (X turned first, then Y, then Z, about the world axes), whatever its rotation was; the panel then shows them. |
| `--coords` | no | option | The panel's coordinate system: world \| object \| part. |
| `--wait` | no | flag | Synchronise with the engine before replying. |

#### `object.scale`

```
slicer-cli object scale --object <value> [--part <value>] [--percent <value>] [--percent_xyz <value>] [--size <value>] [--uniform <value>] [--coords <value>] [--wait]
```

Tags: `mutating` (**changes the project or the app**)

Scale like the Scale panel: select the object (or part) like its list row, open the Scale tool, type the values into Scale % (--percent, --percent_xyz) or Size mm (--size) and press Enter, field by field X, Y, Z. In a list an empty entry leaves that field alone (e.g. --size 50,,). Replies when the change is applied in the app (drawn, one undo step per field entered; the engine gets it with the next synchronisation); --wait also synchronises with the engine now and waits until the view shows its scene.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--object` | yes | option | Object index (object.list). |
| `--part` | no | option | Part index within the object (the panel's Volume operations). |
| `--percent` | no | option | Scale % for all three axes. |
| `--percent_xyz` | no | option | Scale % per axis: X,Y,Z (empty entries skipped). |
| `--size` | no | option | Size in mm per axis: X,Y,Z (empty entries skipped). |
| `--uniform` | no | option | Uniform scale box: true \| false (default true with --percent, false with the per-axis forms). |
| `--coords` | no | option | The panel's coordinate system: world \| object \| part (as the panel offers them for the selection). |
| `--wait` | no | flag | Synchronise with the engine before replying. |

#### `object.stretch`

```
slicer-cli object stretch --object <value> [--stroke <value>] [--normal <value>] [--rotation <value>] [--movement <value>] [--height <value>] [--side <value>] [--from <value>] [--to <value>] [--length <value>] [--percent <value>] [--preview_only]
```

Tags: `mutating` (**changes the project or the app**)

Local stretch like the tool: select the object, open Local stretch, draw the selection stroke (--stroke X1,Y1,Z1;X2,Y2,Z2: world points of the press on the model and of the release; a vertical stroke stretches along Z, else along the stroke on the bed, snapped to the object's principal axes or X / Y within 10 degrees), optionally type the section start and end (mm from the object's low end along the direction) and the new length (--length mm or --percent of the section) into the fine-tune boxes, then click Apply (one undo step; replies when the stretched model is shown). The section can be turned freely: --normal X,Y,Z puts the planes' normal (the stretch direction) on a world vector as the rings would, --rotation X,Y,Z types the panel's Rotation boxes (degrees); --movement moves the section along the normal, --height sets its centre's world Z (horizontal planes only); --side plus\|minus picks the arrow that grows (plus: the part past the section end moves on along the normal; minus: the part before the section start moves back). --preview_only stops before Apply and leaves the tool open with its preview.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--object` | yes | option | Object index (object.list). |
| `--stroke` | no | option | X1,Y1,Z1;X2,Y2,Z2: the selection stroke in world mm (default: the tool's default section). |
| `--normal` | no | option | X,Y,Z: the planes' normal (stretch direction) as a world vector; applied after --stroke. |
| `--rotation` | no | option | X,Y,Z: the Rotation boxes in degrees; applied after --normal. |
| `--movement` | no | option | Move the section along the normal by this many mm. |
| `--height` | no | option | The section centre's world Z in mm (horizontal planes only). |
| `--side` | no | option | plus or minus: the arrow that grows (default plus). |
| `--from` | no | option | Section start in mm (default: the panel's default). |
| `--to` | no | option | Section end in mm (default: the panel's default). |
| `--length` | no | option | New section length in mm. |
| `--percent` | no | option | New section length in % of the section. |
| `--preview_only` | no | flag | Leave the panel open with the preview; do not apply. |

#### `object.transform`

```
slicer-cli object transform [--path <value>] [--steps <value>] [--wait]
```

Tags: `mutating` (**changes the project or the app**)

Move and turn many objects and parts in one call, as ONE undo step (much faster than one object.move / object.rotate per change). The steps come from --path (a JSON file) or --steps (the JSON itself): a list (or {"steps": [...]}) of {"object": N, "part": K (optional), "rotate": [X,Y,Z] degrees about the world axes, X then Y then Z, about "about": [x,y,z] or the target's bounding box centre, "matrix": 16 numbers (row-major 4x4 world transform applied after the current pose), "by": [dx,dy,dz] or "to": [x,y,z] (where the bounding box centre goes; null leaves an axis)}, applied in that order, each step on the result of the ones before. A whole object means every instance of it. The bed rule of a move applies once at the end, as in the original (an object above the bed drops onto it, none sinks completely); every target whose box ended up elsewhere than asked is listed with "adjusted".

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--path` | no | option | A JSON file with the steps. |
| `--steps` | no | option | The steps as JSON text (instead of --path). |
| `--wait` | no | flag | Synchronise with the engine before replying. |

### Group `op`

Waiting for operations and for the app to be idle (`slicer-cli wait` is `op.wait`).

#### `op.wait`

```
slicer-cli op wait [--op <value>] [--preview] [--plate <value>] [--until <value>] [--timeout <value>]
```

Tags: `read`

Wait for an operation's end state (--op), its preview on a plate (--preview --op --plate), or the project being idle / a dialog (--until idle\|dialog).

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--op` | no | option | Operation id. |
| `--preview` | no | flag | Wait until the operation's result on --plate is loaded in the preview. |
| `--plate` | no | option | Plate for --preview. |
| `--until` | no | option | idle \| dialog |
| `--timeout` | no | option | Seconds (default 600). |

### Group `param`

Process, filament and printer settings of the project, an object or a part.

#### `param.diff`

```
slicer-cli param diff
```

Tags: `read`

Project settings that differ from the selected presets.

#### `param.get`

```
slicer-cli param get <key> [--object <value>] [--part <value>] [--range <value>]
```

Tags: `read`

A setting's value: the project's, or an object's / part's with --object [--part]; with the preset value.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `<key>` | yes | word (or `--key`) | Setting key, e.g. layer_height. |
| `--object` | no | option | Object index (object.list). |
| `--part` | no | option | Part index within the object. |
| `--range` | no | option | Height range of the object (its LayerRow_<object>_<range> index). |

#### `param.schema`

```
slicer-cli param schema <key>
```

Tags: `read`

A setting's definition: type, range, choices, mode, whether objects/parts may override it.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `<key>` | yes | word (or `--key`) | Setting key. |

#### `param.set`

```
slicer-cli param set <key> <value> [--index <value>] [--object <value>] [--part <value>] [--range <value>]
```

Tags: `mutating` (**changes the project or the app**)

Change a setting like its sidebar control: the project's, or an object's / part's with --object [--part]. A vector item with --index. Choices and switches take one of their values.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `<key>` | yes | word (or `--key`) | Setting key. |
| `<value>` | yes | word (or `--value`) | New value (as the text box takes it; 0/1 for switches; a choice's value). |
| `--index` | no | option | Item of a vector setting (0-based), e.g. one extruder's value. |
| `--object` | no | option | Object index (object.list). |
| `--part` | no | option | Part index within the object. |
| `--range` | no | option | Height range of the object (its LayerRow_<object>_<range> index). |

### Group `plate`

Plates.

#### `plate.list`

```
slicer-cli plate list
```

Tags: `read`

Plates of a project tab with their slice state (current, stale, none).

#### `plate.select`

```
slicer-cli plate select <plate>
```

Tags: `mutating` (**changes the project or the app**)

Select a plate like clicking it in the plate bar.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `<plate>` | yes | word (or `--plate`) | Plate index (0-based, as plate.list). |

### Group `plugin`

Plugins.

#### `plugin.install`

```
slicer-cli plugin install --path <value>
```

Tags: `test`, `mutating` (**test-only**; **changes the project or the app**)

Test only: install a plugin package (.zip) like the plugin manager's "Install plugin from disk…": the same check (size and file limits, plugin.json, dependencies) and the same install, without the file picker and the confirmation card. A package the check refuses is reported with the reason. Isolated instances only.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--path` | yes | option | The plugin package (.zip). |

### Group `preset`

Printer, process and filament presets.

#### `preset.get`

```
slicer-cli preset get
```

Tags: `read`

The presets in use (printer, process, one filament per slot).

#### `preset.list`

```
slicer-cli preset list
```

Tags: `read`

The printer, process and filament presets in use, and which presets each box offers.

#### `preset.select`

```
slicer-cli preset select [--printer <value>] [--process <value>] [--filament <value>] [--slot <value>] [--timeout <value>]
```

Tags: `mutating` (**changes the project or the app**)

Choose a preset in the sidebar box (printer, process, or a slot's filament), as the user would. A keep/discard-edits question needs --answer.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--printer` | no | option | Printer preset name. |
| `--process` | no | option | Process preset name. |
| `--filament` | no | option | Filament preset name (with --slot). |
| `--slot` | no | option | Filament slot, 1-based. |
| `--timeout` | no | option | Seconds to wait for the switch (default 120). |

### Group `printer`

The device page's last reading of the printer. Sends nothing new to the printer.

#### `printer.camera`

```
slicer-cli printer camera <path> [--timeout <value>]
```

Tags: `read`

Save one camera frame to a file (the device page's camera, read-only).

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `<path>` | yes | word (or `--path`) | Target image file (.jpg). |
| `--timeout` | no | option | Seconds to wait for a frame (default 20). |

#### `printer.filaments`

```
slicer-cli printer filaments
```

Tags: `read`

Filament loaded in each head, as the device page last read it.

#### `printer.status`

```
slicer-cli printer status
```

Tags: `read`

The printer as the device page last read it: connection, job, progress, layer, temperatures. Sends nothing new to the printer.

### Group `project`

Opening, saving and closing projects and models.

#### `project.close`

```
slicer-cli project close [--save] [--discard] [--as <value>]
```

Tags: `mutating`, `destructive` (**changes the project or the app**)

Close a project tab like its close button. Unsaved changes need --save or --discard. Closing the last tab quits the app.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--save` | no | flag | Save unsaved changes first (to its project file, or --as). |
| `--discard` | no | flag | Drop unsaved changes. |
| `--as` | no | option | Where to save when the project has no project file yet. |

#### `project.info`

```
slicer-cli project info
```

Tags: `read`

Path, workspace copy, unsaved changes, plates and objects of a project tab.

#### `project.open`

```
slicer-cli project open <path> [--as <value>]
```

Tags: `mutating` (**changes the project or the app**)

Open a project or model like File > Open (a project opens in its own tab). Replies with the tab it is shown in.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `<path>` | yes | word (or `--path`) | The file (.3mf, .stl, ...). |
| `--as` | no | option | project (default) \| geometry: open the project, or import only its geometry into this tab. |

#### `project.save`

```
slicer-cli project save [--as <value>]
```

Tags: `mutating` (**changes the project or the app**)

Save like File > Save (Ctrl+S), or to another file with --as (Save as).

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--as` | no | option | Save as this .3mf file. |

### Group `selection`

The selection in the object list and the 3D view.

#### `selection.get`

```
slicer-cli selection get
```

Tags: `read`

The objects and parts selected in the project tab (object, instance, part, names), the active plate and the page.

#### `selection.set`

```
slicer-cli selection set [--object <value>] [--part <value>] [--objects <value>] [--parts <value>]
```

Tags: `mutating` (**changes the project or the app**)

Select an object (or one of its parts) in the project tab like a click on its row in the object list; several objects (--objects 1,3,5-9 or all) or several parts of one object (--object N --parts 0,2-4) like Ctrl+clicks on their rows. The 3D view shows them selected. Prepare page only. Replies with the selection as selection.get does.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--object` | no | option | Object index (object.list); with --parts the object whose parts are selected. |
| `--part` | no | option | Part index within the object: select only this part. |
| `--objects` | no | option | Several objects: indices and ranges, e.g. 1,3,5-9, or all. |
| `--parts` | no | option | Several parts of --object: indices and ranges, e.g. 0,2-4, or all (parts of one object only, as in the object list). |

### Group `slice`

Slicing, results and G-code export.

#### `slice.cancel`

```
slicer-cli slice cancel
```

Tags: `mutating` (**changes the project or the app**)

Cancel the running slice like its cancel button (allowed while slicing).

#### `slice.export`

```
slicer-cli slice export <path>
```

Tags: `mutating` (**changes the project or the app**)

Export the active plate's G-code to a file like "Export G-code file".

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `<path>` | yes | word (or `--path`) | Target .gcode file. |

#### `slice.result`

```
slicer-cli slice result [--op <value>] [--plate <value>] [--raw <value>]
```

Tags: `read`

Result of an operation on a plate (or the active plate's current result): G-code, layers, time, warnings, files; --raw <name> prints one file of the slice folder.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--op` | no | option | Operation id (default: the active plate's current result). |
| `--plate` | no | option | Plate (default: the operation's only plate, or the active plate). |
| `--raw` | no | option | Print this file of the slice folder (a name from "files"). |

#### `slice.run`

```
slicer-cli slice run [--all] [--plate <value>]
```

Tags: `mutating`, `long` (**changes the project or the app**)

Slice like the slice button: the active plate, or every plate with --all. Replies at once with an operation id.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--all` | no | flag | Slice all plates (Slice all). |
| `--plate` | no | option | Slice this plate; it must be the active one (use plate.select). |

#### `slice.status`

```
slicer-cli slice status --op <value>
```

Tags: `read`

State of an operation (running, succeeded, failed, cancelled) and its per-plate results.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--op` | yes | option | Operation id from slice.run. |

### Group `tco`

The U1 tool-change switches of the open project.

#### `tco.get`

```
slicer-cli tco get [<key>]
```

Tags: `read`

TCO switches: effective value, the project's value, this computer's default for new projects, the gate.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `<key>` | no | word (or `--key`) | One switch (u1tco_...). |

#### `tco.set`

```
slicer-cli tco set <key> <value> [--default]
```

Tags: `mutating` (**changes the project or the app**)

Set a TCO switch of the open project (unsaved until the project is saved): on \| off \| auto (this computer's default) for switches, a number or auto otherwise. --default sets this computer's default for new projects instead.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `<key>` | yes | word (or `--key`) | Switch key (u1tco_...). |
| `<value>` | yes | word (or `--value`) | on \| off \| auto, or a number. |
| `--default` | no | flag | Set this computer's default for new projects (tco-switches.json); the open project keeps its value. |

### Group `ui`

Reading and driving the user interface. Most commands here are test-only.

#### `ui.activation_probe`

```
slicer-cli ui activation_probe [--steps <value>] [--hold <value>]
```

Tags: `test` (**test-only**)

Test only: tries every way the app could take the foreground, each held --hold ms: activate (Window.Activate = SetForegroundWindow), restore (WindowState maximized and back = ShowWindow with activation), popup (an owned window with the dialogs' frame shown with ShowActivated, its text box focused, Activate), dialog (a modal dialog with a focused text box, closed again: SetActiveWindow(owner) + owner.Activate), webview (an owned window with a web page that keeps focusing its input). --steps picks some (comma separated). Replies with whether one of the app's windows had the foreground, the keys its windows got and the activation hook's counts. Isolated instances only.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--steps` | no | option | Comma separated: activate, restore, popup, dialog, webview (default all). |
| `--hold` | no | option | Milliseconds each step stays open (default 800; the web page gets 3000 more to start). |

#### `ui.answer_export`

```
slicer-cli ui answer_export <path> [--allow_owner_instance]
```

Tags: `test` (**test-only**)

Test only: the next STL export dialog (save file or choose folder) answers this path instead of opening. Refused on the owner's instance unless --allow-owner-instance.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `<path>` | yes | word (or `--path`) | The .stl file (Export as one STL...) or the folder (Export as STLs...). |
| `--allow_owner_instance` | no | flag | Allow this on an instance slicer-cli did not start. |

#### `ui.answer_model_file`

```
slicer-cli ui answer_model_file <path> [--allow_owner_instance]
```

Tags: `test` (**test-only**)

Test only: the next open-file dialog of Replace with STL / Reload from disk answers this path (an empty path cancels). Several calls queue answers in order. Refused on the owner's instance unless --allow-owner-instance.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `<path>` | yes | word (or `--path`) | The model file to answer with, or "" to cancel the dialog. |
| `--allow_owner_instance` | no | flag | Allow this on an instance slicer-cli did not start. |

#### `ui.assemble`

```
slicer-cli ui assemble [--mode <value>] [--allow_owner_instance]
```

Tags: `test` (**test-only**)

Test only: with the assemble tool open, its mode (face / point), the fixed and the moving feature (type, object, instance, part) and what the panel offers (center coincidence, parallel, parallel distance, turn about the centre). --mode face\|point picks the mode like the panel's drop-down (the selection is cleared). Refused on the owner's instance unless --allow-owner-instance.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--mode` | no | option | face or point: pick this mode first. |
| `--allow_owner_instance` | no | flag | Allow this on an instance slicer-cli did not start. |

#### `ui.assembly_view`

```
slicer-cli ui assembly_view [--select <value>] [--move <value>] [--dump <value>] [--allow_owner_instance]
```

Tags: `test` (**test-only**)

Test only: the assembly view's state: open, model (the engine's independent assembly model shown), its objects (name, instance positions, parts with filament and source prepare object / part) and the selection. --select N selects assembly object N like a click in the view; --move DX,DY,DZ then moves the selected instances by that many mm like a drag. Waits for the view's running operation first. Refused on the owner's instance unless --allow-owner-instance.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--select` | no | option | Select this assembly object (index) like a click in the view. |
| `--move` | no | option | DX,DY,DZ in mm: move the selected instances like a drag. |
| `--dump` | no | option | Write the prepare scene summary and the assembly scene to this .json file. |
| `--allow_owner_instance` | no | flag | Allow this on an instance slicer-cli did not start. |

#### `ui.camera`

```
slicer-cli ui camera [--look_from <value>] [--margin <value>] [--orthographic]
```

Tags: `test` (**test-only**)

Test only: point the 3D view's camera like turning and zooming it by hand: look from --look-from X,Y,Z (a direction from the target to the eye) and frame the selection with --margin (default 1.25; smaller is closer); --perspective / --orthographic pick the projection. Replies with the camera.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--look_from` | no | option | Direction X,Y,Z from the target toward the eye. |
| `--margin` | no | option | Framing margin factor (default 1.25). |
| `--orthographic` | no | flag | Orthographic projection. |

#### `ui.click`

```
slicer-cli ui click <button> [--allow_owner_instance]
```

Tags: `test` (**test-only**)

Test only: click a button of the project tab like the user, found by its Name or its automation name (e.g. a model card's title), a plugin list card by its title, or an item of a visible button's own menu by its Name (e.g. FilamentEdit_2 of the filament slot's ⋯ button). Never a button that sends to the printer. Dialogs the click opens are shown as for the user (answer them with ui.dialog_answer); with --answer the click's flow answers them instead. Refused on the owner's instance unless --allow-owner-instance.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `<button>` | yes | word (or `--button`) | The button's Name or automation name (the first visible, enabled match). |
| `--allow_owner_instance` | no | flag | Allow this on an instance slicer-cli did not start. |

#### `ui.context`

```
slicer-cli ui context [--object <value>] [--part <value>] [--at <value>] [--world <value>] [--row <value>] [--alt] [--drag_to <value>] [--drag_object <value>] [--expand <value>] [--screenshot <value>] [--choose <value>] [--keep_open] [--allow_owner_instance]
```

Tags: `test` (**test-only**)

Test only: a right click like the user's on the 3D view (--object N [--part V], or --at X,Y in view DIPs) or on an object list row (--row <Name>, e.g. ObjectRow_0, ObjectRow_0_1, ProcessPlate_0, or --row blank). --drag-to X,Y / --drag-object N makes it a right drag ending there. Replies with the menu shown (none when null) and the selection after it; --expand <item> opens a submenu, --screenshot <png> saves the window with the menu, --choose <item> clicks a row (item names: ContextMenu_<id>, e.g. ContextMenu_mirror_x). The menu closes afterwards unless --keep-open. When no menu is shown, "blocked" says why (reason tool_open with the open tool, busy, preview, closing; or no_menu: nothing offers one there). Refused on the owner's instance unless --allow-owner-instance.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--object` | no | option | Right-click the top of this object (scene index) in the 3D view. |
| `--part` | no | option | With --object: that part's top. |
| `--at` | no | option | Right-click this point of the 3D view: X,Y in DIPs from its top left. |
| `--world` | no | option | Right-click where this bed point X,Y,Z (mm) is drawn in the 3D view. |
| `--row` | no | option | Right-click this object list row by Name, or 'blank' for the list's empty area. |
| `--alt` | no | flag | Hold Alt at the press (a part is picked). |
| `--drag_to` | no | option | Drag with the right button to X,Y (view DIPs) before releasing. |
| `--drag_object` | no | option | Drag with the right button to the top of this object before releasing. |
| `--expand` | no | option | Open this submenu item before the screenshot. |
| `--screenshot` | no | option | Save the window with the open menu to this .png. |
| `--choose` | no | option | Click this menu item. |
| `--keep_open` | no | flag | Leave the menu open. |
| `--allow_owner_instance` | no | flag | Allow this on an instance slicer-cli did not start. |

#### `ui.cut_handles`

```
slicer-cli ui cut_handles
```

Tags: `read`

With the cut tool open: where its handles are on the 3D view (DIPs, for ui.view_click --at / --drag-to): the pivot, a point on each rotate ring that takes it (x, y, z), the grabber on the normal, and a spot of the plane where neither a ring nor the grabber is; plus the plane's rotation boxes.

#### `ui.device_filament`

```
slicer-cli ui device_filament [--head <value>] [--official] [--empty] [--picker] [--tab <value>] [--close] [--allow_owner_instance]
```

Tags: `test` (**test-only**)

Test only: open the device page's material settings window for a simulated head (Snapmaker PLA Matte, 0.4 mm nozzle) with this instance's preset lists; --official / --empty simulate RFID or empty heads; --picker also opens the filament picker and --tab user\|system shows a page; --close closes both. Sends nothing to any printer. Isolated instances only unless --allow-owner-instance.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--head` | no | option | Head 1-4 (default 1). |
| `--official` | no | flag | Simulate official (RFID) filament: the read-only card. |
| `--empty` | no | flag | Simulate an empty head. |
| `--picker` | no | flag | Also open the filament picker. |
| `--tab` | no | option | The picker page: user (user presets) or system (system presets). |
| `--close` | no | flag | Close the windows. |
| `--allow_owner_instance` | no | flag | Allow this on an instance slicer-cli did not start. |

#### `ui.dialog_answer`

```
slicer-cli ui dialog_answer <dialog> <button> [--allow_owner_instance]
```

Tags: `test` (**test-only**)

Test only: press a button of the open dialog by its Name (or, without one, its automation name). Buttons that send to the printer are never pressed. Dialogs the press opens are shown as for the user (answer them with ui.dialog_answer); with --answer the press's flow answers them instead. Refused on the owner's instance unless --allow-owner-instance.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `<dialog>` | yes | word (or `--dialog`) | The open dialog's Name (app.status shows it). |
| `<button>` | yes | word (or `--button`) | The button's Name. |
| `--allow_owner_instance` | no | flag | Allow this on an instance slicer-cli did not start. |

#### `ui.drag_control`

```
slicer-cli ui drag_control <control> [--from <value>] --to <value> [--dialog] [--allow_owner_instance]
```

Tags: `test` (**test-only**)

Test only: a left-button drag like the user's on a visible, enabled control found by its Name (e.g. a slider), from --from FX,FY to --to FX,FY given as fractions (0..1) of the control's width and height. Replies with the control's value when it has one. With --dialog the control is looked up in the open dialog (e.g. MixedFilamentMinimumRatio of MixedFilamentDialog). Refused on the owner's instance unless --allow-owner-instance.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `<control>` | yes | word (or `--control`) | The control's Name. |
| `--from` | no | option | Start: FX,FY fractions of the control's box (default 0.5,0.5). |
| `--to` | yes | option | End: FX,FY fractions of the control's box. |
| `--dialog` | no | flag | Look in the open dialog instead of the project tab. |
| `--allow_owner_instance` | no | flag | Allow this on an instance slicer-cli did not start. |

#### `ui.drop`

```
slicer-cli ui drop <path> [--allow_owner_instance]
```

Tags: `test` (**test-only**)

Test only: drop model files onto the 3D view like dragging them from Explorer (an empty scene opens them in this tab, a scene with a model asks Add / Replace / Open in new tab / Cancel). Replies at once; the prompt shows as for the user (ui.dialog_answer answers it). Refused on the owner's instance unless --allow-owner-instance.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `<path>` | yes | word (or `--path`) | The model file(s), separated by ';'. |
| `--allow_owner_instance` | no | flag | Allow this on an instance slicer-cli did not start. |

#### `ui.export_wait`

```
slicer-cli ui export_wait <path>
```

Tags: `test` (**test-only**)

Test only: wait for the STL export started from the menu and reply with its files.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `<path>` | yes | word (or `--path`) | The file or folder the export wrote to. |

#### `ui.filament_settings`

```
slicer-cli ui filament_settings [--slot <value>] [--tab <value>] [--list_screenshot <value>] [--close] [--allow_owner_instance]
```

Tags: `test` (**test-only**)

Test only: open the filament settings window of slot --slot (1-based) like the slot's Edit menu item, or switch the open window to it; show page --tab (0-based or the page name, e.g. Cooling) and reply with the slot and the page names; --close closes it. Refused on the owner's instance unless --allow-owner-instance.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--slot` | no | option | The filament slot to edit (1-based). |
| `--tab` | no | option | The page to show: 0-based or its name (Filament, Cooling, Setting Overrides, Advanced, Notes, Multimaterial). |
| `--list_screenshot` | no | option | Open the window's slot list, save the window with the open list to this .png, close the list. |
| `--close` | no | flag | Close the filament settings window. |
| `--allow_owner_instance` | no | flag | Allow this on an instance slicer-cli did not start. |

#### `ui.flatten_faces`

```
slicer-cli ui flatten_faces
```

Tags: `read`

With place on face open: its mode, the faces it offers (once computed) with their normal, area and a point on the 3D view where its own hit test takes them (DIPs, for ui.view_click --at; null when hidden from the camera), the hovered face and the highlighted triangle of the triangle mode.

#### `ui.get`

```
slicer-cli ui get <control> [--dialog]
```

Tags: `read`

Read a named control: text, value, enabled, visible, checked. Several matches are all listed.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `<control>` | yes | word (or `--control`) | The control's Name. |
| `--dialog` | no | flag | Look in the open dialog instead of the project tab. |

#### `ui.history`

```
slicer-cli ui history [--redo] [--allow_owner_instance]
```

Tags: `test` (**test-only**)

Test only: Undo (or Redo with --redo) like File > Undo / Ctrl+Z. Replies once the step is shown. Refused on the owner's instance unless --allow-owner-instance.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--redo` | no | flag | Redo instead of Undo. |
| `--allow_owner_instance` | no | flag | Allow this on an instance slicer-cli did not start. |

#### `ui.hover`

```
slicer-cli ui hover <card> [--leave] [--allow_owner_instance]
```

Tags: `test` (**test-only**)

Test only: the pointer onto a plugin list card, found by its title, as when the user hovers it: an animated cover (GIF, animated WebP) plays until the pointer leaves (--leave) or another card is hovered. Refused on the owner's instance unless --allow-owner-instance.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `<card>` | yes | word (or `--card`) | The card's title (its automation name; the first visible match). |
| `--leave` | no | flag | The pointer leaves the card instead. |
| `--allow_owner_instance` | no | flag | Allow this on an instance slicer-cli did not start. |

#### `ui.image_viewer`

```
slicer-cli ui image_viewer [--open <value>] [--titles <value>] [--index <value>] [--key <value>] [--zoom <value>] [--at <value>] [--move <value>] [--fit] [--actual] [--double_click <value>] [--click <value>] [--close] [--shot <value>] [--allow_owner_instance]
```

Tags: `test` (**test-only**)

Test only: the picture viewer over the main window (what ctx.ui.show_images opens). --open PATHS (separated by \|) opens it over the main window (any picture file: this is not the plugin call and its data-folder check), --titles the captions (\|), --index the first one; then, in this order: --key Escape\|Left\|Right\|Add\|Subtract\|D0\|D1 (as pressed), --zoom F (by this factor around the middle, or --at X,Y in viewer DIPs), --move DX,DY, --fit, --actual, --double-click X,Y, --click X,Y (a click of the left button at this viewer point through the window's hit test), --close; --shot saves the main window as on screen. Replies with the viewer's state (open, index, count, title, zoom percent, fitted, picture bounds, bounds, focus). Refused on the owner's instance unless --allow-owner-instance.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--open` | no | option | Pictures to show, separated by \|. |
| `--titles` | no | option | Their captions, separated by \|. |
| `--index` | no | option | The picture shown first (from 0). |
| `--key` | no | option | A key as pressed: Escape, Left, Right, Add, Subtract, D0, D1. |
| `--zoom` | no | option | Zoom by this factor (around --at, else the middle). |
| `--at` | no | option | X,Y in viewer DIPs for --zoom. |
| `--move` | no | option | DX,DY: move the picture (DIPs), as dragging it. |
| `--fit` | no | flag | Fit to the window. |
| `--actual` | no | flag | 1:1. |
| `--double_click` | no | option | X,Y: a double click on the picture at this viewer point (fit / 1:1). |
| `--click` | no | option | X,Y: a left click at this point of the viewer, through the window's hit test. |
| `--close` | no | flag | Close the viewer. |
| `--shot` | no | option | A .png of the main window as on screen (after the steps above). |
| `--allow_owner_instance` | no | flag | Allow this on an instance slicer-cli did not start. |

#### `ui.key`

```
slicer-cli ui key <key> [--ctrl] [--wait] [--release] [--allow_owner_instance]
```

Tags: `test` (**test-only**)

Test only: a key press like the user's on the control that has the keyboard focus (else the window), e.g. D2, NumPad3, Escape; --ctrl holds Ctrl; --wait waits the filament keys' 500 ms; --release also releases them. Refused on the owner's instance unless --allow-owner-instance.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `<key>` | yes | word (or `--key`) | The key (Avalonia Key name). |
| `--ctrl` | no | flag | Hold Ctrl. |
| `--wait` | no | flag | Wait 0.7 s and for the change the keys started. |
| `--release` | no | flag | Release the keys afterwards (key up) and wait for the move an arrow key applies on release. |
| `--allow_owner_instance` | no | flag | Allow this on an instance slicer-cli did not start. |

#### `ui.language`

```
slicer-cli ui language [--set <value>] [--allow_owner_instance]
```

Tags: `test` (**test-only**)

Test only: switch the UI language like choosing it in Preferences (the app follows at once, plugin popups included). Without --set: the current one and the choices. Refused on the owner's instance unless --allow-owner-instance.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--set` | no | option | The language code (en, zh_CN, zh_TW, ...). |
| `--allow_owner_instance` | no | flag | Allow this on an instance slicer-cli did not start. |

#### `ui.model_file_wait`

```
slicer-cli ui model_file_wait
```

Tags: `test` (**test-only**)

Test only: wait for the replace / reload / export / Fix model started from a menu to finish. Replies with the last Fix model notification text (repair_notice).

#### `ui.param_tip`

```
slicer-cli ui param_tip [--key <value>] [--screenshot <value>] [--allow_owner_instance]
```

Tags: `test` (**test-only**)

Test only: open the hover card of a sidebar parameter row (--key <option>) as the pointer resting on its label would and reply with its content; --screenshot <png> saves the window with the card. Selects the parameter page holding the row. The card closes afterwards. Refused on the owner's instance unless --allow-owner-instance.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--key` | no | option | The row id of an editable row: the option key on the process pages (layer_height, or a U1 switch row's u1tco_* key), fil<slot>_<key> on the filament pages. |
| `--screenshot` | no | option | Save the window with the open card to this .png. |
| `--allow_owner_instance` | no | flag | Allow this on an instance slicer-cli did not start. |

#### `ui.preferences`

```
slicer-cli ui preferences [--tab <value>] [--close] [--allow_owner_instance]
```

Tags: `test` (**test-only**)

Test only: open Preferences like the menu (or use the open one), show page --tab (0-3 or general / user / 3d / other) and reply with the page names; --close closes it. Changes nothing stored. Refused on the owner's instance unless --allow-owner-instance.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--tab` | no | option | The page to show: 0-3 or general, user, 3d, other. |
| `--close` | no | flag | Close the Preferences dialog. |
| `--allow_owner_instance` | no | flag | Allow this on an instance slicer-cli did not start. |

#### `ui.preset_menu`

```
slicer-cli ui preset_menu [--box <value>] [--expand <value>] [--screenshot <value>] [--choose <value>] [--keep_open] [--allow_owner_instance]
```

Tags: `test` (**test-only**)

Test only: open a sidebar preset box (--box FilamentPreset_<n> or ProcessPreset) like a click and reply with its grouped menu. --expand <label> opens a submenu, --screenshot <png> saves the window with the menu, --choose <label> clicks a row. The menu closes afterwards unless --keep-open. Refused on the owner's instance unless --allow-owner-instance.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--box` | no | option | The preset box: FilamentPreset_<n> or ProcessPreset. |
| `--expand` | no | option | Open the submenu with this label before the screenshot. |
| `--screenshot` | no | option | Save the window with the open menu to this .png. |
| `--choose` | no | option | Click the row with this label. |
| `--keep_open` | no | flag | Leave the menu open. |
| `--allow_owner_instance` | no | flag | Allow this on an instance slicer-cli did not start. |

#### `ui.render`

```
slicer-cli ui render <control> --path <value> [--open <value>]
```

Tags: `test` (**test-only**)

Test only: save one named control as a PNG as it is drawn now, also a control inside an open popup (the object list's search list ProcessObjectSearchFrame, a filament combo's list ObjectTreeFilamentList), which the window screenshot does not show.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `<control>` | yes | word (or `--control`) | The control's Name. |
| `--path` | yes | option | Target .png file. |
| `--open` | no | option | First open this combo box's list (its Name). |

#### `ui.rotate_rings`

```
slicer-cli ui rotate_rings [--angle <value>] [--fraction <value>]
```

Tags: `read`

With the Rotate tool or the cut tool open: its rotate rings on the 3D view (DIPs, for ui.view_click --at / --drag-to): the pivot, each ring's grabber, a point of each ring's plane at --angle (degrees from the ring's zero direction, default 90) and --fraction of its radius (default 1.05), the rings drawn now (axis, hovered or held) and the cursor tip.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--angle` | no | option | Degrees from each ring's zero direction for the reply's points (default 90). |
| `--fraction` | no | option | Fraction of the ring's radius for the reply's points (default 1.05). |

#### `ui.screenshot`

```
slicer-cli ui screenshot [<path>] [--viewport] [--dialog] [--timeout <value>]
```

Tags: `read`

Save what the user sees as a PNG: the app window with the 3D view, toolpaths, panels and cards (or the open dialog with --dialog); --viewport saves the 3D view only. The camera is not touched. Without a path it goes to the data root's screenshots folder.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `<path>` | no | word (or `--path`) | Target .png file (default: screenshots/<time>-<session>-<page>.png in the data root). |
| `--viewport` | no | flag | Only the 3D view of the prepare / preview page (also works while the window is minimized). |
| `--dialog` | no | flag | The open dialog's window instead of the main window. |
| `--timeout` | no | option | Seconds to wait for the frame and, in the preview, for the toolpaths (default 10). |

#### `ui.tower`

```
slicer-cli ui tower
```

Tags: `read`

The prime tower placeholder shown in the Prepare view: corner (with a drag not yet applied), configured corner, whether a move is still being applied.

#### `ui.tower_move`

```
slicer-cli ui tower_move --x <value> --y <value> [--wait] [--allow_owner_instance]
```

Tags: `test`, `mutating` (**test-only**; **changes the project or the app**)

Test only: drop the prime tower placeholder with its corner at --x, --y like the end of a left-button drag. Refused where the drag is refused. --wait: reply when the moves dropped so far are applied. Refused on the owner's instance unless --allow-owner-instance.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--x` | yes | option | Corner X on the plate (mm). |
| `--y` | yes | option | Corner Y on the plate (mm). |
| `--wait` | no | flag | Wait until the move is applied. |
| `--allow_owner_instance` | no | flag | Allow this on an instance slicer-cli did not start. |

#### `ui.tree`

```
slicer-cli ui tree [--under <value>] [--dialog] [--visible]
```

Tags: `read`

Named controls (optionally under one control), to find names for tests.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--under` | no | option | Only below the control with this Name. |
| `--dialog` | no | flag | List the open dialog instead of the project tab. |
| `--visible` | no | flag | Only visible controls. |

#### `ui.tree_click`

```
slicer-cli ui tree_click <target> [--ctrl] [--shift] [--double] [--allow_owner_instance]
```

Tags: `test` (**test-only**)

Test only: a left click like the user's on a row of the process card's object list (ObjectRow_1, ObjectRow_0_1, ProcessPlate_0, LayerRow_0_0, InstanceRow_0_1, ...) or a named control in it (ObjectName_1); --ctrl holds Ctrl, --shift holds Shift, --double makes it a double-click (on a name: rename in place). Replies with the selection. Refused on the owner's instance unless --allow-owner-instance.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `<target>` | yes | word (or `--target`) | The row's or control's Name. |
| `--ctrl` | no | flag | Hold Ctrl. |
| `--shift` | no | flag | Hold Shift. |
| `--double` | no | flag | A double-click. |
| `--allow_owner_instance` | no | flag | Allow this on an instance slicer-cli did not start. |

#### `ui.tree_search`

```
slicer-cli ui tree_search [--text <value>] [--pick <value>] [--close] [--allow_owner_instance]
```

Tags: `test` (**test-only**)

Test only: the object list's search box like the user: focus it, type --text, list the results it shows; --pick N then clicks result N (0-based). Refused on the owner's instance unless --allow-owner-instance.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--text` | no | option | The text to type (empty: list everything). |
| `--pick` | no | option | Click this result (0-based). |
| `--close` | no | flag | Close the list afterwards (Esc). |
| `--allow_owner_instance` | no | flag | Allow this on an instance slicer-cli did not start. |

#### `ui.type`

```
slicer-cli ui type <box> <text> [--enter] [--dialog] [--window <value>] [--allow_owner_instance]
```

Tags: `test` (**test-only**)

Test only: type text into a visible, enabled text box like the user (replacing its text), found by its Name, automation name or placeholder text (e.g. the home source search box "搜索模型"); --enter then presses Enter (a plugin box submits). With --dialog the box is looked up in the open dialog (e.g. Parameter_fil2_nozzle_temperature of FilamentSettingsDialog), with --window in a top-level window by its Name or title (e.g. a plugin's popup window, see ui.window). The text is set on the box itself: no window is activated and no key goes through the keyboard (tests never type with the real keyboard). Refused on the owner's instance unless --allow-owner-instance.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `<box>` | yes | word (or `--box`) | The text box's Name, automation name or placeholder text (the first visible, enabled match). |
| `<text>` | yes | word (or `--text`) | The text to put in the box. |
| `--enter` | no | flag | Press Enter after typing. |
| `--dialog` | no | flag | Look in the open dialog instead of the project tab. |
| `--window` | no | option | Look in this top-level window (Name or title) instead of the project tab. |
| `--allow_owner_instance` | no | flag | Allow this on an instance slicer-cli did not start. |

#### `ui.view_click`

```
slicer-cli ui view_click [--world <value>] [--at <value>] [--shift] [--alt] [--drag_to_world <value>] [--move_only] [--drag_to <value>] [--held_screenshot <value>] [--held_read <value>] [--hold_ms <value>] [--allow_owner_instance]
```

Tags: `test` (**test-only**)

Test only: a left click like the user's on the 3D view at --world X,Y,Z (mm, where that point is drawn) or --at X,Y (view DIPs): the pointer moves there, then presses and releases. --shift holds Shift, --alt holds Alt (a part is picked), --drag-to-world X,Y,Z drags with the left button to where that point is drawn before releasing (a move of the selection; replies once it is applied), --move-only only moves the pointer (a hover). Replies with the selection and, with the measure tool open, its selected features. Refused on the owner's instance unless --allow-owner-instance.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--world` | no | option | Click where this point X,Y,Z (mm) is drawn in the 3D view. |
| `--at` | no | option | Click this point of the 3D view: X,Y in DIPs from its top left. |
| `--shift` | no | flag | Hold Shift. |
| `--alt` | no | flag | Hold Alt. |
| `--drag_to_world` | no | option | Drag with the left button to where this point X,Y,Z (mm) is drawn before releasing. |
| `--move_only` | no | flag | Only move the pointer there (no press). |
| `--drag_to` | no | option | Drag with the left button to this point X,Y of the 3D view (DIPs) before releasing. |
| `--held_screenshot` | no | option | With a drag: save the window to this .png while the button is still held (after the last move). |
| `--held_read` | no | option | With a drag: text boxes (Names, comma separated) read while the button is still held; replied as held. |
| `--hold_ms` | no | option | With a drag: wait this many milliseconds with the button held before reading and the screenshot (a tooltip shows after 500 ms). |
| `--allow_owner_instance` | no | flag | Allow this on an instance slicer-cli did not start. |

#### `ui.window`

```
slicer-cli ui window [--name <value>] [--move <value>] [--size <value>] [--shot <value>] [--desktop <value>] [--close] [--allow_owner_instance]
```

Tags: `test` (**test-only**)

Test only: the app's top-level windows (name, title, screen position and size in pixels, visible, owner, modal). --name picks one; --move X,Y moves it (screen pixels, like dragging its title bar); --size WxH resizes it; --shot saves it alone as a PNG; --desktop saves the main window and its visible owned windows as they stand on the screen (their union, grey elsewhere); --close closes the named window like its close button (never the main window). Refused on the owner's instance unless --allow-owner-instance.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--name` | no | option | The window's Name (or title). |
| `--move` | no | option | X,Y: new screen position of the named window. |
| `--size` | no | option | WxH: new size of the named window in screen pixels (like dragging its lower right corner; not below its minimum size). |
| `--shot` | no | option | A .png of the named window alone. |
| `--desktop` | no | option | A .png of the main window with its owned windows where they are on screen. |
| `--close` | no | flag | Close the named window like its close button (an owned window only). |
| `--allow_owner_instance` | no | flag | Allow this on an instance slicer-cli did not start. |

### Group `update`

In-app updates: this copy's version, checking, downloading and installing the latest release.

#### `update.check`

```
slicer-cli update check [--manual]
```

Tags: `read`, `network`

Read the latest release like "Check for updates" (with --manual) or the automatic check.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--manual` | no | flag | As "Check for updates": a skipped version is still reported. |

#### `update.download`

```
slicer-cli update download
```

Tags: `test`, `mutating`, `network` (**test-only**; **changes the project or the app**)

Download the latest release's changed files into the update folder (waits until done). Test only: isolated instances.

#### `update.install`

```
slicer-cli update install [--restart] [--on_close]
```

Tags: `test`, `destructive` (**test-only**; **changes the project or the app**)

Install the downloaded update: --restart closes the app like "Restart and update" (the updater applies it and starts the new version), --on-close like "Update when I close". Test only: isolated instances.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--restart` | no | flag | Close now and start the new version. |
| `--on_close` | no | flag | Install when the app is closed. |

#### `update.prepare`

```
slicer-cli update prepare
```

Tags: `read`, `network`

Check, then work out how the latest release installs: in place (files to download, bytes) or only from the release page (and why).

#### `update.status`

```
slicer-cli update status
```

Tags: `read`

This copy's version, whether it can be updated in place (installed release, writable folder), a downloaded update and an install planned for the exit.

### Group `view`

Pages (tabs), the 3D view's camera and off-screen pictures.

#### `view.camera`

```
slicer-cli view camera
```

Tags: `read`

The 3D view's camera as the user left it, read only: backward (unit direction from the target toward the eye), screen right and up, target (mm), distance (eye to target, mm), zoom (physical pixels per mm at the target), perspective or orthographic, and the view's size in physical pixels. An assistant uses it to line a photo up with the model as the user turned it.

#### `view.render`

```
slicer-cli view render <path> [--object <value>] [--from <value>] [--size <value>] [--background <value>] [--paint <value>] [--part <value>]
```

Tags: `read`

Draw the model off screen into a PNG from a fixed side (front, back, left, right, top, bottom, iso), with its colour paint, without touching the user's camera or window (works while minimized). Orthographic, flat light from the viewer, transparent background. Replies with the picture's projection (pixel = (dot(p - center, right), dot(p - center, up)) / mm_per_pixel from the image centre, up is up), so a picture can be matched to the mesh. The engine's scene: a move not synchronised yet is not in it.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `<path>` | yes | word (or `--path`) | Target .png file. |
| `--object` | no | option | Only this object (instance 0); default: every object. |
| `--from` | no | option | front (-Y), back (+Y), left (-X), right (+X), top (+Z), bottom (-Z) or iso (front right above); default iso. |
| `--size` | no | option | Width x height in pixels, e.g. 800x800 (default 800x800, at most 4096 each). |
| `--background` | no | option | Background colour #RRGGBB (default transparent). |
| `--paint` | no | option | Draw this paint instead of the part's own (a file like object.paint_set takes: one filament number per triangle) on the part --object / --part names; the model is not changed. For a preview of a paint before it is written. |
| `--part` | no | option | With --paint: the part (as object.paint_set); may be left out when the object has one model part. |

#### `view.tab`

```
slicer-cli view tab <tab>
```

Tags: `mutating` (**changes the project or the app**)

Select a notebook tab (home, prepare, preview, device, project, calibration) like clicking it.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `<tab>` | yes | word (or `--tab`) | home \| prepare \| preview \| device \| project \| calibration |

<!-- END COMMAND REFERENCE -->
