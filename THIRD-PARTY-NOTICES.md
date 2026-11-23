# Third-party notices

This repository references or interoperates with the components below.
Binaries are not committed unless explicitly noted.

| Component | Use | Distribution / license note |
|---|---|---|
| HsAuto 0.9.75 | Upstream source and behavior from which this cleaned tree is derived | Rights belong to the original authors; this repository does not grant a license to upstream-derived code |
| Hearthstone / Battle.net | Game client, assemblies and online services | Proprietary Blizzard Entertainment; game assemblies are not included |
| NetEase HSAng / 网易炉石盒子 | Optional Box strategies and AI2/AI3 authentication | Proprietary NetEase component; `HSAng.exe` is not included |
| BepInEx 5.4.x, Harmony, MonoMod, Doorstop | Game plugin runtime and detours | Not included; see the BepInEx project for LGPL/MIT terms and notices |
| Microsoft Edge WebView2 | Embedded browser UI | Not included; subject to Microsoft's WebView2 SDK/runtime terms |
| Microsoft.Data.Sqlite / SQLitePCLRaw / SQLite | Local data access | Not included; MIT / public-domain style terms; see upstream projects |
| zlib 1.2.13 | Compression used by the NetEase Direct codec | `core-src/HsAuto.Core.zlib1.dll` is included as an embedded resource under the zlib license |
| hearthstonejson.com | Hero portrait URLs in `assets/branding/HsAuto.App.Assets.hearthstone-hero-portraits.json` | External data source; no image binaries are included |

## zlib notice

The embedded `HsAuto.Core.zlib1.dll` is zlib 1.2.13. The zlib license permits
use, modification and redistribution provided that the origin is not
misrepresented and altered versions are marked. This repository does not
claim authorship of zlib. If you redistribute a build, keep the zlib notice
and the upstream license text with it.

## Trademarks

Hearthstone, Battle.net, Blizzard, NetEase, HSAng and other names are
trademarks or registered trademarks of their respective owners. They are
used descriptively for interoperability and research; no endorsement or
affiliation is implied.
