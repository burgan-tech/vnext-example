# role-matrix-lab

## Neyi denetliyor

vNext'in **yetkilendirme yüzeylerinin birbiriyle tutarlı olduğunu** ve her birinin kendi kuralını
doğru uyguladığını denetler: `queryRoles`, `transition.roles`, `availableIn` rol daraltması,
`function.roles`, master şemadaki `x-roles` alan budaması ve bunların hepsini raporlayan
`authorize` function'ı.

Tek cümlelik iddia: **bir client'a gösterilen ile `authorize`'ın söylediği ve okuma
function'larının yaptığı asla birbirinden ayrışmaz.**

Bu bir *davranış* (pipeline) senaryosu değildir — akış kasıtlı olarak sıkıcıdır. Her state, her
transition ve her alan, **farklı bir grant kombinasyonunu görünür kılmak** için seçilmiştir.

**Alan maskeleme (`x-masking`, 2026-09-28, `feature/field-masking-lab`; komite değişikliği 2026-09-30).** Master
şema (`1.0.3`) üç maskeli alan taşır: `maskedForAll` (rolsüz kural — herkes maskeli görür), `maskedExceptAuditor`
(allow-only muafiyet — yalnız auditor açık görür; yanlış yazılmış ya da hiç rolü olmayan caller maskeli görür) ve
`replacedNote` (`replace` → `[gizli]`). Ayrıca `hashedCustomerNo` `x-encryption.type: hash` taşır: değer **yazılırken**
`HASHED:SHA256:<hex>` özetine çevrilir (instance'a özgü tuz, `InstanceSecrets` tablosunda), ham değer hiçbir yerde
kalmaz; herkes (auditor dahil — hash muafiyet almaz) aynı özeti görür, iki instance'ta aynı değer farklı özet üretir.
`SchemaFieldMaskingTests` bunları data function, ETag/304, caller kapsamı ve **instance GET/list** üzerinden doğrular:
Faz 2'den (2026-09-30) itibaren GET, liste, data function, senkron yanıt ve Get* task'leri tek okuma servisinden
(`IInstanceDataReadService`) geçer, hepsi aynı maskeyi ve aynı budamayı uygular. `mirror-self` shared transition'ı bir
GetInstanceData (type 13) task'iyle **kendi** verisini okuyup korumalı alanları korumasız alanlara kopyalar. Trigger task
okuması **task'in kendi header'larıyla** değerlendirilir, transition'ı tetikleyenle değil: `mirror-self` header vermez
(okuma çağıranındır: maker tetiklerse maske, `auditTrail` yok, `vault.email` jeton; auditor tetiklerse açık değerler),
`mirror-self-auditor` input mapping'inde `role: morph-idm.auditor` verir (açık değerler) — kim tetiklerse tetiklesin.
Task'in giden başlık seti mapping başlıkları + mapping'in vermediği her biri için çağıranın credential'ıdır (`sub`,
`act_sub`, `position`, `client_id`, `role`); `role` yalnız çağıranın gönderdiği haliyle, morph-idm'in çözdüğü değil. Mapping ayrıca motorun düz görünümünü
(`context.Instance.Data`) kaydeder. Jetonun kendisi kopyalanmaz — yazma
bekçisi başka bir yola konan jetonu reddeder (`EncryptedValueReservedException`), bu yüzden `mirroredVaultEmail` `<token>`
kaydeder. Faz 1 build'inde (`3b22a803`) bu testlerin 11'i kırmızıdır — ayırt edici taban çizgisi budur.

**İç içe veri (`SchemaFieldExposureNestedTests`).** Yalnız primitif alanlarla mutlu yol yeterli değil: `customer`
nesnesinin altında `x-roles` ALLOW yaprağı (`segment`), `x-roles` DENY alt ağacı (`contact`, maker hariç herkes;
rolsüz çağıran da göremez), bu alt ağacın içinde maske (`email`), hash (`phone`) ve iki seviye aşağıda ALLOW
yaprağı (`address.line1`) var; ayrıca bütün olarak korunan nesne dizisi (`accounts`), korunan sayı
(`riskScore`), `$InstanceStarter` (`ownerNote`, `act_sub` ile) ve korumasız string dizisi (`tags`). Her ALLOW
alanı izinli, izinsiz, izinli+reddedilen ve rolsüz çağıranla ayrı ayrı doğrulanır; gizlenen alt ağacın hiçbir
çocuğunun hiçbir biçimi (açık, maskeli, hash) data function gövdesinde görünmemelidir. Data function ve senkron
transition yanıtı aynı ağacı döndürür; instance GET her rol için data function'la **birebir aynı** ağacı döner.

**Grant combinator'ları (`allOf` / `anyOf`, 2026-10-03, runtime branch `feature/role-grant-combinators`) —
koşuldu: `CombinatorGrantTests` 4/4 yeşil** (dört göz, `queryRoles` `allOf`, `x-roles` budama+maske, `sub` ile anahtarlanan önbellekli data yolu; 2026-10-03, runtime `3bdd5f12`). Paketin tamamı 96/119 — 23 kırmızı daha önce kayıtlı bilinen küme, aynı kategori ve sayıda (queryRoles kararı gateway'in: 16; function mapping CS8197 → 500: 5; act_sub'sız `$InstanceStarter`: 2). Trace doğrulaması yapılmadı (openobserve/elasticsearch erişilemezdi). Ayrı bir akışta: `role-matrix-lab-combinators` (`1.0.0`) + master şema
`role-matrix-combinator-master` (`1.0.0`). Ana akışa dokunulmadı — 113 test onun transition ve alan
listelerini birebir okuyor. Bir grant `role` XOR `allOf` XOR `anyOf` taşır, çocuklar yalnız `{ "role": … }`
(derinlik 1). Değerlendirme Kleene: rol-bağlı yaprak rolsüz caller için *Unknown*, kimlik yaprakları
(`$InstanceStarter`, `$PreviousUser`, `$InstanceBehalfOfStarter`, …) her zaman Evet/Hayır; `allOf`'ta Hayır,
`anyOf`'ta Evet baskın; DENY Evet **veya** Unknown'da, ALLOW yalnız Evet'te tetiklenir. Kimlik:
`$InstanceStarter`/`$PreviousUser` ↔ `act_sub`, behalf-of çifti ↔ `sub` — testler ikisini de açıkça gönderir.
Vaka ALİ (`act_sub=u-ali`) tarafından `c-acme` adına (`sub`) başlatılır, müşteri `customerId=u-veli`.

| Yüzey | Grant seti | Test (`CombinatorGrantTests`) | Beklenen |
|---|---|---|---|
| `checking.approve` — `authorize?transitionKey=approve` | allow `maker`, deny `allOf[maker, $PreviousUser]` | `FourEyes_TheMakerWhoSubmittedMayNotApprove_AnotherMakerMay` | `submit`'i yapan maker AYŞE `false`; başka maker `true`; maker rolüyle başlatan ALİ `true` (başlatan ≠ önceki kullanıcı); rolsüz `false` (deny `Unknown ∧ No = No` tetiklenmez, allow Unknown kabul etmez); approver `false` |
| `draft.queryRoles` — `authorize?queryRoles=true` | allow `allOf[morph-idm.customer, $InstanceStarter]` | `QueryRoles_AllOfCustomerAndStarter_AdmitsOnlyTheStarterWhoIsACustomer` | ALİ (customer + başlatan) `true`; başlatmamış customer `false`; customer olmayan başlatan `false`; rolsüz başlatan `false` (Unknown ∧ Yes) |
| master şema `x-roles` — `data` function | `iban`: allow `anyOf[$InstanceStarter, $InstanceBehalfOfStarter]` + allow `corporate-ops`, `x-masking` keepLast 4 (muaf: `corporate-ops`); `riskNote`: allow `corporate-ops` + deny `allOf[corporate-ops, $InstanceBehalfOfStarter]` | `XRoles_Combinators_PruneAndMaskPerCaller` | ALİ: iban maskeli, riskNote yok · OPS (`sub=c-acme`): iban ham, riskNote yok (deny Yes∧Yes) · başka subject adına ops: iban ham, riskNote **var** · VELİ (rolsüz, `sub=c-acme`): iban maskeli, riskNote yok · ANON: ikisi de yok |
| aynı, önbellekli yol | — | `XRoles_TheCachedDataPathKeysOnTheSubject` | yalnız `sub`'ı farklı iki ops caller aynı önbellek girdisini paylaşmaz (`CallerScopeHash` artık `sub` içerir, sub kapsam kuralı) |

Rol adları lab'ın `morph-idm.` ad alanında (`morph-idm.customer`, `morph-idm.corporate-ops`); plandaki
`customer-role` / `corporate.ops` örneklerinin karşılığıdır.

