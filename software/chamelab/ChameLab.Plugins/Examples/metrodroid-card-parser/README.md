# Metrodroid card parser for ChameLab

Offline, read-only Lua 5.2 card parser plugin for ChameLab, ported from the [Metrodroid](https://github.com/metrodroid/metrodroid) project.

This plugin requires **no permissions** (`permissions: []`) and runs entirely inside ChameLab's card parser sandbox.

## Supported Cards

### MIFARE Classic
- **United Kingdom**: Oyster (London, TfL)
- **Netherlands**: OV-chipkaart (4K)
- **Nordics (RKF)**: SLaccess (Stockholm), Rejsekort (Denmark), Vasttrafikkortet (Gothenburg), Jojo (Skane)
- **Italy**: RicaricaMi (Milan, ATM)
- **France**: Selecta France
- **Spain**: Bonobus (Cadiz)
- **Ukraine**: Kyiv Metro, Kyiv Digital
- **Poland**: Warszawska Karta Miejska (Warsaw, ZTM)
- **Estonia**: Tartu Bus (Pilet.ee)
- **Georgia**: Metromoney (Tbilisi)
- **USA**: CharlieCard (Boston, MBTA), TAP (Los Angeles), Go-To card (Minneapolis/St. Paul), Metro Q (Houston)
- **Brazil**: Bilhete Unico (Sao Paulo)
- **Chile**: bip! (Santiago)
- **Australia**: Go card (Brisbane / South East Queensland), SmartRider (Perth), MyWay (Canberra), Manly Fast Ferry (Sydney)
- **New Zealand**: Metrocard (Christchurch)
- **Taiwan**: EasyCard (Taipei)
- **Malaysia**: Touch 'n Go, KomuterLink
- **South Africa**: Gautrain (Gauteng)
- **Generic**: Cubic Nextfare MFC, ERG / Vix MFC

### MIFARE Ultralight
- **Canada**: Compass (Vancouver, TransLink)
- **USA**: Ventra (Chicago, CTA), Clipper Ultralight (San Francisco Bay Area)
- **Netherlands**: OV-chipkaart (single-use)
- **Finland**: HSL Ultralight (Helsinki), Tampere Ultralight
- **Italy**: Venezia Ultralight (Venice, ACTV)
- **Thailand**: MRT Ultralight (Bangkok)
- **Generic**: Cubic Nextfare Ultralight

## License

Ported from Metrodroid under the GNU General Public License v3.0 or later (`GPL-3.0-or-later`). See `NOTICE.md`.
