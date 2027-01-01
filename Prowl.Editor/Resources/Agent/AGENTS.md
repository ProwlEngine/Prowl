# Prowl project

This is a game made with the Prowl engine. You can drive the Prowl editor from the terminal. The CLI starts the editor on this project if it is not already running.

- Run the CLI from the project root as `Library/prowl` (bash) or `Library\prowl.cmd` (cmd or PowerShell). From a subfolder use the path to it, such as `../../Library/prowl`. It finds the open editor from any folder inside the project. `Library/prowl command` lists every command and its arguments.
- Prowl looks like Unity but is not Unity. Names, signatures and behaviour differ. Before writing code against an engine API, look it up with `Library/prowl command api --type Transform` or `--search Rigidbody`.
- After editing scripts, run `Library/prowl command compile` and fix every error it reports before moving on.

Read these guides before working in their area:

<!-- prowl:skills -->
