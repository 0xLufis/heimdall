-- Project-local editor settings for LazyVim (lazy.nvim reads `.lazy.lua` from the directory nvim is started in,
-- once the file is trusted: open it and run `:trust`, again after every change to it).
-- They make "format" in the editor (<leader>cf, or on save when autoformat is on) produce what `just fmt` produces.
-- Rules and tools: docs/guide/LINT_AND_FORMAT.md. Other editors only need .editorconfig, ESLint and ruff support.

-- The frontend is formatted by ESLint (stylistic rules), not Prettier: LazyVim's Prettier extra then stays out of
-- files that no Prettier configuration covers.
vim.g.lazyvim_prettier_needs_config = true

-- The language servers' own TypeScript / Vue formatters would fight the ESLint rules, so they do not offer
-- formatting here; the ESLint server does the fixing.
vim.api.nvim_create_autocmd("LspAttach", {
  group = vim.api.nvim_create_augroup("heimdall_format", { clear = true }),
  callback = function(args)
    local client = vim.lsp.get_client_by_id(args.data.client_id)
    if client and (client.name == "vtsls" or client.name == "vue_ls" or client.name == "ts_ls") then
      client.server_capabilities.documentFormattingProvider = false
      client.server_capabilities.documentRangeFormattingProvider = false
    end
  end,
})

return {
  {
    "stevearc/conform.nvim",
    optional = true,
    opts = function(_, opts)
      opts.formatters_by_ft = opts.formatters_by_ft or {}
      -- Python: ruff (ruff.toml), not black.
      opts.formatters_by_ft.python = { "ruff_format" }
      -- C#: the language server formats per .editorconfig, like `dotnet format`; CSharpier would re-wrap every file.
      opts.formatters_by_ft.cs = {}
    end,
  },
  {
    -- With LazyVim's none-ls extra the same three formatters are registered as none-ls sources.
    "nvimtools/none-ls.nvim",
    optional = true,
    opts = function(_, opts)
      local replaced = { prettier = true, black = true, csharpier = true }
      opts.sources = vim.tbl_filter(function(source)
        return not replaced[source.name]
      end, opts.sources or {})
    end,
  },
}
