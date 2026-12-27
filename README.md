# cupid-picker
Press a key, get every app on the PC (Store apps too) as icons grouped by category. Type to get a list of matches, open one.

An app picker for Windows with a see-through glass look, written in C# and WPF. The bottom line shows the version.

## Build it
You need 64-bit Windows with .NET Framework 4.8, which Windows 11 has. Nothing else has to be installed.
1. Download or clone this repository.
2. Double-click `build.cmd`. It uses the C# compiler that comes with Windows, makes `cupid-picker.exe` in the same folder and runs its self-test.

Keep the `fonts` folder next to `cupid-picker.exe`. To build again later, quit cupid-picker first.

## Use it
1. Double-click `cupid-picker.exe`. The grid appears.
2. Tap the **Windows key** any time to show the apps; tap it again to close it. **Ctrl+Alt+P** shows it too.
3. Pick an app with the arrow keys and Enter, or click it. Click a category at the top to jump to it; the mouse wheel moves that row sideways.
4. The button beside the gear, or F11, makes the picker bigger so more apps fit, and back again. It stays that way until you press it again.
5. Type to switch to a list of matches; clear the text to get the grid back. Esc or a click on another window closes it.

To quit, right-click the cupid-picker icon in the tray (it may be behind the `^` arrow).

To start it with Windows, tick "Start with Windows" in the tray menu; untick it to stop that. It then starts quietly, without showing the apps. If you move the folder, start cupid-picker there once and tick it again.

## Shortcuts
| Keys | What they do |
|---|---|
| Windows key, or Ctrl+Alt+P | Show or close the picker |
| Arrow keys, Enter | Choose an app, open it |
| Esc | Close the picker; first closes the settings or stops a drag |
| F11 | Bigger, and back |
| Ctrl+P | Pin or unpin the chosen app |
| Menu key, or Shift+F10 | Windows' menu for the chosen app |
| Ctrl+S | Save a changed order |
| Ctrl+comma | Settings |

## Remove it
1. In the tray menu, untick "Start with Windows", then quit. The Windows key opens Start again.
2. Delete the folder with `cupid-picker.exe`.
3. Delete `%LOCALAPPDATA%\cupid-picker`, which holds your settings, pins, order and launch counts.

cupid-picker installs nothing else. "Start with Windows" is one entry in your own account's startup list.

## Settings
Click the gear next to the search box, press Ctrl+comma, or choose "Settings..." in the tray menu. A small panel pops out of the gear, and every change shows at once behind it:
- **Grid size**: how large the apps in the grid are, and so how many fit in a line (10 down to 4). The picker itself stays the same size; the button beside the gear changes that.
- **Smoothness** of the animation: low bounces, high glides without a bounce.
- **Speed** of the animation.
- **See-through**: how much of the screen shows through the glass. It does nothing when Windows' transparency is off. Very see-through glass can make text hard to read over a bright window.

Reset moves all four back to the standard; your own order and the favorites stay. Apply (or Enter) keeps the changes, in `%LOCALAPPDATA%\cupid-picker\settings.txt`. Cancel, Esc or closing the picker drops them.

## Right-click
Right-clicking an app, or the menu key or Shift+F10 on the chosen one, opens Windows' own menu for it: Run as administrator, Open file location, Uninstall and so on, with "Pin to cupid-picker" among them. It is dark when Windows' apps are, and slightly see-through unless Windows' transparency is off. Hold Shift for the extra entries.
Windows decides what is in it, so Store apps have fewer entries. Properties shows the program's file; Store apps have none. A shortcut from Everything gets the full menu of a file, and Delete there deletes the shortcut.

## Pinned
Right-click an app and choose "Pin to cupid-picker", or press Ctrl+P on the chosen one; do the same to unpin it. This also works in the list while you type. Pinned apps come first in the grid, in the order you pinned them, and stay in their own groups too. The group is hidden while nothing is pinned.
Pins are kept in `%LOCALAPPDATA%\cupid-picker\pins.txt` at once. Reset in the settings leaves them alone.

