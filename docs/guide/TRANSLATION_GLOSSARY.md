# Translation glossary (English – Hungarian)

The terms the Hungarian interface uses, so that every page says the same thing for the same thing. Add a term here
before using it in more than one place; change a term here first, then in `src/frontend/web/app/locales/hu/`. How
strings are added: [TRANSLATION.md](TRANSLATION.md).

Status: first version (2026-11-27), written for the tickets, inventory and kiosk screens; extended the same day for
the dashboard home page, escalations, the task board, the sign-in pages and the shared page parts; extended again for
machines, machine groups, the plant map, telemetry, client PCs, the people pages, user settings and help. Terms marked **review** were
chosen with an alternative in mind; the owner decides.

## Style

* **Buttons and menu items** are nouns of action, the neutral form Hungarian software uses: *Mentés*, *Mégse*,
  *Lezárás*, *Nyugtázás*, *Szerkesztés*. No exclamation marks.
* **Sentences that address the reader** avoid a pronoun where they can (*A mező kitöltése kötelező.*). Where a verb
  must address the reader, the informal imperative is used (*Válassz állomást*), as on a shop-floor terminal.
  **review**: formal (*Válasszon*) is the alternative; whichever is chosen must be used everywhere.
* **Sentence case**, as in English: only the first word and names are capitalised (*Új hibajegy*, not *Új Hibajegy*).
* **Counts**: no plural after a numeral (*3 hibajegy*, *1 alkatrész*, *12 tétel*). Messages with a count have a single
  Hungarian form.
* **Dates** keep the app's one format, `2026-11-27 14:30` (year-month-day order, which Hungarian also uses); weekdays
  are abbreviated *H, K, Sze, Cs, P, Szo, V*; relative times read *most*, *5 perce*, *3 órája*, *2 napja*.
* **Numbers** use the Hungarian separators where the app formats numbers (`1 250,5`); codes, ids and serial numbers
  stay as written.
* Product names, abbreviations and codes stay untranslated: Heimdall, QR, SLA, PLC, OEE, MTTR, Lua, Identity Studio.

## Terms

### Maintenance and tickets

| English | Hungarian | Notes |
| --- | --- | --- |
| ticket | hibajegy | plural *hibajegyek*; **review**: *munkalap* is closer to a work order, *bejelentés* to a report |
| new ticket / report a fault | új hibajegy / hiba bejelentése | |
| work order | munkalap | not used for tickets |
| task (task board) | feladat | *feladattábla* for the board |
| ticket template | hibajegysablon | *sablon* alone where the context is clear |
| status | állapot | |
| Open | Nyitott | ticket status |
| In progress | Folyamatban | |
| Pending (waiting) | Várakozik | **review**: *Függőben* |
| Resolved | Megoldva | |
| Closed | Lezárva | |
| resolve (action) | megoldás; button *Megoldás* | dialog title *{szám} megoldása*, confirm *Megoldás rögzítése*; **review** |
| close (a ticket) | lezárás; button *Lezárás* | *Bezárás* is for closing a dialog or panel |
| reopen | újranyitás | |
| priority | prioritás | |
| Low / Medium / High / Critical | Alacsony / Közepes / Magas / Kritikus | |
| pending reason | várakozás oka | |
| waiting for parts | alkatrészre vár | |
| assignee, assigned to | felelős | **review**: *hozzárendelve* |
| assign | hozzárendelés | |
| reserve (a ticket) | lefoglalás | *Lefoglalva* as a state |
| start work | munka megkezdése | button *Munka indítása* |
| take over | átvétel | |
| pick up, claim | elvállalás | button *Elvállalom*; **review** |
| check in (QR, at the station) | bejelentkezés | *Bejelentkezés az állomásnál* |
| hand over | átadás | *Átadás neki* for hand over to a person |
| hold, put on hold | várakoztatás | the chip then reads *Várakozik* |
| due, deadline | határidő | |
| overdue | lejárt | |
| downtime | állásidő | |
| line stop | sorleállás | |
| issue type, category | hibatípus | |
| comment | megjegyzés | |
| attachment | melléklet | |
| history, timeline | előzmények | |
| change history | változásnapló | |
| linked task | kapcsolódó feladat | |
| tag | címke | |
| kanban board | tábla | *Kanban-tábla* where the word board alone is unclear; **review** |
| SLA duration | *2 ó 15 p* | hours *ó*, minutes *p*; **review** |
| task severity | Kisebb / Mérsékelt / Jelentős / Kritikus | **review** |
| list | lista | |

