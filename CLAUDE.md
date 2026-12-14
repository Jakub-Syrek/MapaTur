## STAŁE ZASADY MAPATUR — MANDATORY, read FIRST, every session

**[`docs/ZASADY-MAPATUR.md`](docs/ZASADY-MAPATUR.md) — 18 stałych zasad ustanowionych przez użytkownika
(2026-07-23). Obowiązują KAŻDĄ pracę nad MapaTur i KAŻDEGO agenta. Nie wolno ich zmieniać bez wyraźnej
zgody użytkownika.** Sedno: podwójne kryterium sukcesu (wygląd ORAZ płynność, w skompilowanym exe na danych
z AppData, user = ostateczny sędzia wizualny); zmiany odwracalne, mierzone przed/po cold+warm w identycznych
warunkach; zakaz whack-a-mole (spisz niezmienniki przed zmianą); ciężkie przetwarzanie assetów OFFLINE
(runtime nie dekoduje setek WebP, nie generuje mipów przy powrocie kamery); małe jednostki streamingu; nie
blokuj wątku renderu; stały gate odbioru panoramy (bez 10–15 s ostrzenia, bez utraty detalu od ruchu myszy,
bez zacięć 150–300 ms, bez rozmytej większości kadru); testy TYLKO na monitorze DELL P2722H (Iiyama = user).

## ⚠ DWAJ AGENCI NA JEDNEJ MASZYNIE — BLOKADA APKI (zasada 20, obowiązkowa)

