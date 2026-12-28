# Vogelcamera zonder cloud: specificatie voor een eigen app

26 Dec 2026 · @Martijn

## Samenvatting

Je kunt de vogelvideo’s zonder cloud en zonder abonnement bekijken. De camera slaat ze zelf op de SD-kaart op, en een eigen app kan ze via je thuisnetwerk ophalen. De belangrijkste beperking is dat de camera slaapt: de app kan er alleen bij als hij wakker is.

In dit document betekent **bewezen**: gezien op jouw camera op 26 december 2026. **Nagebootst** betekent: alleen getest met een nagemaakte camera op de laptop. **Aanname** betekent: nog niet getest.

| Functie | Status | Toelichting |
| --- | --- | --- |
| Lokaal inloggen | Bewezen | Met de inlognaam en het wachtwoord van het apparaat zelf |
| Livebeeld bekijken | Bewezen | Via go2rtc in Edge, met geluid in de stroom |
| Opnames op de SD-kaart opvragen | Bewezen | 664 bewegingsvideo’s, 176 lange video’s en 503 foto’s |
| Een video ophalen | Bewezen | 1,2 MB in 1,4 seconde, compleet |
| Veel bestanden achter elkaar ophalen | Bewezen voor foto’s | 108 foto’s opgehaald, met een nieuwe login per bestand |
| Veel video’s achter elkaar ophalen | Nagebootst | Werkt op dezelfde manier als bij de foto’s |
| Video met geluid als mp4 | Aanname | Nog niet gemaakt |
| Automatisch ophalen zonder de app van de camera | Aanname | Hangt af van hoelang de camera wakker blijft na een vogel |

## De camera

Het is een wifi-camera uit de iCSee/XMEye-familie die het protocol DVRIP spreekt.

| Eigenschap | Waarde | Status |
| --- | --- | --- |
| Adres | 192.168.1.64 | Bewezen. Zet het vast in je router, anders kan het veranderen |
| Module | IPC\_GK7202V300\_LPG-G5-WQ | Bewezen, staat in de app |
| Firmware | V5.04.R02.000779SU | Bewezen, staat in de app |
| Poort 34567 (DVRIP) | Open als de camera wakker is | Bewezen |
| Poort 80 (webpagina) | Open als de camera wakker is | Bewezen, voor de app niet nodig |
| Poort 554 (RTSP) en 8899 (ONVIF) | Dicht | Bewezen |
| SD-kaart | 121.128 MB, waarvan 114.036 MB vrij | Bewezen |
| Oudste opname | 30 oktober 2026 | Bewezen |
| Voeding | Waarschijnlijk een accu | Aanname |

### Slapen en wakker worden