### Closing note

| English | Hungarian | Notes |
| --- | --- | --- |
| closing note | lezáró jegyzet | **review**: *zárójelentés*, *lezárási jegyzőkönyv* |
| issue (the closing note's field) | probléma | |
| root cause | gyökérok | |
| immediate action | azonnali intézkedés | |
| long-term action | hosszú távú intézkedés | |
| technician's note | karbantartói megjegyzés | |
| required field | *Kötelező mező: {mező}.* | |
| original note | eredeti jegyzet | legacy and script notes |

### Escalation

| English | Hungarian | Notes |
| --- | --- | --- |
| escalation | eszkaláció | |
| escalate | eszkalálás; button *Eszkalálás* | |
| escalation level | eszkalációs szint | *1. szint* |
| acknowledge | nyugtázás; button *Nyugtázás* | |
| acknowledged | nyugtázva | *Nyugtázta: X, 5 perce* |
| de-escalate | visszavonás | *Eszkaláció visszavonva*; **review** |
| escalation matrix | eszkalációs mátrix | |

### Inventory

| English | Hungarian | Notes |
| --- | --- | --- |
| inventory (the page) | készlet | **review**: *raktár* names the place, *készlet* the stock |
| spare part, part | alkatrész | *pótalkatrész* only where spare is the point |
| stock, quantity on hand | készlet, készleten lévő mennyiség | |
| in stock | készleten | |
| out of stock | elfogyott | |
| low stock | alacsony készlet | |
| warehouse, storage location | raktár, tárolóhely | |
| bin, shelf | polc, rekesz | |
| reorder point | újrarendelési szint | |
| minimum stock | minimális készlet | |
| adjust stock | készletkorrekció | |
| add to stock / take out of stock | bevételezés / kivételezés | |
| dispatch (provisioning) | kiadás | the *Provisioning* tab is *Kiadás*; **review** |
| bulk (not serialized) | mennyiségi | **review**: *ömlesztett* |
| serialized | sorozatszámos | |
| cost centre | költséghely | |
| blueprint template | tételsablon | |
| donor (part kept for parts) | bontásra | **review** |
| obsolete | elavult | |
| decommission | kivonás | |
| operational state | üzemállapot | Működik / Korlátozott / Meghibásodott |
| coverage | fedezett / többlet / hiány / kritikus | |
| subsystems (schematic) | Vezérlő, Mozgatás, Pneumatika, Kamerarendszer, Biztonság | **review**: *Mozgatás* (kinematics), *Kamerarendszer* (vision) |
| use (a part on a ticket) | felhasználás | |
| install on a station | beépítés | *Beépítés állomásra* |
| remove from a station | kiszerelés | |
| part number | cikkszám | |
| serial number | sorozatszám | |
| condition | állapot | |
| New / Used / Refurbished / Defective / Scrapped | Új / Használt / Felújított / Hibás / Selejtezett | |
| supplier | beszállító | |
| lead time | szállítási idő | |
| unit cost | egységár | |
| audit log | eseménynapló, napló | |
| lifecycle transition | életciklus-váltás | |

### Plant and people

| English | Hungarian | Notes |
| --- | --- | --- |
| station | állomás | |
| machine | gép | |
| production line | gyártósor | |
| plant | üzem | |
| shift | műszak | |
| operator | operátor | **review**: *gépkezelő* |
| technician | karbantartó | **review**: *technikus* |
| kiosk, terminal | terminál | the shop-floor screen at a station (*Állomásterminál*); *kioszk* in technical texts only |
| PLC states | ÜZEMEL / VÁRAKOZIK / FIGYELEM / KARBANTARTÁS / HIBA / ELAVULT / NINCS JEL | upper case as on the terminal; **review** |
| workstation token | munkaállomás-token | |
| personnel group | munkacsoport | **review**: *személyzeti csoport* |
| Process Engineering / Product Owner | Folyamatmérnökség / Termékgazda | **review** |
| client PC | kliens PC | |
| dashboard | irányítópult | |
| settings | beállítások | |
| organisation | szervezet | |

### Roles

The role catalogue's names (`common.roles.*`); the stored role codes never change.

| English | Hungarian | Notes |
| --- | --- | --- |
| System Administrator | Rendszergazda | |
| Platform Administrator | platformadminisztrátor | *Heimdall platformadminisztrátor*, *(régi)* for the legacy role |
| Plant Director | Üzemigazgató | |
| Plant Operations Manager | Üzemvezető | **review** |
| Plant Engineering Manager | Üzemi mérnökségvezető | **review** |
| Senior Engineering Manager | Vezető mérnökségvezető | **review** |
| Engineering Group Leader | Mérnöki csoportvezető | |
| Shift Leader | Műszakvezető | |
| Lead Engineer / Controls Engineer / Engineer | Vezető mérnök / Irányítástechnikai mérnök / Mérnök | |
| Maintenance Technician | Karbantartó | as *technician* above |
| Operative Line Planner | Operatív gyártástervező | **review** |
| IT Infrastructure / IT Site / Engineering Administrator | IT-infrastruktúra- / Telephelyi IT- / Mérnöki adminisztrátor | |
| User | Felhasználó | |
| responsible engineer (escalation target) | felelős mérnök | |

### Tasks, dashboard and sign-in

| English | Hungarian | Notes |
| --- | --- | --- |
| blocker, blocked, blocked by | akadályozó feladat, Akadályozva, Akadályozó feladatok | *Akadályok* for the panel; **review** |
| dependency | függőség | |
| severity | súlyosság | |
| unassigned | Nincs felelős | *Nincs hozzárendelve* for an escalation target |
| due soon / overdue {date} | Hamarosan esedékes / Lejárt: {dátum} | |
| To do | Teendő | task status category |
| mention | említés | *Feladatokban említve* |
| scope (task overview) | kör | **review**: *hatókör* |
| board / list / overview | Tábla / Lista / Áttekintés | |
| sign in | bejelentkezés | the same word as the station check-in; the context tells them apart; **review** |
| invitation | meghívó | |
| reset password | jelszó visszaállítása | |
| offline / reconnected | Nincs kapcsolat / Újra kapcsolódva | |
| controller (client PC) | vezérlő | **review**; *kliens PC* stays for the link |
| mean time to resolve / to react | átlagos megoldási idő / átlagos reakcióidő | |
| pinned telemetry, unpin | kitűzött telemetria, levétel | **review** |
| duration in days | *{d} n* | with *ó* and *p*; **review** |
| needs attention / awaiting close | figyelmet igényel / lezárásra vár | |

### Escalation matrix and templates

| English | Hungarian | Notes |
| --- | --- | --- |
| threshold | küszöb | |
| ticket class (matrix row) | hibajegy-osztály | **review** |
| change note | változás indoka | **review** |
| built-in default / in force / inherited | beépített alapértelmezés / érvényes / örökölve | |
| version N | N. verzió | |
| incident monitor | Hibamonitor | **review**: *Hibajegymonitor* |
| catalogue revision | katalógusrevízió | |
| retired / migrated (template definition) | Kivezetve / Átemelve | **review** |
| error group / error word | hibacsoport / hibaszó | *hibaszó* **review** |
| function block | funkcióblokk | |
| asset template, instance | tételsablon, példány | |
| identifier pattern | azonosítóminta | |
| dry run | próbafuttatás | |
| tracking type | nyilvántartás módja | **review** |
| In service (operational state) | Javítás alatt | **review** |
| Production Certified Mode | Éles üzemmód | **review** |

### Machines, plant map and telemetry

| English | Hungarian | Notes |
| --- | --- | --- |
| component (of a machine or controller) | komponens | an installed part stays *beépített alkatrész*; **review** |
| machine group / sub-group | gépcsoport / alcsoport | |
| group types | Üzletág / Projekt / Gyártósor / Részsor / Gép / Technológiai / Vevő / Kézi | *Részsor* **review** |
| recipe (grouping, delegation) | recept; *kiosztási szabály* for a delegation recipe | **review** |
| coverage | lefedettség | |
| escalation ladder | eszkalációs lépcső | **review** |
| service journal | szerviznapló | |
| schematic | kapcsolási rajz | **review** |
| digital twin | digitális iker | |
| quick view | gyorsnézet | **review** |
| live state | élő állapot | |
| live PLC states (sentence case) | Üzemel / Várakozik / Figyelem / Hiba / Karbantartás / Nincs jel | upper case on the terminal (above) |
| Operational (badge) | Üzemben | |
| decommission / dismantle / disposition | üzemen kívül helyezés (*Üzemen kívül*) / teljes leszerelés / kivonás | **review** |
| BOM | darabjegyzék | |
| binding (telemetry to a component) | hozzárendelés | **review** |
| metric | mérőszám | **review** |
| data point catalogue | adatpont-katalógus | |
| layout template | elrendezéssablon | |
| alert rule | riasztási szabály | |
| telemetry hub | telemetriaközpont | **review** |
| reporting / silent (station) | jelentkező / néma | **review** |
| pin (on the map or floor plan) / place on the plan | jelölő / elhelyezés | **review** |
| preset (telemetry bubble) | előbeállítás | **review** |
| throughput, rate, tact time | kibocsátás, ütem, ütemidő | |
| yield / first-pass yield | kihozatal / első menetes kihozatal | **review** |
| scrap | selejt | |
| parts per hour | db/ó (*Darab / óra* as a column title) | |
| active power / line frequency | hatásos teljesítmény / hálózati frekvencia | |
| online / offline (controller) | elérhető / nem elérhető | badge *ELÉRHETŐ* / *NINCS JEL*; **review** |
| DXF handle | DXF-azonosító | **review** |
| spatial anchors / lateral link | Elhelyezett elemek / oldalirányú kapcsolat | **review** |
| hostname / edge controller | gépnév / peremvezérlő | |
| quick metrics (pinned on a client PC) | gyorsmutatók | *Kitűzés a gyorsmutatók közé* |
| schedules (team) | Műszak / Irodai munkaidő / Készenlét | |

### People, settings and help

| English | Hungarian | Notes |
| --- | --- | --- |
| delegation | kiosztás | routes work to teams, hence not *helyettesítés*; **review** |
| dedication, dedicated to | kijelölés, *Kijelölve ide* | *kijelölési tábla* for the board; **review** |
| discipline | szakterület | Gépészet, Irányítástechnika, Villamosság, Biztonság, Minőség, Folyamat, Szerszámozás, Általános |
| incident log | hibanapló | |
| Telemetry Studio | Telemetriastúdió | **review** |

### Generated ticket text

| English | Hungarian | Notes |
| --- | --- | --- |
| Technician On-Site Check-In: {station} | Karbantartó a helyszínen: {station} | QR check-in ticket title, shown translated, stored English; **review** |
| Physical QR scan check-in verified by {name}. | Helyszíni QR-kódos bejelentkezés, igazolta: {name}. | **review** |
| Operator note: {note} | Operátor megjegyzése: {note} | |
| probe state: threshold exceeded / alarm bit set / rate-of-change spike / within limits | Küszöb túllépve / Riasztásbit aktív / Hirtelen változás / Tűréshatáron belül | *Hirtelen változás* **review** |

### Messages

| English | Hungarian | Notes |
| --- | --- | --- |
| read only | Csak olvasható | |
| shared (no organisation) | közös (nincs szervezete) | |
| not found / no access / could not load | Nem található ilyen … / Nincs hozzáférésed ehhez: … / Nem sikerült betölteni: … | the noun stays singular nominative |
| No … yet / to show / match the filters | Még nincs … / Nincs megjeleníthető … / Nincs a szűrőknek megfelelő … | |
| someone else changed it | Valaki más módosította, mióta betöltötted | concurrency conflict |