**Kapsam dışı bırakılan (d):** `x-masking.roles` içinde combinator'ın publish'te reddedilmesi (publish-time ret) bu lab'da
**yazılmadı** — role-matrix-lab'da publish-negatif bir desen yok (bileşenler SDK ile toplu yayınlanır, hiçbir
test `POST api/v1/definitions/publish`'i elle çağırmıyor). Desen `ImplicitStartLab` (`PublishAsync(JsonObject)`)
ve `FanOut` (`FanOutConfigMatrixTests`) içinde var; eklenmesi gerekirse oradan taşınmalı. Kural runtime'da
unit seviyesinde pinli (`SchemaComponentValidator`).

**`$Everyone` predefined rolü (2026-11-10, vnext#1193, runtime PR vnext#1196) —
`EveryoneGrantTests`.** `$Everyone` her caller için Evet olan bir **kimlik yaprağıdır** (rollü/rolsüz, başlatan ya da
değil); caller'ın rol setine hiç bakmaz. Combinator master şeması `1.0.2`'ye, akış `role-matrix-lab-combinators`
`1.0.2`'ye çekildi (generator `COMBINATOR_WORKFLOW_VERSION`; şema dosyası elle yazılır) ve iki alan eklendi:

| Alan | `x-roles` | Beklenen |
|---|---|---|
| `hiddenFromAll` | `[{ grant: deny, role: $Everyone }]` | herkesten gizli |
| `hiddenByWorkaround` | `[{ grant: deny, role: $InstanceStarter }, { grant: allow, role: $InstanceStarter }]` | herkesten gizli — eski geçici çözüm: deny başlatanı, tek allow'lu allowlist diğer herkesi dışarıda bırakır |

Vaka başlatan tarafından (`act_sub=StarterActor`, rol `morph-idm.customer`) iki alan da start gövdesinde dolu olarak
açılır — değer **saklanır**, yalnız okuma yüzeyleri budar. Data function (`X-VNext-Cache-Override`) ve instance GET'te
dört caller için iki alan da yok, gövdede değerlerin metni de geçmiyor: (a) başlatan, (b) `morph-idm.corporate-ops`,
(c) rolsüz, (d) `role: $Everyone` gönderen (rol iddiası hiçbir şeyi değiştirmez). Pozitif kontrol: `x-roles`'suz
`caseRef` / `customerId` dördüne de dönüyor. Ayırt edicilik (akıl yürütme, eski runtime'da koşulmadı): `$Everyone`'ı
tanımayan runtime onu sıradan rol-bağlı yaprak sayar → deny-only set (c)'yi ve (d)'yi budar (rolsüz çağıran için rol-bağlı deny Unknown'dır ve reddeder), (a) ile (b) alanı görür ve
test yine (a) ve (b) üzerinden kırmızıya döner. **Koşuldu 2026-11-10:** yeni sınıf 2/2, paket **106/106** (104 + 2; vnext#1196 @ `3042f401` lokal build, yalnız core, provider `default`); koşudaki 101 `role_matrix_lab` + 8 combinator instance'ının hepsi `A`. Postgres'te iki test instance'ının son `InstancesData` satırı iki değeri de açık taşıyor (`FlowVersion 1.0.2-pkg.1.0.0+core`, `CreatedBy u-role-matrix-starter`). Trace doğrulaması yapılmadı (openobserve/elasticsearch MCP erişilemezdi). Saklama psql ile:
`SELECT "Data"->>'hiddenFromAll', "Data"->>'hiddenByWorkaround' FROM role_matrix_lab_combinators."InstancesData" WHERE "IsLatest" AND "Data" ? 'hiddenFromAll';`

## 2026-11-30 — dizi elemanlarında alan koruması: `items` altında `x-roles` / `x-masking` / `x-encryption` (vnext#1261)

**Neden var.** burgan-tech/vnext#1261 (P1), kaynağı burgan-tech/vnext-client-sdk-core#106: master şemada
`documents.items.properties.addedBy` üzerine konan `x-roles`, yetkisi olmayan `tts-branch-user`'a da servis ediliyordu
(0.0.97 ve 0.0.104'te ölçüldü). Kök neden: şema ayrıştırıcısı `items`'a hiç inmiyor — `items` altındaki `x-roles`
**sessizce açık** kalıyor (publish'te doğrulanmıyor bile), `x-masking` / `x-encryption` ise `items` altında publish'te
reddediliyor (kapalı). Konsey kararı: vnext `docs/agent-council/sessions/README.md`, oturum
`2026-11-30-array-item-field-protection`. Bakımcı kararı (2026-11-30): düzeltme **tek PR** ve **kırıcı değil** — okuma
tarafı, yazma bekçisi ve dizide `x-encryption` birlikte gelir; runtime'ın hiç okumadığı yerdeki `x-roles` reddedilmez,
publish olur ve yalnız bir uyarı loglanır.

**Kural (düzeltmeden sonra).** Dizi elemanının içindeki bir alan **her elemanda** korunur; dizi kural anahtarına indis
eklemez (`documents.addedBy`; skaler eleman → dizinin kendi yolu, `phones`). Eleman düşürülmez, sıra ve sayı değişmez.
Her okuma yüzeyi aynı planı uygular: data function, instance GET, liste, senkron yanıt, Get* task'leri, geçmiş.
**Yazma bekçisi:** doğrudan client merge'ünde (manual, transition mapping'i yok, instance var) gövde, çağırana gizli ya da
maskeli bir eleman yolunun üstündeki diziyi taşıyorsa — içeriği ne olursa olsun, boş dizi dahil — kabulden önce
**400 `Instance:100056`**. Gerekçe: diziler merge'de **bütün olarak** değişir; kabul etmek gizli alanı her elemandan
silerdi (ya da maskeyi saklardı). Mapping'li transition kapsam dışıdır (mapping filtresiz veriyi okur, kaybetmez).
**Dizide şifreleme:** eleman alanındaki `x-encryption` (`encrypt` ve `hash`) her elemana ayrı uygulanır — her değer kendi
jetonu (eşit düz metinlerde bile farklı) ya da yazarken üretilen özeti olarak saklanır; muaf rol (`encrypt` `roles`) her
elemanı açık, diğer herkes her elemanın kendi jetonunu okur. İstemci okuduğu jeton/özetleri diziyle geri gönderebilir —
yer değiştirerek de (sıralama, silme) — ama bir değeri o alanda saklandığından fazla kez, başka alanın jetonunu ya da
uydurma bir değeri gönderemez (kabulden önce **400 `Instance:100041`**). Yalnız `x-encryption` taşıyan elemanlar bekçiyi
tetiklemez (jetonlar gidip gelir). Şifreli eleman yoluna ya da atasına filtre/groupBy/aggregation → 400.

Ana akışa ve `role-matrix-master`'a dokunulmadı; üç ayrı akış, generator'dan üretilir:

| Akış (`1.0.0`) | Master şema (`1.0.0`) | Transition'lar (`drafting`, hepsi `$self`) |
|---|---|---|
| `role-matrix-items` | `role-matrix-items-master` — `rootNote` (allow auditor, kök kontrol), `documents[].addedBy` (allow approver+auditor), `documents[].pages[].reviewer` (allow auditor), `grid[][].secret` (allow auditor, dizi içinde dizi), `labels[]` (korumasız string dizisi), `mirroredDocuments[]` | `edit-documents` (mapping yok — bekçi yüzeyi), `append-document` (transition mapping'i `newDocument`'i **saklanan** diziye ekler), `mirror` (header'sız GetInstanceData = çağıranın görüşü → `mirroredDocuments`), `touch` (senkron yanıt) |
| `role-matrix-items-mask` | `role-matrix-items-mask-master` — `cards[].pan` (mask keepLast 4, muaf: auditor), `cards[].history[].ref` (replace `***`, muafiyet yok), `phones[]` (skaler eleman, mask keepFirst 2, muafiyet yok), `mirroredCards[]` | `edit-cards` (mapping yok), `mirror` (→ `mirroredCards`) |
| `role-matrix-items-encrypt` | `role-matrix-items-encrypt-master` — `ids[].ssn` (encrypt, muaf: auditor), `ids[].ref` (hash), `ids[].label` (düz), `codes[]` (skaler eleman, encrypt, muaf: auditor), `mirroredIds[]` | `edit-ids` (mapping yok — doğrudan merge), `drop-first` (transition mapping'i **saklanan** `ids`'in — jetonlar — ilk elemanını atar, kalanı kaymış konumlarla döner), `mirror` (→ `mirroredIds`; jeton başka alana yazılamadığı için `<token>` / `<digest>` işareti kaydedilir) |

Yeni task'ler: `role-matrix-items-read-task`, `role-matrix-items-mask-read-task`, `role-matrix-items-encrypt-read-task`
(type 13, `config.flow` kendi akışı — `mirror-self` deseninin aynısı). Mapping'ler: `ItemsAppendDocumentMapping` ve
`ItemsDropFirstIdMapping` (transition mapping'leri), `ItemsSelfReadMapping`, `ItemsMaskSelfReadMapping`,
`ItemsEncryptSelfReadMapping`, `ItemsMaskSeedMapping` (start task'i). Vakalar **anahtarlı** başlatılır (`{ key, attributes }`)
ki liste `{"key":{"eq":…}}` ile tam bu instance'a süzülsün. `role-matrix-items` vakası **auditor** tarafından tüm ağaç start
gövdesinde açılır (tek istisna: viewer start'ını pinleyen test). Maskeli akışta `cards`/`phones` **start task'iyle**
yazılır — tasarım gereği (her vakada aynı sabit değerler); bekçi start'ta çalışmadığından buna bağlı değildir. Şifreli
akışta `ids`/`codes` auditor'ın **start gövdesiyle** düz metin gelir (saklı veri yok: ne bekçi ne echo kuralı devrede).

`SchemaFieldArrayItemsTests` (24 test, `role-matrix-items`):

| Test | Pinlenen |
|---|---|
| `TheDataFunction_PrunesItemFieldsOnEveryElement_PerCaller` (5) | viewer / maker / rolsüz: hiçbir korumalı alan yok; approver yalnız `addedBy`; auditor hepsi. Her durumda `title`/`text`/`cell` var, `documents` 2, `pages` 2+2, `grid` 2+1 eleman, sıra aynı, `labels` = `[a, b]` |
| `TheDataFunction_LeaksNoHiddenItemValue_AnywhereInAViewersBody` | viewer gövdesinde gizli değerlerin hiçbiri ve `"addedBy"`/`"reviewer"`/`"secret"` anahtarları yok |
| `TheInstanceGet_PrunesItemFieldsOnEveryElement` (3) / `TheInstanceList_FilteredByKey_PrunesItemFieldsOnEveryElement` (3) | GET ve anahtarla süzülmüş liste aynı budamayı uygular (viewer, approver, auditor) |
| `ASyncTransitionResponse_PrunesItemFieldsOnEveryElement_ForAViewer` | `touch?sync=true` yanıtının `attributes`'ı budanmış; yeni `caseRef` yanıtta |
| `AGetInstanceDataTaskWithoutHeaders_ReadsTheItemsAsItsCaller` (3) | `mirror`'ı viewer sürerse `mirroredDocuments` (auditor okur) `addedBy`/`reviewer`'sız; approver → yalnız `addedBy`; auditor → ikisi de |
| `TheHistory_PrunesItemFieldsOnEveryElementOfTheRecordedStartBody` | `GET …/transitions` start satırı gövdesi viewer'a budanmış, auditor'a tam |
| `TheWriteGuard_RefusesAViewersDocumentsArray_WhateverItHolds` (2) | viewer `edit-documents` `{documents:[{title:"x"}]}` ve `{documents:[]}` → 400 `Instance:100056`; instance `A`/`drafting`, auditor saklanan ağacı aynen görür |
| `AViewerMayStartAnInstanceWithDocuments_BecauseAStartOverwritesNothing` | viewer `documents` (2 eleman, `title`+`addedBy`) taşıyan start → 2xx (saklı veri yok, bekçi start'ta çalışmaz); auditor `addedBy`'ları gönderildiği gibi görür, viewer'a budanmış |
| `TheWriteGuard_AcceptsAViewersBodyWithoutTheArray` | viewer `{caseRef}` → 200, `caseRef` değişti, ağaç aynı |
| `TheWriteGuard_AcceptsTheAuditorsDocumentsArray_AndItIsApplied` | auditor `documents` → 200, dizi bütün olarak değişti |
| `AMappedAppend_ByAViewer_IsAccepted_AndKeepsTheHiddenFieldsOfTheStoredElements` | viewer `append-document` → 200; auditor 3 eleman görür, ilk ikisinin `addedBy`/`reviewer`'ı yerinde |
| `TheWriteGuard_AcceptsAViewersEditOfAnUnguardedScalarArray` | viewer `{labels:[x,y,z]}` → 200 (altında korumalı yol yok) |

`SchemaFieldArrayItemsMaskingTests` (19 test, `role-matrix-items-mask`):

| Test | Pinlenen |
|---|---|
| `TheDataFunction_MasksItemFieldsOnEveryElement_PerCaller` (5) | her `pan` maskeli (aynı uzunluk, son 4) — auditor hariç; her `ref` `***` ve her `phones[k]` ilk 2 karakter — auditor dahil; `holder` ham. Yanlış yazılmış rol maskeli |
| `TheDataFunction_ServesNoRawMaskedItemValue` | viewer gövdesinde ham `pan`/`ref`/telefon yok; auditor gövdesinde yalnız `pan`'lar ham |
| `InstanceGetAndList_MaskItemFieldsOnEveryElement` (2) | GET + anahtarlı liste aynı maskeyi uygular |
| `AGetInstanceDataTaskWithoutHeaders_CopiesTheItemsAsItsCallerIsServedThem` (2) | `mirror` viewer → `mirroredCards` maskeli; auditor → `pan` açık, `ref` yine `***` |
| `TheWriteGuard_RefusesACardsArray_ForEveryCaller` (2) | `edit-cards` `cards` → viewer **ve auditor** 400 `Instance:100056` (`history[].ref` herkese maskeli — muafiyet yok) |
| `TheWriteGuard_RefusesAPhonesArray_ForEveryCaller` (2) | yalnız `phones` → herkese 400 (maskeli skaler eleman) |
| `TheWriteGuard_AcceptsABodyWithNeitherArray` | iki diziyi de taşımayan gövde → 200 |
| `GroupingTheListByAnArrayWithMaskedItems_IsRefused` | viewer, anahtarla süzülmüş liste `groupBy={"fields":["attributes.cards"],"aggregations":{"count":true}}` → 400 ve yanıtta ham `pan` yok (düzeltmesiz runtime grup adı olarak ham diziyi döner: iki koşul da kırmızı) |
| `AggregatingAMaskedItemField_IsRefused` (2) | `groupBy` içinde `"max"` / `"min"`: `"attributes.cards.pan"` → 400, ham `pan` yok |
| `GroupingByASiblingTopLevelField_StillWorks` | kontrol: `groupBy` `attributes.caseRef` → 200, tek grup, `name` = `caseRef`, `count` 1 |

Sorgu sözdizimi RowSecurityLab `CallerFilterAndGroupingTests` G-2'den (string yolu: `groupBy` ayrı query parametresi,
`filter` yanında; aggregations `groupBy` içine gömülür — vnext `docs/runtime/instance-filtering-and-queries.md` § List queries).

`SchemaFieldArrayItemsEncryptionTests` (13 test, `role-matrix-items-encrypt`; `ids` 3 eleman, 0 ve 2'nin `ssn` düz
metni aynı; `codes` 2 değer):

| Test | Pinlenen |
|---|---|
| `TheExemptRole_ReadsEveryElementInClear_AndEveryRefAsADigest` | auditor: her `ids[i].ssn` ve `codes[i]` açık, her `ref` `HASHED:SHA256:` özeti; ham `ref` gövdede hiç yok |
| `EveryOtherCaller_ReadsEachElementsOwnToken_DistinctEvenForEqualPlaintexts` (3) | viewer / rolsüz / yanlış yazılmış rol: her `ssn` ve `codes` elemanı `ENCRYPTED:AES256:` jetonu, beş jeton da farklı (0 ve 2 eşit düz metin), `label` düz, gövdede ham değer yok |
| `TheInstanceGet_ServesTokensToAViewer_AndPlaintextToTheAuditor` | instance GET aynı kuralı uygular |
| `AViewerSendingTheArrayBackAsRead_IsAccepted_AndChangesNothing` | viewer `edit-ids` okuduğu `ids`'i (jeton + özet) aynen geri yollar → 200 (bekçi tetiklenmez); auditor aynı düz metinleri ve özetleri okur |
| `AViewerSendingTheArrayBackReordered_IsAccepted_AndTheAuditorReadsTheNewOrder` | 0 ve 1 yer değiştirmiş → 200; auditor düz metinleri ve özetleri yeni sırada okur |
| `DuplicatingAStoredTokenIntoAnExtraElement_IsRefused` | eleman 1'in jetonu 4. elemanda → 400 `Instance:100041`; saklanan veri aynı |
| `ATokenFromAnotherField_IsRefused` | `codes[0]` jetonu `ids[0].ssn`'de → 400 `Instance:100041` |
| `AMappingThatDropsTheFirstElement_ShiftsTheTokens_AndTheyStillOpen` | auditor `drop-first` → 200; 2 eleman, eski 1 ve 2'nin düz metinleri ve özetleri |
| `GroupingTheListByTheEncryptedArray_IsRefused` | auditor `groupBy` `attributes.ids` → 400, gövdede düz `ssn` yok |
| `AGetInstanceDataTaskWithoutHeaders_IsServedTokensOrPlaintextAsItsCaller` (2) | `mirror` viewer → `mirroredIds[i].ssn` = `<token>`; auditor → düz metin; `ref` her ikisinde `<digest>` |

`SchemaFieldArrayItemsPublishTests` (12 test, ad-hoc şema, `SchemaRolesLabTests` deseni: `POST api/v1/definitions/publish`,
anahtar `role-matrix-items-probe`, her çağrıda taze sürüm):

| Test | Beklenen |
|---|---|
| `XRolesOnTheItemsSchemaItself_PublishesWithAWarning` | `tags.items` üzerinde `x-roles` → 200 (uyarı loglanır; alan orada korunmaz) |
| `XRolesUnderADefsDefinitionReferencedByItems_PublishesWithAWarning` | `$defs.row` içinde `x-roles`, `items: {$ref}` → 200 + uyarı |
| `XRolesUnderAdditionalProperties_PublishesWithAWarning` | `additionalProperties` içinde `x-roles` → 200 + uyarı |
| `XMaskingOnAnItemProperty_UnderAnArrayDeclaringIncludes_IsRefused` | dizi `x-filterOperators: [includes]` + eleman alanında `x-masking` → 400 (tahmin kahini) |
| `AMalformedGrantInAnItemPropertysXRoles_IsRefused` | `x-roles: [{grant: allow}]` (rolsüz) → 400 |
| `EncryptionUnderItems_Publishes` (2) | eleman alanında `x-encryption` `encrypt` / `hash` → 200 (eski `EncryptUnderItems_IsStillRefused_UntilArrayEncryptionShips`) |
| `TheLabSchemas_Publish` (3) | üç lab şeması (probe anahtarı, `$id`'siz) → 200 |
| `XRolesOnTheArrayProperty_AndOnAnItemProperty_Publishes` / `XMaskingOnAnItemProperty_WithoutAFilterKeyword_Publishes` | doğru yerleşim ve `includes` reddinin temiz ikizi → 200 |

**Master'da ölçülen (`72263458`, #1261 `src`'si stash'li — yeni dosyalar dahil —, 2026-11-30): 15/68.**
`SchemaFieldArrayItemsTests` 8/24 (16 kırmızı: non-auditor data/GET/liste satırları, ham gövde, senkron yanıt,
viewer/approver `mirror`, geçmiş, iki bekçi satırı — master 200 döner ve gizli alanları siler —, viewer start'ının viewer
okuması; yeşil: 4 auditor satırı + bekçinin tetiklenmemesi gereken 4 kontrol). `SchemaFieldArrayItemsMaskingTests` 1/19.
`SchemaFieldArrayItemsEncryptionTests` 0/13: akış düzeltme koşusunda yayınlandığı için master onu **çalıştırır** ve dizi
elemanlarını düz metin saklar ve servis eder (viewer `ids[0].ssn` = ham SSN, `ref` özetsiz, `attributes.ids` ile groupBy
200) — `item-field-protection-rollout-floor` bilinen sorununun ta kendisi. `SchemaFieldArrayItemsPublishTests` 6/12
(kırmızı: bozuk eleman grant'i master'da 200; `encrypt`/`hash` pozitifleri, mask ve encrypt lab şemaları, mask ikizi
master'da 400; yeşil: üç `x-roles` uyarı vakası master'da da 200 — kırıcı değil —, `includes` reddi, items lab şeması,
`x-roles` ikizi). İlk iki koşu kaydı bu değişiklikten önceki 10 testlik publish sınıfına aittir.

**Runtime davranışı — dayanak.** Testler konsey ve bakımcı kararını pinler; lab yazılırken vnext çalışma ağacındaki
(commit'siz) #1261 koduyla karşılaştırıldı — echo kuralı `EncryptedValueFormat.FindIntroducedToken` (kural anahtarı başına
sayım, istek tarafı) ve `InstanceDataProtector` (mapping tarafı, aynı kural anahtarı); x-roles yerleşim uyarıları
`FieldMaskingDefinition.ValidateRolesPlacement` (`IsWarning`); bekçi `TransitionValidationService.GuardProtectedArrayWriteAsync` → `SchemaExposurePlan.ObscuresElementsOf`,
kod `WorkflowErrorCodes.ProtectedArrayWriteRefused` = `Instance:100056`; muaf olunan maske sayılmaz (auditor `pan`'da
muaf, `ref`'te değil → 400). Bekçi **start'ta çalışmaz**: `context.Instance.LatestData is null` iken (kök start ya da
SubFlow çocuk start'ı — saklı veri yok, üzerine yazılacak bir şey yok) `Ok` döner; viewer start testi bunu pinler. Varsayılanlar: start gövdesi geçmişte `attributes` olarak
kaydedilir (zarf kaydedilirse helper `attributes`'ı açar); maske karakteri `*` (mevcut maske testleriyle aynı); publish
retlerinde yalnız 400 doğrulanır, mesaj metni pinlenmez.

Nasıl çalıştırılır (bileşenler değiştiyse önce generator; şema dosyaları elle yazılır):

```bash
python3 core/Workflows/role-matrix-lab/build-role-matrix-lab.py
dotnet test tests/Core.IntegrationTests --filter "FullyQualifiedName~RoleMatrixLab.SchemaFieldArrayItems"
```

Koşu kaydı:

| Tarih | Runtime (commit, build) | `SchemaFieldArrayItemsTests` | `SchemaFieldArrayItemsMaskingTests` | `SchemaFieldArrayItemsPublishTests` | `SchemaFieldArrayItemsEncryptionTests` | Paket (RoleMatrixLab) | Kanıt (psql / trace) |
|---|---|---|---|---|---|---|---|
| 2026-11-30 | vnext master `72263458` (#1261 düzeltmesinin `src`'si stash'li; lokal core, `VNEXT_BASE_URL` 4201) | **8**/24 (16 kırmızı) | **1**/19 (18 kırmızı) | **4**/10 (6 kırmızı) | — (sınıf yoktu) | — | Sızıntı yeniden üretildi: Viewer ve rolsüz çağıran data function / GET / liste / senkron yanıt / geçmiş / Get* mirror'da `addedBy`, `reviewer`, `secret` görüyor; `attributes.cards` ile groupBy ham PAN'ları döndürüyor; publish `$defs`, `additionalProperties`, `items` şeması üzerindeki `x-roles`'u ve bozuk eleman grant'ini kabul ediyor, `items` altındaki `x-masking`'i reddediyor. Yeşil kalanlar: bekçinin aşırı tetiklenmediği kontroller + publish ikizleri. Maske akışı (düzeltme koşusunda yayınlanmış) master'da ham PAN servis ediyor — `item-field-protection-rollout-floor` bilinen sorununun ta kendisi |
| 2026-11-30 | vnext `1261-bug-apply-x-roles-x-masking-x-encryption-inside-array-items`, commit'siz ara ağaç (o haliyle commit edilmedi; tek PR kararından önce; lokal core) | **24/24** | **19/19** | **10/10** | — (sınıf yoktu) | **175/175** (tam koşu içinde) | Tam paket: 872 geçti / 1 kırmızı / 132 atlandı — tek kırmızı `InstanceIdFilterLab` `NotAGuid` (lokal DB artefaktı: `idf-reader` 1.0.0 fixture düzeltmesinden önce yayınlanmış). psql: `role_matrix_items` son satırların 94/96'sı `addedBy` saklıyor (2'si Auditor'ün kendi düzenlemesi), maske akışında 70 satır ham PAN saklıyor (maske yalnız okumada). OpenObserve / Postgres MCP bağlı değildi: trace'e karşı doğrulanmadı, süre iddiası yok |
| 2026-11-30 (tek PR) | vnext master `72263458` (#1261 `src`'si stash'li, yeni dosyalar dahil; lokal core 4201) | **8**/24 (16 kırmızı) | **1**/19 (18 kırmızı) | **6**/12 (6 kırmızı) | **0**/13 (13 kırmızı) | — | Şifreleme akışı (düzeltme koşusunda yayınlanmış) master'da dizi elemanlarını düz metin saklıyor ve viewer'a servis ediyor; `ref` özetlenmiyor; publish items altındaki `encrypt`/`hash`'i ve maskeyi reddediyor, bozuk eleman grant'ini kabul ediyor |
| 2026-11-30 (tek PR) | vnext `1261-bug-apply-x-roles-x-masking-x-encryption-inside-array-items`, commit'siz son ağaç = commit `ab84d7cf` (`src` aynı; base `72263458`; lokal core 4201) | **24/24** | **19/19** | **12/12** | **13/13** | **190/190** (tam koşu içinde) | Tam paket: 887 geçti / 1 kırmızı / 132 atlandı — tek kırmızı yine `InstanceIdFilterLab` `NotAGuid` (lokal DB artefaktı). psql `role_matrix_items_encrypt.InstancesData` (17 satır): `ids[].ssn` 50/50 eleman `ENCRYPTED:AES256:`, `ids[].ref` 50/50 `HASHED:SHA256:`, `codes[]` 34/34 jeton; ham değer yalnız auditor `mirror`'ının bilerek korumasız `mirroredIds`'e yazdığı 1 satırda. OpenObserve (HTTP API; MCP bağlı değildi), lab penceresi: `Instance.AppendData` 164 çağrı ort. 0,41 / p95 2,03 / maks 3,49 ms; `Instance.Read/instance` ort. 1,91 / p95 3,78 ms; `Instance.Read/data` ort. 1,87 / p95 4,57 ms; `Transition.Validate` ort. 0,13 / p95 0,30 ms (8 hata span'ı = beklenen 400'ler); 5xx yok |

## 2026-11-20 — transition geçmişi: body filtresi ve header listeleri (vnext#1260)

`GET .../instances/{id}/transitions` her satırın request body'sini kaydedildiği gibi (düz metin) saklar; #1260'a kadar
bunu her çağırana süzmeden dönüyordu. Artık body, instance GET / list / data function ile aynı master-şema planından
geçer (`x-roles` → `x-masking` → `x-encryption`, istek başına bir kez kurulur); plan kurulamazsa (tanım ya da master
şema okunamadı) body `null` döner, satır yine döner. Header'lar ilk koşuda `Workflow:TransitionHistory:Headers:Read {Allow, Deny}`
config'inden geçer; iki liste de boşsa (varsayılan) davranış eskisiyle aynıdır. Yalnız yanıt değişir: saklanan satır
ve `context.CurrentTransition.Header` olduğu gibi kalır.

`TransitionHistoryExposureTests` (5 test) korumalı alanları **start body'sinde** gönderir; start satırının
kaydedilmiş body'si onları açık taşır:

| Test | Pinlenen |
|---|---|
| `XRoles_PruneTheRecordedBody_PerCaller` | maker `auditTrail` + `decisionNote` görmez, approver yalnız `decisionNote`'u, auditor ikisini; `caseRef` herkeste |
| `XMasking_AppliesToTheRecordedBody_WithTheAllowListExemption` | `maskedForAll` / `replacedNote` herkese maskeli; `maskedExceptAuditor` auditor'a açık |
| `XEncryption_NeverEchoesThePlaintextToANonExemptCaller` | `hash` alanının ham değeri ve muaf olmayan çağırana `encrypt` (`vault.email`) yanıtta yok; auditor `vault.email`'i açık görür |
| `ALaterTransitionRow_IsFilteredWithTheSamePlan` | `record-note` satırının body'si de aynı planla süzülür |
| `WithoutHeaderConfiguration_RecordedHeadersAreReturnedAsBefore` | config yokken gönderilen `x-history-probe` header'ı geçmişte döner |

**Koşuldu 2026-11-20:** paket **122/122** yeşil (117 + 5; vnext `claude/issue-112-analysis-55b8ce` @ `e415741d` lokal
build, yalnız core, provider `default`). Postgres'te `role_matrix_lab."InstanceTransitions"` start satırlarının `Body`'si
korumalı değerleri düz metin taşıyor (`auditTrail`, `maskedForAll` IBAN'ı, `vault.email`; 3 satırda `98765432109` /
`history-vault@example.com`) — testler süzmeyi yanıtta görüyor, saklamada değil. **Ayırt edici koşu (header):**
host'lar `Workflow__TransitionHistory__Headers__Read__Deny__0=x-history-probe` (+ `__1=Authorization`) ile yeniden
başlatıldığında son test kırmızıya döndü (`Actual: null`), diğer 4'ü yeşil kaldı; aynı satırların saklanan `Header`'ı
`x-history-probe`'u hâlâ taşıyor (2/2). Body tarafı için ayrı bir master koşusu yapılmadı: master'da body hiç
süzülmediği için ilk dört testin kırmızı olacağı vnext'in Faz 0 unit testleriyle (R1, R3 master'da kırmızı) gösterildi.
Trace doğrulaması yapılmadı (openobserve / elasticsearch MCP bağlı değildi).

**2026-11-23 güncellemesi (Chair kararı):** header ayarı **yalnız Deny** olarak yeniden adlandırıldı:
`Workflow:HeaderExposure:Deny` (Allow kaldırıldı, varsayılan liste yok). Liste artık geçmiş yanıtının yanında kayda
yazmayı ve script/mapping'lerdeki `context.Headers`'ı da kapsıyor. Yukarıdaki `Workflow__TransitionHistory__Headers__…`
ortam değişkenleri artık geçersiz; bu davranışın e2e kanıtı ayrı senaryoda: [HeaderExposureLab](../HeaderExposureLab/README.md).
`TransitionHistoryExposureTests` (varsayılan liste boş) 2026-11-23'te yeni ayarla da 5/5 yeşil.

## 2026-11-10 — start yetkisi: `authorize?type=instance` (vnext#1203)

`GET /api/v1/{domain}/workflows/{flow}/functions/authorize?type=instance` — instance henüz yokken "bu caller bu
akıştan instance başlatabilir mi?" sorusunu akışın kendi `startTransition.roles`'u ile cevaplar; gateway
`POST .../instances/start`'ı bununla kapılar. `StartAuthorizeTests` (11 test) üç küçük kardeş akış kullanır
(start grant'leri akış başınadır):

| Akış | `startTransition.roles` | Beklenen |
|---|---|---|
| `role-matrix-lab-start-open` | yok | herkes (rolsüz dahil) 200 |
| `role-matrix-lab-start-gated` | `allow maker`, `deny viewer`, `allow $InstanceStarter`, `deny $PreviousUser`, `deny $user.$.context.Instance.Data.blockedUserId` | `maker` 200; `approver`, `viewer`, rolsüz, `maker,viewer` 403 |
| `role-matrix-lab-start-starter-only` | yalnız `allow $InstanceStarter` | herkes 403 (`act_sub` gönderse bile) |

Instance'a bağlı grant'ler start'ta **eşleşmez**: ne izin verir ne reddeder (`act_sub` taşıyan approver
yine 403, `deny $PreviousUser`/`$user.` maker'ı reddetmez). Ek olarak: `version` sabitleme (1.0.0 → 200,
9.9.9 → 404), eksik ya da desteklenmeyen `type` 400 (`Authorization:110005`; `type` yok, `type=transition`, `type=Instance`, eski `start=true`), bilinmeyen akış 404 ve runtime'ın start rollerini **kendisinin
zorlamadığı** (gateway'in işi) pinlenir.

URL'ler `TestDomain.Name`'den kurulur; sınıf başka bir checkout'un `core`'u ayaktayken yan domain'de
koşabilir: vnext'te `./run-docker.sh up startauth --offset 30`, init'ten sistem paketi
(`curl -X POST localhost:3035/api/package/runtime/publish -d '{"appDomain":"startauth"}' -H 'content-type: application/json'`),
`test.runsettings.local`'da `VNEXT_BASE_URL=http://localhost:4231` + `VNEXT_DOMAIN=startauth`.

**Koşuldu 2026-11-11:** 11/11 yeşil — `type=instance` biçimi (vnext `caa52c89` lokal build, yan domain `startauth`); dört 400 vakası karar mantığına girmedi (20 çağrı = 14 karar + 2×404 + 4×400). Önceki koşu 2026-11-10: 8/8 (`start=true` biçimi). Audit logu (`Target: start:<key>`)
her kararı doğruladı; OpenObserve'de `Auth.Decide` ort. 0,41 ms / maks 3,7 ms, iz ağacında instance
yüklemesi yok. Script-plugin-lab'in 3 function'ı plugin DLL'i olmadığı için publish edilmedi (bu sınıfla ilgisiz).

## 2026-10-05 — "bilinen 23 kırmızı" kapandı: 104/104 yeşil

vnext `master` @ `1104d8ae` (0.0.99 kapsamı), lokal build, yalnız core, provider `default`. Paket
**104/104**, ~1 dk. Koşudaki 101 `role_matrix_lab` instance'ının 101'i `A` — "takılma" gözlenmedi
(tam suite'te bu sınıf alfabetik olarak cross-domain timeout'larının **arkasında** koşuyordu; yalnız
core ile tam suite önceden 36 dk sürüyor ve RoleMatrixLab'a gelene kadar "asılı" görünüyordu).
23 kırmızının hiçbiri runtime kusuru değildi:

| Küme | Test | Neden | Düzeltme |
|---|---|---|---|
| `queryRoles` okuma kapısı | 15 `QueryRoleGateTests` + `AuthorizeFunctionTests.Authorize_QueryRoles_*` | Kapılar 2026-09-23'te silindi; okuma fonksiyonları her çağırana cevap verir, kural `authorize?queryRoles=true`'dadır | `QueryRoleGateTests` yeniden yazıldı (aşağıda) |
| Function mapping derlenmiyordu | 5 `CustomFunctionAuthorizationTests` | `RoleMatrixSummaryMapping.csx`: `dynamic` `context.Headers` üzerinde `out var` → CS8197 → her çağrı 500, ilk commit'ten beri | Statik tipe bağlandı; function **`1.0.1`**, workflow **`1.0.9`**; `HasExecuted` zarf-bağımsız (yanıt artık `{ "roleMatrixSummary": { "data": … } }`) |
| `$InstanceStarter` | `Escalate_IsOfferedToTheInstanceStarter`, `Authorize_DeniesATransitionThatIsNotAvailableInTheCurrentState` | Runtime başlatanı `act_sub`'dan kaydeder; test tabanı yalnız `user_reference` gönderiyordu | `StarterActor` sabiti + `actSub` parametresi — yalnız bu testlerde (global `Headers()`'a eklemek her çağıranı "başlatan" yapardı) |

**`QueryRoleGateTests`'in yeni sözleşmesi.** (1) Kural `authorize?queryRoles=true` ile doğrulanır:
state'in `queryRoles`'u root'unkini EZER, allowlist dışı rol ve rolsüz çağıran red, `escalated`'da yalnız
auditor. (2) **Bir deny, aynı çağıranın allow rolüyle geri alınmaz** (Kleene, vnext #1057): `review`'da
`maker,approver` artık **red** — eski test tersini ("bir ALLOW yeter") pinliyordu. Ama allowlist'te
yalnız *bulunmayan* rol (`viewer,approver`) çağıranı düşürmez. (3) `ReadFunctions_DoNotEnforceQueryRoles`:
`intake`'te `state`/`data`/`master`, `review`'da bunlara ek `view` ve `schema?transitionKey=approve`
her çağırana (rolsüz dahil) **200** döner — kapı geri gelirse bu test kırılır. `view` yalnız `review`'da,
`schema` yalnız şemalı bir transition'la çözülür; başka yerde 404 yetkiyle ilgisizdir.

## Neden var

İki geliştirme aynı anda bu fixture'ı doğurdu (2026-08-19, `feature/caller-role-provider`):

1. **Provider bazlı caller-role çözümü.** Rol kaynağı `ICallerRoleResolver` arkasına alındı;
   `default` (mevcut `ICurrentUser.Roles` + `role` header) yanına `morph-idm` provider'ı eklendi.
   Rol setinin **nereden geldiği** değişirken, grant motorunun davranışının **hiç değişmemesi**
   gerekiyor. Bu suite o değişmezliğin ölçüsüdür: provider'ı `morph-idm`'e alıp aynı testleri
   koşturmak, yalnızca kaynağın değiştiğini kanıtlar.

2. **Custom function'lardan rol denetiminin kaldırılması.** `FunctionAccessPolicy` artık yalnız
   `scope` denetler; `function.roles` sadece `authorize` tarafından okunur. Bu ayrım her iki yönde
   de yanlışlıkla "bug" sanılabilir, bu yüzden iki yarısı da
   [`CustomFunctionAuthorizationTests`](CustomFunctionAuthorizationTests.cs) içinde **yan yana**
   pinlenmiştir.

Ayrıca daha önce gerçekten ayrışmış olan iki yüzey burada kalıcı olarak bağlanıyor: `authorize`
bir zamanlar instance'ın current state'ini yok sayıyordu, ve bir yüzey request context'siz
değerlendirme kurduğunda dynamic grant'ler bir tarafta eşleşip diğerinde eşleşemiyordu.

## Akış şeması

```
                    start-role-matrix
                           │  (SeedCaseMapping → caseRef, decisionNote, auditTrail)
                           ▼
                      ┌─────────┐
                      │ intake  │  queryRoles: YOK → root'a düşer
                      └────┬────┘  root: maker ALLOW, approver ALLOW, auditor ALLOW  (viewer ⇒ 403)
                           │  submit-for-review   [maker ALLOW, approver ALLOW, viewer DENY]
                           ▼
                      ┌─────────┐
                      │ review  │  queryRoles: approver ALLOW, auditor ALLOW, maker DENY
                      └────┬────┘  ← state seti ROOT'U EZER: maker başlatabilir ama okuyamaz
          ┌────────────────┼────────────────┬──────────────────┐
          │ approve        │ reject         │ escalate         │ open-review-note
          │ [approver      │ [auditor DENY] │ [$InstanceStarter│ [grant YOK]
          │  ALLOW]        │  = blacklist   │  ALLOW]          │  → herkese açık
          │  = allowlist   │                │  = predefined    │
          ▼                ▼                ▼                  ▼ ($self)
     ┌──────────┐    ┌──────────┐    ┌────────────┐
     │ approved │    │ rejected │    │ escalated  │ queryRoles: auditor ALLOW (tek)
     └──────────┘    └──────────┘    └─────┬──────┘ → approver bile 403
                                           │ resolve-escalation [auditor ALLOW]
                                           ▼
                                      ┌──────────┐
                                      │ approved │
                                      └──────────┘

shared: record-note ($self)
        roles              = maker ALLOW, approver ALLOW
        availableIn        = ["intake", {state:"review", roles:[approver ALLOW]}]
        ⇒ intake'te maker VE approver · review'de YALNIZ approver          ← AND daraltması

well-known: cancel-role-matrix   [maker, approver]   availableIn: intake, review
            update-role-matrix-data [maker]          target: $self
            exit-role-matrix     [auditor]           availableIn: {review, [auditor]}
```

### Kritik adımlar

| Adım | Neden kritik |
|---|---|
| `intake → review` | State `queryRoles`'un root'u **ezdiğini** (birleşmediğini) kanıtlayan tek geçiş. Aynı caller, aynı instance, `authorize?queryRoles=true` cevabı allowed'dan denied'a döner (okuma fonksiyonları ikisinde de 200 — kapı runtime'da değil). |
| `record-note` / `review` | `availableIn` rol daraltmasının **AND** olduğunu gösterir. OR ya da per-state grant'leri yok sayan bir implementasyonda transition her iki state'te de görünür kalır. |
| `reject` | Deny-only set = **blacklist**. Allowlist gibi yorumlanırsa transition herkes için kaybolur — sessiz ve fark edilmesi zor bir regresyon. |
| `escalate` | `$InstanceStarter` rol string'ine değil **caller kimliğine** bağlıdır. Provider değişiminden sonra bu test kırmızıya dönerse, bozulan kimlik hattıdır, rol hattı değil. |
| `decisionNote` (x-roles) | Alan seviyesinde **DENY kazanır**: maker+approver caller instance'ı okur ama alanı kaybeder. Instance seviyesindeki "bir ALLOW yeter" kuralının tam zıddı. |

## Nasıl çalıştırılır

| Bağımlılık | Gerekli mi |
|---|---|
| Lokal derlenmiş runtime (core, `VNEXT_BASE_URL`) | Evet — `run-docker.sh up core` |
| Sistem paketi | Evet (taze DB'de bir kez, init container) |
| MockLab | **Gerekmez** — HTTP task yok, hepsi script task |
| Dapr scheduler / pub-sub | Gerekmez |
| partner / credit / discovery | Gerekmez |
| Caller kimliği | Roller `role` + `x-roles` header'ıyla; `$InstanceStarter` testleri `act_sub` gönderir (`StarterActor`) |
| morph-idm provider | Gerekmez (provider `default`); morph-idm ile koşulmadı — bilinen açık |
| Şema doğrulama | `role-matrix-lab-combinators.json` kurulu vnext-schema 0.0.52 ile `npm run validate`'ten düşer; SDK doğrudan publish ettiği için test engeli değil |

```bash
dotnet test tests/Core.IntegrationTests --filter "FullyQualifiedName~RoleMatrixLab"
```

Lokal runtime'a bağlamak için (geliştirme sırasında doğru yol — container image eski kodu taşır)
`tests/Core.IntegrationTests/test.runsettings` içindeki satırın set olduğunu doğrula (repoda commit'li;
farklı port için git-ignore'lu `test.runsettings.local`):

```xml
<VNEXT_BASE_URL>http://localhost:4201</VNEXT_BASE_URL>
```

Bileşenler değiştiğinde workflow ve function JSON'ları **üretilir**, elle düzenlenmez:

```bash
python3 core/Workflows/role-matrix-lab/build-role-matrix-lab.py && npm run validate
```

## Beklenen sonuç / başarı kriteri

Alan görünürlüğü 46 test yeşil (6 `x-roles` + 9 maskeleme/hash + 31 iç içe veri); paketin tamamı 99 test. Anlamlı olan dördü:

- `Authorize_AgreesWithTheStateFunctionListing_ForEveryTransitionAndRole` — beklenen cevabı
  **kodlamaz**, yalnızca iki yüzeyin ayrışamayacağını doğrular. Suite'in en değerli assertion'ı.
- `InvocationSucceeds_WhileAuthorizeDenies_ForTheSameCaller` — aynı caller, aynı function:
  çalıştırma 200, `authorize` 403. İkisi de doğru.
- `ACallerHoldingBothAnAllowedAndADeniedRole_LosesTheField` — DENY'ın alan seviyesinde kazandığı.
**Şifreleme (`SchemaFieldEncryptionTests`, `x-encryption.type: encrypt`).** Master şema `1.0.3` bir `vault`
nesnesi taşır: `email` (encrypt, auditor için allow-only muafiyet, `format: email`), `pin` (encrypt, muafiyetsiz) ve
`label` (şifresiz). Start transition'ı üçünü de açık yazar; runtime iki şifreli alanı `InstancesData."Data"`
kolonunda `ENCRYPTED:AES256:i1:…` jetonu olarak saklar; instance verisi motorda da bu ham haliyle durur. Anahtar ve tuz instance başına ilk
korumalı yazmada runtime tarafından üretilir ve flow şemasının `InstanceSecrets` tablosunda tutulur (config/Vault
yok; önbellek yalnız süreç içi, Redis'e yazılmaz). Doğrulananlar: data function ve senkron transition yanıtında
auditor `email`'i açık, diğer herkes (maker, approver, rolsüz, yanlış yazılmış rol) saklanan jetonu görür; `pin`'i
herkes jeton görür; instance GET, liste ve senkron yanıt aynı muafiyeti uygular (auditor açık, approver jeton);
header'sız `mirror-self` task okuması çağıranın görüşünü (maker → jeton), `mirror-self-auditor` düz metin alır;
mapping'in kendi script context'i jetonu görür ve `context.Instance.DecryptAsync("vault.email")` ile açar; değişmeyen değer sonraki yazmalarda aynı jetonu korur (ve `format: email`
validasyonu geçmeye devam eder); okunan jetonun aynen geri gönderilmesi no-op'tur; başka instance'ın jetonu ya da düz
alana konan önek 400 `Instance:100041` ile reddedilir; şifreli yola (ve üst nesnesine) filtre 400 döner. Kolonun ve
anahtar satırlarının içeriği testin dışında psql ile doğrulanır:
`SELECT "Data"->'vault', "Data"->>'hashedCustomerNo' FROM role_matrix_lab."InstancesData" WHERE "IsLatest" ORDER BY "EnteredAt" DESC LIMIT 3;`
ve `SELECT count(*) FROM role_matrix_lab."InstanceSecrets";`.

- `AHeaderlessTaskRead_CopiesWhatARoleLessCallerSees` / `ATaskReadWithAnAuditorCredential_CopiesWhatTheAuditorSees_WhoeverDrivesIt`
  — Maker tetikler; task header'sızken rolsüz caller'ın gördüğünü, auditor header'ıyla auditor'ün gördüğünü kopyalar.

**2026-10-01 koşusu (ham veri modeli, master ile birleşik build)** — vnext `feature/field-masking-x-masking`
(`c4cf7c32`): `InstanceData.Data` her yerde DB'deki ham hal, çözme yalnız istendiğinde (`DecryptAsync`, okuma bekçisi,
yazma hunisi), context yüklemesindeki `Instance:100040` kapısı kaldırıldı. Fixture değişmedi (workflow `1.0.8`).
RoleMatrixLab 92/115, 23 kırmızı önceki koşularla aynı küme; alan görünürlüğü/maskeleme/şifreleme sınıflarında kırmızı
yok. Tam paket 332/393 — kalan kırmızılar bilinen kümeler: queryRoles gateway kararı (RoleMatrixLab 16 + AccountOpening
ve ErrorBoundaryLab 403 birer), CS8197 (5), `act_sub` olmadan `$InstanceStarter` (2), partner domain kapalı
(HumanTaskChain 10, CrossDomainLab 14), DataIntegrityLab Busy (2), TaskInvocationLab Dapr metadata (1). psql: bu
koşunun satırlarında `vault.email` / `vault.pin` hep jeton, hash yolları hep özet, düz metin 0; Redis'te anahtar/tuz yok.

**2026-10-01 koşusu (credential seti)** — task'in giden başlık seti artık çağıranın `sub`, `act_sub`, `position`,
`client_id` ve `role`'ünü taşır (workflow `1.0.8`). Header'sız `mirror-self` testleri çağıranın görüşünü doğrular: maker
tetikleyince maske / jeton / `auditTrail` yok, auditor tetikleyince açık değer ve `auditTrail`. Paket 92/115, 23 kırmızı
aynı küme. Ayırt edici: eski kurallı runtime'da (yalnız `sub`/`act_sub`) yeni iki auditor testi kırmızı (90/115).

**2026-10-01 koşusu (Faz B) — script jeton görünümü + `DecryptAsync`** (aynı lokal build, workflow `1.0.7`).
`mirror-self` script'i `context.Instance.Data`'da `vault.email`'i jeton görür (`scriptSawVaultEmail = <token>`), kendi alanını
`await context.Instance.DecryptAsync("vault.email")` ile açar (`decryptedVaultEmail` = düz değer) ve task'in döndürdüğü
jetonu yol diye verince `null` alır (`decryptedTaskValue = <null>`). Paket 90/113, 23 kırmızı Faz A koşusuyla birebir aynı.
Ayırt edici: aynı fixture Faz A runtime'ına karşı 87/113 — `mirror-self` kullanan 3 test orada kırmızı (`DecryptAsync`
yok). Bu koşuda 544 satırın hepsinde `vault.email` jeton, düz metin 0; Redis'te korumalı değer yok.

**2026-10-01 koşusu (Faz 2, yalın) — merkezi okuma bekçisi 60/60 yeşil** (vnext `feature/field-masking-x-masking`
lokal build, commit'siz çalışma ağacı, `run-docker.sh up core`, `http://localhost:4201`, provider `default`; workflow
`1.0.6`). `SchemaFieldVisibilityTests` 6/6, `SchemaFieldMaskingTests` 11/11, `SchemaFieldExposureNestedTests` 32/32,
`SchemaFieldEncryptionTests` 11/11; paketin tamamı 90/113, kalan 23 kırmızı aşağıdaki küme ve Faz 1 build'inde
(`3b22a803`) kırmızı olan 34'ün alt kümesi — yalnız bu build'de kırmızı test yok; Faz 1'de kırmızı olan 11 GET/list/task
testi burada yeşil. Bu koşuda yazılan 275 satırın hepsinde `vault.email` jeton, düz metin 0, başka alana kopyalanmış
jeton 0; Redis'te tanım önbelleği dışında korumalı değer taşıyan anahtar yok.

**2026-09-30 koşusu — komite değişikliği sonrası alan görünürlüğü + şifreleme 55/55 yeşil** (vnext
`feature/field-masking-x-masking` lokal build, `run-docker.sh up core`, `http://localhost:4201`; master şema ve workflow
`1.0.3`). `SchemaFieldVisibilityTests` 6/6, `SchemaFieldMaskingTests` 10/10, `SchemaFieldExposureNestedTests` 29/29,
`SchemaFieldEncryptionTests` 10/10; paketin tamamı 85/108, kalan 23 kırmızı aşağıdaki tablodaki küme (16 queryRoles
gateway kararı, 5 CS8197, 2 `act_sub`). Kanıt (psql, `role_matrix_lab`): 218 `InstanceSecrets` satırı (32 bayt anahtar +
tuz, hepsi farklı, yetim yok); son 512 satırın 512'sinde `vault.email` `ENCRYPTED:AES256:i1:` jetonu, düz e-posta 0
(mirror kopyaları hariç); `hashedCustomerNo` 512/512 `HASHED:SHA256:` özeti, ham değer 0, 218 farklı özet (instance
başına bir); ham telefon hiçbir satırda yok. Redis'te `data-fn` kaydı ve anahtar materyali yok. Anahtar silme senaryosu
elle koşuldu: bir instance'ın `InstanceSecrets` satırı silindi → aynı pod L1'den açmaya devam etti (beklenen); restart
sonrası auditor jetonu gördü, `record-note` sync ve async 503 `Instance:100040`, instance `A`/`intake`, incident/fault yok.
İlk koşuda bulunup düzeltilen runtime kusuru: hash yazarken uygulanınca motor özeti görür; `mirror-self` mapping'inin
`customer.contact.phone` özetini korumasız `mirroredPhone`'a kopyalaması funnel'ın önek reddine takılıp instance'ı
fault'a düşürüyordu — `HASHED:` artık yalnız hash yollarında saklıdır (`ENCRYPTED:` her yerde).

**2026-09-29 koşusu — alan görünürlüğü + şifreleme 56/56 yeşil** (vnext `feature/field-masking-x-masking` lokal
build, `run-docker.sh up core`). `SchemaFieldEncryptionTests` 10/10; paketin tamamı 86/109, kalan 23 kırmızı
2026-09-28'dekilerle birebir aynı küme (aşağıdaki tablo). Kanıt: `role_matrix_lab."InstancesData"`'da `vault`
taşıyan 360 satırın 360'ında `vault.email` `ENCRYPTED:AES256:local:` jetonu, düz metin 0; düz e-posta yalnız
`mirror-self`'in bilerek korumasız alanlara yaptığı 12 kopyada. Değişmeyen değer sonraki satırlara aynı jetonla
taşınır. Redis'te `data-fn:v3` kaydı yok (jeton taşıyan satır önbelleğe alınmaz). Anahtar eksik senaryosu elle
koşuldu: orchestration `local` anahtarı olmadan başlatılınca auditor jetonu görür, `record-note` sync ve async 503
`Instance:100040` döner, instance `A`/`intake` kalır (fault/incident yok); anahtar geri gelince aynı çağrı 200.
Bu koşuda bulunup düzeltilen runtime kusurları: önekli değer reddi pipeline içinde fırlayıp instance'ı fault'a
düşürüyordu (şimdi admission öncesi 400); şema filtre reddi 500 dönüyordu (şimdi 400).

**2026-09-28 koşusu — alan görünürlüğü 46/46 yeşil** (vnext `feature/field-masking-x-masking` lokal build,
`run-docker.sh up core`, `http://localhost:4201`). `SchemaFieldVisibilityTests` 6/6, `SchemaFieldMaskingTests`
9/9, `SchemaFieldExposureNestedTests` 31/31. Paketin tamamı 76/99; kalan 23 kırmızının hiçbiri alan
görünürlüğüyle ilgili değil:

| Küme | Test | Neden |
|---|---|---|
| `QueryRoleGateTests` | 15 | Runtime `queryRoles`'u okuma yüzeylerinde artık zorlamıyor (kapı gateway'de, `authorize?queryRoles=true`); ayrıca `view` intake'te 404 (fixture'da yalnız review view'ı var), `schema` `transitionKey` olmadan 400 |
| `AuthorizeFunctionTests.Authorize_QueryRoles_MatchesWhatTheReadFunctionsDo` | 1 | Aynı neden: okuma fonksiyonu 200 dönüyor, authorize reddediyor — tasarım gereği |
| `CustomFunctionAuthorizationTests` | 5 | `RoleMatrixSummaryMapping.csx` derlenmiyor: `(69,66) CS8197` (ilk commit'ten beri) |
| `Escalate_IsOfferedToTheInstanceStarter`, `Authorize_DeniesATransitionThatIsNotAvailableInTheCurrentState` | 2 | `$InstanceStarter` aktör kimliğini `act_sub` başlığından eşler; test tabanı yalnız `user_reference` gönderiyor, kimse "başlatan" olmuyor |

Bu koşuda düzeltilen iki test kusuru: `GetDataAttributesAsync` data function'ın `{ "data": {…} }` zarfını
açmıyordu (eski `SchemaFieldVisibilityTests` kırmızısının nedeni); fixture değişikliği için workflow ve
master şema `1.0.1`'e çekildi (publish sürüm-değişmez). Kanıt: Postgres'te saklanan `customer.tckn` /
`customer.contact.phone` açık, `mirroredPhone` ham kopya; Redis `data-fn:v2-s68e26ec2:*` kayıtları çağıran
kapsamı başına doğru gövdeyi taşıyor (auditor kapsamı açık `tckn` + `riskScore`, maker kapsamı `contact` /
`segment` yok). OpenObserve MCP bu oturumda bağlanamadı; süre/span kanıtı alınmadı.

### Bilinen kısıtlar

- **Combinator'lı akış `npm run validate`'ten geçmiyor (2026-10-03).** Kurulu `@burgan-tech/vnext-schema` (0.0.52)
  grant'te `role`'ü zorunlu tutup `allOf`/`anyOf`'u ek alan sayıyor:
  `core/Workflows/role-matrix-lab/role-matrix-lab-combinators.json` → `/attributes/states/0/queryRoles/0` ve
  `/attributes/states/1/transitions/0/roles/1`: *must have required property "role"* + *must NOT have additional
  property "allOf"*. Şema dosyası (`role-matrix-combinator-master.json`) geçiyor — `x-roles` içeriği şemayla
  doğrulanmıyor. SDK bileşenleri doğrudan publish eder; runtime bu şekli kabul eder. vnext-schema combinator'ları
  yayınlayınca bu madde düşer.
- **Combinator testleri 2026-10-03'te koşuldu** (4/4 yeşil; paket 96/119, 23 bilinen kırmızı). Yeniden koşmak için: `run-docker.sh up core`
  (runtime `feature/role-grant-combinators` lokal build) → `init` sistem paketi → `wf domain use core && wf sync`
  → `dotnet test tests/Core.IntegrationTests --filter "FullyQualifiedName~RoleMatrixLab.CombinatorGrantTests"`
  (`VNEXT_BASE_URL=http://localhost:4201`).

- **Hash özeti hesaplanamaz.** Tuz instance'a özgüdür ve runtime dışına çıkmaz; testler yalnız `HASHED:SHA256:` önekini,
  uzunluğu, kararlılığı ve instance'lar arası farkı doğrular.
- **Maskeleme runtime'ı gerektirir.** `SchemaFieldMaskingTests` yalnız `x-masking` uygulayan (vnext
  `feature/field-masking-x-masking`) yerelde derlenmiş runtime'a karşı yeşildir; önceki runtime anahtar
  kelimeyi yok sayar ve değerleri açık döner.
- **Şifreleme yalnız instance data'yı kapsar.** `InstanceTransition.Body`, task kayıtları, outbox ve job
  payload'ları düz metindir (Faz 2); `mirror-self`'in kopyaladığı `scriptSawVaultEmail`
  bilerek korumasız alanlardır — kopyalanan değer şifresini kaybeder.
- **Şifreleme runtime'ı ve migration'ı gerektirir.** `SchemaFieldEncryptionTests` `encrypt` uygulayan yerel build'e ve
  `InstanceSecrets` migration'ı uygulanmış şemaya karşı yeşildir; `SchemaEncryption:EncryptWrites=false` host
  `encrypt`/`hash` şemasının publish'ini reddeder.
- **Task header'sızsa çağıranı adına okur.** Başka bir kimlikle okumak için credential'ı input mapping'de verin; mapping
  değeri kazanır (Faz 2, `SystemRead` kaldırıldı).
- **Liste yalnız son veri satırını yükler**: liste extension'ı `DataList`'te tek satır görür.
- **Aynı sürümle yeniden publish ETag'i oynatmaz** (bilinen açık, `vnext-meta/known-issues.json`
  `masked-field-same-version-republish-stale-etag`): maskeleme kuralını değiştirince şema sürümünü artırın.

- **`transition.roles` çalıştırma anında zorlanmaz** (tasarım kararı). Bu yüzden hiçbir test
  "rolü olmayan caller transition'ı çalıştıramaz" demez — sadece **gösterilmediğini** ve
  `authorize`'ın **reddettiğini** doğrular.
- **Python yük testi yok, bilinçli.** Bu senaryo eşzamanlılık değil doğruluk ölçer; yetkilendirme
  kararları instance state'ine ve caller kimliğine bağlıdır, yüke değil. Yük altında ölçülecek
  bir şey çıkarsa (ör. morph-idm provider'ının request başına tek çağrı garantisi) `api-tests/`
  altına o zaman eklenir.
- **morph-idm provider'ı bu suite ile henüz koşulmadı.** Provider `default` iken yazıldı;
  Aether'a `ICurrentUser.Position` eklendikten sonra `CallerRoleProvider:Provider = "morph-idm"`
  ile tekrar koşulması gerekir — asıl doğrulama odur.
