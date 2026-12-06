---
name: prowl-ui
description: Choosing how to build game UI in Prowl and locking the cursor. Use when deciding between Paper OnGui immediate mode and Screens on a PaperSurface, or managing cursor lock for menus and gameplay.
---

# Prowl game UI

All Prowl UI is drawn with Paper:

- **Paper in `OnGui(Paper paper)`**: immediate mode, declared in C# every frame on any `Component`. Runs after cameras render (in the Game View during editor play and in standalone builds) and needs no canvas. **Default choice** for HUDs, crosshairs and menus. Read the `prowl-paper` skill before writing Paper code.
- **Screens on `PaperSurface`**: UI authored in the Paper Designer and saved as a Screen asset, played by a `PaperSurface` component (screen-space, world-space, or VR panels, driven by `PaperInput` + `PaperPointer`).

## Cursor

`Input.LockCursor()` hides and locks the cursor for mouse look. Call `Input.UnlockCursor()` while a menu is open and `Input.LockCursor()` when resuming gameplay.

Look up `Paper`, `PaperSurface` and `PaperInput` with `api --type`.
