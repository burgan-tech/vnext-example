# json-patch-lab — `updateData` için JSON Patch girdisi (vnext#1233)

## Neyi denetliyor

**Tek iddia:** `inputFormat: { "type": "json-patch" }` tanımlayan bir `updateData` transition'ı RFC 6902 JSON Patch
dokümanı alır — yalnız `add`, `remove`, `replace` — ve onu **üst seviye dizi gövdesi** olarak, saklı veriye satır
kilidi altında sırayla ve ya hep ya hiç uygular. Merge'ün ifade edemediği üç şey çalışır: bir key'i silmek, bir değeri
`null` yapmak, bir dizinin tek elemanını değiştirmek. Kuralın dışındaki her istek veriye dokunmadan reddedilir ve
instance asla fault olmaz. **Merge, json-patch tanımlamayan her yerde eskisi gibi çalışır** — tek fark, merge gövdesini
`application/json-patch+json` etiketiyle gönderen isteğin artık 415 almasıdır.

### `JsonPatchLabTests` — uygulama, sözleşme, merge'ün korunması

| Test | Akış | Ne gösterir |
|---|---|---|
| `Sync_ReplaceRemoveAdd_OnArraysAndObjects_AreAppliedInOrder` | `jpl-plain` | replace/remove/add dizide ve nesnede, sırayla; diğer alanlar kalır |
| `Sync_TheResponse_CarriesTheInstanceAtRest` | `jpl-plain` | sync cevap instance'ı (`id`, `status: A`) taşır |
| `Sync_AddAtAnIndex_InsertsAndShiftsTheRest` | `jpl-plain` | `/documents/1`'e add araya ekler, gerisini kaydırır |
| `Sync_ANullValue_IsStored` | `jpl-plain` | `"value": null` key'i `null` olarak saklar |
| `Sync_AnEmptyDocument_ChangesNothing_AndIsNotAnError` | `jpl-plain` | `[]` → 200, veri aynı |
| `Merge_UpdateData_StillMergesObjects_ReplacesArraysWhole_AndNeverClearsWithNull` | `jpl-merge` | merge `updateData` eskisi gibi: nesne derin merge, dizi bütün olarak değişir, `null` temizlemez |
| `AMergeTransition_OnAFlowWhoseUpdateDataTakesJsonPatch_StillMerges` | `jpl-plain` | json-patch alan akışın manuel transition'ı hâlâ merge eder |
| `AMergeBody_WithAnyOtherJsonMediaType_IsAcceptedAsBefore` (3 durum) | `jpl-merge` | `application/json`, `application/merge-patch+json`, `application/vnd.custom+json` eskisi gibi kabul |
| `AMergeBody_LabelledJsonPatch_IsNowRefused_415_TheOneMergeChange` | `jpl-merge` | merge gövdesi `application/json-patch+json` etiketiyle → 415 `Instance:100062` (önceden JSON olarak okunuyordu) |
| `Sync_AMissingTarget_Is409_NothingIsWritten_AndTheErrorNamesNoValue` | `jpl-plain` | olmayan hedef → 409 `Instance:100060`; ilk (geçerli) operasyon da yazılmaz; hata path'i söyler, değeri söylemez |
| `Sync_AnIndexOutOfRangeOrAMissingParent_Is409` (7 durum) | `jpl-plain` | aralık dışı indeks, sondan ötesine add, olmayan ebeveyn, skaler altına add, baştaki sıfırlı indeks, `-` üzerinde remove → 409 |
| `AnOperationOutsideTheContract_IsRefused` (9 durum) | `jpl-plain` | `test`/`move`/`copy`, kök `""`, PascalCase, `value`'suz replace, `op`'suz operasyon, `/` ile başlamayan path, nesne olmayan operasyon → 400 `Instance:100059` |
| `MoreThanTheDefaultHundredOperations_IsRefused` / `ExactlyTheDefaultHundredOperations_IsApplied` | `jpl-plain` | varsayılan limit: 101 → 400, 100 → 200 |
| `APointerLongerThanOneKiB_IsRefused` / `APointerDeeperThanThirtyTwoSegments_IsRefused` | `jpl-plain` | pointer limitleri → 400 `Instance:100059` |
| `ThePatchInsideTheEnvelope_IsRefused` / `AnObjectBody_OnAJsonPatchUpdateData_IsRefused` / `ThePatchInRawPayloadMode_IsRefused` | `jpl-plain` | zarf, nesne gövde, raw mod → 400 `Instance:100064` |
| `TheJsonPatchMediaType_IsAccepted` | `jpl-plain` | `application/json-patch+json` kabul edilir |
| `TheJsonPatchMediaType_OnAMergeTransition_Is415` (2 durum) | `jpl-plain` / `jpl-merge` | JSON Patch media type'ı merge okuyan transition'a → 415 |
| `AnArray_OnAMergeUpdateData_IsStillTheNonObjectRefusal` | `jpl-merge` | json-patch tanımlamayan `updateData`'ya dizi → eskisi gibi 400 `Instance:100058` |
| `InsideTheScope_IsApplied` / `OutsideTheScope_IsRefused` (3 durum) | `jpl-scoped` | `scope: /documents`: içi uygulanır; dışı, scope'un kendisi, bir operasyonu dışarıda olan doküman → 400 |
| `Async_IsAcceptedAndApplied` | `jpl-plain` | `sync=false` → 202, veriyi job yazar |
| `Async_ARefusal_IsAnsweredAtTheAccept_AndNothingIsQueued` (3 durum) | `jpl-plain` | async dry-run: 409 / 400 / 400 kabulde döner, kuyruğa bir şey girmez, kayıt oluşmaz |
| `TheHistory_KeepsTheOperationsAsSent` | `jpl-plain` | master şeması olmayan akışta geçmiş operasyonları gönderildiği gibi gösterir, `toState: ready` |
| `TheHistory_WithholdsThePatch_UnderFieldRules_WhateverTheCallersGrants` (4 durum) | `jpl-secure` / `jpl-protected` | alan kuralları olan master şemada geçmiş patch gövdesini kimseye göstermez — şifreli alanın düz metni dahil |
| `AFieldTheCallerCannotSee_IsRefused` (3 durum) / `…_IsRefusedTheSame_WhetherOrNotItExists` | `jpl-secure` | `x-roles` gizli alan → 400 `Instance:100061`; alan olsa da olmasa da aynı cevap |
| `AFieldTheCallerCanSee_IsWritable` | `jpl-secure` | auditor için yazılabilir |
| `AMaskedLeaf_IsWritable` / `AContainerOfAMaskedField_IsRefused` (2 durum) / `AnUnguardedSiblingOfAMaskedField_IsWritable` | `jpl-secure` | maskeli yaprak yazılır; container'ı reddedilir; kardeşi yazılır |
| `AResultTheTransitionSchemaRefuses_IsRefused` (2) / `…Accepts_IsApplied…` | `jpl-validated` | transition şeması **sonucu** doğrular |
| `WithAScope_TheTransitionSchemaValidatesTheSubtree_…` (3 durum) | `jpl-scoped-validated` | scope varken şema scope'taki alt ağacı (dizi şeması) doğrular |
| `TheTransitionSchema_SeesTheResultAsTheCallerSeesIt` | `jpl-secure-validated` | kapalı şema `audit`'i bilmez: göremeyen geçer, gören auditor reddedilir |
| `ATaskFailingAfterThePatch_FaultsTheHop_AndARetry_TakesNoPatch_ButTakesTheEmptyEnvelope` | `jpl-plain` | patch'ten sonra task hatası → `F`, patch yazılmış; gövdeli retry (nesne ya da patch) → 400 `Instance:100064`, `F` kalır; client SDK'nın boş zarfı (`{"attributes":{}}`) → `A`, patch bir kez, kayıt yeniden kullanılır |
| `ARetry_WithNoBodyAtAll_IsAccepted` | `jpl-plain` | `{}` gövdeli retry de kabul |

