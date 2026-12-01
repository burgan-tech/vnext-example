# CrossDomainLab — cross-domain SubFlow, trigger task'ları, fonksiyon descent'i (core → partner) ve discovery warm-up

## Neyi denetliyor

`core` domain'indeki `xd-parent` akışı, `partner` domain'indeki bileşenleri **Dapr Name Resolution +
Service Invocation** üzerinden tüketir (`ServiceDiscovery:Provider=dapr`). Suite şunu pinler: parent
üzerinden yapılan her okuma/yazma partner içeriğiyle cevaplanır (descent) ve altı cross-domain task
tipi (11 Start, 12 DirectTrigger, 13 GetInstanceData, 14 SubProcess, 15 GetInstances, 19 GetInstance)
`useDapr:true` ile partner'a ulaşır.

Suite'in ikinci yarısı (`DiscoveryWarmUpTests`) transport'u değil **adres kaynağını** denetler:
runtime'ın discovery endpoint cache'ini registry'nin `domain-list` fonksiyonundan doldurması. Bu kısım
`partner`'a değil, yalnız `core` + registry'ye ihtiyaç duyar ve `ServiceDiscovery:Provider=http`
ister — cache yalnız HTTP provider'da register edilir.

## Neden var

Cross-domain adres çözümlemesi Discovery registry HTTP'sinden Dapr'a taşındı
(vnext `feature/dapr-name-resolution`, 2026-09). vnext-example'da o güne kadar **hiç** cross-domain
örnek yoktu (`config.domain` her yerde `core`, `useDapr` hiç geçmiyordu); yeni transport'un tek uçtan
uca regresyon fixture'ı bu suite'tir. Tasarım: `labs/cross-domain/VNEXT-BUILD-PLAN.md`.

## Akış

```
core/xd-parent (F)
xd-initial ─auto→ xd-hub ─enter-subflow→ xd-subflow(4: S → partner/xd-child) ─auto→ xd-after-subflow
  ─spawn-subprocess(14)→ xd-after-spawn ─start-remote(11)→ xd-after-start ─trigger-remote(12)→ xd-after-trigger
  ─read-remote(19+13)→ xd-after-read ─list-remote(15)→ xd-completed

partner/xd-child (S):  child-initial ─auto→ child-review [view, child-approve: schema + roles xd-approver] → child-completed
partner/xd-remote (F): remote-initial ─auto→ remote-waiting ─remote-advance→ remote-done
partner/xd-worker (P): worker-initial ─auto→ worker-done
```

Kritik adımlar: `xd-subflow` parent'ı subflow ömrü boyunca Busy tutar → testler **gözlenen** (leaf) state'i
bekler, status'u değil. Her task ayrı transition'da: kırmızı bir test tek bir task tipini gösterir.

## Sınıflar

| Sınıf | AC | Ölçtüğü |
|---|---|---|
| `SubflowDescentTests` | 01–06 | child start (partner'da), `state`/`view`/`schema`/`authorize` descent'i, `data?extensions=` descent'i (gövde parent'ta kalır — runtime kararı), parent üzerinden `child-approve` forward + parent resume |
| `TriggerTaskTests` | 07–11 | 14 fire-and-forget worker, 11 sync start (+`remoteInstanceId`/`remoteKey`), 12 `remote-advance`, 19+13 okuma (`remoteState`, `remoteData.testId`), 15 `attributes.testId` filtresiyle liste |
| `DiscoveryWarmUpTests` | 12–14 | registry'nin `domain-list` sözleşmesi (düz `items[]`, dört alan, sayfalama zarfı **yok**), `POST utilities/discovery/refresh` → `Refreshed` (runtime function'ı okuyup cache'i yazdı), yeni bir kayıttan sonra listenin büyümesi ve warm-up'ın hâlâ başarılı olması |
| `DataEtagCrossDomainTests` | DX-01–03 | vnext#1084 domain sınırında: partner child aynı state'te veri yazınca core parent'ın `functions/data`'sı eski ETag'e 200 + yeni `extensions`, değişmeyince 304; bileşik ETag `{parent}.{child}` partner child'ın kendi data ETag'iyle biter — bkz. § Data function ETag |
| `FileOffloadCrossDomainTests` | XS-01–05 | `x-storage` domain sınırında: partner yaprağa proxy'lenen sync/async yükleme, leaf-owned handle (partner binding'i + owner), partner `functions/file` 200 / core parent 404, core'dan `GetFileAsync("partner", …)` — bkz. § x-storage |
| `InstanceCallCredentialCrossDomainTests` | XC-01–08 | instance çağrısında çağıranın kimlik kuralı domain sınırında: SubFlow start + 14/11/12/19/15/13 task'ları core → partner, iç içe partner → core geri çağrısı, `userId` farkı — bkz. § Instance-call credential |
| `BusyRestNotificationCrossDomainTests` | N1-01–02 | Busy alt tipli başlangıç state'inde doğan SubFlow child'ının state'ini parent'ın kendi projeksiyonu (`metadata.effectiveState`) görüyor mu: aynı domain ikizi (kontrol) ve core → partner — bkz. § Busy dinlenmesi bildirimi |

`CrossDomainLabFixture` partner bileşenlerini (`partner/`, `vnext.partner.config.json`) bir kez yayınlar —
harici-stack modunda SDK'nın `OnAfterEnvironmentReadyAsync` hook'u çağrılmadığı için fixture'da.
Partner yoksa `SubflowDescentTests` + `TriggerTaskTests` **skip** (`Xunit.SkippableFact`). "Yok" =
değişken boş **veya** `GET {url}/health` 2 sn'de cevap vermiyor **veya** cevaptaki `domain` `partner`
değil (`Infrastructure/OptionalDomainEndpoint.cs`, 2026-10-05). Önceden yalnız değişkene bakılıyordu;
URL `test.runsettings`'te commit'li olduğu için core-only koşuda 14 test 60 sn timeout'la kırmızıya
düşüyordu. Konsolda `[optional-domain] … dependent tests skip` satırı sebebi söyler.
`DiscoveryWarmUpTests` ayrı bir fixture (`DiscoveryRegistryFixture`) ve ayrı bir değişken kullanır —
`VNEXT_DISCOVERY_BASE_URL` boşsa ya da registry `/health`'e `discovery` (veya `VNEXT_DISCOVERY_DOMAIN`) olarak cevap vermiyorsa skip; cache kapalıysa (refresh `disabled` döner) yine skip, çünkü
`Provider=dapr` altında cache hiç register edilmez ve bu bir kusur değil konfigürasyondur.

