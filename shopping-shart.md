# Hushållets inköpslista i en gruppchatt

Hushållet har valt att flytta inköpslistan från Messenger till en privat Telegram-grupp med en bot ansluten till NetDaemon. Alla medlemmar ska se både det som skrivs och appens kvittenser i samma grupptråd. Det ska räcka att skriva varans namn. Home Assistant-integrationen tas upp senare.

## Beslutat beteende

| Meddelande i gruppen | Vad som händer |
| --- | --- |
| `bananer, frysta ärtor och diskmedel` | Modellen tolkar varje vara som ett tillägg, jämför med den aktuella listan och väljer butiksavdelning. |
| `glöm inte kaffet` | Om kaffe redan finns på listan behålls raden och mängden. |
| `ett paket kaffe till` | Modellen ökar mängden på befintlig kafferad när mängden är känd. |
| `ta bort ett paket smör` | Två paket smör blir ett. Kvittensen visar både avdraget och återstående mängd. När sista paketet tas bort försvinner raden. |
| `ta bort smör` | Hela smörraden stryks. |
| `jag menade konserverade ärtor` | Om raden går att identifiera ändrar modellen både varan och avdelningen, från Frys till Skafferi. |
| `Visa inköpslistan` | Appen visar hela listan i den gemensamma avdelningsordningen. Bara avdelningar som innehåller varor visas. |
| `Ny lista` | Appen avslutar den aktuella listan, öppnar en tom lista och bekräftar i gruppen. |
| Röstmeddelandet ”lägg till mjölk och stryk bananerna” | Appen visar vad den hörde, stryker bananerna om raden är entydig och visar listan med mjölken under Mejeri. |

### Röstmeddelanden i Telegram