## Newest
This group shows the seven apps installed last. They are in their own groups too, and an app that is only updated doesn't come back here. You can drag an app out of it into another group, but not into it.

## Your own order
Drag an app to another place in the grid, or into another group. A line shows where it lands. Hold it over a category at the top to go there, or drop it on the category to put it last; empty categories appear at the end of that row while you drag. Esc stops a drag.
After a change the bottom line asks "Save the new order?". Save (or Ctrl+S) keeps it. "Don't save", or closing the picker, brings back the order saved last.
Groups you never drop into keep sorting themselves. The order is kept in `%LOCALAPPDATA%\cupid-picker\order.txt`; quit cupid-picker and delete it to go back to the automatic order.

## Categories
`categories.txt` holds one category per line, in the order shown, each with the starts of the app names that belong there. The longest match wins. Run `build.cmd` after changing it (quit cupid-picker first).
Without a match, Steam and Epic games go to Games, programs in the Windows folder to Windows tools, other programs made by Microsoft to Microsoft, and the rest to Other.

Uninstallers, manuals and web links are left out of the grid and the matches; the line at the bottom says how many matches are hidden. "Show hidden entries" in the tray menu brings them back until cupid-picker restarts.

## Favorites
cupid-picker counts the apps you open with it and puts the ones you use most first, so one letter can be enough. One launch moves an app above others that match equally well. About three within a few days make it a favorite, which also passes better name matches; typing a whole name still puts that app first. A launch loses half its weight every week, so the order follows your habits.
Only the app, a score and the time of its last launch are kept, in `%LOCALAPPDATA%\cupid-picker\launches.txt` on this PC. What you type is never stored. Quit cupid-picker and delete the file to start over.

## The Windows key
Only a tap on its own opens the apps. Win+E, Win+D and the other combinations still go to Windows.
To get Start back, untick "Use the Windows key" in the tray menu, or quit. If cupid-picker stops or crashes, the key opens Start again by itself.
The tick comes back the next time cupid-picker starts.

## Shortcuts from Everything
If [Everything](https://www.voidtools.com) is running and its `es.exe` is on the PATH, typing also finds shortcuts that are not in the Windows app list, such as games on the desktop. The folder is shown next to the name. Without Everything you just get the app list.
What you type is never passed to Everything; cupid-picker asks it for all shortcuts and searches them itself.

## The look
The text is in [Inter](https://github.com/rsms/inter) 4.1, a free font (SIL Open Font License, in `fonts/Inter-LICENSE.txt`). It is read from the `fonts` folder next to `cupid-picker.exe` and not installed in Windows; without that folder the picker uses Segoe UI Variable. The right-click menu is Windows' own and keeps its font.
Where more apps follow above or below, the outermost ones blur and fade out instead of being cut off.
The grid is drawn once out of sight after starting, so the first press is as quick as the later ones. Icons load in the background, the apps you open most first. The bottom line shows the measured time from the key (for the Windows key: letting it go) until the grid is on screen; the opening animation finishes after that.

The glass is a still picture of the screen behind the list, taken as it opens and dropped when it closes. It never leaves the PC.
It follows Windows' light or dark app mode, and turns plain when transparency is off or a contrast theme is on. The motion stops when Windows' animation effects are off.

## Known limits
- Searching files, and a Recent row, are not there yet.
- The search box takes no Chinese, Japanese or Korean input.
- The part of a right-click menu that reaches past the picker is see-through but not blurred.
- In the first seconds after starting, opening is slower and some icons may still be missing.
- Some lists of names, such as the categories, are in English.

## Not tested
It is made and used on one Windows 11 PC, with one graphics card, at 100% scaling and in dark mode. Not tested: Windows 10, other scaling, light mode, contrast themes, opening on a second screen, and Windows on ARM.
There is no installer and no ready-made download.

## License
[MIT](LICENSE). The Inter font in `fonts` has its own license, the [SIL Open Font License](fonts/Inter-LICENSE.txt).