## Çalıştırma

Ön koşul: lab ayakta — `labs/cross-domain/lab.sh up` (core :4201, partner :4211, discovery :4231;
detay `labs/cross-domain/README.md`). Runtime kodunu değiştirdiysen `lab.sh images` → `down` → `up`.

```bash
cd tests/Core.IntegrationTests
dotnet test --settings test.runsettings --filter "FullyQualifiedName~CrossDomainLab"
```

`test.runsettings`: `VNEXT_BASE_URL=http://localhost:4201`, `VNEXT_PARTNER_BASE_URL=http://localhost:4211`,
`VNEXT_DISCOVERY_BASE_URL=http://localhost:4231`. Farklı port/offset kullanıyorsan **committed dosyayı
düzenleme**, yanına git-ignore'lu `test.runsettings.local` koy.

`DiscoveryWarmUpTests` için ek koşullar:

- registry `@burgan-tech/vnext-discovery-runtime` **>= 0.0.7** taşımalı (`domain-list` ilk o sürümde);
  lab bunu init container'ından yayınlar (`lab.sh` içinde `VNEXT_DISCOVERY_PACKAGE_VERSION`).
- core `ServiceDiscovery__Enabled=true`, `ServiceDiscovery__Provider=http`,
  `ServiceDiscovery__Cache__Enabled=true` ve `ServiceDiscovery__BaseUrl=<registry>/api/v1` ile
  koşmalı. Lab'ın varsayılanı `Provider=dapr`'dır: `VNEXT_LAB_DISCOVERY_PROVIDER=http` ile kaldır.
- Üç domain'lik lab şart değil; `core` + registry yeten en küçük kurulumdur.
Script gövdeleri (`.csx`) değiştiğinde `python3 labs/cross-domain/encode-scripts.py` ile `code`
alanlarını yenile (runtime `location`'dan değil `code`'dan derler).

**Publish sürüm-değişmezdir.** Aynı sürüm yeniden yayınlanınca runtime 409 `Instance:100002` döner;
publisher çıktısındaki `FAIL Conflict` satırları değişmemiş bileşenler için **normaldir** ve testler
önceki yayına karşı koşar. Bir bileşeni değiştirdiysen `version`'ı patch bump'la ve onu tam sürümle
referanslayan yerleri güncelle (ör. `xd-child-ext 1.0.1` → `xd-child.extensions[]` → `xd-child 1.0.1`
→ `xd-parent.subFlow.process.version` → `xd-parent 1.0.1`); aksi hâlde düzeltmen canlıya hiç çıkmaz.

## 2026-10-05 koşusu

master @ `1104d8ae`, lab `dapr-nr` imajları (aynı gün derlendi). `dapr` provider: 12 geçti / 2 skip
(`DiscoveryWarmUpTests` — cache yalnız `http`'de), art arda üç koşu. `http` provider: 13/14.

- **Düzeltilen test kusuru:** her adım state'e varınca hemen sonrakini gönderiyordu; parent subflow
  tamamlanmasını settle ederken (Busy) gelen `spawn-subprocess` 409 "instance is Busy" alıyordu (3'te 1).
  `CrossDomainLabTestBase` artık state'ten sonra Active'i de bekliyor.
- **Bulunan gerçek kusur (discovery paketi):** `NewRegistration_IsVisibleToTheNextWarmUp` — kayıt
  StartTask'ı asenkron, `discovery:domains:active` eviction'ı commit'ten önce; yarışı kaybeden kayıt
  24 saat listede görünmez. Zaman çizelgesi ve öneri: `TEST-SCENARIOS.md` § Bilinen Kapsam Açıkları.
- **MockLab lab'da yok:** konteynerdeki core `localhost:3001`'e erişemez; lab'da yalnız cross-domain
  suite'leri koşulur, MockLab'e bağlı suite'ler yerel host runtime'ında (`run-docker.sh up core`).

## x-storage cross-domain (`file-offload-xd`, vnext-client-sdk-core#101)

Plan ve kabul kriterleri: `labs/cross-domain/VNEXT-BUILD-PLAN-file-offload.md` (XS-01..XS-06). Bileşenler
`core/Workflows/file-offload-xd/build-file-offload-xd.py` ile `./src/*.csx`'ten üretilir (core VE partner
dosyalarını birlikte yazar; sonra `python3 labs/cross-domain/encode-scripts.py core/Workflows/file-offload-xd`).

```
core/fo-xd-parent (F, master fo-xd-parent-master — aynı passport x-storage yolu, parent-tarafı swap'ı yakalamak için)
  p-hub ─enter-child→ p-child (4: S → partner/fo-xd-child) ─auto→ p-done
partner/fo-xd-child (S, master fo-xd-child-master — passport x-storage: vnext-blob-local)
  child-waiting ─child-upload→ child-waiting ─child-finish→ child-done
core/fo-xd-reader (F, şemasız)
  r-waiting ─read {sourceDomain, sourceFlow, sourceInstance, sourceFileId}→ r-read [onEntry: GetFileAsync → checksum]
```

| Test | AC | Ölçtüğü |
|---|---|---|
| `EnterChild_StartsTheChildInPartner` | XS-01 | core parent'ın `state`'i `child-waiting`, korelasyon `subFlowDomain=partner` |
| `SyncUpload_ThroughCoreParent_PartnerLeafOwnsTheHandle` | XS-02 | parent'a sync `child-upload` → 200 + parent id; partner verisinde handle (`component`, D-GUID, `size`, `eTag` = SHA-256, `owner = partner/fo-xd-child/<child>`); core parent verisinde/geçmişinde `content`, `passport` ve dosya id'si yok |
| `AsyncUpload_ThroughCoreParent_Is202_AndThePartnerLeafOwnsTheHandle` | XS-03 | aynısı async → 202 + parent id, dinlenme sonrası aynı koşullar |
| `FileFunction_PartnerServesTheBytes_CoreParentDoesNotDescend` | XS-04 | partner `functions/file` 200 (SHA-256 = eTag, `ETag` başlığı, mime); core parent'ın `functions/file`'ı aynı id'ye 404 `Instance:100049` |
| `GetFileAsync_FromCore_ReadsThePartnerFile` | XS-05 | core script'i `GetFileAsync("partner", "fo-xd-child", child, file)` → checksum = eTag, ad/mime/eTag handle'la aynı |

Notlar:

- Okuyucunun gövde anahtarı bilerek `file` **değil** (`sourceFileId`): runtime `content`/`file` üyesi taşıyan her
  nesneyi dosya referansı sayar ve şemasız bir akışta onu reddedebilir.
- Child `child-upload`'da kendine döner (plan taslağında `child-done`'a gidiyordu): yaprak aktif kaldığı için core
  parent'ın `functions/file` 404'ü gerçek bir "iniş yok" kontrolü ve `GetFileAsync` aktif bir instance'ı okur.
