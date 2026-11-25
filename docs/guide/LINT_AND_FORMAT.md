# Lint and format

One command formats the repository, one checks it, and the editor produces the same result.

| Command | What it does |
| --- | --- |
| `just fmt` | formats everything in place |
| `just fmt-check` | fails when a file is not formatted; changes nothing (CI job *Lint & Format Check*) |
| `just lint` | ESLint for the frontend and ruff for Python; the C# analyzers run in every build (0 warnings) |

Per language (`just fmt-dotnet`, `fmt-frontend`, `fmt-python`, `fmt-lua`, `fmt-shell`):

| Code | Formatter | Linter | Configuration |
| --- | --- | --- | --- |
| C# | `dotnet format whitespace` | Roslyn analyzers in the build | `.editorconfig` |
| TypeScript, Vue (`src/frontend/web`) | ESLint stylistic rules (`bun run format` = `eslint . --fix`) | ESLint (`bun run lint`) | `src/frontend/web/eslint.config.mjs` |
| Python | `ruff format` | `ruff check` | `ruff.toml`; the version is pinned in the `justfile` (`RUFF_VERSION`) and run through `uvx` |
| Lua | `stylua` (when installed) | none | `stylua.toml` |
| Shell | `shfmt` (when installed) | none | `.editorconfig` |
| Markdown | `markdownlint-cli2 --fix` (when installed) | `markdownlint-cli2` (also the editor's LSP diagnostics), `just docs-check` for links | `.markdownlint-cli2.yaml`, `.editorconfig` |
| JSON, YAML | none | none | `.editorconfig` (indentation, final newline) |

## Why these tools

The code is written densely on purpose: packed object literals, one-line `case` branches, several attributes on one
line, lines up to about 160 characters. The formatters were chosen so that they fix indentation, spacing, quotes and
commas and leave line breaks alone.

* **No Prettier.** A trial at a print width of 160 rewrote 814 frontend files (about 22,000 lines), exploding the
  packed literals. The ESLint stylistic preset with its line-breaking rules switched off changed 457 files and
  reflowed nothing. ESLint was already the linter, so there is one tool and one configuration.
* **No CSharpier.** It re-wraps every file. `dotnet format whitespace` applies the `.editorconfig` the analyzers
  already use and changed 104 of 756 files.
* **ruff format** re-wraps Python lines longer than `line-length` (140). Python has no formatter that does not; the
  Python code is small (about 50 files).

Lua and shell scripts are few. Their formatters run when installed and are not part of CI.

## Editors

Any editor that reads `.editorconfig` and runs ESLint with fix-on-format and ruff produces the repository's
formatting. Do not point a Prettier, black or CSharpier integration at this repository.

### Neovim with LazyVim

The repository ships `.lazy.lua`, which lazy.nvim loads from the directory nvim is started in. Neovim asks once
whether to trust it: open `.lazy.lua`, read it, and run `:trust` (again after the file changes). It

* keeps LazyVim's Prettier extra away (no Prettier configuration exists here), and removes the `prettier`, `black`
  and `csharpier` sources when the none-ls extra is used;
* formats Python with ruff, and C# through the language server, which applies `.editorconfig` like `dotnet format`;
* stops the TypeScript and Vue language servers from offering their own formatter, so the ESLint server
  (LazyVim extra `linting.eslint`) is the only one that rewrites frontend files.

Needed LazyVim extras: `lang.typescript`, `lang.vue`, `linting.eslint`, `lang.dotnet`; `lang.python` is optional
(the ruff server from Mason is enough for lint and format). Tools from Mason: `vtsls`, `vue-language-server`,
`eslint-lsp`, `ruff`, `omnisharp`, `stylua`, `shfmt`.

Format with `<leader>cf`; `<leader>uf` toggles format on save. Checked on 2026-11-25 with Neovim 0.12 and LazyVim
(none-ls extra on): for a C#, a TypeScript, a Vue and a Python file the editor's result was identical to
`just fmt`'s.

Known trap (2026-11-25): Mason's `omnisharp` package points at a download that release v2.0.0 no longer has.
`:MasonInstall omnisharp@v1.39.14` installs the previous release.
