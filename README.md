# ModWerks

![ModWerks: live mod editor, hot reload, 3D tools](banner.jpg)

**Change your Vintage Story mod, press save, and see it in the game half a second later.**

Making a mod for [Vintage Story](https://www.vintagestory.at) means closing the game, starting it, loading the world and
walking back to where you were, for most changes. Not any more: here the real game runs inside the editor. Change code,
blocks, items, creatures, recipes, textures or sounds, and the running game has them. No restart, no reloading of the world.

![The editor with the game in its middle](editor.png)

## Get it

**The first download is on its way.** It comes here as soon as it has passed every test.

1. Go to [Releases](../../releases), download the file whose name begins with `ModWerks-` and ends with `win-x64.zip`, and unpack it
   into a folder of its own. ("Source code" there is added by GitHub and holds only this page.)
2. Double-click **Start ModWerks**, then press **Play**.

It needs Windows 10 or 11, and Vintage Story 1.22.7 or 1.22.8, started once so that you are signed in. Everything else is in the
download. Some things need a free program more: breakpoints and completion in a code editor need the .NET 10 SDK, and
creatures from 3D files need Blender. Breakpoints in Windsurf, Cursor and Antigravity also need netcoredbg. Windows may warn you, because the program has no paid signature: choose **More info**,
then **Run anyway**.

**Your own worlds, mods and settings stay as they are.** The editor plays in test worlds of its own, in its folder `run`.
While you play, that folder also holds a copy of your sign-in to the game, so give other people the ZIP and not your
unpacked folder. The guides in the ZIP have more on that, on updating and on removing it.

## What it does

- **C# while you play.** Most changes apply in about half a second, and the game goes on where it was. Bigger ones rebuild
  the mod in the same world.
- **Everything else, too:** blocks, items, recipes, creatures, textures, models, sounds, patches and the landscape.
- **Your 3D models in the game.** An `.obj` becomes a block or an item. A creature that comes without a walk gets one, made
  for its body: two legs, four or six.
- **Forms for every field the game reads**, for those who do not like JSON, with an undo for each change.
- **Several mods in one world,** also when one needs another.
- **Breakpoints** in VS Code, Windsurf, Cursor and Antigravity, in the running game.
- **It looks after your world.** When a mod fails while it joins, the world goes back to how it was.
- **It knows the usual mistakes** and names them before they crash the game.
- **It packs your mod** for other players, and tries it on the game's own server first.
- **AI agents** such as Claude Code, Codex and Gemini can work in it, with the rights you give them.

## How it works, step by step

The guides are in the ZIP. Open `README.md` there: it leads to playing, changing a mod while the game runs, models from files,
breakpoints, agents, and what to do when something does not work.

## Whose it is

Made by [KennyG1990](https://github.com/KennyG1990), with AI agents. **It is free to use**, also for mods that you sell, and the
mods you make with it are yours alone. You may pass on the ZIP as it is. The source is not public: this page is for the
downloads and what is new in them. Please do not take the program apart or present it as your own. [The terms](LICENSE)

Vintage Story belongs to Anego Studios, who had no part in this. Nothing of the game is in here: ModWerks uses the one you
have installed.
