# StremHU Catalog a Jellyfinben

A [Dynamic Library](https://github.com/pythcon/jellyfin-dynamic-library) 1.5.0 módosított változata **Jellyfin 10.11.x**-hez.
A StremHU Catalogban követett katalógusaidat két rendes Jellyfin-könyvtárként jeleníti meg, és 6 óránként frissíti őket.
Lejátszani csak akkor tud, ha a pluginban be van állítva lejátszási forrás (lásd *Lejátszás és keresés nCore-ról*).

## Telepítés

1. **StremHU-kulcs.** Regisztrálj a <https://catalog.stremhu.app> oldalon, kövess legalább egy katalógust, majd másold ki a
   kulcsodat (*Kulcs kezelése → Kulcs másolása*). A plugin csak a követett katalógusokat látja.
2. **Plugin.** Állítsd le a Jellyfint a tálcaikonjával, futtasd ezt, majd indítsd el újra:

       powershell -ExecutionPolicy Bypass -File D:\ADAM\GIT\jellyfin-stremhu-catalog\install.ps1

   .NET SDK 9 vagy újabb kell hozzá. A *Vezérlőpult → Bővítmények* alatt a „Dynamic Library 1.5.3.0” legyen aktív.
3. **Mappák.** Hozz létre egy üres mappát, benne `movies` és `tv` almappával, például:

       mkdir D:\StremHU\movies, D:\StremHU\tv

4. **Beállítás.** *Vezérlőpult → Bővítmények → Dynamic Library*:

   | Mező | Érték |
   |---|---|
   | Provider | Stremio Addon |
   | Addon URL | `https://catalog.stremhu.app/api/A-TE-KULCSOD/manifest.json` |
   | Sync the addon's catalogs into the library | bekapcsolva |
| Search Addon URL | `https://v3-cinemeta.strem.io` (alapérték) |
   | Stream Provider | None |
   | Library Path (Persistence Settings) | `D:\StremHU` |
   | Enable Persistence | maradhat kikapcsolva |

5. **Könyvtárak.** *Vezérlőpult → Könyvtárak → Médiakönyvtár hozzáadása*, kétszer. Nyelv: magyar, ország: Magyarország.
   - Filmek típus, mappa: `D:\StremHU\movies`
   - Sorozatok típus, mappa: `D:\StremHU\tv`

   Ne a meglévő „Filmek” vagy „Sorozatok” könyvtárhoz add a mappákat, mert összekeverednének a saját filmjeiddel.
6. **Első futás.** *Vezérlőpult → Ütemezett feladatok → Dynamic Library: Catalog Sync → indítás*. Ugyanitt módosítható a 6 órás időköz.

## Működés

- A cím, a poszter és a leírás a StremHU-tól jön. Ami onnan hiányzik, azt a Jellyfin TMDB-bővítménye tölti ki magyarul.
- A sorozatok epizódlistája a Cinemetából származik, ha a kiegészítő nem ad ilyet. Új részeket legfeljebb 20 óránként keres.
- A katalógus neve címke lesz a filmen, így szűrni is lehet rá.
- Ami kikerül a katalógusból, a könyvtárból is törlődik. Hibás vagy üres válasznál semmi sem törlődik, és az a mappa is
  megmarad, amelybe más fájlt tettél.
- Kimarad, ami már megvan a Jellyfinben, amelyiknek nincs IMDb-azonosítója, és amelyik a következő években jelenik csak meg
  (ez utóbbi a *Create Unreleased Media* kapcsolóval felvehető).

## Lejátszás és keresés nCore-ról

A StremHU Source (Docker-konténer) a saját nCore-fiókoddal keresi meg és streameli a filmeket.

1. A StremHU Source webes felületén másold ki a saját addon-címedet (`https://…:7070/…/manifest.json`).
2. *Dynamic Library* beállítások: **Stream Provider:** AIOStreams, **AIOStreams URL:** ez a cím.

A Jellyfin keresője a *Search Addon URL*-en (alapból Cinemeta) is keres, így a katalóguson kívüli filmek és sorozatok is
megjelennek a találatok között, és ugyanúgy lejátszhatók. Csak az játszható le, amit a StremHU Source megtalál az nCore-on
az IMDb-azonosítója alapján. A Cinemeta angol címeket ad, angol címre keresve biztosabb a találat. Ha a mező üres, a
kereső csak a könyvtárban keres.

Amit a keresésből megnyitsz, az a `D:\StremHU\movies` vagy `tv` mappába kerül, és onnan játszódik le. Így a Jellyfin
ellenőrzi a kodekeket, és átkódolja, amit a lejátszó nem tud (például a böngésző az AC3 hangot vagy az AVI-t). A szinkron
ezeket nem törli; ha nem kellenek, a Jellyfinben törölheted őket. Ha egy keresett cím már bent van a könyvtárban más
(például magyar) címmel, a keresés azt mutatja.

## Felirat az nCore-ról

Sok torrentben a videó mellett külön feliratfájl is van, pontosan ahhoz a videóhoz időzítve. Ezt egy kis kiegészítő adja át
a pluginnak, mert a StremHU Source csak a videókat mutatja meg. A `start.bat` a StremHU Source-szal együtt indítja, a
Docker Desktopban mindkettő a `jellyfin-stremhu` alkalmazás alatt van (`docker-compose.yaml`). Ha a
`stremhu-subtitles` mappa változott, újra kell építeni:

    docker compose -f D:\ADAM\GIT\jellyfin-stremhu-catalog\docker-compose.yaml up -d --build

A lejátszóban „Magyar (nCore)” néven jelenik meg, és magától bekapcsol, kivéve ha a hang is magyar, vagy ha a Jellyfinben
kikapcsoltad a feliratokat. Ha a torrentben nincs felirat, vagy még nem töltődött le, az OpenSubtitles felirata marad.
A kiegészítő csak olvassa a StremHU Source adatait, és csak erről a gépről érhető el (`127.0.0.1:7071`).

## Hibaelhárítás

| Jelenség | Ok |
|---|---|
| A feladat sikertelen, a naplóban `401` | Rossz vagy újragenerált kulcs |
| „0 catalogs to read” | Nem követsz egyetlen katalógust sem |
| A feladat lefut, de üres a könyvtár | A Library Path nem a könyvtárak szülőmappája |
| A plugin „Nem támogatott” | Nem 10.11.x a szerver |

A kulcs jelszóként kezelendő. A plugin nem írja naplóba, de a beállításfájljában olvashatóan tárolódik.

**Eltávolítás:** töröld a két könyvtárat, majd leállított Jellyfin mellett a
`C:\ProgramData\Jellyfin\Server\plugins\DynamicLibrary` és a `D:\StremHU` mappát.

## Fejlesztés

    dotnet build Jellyfin.Plugin.DynamicLibrary -c Release
    python tests/integration_test.py <üres munkamappa>
    python tests/test_subtitle_helper.py

A teszt a telepített Jellyfin programot indítja el a 8097-es porton, saját adatmappával, a StremHU-t pedig egy helyi
tesztszerver helyettesíti.
