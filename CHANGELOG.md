# Changelog

## Unreleased

- `cd` in the terminal panel now stays: the next command runs in that folder.
- A large file is handed to the agent in whole lines, with the line to continue from; before, text was cut in the middle.
- With the terminal set to cmd, commands with quotes such as `git commit -m "fix"` now run as written.

## 1.1.1

- The status bar says when a newer release is out. It asks GitHub at startup, sends nothing about you, and can be turned off under General.

## 1.1.0

- `.gitignore` patterns with brackets, such as `[Bb]in/` in Visual Studio projects, are now honoured.
- The agent's search understands file filters such as `**/*.cs`, `src/*.ts` and `*.{ts,tsx}`; before, it reported no matches.
- Reading past the end of a file says how long the file is instead of returning nothing.
- The agent's search skips what your `.gitignore` files exclude, in subfolders too, so build output and logs no longer fill its context.
- The API key boxes under Providers say what goes in them, also to screen readers. Thanks [@Valoux-sec](https://github.com/Valoux-sec).

## 1.0.0

The first public version.

- Approval levels: Ask first, Auto edits (default) and Full auto. Commands, deletions, screenshots, mouse and keyboard are asked, with the whole command shown.
- API keys are encrypted for your Windows account. Keys saved in plain text by an earlier build are encrypted at the next save.
- The agent's file tools cannot leave the folder through a link, and secrets are left out of searches.
- Edits keep a file's encoding and line endings.
- Long command output keeps its end, where the errors are.
- Tokens in the status bar, and the cost when the provider reports it.
- English interface next to Turkish.
