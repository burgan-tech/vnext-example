# array-body-lab — JSON nesnesi olmayan istek gövdeleri

## Neyi denetliyor

**Tek iddia:** Instance verisi bir JSON nesnesidir ve istek gövdesi ona anahtar anahtar merge edilir. Nesne olmayan bir
gövde (dizi, string, sayı, boolean) mapping'i olmayan bir transition'a ya da start'a gelirse **400 `Instance:100058`**
ile reddedilir ve hiçbir şey değişmez. Mapping'i olan transition her JSON'ı alır (mapping yazılacak nesneyi kurar); bir
mapping ya da task çıktısı nesne değilse adım `Instance:100058` ile başarısız olur, veri yine değişmez.

Düzeltme öncesi (master `b1a03a70`, 2026-12-03) aynı istekler instance'ın **bütün verisini** gönderilen diziyle
değiştiriyordu: `{"attributes":[1,2,3]}` → HTTP 200, en son veri satırı `[1, 2, 3]`, diğer bütün alanlar gitti. Master
şemalı akışta aynı istek instance'ı **Faulted** bırakıyordu; header'sız çıplak dizi 500 dönüyordu.

| Test | Akış | Ne gösterir |
|---|---|---|
| `UpdateData_EnvelopeArrayAttributes_IsRefused_AndDataStays` | `abl-plain` | `{"attributes":[1,2,3]}` → 400, veri aynı |
| `UpdateData_RawModeHeaderArray_IsRefused_AndDataStays` | `abl-plain` | `[1,2,3]` + `x-vnext-payload-mode: raw` → 400 |
| `UpdateData_RawArrayWithoutHeader_IsAClientError_AndDataStays` | `abl-plain` | header'sız `[1,2,3]` → 400 (eskiden 500) |
| `UpdateData_ScalarAttributes_IsRefused_AndDataStays` (3 durum) | `abl-plain` | `"text"`, `42`, `true` → 400 |
| `ManualTransition_EnvelopeArrayAttributes_IsRefused_AndDataStays` | `abl-plain` | sıradan manuel transition: 400, state de değişmez |
| `UpdateData_EnvelopeArray_OnAMasterSchemaFlow_IsRefused_AndNotFaulted` | `abl-schema` | master şemalı akış: 400, instance Faulted olmaz |
| `Start_EnvelopeArrayAttributes_IsRefused_AndCreatesNoInstance` | `abl-plain` | dizi gövdeli start: 400, instance yaratılmaz |
| `MappedUpdateData_TakesARawModeArray_AndWritesTheObjectItsMappingBuilds` | `abl-mapped` | mapping'li updateData raw dizi alır, `{received: 3}` yazar, eski alanlar kalır |
| `MappedUpdateData_TakesAnEnvelopeArray` | `abl-mapped` | zarf içindeki dizi de mapping'e gider |
| `MappedUpdateData_RawArrayWithoutTheHeader_IsAClientError` | `abl-mapped` | header'sız çıplak dizi zarfa bağlanamaz → 400 |
| `AMappingThatReturnsAnArray_FailsTheStep_AndTheDataStaysAnObject` | `abl-mapped` | dizi dönen mapping: adım başarısız, veri ve state aynı |
| `Start_RawArrayWithoutTheHeader_IsAClientError` | `abl-plain` | header'sız çıplak dizi ile start → 400 (eskiden 500) |
| `UpdateData_AsyncEnvelopeArray_IsRefusedAtTheAccept_AndDataStays` | `abl-plain` | `sync=false`: kabulde 400, job kuyruklanmaz |
| `AStartMappingThatReturnsAnArray_FailsTheStart` | `abl-bad-start` | dizi dönen start mapping'i: 400, instance yaratılmaz |
| `ATaskThatOutputsAnArray_FailsTheTask_AndARetryWithAnArrayBodyIsRefusedBeforeTheUnfault` | `abl-task-output` | script task'ın output mapping'i dizi döner: task başarısız (boundary yok → instance `F`), veri aynı, aktif incident; dizi gövdeli retry unfault'tan önce 400, instance `F` kalır |

## Bileşenler

| Bileşen | Not |
|---|---|
| `core/Workflows/array-body-lab/` | Beş akış (`abl-plain`, `abl-schema`, `abl-mapped`, `abl-bad-start`, `abl-task-output`) `build-array-body-lab.py` ile üretilir (`src/*.csx` → `code` base64) |
| `core/Schemas/array-body-lab/abl-lab-schema.json` | `abl-schema`'nın açık (`type: object`) master şeması |

## Bağımlılık

Yalnız core (sistem paketinden `sys-tasks/script-task`); MockLab ve partner domain gerekmez.

## Koşum kaydı

**2026-12-03 — master `b1a03a70` (düzeltme öncesi), lokal core runtime:** 6/6 kırmızı (o zamanki 6 test; her biri
gözlenen davranışı mesajına yazar). psql: `abl_plain."InstancesData"` → `1.0.0` = başlangıç nesnesi, `1.1.0` (`IsLatest`)
= `[1, 2, 3]`; dizi gövdeli start'ın tek satırı `[1, 2, 3]`; `abl_schema` instance'ı `F`, incident
`JSON schema validation failed`; header'sız dizi 500, veri yerinde.

**2026-12-03 — vnext `fix/non-object-body-replaces-instance-data` (düzeltme), lokal core runtime:** 13/13 yeşil. psql:
reddedilen her instance'ta 1 veri satırı (start) + 1 transition kaydı (start), status `A`, veri nesne; dizi gövdeli start
instance yaratmadı; dizi dönen mapping → instance `F`, incident
`Instance data of "…" must stay a JSON object; this write carried a JSON array (a mapping or task output must return an object)`,
veri satırı 1 (dokunulmadı); mapping'li updateData'da 2 satır (start + merge edilmiş `{received: 3}`).

**2026-12-03 — inceleme düzeltmelerinden sonra, son kod (`Instance:100058`):** 17/17 yeşil (eklenenler: header'sız
dizi ile start, async kabul, dizi dönen start mapping'i, dizi çıktılı task + dizi gövdeli retry). psql:
`abl_bad_start."Instances"` 0 satır; `abl_task_output` instance'ı `F`, tek veri satırı (başlangıç), incident
`IsResolved = f` (retry unfault'tan önce reddedildi), mesaj `Task "script-task" returned a JSON array as its data output…`;
`InstanceTasks` satırı `Status = 4` (Faulted), yanıt aynı hata.
Aynı son kodla tam vnext-example suite'i: 839 geçti / 1 kırmızı / 133 skip; tek kırmızı
(`InstanceIdFilterLab.Task_SetFilterIdNotAGuid_FailsAsClientError`) master'da da kırmızı, bu değişiklikle ilgisiz.
