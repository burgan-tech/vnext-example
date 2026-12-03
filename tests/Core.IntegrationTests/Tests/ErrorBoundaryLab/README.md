# error-boundary-lab — error boundary çözümlemesi, incident yüzeyleri, retry

## Neyi denetliyor

Dört iddia:

1. **Error boundary çözümlemesi.** Bir task hatası hangi boundary tarafından karşılanır
   (Task → State → Global), aynı seviyede hangi kural kazanır (`EffectivePriority` ASC →
   specificity DESC), ve her aksiyon (`abort`/`retry`/`rollback`/`notify`/`ignore`/`log`) instance'ı
   nereye götürür. Verdict, incident'ın `boundaryLevel` / `boundaryAction` alanlarından **doğrudan**
   okunur — dolaylı bir yan etkiden çıkarılmaz.
2. **Incident yüzeyleri.** State function'ın `incident` bloğu ve `GET .../instances/{id}` içindeki
   `metadata.incident` **birebir aynı** şekli taşır ve **içerik değil link** verir:
   `{ hasActiveIncident, active: { href }, history: { href } }`. `active` yalnız açık arıza varken
   görünür ve `GET .../instances/{id}/incidents/active`'i gösterir; kapalıyken o endpoint 404
   (`Instance:100037`) döner ki bu normal bir yanıttır. Geçmiş `GET .../instances/{id}/incidents`
   ile sayfalanır. Hepsi vnext `feature/incident-table` (issue #865) ile geldi.
3. **Retry.** `POST .../instances/{id}/retry` faulted olmayan instance'ı reddeder, hatayı silahlı
   bırakan retry yeniden fault eder, `{"attributes":{"shouldFail":false}}` ile yapılan retry aynı
   task'ı başarıya çevirir; ETag retry sonrası değişir (304 → 200).

4. **Script hatası incident'ı (vnext#1268).** `eb-scripts` akışında bir script'in hata atabildiği her
   yer için bir case: task input handler (iç exception'lı), aynı hata task-level abort ile, script
   task output handler (boundary yok / eşleşmeyen boundary), transition mapping, resource-lock key
   script'i, timer script'i ve otomatik transition kuralı. Client'ın gördüğü her şey — fault, tek
   incident, `errorCode`/`errorLayer`/`task`/`boundaryAction`/`message` — master'daki değerine
   sabitlenmiştir; stack trace API'de yoktur, veritabanından okunur (aşağıda).

## Neden var

`feature/incident-table` incident'ları `Instances.Incidents` jsonb kolonundan `InstanceIncidents`
tablosuna taşıdı, `HasActiveIncident`'ı denormalize kolon yaptı, state function'a `incident` bloğunu
(`ResponseShapeVersion` v8) ve yeni geçmiş endpoint'ini ekledi. Bunlar unit + Postgres testleriyle
doğrulandı; **kontratı yalnız çalışan bir instance doğrular**. Ayrıca vnext-example'da error boundary
hiç senaryo olarak yoktu (`TEST-SCENARIOS.md` girişinde kapsamda sayılıyordu ama satırı yoktu) ve
`POST .../retry` hiçbir testte çağrılmıyordu.

`eb-scripts` (vnext#1268, 2026-11-19): bir script hata attığında yazılan incident'ın `StackTrace` kolonu
boştu — master `ee768e14`'te bu akışın 14 incident'ının 14'ü boş ölçüldü; iç exception da, script'in
satırı da kayboluyordu. Düzeltme incident'ın görünen hiçbir alanını değiştirmemeli; bu paket o alanları
master'daki değerlerine sabitler.

Bu paket koşulurken **beş gerçek kusur** ortaya çıktı ve hepsi düzeltildi (aşağıdaki tabloya
bakın). İkisi çökme seviyesindeydi (migration FK şeması, incident'ın başka bir context tarafından
yeniden INSERT edilmesi), üçü davranışsaldı (abort'un iki incident yazması, yeniden fault eden
retry'ın Active olarak yerleşmesi, kurtulan instance'ın hâlâ aktif incident bildirmesi).

## Akış şeması

İki workflow üretilir (`build-error-boundary-lab.py`). İkiye bölünmesinin sebebi: workflow seviyesi
bir boundary **her** task için `HasAnyBoundary`'yi true yapar, dolayısıyla "hiçbir yerde boundary yok"
kontrolü global boundary ile aynı akışta yaşayamaz.

```
error-boundary-lab                         error-boundary-lab-global
  start → ready (hub)                        start → g-ready (hub)   [global: 503 → rollback]
    case-task-abort ─────────► F               g-case-global-rollback ──► rolled-back  (Global)
    case-task-rollback ──────► rolled-back     g-case-state-over-global ► notified     (State)
    case-within-level-order ─► rolled-back     g-case-unhandled-no-match► F (eşleşme yok)
    case-within-level-priority► notified
    case-retry-exhaust ──────► F  (retry tükendi → abort)
    case-retry-recover ──────► landed (3. denemede 200)
    case-ignore / case-log ──► landed
    case-unhandled ──────────► F  (boundary yok → işlenmemiş hata, vnext#1257)
    case-retry-endpoint ─────► F  (retry endpoint testleri)
    case-discard ────────────► F @ ready (marker + abort; hop discard + retry yeniden koşar)
    case-state-notify ───► zone-state-notify  ─► notified (State)
    case-precedence-… ───► zone-precedence    ─► F @ ready (Task, State'i yener; hop discard)
    case-secured ────────► zone-secured (queryRoles) ─auto secured-fail→ F @ zone-secured
```

**Zone state'ler tesadüf değil:** runtime'ın baktığı state boundary'si `instance.CurrentState`
üzerindedir. OnExecute (30) ChangeState'ten (50) önce, OnEntry (60) sonra koşar — yani bir
transition'ın task'ı **kaynak** state'in, zone'un `onEntries` task'ı **hedef** state'in boundary'sini
görür. State seviyesini deterministik yerleştirmenin tek yolu budur.

Hata enjeksiyonu iki kaynaktan: `.csx` içinde fırlatan script task (dış bağımlılık yok) ve MockLab
(`api/eb-lab/fail-500`, `fail-503`, `flaky` = 500,500,200).

## Nasıl çalıştırılır

Runtime **lokal derlenmiş** olmalı — bu özellikler henüz release edilmedi, container image'ı eski
kodu taşır.

```bash
# 1) altyapı (vnext çalışma alanı) — bbt-development ağını da yaratır
cd ../vnext/etc/docker && ./run-docker.sh

# 2) migration (InstanceIncidents tablosu). DbMigrator kendi Dapr sidecar'ını kapatır:
#    her koşudan ÖNCE sidecar'ı ayağa kaldırın.
docker compose up -d vnext-db-migrator-dapr
cd ../.. && dotnet run --project workers/BBT.Workflow.DbMigrator --launch-profile DbMigrator

# 3) dört host, her biri ayrı terminalde
dotnet run --project orchestration/BBT.Workflow.Orchestration.HttpApi.Host --launch-profile http
dotnet run --project execution/BBT.Workflow.Execution.HttpApi.Host --launch-profile http
dotnet run --project workers/BBT.Workflow.Workers.Inbox --launch-profile http
dotnet run --project workers/BBT.Workflow.Workers.Outbox --launch-profile http

# 4) MockLab (bu repo) — seed yalnız koleksiyon YENİYSE içeri alınır
cd ../vnext-example && docker compose up -d       # gerekirse: docker compose down -v && docker compose up -d

# 5) testler
cd tests/Core.IntegrationTests
dotnet test --settings test.runsettings --filter "FullyQualifiedName~ErrorBoundaryLab"
```

| Değişken | Anlamı |
| --- | --- |
| `VNEXT_BASE_URL` | Konteyner başlatmayı atlar, verilen orchestrator'a bağlanır (`test.runsettings` içinde `http://localhost:4201`). |
| `MOCKLAB_BASE_URL` | MockLab admin API'si; varsayılan `http://localhost:3001`. Ulaşılamazsa MockLab'a bağlı iki test **skip** olur, gerisi koşar. |

Bileşen değiştirdiyseniz: `python3 core/Workflows/error-boundary-lab/build-error-boundary-lab.py`
ve `VERSION`'ı **yükseltin** — yayınlanmış sürüm değişmezdir, aynı sürüme publish 409 döner ve
runtime eski gömülü script'i sunmaya devam eder.

## Beklenen sonuç

| Sınıf | Doğruladığı |
| --- | --- |
| `IncidentLifecycleTests` | Incident alanları (`errorCode`/`errorLayer`/`statusCode`/`task`/`traceId`), bloğun **link** taşıdığı ve ilan edilen `active.href`'in gerçekten cevap verdiği (test URL'i yeniden kurmaz, ilan edileni takip eder), state bloğu ile `metadata.incident`'in aynı olduğu, sayfalama (`hasNext`), retry'ın 400/200 davranışı, ETag 304→200. |
| `BoundaryLevelTests` | Task/State/Global verdict'leri; Task'ın daha spesifik State kuralını yenmesi (abort `zone-precedence`'ın onEntry'sinde: instance **kaynak** state `ready`'de durur, incident `state`'i yine `zone-precedence`); State'in Global'i gölgelemesi; "boundary var ama eşleşmiyor" kontrolü. |
| `WithinLevelOrderingTests` | Spesifik kuralın default wildcard'ı yenmesi, düşük priority sayısının kazanması, boundary transition'ı biten incident'ın **resolve** edilmesi. |
| `RetryPolicyTests` | `1 + maxRetries` çağrı, tükenince fallback kuralın uygulanması, 3. denemede kurtarma (incident **yok**; `httpAttempts` instance verisinden). Tükenme vakasında hop abort edilip atıldığı için (Phase 3) `httpAttempts` veride **yoktur** — denemeler MockLab'in istek logundan (`_admin/logs?route=/api/eb-lab/fail-500`, `baggage: workflow.instance.id`) instance başına sayılır: tam 3 istek, hepsi 500. MockLab gerekir. |
| `ContinueActionsTests` | `ignore`/`log`: transition `landed`'e biter, incident **yok**, hook'un kalan task'ları **koşar** (marker damgası var). Hiçbir seviyede boundary yok: hook hatalı task'ta durur (marker **yok**), task'a atfedilmiş, verdict'siz **tek** incident yazılır ve instance **Faulted** olur (vnext#1257). |
| `SecuredIncidentsTests` | `zone-secured`'ın `queryRoles`'u (1.2.1: hata `zone-secured`'dan çıkan otomatik `secured-fail` hop'unda — case hop'u instance'ı korunan state'e commit eder, sonraki hop atılır, instance `zone-secured`'da Faulted durur; test bunu önce assert eder): `authorize?queryRoles=true` rolsüz çağırana **403** `{"allowed":false}`, `eb-lab.viewer`'a 200 der; state function, `/incidents` ve `/incidents/active` üçü de aynı çağırana **aynı** cevabı (200) verir — runtime okuma kapısı 2026-09-23'te kaldırıldı, karar gateway'in `authorize`'a sorusudur. 2026-10-05'e kadar test üç 403 bekliyordu (paketin tek kırmızısı). Rollü çağıran 200. |
| `HopDiscardTests` | Single-commit hop Phase 3, hata = discard (`case-discard`: marker task, sonra abort): instance **kaynak** state `ready`'de Faulted, veri satırları ve son veri hop öncesiyle aynı (marker anahtarı yok), incident `case-discard` / `eb-script-fail-task` / Abort, journal'da marker `success` + enjektör `failed`; `retry` (`shouldFail:false`) hop'u baştan koşar: `landed`, marker verisi var ve fault'tan **sonra** damgalı, yeni marker journal satırı (yeni id, `startedAt` fault'tan sonra). MockLab gerekmez. |
| `ScriptFailureIncidentTests` | `eb-scripts`: yedi script hatası case'i instance'ı fault'lar, **tek** incident yazar ve incident'ın görünen alanları master'daki (`ee768e14`) değerlerle **birebir** aynıdır (kod/katman/task/verdict/mesaj); `stackTrace` API'de yoktur. Hata atan otomatik kural "sağlanmadı" sayılır: instance `rule-zone`'da kalır, incident **yok**. Stack trace'in kendisi `psql` ile doğrulanır (§ Script stack trace). MockLab gerekmez. |
| `SubFlowFaultChainTests` | 3 seviyeli SubFlow zinciri (`eb-sf-root` → `eb-sf-mid` → `eb-sf-leaf`): leaf'in HTTP task'ı **400** alır ve global abort ile fault'lar, mid global abort ile fault'lar, root'un global `notify` kuralı `r-has-error` ile `r-error-end`'e götürür ve root **Completed** olur. Root'ta tek incident **vardır** (`errorLayer=SubFlow`, `task`/`statusCode` leaf'ten, `boundaryAction=Notify`/`Global`) ve **resolve edilmiştir**; `hasActiveIncident=false`, `active` linki yok, `/incidents/active` 404. Fault'lanan mid ve leaf'te incident açık kalır. MockLab gerekir (`api/eb-lab/fail-400`). |

## Ölçülen davranış (tasarlanan değil)

Bu testler runtime'ın **bugün ne yaptığını** sabitler. Aşağıdakiler düzeltilirse testler bilerek
kırmızıya döner — o zaman README, `TEST-SCENARIOS.md` ve testler birlikte güncellenmelidir.

1. **`retryCount` her zaman 0.** Alan, boundary aksiyonunun retry policy'sinden doldurulur; engine
   bu policy'yi aksiyon sonucuna hiç iliştirmez. Kurtaran retry'da deneme sayısı instance verisinden
   (`httpAttempts`), tükenen (abort edilip atılan) retry'da MockLab'in istek logundan okunur.
2. **`ignore`/`log` incident yazmaz.** Dokümante edilen niyet ("informational, zaten resolved bir
   incident") kodla çelişir: engine devam-tipi sonucu boundary aksiyonu iliştirmeden döndürdüğü için
   pipeline step'i incident yazan dala hiç girmez. Hook'un kalan task'ları ise **koşar** (vnext#1257,
   2026-11-15); v0.0.106'ya kadar koordinatör hatalı task'ta duruyor, marker hiç koşmuyordu
   (2026-09-07'de o hali doğru diye pinlenmişti).
2a. **Hiçbir seviyede boundary yoksa hata işlenmemiştir** (vnext#1257, 2026-11-15): hook durur,
   instance Faulted olur, incident task'a atfedilir ve `boundaryAction`/`boundaryLevel` taşımaz.
   v0.0.106'ya kadar transition hedefe tamamlanıyor, incident yazılmıyor ve hook'un kalanı sessizce
   atlanıyordu (vnext-client-sdk-core#95: hedef kayda hiç yazılmadan `applied` kapanan geçiş).

3. **SubFlow fault'unu `notify`/transition ile karşılayan parent'ın incident'ı resolve edilir.**
   `SubflowFaultService` incident'ı parent'a boundary verdict'iyle yazar, sonra boundary
   transition'ını koşar; `FinalizeTransitionStep` başarıyla biten her error-boundary transition'ında
   açık incident'ları kapatır — task seviyesindeki rollback/notify ile aynı kural. Sonuç: root
   `hasActiveIncident=false` ve `incident.active` göstermez, ama geçmişte (`history.href`) resolve
   edilmiş satır durur. Preprod'dan gelen "subflow'da HTTP 400, ana akış error-end'de bitti, ana
   akışta incident yok" bildirimi (onboarding `kyc-main-workflow`, 0.0.93, 2026-09-24) bu davranışın
   kendisi — kayıp değil, resolve. Ürün kararı "karşılanmış subflow fault'u root'ta aktif kalsın"
   olursa değişecek testler `SubFlowFaultChainTests`'tir.

## Bu paketin bulup düzelttiği kusurlar

| Kusur | Belirti | Düzeltme |
| --- | --- | --- |
| Migration'ın FK'si yanlış şemayı işaret ediyordu | `MoveInstanceIncidentsToTable` içindeki iç FK `principalSchema: "public"` idi; `MultiSchemaNpgsqlMigrationsSqlGenerator` `CreateTableOperation`'ın **iç** foreign key'lerini yeniden yazmaz, böylece her flow şemasının FK'si `public."Instances"`'ı gösterdi ve backfill 13 şemada `23503` ile düştü | `principalSchema: null` (repo'nun `20250523074013_Initial`'dan beri sürdürdüğü konvansiyon) |
| Incident'lar başka bir context tarafından yeniden INSERT ediliyordu | Retry isteği `PK_InstanceIncidents` ihlaliyle ambient UoW commit'inde patlıyor, yanıt gövdesi yarıda kesiliyordu (`ResponseEnded`) | `LoadActiveIncidentsAsync`'in no-tracking dalı satırları artık EF navigation'ına değil, aggregate'in **detached** listesine koyuyor; detached bir incident'ın resolve'u `IInstanceIncidentRepository.ResolveAllAsync` ile açıkça yazılıyor |
| Bir abort **iki** incident yazıyordu | Boundary kendi verdict'ini yazıyor, pipeline fault'un kendisi için ikinci bir `Pipeline` katmanlı satır (`ErrorBoundaryAbort`) daha yazıyordu; faulted instance'ta `incident.active` bu ikinci satır olduğu için `boundaryAction` taşımıyordu | Üç task step'i (`RunOn{Execute,Entry,Exit}TasksStep`) incident'ı artık **save'den önce** kaydediyor, böylece `HasActiveIncident` bayrağı aynı save'le commit ediliyor ve `MarkInstanceFaultedAsync`'in yeniden yüklemesi fallback satırını atlıyor |
| Yeniden fault eden retry `Active` olarak yerleşiyordu | Yanıt `"status":"F"` derken instance Active kalıyordu (ambient scope'ta tracked yüklenen aggregate, iç scope'un yazdığı F'i commit'te eziyor) ve instance bir daha retry edilemiyordu (`Instance:100027`) | `InstanceRetryAppService` aggregate'i **no-tracking** yüklüyor; unfault `IInstanceRepository.TryUnfaultAsync` ile tek `ExecuteUpdateAsync`'lik bir CAS. Whole-graph rewrite da böylece ortadan kalktı |
| Blok incident içeriğini gömüyordu | State function en sıcak okuma yolunda incident tablosunu okuyordu, geçmiş endpoint'inin döndürdüğü veri kopyalanıyordu ve bir bayatlık deliği vardı: bir state'te A resolve edilip B açıldığında hiçbir fingerprint üyesi kımıldamadığı için `If-None-Match` ile doğrulayan client 304'te kalıp A'yı göstermeye devam ediyordu | Blok artık `{ hasActiveIncident, active: { href }, history: { href } }`; `ResponseShapeVersion` v9. State function ve instance GET'i hiç incident sorgusu atmıyor, liste görünümündeki sayfa başına batch sorgu tamamen kalktı, delik de kapandı |
| Script'te `context.Incident.ActiveIncident` hep `null`'dı | Root'un boundary transition'ındaki ve error-end OnEntry'sindeki mapping `hasActiveIncident: true`, `incidentsLoaded: true` görüyor ama `ActiveIncident = null`, `totalIncidentCount = 0` alıyordu; geliştirici alt akışın hatasına göre dallanamıyordu (preprod onboarding, 2026-10-02). Script context her zaman `Instance.CreateSnapshot()` tutuyor; snapshot incident'ları **detached** listeye koyuyor, `ScriptIncidentInfo` ise boş kalan EF navigation'ını okuyordu (#972'den, 0.0.93'ten beri) | `ScriptIncidentInfo.From(instance)` artık `GetLoadedIncidents()` okuyor (builder, `RefreshInstance`, paralel branch). `SubFlowFaultChainTests.AMappingInsideTheBoundaryHandling_SeesTheSubFlowIncident` (`eb-incident-probe-task` / `-2`) pinliyor |
| Kurtulan instance hâlâ aktif incident bildiriyordu | Başarılı retry'dan sonra instance `landed`/`C` olmasına rağmen `hasActiveIncident` true kalıyordu; `HasActiveIncident` fingerprint materyali olduğu için long-poll eden client'a da yansıyordu | `Instance.ResolveActiveIncident` → `ResolveOpenIncidents`: yüklü kümedeki **tüm** açık satırları kapatır ve bayrağı yeniden hesaplar. Detached retry yolunda karşılığı `ResolveAllAsync` |

## Script stack trace (vnext#1268)

Incident'ın `StackTrace` kolonu hiçbir API'de yoktur; doğrulama veritabanından:

```bash
docker exec vnext-postgres psql -U postgres -d Aether_WorkflowDb -At -c \
  "select \"Transition\", length(\"StackTrace\"), split_part(\"StackTrace\", E'\n', 1)
     from eb_scripts.\"InstanceIncidents\" order by \"CreatedAt\" desc limit 7;"
```

Beklenen: yedi case'in her biri dolu bir trace taşır; ilk satır exception tipi ve mesajı, iç
exception (`case-task-input*`'ta `FormatException`) önce gelir, script frame'leri yazarın kendi
satırını gösterir (`EbThrowInputMapping.ReadAmount(String raw) in :line 29` — script'in dosya adı yoktur, sınıf ve metot adı script'i söyler). Aynı ayrıntı
host logunda: `Task script failed` (10268), `InstanceFaultedDueToPipelineError` (10130, exception'lı),
kural için `Condition script failed` (10270).

**Koşu kaydı — 2026-11-19, lokal core runtime (`run-docker.sh up core`):**

| Runtime | Sonuç | `StackTrace` (psql) |
|---|---|---|
| vnext `master` @ `ee768e14` | `ScriptFailureIncidentTests` 8/8 (görünen alanlar bu koşudan sabitlendi) | 14 incident'ın **14'ü boş** — hata yeniden üretildi |
| vnext `1268-bug-record-the-stack-trace-on-script-incidents` @ `659046a4` | ErrorBoundaryLab **45/45**, alanlar değişmedi | 7/7 dolu, 501–972 karakter, iç exception önce, satırlar doğru (`:line 29`, `:line 17`) |
| aynı dal @ `659046a4` — **tüm suite** | 711 geçti / 9 kırmızı / 124 skip. 9 kırmızı master build'de (`ee768e14`, aynı vnext-example) birebir aynı: AccountOpening ×6, AuthorizationChainLab ack ×2, InstanceIdFilterLab `NotAGuid` ×1 — yeni kırmızı 0 | — |

Log: `Task script failed. TaskKey=…, TaskType=Script, InstanceId=…` (10268) ve fault logu (10130)
exception'ı taşır; kural için `Condition script failed. InstanceId=…, TransitionKey=…` (10270).
Trace/span doğrulaması yapılamadı (OpenObserve/postgres/redis MCP sunucuları bağlanmadı); kanıt psql ve
host logu.

## Doğrulama durumu

2026-12-03: single-commit hop Phase 3 runtime'ı (vnext `31d48057`, hata = discard) karşısında, akış 1.2.1 ile **46/46 yeşil** (yeni `HopDiscardTests` dahil). Phase 3 öncesi runtime'da `BoundaryLevelTests.ATaskBoundary_…` (instance `zone-precedence`'ta kalır), `RetryPolicyTests.WhenTheRetriesRunOut_…` (`httpAttempts` veride kalır) ve `HopDiscardTests` (marker çıktısı veride kalır, retry başarılı task'ı atlar) kırmızıdır.

2026-09-24: vnext `master` @ `f6c5c828` lokal core runtime'a karşı `SubFlowFaultChainTests` **5/5 yeşil**; paketin tamamı 35/36 — tek kırmızı `SecuredIncidentsTests.WithoutTheRole_…Refuse` (403 bekliyor, 200 alıyor): vnext #1027 `queryRoles` kapısını runtime'dan kaldırıp `authorize`'a taşıdığı için bu test bayat, bu değişiklikle ilgisiz.


Lokal runtime'a (`feature/incident-table`) karşı art arda iki koşu: **31/31 yeşil**, koşu başına
~1 dk 46 sn. İlk doğrulama 2026-09-06'da ölçülen davranışa göre yapıldı; üç davranışsal kusur
2026-09-07'de düzeltildikten sonra ilgili testler ters çevrildi ve paket yeniden iki kez koşuldu.
MockLab ayakta; kapalıyken `RetryPolicyTests`'in iki testi skip olur.
