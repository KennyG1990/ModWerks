# ModWerks

![ModWerks: live mod editor, hot reload, 3D tools](banner.jpg)

**Make Vintage Story mods while you play them. Change something, press save, and it changes in the world in front of you.**

[**Watch it work** (67 seconds)](https://www.youtube.com/watch?v=wF5UWnnfBYE)

Making a mod for [Vintage Story](https://www.vintagestory.at) means closing the game, starting it, loading the world and
walking back to where you were, for most changes. Not any more: here the real game runs inside the editor. Change code,
blocks, items, creatures, recipes, textures or sounds, and the running game has them. No restart, no reloading of the world.

![The editor with the game in its middle](editor.png)

## Get it

1. Go to [Releases](../../releases), download the file whose name begins with `ModWerks-` and ends with `win-x64.zip`, and unpack it
   into a folder of its own. ("Source code" there is for those who want to build it.)
2. Double-click **Start ModWerks**, then press **Play**.

It needs Windows 10 or 11, and Vintage Story 1.22.7 or 1.22.8, started once so that you are signed in. Everything else is in the
download. Some things need a free program more: breakpoints and completion in a code editor need the .NET 10 SDK, and
creatures from 3D files need Blender. Breakpoints in Windsurf, Cursor and Antigravity also need netcoredbg. Windows may warn you, because the program has no paid signature: choose **More info**,
then **Run anyway**.

**Your own worlds, mods and settings stay as they are.** The editor plays in test worlds of its own, in its folder `run`.
While you play, that folder also holds a copy of your sign-in to the game, so give other people the ZIP and not your
unpacked folder. The guides in the ZIP have more on that, on updating and on removing it.

## What it does

- **C# while you play.** Most changes are in the running game after about a second, and it goes on where it was. Bigger ones rebuild
  the mod in the same world.
- **Everything else, too:** blocks, items, recipes, creatures, textures, models, sounds, patches and the landscape.
- **Your 3D models in the game.** An `.obj` becomes a block or an item. A creature that comes without a walk gets one, made
  for its body: two legs, four or six.
- **Forms for every field the game reads**, for those who do not like JSON, with an undo for each change.
- **Rename a thing once, and everything follows:** recipes, drops, patches, texts in every language and C#. What already stands
  in your worlds goes on under the new name.
- **Move and shape by hand.** Drag a block or a creature along its arrows, and pull a block's boxes into form.
- **See what your mod costs:** what it takes of each server tick and of each picture, part by part.
- **Several mods in one world,** also when one needs another.
- **Breakpoints** in VS Code, Windsurf, Cursor and Antigravity, in the running game.
- **It looks after your world.** When a mod fails while it joins, the world goes back to how it was.
- **It knows the usual mistakes** and names them before they crash the game.
- **It packs your mod** for other players, and tries it on the game's own server first.
- **AI agents** such as Claude Code, Codex and Gemini can work in it, with the rights you give them.

## How it works, step by step

The guides are in the ZIP. Open `README.md` there: it leads to playing, changing a mod while the game runs, models from files,
breakpoints, agents, and what to do when something does not work.

## The source

You run a program from somebody you do not know, so look at what it does: all of its source is here, the same that the
download was built from. Only the numbers of our own to-do list are left out of the comments.

To build it yourself, you need the .NET 10 SDK and Vintage Story. In this folder, run `dotnet build ModWerks.slnx`, then start
`bin\VsLive.Editor.exe`.

| Folder | What is in it |
|---|---|
| `src/Editor` | The window of the editor |
| `src/Authoring` | What it knows about the files of a mod |
| `src/Engine` | Starts the game that you have installed, inside the editor |
| `src/LiveCore` | Brings your changes into the running game, and answers the editor and agents on your own computer only |
| `src/Checks` | The usual mistakes, and the parts of the game that ModWerks touches |
| `src/Mcp`, `src/McpCore` | The way in for AI agents, with the rights you give them |
| `samples/LiveSpike` | The sample mod |

## Whose it is

Made by [KennyG1990](https://github.com/KennyG1990), with AI agents. **It is free to use**, also for mods that you sell, and the
mods you make with it are yours alone. You may read the source, check it, and build it for yourself, and
you may pass on the ZIP as it is. Please do not sell it or present it as your own. [The terms](LICENSE)

Vintage Story belongs to Anego Studios, who had no part in this. Nothing of the game is in here: ModWerks uses the one you
have installed.