### `JsonPatchLabProtectedFieldTests` — şifreli, hash'li, hesaplanan ve dosya alanları (`jpl-protected`)

| Test | Ne gösterir |
|---|---|
| `AnEncryptedField_IsWritable_AndSealedOnWrite` | `encrypt` alana yazılır; auditor düz metni, diğerleri `ENCRYPTED:AES256:` token'ını okur |
| `AnEncryptedField_CanBeAdded_AndRemoved` | şifreli alan silinir ve yeniden eklenir |
| `AHashedField_IsWritable_AndHashedOnWrite` | `hash` alana yazılır, `HASHED:SHA256:` digest saklanır |
| `AValueCarryingAReservedTokenPrefix_IsRefused` (4 durum) | `ENCRYPTED:`/`HASHED:` önekli değer (iç içe dahil) → 400 `Instance:100041` |
| `AComputedOrFileField_IsNeverWritable` (5 durum) | `x-computed` alan, onun container'ı, `x-storage` alan → 400 `Instance:100061` |
| `TheComputedField_FollowsWhatThePatchWrote` | patch'in yazdığı `lastName` hesaplanan `fullName`'e yansır |
| `AnUnprotectedWriteOfTheSameValue_IsDeduplicated` | korumasız alana aynı değer → yeni veri versiyonu yok (ETag aynı) |
| `AProtectedWriteOfTheSameValue_IsNeverDeduplicated` (2 durum) | şifreli/hash'li alana aynı değer → her zaman yeni versiyon (tahmin edilen değer doğrulanamaz) |