- Parent subflow ömrü boyunca Busy (`B`) — tasarım gereği, yukarıdaki notla aynı.
- **XS-06 elle:** sidecar imajı distroless (`ls` yok); `docker cp vnext-orchestration-dapr-partner:/tmp/vnext-blobs <dir>`
  ve aynısı `-core` için. Beklenen: nesneler (dosya adı = handle'ın `file` GUID'i, `shasum -a 256` = `eTag`) yalnız
  partner'da.

### 2026-10-09 koşusu

Lab imajları vnext `feature/file-offload-x-storage`'dan, `ServiceDiscovery:Provider=dapr`, Dapr 1.18.0, her
domain'in orchestration sidecar'ında `vnext-blob-local`. `FileOffloadCrossDomain` **5/5** ilk koşuda yeşil; tüm
`CrossDomainLab` **17 geçti / 2 skip / 0 kırmızı** (skip'ler `dapr` provider'da beklenen warm-up testleri).
XS-06: partner deposunda 4 nesne (boyutlar 2048/3000/4096/8192, SHA-256'lar eTag'lere eşit), core deposu boş.
Postgres: core `fo_xd_parent` satırlarında `child-upload` kaydı yok (yalnız `start`/`enter-child`, gövdeler ≤ 21
bayt), `InstancesData` `content`/`passport` taşımıyor; partner `fo_xd_child.InstanceTransitions.child-upload`
gövdesi yalnız handle (≤ 348 bayt). Core'un uzak okuması log'da
`/v1.0/invoke/vnext-app-partner/method/api/v1/partner/workflows/fo-xd-child/instances/<id>/internal/file` → 200.

## Flow default version cross-domain (`flow-default-version-xd`, vnext#1106)

Plan ve kabul kriterleri: `labs/cross-domain/VNEXT-BUILD-PLAN-flow-default-version-xd.md` (XV-01..XV-08).
Çocuğun versiyonu **çağrılanın** (partner) `sys-version-registry` kaydından gelir; çağıranın referansı
floating (`"1"`) ise default'u izler, tam (`"1.2.0"`) ise yok sayar.

```
core/fdv-xd-onboarding        (F 1.0.0)  onb-start ─auto→ onb-contract (4: S → partner/fdv-xd-contract "1")     ─auto→ onb-done
core/fdv-xd-onboarding  1.1.0 (fixture)  aynısı, referans tam "1.3.0" (XV-03 pilotu)
core/fdv-xd-onboarding-exact  (F 1.0.0)  aynısı, referans tam "1.2.0"
core/fdv-xd-onboarding-sp     (F 1.0.0)  sp-initial [onEntry: task 14 fdv-xd-start-contract, SetVersion("1"), SetUseDapr(true)] ─auto→ sp-waiting ─complete→ sp-done
core/fdv-xd-onboarding-st     (F 1.0.0)  st-initial [onEntry: task 11 fdv-xd-start-contract-cfg, config version "1.2.0" + useDapr; mapping yalnız SetKey] ─auto→ st-waiting ─complete→ st-done
partner/fdv-xd-contract       (S 1.2.0 paketten = 1.2.0-pkg.1.0.0+partner; 1.3.0 fixture'dan)  contract-waiting ─sign→ contract-done
```

Fixture (test kendisi `api/v1/definitions/publish` ile, bir kez): `version-registry` şeması + `sys-version-registry`
akışı (FlowDefaultVersion `fixtures/` dosyaları) **core'a ve partner'a** (partner'a `domain` alanları yeniden
yazılarak); partner `fdv-xd-contract 1.3.0`, core `fdv-xd-onboarding 1.1.0` — ikisi de `partner/` / `core/`
altındaki dosyadan türetilir. 1.1.0 yayında olduğu için core'da pointer yokken versiyonsuz onboarding 1.1.0'a
düşer; bu yüzden XV-03 dışındaki testler onboarding'i `?version=1.0.0` ile başlatır.

| Test | AC | Ölçtüğü |
|---|---|---|
| `FloatingReference_FollowsCalleeDefault` | XV-01 | partner default `1.2.0` → çocuk `1.2.0`, korelasyon `subFlowVersion` `1.2.0-pkg.…`; çocuğa `sign` → parent `onb-done` |
| `ExactReference_IgnoresCalleeDefault` | XV-02 | `"1.2.0"` referansı, partner default `1.3` öncesi ve sonrası çocuk `1.2.0` |
| `PilotInBothDomains` | XV-03 | core default onboarding `1.0.0` → çocuk `1.2.0`; `?version=1.1.0` → onboarding `1.1.0`, çocuk `1.3.0` |
| `CalleeDefaultChange_NewChildrenFollow_RunningChildStays` | XV-04 | partner `1.3` → ≤10 sn yeni çocuk `1.3.0`; eski çocuk ve korelasyonu `1.2.0-pkg.…` |
| `SubProcess_FollowsCalleeDefault_RunningChildStays` | XV-05 | aynısı SubProcess (task 14, `useDapr`) yolundan |
| `Latest_ReturnsCalleeToAutomatic` | XV-06 | partner `"latest"` → yeni çocuk `1.3.0` |
| `StartTask_ConfigVersion_ReachesTheCallee` | XV-08 | Start task (type 11) config'i `"version": "1.2.0"` (mapping `SetVersion` çağırmaz), partner default `1.3` iken partner instance'ı (mapping'in key'iyle okunur) `1.2.0-pkg.…`'da başlar |

