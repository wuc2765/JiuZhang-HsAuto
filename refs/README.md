# refs

Local reference assemblies used to build the three projects. The DLLs are
intentionally not committed; this directory records what must be present.

| Path | Source | Notes |
|---|---|---|
| `bundle975/Microsoft.Web.WebView2.*` | Microsoft WebView2 SDK / NuGet | third-party |
| `bundle975/Microsoft.AspNetCore.SignalR.*` | ASP.NET Core / NuGet | third-party |
| `Microsoft.Data.Sqlite.dll`, `SQLitePCLRaw.*`, `e_sqlite3.dll` | NuGet | third-party |
| `Hearthstone/**` | Your local Hearthstone install | game reference assemblies; not redistributable |

`HsAuto.Core.dll` is built from `core-src/HsAuto.Core.csproj`; it is not a ref.

`SHA256SUMS.txt` records hashes of the exact files used during development.
Different game or library versions may build successfully but are not guaranteed
to be binary-compatible. Populate the folders as described in
[`docs/ENVIRONMENT.md`](../docs/ENVIRONMENT.md).

Never commit `refs/**/*.dll`, `refs/Hearthstone/` or `refs/bundle975/`; they are
ignored by `.gitignore` for copyright and size reasons.