### `JsonPatchLabConcurrencyTests` — eşzamanlılık

| Test | Ne gösterir |
|---|---|
| `ParallelSyncPatches_AllApply_AndNoneIsLost` | 10 paralel sync append: hepsi 200, 13 doküman, kayıp yok (satır kilidi) |
| `ParallelSyncPatches_ThatCannotAllFit_ApplyOnce_AndTheRestAre409` | 8 paralel `remove /documents/2`: biri uygulanır, diğerleri 409 |
| `AnAsyncPatch_ThatNoLongerFitsAtItsApply_IsSkipped_NotFaulted` | tek elemanlı listede 10 paralel async remove: kabulde dry-run'ı geçenlerden biri uygulanır, gerisi uygulamada **atlanır** (kayıt hedef state'siz kapanır, veri değişmez, instance `A`) — yarış skip üretene kadar en çok 5 instance'ta tekrarlanır |

### `JsonPatchLabPublishTests` — publish kuralları

| Test | Ne gösterir |
|---|---|
| `JsonPatchOnUpdateData_IsPublished` (4 durum) | json-patch `updateData`'da, scope'suz ve geçerli scope'larla (`~1` kaçışı dahil) publish edilir |
| `AnExplicitMerge_IsPublished_SameAsLeavingInputFormatOut` | açık `merge` her transition'da kabul |
| `JsonPatch_OnAStateTransition_IsRefused` / `JsonPatch_OnTheStartTransition_IsRefused` / `JsonPatch_BesideAMapping_IsRefused` | publish reddeder |
| `AnInvalidScope_IsRefused` (5 durum) / `AScopeOnMerge_IsRefused` / `AnUnknownType_IsRefused` | geçersiz scope, merge'de scope, bilinmeyen tip → publish reddeder |

### `JsonPatchLabRuntimeConfigTests` — yapılandırma (özel başlatılmış runtime ister)

`VNEXT_JPL_RUNTIME` orchestration host'unun başlatıldığı yapılandırmayı söylemezse bu testler **skip** olur (varsayılan
runtime ikisini de gösteremez):

```bash
cd ../vnext/etc/docker && ./run-docker.sh down core
WorkflowExecution__InstanceDataWrite__JsonPatchMaxOperations=3 ./run-docker.sh up core --offset 0 --no-build --skip-migrate
VNEXT_JPL_RUNTIME=max-operations-3 dotnet test tests/Core.IntegrationTests --settings tests/Core.IntegrationTests/test.runsettings --filter "FullyQualifiedName~JsonPatchLabRuntimeConfigTests"
# json-patch-off: WorkflowExecution__InstanceDataWrite__JsonPatchInput=false ile aynı adımlar, VNEXT_JPL_RUNTIME=json-patch-off
```

| Test | Ne gösterir |
|---|---|
| `ALoweredOperationLimit_RefusesOneMore` / `ALoweredOperationLimit_AppliesUpToIt` | limit 3 iken 4 → 400, 3 → 200 |
| `SwitchedOff_EveryJsonPatchRequest_IsRefused_NeverReadAsAMerge` (sync/async) | anahtar kapalı → 400 `Instance:100063`, veri aynı |
| `SwitchedOff_MergeKeepsWorking` | anahtar kapalıyken merge çalışır |

## Bileşenler

| Bileşen | Not |
|---|---|
| `core/Workflows/json-patch-lab/` | Sekiz akış `build-json-patch-lab.py` ile üretilir (`src/*.csx` → `code` base64) |
| `core/Workflows/json-patch-lab/src/JplFailOnHeaderMapping.csx` | `jpl-plain`'in `updateData` task'ı: istek `x-jpl-fail: 1` taşıyorsa hata atar (retry kendi header'larıyla koşar) |
| `core/Schemas/json-patch-lab/jpl-secure-master.json` | `audit` (`x-roles`: yalnız `morph-idm.auditor`), `customer.pan` (`x-masking` keepLast 4) |
| `core/Schemas/json-patch-lab/jpl-protected-master.json` | `contact.email` (`encrypt`, auditor açık okur), `contact.taxId` (`hash`), `customer.fullName` (`x-computed`), `scan` (`x-storage`) |
| `core/Schemas/json-patch-lab/jpl-result-schema.json` | `jpl-validated`'ın transition şeması: `caseRef` zorunlu, string |
| `core/Schemas/json-patch-lab/jpl-documents-schema.json` | `jpl-scoped-validated`'ın transition şeması: **dizi** şeması, her doküman string `title` ister |
| `core/Schemas/json-patch-lab/jpl-visible-schema.json` | `jpl-secure-validated`'ın kapalı transition şeması (`audit` yok) |

## Bağımlılık

Yalnız core (sistem paketinden `sys-tasks/script-task`; `jpl-protected` için lokal `vnext-blob-local` binding'i ve
alan şifrelemesi — FileOffloadLab/RoleMatrixLab ile aynı). Runtime'ın vnext#1233'ü taşıması gerekir. Kurulu vnext-schema
paketi `inputFormat`'ı henüz tanımıyor: `npm run validate` `inputFormat` taşıyan yedi akışı düşürür (vnext-schema
`feature/json-patch-input-format` dalındaki şema sekizini de geçerli sayar); SDK doğrudan publish ettiği için test engeli
değil.