XV-07 (`Cache.Get/sys-flows:partner:fdv-xd-contract:res:…` span'inde `vnext.flow.version.source` = `default` /
`ceiling`) elle, OpenObserve `vnext` stream'inde doğrulanır. Her test kendi pointer'ını açık bir değerle kurar,
`finally`'de `"latest"` ile temizler (`null` mevcut anahtarda etkisiz). Pointer değişimi pod başına ~5 sn'de
yayılır; testler 10 sn yoklar (her yoklama gerçek bir parent + çocuk açar).

**XV-08 koşusu (2026-11-14, lab imajları vnext `claude/subflow-subprocess-credentials-704267` @ `fa762e9b`, etiket `cred-rule`, provider `dapr`):** `FlowDefaultVersionCrossDomain` 7/7; CrossDomainLab + VersionPinLab 55 geçti / 4 kırmızı / 2 skip (kırmızılar `FileOffloadCrossDomainTests` — partner sidecar'ında `vnext-blob-local` binding'i yok, bilinen lab açığı; skip'ler `dapr` provider'da warm-up). Partner Postgres: `fdv-xd-st-<parentId>` `FlowVersion = 1.2.0-pkg.1.0.0+partner`; ondan 44 ms önce pointer yoklaması `1.3.0`'da başladı; tanımın satırları `1.2.0-pkg.1.0.0+partner` ve `1.3.0` (latest). Eski kodda config okuyucusu `version` yerine `flow`'u okuduğundan uzak binding sürüm olarak akış adını taşırdı.

### 2026-10-22 koşusu

Lab imajları vnext `claude/flow-default-version-27620d`. 5/6 yeşil. **Bilinen kırmızı (runtime kusuru):**
`SubProcess_FollowsCalleeDefault_RunningChildStays` — partner çocuğu doğru versiyonla başlıyor (default
`1.2.0` → `1.2.0`, `latest` → `1.3.0`) ama core'daki SubProcess korelasyonu `subFlowVersion = "1"` (yazılan
referans) tutuyor. Uzak SubProcess yolu (`SubProcessTaskExecutor.ExecuteRemoteAsync` →
`SubProcessRemoteInvoker`) `SubFlowVersion` metadata'sını taşımıyor; `CreateCorrelationAsync`
`task.TriggerVersion`'a düşüyor. Aynı versiyonun SubFlow korelasyonu ve tek-domain SubProcess
(`VersionPinLab`) çözülmüş versiyonu tutuyor.

## Row security cross-domain (`rs-xd-target`, vnext#1107)

Partner akışı `partner/Workflows/row-security-lab/rs-xd-target.json` (şema `rs-xd-schema`) Definition A taşır:
`branch-staff → branchCode eq $.context.Headers.x-branch-code`, `hq-auditor` filtresiz; `default` yok (deny varsayılan).
Okuyucu core'daki `rs-reader` (`Tests/RowSecurityLab/README.md` § rs-reader): transition gövdesinde
`targetDomain: partner`, `useDapr: "true"` → GetInstances (15) / GetInstance (19) / DirectTrigger (12) partner'a Dapr
üzerinden gider. Popülasyon RowSecurityLab'ınkiyle aynı yedi satır, partner'da `hq-auditor` ile seed'lenir; "own
(BR-001)" en son veri üzerinden `{r1, r2, r5}` (R-F2). Trigger task'ı yalnız kimliği (`sub`, `act_sub`, `position`,
`client_id`, `role`) taşır; kural başlığı (`x-branch-code`) partner'a yalnız task mapping'i koyarsa ulaşır.
`GetInstances` / `GetInstance` task'ları satır güvenliğine task'ın kendi kimliği ve başlıklarıyla tabidir — uzak
çağrıda partner'da, aynı domain'de ve co-host edilen domain'de (yerel gateway) runtime'ın kendisinde (vnext d7e9ba3e;
tek-domain karşılığı `RowSecurityLab` T-1…T-6). Muaf kalanlar: `GetInstanceData` task'ı, view içerik çözümü,
transition'lar / DirectTrigger (T-9x).

