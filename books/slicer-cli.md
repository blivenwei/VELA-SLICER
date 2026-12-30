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
slicer-cli instance start --data-dir <new folder> [--model <file>] [--idle-exit <minutes>] [--real-printer]
slicer-cli instance stop --data-dir <same folder>
```

- `instance start` starts `Vela.Desktop.exe` from slicer-cli's folder on that data folder, with command-line control on,
  and replies once the app answers (`data_root`, `pid`, `session` of its first tab). The data folder is created if it does
  not exist; it starts with default settings. It refuses the default data folder (your own) and a folder another app already
  runs on.
- If the app ends before it answers (for example `--model` with a file of a kind it cannot open), `instance start` replies at
  once with `start_failed` and what the app wrote about the failure, such as `The app exited with code 1. Unsupported: This
  startup format is not implemented.` The instance shows no message box for it.
- A copy of the app under the temporary folder (`%TEMP%`, `$TMPDIR`) with its data folder inside that copy does not start
  as a test instance. The app would ask whether to continue from a folder that may be cleaned up; a test instance is not
  asked, it ends with exit code 1, and the reply carries the text of that question. Put the copy or the data folder
  somewhere else.
- The instance is a test instance. It stays behind your other windows and does not take the focus. Its windows have no
  taskbar button and are not in Alt+Tab, so it is not mistaken for your own app; click one of its windows to bring it to the
  front. While one of its windows is active, the title bar says "Test instance started by slicer-cli. It may close by
  itself."
- A test instance reaches no real printer. A printer address in its data folder that is not this computer reads as "no
  printer configured" and the file is left as it is; the address dialog does not accept such an address; plugin printers
  are not connected; a saved Snapmaker sign-in is not read. A printer on this computer (`127.0.0.1`, `localhost`: a
  simulator) works as usual. `--real-printer` on `instance start` allows real printers for that one instance: use it only
  for a test that needs the printer, since whatever the instance sends then reaches it.
- `--real-printer` is a flag like every other (see [Command line syntax](#command-line-syntax)): `--real-printer=false` is
  the same as leaving it out, and a value that is neither `true` nor `false` is a usage error. So is a word too many:
  `--real-printer false` is the flag and the word `false`, because a flag never takes the next word. After a usage error
  (exit code 1, a wrong `--idle-exit` included) no app has been started and no data folder made.
- `slicer-cli status` says what an instance is: `test_instance` is true for an instance started by `instance start`,
  `real_printer` is false unless it was started with `--real-printer`. A script that drives an instance checks both before
  its first other command.
- `--model <file>` opens that file at start.
- `--idle-exit <minutes>`: an instance that receives no command for this long quits by itself (default 30; `0` = never).
  A forgotten instance does not run for ever.
- `instance stop` closes only an app that slicer-cli started on that folder, and only when it is idle and has no unsaved
  changes. A tab with unsaved changes answers `needs_answer`: close it first with `project close --discard` (closing the last
  tab quits the app; a later `instance stop` then answers `not_started_here` because the app is gone).
- `instance stop` checks that the command endpoint is served by the very process `instance start` started (Windows asks the
  pipe, macOS and Linux the socket's peer). The record of the start is a file in the data folder: stop the instance before
  deleting the folder. Without the folder `instance stop` answers `data_dir_missing` and stops nothing; the instance then
  quits after its `--idle-exit` minutes.
- Delete the data folder yourself when you no longer need it (after `instance stop`).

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
- `--flag` and `--flag=true` mean yes; `--flag=false` means no, the same as leaving the flag out. Upper and lower case are the
  same (PowerShell turns `--discard=$false` into `--discard=False`). Any other value (`=0`, `=1`, `=yes`, `=no`, nothing after
  the `=`) is a usage error, and the command does nothing. The same holds for a flag in the `args` of a
  [test scenario](#scenario-tests).
- Options every command accepts besides its own: `--session <id>` (which tab, see below) and `--answer <Dialog>=<Button>`
  (see [Dialogs and questions](#dialogs-and-questions)). Options slicer-cli handles itself: `--data-dir`, `--human`,
  `--help`. An option the command does not know is a usage error, and so is a word too many. `--help` never runs the
  command.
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

Commands that change a project or need its 3D view act only on the tab in front, because that is the only tab the user can
work in; for another tab they answer exit code 5 with `session_inactive`. `project select --session <id>` puts that tab in
front, exactly as a click on the tab does, and replies with every tab (`sessions`, each with `active`), the tab now in front
(`active_session`), the one that was in front (`previous_session`) and whether that changed (`changed`). The app's window is
not brought to the front of the desktop. Where a click on the tab would do nothing the command is refused and says why: a
dialog is open (`blocked_by_dialog`), another window of the app or the picture viewer is open (`blocked_by_window`), values
are typed in the sidebar but not submitted (`pending_edits`), or a tab is just closing (exit code 2). A project
that is busy with a task does not stop the command, as it does not stop the click.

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

One question is the exception, because the app asks it after the change is already made. When a cut leaves a part with
open edges, the app asks whether to repair it now (dialog `CutRepairQuestion`, buttons `CutRepairQuestionYes` and
`CutRepairQuestionNo`). `object cut` never stops for this question: stopping would withhold the reply of a cut that is
done. Without an answer the question counts as No. The cut stays as it is, and the reply says so (`repair.question` is
`no`) and lists the open edges of every object the cut made (`results`). Only
`--answer CutRepairQuestion=CutRepairQuestionYes` repairs within the command. The cut and its repair are one undo step, as
for the user: the reply's `undo_steps` is 1, also when `revision` is two above `revision_before` (the document counts the
repair as a change of its own; in a complete project also when no part could be repaired). `undo_steps` is 2 only when the
two could not be made one step (the history was changed in between; or, in a complete project, the engine no longer holds
the snapshot of the state before the cut). An answer given
for the question when no part has open edges is left unused, like an answer for any dialog that does not open. There is no command of its own for
the repair; to repair later, choose Fix model from the object's menu:
`slicer-cli ui context --object <N> --choose ContextMenu_fix_model`, then `slicer-cli ui model_file_wait` (both test-only
commands).

The cut has a second question, asked before anything is changed. When the object carries paint (colour, supports, seam or
fuzzy skin), Perform cut first asks "Painting may change" (dialog `CutPaintQuestion`, buttons `CutPaintQuestionYes` and
`CutPaintQuestionNo`; No is the default button). `object cut` treats it as any question, and says in words what became of
the cut:

- without the answer the command stops before the click: exit code 5, `needs_answer`, a message that begins "Nothing was
  cut", `detail.applied` is `false` and `detail.given` is `null`;
- with `--answer CutPaintQuestion=CutPaintQuestionNo` the object stays as it is and the cut tool stays open. The reply is
  the one an answer that stops its command gets elsewhere (`project close` after `UnsavedCancel`): exit code 5,
  `needs_answer`, the message "Nothing was cut: the question about the painting (CutPaintQuestion) was answered No. ...";
  `detail.given` is `CutPaintQuestionNo`;
- only `--answer CutPaintQuestion=CutPaintQuestionYes` cuts.

`object cut --preview_only` does not click Perform cut and needs no answer.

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
- `object mesh_replace` puts a changed mesh back into the part (same coordinates as `mesh_export`). It stays the same part: its
  place in the assembly view, a pose set there and its membership in an explosion plan are kept.
- Within its object the replaced part lands where the file says on all three axes, and the object's other parts do not move
  against it. When the new mesh changes the object's lowest point, the whole object is put back on the bed (all its parts
  together), as *Replace with STL* in the right-click menu does; the assembly view is not moved by that.

### Add a support blocker box

`object part_add` adds a part to an object as the right-click menu's *Add part*, *Add negative part*, *Add modifier*,
*Add support blocker* and *Add support enforcer* rows do. A primitive appears beside the object; `object scale --part` and
`object move --part` then give it its size and its place. This example puts a 10 x 10 x 4 mm support blocker with the centre
of its box at the world point 100, 100, 22 (the cube stands at 90 to 110 mm in X and Y):

```powershell
slicer-cli object part_add --object 0 --type support_blocker --shape cube
slicer-cli object scale --object 0 --part 1 --size '10,10,4'
slicer-cli object move --object 0 --part 1 --to '100,100,22'
slicer-cli object list
```

The first and the last reply:

```
{"v":1,"ok":true,"exit":0,"data":{"object":0,"instance":0,"parts":[{"part":1,"name":"Generic-Cube","filament":-1,"type":"support_blocker","shown":{"min":[110,90,0],"max":[137,117,27],"size":[27,27,27]}}],"parts_now":2,"undo_steps":1,"revision_before":2,"revision":3,"transforms_pending":false,"can_undo":true,"ms":297}}
{"v":1,"ok":true,"exit":0,"data":{"objects":[{"index":0,"id":1,"name":"cube.stl","filament":1,"parts":[{"name":"cube.stl","filament":1,"type":"model_part","shown":{"min":[90,90,0],"max":[110,110,20],"size":[20,20,20]}},{"name":"Generic-Cube","filament":-1,"type":"support_blocker","shown":{"min":[95,95,20],"max":[105,105,24],"size":[10,10,4]}}],"instances":1,"plate":0,"plate_origin":[0,0],"min":[90,90,0],"max":[110,110,20],"inside_bed":true,"shown":{"min":[90,90,0],"max":[110,110,20],"size":[20,20,20]}}],"bed":[0.5,1,270.5,271],"transforms_pending":true}}
```

- `part` in the `part_add` reply is the number `--part` takes. `shown` is the part's box in world mm, in this reply and in
  `object list` (where the object has a `shown` box of its own); the replies of `object scale` and `object move` give the
  box as `min`, `max` and `size`.
- In PowerShell a list with commas needs quotes (`'10,10,4'`): without them PowerShell passes it as several words.
- Parts stay sorted by kind: model parts, negative parts, modifiers, support blockers, support enforcers. Adding a part of an
  earlier kind moves the later ones up by one, so read the numbers again from the reply or from `object list`.
- `--path "<file>[,<file>...]"` adds model files instead of a primitive, each file as one part. The coordinates of such a
  file are not world coordinates. For an object read from one model file they are the coordinates of that model file: a box
  drawn around a feature of the model file lands on that feature wherever the object stands, and is turned and scaled with
  it. [`object.part_add`](#objectpart_add) gives the exact rule.
- The add is one undo step: `edit undo` right after it removes the part again.

### Copy an object to a new plate in another filament

`plate add` adds a plate as the *Add plate* button does, `object duplicate` copies objects as the object menu's *Clone* does,
and `param set extruder --object` sets an object's filament like the filament box of its row in the object list. This example
copies the cube, puts the copy in the middle of a new plate named "Blue copy" and gives it filament 2:

```powershell
$plate = (Invoke-Slicer plate add).plate
Invoke-Slicer plate rename $plate.index 'Blue copy' | Out-Null
$copy = (Invoke-Slicer object duplicate --objects 0).created[0]
$x = $plate.origin[0] + 135
$y = $plate.origin[1] + 135
Invoke-Slicer object move --object $copy.object --to "$x,$y," --wait | Out-Null
Invoke-Slicer param set extruder 2 --object $copy.object | Out-Null
slicer-cli plate list
```

```
{"v":1,"ok":true,"exit":0,"data":{"plates":[{"index":0,"name":"","active":true,"locked":false,"origin":[0,0],"objects":[0],"slice":"none"},{"index":1,"name":"Blue copy","active":false,"locked":false,"origin":[324,0],"objects":[1],"slice":"none"}],"transforms_pending":false}}
```

- A new plate is empty and the active plate stays the active one. A plate's `origin` is where its bed sits in world
  coordinates, and an object is on the plate whose bed it stands on: the origin plus a point of the bed (here 135, 135, about
  the middle of the 270 mm bed) is the world point `object move --to` takes.
- `object duplicate` puts the copies on the active plate and replies with each new object's number (`object`), its plate and
  its box (`min`, `max`); here `"created":[{"object":1,"name":"cube.stl","from":0,"instances":1,"plate":0,"plate_origin":[0,0],"min":[69,90,0],"max":[89,110,20],"inside_bed":true}]`.
  `--count <n>` makes several copies of each object and `--arrange` arranges the active plate afterwards;
  [`object.duplicate`](#objectduplicate) says where a copy lands without it.
- With `--wait`, `object move` replies after the engine has the move. Without it the reply comes at once, and while
  `transforms_pending` is true `plate list` and the `min`, `max` and `plate` of `object list` still give the old place; an
  object's `shown` box in `object list` is where it is drawn in either case.
- `param set extruder <n> --object <i> --part <j>` sets the filament of one part, and `0` there gives the part its object's
  filament again. `filament colors` lists the numbers.
- `edit undo` takes the commands back step by step (a move in two directions is two steps; the reply's `steps` says how
  many), and `edit undo --wait` replies after the engine has the result.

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
it waits for the toolpaths to be on screen (exit 2 `preview_not_drawn` when they do not come); a plate without a current slice
shows its translucent models there, and so does the picture. For the toolpaths, slice and wait for the preview first:

```powershell
$op = (Invoke-Slicer slice run).op
Invoke-Slicer wait --op $op --timeout 600 | Out-Null
slicer-cli view tab preview
slicer-cli wait --preview --op $op --plate 0 --timeout 120
slicer-cli ui screenshot "$PWD\preview.png" --timeout 60
```

While the cut tool is open, so also after `object cut --preview_only`, the 3D view draws the object being cut alone, as it
does for a person: the other objects and the wipe tower are hidden and a click does not reach them, and when the project
holds more than that one object the app shows the warning "Only the object being edited is visible." until the tool
closes. A `ui screenshot` taken then shows that object only. The `panel` in the reply of `object cut` says so:
`only_cut_object_shown` is true and `meshes_hidden` counts the meshes that are not drawn. Closing the tool, however it
closes, shows everything again. `view render` draws from the model, not from the 3D view, and is not affected.

Only the plate the object stands on is drawn meanwhile, and it becomes the active plate. So `object cut` on an object of
another plate changes the active plate, and neither closing the tool nor `edit undo` changes it back: run `plate select`
before the next command that works on the active plate, such as `slice run`.

Other tools leave things out of a `ui screenshot` too: a painting tool draws the model parts of the painted object and no
plate, the text tool on a part draws its object and that object's plate, and measure, assemble and mesh boolean draw only
the parts that take part.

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
| `slicer-cli instance start --data-dir <folder> [--model <file>] [--idle-exit <minutes>] [--real-printer]` | Start an isolated instance (see [Isolated instances](#isolated-instances-for-scripts)). |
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

107 commands in 20 groups (35 of them test-only).

| Group | Commands |
|---|---|
| [`agent`](#group-agent) | [`action`](#agentaction), [`list`](#agentlist), [`start`](#agentstart), [`status`](#agentstatus) |
| [`app`](#group-app) | [`commands`](#appcommands), [`quit`](#appquit), [`status`](#appstatus), [`version`](#appversion) |
| [`diag`](#group-diag) | [`export`](#diagexport) |
| [`edit`](#group-edit) | [`redo`](#editredo), [`undo`](#editundo) |
| [`filament`](#group-filament) | [`colors`](#filamentcolors) |
| [`log`](#group-log) | [`tail`](#logtail) |
| [`object`](#group-object) | [`assemble`](#objectassemble), [`cut`](#objectcut), [`delete`](#objectdelete), [`duplicate`](#objectduplicate), [`interference`](#objectinterference), [`list`](#objectlist), [`mesh_export`](#objectmesh_export), [`mesh_replace`](#objectmesh_replace), [`mirror`](#objectmirror), [`move`](#objectmove), [`paint_get`](#objectpaint_get), [`paint_set`](#objectpaint_set), [`part_add`](#objectpart_add), [`rotate`](#objectrotate), [`scale`](#objectscale), [`stretch`](#objectstretch), [`transform`](#objecttransform) |
| [`op`](#group-op) | [`wait`](#opwait) |
| [`param`](#group-param) | [`diff`](#paramdiff), [`get`](#paramget), [`schema`](#paramschema), [`set`](#paramset) |
| [`plate`](#group-plate) | [`add`](#plateadd), [`list`](#platelist), [`rename`](#platerename), [`select`](#plateselect) |
| [`plugin`](#group-plugin) | [`install`](#plugininstall) |
| [`preset`](#group-preset) | [`get`](#presetget), [`list`](#presetlist), [`select`](#presetselect) |
| [`printer`](#group-printer) | [`camera`](#printercamera), [`filaments`](#printerfilaments), [`status`](#printerstatus) |
| [`project`](#group-project) | [`close`](#projectclose), [`info`](#projectinfo), [`open`](#projectopen), [`save`](#projectsave), [`select`](#projectselect) |
| [`selection`](#group-selection) | [`get`](#selectionget), [`set`](#selectionset) |
| [`slice`](#group-slice) | [`cancel`](#slicecancel), [`export`](#sliceexport), [`result`](#sliceresult), [`run`](#slicerun), [`status`](#slicestatus) |
| [`tco`](#group-tco) | [`get`](#tcoget), [`set`](#tcoset) |
| [`ui`](#group-ui) | [`activation_probe`](#uiactivation_probe), [`answer_export`](#uianswer_export), [`answer_model_file`](#uianswer_model_file), [`assemble`](#uiassemble), [`assembly_view`](#uiassembly_view), [`camera`](#uicamera), [`click`](#uiclick), [`context`](#uicontext), [`cut_handles`](#uicut_handles), [`device_filament`](#uidevice_filament), [`dialog_answer`](#uidialog_answer), [`drag_control`](#uidrag_control), [`drop`](#uidrop), [`export_wait`](#uiexport_wait), [`filament_settings`](#uifilament_settings), [`flatten_faces`](#uiflatten_faces), [`get`](#uiget), [`history`](#uihistory), [`hover`](#uihover), [`image_viewer`](#uiimage_viewer), [`key`](#uikey), [`language`](#uilanguage), [`model_file_wait`](#uimodel_file_wait), [`param_search`](#uiparam_search), [`param_tip`](#uiparam_tip), [`preferences`](#uipreferences), [`preset_menu`](#uipreset_menu), [`render`](#uirender), [`rotate_rings`](#uirotate_rings), [`screenshot`](#uiscreenshot), [`select`](#uiselect), [`tower`](#uitower), [`tower_move`](#uitower_move), [`tree`](#uitree), [`tree_click`](#uitree_click), [`tree_search`](#uitree_search), [`type`](#uitype), [`view_click`](#uiview_click), [`window`](#uiwindow) |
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

State of every project tab: busy, open dialog, tool, tab, project, plates and their slice state. Also whether the app is a test instance and whether it may reach real printers.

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
slicer-cli edit redo [--steps <value>] [--wait]
```