- **Slaapt:** poort 34567 weigert de verbinding (`ECONNREFUSED`) of antwoordt niet. De camera beantwoordt dan vaak nog wel een ping, dus ping zegt niet of hij wakker is.
- **Wakker:** de poort accepteert een verbinding. Dat gebeurt in elk geval als je het livebeeld in de app opent.
- **Na een beweging:** op 28 december 2026 duurde een bewegingsopname van 14:29:37 tot 14:29:49, en om 14:29:45 bereikte birdy de camera, met de app van de camera dicht. De poort gaat dus ook open bij beweging, maar waarschijnlijk kort: birdy kon de opname toen niet meer ophalen.
- **Verbinding openhouden:** met een extra ingelogde sessie die openblijft, haalde birdy op 28 december 2026 om 14:48 zowel de foto als de video op, 21 seconden na het einde van de video. Dit is één keer getest, met de app van de camera dicht. Wat het met de accu doet, is niet gemeten.
- **Wekken via de fabrikant:** de instelling `NetWork.HeartBeatServCfg` bevat een openbaar serveradres (`HeartBeatServIp`, gelezen op 28 december 2026). Dat past bij wat [icsee-local](https://github.com/hardwaytech/icsee-local) beschrijft: een slapende camera houdt een verbinding open met die server op poort 6612 en wordt daarover gewekt met een sleutel die hij zelf meestuurt. De verbinding zelf is op deze camera niet bekeken.
- **Bij livebeeld:** de poort was een keer 48 seconden open, precies zolang het livebeeld openstond.
- **Tussendoor weg:** tijdens het ophalen van de foto’s was de camera in 20 minuten twee keer 20 tot 25 seconden onbereikbaar. De app moet dus altijd kunnen wachten en verdergaan.

## Het protocol (DVRIP)

De app opent een TCP-verbinding met poort 34567 en stuurt berichten met een kop van 20 bytes, gevolgd door JSON. Alles in dit hoofdstuk is bewezen, tenzij er iets anders bij staat.

### De kop van elk bericht

Getallen staan in little-endian.

| Positie | Lengte | Inhoud |
| --- | --- | --- |
| 0 | 1 | Altijd `0xFF` |
| 1 | 3 | Nul |
| 4 | 4 | Sessienummer, nul vóór het inloggen |
| 8 | 4 | Volgnummer |
| 12 | 2 | Nul |
| 14 | 2 | Berichtnummer |
| 16 | 4 | Lengte van de inhoud |

Na de JSON volgen de bytes `0x0A 0x00`. Die tellen mee in de lengte. Het antwoord heeft het berichtnummer van de vraag plus 1.

### Berichten

| Nummer | Naam | Doel |
| --- | --- | --- |
| 1000 | Login | Inloggen, geeft `SessionID` terug |
| 1020 | StorageInfo | Grootte en vrije ruimte van de SD-kaart |
| 1042 | Record | Opname-instelling lezen, bijvoorbeeld `ConfigRecord` |
| 1440 | OPFileQuery | Lijst van opnames |
| 1424 | OPPlayBack, `Claim` | Een bestand aanvragen |
| 1420 | OPPlayBack, `DownloadStart` en `DownloadStop` | Ophalen starten en stoppen |
| 1426 | Gegevens | Stukken van het bestand, een leeg bericht is het einde |

In `Ret` staat het resultaat: `100` is goed. Code `103` kreeg je bij een tweede download binnen dezelfde sessie.

### Inloggen

Het wachtwoord gaat als korte hash over het netwerk:

```ts
import { createHash } from 'node:crypto';

function dvripHash(password: string): string {
  const md5 = createHash('md5').update(password, 'utf8').digest();
  const chars = '0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz';

  return Array.from({ length: 8 }, (_, i) => chars[(md5[2 * i] + md5[2 * i + 1]) % 62]).join('');
}
```

```json
{ "EncryptType": "MD5", "LoginType": "DVRIP-Web", "UserName": "<inlognaam>", "PassWord": "<hash>" }
```

Het antwoord bevat `SessionID`, bijvoorbeeld `0x00000007`. Zet dat getal daarna in de kop, en als tekst in `SessionID` van elk volgend bericht.

### Opnames opvragen

```json
{
  "Name": "OPFileQuery",
  "SessionID": "0x00000007",
  "OPFileQuery": {
    "BeginTime": "2026-12-01 00:00:00",
    "EndTime": "2026-12-31 23:59:59",
    "Channel": 0,
    "DriverTypeMask": "0x0000FFFF",
    "Event": "*",
    "StreamType": "0x00000000",
    "Type": "h264"
  }
}
```

- **Type:** `h264` geeft de video’s en `jpg` de foto’s. De video’s zelf zijn H.265, ondanks de naam.
- **Maximaal 64 per antwoord:** vraag bij 64 resultaten opnieuw, vanaf de `BeginTime` van het laatste resultaat. Verwijder dubbele op `FileName`.
- **Per maand vragen** werkt goed.
- **FileLength** is een hexadecimaal getal in kB.
- **Soort opname** staat in de naam, zoals `/idea0/2026-12-26/001/15.51.05-15.51.13[M][@d7e][0].h264`. `[M]` is vermoedelijk beweging en `[R]` een opname terwijl het livebeeld openstond. Dat is afgeleid uit de tijden en de lengte.

### Een bestand ophalen

1. Maak een nieuwe verbinding en log in. Doe dit voor elk bestand opnieuw, anders volgt code `103`.
2. Stuur bericht 1424 met `Action: "Claim"` en wacht op `Ret: 100`.
3. Stuur bericht 1420 met `Action: "DownloadStart"`.
4. Voeg de inhoud van alle berichten 1426 samen tot er een leeg bericht komt.
5. Stuur `DownloadStop` en sluit de verbinding. Wacht niet op antwoord: dat kwam vermoedelijk niet en kostte ongeveer 10 seconden per bestand.
6. Vergelijk het aantal bytes met `FileLength` × 1024. Bij de twee gecontroleerde video’s klopte dat precies.

```json
{
  "Name": "OPPlayBack",
  "SessionID": "0x00000007",
  "OPPlayBack": {
    "Action": "DownloadStart",
    "StartTime": "<BeginTime van het bestand>",
    "EndTime": "<EndTime van het bestand>",
    "Parameter": {
      "PlayMode": "ByName",
      "FileName": "<FileName van het bestand>",
      "StreamType": 0,
      "Value": 0,
      "TransMode": "TCP"
    }
  }
}
```

## Bestandsformaat

Een opgehaalde video is geen gewoon videobestand. Het is een reeks blokken met beeld en geluid door elkaar, en de app moet die uit elkaar halen.

| Begin van het blok | Inhoud | Kop | Waar de lengte staat |
| --- | --- | --- | --- |
| `00 00 01 FC` | Volledig beeld | 16 bytes | Positie 12, 4 bytes |
| `00 00 01 FD` | Tussenbeeld | 8 bytes | Positie 4, 4 bytes |
| `00 00 01 FA` | Geluid | 8 bytes | Positie 6, 2 bytes |
| `00 00 01 F9` | Extra informatie | 8 bytes | Positie 6, 2 bytes |

De inhoud van alle `FC`- en `FD`-blokken achter elkaar vormt een geldig `.h265`-bestand. Bij de gecontroleerde video leverde dat 115 beelden op zonder een overgeslagen byte. Of hij goed afspeelt, is nog niet bevestigd.

- **Beeld:** H.265. Het livebeeld is 2880 × 1616 of, in de kleine versie, 800 × 448.
- **Geluid:** G.711 A-law, 8000 Hz, mono. Dat is bewezen voor het livebeeld en een aanname voor de opnames.
- **Foto’s:** gewone JPEG van 800 × 448. Neem alles van `FF D8 FF` tot en met de laatste `FF D9`.

### Omzetten naar mp4

Met ffmpeg kun je beeld en geluid samenvoegen zonder het beeld opnieuw te coderen. Dit commando is nog niet getest. Bereken de beeldsnelheid uit het aantal beelden gedeeld door de duur, hier ongeveer 14 per seconde.

```bash
ffmpeg -framerate 14 -f hevc -i clip.h265 -f alaw -ar 8000 -ac 1 -i clip.alaw -c:v copy -tag:v hvc1 -c:a aac clip.mp4
```

Niet elke browser speelt H.265 af. Moet het op alle apparaten werken, zet het beeld dan om naar H.264 met `-c:v libx264`.

## Livebeeld

Voor livebeeld hoef je zelf niets te bouwen: [go2rtc](https://github.com/AlexxIT/go2rtc) haalt het op en geeft het door aan de browser. Versie 1.11.0 werkt met deze camera.

```yaml
streams:
  camera: "dvrip://${CAM_USER}:${CAM_PASS}@192.168.1.64:34567?channel=0&subtype=0"
  camera_klein: "dvrip://${CAM_USER}:${CAM_PASS}@192.168.1.64:34567?channel=0&subtype=1"
```

- **Afspelen:** gebruik `stream.html?src=camera&mode=mse`. Zonder `mode=mse` bleef het beeld in Edge zwart, omdat Edge via WebRTC geen H.265 aanbood.
- **Speciale tekens** in de inlognaam of het wachtwoord moeten als URL gecodeerd zijn, met `encodeURIComponent`.
- **Accu:** open de stroom alleen als iemand kijkt. Continu kijken houdt de camera waarschijnlijk wakker.

## Voorstel voor de app

Mijn advies is een kleine TypeScript-dienst op een thuisserver die de opnames ophaalt, met een webpagina om ze te bekijken. De browser praat alleen met je server en nooit rechtstreeks met de camera.

| Onderdeel | Taak |
| --- | --- |
| Ophaler (Node) | Kijken of de camera wakker is, de lijst opvragen en nieuwe bestanden ophalen |
| Omzetter (ffmpeg) | Van elke video een mp4 met geluid maken |
| Opslag | Bestanden op schijf, en een SQLite-tabel met `FileName` als unieke sleutel |
| Webpagina | Tijdlijn per dag met foto’s, video’s afspelen, favorieten |
| go2rtc | Livebeeld op verzoek |

### Zo werkt de ophaler

1. Probeer om de paar seconden een verbinding met poort 34567.
2. Lukt dat, log dan in en vraag de lijst op vanaf de laatst bekende opname.
3. Haal eerst de nieuwe `[M]`-video’s en foto’s op, en pas daarna de lange `[R]`-video’s.
4. Schrijf naar een tijdelijk bestand en hernoem het als de grootte klopt.
5. Sla een opname over die nog loopt, en probeer het later opnieuw.
6. Valt de camera in slaap, ga dan terug naar stap 1. Wat al binnen is, blijft staan.

Stap 2 tot en met 6 zitten al in het proefprogramma `C:\Users\marti\camera-test\sdkaart.js`. Je kunt die code als basis gebruiken. Alleen het verdergaan vanaf de laatst bekende opname is nieuw: het proefprogramma vraagt steeds de hele lijst op.

### Veiligheid

- Bewaar de inloggegevens alleen op de server, buiten de broncode.
- Zet poort 34567 nooit open naar internet. De verbinding is niet versleuteld en de hash van het wachtwoord is zwak.
- Laat de app alleen lezen. Verwijderen en instellingen wijzigen zijn niet onderzocht.

## Open punten

De eerste twee punten bepalen of automatisch ophalen goed gaat werken. Test die voordat je de app bouwt.

- [ ] Hoelang blijft de camera wakker nadat hij een vogel ziet, zonder dat de app van de camera openstaat?
- [ ] Hoe krijgt de camera stroom, en hoeveel accu kost het ophalen?
- [ ] Lukt het om veel video’s achter elkaar op te halen?
- [ ] Speelt een opgehaalde video goed af, en klopt het geluid?
- [ ] Houdt het regelmatig proberen van de verbinding de camera wakker?
- [ ] Blijft de camera opnemen als je hem in de router van internet afsluit?
- [ ] Op welke server komt de app, en draait daar Docker?

## Bronnen

- [python-dvr van OpenIPC](https://github.com/OpenIPC/python-dvr): voorbeeldcode voor inloggen, de lijst en het ophalen
- [go2rtc](https://github.com/AlexxIT/go2rtc): livebeeld via DVRIP
- [icsee-ptz](https://github.com/dbuezas/icsee-ptz): waarschuwt dat sommige nieuwere firmware alleen versleutelde DVRIP accepteert. Een firmware-update kan deze aanpak dus blokkeren