| Satır | Test (`RowSecurityCrossDomainTests`) | Çağıran / mapping | Beklenen |
|---|---|---|---|
| X-1 | `X1_RemoteRead_RuleHeaderMapped_SeesOwnBranch` | `branch-staff` + BR-001, mapping `x-branch-code: BR-001` | liste + her GET: `{r1,r2,r5}` |
| X-2 | `X2_RemoteRead_RuleHeaderUnmapped_SeesNothing` | aynı çağıran, mapping yok | hiçbiri |
| X-3 | `X3_RemoteRead_HqAuditorForwarded_SeesAll` | `hq-auditor`, mapping yok | yedisi |
| X-4 | `X4_RemoteGetOfExcludedRow_EqualsMissing` | X-1 çağıranı, r3 (BR-002) | 404, durum/`isSuccess`/hata metni (id maskeli) olmayan id ile aynı; r1 kontrolü 200 |
| X-5 | `X5_Roleless_BypassAttempts_SeeNothing` | rolsüz; task'ta mapping `x-system-read: true`; partner'a doğrudan `?systemRead=true` + aynı başlık | hiçbiri (bypass üyesi yok); `hq-auditor` kontrolü yedisi |
| X-6 [pin] | `X6_Pinned_MappedIdentity_ReadsAsCarol` | çağıran alice, mapping `sub`=`act_sub`=carol + `role: hq-auditor`, `rs-update` trigger | partner transition kaydı `createdBy = carol` — hedef, çağıran runtime'ın sunduğu kimliğe güvenir (doc § Cross-domain tasks) |
| X-7 | aynı yedi test, co-host'ta | `run-docker.sh up core --with partner`; partner URL'i = core host'u, `VNEXT_COHOSTED_DOMAINS=partner` | X-1…X-6 + T-9x aynı sonuçlar; çağrı yerel gateway'den gider (trace'te tek servis, HTTP/Dapr atlaması yok) ve **filtrelenir**. X-4'ün hata metni bu yolda task cevabının `errorMessage`'ı, uzak yolda partner'ın problem-details `code | detail`'i |
| T-9x | `T9x_RolelessRemoteDirectTriggerByKey_Succeeds` | rolsüz, `rs-update` partner'a KEY ile | **başarılı**, hedef güncellenir; aynı çağıran partner'da o key/id için GET 404 alır. Doğru sözleşme (kullanıcı kararı 2026-10-27: transition'lar satır güvenliğinden muaf). Başarılı trigger cevabı hedefin `attributes`'ını rolsüz çağırana döndürür (aynı muafiyet) |

T-9x notu: uzak yol çağıranın lokal id portunu kullanmaz; key URL'de gider, partner runtime-içi arama olarak çözer.
Transition yüzeyi satır güvenliği dışındadır (kullanıcı kararı 2026-10-27) — pin değil, sözleşme.

```bash
cd tests/Core.IntegrationTests
VNEXT_BASE_URL=http://localhost:4201 VNEXT_PARTNER_BASE_URL=http://localhost:4211 \
  dotnet test --filter "FullyQualifiedName~CrossDomainLab.RowSecurityCrossDomain"
```

### 2026-10-26 koşusu

Lab imajları vnext `claude/role-based-flow-rules-847298` @ `2bed7fa1` (`lab.sh images`, `VNEXT_SRC_DIR`), provider
`dapr`, Dapr 1.18.0, caller-role provider `default`. **7/7 yeşil** (X-1…X-6, T-9x). Partner log'unda
`dapr-caller-app-id: vnext-execution-app-core` istekleri: `x-branch-code` yalnız mapping'li satırlarda (X-1/X-4) taşındı,
X-6'da `act_sub: carol`. OpenObserve/postgres/elasticsearch MCP kapalıydı: trace'e karşı doğrulanmadı.

### 2026-10-27 koşusu

vnext `claude/role-based-flow-rules-847298` @ `cce2f314` (bozuk pointer'da okuma hata verir, D5).

- **Lab** (`lab.sh images` + `up`, provider `dapr`, Dapr 1.18.0): tüm `CrossDomainLab` **30 geçti / 0 kırmızı / 2 skip**
  (warm-up testleri `dapr` provider'da beklenen skip). Lab şablonunun taze kopyasında `vnext-blob-local` bileşeni yoktu
  (FileOffload 503); `labs/cross-domain/VNEXT-BUILD-PLAN-file-offload.md` §3'teki `bindings.localstorage` bileşeni
  `.vnext-runtime/vnext/orchestration/dapr/components/` altına eklenip sidecar'lar yeniden başlatıldı.
- **X-4 düzeltmesi:** uzak hata problem-details olarak gelir (`errorMessage` yok); eski yardımcı iki `null`'ı karşılaştırıp
  geçiyordu. Yardımcı artık iki biçimi de okur ve `NotNull` gerçekten koşar.
- **X-7** (co-host): 7/7 yeşil.

```bash
cd tests/Core.IntegrationTests
dotnet test --filter "FullyQualifiedName~CrossDomainLab.RowSecurityCrossDomain" -- \
  RunConfiguration.EnvironmentVariables.VNEXT_BASE_URL=http://localhost:4201 \
  RunConfiguration.EnvironmentVariables.VNEXT_PARTNER_BASE_URL=http://localhost:4201 \
  RunConfiguration.EnvironmentVariables.VNEXT_COHOSTED_DOMAINS=partner
```

`test.runsettings` partner'ı `:4211`'e sabitler, ortam değişkenini ezer; komut satırı argümanı gerekir. Co-host'ta partner'ın
`sys-version-registry`'si yayınlı olmalı (yoksa partner'daki her start 503 `Instance:100053`; init paketi bu akışı taşımıyor).

## Instance-call credential cross-domain (`instance-call-credential-xd`)

Plan ve kabul kriterleri: `labs/cross-domain/VNEXT-BUILD-PLAN-instance-call-credential.md` (XC-01..XC-08). Kural
(vnext `docs/domain/role-grant-authorization.md` § *Caller credential on instance calls*), credential başına (`sub`,
`act_sub`, `position`, `client_id`, `role`): mapping boş olmayan değer yazdıysa hedef onu görür; **boş** (`""`) yazdıysa
credential hedefe gitmez ve çağıranınki eklenmez; hiç yazmadıysa çağıranınki (parent hop'unu süren istek) gider. Domain
sınırındaki iki çıkış: SubFlow start'ın header birleştirmesi (`CurrentUserForwardHeadersHelper.MergeIntoRequest` — boş
değer ambient kullanıcının header'ını siler) ve Execution host'un remote invoker'ları
(`InvokerHelpers.DropBlankCredentialHeaders` — boş işaret istek çıkmadan silinir, host kendinden kimlik eklemez).
Aynı domain karşılığı: `Tests/InstanceCallCredentialLab/README.md` (aynı kaydedici, aynı varyantlar — XC-08 eşlik).

```
core/icc-xd-parent (F): start → icc-xd-p-ready [Active] — test TEK bir manual transition'ı kendi sub/act_sub(/role/userId)
                         header'larıyla sürer; varyant (none | blank | role-blank) start verisinden
  do-subflow    → icc-xd-p-subflow    (S: partner icc-xd-sub, key {parentId}-sub)
  do-nest       → icc-xd-p-nest       (S: partner icc-xd-sub-nest, key {parentId}-sub; coreTargetId aşağı iner)
  do-subprocess / do-start / do-trigger / do-get / do-list / do-data
                → onEntry task 14 / 11 / 12 / 19 / 15 / 13 → partner icc-xd-target (useDapr), IccXdCallMapping
partner/icc-xd-target (F, şema icc-xd-target-master: secretNote x-roles allow icc.reader):
                start → icc-t-entry [kaydedici → seen] ─(mode=wait)→ icc-t-wait ──touch [kaydedici → touchSeen]──▶ icc-t-touched
partner/icc-xd-sub (S): start → kaydedici → done
partner/icc-xd-sub-nest (S): start → kaydedici → DirectTrigger (12) + GetInstance (19) → core icc-xd-core-target
                (task config domain: core, useDapr; mapping header YAZMAZ) → done
core/icc-xd-core-target (F, şema icc-xd-core-target-master: starterNote x-roles allow $InstanceBehalfOfStarter):
                icc-xd-target ile aynı şekil; test onu çağıranın kendi sub'ıyla başlatır
```

Üretici `core/Workflows/instance-call-credential-xd/build-instance-call-credential-xd.py` iki kökü de yazar (sürüm
**1.0.3**); ardından `labs/cross-domain/encode-scripts.py` aynı blob'ları üretir (değişiklik yok). Kaydedici
(`IccXdRecordMapping`) aynı domain'dekinin aynısı, ek olarak `userid`'yi kaydeder.

| Test (`InstanceCallCredentialCrossDomainTests`) | XC | Beklenen |
|---|---|---|
| `XC01_SubFlow_NoMappingHeaders_…` | 01 | partner child `sub`/`act_sub` = çağıranın; satır `createdBy` = `act_sub`, `createdByBehalfOf` = `sub` |
| `XC02_SubFlow_BlankSub_…` | 02 | child `sub` görmez, `act_sub` görür; `createdByBehalfOf` boş |
| `XC03_NewInstance_NoMappingHeaders_…` (×2: SubProcess, Start) | 03 | XC-01 ile aynı, partner'da yeni `icc-xd-target` |
| `XC03_NewInstance_BlankSub_…` (×2) | 03 | XC-02 ile aynı |
| `XC04_DirectTrigger_NoMappingHeaders_…` / `XC04_DirectTrigger_BlankSub_…` | 04 | `touch`'ın kaydı (`touchSeen`): `sub`+`act_sub` / yalnız `act_sub` |
| `XC05_Read_NoMappingHeaders_…` (×3) / `XC05_Read_BlankRoleHeader_…` (×3) | 05 | çağıran `role: icc.reader`: task header yoksa `secretNote` döner; task `role = ""` ise dönmez (okuma 200) |
| `XC06_Nested_BlankSubOnPartnerSubFlow_…` | 06 | partner child `sub` görmez; geri çağrılarda core hedefi `touchSeen`'de `sub` görmez (`act_sub` görür), okuma `starterNote`'u döndürmez |
| `XC06_Control_NoMappingHeaders_…` | 06 kontrolü | aynı yol mapping'siz: core hedefi çağıranın `sub`'ını görür, okuma `starterNote`'u döndürür — XC-06'nın yeşili "geri çağrı hiçbir şey taşımıyor" demek olmasın diye |
| `XC07_SubFlow_CrossDomainChildStillReceivesAmbientUserId` | 07 | çağıranın `userId` header'ı partner child'ında `userid` olarak görünür (bilinen, korunan fark) |

**XC-06'nın okuma probu:** okuma hedefte iz bırakmaz; `starterNote` `x-roles` allow `$InstanceBehalfOfStarter` taşır —
yalnız `sub`'ı satırın `CreatedByBehalfOf`'una eşit çağıran görür. Test hedefi çağıranın kendi `sub`'ıyla başlatır ve
iki kontrol GET'i yapar (o `sub` ile görür, `sub`suz görmez). Böylece okuma `starterNote`'u ancak çağrı o `sub`'ı
taşıdıysa döndürür.

**Fixture notları:** cross-domain Start (11) yalnız task config'inin `version`'ıyla partner'dan 404 aldı;
mapping sürümü kendisi verir (`SetVersion("1.0.3")`, cross-domain-lab'ın mapping'leri gibi; üreticinin `VERSION`'ıyla
aynı tutulur). XC-03 hedefi **anahtarla** okur (`{parentId}-proc` / `{parentId}-start`) ve anahtarın partner'a ulaştığını
assert eder: cross-domain Start mapping'in `key`'ini vnext `bc127eda`'ya kadar düşürüyordu
(`TaskBindingMapper.MapStartTask` uzak binding'e `Key` koymuyordu; SubProcess koyuyordu) — bu assert o düzeltmenin pin'i.

```bash
cd tests/Core.IntegrationTests
dotnet test --settings test.runsettings --filter "FullyQualifiedName~InstanceCallCredentialCrossDomain" -v minimal
```

### 2026-11-14 koşusu

Lab imajları vnext `claude/subflow-subprocess-credentials-704267` @ `be83eb7f` (etiket `cred-rule`), provider `dapr`,
caller-role provider `default`. **17/17 yeşil** (iki fixture düzeltmesinden sonra; ilk koşu 15/2: Start 404 + düşen key —
key, Start hedefi o gün cevap id'siyle okunarak geçildi; runtime düzeltmesinden sonra bkz. aşağıdaki koşu).
Partner child'ının core'a geri okuması core logunda `dapr-caller-app-id: vnext-execution-app-partner` ile, header'larda
`act_sub` var, `sub` yok, baggage yalnız `vnext.root.instance.id` — uzak invoker kimlik eklemiyor. Aynı runtime'da tüm
`CrossDomainLab` 43/4/2 (4 kırmızı `FileOffloadCrossDomainTests`: partner sidecar'ında `vnext-blob-local` binding'i yok —
§ 2026-10-27'deki bilinen lab şablonu açığı), `InstanceCallCredentialLab` lab core'unda 18/18, `HumanTaskChain` 23/0/4
(skip'ler morph-idm). OpenObserve/postgres/elasticsearch MCP kapalı: trace'e karşı doğrulanmadı.

### 2026-11-14 koşusu (Start key düzeltmesi)

Lab imajları vnext `bc127eda` (`fix(tasks): carry the instance key on a cross-domain Start task`, etiket `cred-rule`).
XC-03 Start hedefini artık anahtarla okur ve `key`'in mapping'in yazdığı değer olduğunu assert eder; çağrı cevabındaki id
ile okuma geçişi kaldırıldı (bileşenler 1.0.3). Sonuç: `InstanceCallCredentialCrossDomain` **17/17 yeşil** — ör. Start
hedefi partner'da id `1e240b25-3df8-4e72-b44e-8c10b493934e`, `key` = `13be31c1-6bc7-45ef-9227-8a96c958850a-start`; tüm
`CrossDomainLab` 43/4/2 (aynı 4 FileOffload kırmızısı — `couldn't find output binding vnext-blob-local`; 2 warm-up skip);
`InstanceCallCredentialLab` 18/18.

## Data function ETag cross-domain (`data-etag-xd`, vnext#1084)

Plan ve kabul kriterleri: `labs/cross-domain/VNEXT-BUILD-PLAN-data-etag-xd.md` (DX-01..DX-05). Bileşenler
`core/Workflows/data-etag-xd/build-data-etag-xd.py` ile `.csx`'ten üretilir (core parent + partner child/extension).

```
core/de-xd-parent  begin ──auto──▶ wait-otp (SubFlow, process.domain: partner)
partner/de-xd-child  otp ──wrong-otp──▶ otp (veri yazar, state aynı) · approve-otp ──▶ otp-done
partner/de-xd-otp-input (type 3, scope 1) → { maskedPhone, wrongOtp, attempt }  ← child verisi
```

**Koşu 2026-11-18/19** (lab imajları vnext dal `claude/issue-1084-analysis-2a54ea`, commit yok):

| | dapr | http | master `5420efc1` imajları |
|---|---|---|---|
| `DataEtagCrossDomainTests` | 2/2 | 2/2 | **2/2 kırmızı** ("parent answered 304 to the old ETag", bileşik biçim yok) |
| Tüm `CrossDomainLab` | 46 / 4 / 2 skip | 47 / 5 | 44 / 6 / 2 skip |

Ortak kırmızılar dalla master'da aynı: `FileOffloadCrossDomainTests` 4 (partner'da `vnext-blob-local` binding'i
lab'da yok → 503), `http`'de ayrıca bilinen `NewRegistration_IsVisibleToTheNextWarmUp` (discovery paketi).
OpenObserve: `Subflow.Descend/de-xd-child` `vnext_descent_function=data`, `vnext_descent_transport=remote`;
dapr'da `CallLocal/vnext-app-partner/…/functions/data`, http'de düz `GET` istemci span'i.

**Ölçümün bulduğu kusur (düzeltildi):** ilk koşuda partner child **hiç 304 dönmüyordu** (4.205 istekte 0) —
uzak istemci girdi başlıklarını isteğin üstüne birleştirdiği için çağıranın kendi `If-None-Match: "p.c"`'si child
kısmını eziyordu. Sonuç doğru kalıyordu (tam yolda bileşik ETag eşleşiyor), bu yüzden testler yeşildi; bedel her
poll'da partner'da extension koşusu ve core'da aggregate yüklemesiydi. Runtime artık çağıranın koşullu başlıklarını
child'a aktarmıyor; sonrasında partner 1.402 kez 304 döndü (sunucu p50 1.3 ms).

**Ölçüm (dönüşümlü A/B aynı runtime'da: core-içi child `data-etag-subflow-lab` vs partner child `de-xd-parent`,
dapr, 500 istek × 2 koşu; p50 ms):**

| Senaryo | master: yerel / xd | dal (ilk, kusurlu) xd | dal (düzeltilmiş): yerel / xd |
|---|---|---|---|
| 304, değişmedi | 1.07 / 1.06 (hatalı 304) | 8.7 | 2.26–2.44 / 3.88–4.25 |
| 200, child değişti | 5.2 / 7.8 | 8.9–9.3 | 5.8–6.0 / 8.85–8.94 |
| 200, koşulsuz | 5.2 / 7.7 | 9.2–9.6 | 5.8–5.9 / 8.6–8.9 |

Düzeltme sonrası `http` sağlayıcısında da aynı: xd 304 p50 3.64 ms (yerel 2.27), 200 9.1 ms (yerel 6.0–6.3); partner 702 × 304 (p50 1.3 ms); tüm CrossDomainLab 47/5 (düzeltme öncesiyle aynı 5 ortam kırmızısı).

Cross-domain 304: core'da 2 indeksli okuma + bir Dapr çağrısı (p50 ~2.1 ms) ve partner'ın fingerprint 304'ü. Master'ın
1 ms'lik 304'ü child değiştiğinde de 304 döndüğü için hatalıdır. Master ↔ dal sütunları imaj değişimi gerektirdiğinden
zaman-ayrıktır (yük benzer, ~3–5).

**Lab tuzağı (2026-11-19):** `lab.sh up` tekrarlandığında compose, çıkmış `vnext-db-migrator-<d>`'yi yeniden başlatır; sidecar'ı (`network_mode: container:…`) eski ağ isim alanında kalır, migrator Dapr kilidinde `Connection refused` alır ve `compose up failed for core` görülür. Çare: `docker rm -f vnext-db-migrator-core vnext-db-migrator-dapr-core` ile çifti silip yeniden `up`; inatçıysa domain'leri `lab.sh`'ın compose çağrısıyla (`LAB_DAPR_CONFIG` dahil) tek tek kaldırıp `lab.sh status`.

## Busy dinlenmesi bildirimi (`n1-busy-rest`, subflow-cost konseyi N1)

**Soru:** child, Busy alt tipli (`subType: 5`) başlangıç state'inde doğup orada dinlenirse parent bunu öğreniyor mu?
Start transition başlangıç state'ini hedeflediği ve state instance'ı Busy'de park ettiği için start hop'unda
Busy → Active geçişi yoktur ve settlement hiçbir şey yayınlamaz. Parent'ın `held`'den haberdar olmasının **tek**
yolu, oluşturma anındaki `sub:state-changed`'dir (outbox, Inbox ile teslim). Aynı domain'de bu event parent'ın
kendi Inbox'ına gider. Cross-domain'de ise child'ın domain topic'ine (`vnext.partner.…`) yazılır, gövdesinde
parent'ın domain'ini (`core`) taşır ve child'ın Inbox'ı onu domain uyuşmazlığı diye düşürür
(vnext `InstanceSubStateChangedEventHandler`).

Bileşenler (`build-data-etag-xd.py` üretir, `1.0.0`):

| Bileşen | Domain | Rol |
|---|---|---|
| `de-busy-parent` → `de-busy-child` | core → core | kontrol ikizi |
| `de-xd-busy-parent` → `de-xd-busy-child` | core → partner | şüpheli açık |

Her iki child'da da `held` (başlangıç, `subType 5`) ve `released` (bitiş) state'leri vardır. `release`, Busy
instance kabul etmediği için çağrılmaz. Test önce child'ın `held` + `B` olduğunu bekler, ardından parent'ın
instance GET'indeki `metadata.effectiveState`'i 30 sn boyunca okur. State fonksiyonu child'a indiği için bu farkı
gizler, bu yüzden kullanılmaz.

### 2026-11-29 koşusu — N1 doğrulandı (runtime kusuru)

Lab imajları vnext `perf/subflow-cost-11-model-cache-comments` (`c91b3692`), etiket `cost-11`, provider `dapr`.

| Test | Sonuç | Parent `effectiveState` | Korelasyon `SubFlowCurrentState` / `SubFlowNotificationSeq` |
|---|---|---|---|
| N1-01 aynı domain | ✅ | `held` | `held` / 1 |
| N1-02 cross-domain | ❌ | `wait-child` (30 sn sonra) | boş / 0 |

Kalıcı kayıt (cross-domain, parent `6e02fcb7-…`, child `122bfcf6-…`):

- Child `held`, `B`, `SubStateNotificationSeq = 1`, yani event üretildi.
- Partner `sys_queues.OutboxMessages`: `instance.sub.state.changed`, topic
  `vnext.partner.development.instance.sub.state.changed.v1`, gövdede `"domain":"core"`, işlendi.
- Partner `sys_queues.InboxMessages`: aynı event partner'ın kendi Inbox'ına geldi ve işlendi olarak kapandı
  (domain guard'ında düşürüldü).
- Core'un outbox ve inbox tablolarında bu child için hiç satır yok.

**Kapsam:** yaygın durum (child Busy olmayan bir state'te dinlenir) etkilenmez, çünkü start hop'unun Busy → Active
geçişi bildirimi relay ile domain sınırının ötesine taşır (2026-11-28 probu). Açık yalnızca child'ın ilk dinlenme
noktası Busy olduğunda vardır: Busy alt tipli başlangıç state'i ya da park edilmiş bir zincir. Bu durumda parent'ın
projeksiyonu, child'ın bir sonraki hareketine kadar bayat kalır.

### 2026-11-29 koşusu — düzeltmeyle yeşil

Runtime düzeltmesi (vnext `perf/subflow-cost-12-start-response-substate`): runtime'ın child start yanıtı
(`sub/instances/start`) child'ın son bildirimini (`subState`) taşır. Parent bu bildirimi, yalnızca oluşturma
bildirimiyse (`NotificationSeq == 1`) ve child'ın domain'i aynı runtime'da barınmıyorsa, `SubflowStateService`
üzerinden uygular. Lab imajları `cost-12`, provider `dapr`.

| Test | Sonuç | Parent `effectiveState` | Korelasyon |
|---|---|---|---|
| N1-01 aynı domain | ✅ | `held` | `held` / 1 |
| N1-02 cross-domain | ✅ (2 sn) | `held` | `held` / 1 |

Aynı lab'da `CrossDomainLab` + `HumanTaskChain` + subflow suite'leri: 142/13/8. 13 kırmızının hepsi bilinen ortam
sorunu, sub-state yoluyla ilgisi yok:
- `FileOffload*` (6): lab sidecar'ında `vnext-blob-local` yok.
- `FuturePay` (2): MockLab'a "Connection refused".
- `ErrorBoundaryLab.SubFlowFaultChainTests` (5): MockLab'ın HTTP 400 mock'larına ulaşılamıyor.

## Başarı kriteri / bilinen kısıtlar

- 11 test yeşil (her biri kendi `testId`'siyle yeni parent açar).
- `data` fonksiyonu gövdeyi subflow'a **indirmez**, yalnız `?extensions=` iner — AC-04 bunu pinler;
  runtime değiştirilirse test bilerek kırılır.
- vnext-schema 0.0.52 `useDapr`'ı yalnız task 15/19'da tanır → `core/Tasks/cross-domain-lab/` içindeki
  11/12/13/14 dosyaları `npm run validate`'te "must match then schema" verir; runtime alanı okur, alan
  bilinçli korunuyor. `partner/` `npm run validate` kapsamında değil (kabul edilmiş).
- `Discovery.Resolve/partner` span etiketleri (`vnext.discovery.provider=dapr`,
  `vnext.dapr.app_id=vnext-app-partner`) manuel doğrulanır (OpenObserve :5080); test assert etmez.
- Hata enjeksiyonu (callee kapalı → `ERR_DIRECT_INVOKE` → `remote_network_error`) ikinci faz.
- `DiscoveryWarmUpTests` cache'in **içeriğini** okuyamaz: runtime'da cache'i geri okuyan bir endpoint
  yok. `Refreshed` sonucu "okuma başarılı **ve** liste boş değil **ve** her kayıt yazıldı" demektir
  (refresher boş listeyi `Failed` sayar); kayıtların kendisi Redis'ten
  `vnext||discovery:domain:v1:<domain>` ile elle doğrulanır.
- AC-14 registry'ye sentetik bir `warmup-probe-*` domain'i yazar ve **silmez** — kayıt akışının
  geri alma yolu yok. Lokal lab DB'sinde zararsızdır; paylaşılan bir registry'ye karşı koşturma.