Tags: `mutating` (**changes the project or the app**)

Redo like Ctrl+Y (one step, or --steps n). Replies once the steps are shown; "redone", "transforms_pending", "notice" and --wait as edit.undo.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--steps` | no | option | How many steps (default 1, at most 100). |
| `--wait` | no | flag | Also synchronise with the engine (object.list's min / max and plate.list are current afterwards). |

#### `edit.undo`

```
slicer-cli edit undo [--steps <value>] [--wait]
```

Tags: `mutating` (**changes the project or the app**)

Undo like Ctrl+Z (one step, or --steps n). Replies once the steps are shown, with the revision and what can still be undone or redone. "transforms_pending": true means the app still holds a move, rotation or scale the engine does not have (a step of such a change is undone in the app only, the revision stays): object.list's min / max and plate.list's objects lag until the app synchronises; --wait synchronises before the reply. "undone" counts the steps that ran. "notice" is what the status line says about the last step tried, null when it ran whole: a step the engine could only take part of (the project then shows what the engine holds), moves the engine refused (the object is back where it was; when they had to go to the engine before the step, the step did not run), or why a further step did not run.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--steps` | no | option | How many steps (default 1, at most 100). |
| `--wait` | no | flag | Also synchronise with the engine (object.list's min / max and plate.list are current afterwards). |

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

Objects on the plate: list, move, scale, rotate, mirror, batch transform, duplicate, interference check, stretch, cut, add a part (modifier, support blocker, ...), mesh and colour paint.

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

#### `object.cut`

```
slicer-cli object cut --object <value> [--reset] [--mode <value>] [--rotation <value>] [--height <value>] [--movement <value>] [--shift <value>] [--groove_depth <value>] [--groove_width <value>] [--groove_flap_angle <value>] [--groove_angle <value>] [--groove_depth_tolerance <value>] [--groove_width_tolerance <value>] [--cut_to_parts] [--keep <value>] [--upper <value>] [--lower <value>] [--preview_only]
```

Tags: `mutating` (**changes the project or the app**)

Cut like the tool: select the object, open Cut, then, each only when given and in this order: pick the mode (--mode planar\|dovetail), click Reset (--reset), type the Rotation boxes (--rotation X,Y,Z degrees), Height (--height: the plane centre's world Z, horizontal planes only) and Movement (--movement mm along the plane's normal), in Dovetail mode drag the second grabber (--shift mm along the plane's own X axis) and type the groove's boxes (--groove_depth, --groove_width and the two tolerances in mm, --groove_flap_angle and --groove_angle in degrees; a typed value is kept inside the box's range and keeps its digits, the box shows it in its format), tick the After cut boxes (--cut_to_parts, --keep upper\|lower\|both, --upper / --lower keep\|place\|flip for Keep orientation, Place on cut, Flip), then click Perform cut (one undo step; replies when the cut model is shown, with the objects as object.list gives them). A painted object (colour, supports, seam or fuzzy skin) is cut only after the question "Painting may change" is answered: give --answer CutPaintQuestion=CutPaintQuestionYes to cut, or CutPaintQuestion=CutPaintQuestionNo to leave it; with No, and without the answer (then before the click), the command is refused with needs_answer, says that nothing was cut and leaves the tool open (detail.given is the answer it was given, null for none). Perform cut closes the tool before it cuts: after the click the tool is closed whether the cut was done, cancelled or refused by the engine (cut_refused); a command that stops before the click leaves it open. The reply's results lists every object the cut made with the open edges of its parts (open_edges, 0 for a closed mesh). When a part has open edges the app asks whether to repair it now: the command answers No unless it is given --answer CutRepairQuestion=CutRepairQuestionYes, and never stops for this question (the cut is done by then). The reply's repair tells what happened: question is not_needed (no open edges), unavailable (this system or engine cannot repair, nothing was asked), no or yes; after yes come repaired and failed (name, reason), or error, and results counted again after the repair (a failed or cancelled repair leaves the cut as it is). The cut and its repair are one undo step: the reply's undo_steps is 1, also when revision is two above revision_before (2 only when the two could not be made one step, e.g. the history was changed in between). To repair later use Fix model of the object's menu (ui context --object N --choose ContextMenu_fix_model, then ui model_file_wait). What is not given stays as the panel shows it. The panel of a project tab keeps from one use to the next, until the tab is closed: the mode, the After cut boxes, Cut to parts and the groove's two tolerances, for every object; the groove's depth, width and two angles only while the same object, not moved or changed, is opened again (another object takes them from its own size). --reset puts them back, so a script that must not depend on what was done before gives --mode and --reset. A step the panel would not let the user take (a greyed box, a move that would take the plane off the object) is refused and nothing is cut. In Dovetail mode the groove is checked against the model, which the app prepares in the background after every change of the model (a moment for a large one): the command waits for that, up to 30 s, before it reads the panel or cuts; if it does not come in time the command fails with timeout, nothing is cut and the tool stays open (the panel's plane_valid is then null: not known yet). If that preparation itself failed the command fails with picker_failed and the preparation's own error: trying again on the same model does not help. --preview_only stops before Perform cut and leaves the tool open; the reply's panel tells what it shows (the validation text, whether Perform cut is available). While the tool is open (so after --preview_only) the 3D view draws the object being cut alone, on its plate, which becomes the active plate and stays it afterwards: the other objects, the other plates and the wipe tower are hidden and cannot be clicked, a screenshot taken then shows that object only, and when the project holds more than this one object a warning says "Only the object being edited is visible."; the panel's only_cut_object_shown is true and meshes_hidden counts the meshes not drawn. Closing the tool, however it closes, shows everything again.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--object` | yes | option | Object index (object.list). |
| `--reset` | no | flag | Click Reset once the mode is picked: the plane back to the centre, both halves kept, A placed on its cut, B keeping its orientation, Cut to parts off; in Dovetail mode also the groove's depth, width and angles from the object's size and both tolerances 0.1 (in Planar mode Reset leaves the groove as it is). |
| `--mode` | no | option | planar or dovetail (default: the mode the panel shows; Planar in a new project tab). |
| `--rotation` | no | option | X,Y,Z: the Rotation boxes in degrees. |
| `--height` | no | option | The plane centre's world Z in mm (horizontal planes only). |
| `--movement` | no | option | Move the plane along its normal by this many mm. |
| `--shift` | no | option | Dovetail: move the plane along its own X axis by this many mm (the second grabber). |
| `--groove_depth` | no | option | Dovetail: the groove's depth in mm. |
| `--groove_width` | no | option | Dovetail: the groove's width in mm. |
| `--groove_flap_angle` | no | option | Dovetail: the flap angle in degrees (30 to 120). |
| `--groove_angle` | no | option | Dovetail: the groove angle in degrees (0 to 15). |
| `--groove_depth_tolerance` | no | option | Dovetail: the depth tolerance in mm (0 to 2). |
| `--groove_width_tolerance` | no | option | Dovetail: the width tolerance in mm (0 to 2). |
| `--cut_to_parts` | no | flag | Tick Cut to parts (Planar mode): the halves stay parts of one object. |
| `--keep` | no | option | upper, lower or both: the halves kept. |
| `--upper` | no | option | keep, place or flip: Object A after the cut (Keep orientation, Place on cut, Flip). |
| `--lower` | no | option | keep, place or flip: Object B after the cut. |
| `--preview_only` | no | flag | Leave the panel open with the plane and the colours; do not cut. |

#### `object.delete`

```
slicer-cli object delete --objects <value>
```

Tags: `mutating` (**changes the project or the app**)

Delete objects like selecting their rows and pressing Delete: one undo step. The objects after them move up in the list (indices change).

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--objects` | yes | option | The objects: indices and ranges, e.g. 1,3,5-9, or all. |

#### `object.duplicate`

```
slicer-cli object duplicate --objects <value> [--count <value>] [--arrange]
```

Tags: `mutating` (**changes the project or the app**)

Copy objects like the object menu's Clone (Ctrl+K): each object is copied --count times with its parts, filaments, settings, paint and instances; the copies are new objects at the end of the list. One undo step, whatever the number. The copies go on the ACTIVE plate, wherever the source stands (plate.select first to put them on another plate). Without --arrange nothing else moves, and where a copy lands depends on the project. Model-mode project: a copy of one object goes beside its source, to the nearest free place of a grid that starts at the source and steps by the source's size plus 1 mm in X and in Y (a source on another plate than the active one: the grid starts at the middle of the active plate's bed); several objects copied together move as one group, and every copy of the group gets the same place, so with --count above 1 the copies of one source lie on top of each other: give --arrange or move them. Complete 3MF project: each copy is placed like an added model, in the middle of the active plate's bed when the plate is empty, else at a free place among the objects on it, not relative to its source. A copy may lie outside the bed when the plate is full ("inside_bed" says so). With --arrange (the dialog's "Auto arrange plate after cloning") the active plate is arranged afterwards: every object on it may move, and an object that finds no place is put beside the plates and listed in "not_placed" (object, name, why). The reply lists every new object: its index, its name, the object it copies ("from"; null when two of the sources have the same name and parts), its plate and plate_origin and its world box (min, max) as object.list gives them, so object.move can take it from there. Afterwards the app's clipboard holds the sources, as after the menu row; the selection is the sources in a model-mode project and the last copies in a complete project. Refused where the row is not offered: a busy project, an open dialog, another view than Prepare, the assembly view, an open tool (the Move / Rotate / Scale panel may stay open), a source on a locked plate, a locked active plate.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--objects` | yes | option | The objects: indices and ranges, e.g. 1,3,5-9, or all. |
| `--count` | no | option | Copies of each object: 1 to 1000 (default 1). |
| `--arrange` | no | flag | Arrange the active plate afterwards (every object on it may move). |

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

Objects: name, parts (type: model_part, negative_volume, modifier, ...; "shown": the box each is drawn in), filament, plate (and plate_origin: where its bed sits in world coordinates), world bounding box (min, max) and whether it is inside the bed. Two boxes per object: "shown" (min, max, size) is the box the object's model parts are drawn in now, with the moves the app still holds; "min" / "max", "plate", "plate_origin" and "inside_bed" are the engine's scene. While "transforms_pending" is true the engine's values lag: they do not have a move, rotation or scale made without --wait, nor an undo or redo of one. A command with --wait (object.move --wait, edit.undo --wait) synchronises, and both boxes agree afterwards; left alone, the app synchronises 2 s after the last such change when nothing else runs. "filament": the filament an object prints with; a model part's own filament, else its object's; a modifier's own filament, else -1 (it changes none); -1 for the other part types.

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

#### `object.part_add`

```
slicer-cli object part_add --object <value> --type <value> [--shape <value>] [--path <value>] [--instance <value>] [--wait]
```

Tags: `mutating` (**changes the project or the app**)

Add a part to an object like the object menu's Add part / Add negative part / Add modifier / Add support blocker / Add support enforcer rows; give exactly one of --shape and --path. --shape adds a primitive like the Cube ... Torus rows: a tenth of the bed's longer side in size (world mm along the world axes, whatever the instance's turn and scale), outside the instance's box against its right side (+X), flush with its front (lowest Y) and its bottom. --path adds model files like the Load... row, each file one part named after the file. Where a file lands (its coordinates are not world coordinates): a point P of the file goes to P - S in the object's own coordinates, S being the source offset of the object's first part (the centre of the bounding box of the mesh that part was read from; saved with the project); the instance's move, turn and scale then apply to it as to the rest of the object. So for an object read from one model file, a file drawn in the coordinates of that model file lands on the matching place of the object, wherever the object stands. The reply gives every new part's index, type, name and the world box it is drawn in ("shown", as object.list): object.scale --part sizes it, object.move --part --to puts its box centre at a world point. Parts stay sorted by type (model parts, negative parts, modifiers, support blockers, support enforcers): parts of a later type get a higher index. One undo step. An engine operation: moves not synchronised yet are sent first and the reply comes when the new part is shown. Refused where the rows are not offered: a busy project, an open dialog, another view than Prepare, the assembly view, an open tool (the Move / Rotate / Scale panel may stay open), a locked plate; the engine's own refusals (an object with text or decals, a file that cannot be read) come back with its message and nothing is changed.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--object` | yes | option | Object index (object.list). |
| `--type` | yes | option | model_part \| negative_volume \| modifier \| support_blocker \| support_enforcer (the names object.list prints). |
| `--shape` | no | option | A primitive: cube \| cylinder \| sphere \| cone \| disc \| torus. |
| `--path` | no | option | Model files, full paths separated by commas (1 to 64; a path with a comma in it cannot be given): each becomes one part. |
| `--instance` | no | option | Instance of the object, default 0: a shape is placed beside this one (the part belongs to every instance). |
| `--wait` | no | flag | Accepted like object.move's: this command always replies synchronised with the engine. |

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

Process, filament and printer settings of the project, an object or a part; the filament of an object or a part.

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

Change a setting like its sidebar control: the project's, or an object's / part's with --object [--part]. A vector item with --index. Choices and switches take one of their values. extruder with --object [--part] is the filament of the object or the part, set like the filament box of its row in the object list (a number key on the selected object or part does the same): a filament number of filament.colors, a mixed filament's number included. On a part 0 takes its own filament away: a model part prints with its object's filament again, a modifier with the filament of what it overlaps, and param.get then answers the object's number. Only model parts and modifiers have a filament. Setting an object's filament takes the own filament of its model parts away (a modifier keeps its own), also when the object is set to the number it has already; on an object with one part the part's number is written to the object, and 0 there changes nothing. One undo step; none when nothing changed ("undo_steps": 0): a part set to the number it has, or an object set to the number it has while none of its model parts has a filament of its own. param.get answers 0 for an object that never got a filament (object.list's "filament" says 1 for it in a model-mode project) and, in a model-mode project, for a modifier that never got one. The reply adds "object", "part", "follows_object" (a part without a filament of its own), "undo_steps", "revision_before" and "revision". It needs the Prepare view and no open tool (the Move / Rotate / Scale panel may stay open). extruder on a height range (--range) is not settable here.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `<key>` | yes | word (or `--key`) | Setting key. |
| `<value>` | yes | word (or `--value`) | New value (as the text box takes it; 0/1 for switches; a choice's value). |
| `--index` | no | option | Item of a vector setting (0-based), e.g. one extruder's value. |
| `--object` | no | option | Object index (object.list). |
| `--part` | no | option | Part index within the object. |
| `--range` | no | option | Height range of the object (its LayerRow_<object>_<range> index). |

### Group `plate`

Plates: list, select, add, rename.

#### `plate.add`

```
slicer-cli plate add
```

Tags: `mutating` (**changes the project or the app**)

Add a plate like the Add plate button: the new plate goes last, empty, and the active plate stays the active one. One undo step. Works in a model-mode project and in a complete 3MF project. The reply gives the new plate as plate.list does ("plate": its index, its name, its "origin": where its bed sits in world coordinates) and the plate count. An object is on the plate whose bed it stands on, so object.move --to with the new plate's origin added to a point of the bed puts an object on it. The plates stand in a grid whose width follows their number (2 columns up to 4 plates, 3 from the 5th): a plate that makes the grid wider moves other plates, with the objects on them, so read plate.list and object.list again after it. Refused where the button is not offered: a busy project, an open dialog, another view than Prepare, the assembly view, an open tool (the Move / Rotate / Scale panel may stay open), a project without a model, and a project that has the most plates (36).

#### `plate.list`

```
slicer-cli plate list
```

Tags: `read`

Plates of a project tab: name, active, locked, "origin" (where the plate's bed sits in world coordinates), the objects on it and the slice state (current, stale, none). "objects" is the engine's scene: while "transforms_pending" is true it does not have the moves the app still holds (a move without --wait, an undo or redo of one), so an object just moved to another plate is still listed on the old one. A command with --wait (object.move --wait, edit.undo --wait) synchronises first.

#### `plate.rename`

```
slicer-cli plate rename <plate> <name>
```

Tags: `mutating` (**changes the project or the app**)

Name a plate. A model-mode project has the plate's own rename (the pencil beside the plate name, Edit Plate Name in the plate's menu, a double click on the plate's row in the object list): the command makes that step. A complete 3MF project has no such rename; there the name is the "Plate name" field of the Plate Settings dialog, so the command makes that dialog's step with only the name changed and every other plate setting as it is (bed type, print sequence, spiral vase, the two filament sequences). The reply's "via" says which one ran: rename or plate_settings. One undo step either way, as OK in the dialog of each: the name the plate has already is a step too in a model-mode project and changes nothing in a complete project ("undo_steps": 0). An empty name removes the name: give --name= (an empty word is lost by some shells). A name has at most 255 bytes in UTF-8. A locked plate can be renamed. Refused where the app offers neither: a busy project, an open dialog, another view than Prepare, the assembly view, an open tool (the Move / Rotate / Scale panel may stay open), a project without a model.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `<plate>` | yes | word (or `--plate`) | Plate index (0-based, as plate.list). |
| `<name>` | yes | word (or `--name`) | The new name; empty (--name=) for none. |

#### `plate.select`

```
slicer-cli plate select <plate>
```

Tags: `mutating` (**changes the project or the app**)

Select a plate like clicking it in the plate bar. On the Preview page the view turns to the plate, as after that click.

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

#### `project.select`

```
slicer-cli project select
```

Tags: `mutating` (**changes the project or the app**)

Make a project tab the one in front, like clicking its tab; --session names the tab (slicer-cli status lists the tabs). Refused where the click does nothing: a dialog or another window of the app is open, or a tab is closing. The app's window is not brought to the front of the desktop. Replies with every tab ("sessions", each with "active"), the tab in front ("active_session"), the one in front before ("previous_session") and "changed".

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
slicer-cli ui assembly_view [--select <value>] [--move <value>] [--transforms <value>] [--explosion <value>] [--section <value>] [--explosion_plan <value>] [--clear_explosion_plan] [--dump <value>] [--allow_owner_instance]
```

Tags: `test` (**test-only**)

Test only: the assembly view's state: open, model (the engine's independent assembly model shown), its objects (name, instance positions, parts with filament and source prepare object / part) and the selection. --select N selects assembly object N like a click in the view; --move DX,DY,DZ then moves the selected instances by that many mm like a drag. --transforms sets whole assembly poses (turns included) of instances and parts in one step of the view's own undo, as a move or turn in the view does; the prepare model is not changed. --explosion R (1..3) and --section R (0..1) set the panel's "Explosion Ratio" and "Section View" sliders like a drag to that value; the reply has both values and drawn_box, the box of the parts as drawn (min x,y,z, max x,y,z in mm). --explosion_plan sets the project's explosion plan and --clear_explosion_plan removes it, each one step of the view's own undo and a change of the project (it is saved with it). With a plan the explosion slider runs in three parts: 1..2 the groups move apart as rigid wholes (the anchor group stays), 2..2.5 pins and plugs come out along their directions, 2.5..3 the other pieces of each group move apart. Without a plan the slider pushes all objects apart from the centre. The reply's explosion_plan says whether the project has a plan, whether it can be used, its groups, pieces and how many pieces match an object; after --explosion_plan also pose_mismatch (pieces whose pose differs from the reference pose) and warnings. Waits for the view's running operation first. Refused on the owner's instance unless --allow-owner-instance.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--select` | no | option | Select this assembly object (index) like a click in the view. |
| `--move` | no | option | DX,DY,DZ in mm: move the selected instances like a drag. |
| `--transforms` | no | option | A JSON file, or the JSON itself: a list of {"object": N (assembly object index), "instance": I (default 0) or "part": K (the object's part index, as --dump lists its volumes), "transform": 16 numbers}: the new assembly transform, row-major 4x4 like the assembly scene's "transform" (an instance's in world coordinates, a part's relative to its instance). Needs the open assembly view showing the assembly model. |
| `--explosion` | no | option | The explosion ratio, 1..3 (clamped): set like a drag of the slider. Needs the open assembly view. |
| `--section` | no | option | The section view ratio, 0..1 (clamped): set like a drag of the slider. Needs the open assembly view. |
| `--explosion_plan` | no | option | A JSON file, or the JSON itself: {"version": 1, "groups": [{"id", "label", "anchor": true on exactly one}], "pieces": [{"object", "group", "kind", "host", "pull": [x,y,z], "travel", "before"}], "transforms_file", "transforms_object_names"}. "object", "host" and "before" name assembly objects by index (as --transforms) or by object name; a name must belong to exactly one object. A piece is a whole object, in the plan at most once. "pull" is the direction the piece comes out in, in world axes; "travel" the distance in mm that frees it; the movement adds to its "host"'s. A piece whose host is in another group carries its whole group. "kind" "pin" or "plug" comes out before the other pieces; "before" names a piece on the same axis this one must end beyond. Pieces without "pull" and groups without such a piece are lined up along the nearest axis. "transforms_file" is a --transforms list (relative to the plan file) with the pose the directions are valid in; with "transforms_object_names" ({old index: object name}) its objects are matched by name. Other keys are ignored. Needs the open assembly view showing the assembly model. |
| `--clear_explosion_plan` | no | flag | Remove the project's explosion plan. Needs the open assembly view showing the assembly model. |
| `--dump` | no | option | Write the prepare scene summary, the assembly scene and explosion_plan (the stored plan, how every group leaves, and per piece the object it matches, group, kind, host, direction, travel and movement) to this .json file. |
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

With the cut tool open: where its handles are on the 3D view (DIPs, for ui.view_click --at / --drag-to): the pivot, a point on each rotate ring that takes it (x, y, z), the grabber on the normal, in Dovetail mode the grabber on the plane's X axis (grabber_x, else null), and a spot of the plane where neither a ring nor a grabber is; plus the plane's normal and centre.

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

#### `ui.param_search`

```
slicer-cli ui param_search [--text <value>] [--pick <value>] [--allow_owner_instance]
```

Tags: `test` (**test-only**)

Test only: the parameter search of the process preset like the user: click the magnifier, type --text, list the results it shows; --pick N then clicks result N (0-based), which shows the parameter on its page, else the search is closed again. Refused on the owner's instance unless --allow-owner-instance.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--text` | no | option | The text to type (empty: list everything). |
| `--pick` | no | option | Click this result (0-based). |
| `--allow_owner_instance` | no | flag | Allow this on an instance slicer-cli did not start. |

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

#### `ui.select`

```
slicer-cli ui select <list> <index> [--allow_owner_instance]
```

Tags: `test` (**test-only**)

Test only: choose an item of a drop-down list of the project tab like the user, the list found by its Name or its automation name (e.g. DecalFilament_<object>_<key>, the filament box of a decal row in the object list; ui.tree lists the names). <index> is the item's position in the list, 0-based (ui.get shows the chosen one as "selected_index"). The choice is made on the list itself, so what the app does on a choice runs as for the user; no popup opens and nothing goes through the mouse or the keyboard. Only a visible, enabled list, and only an item the open list offers. Dialogs the choice opens are shown as for the user; with --answer the choice's flow answers them instead. Refused on the owner's instance unless --allow-owner-instance.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `<list>` | yes | word (or `--list`) | The drop-down list's Name or automation name (the first visible, enabled match). |
| `<index>` | yes | word (or `--index`) | 0-based position of the item to choose. |
| `--allow_owner_instance` | no | flag | Allow this on an instance slicer-cli did not start. |

#### `ui.tower`

```
slicer-cli ui tower
```

Tags: `read`

The prime tower placeholder shown in the Prepare view: corner (with a drag not yet applied), configured corner, whether a move is still being applied; towers: every plate's placeholder (plate 1-based, world x / y, plate_x / plate_y on the plate).

#### `ui.tower_move`

```
slicer-cli ui tower_move --x <value> --y <value> [--plate <value>] [--wait] [--allow_owner_instance]
```

Tags: `test`, `mutating` (**test-only**; **changes the project or the app**)

Test only: drop the prime tower placeholder with its corner at --x, --y like the end of a left-button drag. Refused where the drag is refused. --wait: reply when the moves dropped so far are applied. Refused on the owner's instance unless --allow-owner-instance.

| Argument | Required | Form | Meaning |
|---|---|---|---|
| `--x` | yes | option | Corner X on the plate (mm). |
| `--y` | yes | option | Corner Y on the plate (mm). |
| `--plate` | no | option | Plate (1-based) whose tower is dropped; default the current tower. --x / --y are world coordinates. |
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
