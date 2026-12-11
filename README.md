# NetzwerkInfo

Kleines Windows-Tool, das die Netzwerkeigenschaften des Rechners übersichtlich anzeigt und bei Bedarf einen Internet-Speedtest durchführt.

## Funktionen

- **Übersicht**: Computername, aktiver Adapter, lokale IP, Gateway, DNS-Server, öffentliche IP (mit Land und Reverse-DNS), Ping zu Gateway, 1.1.1.1 und 8.8.8.8
- **Adapter**: alle Netzwerkadapter mit Typ, Status, Geschwindigkeit, MAC, IPv4/IPv6, DHCP, MTU und Datenvolumen
- **WLAN**: SSID, Signalstärke, Kanal, Band, Funkstandard (aktualisiert sich alle 3 Sekunden)
- **Speedtest**: Ping, Jitter, Download und Upload gegen `speed.cloudflare.com`, mit Live-Anzeige und Verlauf
- F5 aktualisiert alles, „Tab als Text kopieren“ legt den Inhalt in die Zwischenablage

## Voraussetzungen

- Windows 10/11
- [.NET 10 SDK](https://dotnet.microsoft.com/download) zum Bauen (zum Ausführen genügt die .NET 10 Desktop Runtime)

## Bauen

```powershell
dotnet publish NetzwerkInfo\NetzwerkInfo.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o dist
```

Danach liegt die App unter `dist\NetzwerkInfo.exe`.

Für eine Version, die ohne installiertes .NET läuft (deutlich größer):

```powershell
dotnet publish NetzwerkInfo\NetzwerkInfo.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o dist
```

## Hinweise

- Die öffentliche IP wird über `https://www.cloudflare.com/cdn-cgi/trace` ermittelt, der Speedtest nutzt `speed.cloudflare.com`.
- Fehlt im WLAN-Tab die SSID, braucht Windows dafür die Standortberechtigung.
