# Finnish glossary for the UI

One Finnish term per concept, so every page says the same thing (PLAN 7d). Draft written
in step 6-0; the user reviews it. Text agents see (tool names and descriptions, error
messages, server instructions) stays English and is not translated.

## Style

- Plain, short Finnish; address the user as "sinä" only where English says "you", and
  prefer the passive or imperative on buttons ("Tallenna", "Kopioi komento").
- Buttons and menu items are verbs in the imperative; headings are nouns.
- Product and protocol names stay as they are: local-mcp, MCP, Claude Code, Claude
  Desktop, ChatGPT, VS Code, GitHub Copilot, DuckDB, PostgreSQL, MySQL, MariaDB, SQLite,
  ngrok, Cloudflare, Dev Tunnels, OAuth, JSON, CSV, Parquet.
- Tool names (`db_query`, `workspace_load`, ...), file names and commands stay in code
  font and untranslated.
- Numbers and dates follow the user's Windows regional settings (not the UI language).

## Terms

| English | Finnish | Note |
| --- | --- | --- |
| agent | agentti | the AI agent using local-mcp |
| client | asiakas | an MCP client program (Claude Code, ChatGPT, ...) |
| cloud client | pilviasiakas | |
| remote access | etäyhteys | the remote listener for cloud clients |
| remote client | etäasiakas | |
| remote listener | etäkuuntelija | |
| kill switch | hätäkatkaisin | only where the text means it; the switch itself is "Etäyhteys päällä" |
| tunnel | tunneli | |
| public URL | julkinen osoite | |
| pairing window | paritusikkuna | |
| consent | suostumus | |
| token | tunnus (token) | first use on a page "tunnus (token)", then "tunnus" |
| revoke | peru | "Peru tunnus" |
| policy | käytäntö | the remote client's permissions |
| profile | profiili | a database connection |
| connection string | yhteysmerkkijono | |
| write mode | kirjoitustila | Never / Ask / Allow = Ei koskaan / Kysy / Salli |
| approval | hyväksyntä | |
| approve / deny | hyväksy / hylkää | |
| read-only | vain luku | |
| query | kysely | |
| statement | lause | SQL statement |
| result | tulos | |
| row / column / table | rivi / sarake / taulu | |
| limit, cap | raja | |
| timeout | aikaraja | |
| workspace | työtila | the session's DuckDB workspace |
| saved workspace | tallennettu työtila | |
| shared folder | jaettu kansio | |
| script | skripti | |
| saved script | tallennettu skripti | |
| script library | skriptikirjasto | |
| activity log | toimintaloki | |
| session | istunto | |
| pause / resume | keskeytä / jatka | the pause switch |
| tray | ilmoitusalue | |
| settings | asetukset | |
| update | päivitys | "Käynnistä uudelleen ja päivitä" |
| package (project package) | paketti (projektipaketti) | the `.lmcp` file |
| export / import | vie / tuo | |
| sign in / sign out | kirjaudu sisään / kirjaudu ulos | |
| bridge | silta | the `local-mcp-bridge.exe` program |
| pipe | putki | the named pipe |
| connection origin (Pipe / HTTP / Remote) | yhteys (Putki / HTTP / Etä) | the Activity column and filter |
| log entry | merkintä | |
| outcome | tulos | |
| duration ("took") | kesto | |
| Allow / Deny (approval buttons) | Hyväksy / Hylkää | the write mode "Allow" stays "Salli" |
| Never (read-only) / Ask every time / Allow without asking | Ei koskaan (vain luku) / Kysy joka kerta / Salli kysymättä | write modes in full |
| allow writes without asking | salli kirjoitukset kysymättä | saved scripts |
| read-write | luku ja kirjoitus | |
| enabled / disabled for agents | agenttien käytössä / ei agenttien käytössä | |
| availability | saatavuus | |
| database kind | tietokannan tyyppi | |
| client certificate key password | asiakasvarmenteen avaimen salasana | |
| source (script) | lähdekoodi | |
| parameter | parametri | |
| description | kuvaus | |
| sandbox | hiekkalaatikko | |
| workspace load | lataus työtilaan | |
| Max rows / Timeout | Rivejä enintään / Aikaraja | |
| approval prompt | hyväksyntäkysely | |
| development build | kehitysversio | |
| Follow Windows | Seuraa Windowsia | language selector |
| Start with Windows | Käynnistä Windowsin mukana | |
| Open local-mcp / Exit | Avaa local-mcp / Lopeta | tray menu |
| administrator | järjestelmänvalvoja | |
| connector (in a cloud client) | liitin | Claude.ai's and ChatGPT's "connector" |
| client token / remote token | asiakastunnus / etätunnus | |
| configuration (a client's MCP entry) | määritys | "Kirjoita määritys", "Kopioi määritys" |
| header (HTTP) | otsake | header names such as `Authorization` stay as they are |
| host rewrites | Host-uudelleenkirjoitukset | the remote listener's extra accepted Host values |
| idle timeout | joutoaika | "Päätä joutilaat istunnot (minuuttia)" |
| status | tila | "Tila:" |
| vendor (cloud) | palveluntarjoaja | Anthropic, OpenAI, Microsoft |
| harness (VS Code) | ympäristö | "Local-ympäristö", "Copilot-ympäristö" |
| memory limit / size cap / threads | muistiraja / kokoraja / säikeet | Workspace page |
| caps (of a remote client) | rajat | rows / bytes / seconds = rivit / tavut / sekunnit |
| tunnel agent | tunneliohjelma | ngrok, cloudflared |
| MiB, GiB, KiB | MiB, GiB, KiB | IEC units are not translated; the number follows the regional format |
| time left | aikaa jäljellä | approval prompt of a remote client (7A) |
| Allow writes (each one asks) | Salli kirjoitukset (jokaisesta kysytään) | client policy (7A) |
| at the desktop / at your computer | koneen ääressä | |
| identical call | täsmälleen samanlainen kutsu | a remote write's retry (7A) |
| call again (retry) | kutsua uudelleen | |
| advanced settings | lisäasetukset | Clients page (7B) |
| lockout | lukitus | after failed sign-ins (7B) |
| failed sign-in | epäonnistunut kirjautuminen | |
| counting window | laskentajakso | of failed sign-ins |
| redirect host | paluuosoitteen palvelin | OAuth (7B) |
| redirect URI | paluuosoite | |
| built-in | sisäänrakennettu | |
| your own hosts | omat palvelimet | |
| wildcard | jokerimerkki | |
| subdomain | aliverkkotunnus | |
| authorization code | valtuutuskoodi | |
| custom connector | mukautettu liitin | |
| Restore defaults | Palauta oletukset | |
| needs review | tarkistettava | imported scripts (7C) |
| review | tarkistus / tarkista | noun / verb |
| Approve and enable | Hyväksy ja ota käyttöön | |
| indicative (best-effort) | suuntaa antava | |
| edit | muokkaa | |
| settings file | asetustiedosto | "HTTP-asetustiedosto", "tunnelin asetustiedosto" (7D) |
| schema version | skeemaversio | `schemaVersion` itself stays as it is |
| id (of a profile, script, folder) | tunniste | not "tunnus", which is a token |
| host name | palvelimen nimi | |
| domain | verkkotunnus | Cloudflare's "zone": verkkotunnus (zone) |
| signature / signer | allekirjoitus / allekirjoittaja | Authenticode |
| certificate / revoked / trusted root | varmenne / mitätöity / luotettu päävarmenne | |
| checksum | tarkistussumma | SHA-256 |
| exit code | paluukoodi | of a tunnel agent |
| job object | työobjekti (job object) | Windows; first use with the English term |
| step (of a Cloudflare setup) | vaihe | "Cloudflareen ei saatu yhteyttä (vaihe: tunnelin luonti)" |
| OAuth grant | OAuth-valtuutus | the grants file: OAuth-valtuutusten tiedosto |
| metadata document | metatietoasiakirja | an OAuth client's |
| profile template | profiilipohja | in a project package |
| manifest | manifesti | `manifest.json` of a package |
| entry (in a package) | tiedosto | "Paketissa on salattu tiedosto." |
| generated column | laskettu sarake (generated column) | DuckDB |
| storage version (DuckDB) | tallennusmuodon versio | |
| drive / network share | asema / verkkojako | shared folders |
| device path | laitepolku | |
| percent-encoded | koodattu prosenttimerkinnällä | URLs, e.g. %2F |
| contributors (About page) | osallistujat | GitHub's contributors |
| contribution (count) | muutos | "1 muutos" / "{0} muutosta" |
| source code | lähdekoodi | "Lähdekoodi GitHubissa" |
| releases and release notes | julkaisut ja julkaisutiedot | |
| GitHub profile | GitHub-profiili | "Käyttäjän {0} GitHub-profiili" |
| API, API source | rajapinta | page "Rajapinnat"; "kirjoitus rajapintaan ”x”" |
| API key | API-avain | in a header / query parameter: otsakkeessa / kyselyparametrissa |
| base URL (REST) | perusosoite | |
| endpoint (GraphQL) | päätepiste | |
| authentication / authentication method | todennus / todennustapa | API sources; "No authentication" = "Ei todennusta" |
| Basic authentication | Basic-todennus | user name and password |
| bearer token | Bearer-tunnus (token) | |
| OAuth 2 client credentials | OAuth 2 -asiakastunnistetiedot (client credentials) | |
| client ID / client secret | asiakkaan tunniste (client ID) / asiakkaan salaisuus (client secret) | not "asiakastunnus", which is a client token |
| token URL / token endpoint | tunnuksen osoite (token URL) / tunnuspalvelu | |
| access token | käyttötunnus | |
| scope / audience | käyttöalue (scope) / vastaanottaja (audience) | OAuth |
| request / response | pyyntö / vastaus | "API request" = rajapintapyyntö |
| request body | sisältö | "(no body)" = "(ei sisältöä)" |
| method (HTTP) | metodi | "pyyntö (metodi ja osoite)" |
| status code | tilakoodi | the column stays "HTTP" |
| content type | sisältötyyppi | |
| query parameter | kyselyparametri | |
| requests per minute | pyyntöjä minuutissa | |
| allowed paths / path prefix | sallitut polut / polun alku | |
| POST paths that only read | vain lukevat POST-polut | |
| OpenAPI document | OpenAPI-kuvaus | |
| GraphQL mutation / variables | mutaatio, GraphQL-mutaatio / muuttujat | "(no variables)" = "(ei muuttujia)" |
| allowed APIs | sallitut rajapinnat | client policy |
| "Profile or API" | Profiili tai rajapinta | activity page |
| proxy | välityspalvelin | |
| URL fragment | ankkuri | `#...` |
| Python script | Python-skripti | |
| package (Python, PyPI) | paketti, Python-paketti | not the same as a project package (projektipaketti); context decides |
| allowed packages / allow-list | sallitut paketit / sallittujen pakettien luettelo | |
| runtime | ajoympäristö | Python's uv and CPython |
| package cache | pakettien välimuisti | |
| Install / Repair / Clear cache | Asenna / Korjaa / Tyhjennä välimuisti | |
| Not installed / Installing / Ready / Failed | Ei asennettu / Asennetaan / Valmis / Epäonnistui | |
| no sandbox / as you | ei hiekkalaatikkoa / sinun oikeuksillasi | Python warning |
| device / serial port / sensor | laite / sarjaportti / anturi | |
| standard library | standardikirjasto | |
| language (of a script) | kieli | |
| run without asking | aja kysymättä; "Ajetaan kysymättä" in lists | saved Python scripts |
| Allow once / Allow for this session | Hyväksy kerran / Hyväksy tämän istunnon ajan | approval prompt |
| allowed once / for the session | hyväksytty kerran / istunnon ajaksi | activity |
| PEP 723 block | PEP 723 -lohko | |
| declare (packages) | ilmoittaa | |
| requires-python specifier | versiomääritys | |
| requirement (PEP 508) | paketin vaatimus | |
| pinned (version) | kiinnitetty | |
| direction / zero-width characters | suunnanvaihtomerkit / nollalevyiset merkit | Trojan Source warning |
| API template (in a package) | rajapintapohja | |
| default headers / Include default headers | jokaisen pyynnön otsakkeet / Ota mukaan jokaisen pyynnön otsakkeet | export dialog |
| tenant id | vuokraajan tunnus | hint text |
| update needed (Python runtime) | päivitys tarvitaan | |
| portable copy | siirrettävä kopio | not "kannettava"; "(siirrettävä)" in the window title and the tray |
| portable project / project | siirrettävä projekti / projekti | not the same as a project package (projektipaketti) |
| project folder / the project's files folder | projektikansio / projektin tiedostokansio | `project\` and `project\files\` |
| Create a portable copy | Luo siirrettävä kopio | Sharing page |
| Ready to use / Needs review | Käyttövalmis / Tarkistettava | start state of a portable copy |
| Use as is / Review first | Käytä sellaisenaan / Tarkista ensin | first use on a computer |
| travels with the project | kulkee projektin mukana | relative paths |
| works only on this computer | toimii vain tällä tietokoneella | absolute paths in a portable copy |
| temporary folder | tilapäiskansio | |
| program folder | ohjelmakansio | `current\` |