När någon spelar in ett röstmeddelande i gruppen hämtar appen ljudet med Telegrams `getFile`. Appen skickar ljudet till ElevenLabs Scribe v2 via OpenRouters `/audio/transcriptions` med svenska som språk (`sv`). Modell-ID:t konfigureras med `ShoppingList:TranscriptionModel` och har standardvärdet `elevenlabs/scribe-v2`. Båda modellanropen använder den befintliga OpenRouter-nyckeln. Ljudet hanteras i minnet. För tolkningen av varorna får Gemini Flash-Lite sedan transkriberingen och den aktuella listan på samma sätt som vid ett skrivet meddelande. Även ”Visa inköpslistan” och ”Ny lista” kan sägas som fristående kommandon. [Telegram getFile](https://core.telegram.org/bots/api#getfile) · [OpenRouters transkriberings-API](https://openrouter.ai/docs/guides/overview/multimodal/stt)

Kvittensen börjar med **Jag hörde ”…”** så att familjen kan upptäcka en felhörning. Om ljudet inte går att hämta eller transkriberingen misslyckas eller är tom får gruppen ett felmeddelande och listan behålls. Vid pausad AI-tolkning hämtas inget ljud. Skrivna listkommandon fungerar fortfarande.

### Modellen tolkar och kategoriserar

Appen anropar en OpenAI-kompatibel modell med stöd för verktygsanrop. Bas-URL och modellnamn är konfigurerbara. Anropet autentiseras med en bearer-token som tillhandahålls som hemlighet vid drift.

För första provet används OpenRouter med bas-URL `https://openrouter.ai/api/v1` och modell-ID `google/gemini-2.5-flash-lite`. OpenRouter listar stöd för `tools` och `tool_choice` för modellen. [OpenRouters modelluppgifter](https://openrouter.ai/api/v1/models/google/gemini-2.5-flash-lite/endpoints)

Modellen får det nya meddelandet, den aktuella listans rader med stabila ID:n och en fast uppsättning svenska butiksavdelningar. Listan över avdelningar är gemensam för verktygen och visningen. Exempel på avdelningar är **Frukt & grönt**, **Mejeri**, **Skafferi**, **Frys** och **Hushåll**.

- `add_item` lägger till en vara med namn, avdelning och eventuell mängd och enhet.
- `update_item` ändrar en befintlig rad med hjälp av dess ID. En rättelse kan ändra namn och avdelning samtidigt.
- `remove_item` stryker en uttryckligen angiven vara, exempelvis vid `ta bort bananerna`. Appen kontrollerar radens ID och sparade namn. Kvittensen visar varan under **Borttaget**, följt av den återstående listan. Om sista varan stryks anger kvittensen att listan är tom.

Modellen avgör om två formuleringar avser samma inköp. En påminnelse om kaffet kan lämnas utan åtgärd. Vanlig mjölk och laktosfri mjölk kan behöva varsin rad. Även ett rent samtalsmeddelande kan lämnas utan åtgärd.

### C# utför kommandona och visar listan

Appen känner igen `Ny lista` och `Visa inköpslistan` som fristående kommandon. Frågan ”ska vi börja på en ny lista efter helgen?” ska lämna den aktuella listan intakt. Båda kommandona fungerar även när modellen är otillgänglig.

Vid exempelvis `ta bort kött` slår C# upp hela varunamnet bland listans rader och använder den sparade radens ID direkt. Detta gäller även `stryk`, `radera` och `plocka bort`. Böjningar och sammansatta önskemål går vidare till den vanliga modelltolkningen.

### Kvittens i gruppchatten

När ändringarna från ett meddelande har sparats skickar appen en kvittens med hela den aktuella listan. C# använder samma avdelningar och sortering som för `Visa inköpslistan`. En grön bock (✅) markerar varje rad som skapades av just det meddelandet. Markeringen syns även i ren text. Befintliga varor behåller sin plats, även när någon har påmint om dem eller ändrat mängden. Vid nästa kvittens räknas bara de nya raderna från nästa meddelande. En vanlig visning har inga nyhetsmarkeringar.

Om äpplen och diskmedel redan finns på listan och någon skriver `bananer, frysta ärtor och diskmedel` blir kvittensen:

> **Frukt & grönt**\
> Äpplen\
> ✅ Bananer
>
> **Frys**\
> ✅ Frysta ärtor
>
> **Hushåll**\
> Diskmedel

## Implementation i NetDaemon

- En `ShoppingListApp` följer repots mönster med `ReactiveApp` och `IAsyncInitializable`. Den tar emot meddelanden från transporten, använder hushållets lista och skickar kvittensen till ursprungssamtalet. Appens egna svar filtreras bort.
- En separat anslutning till den valda chattjänsten sköter transporten. Appen behandlar meddelandena i turordning så att varje modellbeslut utgår från den senast sparade listan.
- Regler för giltiga avdelningar, mängder och presentation hör hemma i `Domain/`. C# validerar verktygsanropen, bland annat att ett rad-ID som ska uppdateras tillhör den aktuella listan.
- SQLite på en beständig volym är föreslagen lagring. Alla ändringar för ett inkommande meddelande sparas tillsammans med dess meddelande-ID i en transaktion. Då kan ett avbrutet meddelande behandlas igen och en återleverans av ”ett paket kaffe till” ger bara en ökning. Det gäller även listbytet vid `Ny lista`.

## Privat inköpsgrupp i Telegram

### Drift i NetDaemon

Appen upptäcks som `ShoppingListApp` och aktiveras med `ShoppingList:Enabled` i värdens privata konfiguration. Fälten finns i [appsettings.example.json](appsettings.example.json). Ange gruppens verifierade negativa `ChatId`, en absolut `DatabasePath` på en beständig skrivbar volym, `TelegramToken` och OpenRouters `ModelToken`. Använd en slumpmässig 32-byte `StorageKey` i base64 och förvara den i hemlighetskonfigurationen separat från datavolymen. Behåll samma nyckel vid omstart och återställning. Variabler som `ShoppingList__TelegramToken` kan sättas i NetDaemon-processens miljö. Vid återkallat samtycke sätter operatören `ShoppingList:AiEnabled` till `false` och startar om appen. Listkommandona fungerar även i pausat läge.

SQLite sparar ett AES-GCM-krypterat tillstånd med hela listan, nyligen behandlade meddelande-ID:n och väntande kvittenser i samma skrivning. Efter ett avbrott skickas väntande kvittenser igen. Vid avbrott precis efter att Telegram tagit emot ett svar kan samma kvittens visas två gånger. Första versionens avdelningsordning följer ordningen i `ShoppingList.Departments`.

På driftvärden ligger grupp-ID, aktivering, modell och databassökväg i `nd5/appsettings.json`. NetDaemon läser samma `ShoppingList`-sektion från värdens separata `nd5/apps/private/shopping-secrets.yaml` för `TelegramToken`, `ModelToken` och `StorageKey`. Hemlighetsfilen ligger utanför Git och releasepaketet. Värden lagrar YAML-värdena i klartext och åtkomsten till filen behöver begränsas. Den krypterade databasen finns i `/config/netdaemon-shopping/inkopslista.db` inuti tillägget.

Hushållets bot har användarnamnet `@helltrsoms_matlista_bot`.

Tomas har bekräftat att han och hans fru båda har samtyckt till att boten använder AI för att tolka deras inköpsmeddelanden. Hon ansluter till den privata gruppen med kännedom om hur boten fungerar. Designen utgår från att deras samtycke omfattar just denna användning. Var och en kan återkalla sitt samtycke. Om någon gör det ska boten pausa AI-tolkningen av den gemensamma listan.

### Skapa boten och gruppen

1. Öppna den officiella [BotFather](https://t.me/BotFather) i Telegram och välj **Start**. Skicka `/newbot`, ange ett visningsnamn och välj ett ledigt användarnamn som slutar på `bot`. Spara botens API-token som en hemlighet.
2. Skicka `/setprivacy` till BotFather, välj boten och sedan **Disable**. Det gör att boten får vanliga varumeddelanden utan omnämnande. Om boten redan fanns i gruppen när inställningen ändrades behöver den tas bort och läggas till igen. [Telegram om Privacy Mode](https://core.telegram.org/bots/features#privacy-mode)
3. Välj **Ny grupp** i Telegram, lägg till hushållets andra medlem och ge gruppen ett namn. Behåll den privat. Öppna gruppinformationen, välj **Lägg till medlemmar** och sök efter botens exakta användarnamn. Lägg till den som vanlig medlem med rätt att skicka meddelanden. [Telegrams gruppguide](https://telegram.org/faq#q-how-do-i-create-a-group)
4. Vid inkoppling skriver Tomas en överenskommen testfras i gruppen. Läs gruppens numeriska `chat.id` från just den meddelandehändelsen med botens egen token och bind NetDaemon till ID:t före listbehandling. Verifiera sedan att vanlig text ger en kvittens i gruppen som båda deltagarna ser. [Telegram Bot API](https://core.telegram.org/bots/api#getupdates)

NetDaemon kan hämta nya meddelanden med utgående HTTPS via `getUpdates` (long polling), filtrera på den konfigurerade gruppens `chat.id` och svara med `sendMessage` till samma ID. Telegram stöder fetstil för nyskapade rader. Boten kan tolka `Ny lista` och `Visa inköpslistan` som vanlig svensk text. Telegram behåller ej mottagna uppdateringar i högst 24 timmar. [Telegram Bot API](https://core.telegram.org/bots/api#getting-updates) · [sendMessage](https://core.telegram.org/bots/api#sendmessage)

Botvillkorens avsnitt 4.3 behandlar uppgifter som användaren frivilligt lämnar direkt till boten efter information och individuellt, aktivt och återkalleligt samtycke. Telegrams innehållsvillkor anger att AI-undantag kan medges med uttryckligt, informerat och fortlöpande samtycke från alla berörda för just det innehållet och den chatten. Modellen får endast de avsedda inköpsmeddelandena och nödvändiga listraderna för tolkning. Att denna användning omfattas av undantaget är hushållets arbetsantagande. [Botvillkor §4.3](https://telegram.org/tos/bot-developers#4-3-data-scraping) · [Innehållsvillkor för AI](https://telegram.org/tos/content-licensing#large-language-models-and-ai)

## Metas API och villkor för den befintliga gruppen

Granskat 22 november 2026. Messenger Platform beskriver en konversation mellan en person och en Facebook-sida. En prenumeration på sidans `messages` levererar meddelanden till sidan. Send API adresserar personen via ett sidspecifikt användar-ID (PSID). Vi har inte hittat någon publik behörighet, prenumeration eller sändningsadress som ger samma funktion i en befintlig privat Messenger-grupp. Metas dokumentation om gruppbotar gäller produkten Workplace. [Messenger Platform](https://developers.facebook.com/documentation/business-messaging/messenger-platform/overview) · [Conversation](https://developers.facebook.com/docs/graph-api/reference/conversation/) · [Workplace-gruppbotar](https://developers.facebook.com/docs/workplace/bots/)

Facebook lanserade även Chat Extensions för vanliga Messenger-grupper 2017, med delning av exempelvis en Spotify-låt i gruppen. Den lanseringen beskriver ingen behörighet att prenumerera på gruppens löpande fritext. Meta beskriver också hur deltagare kan anropa Metas egen AI i gruppen med ett omnämnande. Vi har inte hittat någon motsvarande anslutning för vår app och modell som reagerar när någon bara skriver `mjölk`. [Facebooks lansering av Chat Extensions](https://about.fb.com/news/2017/04/messenger-f8/) · [Metas beskrivning av AI i gruppchattar](https://about.fb.com/news/2023/09/privacy-matters-metas-generative-ai-features/)

Meta anger att automatiserad hämtning av data från Facebook kräver förhandstillstånd. I den arkiverade lydelsen av villkoren för automatiserad insamling, punkterna 2–4, beskriver Meta uttryckligt skriftligt tillstånd, avgränsat ändamål och användning av insamlade data. Hushållets inbjudan ger en deltagare tillträde till gruppen. Ett tillstånd från Meta för den automatiserade läsningen och användningen måste bedömas separat. Metas identitetsregler gäller också ett eventuellt extra personkonto för agenten. [Metas förklaring om automatiserad insamling](https://about.fb.com/news/2021/04/how-we-combat-scraping/) · [Villkor för automatiserad insamling](https://www.facebook.com/legal/automated_data_collection_terms) · [Arkiverad avtalstext](https://archive.vn/2026.09.16-133320/https%3A/www.facebook.com/legal/automated_data_collection_terms) · [Metas identitetsregler](https://www.meta.com/safety/communities/law/guidelines/)

**Konsekvens för designen:** Det tidigare förslaget att prova `mautrix-meta` med familjens grupp utgår. Bryggans egen dokumentation beskriver inloggning via en användarsession. Vi saknar belägg för att Meta har auktoriserat metoden för vår användning. Samma tillståndsfråga gäller en webbläsarrobot som läser chatten. För att återuppta gruppdesignen behövs en dokumenterad Meta-metod för både läsning och svar i privata grupper, eller ett uttryckligt Meta-besked som täcker konto, metod och användning av meddelandena. EU:s interoperabilitet för Messenger gäller anslutning mellan meddelandetjänster och ger ingen dokumenterad botbehörighet för vår app. [Bryggans autentisering](https://docs.mau.fi/bridges/go/meta/authentication.html) · [EU-kommissionen om interoperabilitet](https://digital-markets-act.ec.europa.eu/businesses-portal/messaging-interoperability_en)

**Källbegränsning:** Facebook visade en inloggningssida vid direktkontroll av användarvillkoren och insamlingsvillkoren. Utvecklarvillkorens huvudsida begränsade också åtkomsten. Den exakta aktuella svenska avtalslydelsen har därför inte verifierats. Bedömningen bygger på Metas läsbara produktdokumentation, Metas publicerade regelförklaring och arkiverade avtalstexter. [Facebooks användarvillkor](https://www.facebook.com/legal/terms) · [Meta Platform Terms](https://developers.facebook.com/terms/)

## Bortvalt alternativ med direktmeddelanden till en sida

Varje medlem skulle ha en egen Messenger-chatt med sidan. Alla skulle kunna hämta samma sparade lista, men bara avsändaren skulle se sitt meddelande och dess kvittens. Därför är sidflödet bortvalt. Nedan finns det undersökta API-flödet som referens.

1. **Registrering.** Skapa en Meta-app med Messenger som användningsfall och koppla en Facebook-sida. En behörig administratör godkänner åtkomsten och utfärdar en Page access token. Metas guide listar `pages_messaging`, `pages_manage_metadata`, `pages_show_list`, `pages_read_engagement` och beroendet `business_management` för sitt inloggningsflöde. Verifiera i App Dashboard vilka som behövs för just den egna sidan. Standard Access gäller rollbundna tester. För verkliga användare måste åtkomstnivå, Business Verification och eventuell App Review klarläggas. Meta beskriver ett granskningsundantag för meddelanden enbart för den egna sidan. Sidan i sig bekräftar inte att ett privat hushålls användningsfall är godkänt. [Metas krav och behörigheter](https://developers.facebook.com/documentation/business-messaging/messenger-platform/overview)
2. **Inkommande anslutning.** Exponera en avgränsad HTTPS-webhook. Vid `GET` kontrollerar mottagaren `hub.mode` och `hub.verify_token` och returnerar `hub.challenge`. Välj objektet `page` och fältet `messages`. Koppla appens prenumeration till sidan via `POST /v27.0/{page-id}/subscribed_apps` med `subscribed_fields=messages`. Vid leverans verifieras `X-Hub-Signature-256` med HMAC-SHA256 över de råa POST-byten och appens App Secret innan innehållet behandlas. [Messenger-webhooks](https://developers.facebook.com/documentation/business-messaging/messenger-platform/webhooks) · [Sidans prenumeration](https://developers.facebook.com/docs/graph-api/webhooks/getting-started/webhooks-for-pages)
3. **Mottagning i NetDaemon.** Kontrollera sid-ID och tillåtna hushållsmedlemmars PSID innan en avsändare får läsa eller ändra listan. En medlem ansluts genom att skriva till sidan och få sitt PSID godkänt av hushållet. Informera om boten och om att varor som skickas i en enskild chatt blir synliga för övriga medlemmar. Ta bara emot inkommande text. Spara händelsen med `message.mid` som dubblettnyckel innan webhooken svarar HTTP 200. Bearbeta sedan listans händelser i turordning. En återleverans får aldrig dubbla mängden. [Metas format för meddelandehändelser](https://developers.facebook.com/documentation/business-messaging/messenger-platform/webhooks)
4. **AI och lagring.** Lokala kommandon går direkt till listhanteringen. Skicka endast varutext och relevanta listrader till modellens endpoint. Håll PSID, Page access token och App Secret utanför modellkontexten. Vid extern inferens behöver leverantörens skriftliga villkor täcka behandling för appens räkning, underleverantörer, radering och eventuell lagring. Egen träning på meddelandena är ett annat ändamål. Beskriv delningen inom hushållet, modellbehandlingen och hur radering begärs i appens integritetspolicy. Detta behöver bedömas för den faktiska leverantören före drift. [Metas frågor om datahantering](https://developers.facebook.com/docs/resp-plat-initiatives/individual-processes/data-handling-questions/faqs/) · [Arkiverade Platform Terms, avsnitt 3–5](https://github.com/OpenTermsArchive/contrib-versions/blob/main/Facebook/Developer%20Terms.md)
5. **Svar.** Skicka den sparade kvittensen med sidans token via `POST /v27.0/{page-id}/messages`, med `recipient.id` satt till avsändarens PSID, `messaging_type=RESPONSE` och listan i `message.text`. Vanlig inkommande text öppnar normalt ett svarsfönster på 24 timmar för just den personen. Kontrollera fönstret även vid omförsök efter driftavbrott. En persons meddelande öppnar inget utskicksfönster till resten av hushållet. [Send API](https://developers.facebook.com/docs/graph-api/reference/page/messages/) · [Meddelandepolicy](https://developers.facebook.com/documentation/business-messaging/messenger-platform/policy)

## Butiker och avdelningsordning

Hushållet handlar normalt på ICA Supermarket Matfors och på Willys i Birsta, Sundsvall. Båda butikerna använder samma avdelningsordning i inköpslistan och i kvittenserna. Första versionen använder den gemensamma ordningen i ShoppingList.Departments. [ICA Supermarket Matfors](https://www.ica.se/butiker/supermarket/sundsvall/ica-supermarket-matfors-1003804/)
