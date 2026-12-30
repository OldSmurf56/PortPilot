<p align="center"><img src="docs/icon.png" width="96" alt=""></p>

<h1 align="center">PortPilot</h1>

<p align="center">Overblik over COM-porte, seriel monitor, flash med esptool og ESPHome-logs over netværket — i ét lille Windows-program.</p>

<p align="center">
  <a href="https://github.com/OldSmurf56/PortPilot/releases/latest"><img src="https://img.shields.io/github/v/release/OldSmurf56/PortPilot?label=%E2%AC%87%20Hent%20PortPilot&style=for-the-badge&color=18c46f" alt="Hent PortPilot" height="44"></a>
</p>

---

# 🚀 Installation — 3 trin

> [!IMPORTANT]
> ### 1️⃣ Hent
> Klik på den grønne knap ovenfor (eller gå til **[Releases](https://github.com/OldSmurf56/PortPilot/releases/latest)**), og hent **`PortPilot-x.y.z-win.zip`** under *Assets*.
>
> ### 2️⃣ Pak ud
> Pak zip-filen ud i mappen **`%LOCALAPPDATA%\Programs\PortPilot`**<br>
> *Kopiér stien ind i Stifinderens adresselinje, og opret mappen, hvis den ikke findes. Det kræver ikke administrator.*
>
> ### 3️⃣ Start
> Dobbeltklik på **`PortPilot.exe`**.<br>
> *Første gang skriver Windows "Windows beskyttede din pc": klik **Flere oplysninger → Kør alligevel**.*

> [!TIP]
> - **Fastgør til Start:** højreklik på `PortPilot.exe` → **Fastgør til Start**.
> - **Start sammen med Windows:** tryk **Win+R**, skriv `shell:startup`, og læg en genvej til `PortPilot.exe` i den mappe, der åbner.
> - **Windows Firewall** spørger måske, om PortPilot må bruge netværket. Sig ja til **private netværk**, ellers kan programmet ikke finde ESPHome-enheder.

### 🔄 Opdatering

PortPilot viser en grøn **⬆**-knap øverst i vinduet, når der er en ny version. Afslut PortPilot (højreklik på ikonet i systembakken → **Afslut**), og pak den nye zip ud oven i den samme mappe. Indstillinger, kaldenavne og API-nøgler ligger for sig i `%LOCALAPPDATA%\PortPilot` og bliver ikke rørt.

<sub>**Krav:** Windows 10 eller 11. .NET Framework 4.8 og Microsoft Edge WebView2 følger med Windows. Windows advarer, fordi programmet ikke er kodesigneret, men kildekoden ligger her i repoet, og hver zip bygges automatisk af GitHub ud fra præcis den kode.</sub>

---

## Hvad kan den?

**USB og serielle porte**
- Live-liste over COM-porte. Nye porte markeres med **NEW**, og du får en notifikation.
- Genkender chippen ud fra VID:PID, også når Windows bare skriver "USB Serial Device": ESP32 (native USB), CP210x, CH340/CH9102/CH343, FTDI, Raspberry Pi Pico, Arduino, Teensy, ST-LINK m.fl.
- Status **READY / IN USE / MONITOR**, så du kan se, om et andet program har porten åben.
- Kaldenavne. Navnet følger boardet via serienummer eller MAC, også hvis du flytter det til en anden USB-port.
- Klik på et kort for at kopiere `COMx`.

**Seriel monitor**
- Åbner uden at skifte DTR/RTS, så boardet ikke resettes.
- **⚡ Frigiv ved fokus-tab** eller **📌 Hold åben**. Porten frigives automatisk, mens esptool, avrdude, bossac, openocd, picotool, ESPHome eller arduino-cli flasher, og genåbnes bagefter.
- ANSI-farver (ESPHome), regex-filter, fremhævning, tidsstempler, HEX-visning og plotter (forstår ESPHome-linjer med "Sending state").
- Logning til fil, kommandohistorik, DTR/RTS, reset-metoder og ESP download-mode.

**Flash firmware (⤓)**
- Træk en `.bin` ind. Adressen foreslås ud fra filnavnet: *factory/merged* → `0x0`, ellers `0x10000`.
- Finder esptool automatisk i PATH, Arduino IDE, PlatformIO eller Python, eller i en sti du angiver under ⚙.

**Backup og gendannelse (💾)**
- Læser hele flash'en ud af en ESP32/ESP8266 over USB: bootloader, partitionstabel, firmware og indstillinger. Gem en kopi før en opdatering.
- For ESP32 gemmes den aktive firmware også som OTA-fil, så den kan uploades over netværket.
- Gendan via ⤓ Flash → *Eller gendan en PortPilot-backup*: hele flash'en (`0x0`) eller kun firmwaren. Backups ligger i `Dokumenter\PortPilot\backups`.
- Backupfilerne indeholder Wi-Fi-kodeord og API-nøgler, så del dem ikke.
- **Gendan over netværket (⏪ på et ESPHome-kort):** sender en gemt OTA-fil til enheden med ESPHomes OTA-protokol, inklusive kodeord og komprimering. Brug ESPHome-dashboardets *Download → OTA format* eller PortPilots backup-OTA-fil. Det giver en hurtig vej tilbage, hvis en opdatering ikke virker, uden at nedgradere ESPHome i Home Assistant. Backup over netværket kan ikke lade sig gøre, for ESPHome kan ikke læse flash'en ud.

**Netværk**
- Finder ESPHome-enheder automatisk (mDNS) og viser deres logs via det native API, ligesom "Logs" i ESPHome-dashboardet.
- Rå TCP-seriel til ser2net, ESP-Link, ESPHome `stream_server` m.m.
- ESPHome-delen kræver Python 3.11+ med pakken `aioesphomeapi`. Programmet tilbyder at installere pakken, når der er brug for den.

**Andet**
- Ikon i systembakken med portliste. Lukker du vinduet, kører PortPilot videre i baggrunden; afslut via højreklik på ikonet.
- Global genvej **Alt+Shift+C** viser og skjuler vinduet.
- Widget-tilstand (📌): uden ramme og altid øverst.
- Giver besked, når der findes en ny version her på GitHub (tjekker ved start og derefter hver time).

Indstillinger, kaldenavne og API-nøgler gemmes lokalt i `%LOCALAPPDATA%\PortPilot\settings.json`. Logs gemmes som standard i `Dokumenter\PortPilot`.

## For udviklere

*Dette afsnit er kun relevant, hvis du vil ændre koden eller bygge programmet selv. Almindelige brugere henter bare zip-filen under [Releases](../../releases/latest).*

### Byg selv

Kræver [.NET SDK 8](https://dotnet.microsoft.com/download) og Python 3 på Windows:

```powershell
python tools/build_ui.py
dotnet build src/PortPilot/PortPilot.csproj -c Release -o out
out\PortPilot.exe
```

| Sti | Indhold |
| --- | --- |
| `ui/template.html` | Hele brugerfladen (HTML/CSS/JS) |
| `ui/cpb_api.py` | ESPHome API-bro (Python, aioesphomeapi) |
| `src/PortPilot/Helper.cs` | Port-overvågning (SetupAPI), seriel/TCP-bro, mDNS-søgning |
| `src/PortPilot/MainForm.cs` | WebView2-vindue, systembakke, filer og processer |
| `src/PortPilot/shim.js` | Broen mellem siden og programmet |
| `tools/build_ui.py` | Samler `ui/index.html`, som bygges ind i exe'en |

Hvert push til `main` bygges automatisk af GitHub Actions. Test-zip'en ligger under fanen **Actions**.

### Udgiv en ny version

1. Gå til **[Releases → Draft a new release](../../releases/new)**.
2. Under **Choose a tag** skriver du et nyt versionsnummer, fx `v1.1.0`, og vælger **Create new tag on publish** (target: `main`).
3. Klik **Generate release notes**, og tryk derefter **Publish release**.

GitHub Actions bygger zip-filen og lægger den på releasen. Kørende PortPilot-programmer giver selv besked om den nye version.

## Licens

MIT — se [LICENSE](LICENSE).