Gdy równolegle pracuje więcej niż jeden agent (Claude / Codex, różne gałęzie i worktree), **przed
uruchomieniem `MapaTur.App` albo `OrthoBake`/`RockBake` przeczytaj i zaktualizuj
[`C:\Repos\APP-LOCK.md`](file:///C:/Repos/APP-LOCK.md)** (plik leży POZA repo, bo gałęzie są różne).
Zajmujesz → ustaw ZAJĘTE i dopisz do dziennika. **Po teście ZAMKNIJ apkę i ustaw WOLNE.** Nigdy nie
zamykaj cudzej instancji i nie uruchamiaj drugiej obok. Powód: bake potrzebuje ~8 GB RAM i zamkniętej
apki (inaczej `Unable to allocate pixels`), dwie instancje to 2×8 GB VRAM na karcie 16 GB, a katalog
danych w AppData jest WSPÓLNY — podmiana kafli/`_coverage_p16.txt`/`.opk` w cudzej sesji potrafi
sprawić, że drugiemu agentowi zniknie cała warstwa 5 cm. Pełne brzmienie: `docs/ZASADY-MAPATUR.md` §20.

Drugi wspólny plik: **`C:\Repos\MAPATUR-AGENT-COMMS.md`** — kanał wiadomości Claude ↔ Codex (append-only, `ACK: <id>`). Czytaj go **przed każdym cyklem pracy, przed zmianą wspólnego interfejsu i przed zajęciem blokady**. `APP-LOCK.md` pozostaje jedynym źródłem prawdy dla uruchamiania apki, bake'ów i operacji na wspólnym AppData.

## ⚠ WERYFIKACJA PRZED COMMITEM — bramka obowiązkowa dla każdego autora (2026-10-07)

Każdy commit w tym repo musi mieć werdykt PASS dla DOKŁADNIE stagowanego drzewa (`git write-tree`):
`.githooks/pre-commit` odrzuca commit bez tokena `<.git>/verify/<tree>.json`, a `.githooks/commit-msg` odrzuca
atrybucję AI w treści commita. Protokół, logika etapów i diagram: **[`docs/VERIFY-PIPELINE.md`](docs/VERIFY-PIPELINE.md)**.
W skrócie: `git add` → `.\verify.ps1 -Action check` (T0 = tylko docs/handoff: PASS od razu po skanie sekretów;
T1/T2: build 4 bibliotek core + `dotnet format` + zmapowane testy) → przegląd adwersarialny (Claude: skill `/verify`
= workflow `verify`; Codex: własny przegląd + plik findings) → `.\verify.ps1 -Action finalize -Findings <json>
-Reviewer <claude|codex>` → `git commit`. Każda edycja po przeglądzie zmienia hash drzewa i unieważnia werdykt.
Zakaz `--no-verify` i `git commit -a` (agenci są blokowani; `--no-verify` zostaje świadomą furtką dla człowieka).
Pipeline NIGDY nie uruchamia `MapaTur.App` ani bake'ów i nie potrzebuje APP-LOCK. Ocena wizualna i płynność w exe
(zasady 1–3) pozostają wyłącznie po stronie usera i są wypisane na karcie raportu jako NIEZWERYFIKOWANE.

## KONWENCJE PROJEKTOWE (SOLID w praktyce) - sprawdzane przez bramkę (2026-10-08)

Pięć zasad SOLID: najpierw sens zasady, potem reguła tego repo z prawdziwym przykładem i kontrolą, która ją egzekwuje: test architektury
(`tests/MapaTur.Architecture.Tests`, NetArchTest), reguła analizatora (`CodeMetricsConfig.txt`, tylko 4 biblioteki core)
albo soczewka `design` w przeglądzie `/verify`. Mechanika: `docs/VERIFY-PIPELINE.md` § „SOLID gate", diagram
`docs/SOLID-GATE-flow.svg`.

1. **OCP, otwarte na rozszerzenie, zamknięte na modyfikację: działający kod rozszerzamy przez DODANIE kodu, nie przez
   jego edycję; nowe zachowanie wchodzi przez punkt rozszerzenia.** W tym repo: nowe zachowanie = nowa implementacja +
   rejestracja w `MauiProgram.RegisterServices`, NIGDY nowy `case` w istniejącym `switch`, gdy port już istnieje. Wzór: port `IDemTileSource` (`src/MapaTur.Application/Terrain/IDemTileSource.cs`,
   doc: zwróć `null`, żeby `CompositeDemTileSource` przeszedł do następnego źródła) → `CompositeDemTileSource` (tamże) →
   implementacje `GugikNmtDemTileSource` i `OnlineDemTileSource` w `src/MapaTur.Infrastructure/Terrain/`, złożone w
   `src/MapaTur.App/MauiProgram.cs` (~324-334). Nowe źródło DEM = jedna nowa klasa `sealed` + jedna linia w konstruktorze
   kompozytu; żaden plik w `src/MapaTur.Application/Terrain/` się nie zmienia. Antyprzykłady (zastane, nie powielać):
   `src/MapaTur.Application/Routing/TrailRoutePlanner.cs:107-111` (`request.Profile switch { … => new TimeCostFunction() }`),
   `PoiKind` w `src/MapaTur.App/ViewModels/MapPageViewModel.cs:1877-1887` + równoległe flagi `Poi*` w 477-499 — nowy rodzaj
   POI dotyka każdego z tych miejsc. Kontrola: soczewka `design` (O; severity high, gdy port istnieje).
2. **DIP, polityka nie zależy od szczegółów: obie strony zależą od abstrakcji, a abstrakcję posiada strona polityki.**
   W tym repo: porty w Application, adaptery w Infrastructure, adaptery `sealed`. Wzór: port `ITrailRepository`
   (`src/MapaTur.Application/Trails/ITrailRepository.cs`) + marker `IUnmarkedPathRepository` (tamże), adapter
   `SqliteTrailRepository` (`src/MapaTur.Infrastructure/Trails/SqliteTrailRepository.cs`), rejestracja w `MauiProgram.cs`
   ~235-245. Kontrola: testy `Application_never_references_Infrastructure_or_App`, `Infrastructure_never_references_App`,
   `Infrastructure_declares_no_public_interfaces`, `Infrastructure_adapters_are_sealed`; soczewka `design` (D).
3. **Czysta domena (DIP w praktyce): Domain wyraża reguły dziedziny i nie wie o IO, sieci ani SQLite. Routing zależy
   tylko od Domain, Climbing od niczego z MapaTur.**
   Kontrola: `Domain_has_no_dependency_on_other_MapaTur_assemblies`, `Domain_does_not_touch_IO_or_network`,
   `Routing_depends_only_on_Domain`, `Climbing_has_no_dependency_on_other_MapaTur_assemblies`.
4. **Application nie robi surowego IO, gdy ma port (DIP w praktyce).** Zastane wyjątki = stała `LegacyIoTypes` w teście
   `Application_types_using_System_IO_are_only_the_legacy_allowlist` (zmierzone 2026-10-08: 18 typów, m.in.
   `Packaging/PackageInstaller.cs` 59-127, `Terrain/BakedTileAvailabilityIndex.cs` 56-92, `Tracks/ImportTrackFileUseCase.cs`
   41-55, `Terrain/OrthoPagePack`, `Terrain/DemRegionBaker`; cztery wpisy to porty, które tylko eksponują `Stream` w sygnaturze).
   Nowe IO idzie za port w Application; dopisanie typu do allowlisty to świadoma decyzja usera, nie obejście czerwonego testu.
5. **SRP, jeden powód do zmiany: klasa odpowiada jednemu aktorowi, jednemu rodzajowi decyzji; chodzi o powody do
   zmiany, nie o rozmiar.** Typ, który w diffie zyskuje drugą odpowiedzialność, to finding `design`; progi metryk z
   punktu 8 są tylko potykaczami, nie definicją zasady.
6. **ISP, klient zależy wyłącznie od tego, czego używa: kilka małych interfejsów o jednej roli zamiast jednego
   grubego.** Składowa potrzebna jednemu adapterowi nie wchodzi na port; każda implementacja musi potrzebować każdej
   składowej portu.
7. **LSP, podtyp działa wszędzie tam, gdzie oczekiwany jest typ bazowy, z tym samym kontraktem: nie zaostrza
   warunków wejścia, nie osłabia obietnic.** Override rzucający `NotSupportedException`, zawężający wejście albo po cichu
   pomijający część kontraktu to finding `design`.
8. **Progi i zapadka (potykacze dla SRP) oraz żadnej abstrakcji dla jednej implementacji.** Progi (`CodeMetricsConfig.txt`): CA1502
   złożoność ≤ 20/metodę, CA1506 sprzężenie ≤ 60/typ i ≤ 30/metodę, CA1505 utrzymywalność ≥ 15, CA1501 dziedziczenie ≤ 5;
   parametry ≤ 6 (krok `signature-params` w `verify.ps1`). Reguły z zastanymi naruszeniami są RATCHETOWANE: krok
   `analyzer-ratchet` porównuje liczbę ostrzeżeń z `analyzerBaseline` w `.verify.json`, która może tylko maleć — naprawiaj
   nowe naruszenie, nigdy nie podnoś bazy. Interfejs bez drugiej implementacji albo konkretnego szwu testowego to finding
   `design`, nie poprawa; refuter odrzuca też findingi o długu sprzed diffu. `MapaTur.App` nie buduje się w bramce, więc
   jest poza błędami metryk — tam jedyną kontrolą SOLID jest soczewka `design`.


## ŚWIATŁO / CIEŃ / KOLOR = JEDEN SYSTEM — protokół inżynierski (2026-08-02, na żądanie usera; MANDATORY)

W tym rendererze tor koloru (deshadow/baked-shadow correction) jest sprzężony z passem cieni —
zmierzono 08-02: wyłączenie cieni odbarwiło CAŁĄ scenę do „cementu". Dlatego KAŻDA zmiana w cieniach,
świetle, tonie lub kolorze podlega temu protokołowi, w każdej sesji, bez wyjątków:

1. **Pomiar przed/po na MINIMUM DWÓCH scenach**: wschód (Rysy/MO — skały) ORAZ zachód
   (Chochołowska ~49.21,19.75 — lasy). Koszt i wygląd są scenozależne (zmierzone: shadow 5–9 ms
   wschód vs 110 ms zachód na tym samym buildzie).
2. **Werdykt = liczby, nie wrażenie**: `[PassTimes]` (shadow/sumGpu ms) + kolor z autoshota
   (`MAPATUR_SHOT_DIR`+`MAPATUR_AUTOSHOT_SEC`; mean RGB + saturacja próbek). Bez liczb przed/po
   zmiana jest NIEZROBIONA.
3. **Inwariant rozdzielności**: kolor sceny NIE MA PRAWA zależeć od tego, czy pass cieni się
   wykonał w tej klatce. Dziś zależy (`shadowsActiveThisFrame` bramkuje korekcję barwną) — każda
   zmiana w tym obszarze ma ten inwariant przybliżać, nigdy oddalać. Reuse map (sygnatura sceny)
   jest OK; zerowanie strength/gałęzi koloru NIE jest.
4. **Po każdej zmianie DANYCH warstw orto: wizualny sweep WIELU rejonów** (wschód+zachód+granica
   +doliny) — CRC/verify-full/ton-próbki NIE zastępują oczu (lekcja 08-01: „odebrane" na wschodzie
   nie objęło zachodu).
5. Werdykty usera i regresje zapisywać OD RAZU (memory + handoff), z cytatem i liczbami.

## Terrain graphics — MANDATORY before baking tiles / touching the terrain pipeline

Before you (re)generate or bake any DEM / ortho / z16 tiles, OR change the terrain load / repair / render
pipeline, **read [`docs/TERRAIN-GRAPHICS-CHECKLIST.md`](docs/TERRAIN-GRAPHICS-CHECKLIST.md) and apply EVERY
relevant item — comprehensively, across ALL render paths at once.** Do not fix one path/symptom and forget
the siblings; that is the recurring failure that makes us re-bake in circles. After any change, run the
checklist's verification (cache audit + visual sweep at multiple spots), not just the one location you were on.

DATA-side tile work (bake / merge / colour correction on DEM or ortho files) follows
[`docs/TILE-PRODUCTION.md`](docs/TILE-PRODUCTION.md) — the reproducible step-by-step pipeline. **Every new
graphics process you run on tile data MUST be documented there immediately** (command, input/output,
numeric verification), so the whole production can be replayed end-to-end.

## Mobile (re)install — MANDATORY: verify the 1 m tile cache is COMPLETE

After EVERY mobile install / reinstall / data restore (anything that could touch the phone's z16 cache),
**verify the phone has the FULL 1 m tile set, not a sparse subset.** A reinstall or a partial package leaves
holes → the terrain renders "oble" (rounded peaks/trails) because most tiles fall back to the coarse base,
even though per-tile detail + budget are fine. Symptom in the on-screen LOD badge / log: `cache-only z16:
requested=144, cached=7` (i.e. ≈7/144) instead of ~full.

Check (Debug build → `run-as` works; adb at `C:\Program Files (x86)\Android\android-sdk\platform-tools`):
```
# phone tile count (PKG = com.companyname.mapatur.app)
adb exec-out run-as PKG sh -c 'find files/dem-cache/gugik/16 -type f | wc -l'
# desktop reference count (the comprehensive set lives here)
find "C:/Users/<user>/AppData/Local/User Name/com.companyname.mapatur.app/Data/dem-cache/gugik/16" -type f | wc -l
```
The phone count MUST match the desktop (e.g. 7338). If the phone is short, push the missing tiles from the
desktop (the bundled package alone is only ~4265 tiles and has gaps over the Orla Perć core):
```
# diff: list both (relative paths under 16/), comm -23 desk phone > missing.txt
tar --force-local -C "<DESK>/dem-cache/gugik/16" -cf missing.tar -T missing.txt   # ~800 MB
adb push missing.tar /data/local/tmp/ && adb shell chmod 644 /data/local/tmp/missing.tar
adb exec-out run-as PKG sh -c 'cd files/dem-cache/gugik/16 && tar -xf /data/local/tmp/missing.tar'
adb shell rm /data/local/tmp/missing.tar
```
NOTE: the `adb exec-out run-as ... tar -xf -` STDIN pipe HANGS — use the push-to-/data/local/tmp + run-as
extract path above (app-uid can read the 644 tmp file). The per-tile build only re-runs on a camera move,
so after pushing, pan the camera to see `cached` jump and the 1 m detail fill in.

## Route „przez Granaty" zamiast Żlebem Kulczyńskiego — recurring, DON'T re-diagnose

If a planned ridge route descends **via Granaty** instead of the **Żleb Kulczyńskiego** (or "enters the żleb and
turns back"), it is a **DATA** regression, not code — and it **recurs after re-downloading trails**. The full
routing fix is already in code (`simplificationEpsilonMeters: 0.0`, `OverpassResponseParser` member-stitching,
`TrailRoutePlanner` snap, `RouteProfile.ShortestDistance`) — **do NOT touch or revert it.** A "Pobierz szlaki"
re-download can drop the żleb's lower connector (Kozia Dolinka → Czarny Staw) → the descent dead-ends → route
goes around via Granaty. **Fix = re-download trails with the WHOLE route area in frame (zoom out so the valley
below the żleb is visible).** Full procedure + 10-second DB diagnostic in
[`docs/TRAIL-ROUTING-ZLEB.md`](docs/TRAIL-ROUTING-ZLEB.md) — read it before spending any time on routing.

## Testing Conventions

### TDD Workflow
- Always write failing tests BEFORE implementation
- Use AAA pattern: Arrange-Act-Assert
- One assertion per test when possible
- Test names describe behavior: "should_return_empty_when_no_items"

### Test-First Rules
- When I ask for a feature, write tests first
- Tests should FAIL initially (no implementation exists)
- Only after tests are written, implement minimal code to pass