## Kapsam dışı (unit testte)

- Master şema okunamaması (503 `Instance:100065`) ve platform kaynaklı yazma hatası (503 `Instance:100066`):
  çalışan bir runtime'da üretilemiyor — vnext `JsonPatchInputGateTests`, `CreateTransitionRecordStepJsonPatchTests`.

## Koşum kaydı

**2026-12-04 — ilk hâl (43 test), vnext `1233-…` @ `07bb98a0` + commit'lenmemiş #1233 çalışma ağacı, lokal core:** ilk
koşu 42/43 (testin kendi hatası: nesne üyelerini ham metin olarak karşılaştırıyordu), ikinci koşu **43/43**. Aynı runtime'da
tüm suite 865 geçti / 1 kırmızı / 133 skip — tek kırmızı `InstanceIdFilterLab` `NotAGuid`, `07bb98a0` tabanında da aynı
(lokal DB artefaktı); ortak testlerde sonuç değişmedi; ArrayBodyLab 17/17.

**2026-12-04 — genişletilmiş hâl (109 test), aynı runtime (vnext tarafında boş `attributes` retry düzeltmesiyle):**

- Varsayılan yapılandırma: **104 geçti, 5 skip** (yapılandırma testleri), kırmızı yok.
- `JsonPatchMaxOperations=3` ile: iki limit testi geçti; kontrol olarak koşulan 100 operasyonluk test bu runtime'da
  beklendiği gibi "more operations than this environment allows" ile reddedildi — ayar etkin.
- `JsonPatchInput=false` ile: üç kill-switch testi geçti (sync/async 400 `Instance:100063`, merge çalışıyor); kontrol olarak
  koşulan media type testi `Instance:100063` ile reddedildi — anahtar etkin.

psql: async yarışında ilk denemede 10 istek kabul edildi, 1 uygulandı, **9 atlandı** (kayıt `FinishedAt` dolu, `ToState`
NULL), veri satırı 3 (start + daraltma + tek remove), doküman 0, instance `A`; paralel sync append 11 veri satırı / 13 doküman;
dedup testinde tek satır (start), never-dedup testlerinde 2 satır; şifreli alan saklı formda `ENCRYPTED:AES256:i1:…`,
hash'li alan `HASHED:SHA256:…`; önceki koşudaki retry: incident `IsResolved = t`, veri `1.0.0` → `1.1.0` (patch bir kez).

OpenObserve (REST, `vnext` stream; MCP bu oturumda bağlı değildi): Warning 10294 `JsonPatchApplySkipped` tam **9** adet,
hepsi yarış instance'ında; Warning/Error loglarının geri kalanı kasıtlı task hataları (iki retry testi + SDK canlı kontrolü)
ve açılış gürültüsü. İlk koşuda `PATCH …/transitions/jpl-update` span'leri: 200 n=28 ort. 18.1 ms, p95 82 ms; 400 ort.
3.7 ms; 409 ort. 2.3 ms; 415 ort. 1.3 ms; 202 soğuk ilk istekte 268 ms'in 172 ms'i ilk Dapr `ScheduleJobAlpha1`, sıcak
istekte toplam 38 ms (`Transition.Enqueue` dry-run dahil 8.7 ms), job'daki uygulama 3.6–4.1 ms.

Client SDK canlı kontrolü (`startTransition({ jsonPatch })` ve `retryWorkflow`, vnext-client-sdk-core
`feature/json-patch-transition` build'i, fetch delegate ile aynı runtime'a): **12/12** — dizi gövde olarak gitti, media
type `headerParameters` ile, 409 Result olarak döndü, `jsonPatch` + `body` istek atılmadan reddedildi, patch'ten sonra
fault eden hop SDK'nın `{"attributes":{}}` retry'ı ile `A`'ya döndü, patch bir kez.
